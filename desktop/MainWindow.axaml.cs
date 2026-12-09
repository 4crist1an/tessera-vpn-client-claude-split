using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Collections.ObjectModel;

namespace ClaudeSplit;

public sealed record AppEntry(string Path)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public bool Protect { get; set; }
}

public partial class MainWindow : Window
{
    private readonly ConnectionRuntime runtime;
    private Profile saved => runtime.Saved;
    private string? profileLoadError => runtime.ProfileError;
    private TextBox? openLog;
    private bool xrayConfigNeedsImport;
    private readonly ObservableCollection<AppEntry> apps = [];
    public MainWindow() : this((Avalonia.Application.Current as App)?.Runtime
        ?? throw new InvalidOperationException("Сначала запусти Tessera.")) { }

    internal MainWindow(ConnectionRuntime runtime) {
        this.runtime = runtime;
        InitializeComponent();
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
        ProxyPortInput.Text = saved.LocalProxyPort?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProxyPortInput.TextChanged += (_, _) => UpdateDraft();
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
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            startupSaved = key?.GetValue("Tessera") != null;
            Startup.IsChecked = startupSaved;
            Startup.IsEnabled = startupSaved || Installer.Registered || Installer.Packaged;
            Startup.IsCheckedChanged += (_, _) => UpdateDraft();
        }
        GuardOptions.IsVisible = OperatingSystem.IsWindows();
        ClaudeGuard.IsChecked = saved.ProtectClaude;
        ChatGuard.IsChecked = saved.ProtectChat;
        ClaudeGuard.IsCheckedChanged += (_,_) => UpdateDraft();
        ChatGuard.IsCheckedChanged += (_,_) => UpdateDraft();
        if (OperatingSystem.IsWindows()) InspectGuard(null,new RoutedEventArgs());
        UpdateDraft();
        InitFeatures();
        runtime.Changed += RefreshVisibleWindow;
        Activated += (_, _) => Refresh();
        Closed += (_, _) => runtime.Changed -= RefreshVisibleWindow;
    }
    private async void InstallClick(object? sender, RoutedEventArgs args) {
        InstallButton.IsEnabled = false;
        try {
            if (OperatingSystem.IsWindows() && runtime.ServiceStopped && !runtime.Upgrade) {
                await WindowsBackground.StartServiceAsync();
                Feedback.Text = "Служба запущена";
            } else {
                await Installer.InstallAsync();
                Feedback.Text = "Служба готова";
            }
        } catch (Exception e) { Feedback.Text = e.Message; }
        finally { InstallButton.IsEnabled = true; runtime.Refresh(); }
    }

    private void RefreshVisibleWindow() {
        if (IsVisible && WindowState != WindowState.Minimized) Refresh();
    }

    private void Refresh() {
        if (OperatingSystem.IsWindows()) {
            Startup.IsEnabled = startupSaved || Installer.Registered || Installer.Packaged;
            var state=ZapretRelease.ProcessState();
            var core=ZapretRelease.Core(ZapretRelease.Root);
            StartZap.Content=state.Own ? "Перезапустить" : "Запустить";
            ZapStatus.Text=state.Own ? $"Работает ядро Tessera · {core}"
                : state.External ? "Работает другая установка zapret"
                : core!=null ? $"Ядро {core} готово к запуску" : "Пакет Flowseal не установлен";
        }
        StartZap.IsEnabled=StopZap.IsEnabled=UpdateZap.IsEnabled=ZapOptions.IsEnabled=!ZapretBusy;
        InstallButton.Content=runtime.Upgrade ? "Обновить службу" : runtime.ServiceStopped ? "Запустить службу" : "Установить службу";
        InstallButton.IsVisible=runtime.ShowInstall;
        Toggle.IsVisible=!runtime.ShowInstall;
        Toggle.IsEnabled=profileLoadError is null;
        var server=new Uri(saved.Server);
        Endpoint.Text=catalog.Nodes.FirstOrDefault(IsCurrentNode)?.Name ?? (saved.Engine == "xray"
            ? "Внешний профиль Xray" : $"{server.Host}:{server.Port}");
        ConfigureTelegram.IsEnabled=CopyAppProxy.IsEnabled=runtime.Current.Port is not null;
        Toggle.Content=saved.Enabled ? "Выключить VPN" : "Включить VPN";
        ConnectionTitle.Text=runtime.Current.Title;
        StatusGlyph.Update(runtime.Current.Phase);
        ToolTip.SetTip(StatusCard, runtime.Current.Details + "\nУзел · " + Endpoint.Text);
    }

    private void RefreshLog() {
        if (openLog is not null) openLog.Text = runtime.Log;
    }
    private void OpenConnectionLogs(object? sender, RoutedEventArgs args) => OpenLogs(false);
    private void OpenZapretLogs(object? sender, RoutedEventArgs args) => OpenLogs(true);

    private async void OpenLogs(bool zapret)
    {
        string ZapLog() => ZapretRelease.ReadLog() is { Length: >0 } value ? value : "Журнал пока пуст. Запусти Zapret из Tessera.";
        var log = new TextBox {
            Text = zapret ? ZapLog() : runtime.Log, IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas"),
            Background = (IBrush)Resources["TesseraInput"]!,
            BorderBrush = (IBrush)Resources["TesseraInputBorder"]!,
            SelectionBrush = (IBrush)Resources["TesseraSelection"]!,
            SelectionForegroundBrush = (IBrush)Resources["TesseraSelectionText"]!,
            CornerRadius = new Avalonia.CornerRadius(9),
            Padding = new Avalonia.Thickness(12)
        };
        Avalonia.Automation.AutomationProperties.SetName(log, zapret ? "Журнал Zapret" : "Журнал подключения");
        var copy = DialogButton("Скопировать");
        var diagnose = DialogButton("Проверить узел");
        diagnose.IsVisible = !zapret;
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
        var window = CreateThemedDialog(zapret ? "Логи Zapret" : "Логи подключения");
        window.Width = 690;
        window.Height = 410;
        window.MinWidth = 390;
        window.MinHeight = 250;
        window.Content = layout;
        close.Click += (_, _) => window.Close();
        diagnose.Click += async (_, _) => {
            diagnose.IsEnabled = false;
            string node = Endpoint.Text ?? "Текущее подключение";
            runtime.AppendLog($"Проверка · {node}\n{await ConnectionProbe.Trace(localProxyPort)}");
            diagnose.IsEnabled = CanCopyProxy;
        };
        copy.Click += async (_, _) => {
            if (window.Clipboard is { } clipboard) await clipboard.SetTextAsync(log.Text ?? "");
        };
        var logTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        if(zapret) {
            logTimer.Tick += (_,_) => {
                var latest = ZapLog();
                if(log.Text != latest) log.Text = latest;
            };
            logTimer.Start();
        } else {
            openLog = log;
            runtime.LogChanged += RefreshLog;
        }
        try { await window.ShowDialog(this); }
        finally {
            logTimer.Stop();
            if(!zapret) { runtime.LogChanged -= RefreshLog; openLog = null; }
        }
    }

    internal static string UnloadWindowFile => Path.Combine(Profile.Folder,"unload-window-in-tray");
    internal bool CanUnload => !SaveButton.IsEnabled && !busy && !ZapretBusy && InstallButton.IsEnabled
        && !HasZapretDraft() && !(Wizard.IsVisible && step != 0)
        && string.IsNullOrWhiteSpace(ConnectionName.Text) && string.IsNullOrWhiteSpace(ConnectionInput.Text);

    internal bool CanCopyProxy => CopyAppProxy.IsEnabled;
    internal void ShowLogsFromTray() => OpenConnectionLogs(null, new RoutedEventArgs());
    internal void ShowZapretFromTray() => Navigate(NavZapret, new RoutedEventArgs());
    internal void ShowZapretLogsFromTray() => OpenLogs(true);
    internal void ShowMessage(string message) => Feedback.Text=message;
    internal void ShowZapretMessage(string message, bool navigate=false) {
        if (navigate) ShowZapretFromTray();
        ZapDetails.Text=message;
        Refresh();
    }
    private static bool ZapretBusy => ZapretRelease.Changing || ZapretRelease.Updating;
    internal void CopyProxyFromTray() => CopyAppProxyAddress(null, new RoutedEventArgs());

    private bool IsCurrentNode(Node node) => saved.Engine == "xray"
        ? node.XrayConfigPath is not null && string.Equals(node.XrayConfigPath, saved.EngineConfig, StringComparison.OrdinalIgnoreCase)
        : node.XrayConfigPath is null && node.Address == saved.Server;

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
    private int localProxyPort => runtime.Current.Port ?? 0;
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
    private bool startupSaved;
    private bool StartupChanged => OperatingSystem.IsWindows() && (Startup.IsChecked == true) != startupSaved;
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

    private void SaveStartup() {
        if (!OperatingSystem.IsWindows() || !StartupChanged) return;
        bool enabled = Startup.IsChecked == true;
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) {
            var executable = Installer.Packaged ? Environment.ProcessPath : Path.Combine(Engine.Root,"app","Tessera.exe");
            if (!File.Exists(executable)) throw new IOException("Не найден файл Tessera для автозапуска.");
            key.SetValue("Tessera", $"\"{executable}\" --tray");
        } else key.DeleteValue("Tessera",false);
        startupSaved = enabled;
    }

    private async void ZapClick(object? sender, RoutedEventArgs args) => await ChangeZapret(sender==StartZap);

    private async Task ChangeZapret(bool start) {
        if (!OperatingSystem.IsWindows() || ZapretBusy) return;
        var operation = ZapretRelease.Change(start, ZapPreset.SelectedItem as string);
        Refresh();
        ZapDetails.Text = await operation;
        if (start && ZapDetails.Text.StartsWith("Активный пресет",StringComparison.Ordinal))
            loadedZapPreset=ZapPreset.SelectedItem as string;
        Refresh();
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

    private int? DraftProxyPort => string.IsNullOrWhiteSpace(ProxyPortInput.Text) ? null
        : int.TryParse(ProxyPortInput.Text.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int port) ? port : 0;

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
        LocalProxyPort = DraftProxyPort,
        OmitSubscriptionDeviceId = SendDeviceId.IsChecked == false,
        Engine = EnginePicker.SelectedIndex == 1 ? "xray" : "sing-box",
        EngineConfig = EnginePicker.SelectedIndex == 1 ? XrayConfigPath.Text?.Trim() : saved.EngineConfig
    };

    private bool ProfileChanged(Profile draft) {
        if (draft.Engine != saved.Engine || draft.EngineConfig != saved.EngineConfig
            || draft.LocalProxyPort != saved.LocalProxyPort
            || draft.OmitSubscriptionDeviceId != saved.OmitSubscriptionDeviceId
            || (draft.Engine == "xray" && xrayConfigNeedsImport)
            || draft.MediaThroughVpn != saved.MediaThroughVpn || draft.CliProxy != saved.CliProxy || draft.ProtectClaude != saved.ProtectClaude || draft.ProtectChat != saved.ProtectChat
            || !draft.Apps.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(saved.Apps)
            || !draft.ListedApps!.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(saved.ListedApps ?? saved.Apps))
            return true;
        try {
            return !Profile.NormalizeDomains(draft.Domains).ToHashSet(StringComparer.Ordinal).SetEquals(saved.Domains);
        } catch (ArgumentException) { return true; }
        catch (FormatException) { return true; }
    }

    private void UpdateDraft() {
        SaveButton.IsEnabled = profileLoadError is null && (StartupChanged || ProfileChanged(Draft()));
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
            if (ProfileChanged(candidate)) {
                if (candidate.Engine == "xray" && (xrayConfigNeedsImport || candidate.EngineConfig != saved.EngineConfig
                        || candidate.EngineConfigId is null)) {
                    candidate = PrepareXrayConfig(candidate);
                }
                runtime.Save(candidate);
                xrayConfigNeedsImport = false;
                RefreshSavedEditor(true);
            }
            SaveStartup();
            UpdateDraft();
        } catch (Exception e) {
            UpdateDraft();
            Feedback.Text = "Не удалось сохранить изменения. " + e.Message;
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
        return (candidate with { EngineConfigId = XrayConfig.Id(json) }).Validate();
    }
    private void ToggleClick(object? sender, RoutedEventArgs args) => Save(saved with { Enabled = !saved.Enabled }, false);
    private bool Save(Profile candidate, bool normalizeEditor) {
        if (profileLoadError is not null) { Feedback.Text = profileLoadError; return false; }
        try {
            runtime.Save(candidate);
            RefreshSavedEditor(normalizeEditor);
            return true;
        } catch (Exception e) { Feedback.Text = e.Message; return false; }
    }

    private void RefreshSavedEditor(bool normalizeEditor) {
        ConnectionSelection(null, null);
        if (normalizeEditor) LoadDomains();
        UpdateDraft();
        UpdatePreview();
        Refresh();
    }
}
