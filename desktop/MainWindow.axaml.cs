using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace ClaudeSplit;

public sealed record AppEntry(string Path)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public bool Protect { get; set; }
}

public partial class MainWindow : Window
{
    private Profile saved = Profile.Initial;
    private string connectionDiagnostic = "";
    private readonly Queue<string> connectionLog = new();
    private TextBox? openLog;
    private readonly UserXray userXray = new();
    private string? profileLoadError;
    private bool xrayConfigNeedsImport;
    private string? pacRevision;
    private Guid pacRefreshToken = Guid.NewGuid();
    private bool proxyWasHealthy;
    private readonly ObservableCollection<AppEntry> apps = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    public MainWindow() {
        InitializeComponent();
        try {
            if (File.Exists(Profile.UserFile)) saved = Profile.Read(Profile.UserFile);
            else {
                var previous = Path.Combine(Path.GetDirectoryName(Profile.Folder)!, "ClaudeSplitDesktop", "profile.json");
                if (File.Exists(previous)) saved = Profile.Read(previous);
            }
            var updated = saved.WithDeviceId().UpdateChatGptPreset();
            if (!ReferenceEquals(updated, saved)) {
                SecretStore.Save(updated);
                saved = updated;
            }
        } catch (Exception e) { profileLoadError = "Ошибка чтения или открытия профиля: " + e.Message; }
        foreach (var app in saved.ListedApps ?? saved.Apps)
            apps.Add(new AppEntry(app) { Protect = saved.Apps.Contains(app, StringComparer.OrdinalIgnoreCase) });
        AppsList.ItemsSource = apps;
        ProtectionAppsList.ItemsSource = apps;
        EngineOptions.IsVisible = OperatingSystem.IsWindows();
        LoadEngineOptions();
        EnginePicker.SelectionChanged += (_, _) => {
            XrayConfigPanel.IsVisible = EnginePicker.SelectedIndex == 1;
            UpdateDraft();
        };
        XrayConfigPath.TextChanged += (_, _) => UpdateDraft();
        LoadDomains();
        Refresh();
        ProtectionNote.Text = OperatingSystem.IsMacOS()
            ? "На Mac блокировка действует, пока работает служба. При её перезапуске возможен прямой выход."
            : "Служба создаёт правила брандмауэра для обнаруженных файлов Claude и выбранных приложений.";
        DomainBox.TextChanged += (_, _) => UpdateDraft();
        apps.CollectionChanged += (_, _) => UpdateDraft();
        Lookup.TextChanged += (_, _) => UpdatePreview();
        UpdateDraft();
        foreach (var (box, _) in Presets()) box.IsCheckedChanged += (_, _) => UpdateDraft();
        Startup.IsVisible = NavZapret.IsVisible = OperatingSystem.IsWindows();
        if (OperatingSystem.IsWindows()) {
            Startup.IsChecked = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("Tessera") != null;
            Startup.IsEnabled = Installer.Registered || Installer.Packaged;
        }
        GuardOptions.IsVisible = OperatingSystem.IsWindows();
        ClaudeGuard.IsChecked = saved.ProtectClaude;
        ChatGuard.IsChecked = saved.ProtectChat;
        ClaudeGuard.IsCheckedChanged += (_,_) => UpdateDraft();
        ChatGuard.IsCheckedChanged += (_,_) => UpdateDraft();
        if (OperatingSystem.IsWindows()) InspectGuard(null,new RoutedEventArgs());
        UpdateDraft();
        timer.Tick += (_, _) => Refresh();
        timer.Start(); InitFeatures();
        Closed += (_, _) => { timer.Stop(); userXray.Dispose(); };
    }
    private async void InstallClick(object? sender, RoutedEventArgs args) {
        InstallButton.IsEnabled = false;
        try {
            bool isUpgrade=Installer.RequiresServiceUpgrade;
            await Installer.InstallAsync();
            if (!isUpgrade && OperatingSystem.IsWindows()) Startup.IsChecked = true;
            Feedback.Text = "Служба установлена";
        } catch (Exception e) { Feedback.Text = e.Message; }
        finally { InstallButton.IsEnabled = true; Refresh(); }
    }

    private void Refresh() {
        if (OperatingSystem.IsWindows()) {
            Startup.IsEnabled = Installer.Registered || Installer.Packaged;
            var state=ZapretRelease.ProcessState();
            var core=ZapretRelease.Core(ZapretRelease.Root);
            ZapStatus.Text=state.Own ? $"Работает ядро Tessera · {core}"
                : state.External ? "Работает другая установка zapret"
                : core!=null ? $"Ядро {core} готово к запуску" : "Пакет Flowseal не установлен";
        }
        var upgrade=Installer.RequiresServiceUpgrade;
        if (OperatingSystem.IsWindows()) userXray.Sync(saved, Installer.Registered && !upgrade && profileLoadError is null);
        InstallButton.Content=upgrade ? "Обновить службу" : "Установить службу";
        InstallButton.IsVisible = upgrade || (Installer.Packaged && !Installer.Registered);
        Toggle.IsVisible = !InstallButton.IsVisible;
        Toggle.IsEnabled = profileLoadError is null;
        var server = new Uri(saved.Server);
        var selectedName = catalog.Nodes.FirstOrDefault(IsCurrentNode)?.Name;
        Endpoint.Text = selectedName ?? (saved.Engine == "xray"
            ? "Внешний профиль Xray"
            : $"{server.Host}:{server.Port}");
        ConfigureTelegram.IsEnabled=CopyAppProxy.IsEnabled=false;
        Toggle.Content = saved.Enabled ? "Выключить VPN" : "Включить VPN";
        if (OperatingSystem.IsWindows() && !saved.Enabled && pacRevision != saved.Revision) {
            try { PacServer.Apply(saved,false); pacRevision=saved.Revision; } catch (UnauthorizedAccessException) { }
        }
        if (InstallButton.IsVisible) {
            proxyWasHealthy = false;
            ShowConnection(upgrade ? "Доступно обновление службы" : "Требуется установка службы",
                ConnectionGlyph.Phase.Off, "Windows запросит подтверждение.");
            return;
        }
        try {
            var status = JsonSerializer.Deserialize<EngineStatus>(File.ReadAllText(Engine.StatusFile));
            bool proxyHealthy = saved.Enabled && status is { UpstreamHealthy: true } &&
                status.Revision == saved.Revision && DateTimeOffset.UtcNow - status.Time <= TimeSpan.FromSeconds(12);
            if (proxyHealthy && !proxyWasHealthy) pacRefreshToken = Guid.NewGuid();
            proxyWasHealthy = proxyHealthy;
            if (status == null || DateTimeOffset.UtcNow - status.Time > TimeSpan.FromSeconds(12)) {
                ShowConnection("Служба недоступна", ConnectionGlyph.Phase.Error, "Нет связи со службой · защита не подтверждена");
            } else if (status.Revision is null) {
                bool failed = status.UpstreamHealthy == false;
                ShowConnection(failed ? "Ошибка подключения" : "Подключение…",
                    failed ? ConnectionGlyph.Phase.Error : ConnectionGlyph.Phase.Waiting, StatusDetail(status));
            }
            else if (status.Revision != saved.Revision) {
                ShowConnection("Применяем правила…", ConnectionGlyph.Phase.Waiting, "Служба загружает сохранённый профиль.");
            } else {
                var pacKey=$"{saved.Revision}/{status.PacPort}/{status.ProxyPort}/{pacRefreshToken:N}";
                if (OperatingSystem.IsWindows() && saved.Enabled && pacRevision!=pacKey) {
                    PacServer.Apply(saved,true,status.PacPort,status.ProxyPort,pacRefreshToken); pacRevision=pacKey;
                }
                if (saved.Enabled) {
                    localProxyPort = status.ProxyPort;
                    ConfigureTelegram.IsEnabled = CopyAppProxy.IsEnabled = true;
                }
                string detail = StatusDetail(status);
                if (saved.Engine == "xray" && userXray.Error is { } localError)
                    detail += "\nXray · " + localError;
                var (title, phase) = (!saved.Enabled, status.UpstreamHealthy) switch {
                    (true, _) => ("VPN выключен", ConnectionGlyph.Phase.Off),
                    (_, true) => ("VPN подключён", ConnectionGlyph.Phase.Ready),
                    (_, false) => ("Ошибка подключения", ConnectionGlyph.Phase.Error),
                    _ => ("Проверяем подключение…", ConnectionGlyph.Phase.Waiting)
                };
                ShowConnection(title, phase, detail);
            }
        } catch (Exception ex) {
            proxyWasHealthy = false;
            ShowConnection("Служба недоступна", ConnectionGlyph.Phase.Error, ex.Message);
        }
    }

    private void ShowConnection(string title, ConnectionGlyph.Phase phase, string detail)
    {
        ConnectionTitle.Text = title;
        StatusGlyph.Update(phase);
        if (!string.IsNullOrWhiteSpace(Endpoint.Text))
            detail = $"{detail}\nУзел · {Endpoint.Text}";
        if (connectionDiagnostic == detail) return;
        connectionDiagnostic = detail;
        ToolTip.SetTip(StatusCard, detail);
        AppendConnectionLog(detail);
    }

    private void AppendConnectionLog(string detail)
    {
        connectionLog.Enqueue($"[{DateTime.Now:HH:mm:ss}] {detail}");
        if (connectionLog.Count > 80) connectionLog.Dequeue();
        if (openLog is not null) openLog.Text = ConnectionLogText();
    }

    private string ConnectionLogText() => string.Join(Environment.NewLine + Environment.NewLine, connectionLog);

    private async void OpenConnectionLogs(object? sender, RoutedEventArgs args)
    {
        var log = new TextBox {
            Text = ConnectionLogText(), IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas"),
            Background = (IBrush)Resources["TesseraInput"]!,
            BorderBrush = (IBrush)Resources["TesseraInputBorder"]!,
            SelectionBrush = (IBrush)Resources["TesseraSelection"]!,
            SelectionForegroundBrush = (IBrush)Resources["TesseraSelectionText"]!,
            CornerRadius = new Avalonia.CornerRadius(9),
            Padding = new Avalonia.Thickness(12)
        };
        Avalonia.Automation.AutomationProperties.SetName(log, "Журнал подключения");
        var copy = DialogButton("Скопировать");
        var diagnose = DialogButton("Проверить узел");
        diagnose.IsEnabled = CanCopyProxy;
        var close = DialogButton("Закрыть");
        close.IsCancel = true;
        var actions = new StackPanel {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Children = { diagnose, copy, close }
        };
        var layout = new Grid {
            Margin = new Avalonia.Thickness(16), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 12,
            Children = { log, actions }
        };
        Grid.SetRow(actions, 1);
        var window = CreateThemedDialog("Логи подключения");
        window.Width = 690;
        window.Height = 410;
        window.MinWidth = 390;
        window.MinHeight = 250;
        window.Content = layout;
        close.Click += (_, _) => window.Close();
        diagnose.Click += async (_, _) => {
            diagnose.IsEnabled = false;
            string node = Endpoint.Text ?? "Текущее подключение";
            AppendConnectionLog($"Проверка · {node}\n{await ConnectionProbe.Trace(localProxyPort)}");
            diagnose.IsEnabled = CanCopyProxy;
        };
        copy.Click += async (_, _) => {
            if (window.Clipboard is { } clipboard) await clipboard.SetTextAsync(log.Text ?? "");
        };
        openLog = log;
        try { await window.ShowDialog(this); }
        finally { openLog = null; }
    }

    internal bool VpnEnabled => saved.Enabled;
    internal bool CanToggleFromTray => Toggle.IsVisible && Toggle.IsEnabled;
    internal bool CanCopyProxy => CopyAppProxy.IsEnabled;
    internal void ToggleFromTray() => ToggleClick(null, new RoutedEventArgs());
    internal void ShowLogsFromTray() => OpenConnectionLogs(null, new RoutedEventArgs());
    internal void CopyProxyFromTray() => CopyAppProxyAddress(null, new RoutedEventArgs());

    private bool IsCurrentNode(Node node) => saved.Engine == "xray"
        ? node.XrayConfigPath is not null && string.Equals(node.XrayConfigPath, saved.EngineConfig, StringComparison.OrdinalIgnoreCase)
        : node.XrayConfigPath is null && node.Address == saved.Server;

    private static string StatusDetail(EngineStatus status) => status.Engine is null ? status.Message
        : $"{status.Message}\nдвижок: {status.Engine} · сервер: {status.Server ?? "—"} · проверка: {status.Probe} · ошибка: {status.Error ?? "—"}";

    private void LoadEngineOptions() {
        EnginePicker.SelectedIndex = saved.Engine == "xray" ? 1 : 0;
        XrayConfigPanel.IsVisible = EnginePicker.SelectedIndex == 1;
        XrayConfigPath.Text = saved.EngineConfig;
    }

    private async void PickXrayConfig(object? sender, RoutedEventArgs args) {
        var files = await StorageProvider.OpenFilePickerAsync(new() {
            Title = "Выберите конфиг Xray", AllowMultiple = false,
            FileTypeFilter = [new("Конфигурация Xray") { Patterns = ["*.json"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
        xrayConfigNeedsImport = true;
        XrayConfigPath.Text = path;
        UpdateDraft();
    }
    private int localProxyPort;
    private async void CopyAppProxyAddress(object? sender, RoutedEventArgs e) {
        if (!CopyAppProxy.IsEnabled || Clipboard is not { } clipboard) return;
        var address = $"127.0.0.1:{localProxyPort}";
        await clipboard.SetTextAsync(address);
        bool spotify = AppsList.SelectedItem is AppEntry row && row.Name.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase);
        Feedback.Text = spotify ? $"Скопировано {address}. В Spotify открой Edit → Preferences → Proxy и укажи адрес в полях HTTP."
            : $"Скопировано {address}. Укажи его в настройках SOCKS5 или HTTP приложения.";
    }
    private void OpenTelegramProxy(object? sender, RoutedEventArgs e) {
        if(!ConfigureTelegram.IsEnabled) return;
        try {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                $"tg://socks?server=127.0.0.1&port={localProxyPort}") { UseShellExecute=true })?.Dispose();
        } catch (Exception) { Feedback.Text="Открой настройки прокси в Telegram и введи адрес SOCKS5 из панели подключения."; }
    }
    private async void PickApp(object? sender, RoutedEventArgs args) {
        try {
            var files = await StorageProvider.OpenFilePickerAsync(new() {
                Title = "Выберите приложение", AllowMultiple = true,
                FileTypeFilter = [ OperatingSystem.IsMacOS() ?
                    new("Приложения Mac") { AppleUniformTypeIdentifiers = ["com.apple.application-bundle"] } :
                    new("Программы Windows") { Patterns = ["*.exe"] } ]
            });
            foreach (var file in files) {
                var path = file.TryGetLocalPath()?.TrimEnd(Path.DirectorySeparatorChar);
                if (path != null && !apps.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))) apps.Add(new(path));
            }
        } catch (Exception e) { Feedback.Text = e.Message; }
    }
    private void AppProtectionChanged(object? sender, RoutedEventArgs e) {
        if (sender is CheckBox { DataContext: AppEntry row } box) row.Protect = box.IsChecked == true;
        UpdateDraft();
    }
    private void RemoveApp(object? sender, RoutedEventArgs args) {
        if (AppsList.SelectedItem is AppEntry entry) apps.Remove(entry);
    }
    private void AppSelectionChanged(object? sender, SelectionChangedEventArgs args) =>
        RemoveButton.IsEnabled = AppsList.SelectedItem is AppEntry;

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private (CheckBox Box,string[] Domains)[] Presets() => [
        (ClaudeSites, ["claude.ai","anthropic.com"]),
        (ChatSites, Profile.ChatGptDomains),
        (GeminiSites, ["gemini.google.com","generativelanguage.googleapis.com"])];

    private void LoadDomains() {
        var remaining = saved.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (box, domains) in Presets()) {
            box.IsChecked = domains.All(host => Profile.CoversDomain(remaining, host));
            if (box.IsChecked == true) remaining.ExceptWith(domains);
        }
        DomainBox.Text = string.Join(Environment.NewLine,remaining);
    }

    private void StartupClick(object? sender, RoutedEventArgs args) {
        if (!OperatingSystem.IsWindows()) return;
        try {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            var executable = Installer.Registered ? Path.Combine(Engine.Root,"app","Tessera.exe") : Environment.ProcessPath;
            if (Startup.IsChecked == true) key.SetValue("Tessera", $"\"{executable}\" --tray");
            else key.DeleteValue("Tessera",false);
        } catch (Exception e) { Startup.IsChecked = Startup.IsChecked != true; Feedback.Text = e.Message; }
    }

    private async void ZapClick(object? sender, RoutedEventArgs args) {
        if(!OperatingSystem.IsWindows()) return;
        StartZap.IsEnabled=StopZap.IsEnabled=false;
        try {
            if(sender==StartZap) {
                if(ZapPreset.SelectedItem is not string preset) {
                    ZapDetails.Text="Скачай пакет Flowseal и выбери пресет.";
                    return;
                }
                var existing=ZapretRelease.ProcessState();
                if(existing.External) { ZapDetails.Text="Работает другая установка zapret. Заверши её перед запуском пресета Tessera."; return; }
                if(existing.Own) await StopOwnedZapret();
                ZapretRelease.Start(preset);
                for(int i=0;i<30;i++) {
                    if(ZapretRelease.ProcessState().Own) {
                        Profile.Write(Path.Combine(Profile.Folder,"preset.txt"),preset,true);
                        ZapDetails.Text=$"Активный пресет · {preset}";
                        return;
                    }
                    await Task.Delay(350);
                }
                ZapDetails.Text="Ядро не подтвердило запуск. Журнал Flowseal: "+Path.Combine(ZapretRelease.Root,"launch.log");
            } else {
                await StopOwnedZapret();
                ZapDetails.Text=ZapretRelease.ProcessState().Own ? "Ядро всё ещё активно." : "Ядро Tessera остановлено.";
            }
        } catch(Exception e) { ZapDetails.Text=e.Message; }
        finally {StartZap.IsEnabled=StopZap.IsEnabled=true; Refresh();}
    }

    private static async Task StopOwnedZapret() {
        if(!ZapretRelease.ProcessState().Own) return;
        using var helper=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute=true,Verb="runas",ArgumentList={"--stop-flowseal",ZapretRelease.Root}
        }) ?? throw new IOException("Не удалось открыть мастер остановки zapret.");
        await helper.WaitForExitAsync();
        if(helper.ExitCode!=0) throw new IOException("Не удалось остановить ядро Tessera.");
    }

    private async void InspectGuard(object? sender, RoutedEventArgs args) {
        if (!OperatingSystem.IsWindows()) { GuardResult.Text = "Проверка доступна в Windows."; return; }
        GuardResult.Text = "Проверяю правила…";
        try {
            GuardResult.Text = await Task.Run(() => {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!;
                int count = 0, chat = 0;
                foreach (dynamic rule in policy.Rules)
                    if (((string)rule.Name).StartsWith("TesseraGuard / ") && rule.Enabled && rule.Direction == 2 && rule.Action == 0) {
                        string file = Path.GetFileName((string?)rule.ApplicationName ?? "");
                        if (file.Contains("claude",StringComparison.OrdinalIgnoreCase)) count++;
                        if (file.Equals("ChatGPT.exe",StringComparison.OrdinalIgnoreCase)) chat++;
                    }
                int profiles = policy.CurrentProfileTypes;
                bool active = new[]{1,2,4}.Where(p => (profiles & p)!=0).All(p => (bool)policy.FirewallEnabled[p]);
                return $"Брандмауэр активных профилей: {(active ? "включён" : "выключен")}. Правил блокировки Claude: {count}, ChatGPT: {chat}. Это проверка настроек, без тестового соединения.";
            });
        } catch (Exception e) { GuardResult.Text=e.Message; }
    }

    private Profile Draft() => saved with {
        Apps = apps.Where(app => app.Protect).Select(app => app.Path).ToArray(),
        Domains = (DomainBox.Text ?? "").Split(['\n','\r',',',';'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Concat(Presets().Where(preset => preset.Box.IsChecked == true).SelectMany(preset => preset.Domains))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        ListedApps = apps.Select(app => app.Path).ToArray(),
        ProtectClaude = ClaudeGuard.IsChecked == true,
        ProtectChat = ChatGuard.IsChecked == true,
        MediaThroughVpn = MediaMode.IsChecked == true,
        CliProxy = CliProxy.IsChecked == true,
        OmitSubscriptionDeviceId = SendDeviceId.IsChecked == false,
        Engine = EnginePicker.SelectedIndex == 1 ? "xray" : "sing-box",
        EngineConfig = EnginePicker.SelectedIndex == 1 ? XrayConfigPath.Text?.Trim() : saved.EngineConfig
    };

    private void UpdateDraft() {
        var draft = Draft();
        SaveButton.IsEnabled = profileLoadError is null && (draft.Engine != saved.Engine || draft.EngineConfig != saved.EngineConfig
            || draft.OmitSubscriptionDeviceId != saved.OmitSubscriptionDeviceId
            || (draft.Engine == "xray" && xrayConfigNeedsImport)
            || draft.MediaThroughVpn != saved.MediaThroughVpn || draft.CliProxy != saved.CliProxy || draft.ProtectClaude != saved.ProtectClaude || draft.ProtectChat != saved.ProtectChat || !draft.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(saved.Domains)
            || !draft.Apps.SequenceEqual(saved.Apps, StringComparer.OrdinalIgnoreCase)
            || !draft.ListedApps!.SequenceEqual(saved.ListedApps ?? saved.Apps, StringComparer.OrdinalIgnoreCase));
        Feedback.Classes.Set("pending",SaveButton.IsEnabled);
        Feedback.Text = profileLoadError ?? (SaveButton.IsEnabled ? "●  Есть несохранённые изменения" : "Все изменения сохранены");
    }

    private void UpdatePreview() {
        var input = Lookup.Text?.Trim() ?? "";
        PreviewPanel.IsVisible = input.Length > 0;
        if (!PreviewPanel.IsVisible) return;
        try {
            if (Uri.TryCreate(input, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
                input = url.IdnHost;
            var host = Profile.Domain(input);
            var match = PacServer.Domains(saved).Where(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal))
                .OrderByDescending(d => d.Length).FirstOrDefault();
            PreviewTitle.Text = match == null ? "Напрямую" : saved.Enabled ? "Через VPN" : "VPN выключен";
            PreviewDetail.Text = match == null ? "Для этого домена нет отдельного правила." : $"Совпало правило для {match}";
        } catch (Exception e) when (e is FormatException or ArgumentException) {
            PreviewTitle.Text = "Проверьте адрес";
            PreviewDetail.Text = "Введите домен или полную ссылку HTTP(S).";
        }
    }

    private void SaveClick(object? sender, RoutedEventArgs args) {
        try {
            var candidate = Draft();
            if (candidate.Engine == "xray" && (xrayConfigNeedsImport || candidate.EngineConfig != saved.EngineConfig
                    || candidate.EngineConfigId is null)) {
                candidate = PrepareXrayConfig(candidate);
            }
            Save(candidate, true);
        } catch (Exception e) {
            UpdateDraft();
            Feedback.Text = e.Message;
        }
    }

    private Profile PrepareXrayConfig(Profile candidate) {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Xray доступен в Windows.");
        if (!Installer.Registered || Installer.RequiresServiceUpgrade)
            throw new IOException("Сначала установите или обновите службу Tessera.");
        if (candidate.EngineConfig is not { Length: > 0 } path || !Path.IsPathFullyQualified(path))
            throw new FormatException("Выберите полный путь к конфигу Xray.");
        var json = XrayConfig.Read(path);
        _ = XrayConfig.ProxyPort(json);
        var updated = (candidate with { EngineConfigId = XrayConfig.Id(json) }).Validate();
        xrayConfigNeedsImport = false;
        return updated;
    }
    private void ToggleClick(object? sender, RoutedEventArgs args) => Save(saved with { Enabled = !saved.Enabled }, false);
    private void Save(Profile candidate, bool normalizeEditor) {
        if (profileLoadError is not null) { Feedback.Text = profileLoadError; return; }
        try {
            var updated = candidate.Validate();
            SecretStore.Save(updated);
            saved = updated;
            ConnectionSelection(null, null);
            if (normalizeEditor) LoadDomains();
            UpdateDraft();
            UpdatePreview();
            Refresh();
        } catch (Exception e) { Feedback.Text = e.Message; }
    }
}
