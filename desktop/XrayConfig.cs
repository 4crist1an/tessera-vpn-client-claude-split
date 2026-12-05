using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClaudeSplit;

internal static class XrayConfig
{
    public const string BinaryHash = "1CA7A2CF61BA2C5D20B21A80D405B57933939751081CB289F07BD8DDF7CC3185";
    public static bool ValidId(string? id) => id is { Length: 64 } && id.All(Uri.IsHexDigit);
    public static string Installed(string id) => Path.Combine(Engine.Root, "private", $"xray-{id}.json");
    public static string Binary => Path.Combine(Engine.Root, "app", "xray.exe");

    public static int ProxyPort(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
        return FindProxyPort(document.RootElement)
            ?? throw new FormatException("Конфиг Xray должен содержать mixed или socks inbound на 127.0.0.1 с числовым портом.");
    }

    internal static int? FindProxyPort(JsonElement config)
    {
        if (config.ValueKind == JsonValueKind.Object &&
            config.TryGetProperty("inbounds", out var inbounds) &&
            inbounds.ValueKind == JsonValueKind.Array) {
            foreach (var inbound in inbounds.EnumerateArray()) {
                if (inbound.ValueKind != JsonValueKind.Object ||
                    !inbound.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.String ||
                    protocol.GetString() is not ("mixed" or "socks") ||
                    !inbound.TryGetProperty("listen", out var ip) || ip.ValueKind != JsonValueKind.String || ip.GetString() != "127.0.0.1" ||
                    !inbound.TryGetProperty("port", out var port) || port.ValueKind != JsonValueKind.Number ||
                    !port.TryGetInt32(out int value) || value is < 1 or > 65535)
                    continue;
                return value;
            }
        }
        return null;
    }

    public static string Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 2 * 1024 * 1024) throw new FormatException("Конфиг Xray превышает 2 МБ.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string SaveSubscription(string json)
    {
        string hash = Id(json);
        string path = Path.Combine(Profile.Folder, "xray-subscriptions", $"{hash}.json");
        if (OperatingSystem.IsWindows()) SecretStore.LockDirectory();
        Profile.Write(path, json, true);
        return path;
    }

    public static string Id(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}
