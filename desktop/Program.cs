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
        } else if (args is ["--check-pac",var inputPac,var outputPac]) {
            var profile = Profile.Read(inputPac);
            int port = profile.Engine == "xray" ? XrayConfig.ProxyPort(XrayConfig.Read(profile.EngineConfig!)) : 10809;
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
            Profile.Write(output, Routing.Config(Profile.Read(input), "offline-validation"), true);
        } else {
            AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
    }
}

sealed class App : Application
{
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
            using var iconStream = AssetLoader.Open(new Uri("avares://Tessera/Assets/logo-512.png"));
            var icon = new WindowIcon(iconStream);
            var window = new MainWindow { Icon = icon };
            void Open() { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); }
            var open = new NativeMenuItem("Открыть Tessera");
            open.Click += (_, _) => Open();
            var toggle = new NativeMenuItem("Включить VPN");
            var logs = new NativeMenuItem("Логи подключения");
            var copy = new NativeMenuItem("Скопировать адрес прокси");
            logs.Click += (_, _) => { Open(); window.ShowLogsFromTray(); };
            copy.Click += (_, _) => window.CopyProxyFromTray();
            var quit = new NativeMenuItem("Выйти из интерфейса");
            bool exiting = false;
            quit.Click += (_, _) => { exiting = true; lifetime.Shutdown(); };
            window.Closing += (_, e) => {
                if (!exiting && e.CloseReason == WindowCloseReason.WindowClosing) {
                    e.Cancel = true;
                    window.Hide();
                }
            };
            var tray = new TrayIcon { Icon = icon, ToolTipText = "Tessera",
                Menu = new NativeMenu {
                    Items = { open, toggle, logs, copy, new NativeMenuItemSeparator(), quit }
                }, IsVisible = true };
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
                toggle.Header = window.VpnEnabled ? "Выключить VPN" : "Включить VPN";
                toggle.IsEnabled = window.CanToggleFromTray;
                copy.IsEnabled = window.CanCopyProxy;
                try {
                    var status=System.Text.Json.JsonSerializer.Deserialize<EngineStatus>(File.ReadAllText(Engine.StatusFile));
                    bool fresh=status!=null&&DateTimeOffset.UtcNow-status.Time<TimeSpan.FromSeconds(12);
                    tray.Icon=!fresh || !window.VpnEnabled ? trayOffline
                        : status!.Revision!=null && status.UpstreamHealthy==true ? trayReady : trayWait;
                    tray.ToolTipText = !window.VpnEnabled ? "Tessera · VPN выключен"
                        : fresh && status!.UpstreamHealthy == true ? "Tessera · VPN подключён" : "Tessera · проверка подключения";
                } catch(Exception) { tray.Icon=trayOffline; }
            }
            toggle.Click += (_, _) => { window.ToggleFromTray(); RefreshTray(); };
            stateTimer.Tick += (_, _) => RefreshTray();
            RefreshTray();
            stateTimer.Start();
            lifetime.Exit+=(_,_)=>stateTimer.Stop();
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            if (lifetime.Args?.Contains("--tray") != true) lifetime.MainWindow = window;
            lifetime.Exit += (_, _) => tray.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
