using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClaudeSplit;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--import-manta"]) {
            try {
                var catalog=Catalog.Load();
                var previous = File.Exists(Profile.UserFile) ? Profile.Read(Profile.UserFile) : Profile.Initial;
                var profile = previous.WithDeviceId();
                if (previous.Hwid is null) SecretStore.Save(profile);
                int subscriptions=catalog.ImportManta();
                int cached=Migration.ImportCached(catalog).GetAwaiter().GetResult();
                int online=0;
                foreach (var subscription in catalog.Subscriptions.ToArray()) {
                    try {
                        var nodes=Catalog.Fetch(subscription, profile).GetAwaiter().GetResult();
                        catalog.Nodes.RemoveAll(n=>n.Group==subscription.Name);
                        catalog.Nodes.AddRange(nodes);
                        online+=nodes.Length;
                    } catch (Exception) { }
                }
                catalog.Save();
                Console.WriteLine($"Subscriptions: {subscriptions}. Cached: {cached}. Online: {online}.");
            } catch(Exception) { Environment.ExitCode=1; }
        } else if (args is ["--download-flowseal"]) {
            try { var result=ZapretRelease.Download().GetAwaiter().GetResult(); Console.WriteLine($"{result.Version}: {(result.Updated ? "updated" : "unchanged")}"); }
            catch(Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode=1; }
        } else if (args is ["--start-flowseal",var preset] && OperatingSystem.IsWindows()) {
            try { ZapretRelease.StartElevated(preset).GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode=1; }
        } else if (args is ["--stop-flowseal",var root] && OperatingSystem.IsWindows()) {
            try { ZapretRelease.Stop(root); } catch(Exception) { Environment.ExitCode=1; }
        } else if (args is ["--stop-background",var zapretRoot] && OperatingSystem.IsWindows()) {
            try { WindowsBackground.Stop(zapretRoot); } catch(Exception) { Environment.ExitCode=1; }
        } else if (args is ["--start-routing"] && OperatingSystem.IsWindows()) {
            try { WindowsBackground.StartService(); } catch(Exception) { Environment.ExitCode=1; }
        } else if (args is ["--check-pac",var inputPac,var outputPac]) {
            var profile = Profile.Read(inputPac);
            int port = profile.LocalProxyPort
                ?? (profile.Engine == "xray" ? XrayConfig.ProxyPort(XrayConfig.Read(profile.EngineConfig!)) : 10809);
            Profile.Write(outputPac, PacServer.Script(profile, port), true);
        } else if (args is ["--uninstall"] && OperatingSystem.IsWindows()) {
            try { Removal.Elevated(); } catch (Exception) { Environment.ExitCode = 1; }
        } else if (args is ["--install-service", var profile]) {
            try { Installer.InstallService(profile).GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
        } else if (args is ["--upgrade-service"] && OperatingSystem.IsWindows()) {
            try { Installer.UpgradeService(); } catch (Exception) { Environment.ExitCode=1; }
        } else if (args is ["--service"]) {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddWindowsService(o => o.ServiceName = "TesseraRouting");
            builder.Services.AddHostedService<Engine>();
            using var host = builder.Build();
            host.Run();
        } else if (args is ["--check-profile", var input, var output]) {
            var inputProfile = Profile.Read(input);
            Profile.Write(output, Routing.Config(inputProfile, "offline-validation", inputProfile.LocalProxyPort ?? 10809), true);
        } else {
            AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
    }
}

sealed class App : Application
{
    internal ConnectionRuntime? Runtime { get; private set; }

    public override void Initialize() {
        Styles.Add(new FluentTheme());
        Styles.Add(new Style(selector => Selectors.Or(
            selector.Is<Button>().Not(state => state.Class(":disabled")),
            selector.Is<ComboBox>().Not(state => state.Class(":disabled")),
            selector.Is<ListBoxItem>().Not(state => state.Class(":disabled")),
            selector.Is<TreeViewItem>().Not(state => state.Class(":disabled")),
            selector.Is<Slider>().Not(state => state.Class(":disabled")))) {
            Setters = { new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)) }
        });
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude((Uri?)null) {
            Source=new Uri("avares://Avalonia.Controls.ColorPicker/Themes/Fluent/Fluent.xaml")
        });
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
    }
    public override void OnFrameworkInitializationCompleted() {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime) {
            lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            using var iconStream = AssetLoader.Open(new Uri("avares://Tessera/Assets/app.ico"));
            var icon = new WindowIcon(iconStream);
            var runtime = new ConnectionRuntime();
            Runtime = runtime;
            MainWindow? window = null;
            bool exiting = false;
            MainWindow GetWindow() {
                if (window is not null) return window;
                var created = new MainWindow(runtime) { Icon = icon };
                created.Closing += (_, e) => {
                    if (exiting || e.CloseReason != WindowCloseReason.WindowClosing) return;
                    if (File.Exists(MainWindow.UnloadWindowFile) && created.CanUnload) return;
                    e.Cancel = true;
                    created.Hide();
                };
                created.Closed += (_, _) => {
                    if (lifetime.MainWindow == created) lifetime.MainWindow = null;
                    window = null;
                };
                return window = created;
            }
            MainWindow Open() {
                var current = GetWindow();
                current.Show();
                current.WindowState = WindowState.Normal;
                current.Activate();
                return current;
            }
            var open = new NativeMenuItem("Открыть Tessera");
            open.Click += (_, _) => Open();
            var toggle = new NativeMenuItem("Включить VPN");
            var logs = new NativeMenuItem("Логи подключения");
            var copy = new NativeMenuItem("Скопировать адрес прокси");
            logs.Click += (_, _) => Open().ShowLogsFromTray();
            copy.Click += (_, _) => (window ?? Open()).CopyProxyFromTray();
            var quit = new NativeMenuItem("Выйти из интерфейса");
            var quitAll = new NativeMenuItem("Выйти и остановить всё");
            bool stopping = false;
            quit.Click += (_, _) => { exiting = true; lifetime.Shutdown(); };
            var tray = new TrayIcon { Icon = icon, ToolTipText = "Tessera",
                Menu = new NativeMenu {
                    Items = { open, toggle, logs, copy, new NativeMenuItemSeparator(), quit }
                }, IsVisible = true };
            var zapToggle = new NativeMenuItem("Запустить Zapret");
            var zapSettings = new NativeMenuItem("Открыть настройки Zapret");
            var zapLogs = new NativeMenuItem("Логи Zapret");
            var zapMenu = new NativeMenuItem("Zapret") {
                Menu = new NativeMenu { Items = { zapToggle, zapSettings, zapLogs } }
            };
            if (OperatingSystem.IsWindows()) {
                tray.Menu!.Items.Insert(4, zapMenu);
                tray.Menu.Items.Add(quitAll);
            }
            zapSettings.Click += (_, _) => Open().ShowZapretFromTray();
            zapLogs.Click += (_, _) => Open().ShowZapretLogsFromTray();
            tray.Clicked += (_, _) => Open();
            WindowIcon LoadIcon(string name) {
                using var stream=AssetLoader.Open(new Uri("avares://Tessera/Assets/"+name+".ico"));
                return new WindowIcon(stream);
            }
            var trayOffline=LoadIcon("tray");
            var trayReady=LoadIcon("tray-ready");
            var trayWait=LoadIcon("tray-wait");
            var stateTimer=new Avalonia.Threading.DispatcherTimer { Interval=TimeSpan.FromSeconds(3) };
            void RefreshTray() {
                quitAll.IsEnabled = !stopping && !ZapretRelease.Changing && !ZapretRelease.Updating;
                quit.IsEnabled = !stopping;
                open.IsEnabled = !stopping;
                logs.IsEnabled = !stopping;
                zapMenu.IsEnabled = !stopping;
                toggle.Header = runtime.Saved.Enabled ? "Выключить VPN" : "Включить VPN";
                toggle.IsEnabled = !stopping && !runtime.ShowInstall && runtime.ProfileError is null;
                copy.IsEnabled = !stopping && runtime.Current.Port is not null;
                string vpnState = runtime.Saved.Enabled ? runtime.Current.Title : "VPN выключен";
                tray.Icon = !runtime.Saved.Enabled ? trayOffline
                    : runtime.Current.Phase == ConnectionGlyph.Phase.Ready ? trayReady : trayWait;
                string tooltip = $"Tessera · {vpnState}";
                if (OperatingSystem.IsWindows()) {
                    var state = ZapretRelease.ProcessState();
                    bool installed = ZapretRelease.Core(ZapretRelease.Root) is not null;
                    bool zapBusy = ZapretRelease.Changing || ZapretRelease.Updating;
                    string zapState = zapBusy ? "применяет изменения"
                        : state.Own ? "работает"
                        : state.External ? "работает отдельно"
                        : installed ? "выключен" : "не установлен";
                    zapMenu.Header = $"Zapret · {zapState}";
                    zapToggle.Header = state.Own ? "Остановить Zapret" : "Запустить Zapret";
                    zapToggle.IsEnabled = !zapBusy && (state.Own || (installed && !state.External));
                    tooltip += $"\nZapret · {zapState}";
                }
                tray.ToolTipText = tooltip;
            }
            quitAll.Click += async (_, _) => {
                if (!OperatingSystem.IsWindows() || stopping || ZapretRelease.Changing || ZapretRelease.Updating) return;
                stopping = true;
                if (window is not null) window.IsEnabled = false;
                RefreshTray();
                try {
                    await WindowsBackground.StopAsync();
                    PacServer.Apply(runtime.Saved with { Enabled = false }, false);
                    exiting = true;
                    lifetime.Shutdown();
                } catch (Exception ex) {
                    var current = Open();
                    current.IsEnabled = true;
                    current.ShowMessage(ex.Message);
                } finally {
                    stopping = false;
                    if (!exiting) RefreshTray();
                }
            };
            zapToggle.Click += async (_, _) => {
                try {
                    bool start = !ZapretRelease.ProcessState().Own;
                    var operation = ZapretRelease.Change(start, start ? ZapretRelease.PreferredPreset() : null);
                    RefreshTray();
                    var message = await operation;
                    window?.ShowZapretMessage(message);
                    if (window is null && (start != ZapretRelease.ProcessState().Own))
                        Open().ShowZapretMessage(message, navigate:true);
                } catch (Exception ex) { Open().ShowZapretMessage(ex.Message, navigate:true); }
                finally { RefreshTray(); }
            };
            toggle.Click += (_, _) => {
                try { runtime.Save(runtime.Saved with { Enabled = !runtime.Saved.Enabled }); }
                catch (Exception ex) { Open().ShowMessage(ex.Message); }
                RefreshTray();
            };
            stateTimer.Tick += (_, _) => RefreshTray();
            RefreshTray();
            stateTimer.Start();
            lifetime.Exit+=(_,_)=>stateTimer.Stop();
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            if (lifetime.Args?.Contains("--tray") != true) lifetime.MainWindow = GetWindow();
            lifetime.Exit += (_, _) => { runtime.Dispose(); tray.Dispose(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
