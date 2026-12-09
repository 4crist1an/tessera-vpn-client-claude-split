using System.Text.Json;
using Avalonia.Threading;

namespace ClaudeSplit;

internal sealed class ConnectionRuntime : IDisposable
{
    internal sealed record Status(string Title, ConnectionGlyph.Phase Phase, string Details, int? Port = null);

    private readonly UserXray xray = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private string? pacRevision;
    private Guid pacToken = Guid.NewGuid();
    private bool wasHealthy;
    private string? lastDiagnostic;

    internal Profile Saved { get; private set; } = Profile.Initial;
    internal string? ProfileError { get; }
    internal bool Upgrade { get; private set; }
    internal bool ServiceStopped { get; private set; }
    internal bool ShowInstall { get; private set; }
    internal Status Current { get; private set; } = new("VPN выключен", ConnectionGlyph.Phase.Off, "");
    internal string Log => string.Join(Environment.NewLine + Environment.NewLine, entries);
    internal event Action? Changed;
    internal event Action? LogChanged;
    private readonly Queue<string> entries = new();

    internal ConnectionRuntime() {
        try {
            if (File.Exists(Profile.UserFile)) Saved = Profile.Read(Profile.UserFile);
            else {
                var previous = Path.Combine(Path.GetDirectoryName(Profile.Folder)!, "ClaudeSplitDesktop", "profile.json");
                if (File.Exists(previous)) Saved = Profile.Read(previous);
            }
            var updated = Saved.WithDeviceId().UpdateChatGptPreset();
            if (!ReferenceEquals(updated, Saved)) {
                SecretStore.Save(updated);
                Saved = updated;
            }
        } catch (Exception e) { ProfileError = "Ошибка чтения или открытия профиля: " + e.Message; }
        Refresh();
        timer.Tick += (_, _) => Refresh();
        timer.Start();
    }

    internal void Save(Profile candidate) {
        if (ProfileError is not null) throw new IOException(ProfileError);
        var updated = candidate.Validate();
        SecretStore.Save(updated);
        Saved = updated;
        Refresh();
    }

    internal void Refresh() {
        Current = ReadStatus();
        if (Current.Details != lastDiagnostic) {
            lastDiagnostic = Current.Details;
            if (!string.IsNullOrEmpty(Current.Details)) AppendLog(Current.Details);
        }
        Changed?.Invoke();
    }

    internal void AppendLog(string detail) {
        entries.Enqueue($"[{DateTime.Now:HH:mm:ss}] {detail}");
        if (entries.Count > 80) entries.Dequeue();
        LogChanged?.Invoke();
    }

    private Status ReadStatus() {
        Upgrade = Installer.RequiresServiceUpgrade;
        bool registered = Installer.Registered;
        ServiceStopped = OperatingSystem.IsWindows() && registered && WindowsBackground.ServiceStopped;
        ShowInstall = Upgrade || ServiceStopped || (Installer.Packaged && !registered);
        if (OperatingSystem.IsWindows()) xray.Sync(Saved, registered && !ShowInstall && ProfileError is null);
        if (OperatingSystem.IsWindows() && !Saved.Enabled && pacRevision != Saved.Revision) {
            try { PacServer.Apply(Saved, false); pacRevision = Saved.Revision; } catch (UnauthorizedAccessException) { }
        }
        if (ShowInstall) {
            wasHealthy = false;
            return new(Upgrade ? "Доступно обновление службы"
                : ServiceStopped ? "Служба остановлена" : "Требуется установка службы",
                ConnectionGlyph.Phase.Off, "Windows запросит подтверждение.");
        }
        if (Saved.Enabled && Saved.Engine == "xray" && !xray.IsRunning && xray.Error is { } xrayError) {
            wasHealthy = false;
            return new("Ошибка запуска Xray", ConnectionGlyph.Phase.Error, xrayError);
        }
        try {
            var status = JsonSerializer.Deserialize<EngineStatus>(File.ReadAllText(Engine.StatusFile));
            bool fresh = status is not null && DateTimeOffset.UtcNow - status.Time <= TimeSpan.FromSeconds(12);
            bool healthy = Saved.Enabled && fresh && status!.UpstreamHealthy == true && status.Revision == Saved.Revision;
            if (healthy && !wasHealthy) pacToken = Guid.NewGuid();
            wasHealthy = healthy;
            if (!fresh) return new("Служба недоступна", ConnectionGlyph.Phase.Error, "Нет связи со службой · защита не подтверждена");
            if (status!.Revision is null) return status.UpstreamHealthy == false
                ? new("Ошибка подключения", ConnectionGlyph.Phase.Error, Describe(status))
                : new("Подключение…", ConnectionGlyph.Phase.Waiting, Describe(status));
            if (status.Revision != Saved.Revision)
                return new("Применяем правила…", ConnectionGlyph.Phase.Waiting, "Служба загружает сохранённый профиль.");
            if (!Saved.Enabled) return new("VPN выключен", ConnectionGlyph.Phase.Off, Describe(status));
            var pacKey = $"{Saved.Revision}/{status.PacPort}/{status.ProxyPort}/{pacToken:N}";
            if (OperatingSystem.IsWindows() && pacRevision != pacKey) {
                PacServer.Apply(Saved, true, status.PacPort, status.ProxyPort, pacToken);
                pacRevision = pacKey;
            }
            var details = Describe(status);
            if (Saved.Engine == "xray" && xray.Error is { } error) details += "\nXray · " + error;
            return status.UpstreamHealthy switch {
                true => new("VPN подключён", ConnectionGlyph.Phase.Ready, details, status.ProxyPort),
                false => new("Ошибка подключения", ConnectionGlyph.Phase.Error, details, status.ProxyPort),
                _ => new("Проверяем подключение…", ConnectionGlyph.Phase.Waiting, details, status.ProxyPort)
            };
        } catch (Exception ex) {
            wasHealthy = false;
            return new("Служба недоступна", ConnectionGlyph.Phase.Error, ex.Message);
        }
    }

    private static string Describe(EngineStatus status) => status.Engine is null ? status.Message
        : $"{status.Message}\nдвижок: {status.Engine} · сервер: {status.Server ?? "—"} · проверка: {status.Probe} · ошибка: {status.Error ?? "—"}";

    public void Dispose() {
        timer.Stop();
        xray.Dispose();
    }
}
