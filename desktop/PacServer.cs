using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudeSplit;

internal static class PacServer
{
    public const string Url = "http://127.0.0.1:18080/proxy.pac";
    static readonly string[] Media = ["youtube.com","googlevideo.com","ytimg.com","ggpht.com","youtu.be",
        "discord.com","discord.gg","discordapp.com","discordapp.net","discord.media"];
    public static IEnumerable<string> Domains(Profile profile) => profile.MediaThroughVpn
        ? profile.Domains.Concat(Media).Distinct() : profile.Domains;
    internal static string Script(Profile p,int proxy=10809) => """
        function FindProxyForURL(url,host) {
          host=host.toLowerCase().replace(/\.$/,"");
          var sites=DOMAINS;
          for(var i=0;i<sites.length;i++)
            if(host===sites[i]||dnsDomainIs(host,"."+sites[i])) return "PROXY 127.0.0.1:PROXY_PORT";
          return "DIRECT";
        }
        """.Replace("DOMAINS",JsonSerializer.Serialize(Domains(p))).Replace("PROXY_PORT",proxy.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static async Task Serve(Func<Profile> read,int pacPort,Func<int> proxyPort,CancellationToken token) {
        using var listener = new TcpListener(IPAddress.Loopback,pacPort);
        listener.Start(16);
        while (!token.IsCancellationRequested) {
            var client = await listener.AcceptTcpClientAsync(token);
            _ = Reply(client,read,proxyPort,token);
        }
    }
    static async Task Reply(TcpClient client, Func<Profile> read,Func<int> proxyPort,CancellationToken token) {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try {
                var stream=client.GetStream();
                var buffer=new byte[2048];
                int used=0;
                while (used<buffer.Length && Array.IndexOf(buffer,(byte)10,0,used)<0) {
                    int n=await stream.ReadAsync(buffer.AsMemory(used),timeout.Token);
                    if(n==0) return;
                    used+=n;
                }
                var request=Encoding.ASCII.GetString(buffer,0,used).Split(' ',3);
                if(request.Length!=3||request[0]!="GET") return;
                bool id=request[1]=="/id";
                var body=Encoding.UTF8.GetBytes(id ? Engine.Root : Script(read(),proxyPort()));
                var header=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {(id ? "text/plain" : "application/x-ns-proxy-autoconfig")}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header,timeout.Token);
                await stream.WriteAsync(body,timeout.Token);
            } catch(Exception ex) when(ex is IOException or SocketException or OperationCanceledException or FormatException) { }
        }
    }
    [SupportedOSPlatform("windows")]
    public static void Apply(Profile profile,bool ready,int pacPort=18080,int proxyPort=10809,Guid? refreshToken=null) {
        using var key=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var current=key.GetValue("AutoConfigURL") as string;
        bool ours=new[]{18080,18081}.Any(p=>current?.StartsWith($"http://127.0.0.1:{p}/proxy.pac?v=tessera-",StringComparison.Ordinal)==true);
        var backup=Path.Combine(Profile.Folder,"previous-pac.txt");
        if(ready&&profile.Enabled) {
            var desired = RegistrationUrl(profile, pacPort, refreshToken);
            if(current!=desired) {
                if(!ours && current!=null) Profile.Write(backup,current,true);
                key.SetValue("AutoConfigURL",desired);
                Notify();
            }
        } else if(ours&&!profile.Enabled) {
            if(File.Exists(backup)) { key.SetValue("AutoConfigURL",File.ReadAllText(backup)); File.Delete(backup); }
            else key.DeleteValue("AutoConfigURL",false);
            Notify();
        }
        using var env=Registry.CurrentUser.CreateSubKey("Environment");
        foreach(var name in new[]{"HTTP_PROXY","HTTPS_PROXY","NO_PROXY"}) {
            var value=name=="NO_PROXY"?"localhost,127.0.0.1,::1":$"http://127.0.0.1:{proxyPort}";
            var existing=env.GetValue(name) as string;
            if(ready&&profile.Enabled&&profile.CliProxy&&(existing==null || existing==(string?)env.GetValue("TesseraOwns_"+name)) && existing!=value) {
                env.SetValue(name,value);
                env.SetValue("TesseraOwns_"+name,value);
            } else if(!profile.Enabled||!profile.CliProxy) {
                if((string?)env.GetValue("TesseraOwns_"+name)==existing) env.DeleteValue(name,false);
                env.DeleteValue("TesseraOwns_"+name,false);
            }
        }
    }
    internal static string RegistrationUrl(Profile profile, int pacPort, Guid? refreshToken) {
        string url = $"http://127.0.0.1:{pacPort}/proxy.pac?v=tessera-{profile.Revision[..16]}";
        return refreshToken is Guid token ? $"{url}&session={token:N}" : url;
    }
    static void Notify() {
        const int internetOptionProxySettingsChanged = 95;
        InternetSetOption(IntPtr.Zero,39,IntPtr.Zero,0);
        InternetSetOption(IntPtr.Zero,37,IntPtr.Zero,0);
        InternetSetOption(IntPtr.Zero,internetOptionProxySettingsChanged,IntPtr.Zero,0);
    }
    [DllImport("wininet.dll")] static extern bool InternetSetOption(IntPtr handle,int option,IntPtr buffer,int size);
}
