using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeSplit;

public sealed record Profile(bool Enabled, string Server, string[] Apps, string[] Domains)
{
    private static readonly string[] ChatGptBaseDomains =
        ["chatgpt.com", "openai.com", "oaistatic.com", "oaiusercontent.com", "chatgpt.livekit.cloud"];
    internal static readonly string[] ChatGptDomains = [
        ..ChatGptBaseDomains, "cdn.openaimerge.com", "challenges.cloudflare.com",
        "cdn.workos.com", "forwarder.workos.com", "images.workoscdn.com", "setup.workos.com", "workos.imgix.net"
    ];

    public bool ProtectClaude { get; init; } = true;
    public bool ProtectChat { get; init; }
    // Keep Apps as the firewall block list so already installed services can read new profiles.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ListedApps { get; init; }

    public static Profile Initial => new(false, "socks5://127.0.0.1:10808", [],
        ["claude.ai", "anthropic.com"]);
    public bool MediaThroughVpn { get; init; }
    public bool CliProxy { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LocalProxyPort { get; init; }
    internal int XrayProxyPort => LocalProxyPort ?? UserXray.Port;
    public string Engine { get; init; } = "sing-box";
    public string? EngineConfig { get; init; }
    public string? EngineConfigId { get; init; }
    public string? Hwid { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OmitSubscriptionDeviceId { get; init; }
    public static string Folder => Path.Combine(OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tessera");
    public static string UserFile => Path.Combine(Folder,"profile.json");
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    [System.Text.Json.Serialization.JsonIgnore]
    public string Revision => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with {
        ListedApps = null, OmitSubscriptionDeviceId = false
    })));
    public static Profile Read(string path)
    {
        using var f = File.OpenRead(path);
        if (f.Length > 65536) throw new FormatException("Слишком большой профиль.");
        return SecretStore.Read(f).Validate();
    }

    public Profile Validate()
    {
        if (Apps is null || Domains is null || Apps.Length > 256 || ListedApps is { Length: > 256 } || Domains.Length > 512)
            throw new FormatException("Допускается до 256 приложений и 512 доменов.");
        if (string.IsNullOrWhiteSpace(Server) || Server.Length > 4096) throw new FormatException("Укажите сервер.");
        _ = Routing.Upstream(Server);
        if (LocalProxyPort is int port) {
            if (port is < 1 or > 65535)
                throw new FormatException("Введи порт прокси от 1 до 65535.");
            if (port is 18080 or 18081 or 24763)
                throw new FormatException("Этот порт зарезервирован для службы Tessera.");
            var upstream = new Uri(Server);
            if (Engine == "sing-box" && upstream.IsLoopback && upstream.Port == port)
                throw new FormatException("Выбери порт, отличный от порта вышестоящего прокси.");
        }
        if (Engine is not ("sing-box" or "xray"))
            throw new FormatException("Выберите sing-box или Xray.");
        if (Engine == "xray" && (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(EngineConfig)
                || !Path.IsPathFullyQualified(EngineConfig) || !XrayConfig.ValidId(EngineConfigId)))
            throw new FormatException("Выберите полный путь к конфигу Xray для Windows.");
        if (Hwid is not null && !Regex.IsMatch(Hwid, "\\A[0-9a-fA-F]{32}\\z"))
            throw new FormatException("Неверный идентификатор устройства.");
        foreach (var path in Apps.Concat(ListedApps ?? []))
            if (string.IsNullOrEmpty(path) || path.Length > 1024 || !Path.IsPathFullyQualified(path) ||
                !(OperatingSystem.IsWindows() ? path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) :
                path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
                throw new FormatException("Выберите полный путь к .exe или пакету .app.");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var blocked = Apps.Select(Path.GetFullPath).Distinct(comparer).ToArray();
        var result = this with {
            Domains = NormalizeDomains(Domains),
            Apps = blocked,
            ListedApps = ListedApps?.Select(Path.GetFullPath).Concat(blocked).Distinct(comparer).ToArray()
        };
        if (result.ListedApps is { Length: > 256 })
            throw new FormatException("Допускается до 256 приложений.");
        if (JsonSerializer.SerializeToUtf8Bytes(result, Json).Length > 65536)
            throw new FormatException("Слишком большой профиль.");
        return result;
    }

    internal static string[] NormalizeDomains(IEnumerable<string> rules)
    {
        var domains = rules.Select(Domain).ToHashSet(StringComparer.Ordinal);
        bool CoveredByParent(string domain) {
            for (int dot=domain.IndexOf('.'); dot>=0; dot=domain.IndexOf('.',dot+1))
                if (domains.Contains(domain[(dot+1)..])) return true;
            return false;
        }
        return domains.Where(domain => !CoveredByParent(domain)).ToArray();
    }

    public static string Domain(string value)
    {
        var name = (value ?? "").Trim().TrimEnd('.');
        if (name.StartsWith("*.")) name = name[2..];
        name = new IdnMapping().GetAscii(name).ToLowerInvariant();
        if (name.Length > 253 || IPAddress.TryParse(name, out _) ||
            !Regex.IsMatch(name, @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$"))
            throw new FormatException("Введите домен без протокола, порта и пути.");
        return name;
    }

    public Profile WithDeviceId() => Hwid is null
        ? this with { Hwid = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() }
        : this;

    internal Profile UpdateChatGptPreset()
    {
        if (!ChatGptBaseDomains.All(host => CoversDomain(Domains, host))) return this;
        var missing = ChatGptDomains.Where(host => !CoversDomain(Domains, host)).ToArray();
        return missing.Length == 0 ? this : (this with { Domains = [..Domains, ..missing] }).Validate();
    }

    internal static bool CoversDomain(IEnumerable<string> domains, string host) =>
        domains.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public static void Write(string path, string contents, bool privateFile = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows() && privateFile)
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(tmp, options)) stream.Write(Encoding.UTF8.GetBytes(contents));
            File.Move(tmp, path, true);
        } finally { File.Delete(tmp); }
    }
}
