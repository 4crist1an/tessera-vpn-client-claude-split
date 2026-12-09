using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal static class RoutingTest
{
    static TcpListener Listen() {
        var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        return listener;
    }
    static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    static Process Start(string exe, params string[] args) {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }
    static async Task Check(string exe, params string[] args) {
        using var proc = Start(exe,args);
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0) throw new IOException("Проверка завершилась ошибкой.");
    }
    static async Task<TcpClient> Request(int port, string host) {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback,port);
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET http://{host}/ HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"));
        return tcp;
    }
    public static async Task Run(string desktop,string engine) {
        using var upstream = Listen();

        var dir = Directory.CreateTempSubdirectory();
        try {
            var app = OperatingSystem.IsWindows() ? @"C:\Example\App With Spaces.exe" : "/Applications/App With Spaces.app";
            foreach (var enabled in new[] { true,false }) {
                var source = Path.Combine(dir.FullName,"profile.json");
                var config = Path.Combine(dir.FullName,"config.json");
                int port;
                using (var reserved = Listen()) port = Port(reserved);
                File.WriteAllText(source,JsonSerializer.Serialize(new { Enabled=enabled,Server=$"socks5://127.0.0.1:{Port(upstream)}",
                    Apps=new[]{app}, Domains=new[]{"Selected.Test","*.selected.test","пример.рф"},
                    LocalProxyPort=enabled ? port : (int?)null }));
                await Check(desktop,"--check-profile",source,config);
                await Check(engine,"check","-c",config);
                var json = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
                var pacPath=Path.Combine(dir.FullName,"proxy.pac");
                await Check(desktop,"--check-pac",source,pacPath);
                var pac=File.ReadAllText(pacPath);
                if(!pac.Contains("xn--e1afmkfd.xn--p1ai")||!pac.Contains("selected.test")||
                    !pac.Contains("dnsDomainIs")||!pac.Contains("return \"DIRECT\"")||pac.Contains("; DIRECT"))
                    throw new IOException("PAC не прошёл проверку.");
                if (!pac.Contains($"PROXY 127.0.0.1:{(enabled ? port : 10809)}")
                    || (int?)json["inbounds"]![0]!["listen_port"] != (enabled ? port : 10809))
                    throw new IOException("PAC и sing-box используют неверный локальный порт.");
                if((string?)json["inbounds"]![0]!["type"]!="mixed"||(string?)json["route"]!["final"]!="vpn")
                    throw new IOException("Ожидался mixed с выходом через VPN.");
                if (!enabled) json["inbounds"]![0]!["listen_port"] = port;
                json.Remove("experimental");
                json["dns"]!["servers"]![0]!["server"]="127.0.0.1";
                File.WriteAllText(config,json.ToJsonString());
                using var child = Start(engine,"run","-c",config);
                try {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    while (true) {
                        using var probe = new TcpClient();
                        try { await probe.ConnectAsync(IPAddress.Loopback,port,timeout.Token); break; }
                        catch (SocketException) { await Task.Delay(50,timeout.Token); }
                    }
                    using var selected = await Request(port,"sub.selected.test");
                    using var connection = await upstream.AcceptTcpClientAsync(timeout.Token);
                    var first = new byte[1];
                    await connection.GetStream().ReadExactlyAsync(first,timeout.Token);
                    if (first[0] != 5) throw new IOException("Нет SOCKS5.");
                } finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
            }
            Console.WriteLine("PASS: mixed configuration, PAC direct and proxy, IDN, fail-closed PAC, SOCKS5 handshake.");
        } finally { dir.Delete(true); }
    }

    public static async Task RunXray(string desktop, string engine)
    {
        using var origin = Listen();
        int port;
        using (var reserved = Listen()) port = Port(reserved);
        var dir = Directory.CreateTempSubdirectory();
        try {
            string config = Path.Combine(dir.FullName, "xray.json");
            string profile = Path.Combine(dir.FullName, "profile.json");
            string pac = Path.Combine(dir.FullName, "proxy.pac");
            var json = JsonSerializer.Serialize(new {
                inbounds = new[] { new { tag = "mixed", protocol = "mixed", listen = "127.0.0.1", port } },
                outbounds = new[] { new { tag = "test", protocol = "freedom" } }
            });
            File.WriteAllText(config, json);
            File.WriteAllText(profile, JsonSerializer.Serialize(new {
                Enabled = true, Server = "socks5://127.0.0.1:10808", Apps = Array.Empty<string>(),
                Domains = new[] { "selected.test" }, Engine = "xray", EngineConfig = config,
                EngineConfigId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(json)))
            }));
            await Check(desktop, "--check-pac", profile, pac);
            if (!File.ReadAllText(pac).Contains($"PROXY 127.0.0.1:{port}"))
                throw new IOException("PAC не использует порт из конфига Xray.");
            var customProfile = JsonNode.Parse(File.ReadAllText(profile))!.AsObject();
            using (var customPort = Listen()) {
                customProfile["LocalProxyPort"] = Port(customPort);
                File.WriteAllText(profile, customProfile.ToJsonString());
                await Check(desktop, "--check-pac", profile, pac);
                if (!File.ReadAllText(pac).Contains($"PROXY 127.0.0.1:{Port(customPort)}"))
                    throw new IOException("PAC не использует пользовательский порт Xray.");
            }
            await Check(engine, "run", "-test", "-config", config);

            using var child = Start(engine, "run", "-config", config);
            try {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var client = new TcpClient();
                while (true) {
                    try { await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token); break; }
                    catch (SocketException) { await Task.Delay(50, timeout.Token); }
                }
                string host = $"127.0.0.1:{Port(origin)}";
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET http://{host}/generate_204 HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"), timeout.Token);
                using var connection = await origin.AcceptTcpClientAsync(timeout.Token);
                using var reader = new StreamReader(connection.GetStream(), leaveOpen: true);
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                await connection.GetStream().WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
                using var response = new StreamReader(client.GetStream());
                if (await response.ReadLineAsync(timeout.Token) is not { } status || !status.Contains(" 204 "))
                    throw new IOException("Прокси Xray не вернул HTTP 204.");
            } finally {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
            }
            Console.WriteLine("PASS: Xray mixed inbound, PAC port, HTTP 204.");
        } finally { dir.Delete(true); }
    }
}
