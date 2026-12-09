using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace ClaudeSplit;

// Provider configurations run with the interactive user's permissions.
internal sealed class UserXray : IDisposable
{
    public const int Port = 10811;
    private Process? process;
    private string? configPath, configId;
    private int proxyPort;
    private DateTimeOffset retryAfter;
    public string? Error { get; private set; }
    public bool IsRunning => process is { HasExited: false };

    public void Sync(Profile profile, bool serviceReady)
    {
        if (!serviceReady || !profile.Enabled || profile.Engine != "xray") {
            Dispose();
            return;
        }
        bool sameConfig = configId == profile.EngineConfigId && proxyPort == profile.XrayProxyPort;
        if (sameConfig && process is { HasExited: false }) return;
        if (sameConfig && DateTimeOffset.UtcNow < retryAfter) return;
        int? exitCode = sameConfig && process is { HasExited: true }
            ? process.ExitCode : null;
        Dispose();
        configId = profile.EngineConfigId;
        proxyPort = profile.XrayProxyPort;
        retryAfter = DateTimeOffset.UtcNow.AddSeconds(12);
        try {
            string json = XrayConfig.Read(profile.EngineConfig!);
            if (XrayConfig.Id(json) != configId) throw new IOException("Конфиг изменился. Выберите узел ещё раз.");
            (process, configPath) = Start(json, proxyPort);
            if (exitCode is int code) Error = $"Xray завершился с кодом {code}. Выполняется повторный запуск.";
        } catch (Exception ex) { Error = ex.Message; }
    }

    public void Dispose()
    {
        if (process is not null) {
            if (!process.HasExited) { process.Kill(true); process.WaitForExit(2000); }
            process.Dispose();
        }
        process = null;
        if (configPath is not null) File.Delete(configPath);
        configPath = null;
        configId = null;
        Error = null;
    }

    public static async Task<long?> Test(string config, CancellationToken token)
    {
        var (process, file) = Start(config, null);
        int port = XrayConfig.ProxyPort(XrayConfig.Read(file));
        using (process)
        try {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!process.HasExited) {
                using var ready = new TcpClient();
                try { await ready.ConnectAsync(IPAddress.Loopback, port, timeout.Token); break; }
                catch (SocketException) { await Task.Delay(150, timeout.Token); }
            }
            if (process.HasExited) return null;
            using var web = Engine.ProbeClient(port, TimeSpan.FromSeconds(12));
            var watch = Stopwatch.StartNew();
            return await Engine.CheckUpstream(web, timeout.Token) ? watch.ElapsedMilliseconds : null;
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        finally {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            File.Delete(file);
        }
    }

    private static (Process, string) Start(string json, int? activePort)
    {
        int primaryPort = XrayConfig.ProxyPort(json);
        var config = JsonNode.Parse(json, documentOptions: new() {
            AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip
        })!.AsObject();
        bool primaryAssigned = false;
        var leases = new List<TcpListener>();
        try {
            foreach (var inbound in config["inbounds"]!.AsArray()) {
                if (inbound is not JsonObject item || item["listen"]?.ToString() != "127.0.0.1" ||
                    item["port"] is not JsonValue value || !value.TryGetValue<int>(out int original))
                    throw new FormatException("Xray требует локальные входы IPv4 с числовыми портами.");
                string? protocol = item["protocol"]?.ToString();
                if (protocol == "tun") throw new FormatException("Клиент использует только прокси-входы Xray.");
                bool primary = !primaryAssigned && original == primaryPort && protocol is "socks" or "mixed";
                if (primary) primaryAssigned = true;
                var lease = new TcpListener(IPAddress.Loopback, primary ? activePort ?? 0 : 0);
                try { lease.Start(); }
                catch (SocketException ex) when (primary && activePort is int port) {
                    throw new IOException($"Локальный порт прокси {port} недоступен.", ex);
                }
                leases.Add(lease);
                item["port"] = ((IPEndPoint)lease.LocalEndpoint).Port;
            }
            var binary = File.Exists(XrayConfig.Binary) ? XrayConfig.Binary : Path.Combine(AppContext.BaseDirectory, "xray.exe");
            string file = Path.Combine(Profile.Folder, "xray-runtime", $"{Guid.NewGuid():N}.json");
            Profile.Write(file, config.ToJsonString(), true);
            foreach (var lease in leases) lease.Stop();
            try {
                var info = new ProcessStartInfo(binary) {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(binary)!,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "run", "-config", file }
                };
                var child = Process.Start(info) ?? throw new IOException("Xray не запустился.");
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
                return (child, file);
            } catch { File.Delete(file); throw; }
        } finally { foreach (var lease in leases) lease.Stop(); }
    }
}
