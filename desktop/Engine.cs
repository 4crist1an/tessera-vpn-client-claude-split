using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeSplit;

record EngineStatus(string Message, string? Revision, DateTimeOffset Time, int PacPort=18080,
    int ProxyPort=10809, bool? UpstreamHealthy=null, string? Engine=null, string? Server=null,
    string? Probe=null, string? Error=null);
sealed class Engine(ILogger<Engine> logger) : BackgroundService
{
    public static string Root => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tessera")
        : "/Library/Application Support/Tessera";
    public static string StatusFile => Path.Combine(Root, "status.json");
    const string ProbeUrl = "https://cp.cloudflare.com/generate_204";
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly HttpClient api = new(new HttpClientHandler { UseProxy = false }) {
        BaseAddress = new Uri("http://127.0.0.1:24763/"), Timeout = TimeSpan.FromSeconds(4)
    };
    private Process? child;
    private int pacPort=18080, proxyPort=10809;
    private readonly StringBuilder childOutput = new();
    private string? lastDiagnostic;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var profilePath = File.ReadAllText(Path.Combine(Root, "profile-path.txt")).Trim();
        var config = Path.Combine(Root, "private", "engine.json");
        var singBox = Path.Combine(Root, OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box");
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var guard = OperatingSystem.IsWindows() ? new WindowsGuard() : null;
        bool? upstreamHealthy = null;
        DateTimeOffset nextProbe = DateTimeOffset.MinValue;
        (string Engine, string Config)? running = null;
        Profile? profile = null;
        string? probeError = null;
        pacPort = Available(18080,18081);
        HttpClient? network = null;
        var pac = PacServer.Serve(() => Profile.Read(profilePath),pacPort,() => Volatile.Read(ref proxyPort),token);
        try {
            while (!token.IsCancellationRequested) {
                try {
                    profile = Profile.Read(profilePath);
                    if (OperatingSystem.IsWindows()) guard!.Sync(profile, profilePath);
                    if (pac.IsFaulted) throw new IOException("Порт PAC занят.");
                    if (!profile.Enabled) {
                        if (child is { HasExited: false }) { child.Kill(true); await child.WaitForExitAsync(token); }
                        child?.Dispose();
                        child = null;
                        running = null;
                        Report("VPN выключен",profile);
                        await Task.Delay(2000,token);
                        continue;
                    }
                    bool xray = profile.Engine == "xray";
                    var target = (profile.Engine, xray ? XrayConfig.Installed(profile.EngineConfigId!) : profile.Server);
                    if (child is { HasExited: true }) {
                        child.WaitForExit();
                        int exit = child.ExitCode;
                        child.Dispose();
                        child = null;
                        CaptureFailure(exit);
                        throw new IOException($"Движок не запустился или завершился (код {exit}).");
                    }
                    if (child is null || running != target) {
                        upstreamHealthy = null; nextProbe = DateTimeOffset.MinValue;
                        var binary = xray ? XrayConfig.Binary : singBox;
                        var source = xray ? target.Item2 : config;
                        int requestedPort = xray ? XrayConfig.ProxyPort(XrayConfig.Read(source)) : 10809;
                        if (child is { HasExited: false }) {
                            Report("Применяются новые правила", null);
                            child.Kill(true);
                            await child.WaitForExitAsync(token);
                        }
                        child?.Dispose();
                        child = null;
                        if (xray) EnsureFree(requestedPort);
                        else requestedPort = Available(10809,10810);
                        if (!xray) Profile.Write(config, Routing.Config(profile, secret, requestedPort), true);
                        lock (childOutput) childOutput.Clear();
                        var start = StartInfo(binary, xray ? ["run", "-config", source] : ["run", "-c", source]);
                        child = Process.Start(start) ?? throw new IOException("Движок не запустился.");
                        child.ErrorDataReceived += RecordOutput;
                        child.OutputDataReceived += RecordOutput;
                        child.BeginErrorReadLine();
                        child.BeginOutputReadLine();
                        running = target;
                        Volatile.Write(ref proxyPort, requestedPort);
                        network?.Dispose();
                        network = new HttpClient(new HttpClientHandler {
                            Proxy = new System.Net.WebProxy("127.0.0.1", requestedPort),
                            AllowAutoRedirect = false
                        }) { Timeout = TimeSpan.FromSeconds(5) };
                    }
                    if (!xray) {
                        using var ping = await api.GetAsync("version", token);
                        ping.EnsureSuccessStatusCode();
                        File.Delete(config);
                    }
                    if (DateTimeOffset.UtcNow >= nextProbe) {
                        probeError = await Probe(network!, token);
                        upstreamHealthy = probeError is null;
                        nextProbe = DateTimeOffset.UtcNow.AddSeconds(upstreamHealthy == true ? 20 : 8);
                    }
                    Report(upstreamHealthy == true ? "Запрос через сервер прошёл"
                        : "Проверочный запрос через прокси не прошёл", profile, upstreamHealthy, probeError);
                } catch (Exception ex) when (!token.IsCancellationRequested) {
                    Report("Движок недоступен или не подтвердил правила", profile, false, ex.Message, ready: false);
                }
                await Task.Delay(2000, token);
            }
        } finally {
            if (child is { HasExited: false }) { child.Kill(true); await child.WaitForExitAsync(); }
            child?.Dispose();
            api.Dispose();
            network?.Dispose();
            File.Delete(config);
            Report("Служба остановлена", null);
        }
    }

    static ProcessStartInfo StartInfo(string binary, string[] arguments)
    {
        var info = new ProcessStartInfo(binary) {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(binary)!,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    static void EnsureFree(int port)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (System.Net.Sockets.SocketException) { throw new IOException($"Локальный порт Xray {port} занят."); }
    }

    void RecordOutput(object sender, DataReceivedEventArgs args)
    {
        if (args.Data is not { Length: > 0 } line) return;
        lock (childOutput) {
            childOutput.AppendLine(line[..Math.Min(line.Length, 2000)]);
            if (childOutput.Length > 8192) childOutput.Remove(0, childOutput.Length - 8192);
        }
    }

    void CaptureFailure(int exitCode)
    {
        lock (childOutput)
            Profile.Write(Path.Combine(Root, "private", "engine-start.log"),
                $"{DateTimeOffset.Now:O} · движок не запустился · код {exitCode}\n{childOutput}", true);
    }

    static int Available(int first,int backup) {
        using var listener=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,first);
        try { listener.Start(); return first; }
        catch(System.Net.Sockets.SocketException) { return backup; }
    }

    internal static async Task<bool> CheckUpstream(HttpClient network, CancellationToken token) =>
        await Probe(network, token) is null;

    static async Task<string?> Probe(HttpClient network, CancellationToken token) {
        try {
            using var response = await network.GetAsync(ProbeUrl,
                HttpCompletionOption.ResponseHeadersRead, token);
            return response.StatusCode == System.Net.HttpStatusCode.NoContent ? null : $"HTTP {(int)response.StatusCode}";
        } catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException) {
            return ex is HttpRequestException ? ex.Message : "Истекло время ожидания.";
        }
    }

    void Report(string message, Profile? profile, bool? healthy = null, string? error = null, bool ready = true)
    {
        string? server = profile?.Engine == "xray" ? $"127.0.0.1:{proxyPort}"
            : Uri.TryCreate(profile?.Server, UriKind.Absolute, out var address) ? $"{address.Host}:{address.Port}" : null;
        var status = new EngineStatus(message, ready ? profile?.Revision : null, DateTimeOffset.UtcNow,
            pacPort, proxyPort, healthy, profile?.Engine, server, ProbeUrl, error);
        string diagnostic = $"движок: {status.Engine} · сервер: {server} · проверка: {ProbeUrl} · ошибка: {error ?? "—"}";
        if (diagnostic != lastDiagnostic) {
            if (error is null) logger.LogInformation("{Diagnostic}", diagnostic);
            else logger.LogWarning("{Diagnostic}", diagnostic);
            lastDiagnostic = diagnostic;
        }
        Profile.Write(StatusFile, JsonSerializer.Serialize(status));
    }
}
