using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ClaudeSplit;

public sealed record Node(string Name,string Address,string Group, string? XrayConfigPath = null) {
    public string Label => $"{Group}  ·  {Name}";
}
public sealed record Subscription(string Name,string Url);
internal sealed record Catalog(List<Subscription> Subscriptions,List<Node> Nodes) {
    static string FileName => Path.Combine(Profile.Folder,"connections.json");
    public static Catalog Load() {
        if (!File.Exists(FileName)) return new([],[]);
        var text=File.ReadAllText(FileName);
        if(OperatingSystem.IsWindows()) text=SecretStore.Open(text);
        return JsonSerializer.Deserialize<Catalog>(text) ?? new([],[]);
    }
    public void Save() {
        var text=JsonSerializer.Serialize(this);
        if(OperatingSystem.IsWindows()) { SecretStore.LockDirectory(); text=SecretStore.Seal(text); }
        Profile.Write(FileName,text,true);
    }
    public static Node Parse(string address,string group,string? name=null) {
        _=Routing.Upstream(address);
        var uri=new Uri(address);
        return new(string.IsNullOrWhiteSpace(name)
            ? (uri.Fragment.Length>1 ? Uri.UnescapeDataString(uri.Fragment[1..]) : $"{uri.Host}:{uri.Port}")
            : name,address,group);
    }
    public static bool IsNotice(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name,
            @"(?i)\b(t\.me/|shuka\.site|перейдите|приложение\s+скоро|используйте\s+бота|не\s+поддерживается|ссылка\s+на\s+бота)");

    public static async Task<Node[]> Fetch(Subscription sub, Profile profile) {
        using var web=new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout=TimeSpan.FromSeconds(25) };
        if (profile.OmitSubscriptionDeviceId) {
            web.DefaultRequestHeaders.UserAgent.ParseAdd("Tessera");
        } else {
            var hwid = profile.Hwid ?? throw new FormatException("Не удалось открыть идентификатор устройства.");
            web.DefaultRequestHeaders.UserAgent.ParseAdd("Happ/4.6.0");
            web.DefaultRequestHeaders.Add("X-HWID", hwid);
        }
        web.MaxResponseContentBufferSize=2*1024*1024;
        using var response=await web.GetAsync(sub.Url);
        if (!response.IsSuccessStatusCode) {
            string message = $"Сервер подписки вернул HTTP {(int)response.StatusCode}.";
            if (profile.OmitSubscriptionDeviceId && (int)response.StatusCode is 400 or 401 or 403)
                message += " Отправка HWID выключена. Если провайдер требует идентификатор, включите его в настройках.";
            throw new FormatException(message);
        }
        var payload=(await response.Content.ReadAsStringAsync()).Trim();
        if (payload.Length > 0 && payload[0] is '{' or '[')
            return ParseXraySubscription(payload, sub.Name, XrayConfig.SaveSubscription);
        if(!payload.Contains("://")) {
            payload=string.Concat(payload.Where(c=>!char.IsWhiteSpace(c))).Replace('-','+').Replace('_','/');
            try { payload=Encoding.UTF8.GetString(Convert.FromBase64String(payload.PadRight((payload.Length+3)/4*4,'='))); }
            catch(FormatException) { throw new FormatException("Ответ подписки не содержит списка серверов."); }
        }
        var result=new List<Node>();
        var seen=new HashSet<string>();
        foreach(var line in payload.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)) {
            if(!line.StartsWith("vless://",StringComparison.OrdinalIgnoreCase)) continue;
            try {
                var node=Parse(line,sub.Name);
                var uri=new Uri(line);
                if(!IsNotice(node.Name)&&seen.Add($"{node.Name}|{uri.Host}:{uri.Port}")) result.Add(node);
            } catch(FormatException) { }
        }
        if(result.Count==0) throw new FormatException("В подписке нет поддерживаемых узлов VLESS TCP или WS.");
        return result.ToArray();
    }

    internal static Node[] ParseXraySubscription(string payload, string group, Func<string, string> saveConfig)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var candidates = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        var nodes = new List<Node>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in candidates) {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("outbounds", out var outbounds) ||
                outbounds.ValueKind != JsonValueKind.Array || outbounds.GetArrayLength() == 0)
                continue;
            string json = item.GetRawText();
            if (XrayConfig.FindProxyPort(item) is not int port) continue;
            string name = item.TryGetProperty("remarks", out var remarks) && remarks.ValueKind == JsonValueKind.String
                ? remarks.GetString()!.Trim() : "";
            if (IsNotice(name)) continue;
            if (name.Length == 0) name = group;
            string unique = name;
            for (int suffix = 2; !names.Add(unique); suffix++) unique = $"{name} ({suffix})";
            // Separate the subscribed primary proxy from ports used by Happ and standalone Xray.
            const int subscriptionPort = 10811;
            var config = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
            var proxy = config["inbounds"]!.AsArray().First(inbound =>
                inbound is System.Text.Json.Nodes.JsonObject entry &&
                entry["protocol"]?.ToString() is "mixed" or "socks" &&
                entry["listen"]?.ToString() == "127.0.0.1" &&
                entry["port"]?.ToString() == port.ToString(System.Globalization.CultureInfo.InvariantCulture))!;
            proxy["port"] = subscriptionPort;
            nodes.Add(new Node(unique, $"http://127.0.0.1:{subscriptionPort}", group, saveConfig(config.ToJsonString())));
        }
        if (nodes.Count == 0) throw new FormatException("В ответе подписки нет конфигов Xray с локальным прокси.");
        return nodes.ToArray();
    }
    public static async Task<long> Ping(Node node) {
        var uri=new Uri(node.Address);
        using var socket=new TcpClient();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var watch=Stopwatch.StartNew();
        await socket.ConnectAsync(uri.Host,uri.Port,timeout.Token);
        return watch.ElapsedMilliseconds;
    }

    public int ImportManta() {
        var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "com.mantaray","MantaRay","shared_preferences.json");
        if(!File.Exists(path)) throw new IOException("Профиль Manta Ray не найден.");
        using var preferences=JsonDocument.Parse(File.ReadAllText(path));
        if(!preferences.RootElement.TryGetProperty("flutter.settings_subscriptions",out var entry)) return 0;
        using var list=JsonDocument.Parse(entry.ValueKind==JsonValueKind.String ? entry.GetString()! : entry.GetRawText());
        int count=0;
        foreach(var item in list.RootElement.EnumerateArray()) {
            if(!item.TryGetProperty("url",out var link) || !Uri.TryCreate(link.GetString(),UriKind.Absolute,out var url)
                || url.Scheme is not ("http" or "https") || Subscriptions.Any(s=>s.Url==url.AbsoluteUri)) continue;
            var name=item.TryGetProperty("name",out var title) ? title.GetString() : null;
            Subscriptions.Add(new(UniqueName(name ?? "Manta Ray"),url.AbsoluteUri));
            count++;
        }
        Save();
        return count;
    }

    public string UniqueName(string name) {
        var candidate=name;
        for(int i=2;Subscriptions.Any(s=>s.Name==candidate);i++) candidate=$"{name} ({i})";
        return candidate;
    }
}
