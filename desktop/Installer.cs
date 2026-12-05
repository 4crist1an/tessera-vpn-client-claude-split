using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ClaudeSplit;

internal static class Installer
{
    static string Exe => Environment.ProcessPath ?? throw new IOException("Не найден исполняемый файл.");
    static string Binary => OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";
    static string Bundle => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../.."));
    static string SourceEngine => OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, Binary)
        : Path.Combine(Bundle, "Contents/Resources", Binary);
    public static bool Packaged => File.Exists(SourceEngine);
    public static bool Registered => File.Exists(Path.Combine(Engine.Root, "profile-path.txt"));

    private const string ServiceProtocol = "4";
    private static string ProtocolFile => Path.Combine(Engine.Root,"service-version.txt");
    public static bool RequiresServiceUpgrade => OperatingSystem.IsWindows() && Registered && Packaged && !CurrentService();

    private static bool CurrentService() {
        try { return File.ReadAllText(ProtocolFile).Trim() == ServiceProtocol; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    public static void UpgradeService() {
        if (!Registered || !Packaged) throw new IOException("Служба или пакет не найдены.");
        using var service = new System.ServiceProcess.ServiceController("TesseraRouting");
        var installed = Path.Combine(Engine.Root,"app","Tessera.exe");
        var incoming = installed+".incoming";
        var previous = installed+".previous";
        File.Copy(Exe,incoming,true);
        try {
            InstallXrayFiles(Path.Combine(Engine.Root, "app"), required: false);
            if (service.Status != System.ServiceProcess.ServiceControllerStatus.Stopped) {
                if (service.Status != System.ServiceProcess.ServiceControllerStatus.StopPending) service.Stop();
                service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(20));
            }
            File.Replace(incoming,installed,previous);
            try {
                if (service.StartType == System.ServiceProcess.ServiceStartMode.Disabled)
                    Run(Path.Combine(Environment.SystemDirectory,"sc.exe"), "config", "TesseraRouting", "start=", "demand")
                        .GetAwaiter().GetResult();
                service.Start();
                service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running,TimeSpan.FromSeconds(20));
            } catch {
                service.Refresh();
                if (service.Status == System.ServiceProcess.ServiceControllerStatus.Stopped) File.Move(previous,installed,true);
                throw;
            }
            Profile.Write(ProtocolFile,ServiceProtocol);
            File.Delete(previous);
        } finally { File.Delete(incoming); }
    }
    public static async Task InstallAsync()
    {
        if (!Packaged) throw new IOException("Распакуйте полный пакет приложения.");
        if (!Registered) {
            if (OperatingSystem.IsWindows()) {
                await Run(new ProcessStartInfo(Exe) {
                    UseShellExecute = true, Verb = "runas", ArgumentList = { "--install-service", Profile.UserFile }
                });
            } else if (OperatingSystem.IsMacOS()) {
                // Pass paths as argv. AppleScript quotes each argument for the privileged shell.
                const string elevate = "on run argv\n" +
                    "do shell script ((quoted form of (item 1 of argv)) & \" --install-service \" & (quoted form of (item 2 of argv))) with administrator privileges\nend run";
                await Run("/usr/bin/osascript", "-e", elevate, Exe, Profile.UserFile);
            }
        }
        if (RequiresServiceUpgrade) {
            await Run(new ProcessStartInfo(Exe) { UseShellExecute=true, Verb="runas", ArgumentList={"--upgrade-service"} });
            return;
        }
        if (OperatingSystem.IsWindows()) RegisterWindowsUser();
        else {
            var agents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/LaunchAgents");
            Directory.CreateDirectory(agents);
            WriteResource("tray.plist", Path.Combine(agents, "dev.claudesplit.tray.plist"));
        }
    }

    [SupportedOSPlatform("windows")]
    internal static Task ImportXrayAsync(string configPath, string configId) => Run(new ProcessStartInfo(Exe) {
        UseShellExecute = true, Verb = "runas", ArgumentList = { "--import-xray", configPath, configId }
    });

    [SupportedOSPlatform("windows")]
    internal static void ImportXray(string configPath, string configId)
    {
        if (!Registered || !Path.IsPathFullyQualified(configPath))
            throw new IOException("Сначала установите службу и выберите конфиг Xray.");
        var json = XrayConfig.Read(configPath);
        _ = XrayConfig.ProxyPort(json);
        if (XrayConfig.Id(json) != configId) throw new IOException("Конфиг изменился перед импортом.");
        InstallXrayFiles(Path.Combine(Engine.Root, "app"), required: true);
        Profile.Write(XrayConfig.Installed(configId), json, privateFile: true);
    }

    private static void InstallXrayFiles(string destination, bool required)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "xray.exe"))) {
            if (required) throw new IOException("Откройте полную сборку Tessera с Xray.");
            return;
        }
        (string Name, string Sha256)[] files = [
            ("xray.exe", XrayConfig.BinaryHash),
            ("geoip.dat", "283119B5C7679D3CC9A750E1B6DA693ECFD42E5D5036B57F0C2D0505F76E36F4"),
            ("geosite.dat", "DAAAE9760AB5E687845817967257A6E9883D42AC9C09F4B774A32BD5CB39B4D7")
        ];
        foreach (var (name, sha256) in files) {
            string target = Path.Combine(destination, name);
            if (File.Exists(target)) {
                using var installed = File.OpenRead(target);
                if (Convert.ToHexString(SHA256.HashData(installed)) == sha256) continue;
            }
            using var source = File.OpenRead(Path.Combine(AppContext.BaseDirectory, name));
            if (Convert.ToHexString(SHA256.HashData(source)) != sha256)
                throw new IOException($"Файл {name} отличается от сборки.");
            source.Position = 0;
            using var output = File.Create(target);
            source.CopyTo(output);
        }
    }

    [SupportedOSPlatform("windows")]
    static void RegisterWindowsUser()
    {
        var installed = Path.Combine(Engine.Root, "app", "Tessera.exe");
        using var startup = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        startup.SetValue("Tessera", $"\"{installed}\" --tray");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        dynamic shortcut = shell.CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Tessera.lnk"));
        shortcut.TargetPath = installed;
        shortcut.Save();
    }

    static Task Run(string command, params string[] arguments) {
        var info = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Run(info);
    }

    static async Task Run(ProcessStartInfo info) {
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить установку.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException($"Установка не завершена ({process.ExitCode}).");
    }

    public static async Task InstallService(string profile)
    {
        if (!Path.IsPathFullyQualified(profile) || !Packaged) throw new IOException("Неверный пакет или профиль.");
        var root = Engine.Root;
        var daemon = "/Library/LaunchDaemons/dev.claudesplit.routing.plist";
        if (Directory.Exists(root) || (!OperatingSystem.IsWindows() && File.Exists(daemon)))
            throw new IOException("Служба уже установлена.");
        var stage = root + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        bool moved = false, registered = false, plistCreated = false;
        try {
            File.Copy(SourceEngine, Path.Combine(stage, Binary));
            var sha = OperatingSystem.IsWindows() ? "F1E6453B62482A95C9461D2C84D8E1A95567609F739ADF6A1227A9B96C578747"
                : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "7EEBAF7382675976BDB33B085FF4630E50D41CD7ED220FE7261C992ABF4EFCE9"
                : "B6C6A0C1FEB0BF63E160288665B8C401BFFE8680E2E999C83122FE5F0327A3CA";
            using (var installed = File.OpenRead(Path.Combine(stage, Binary))) {
                if (Convert.ToHexString(await SHA256.HashDataAsync(installed)) != sha)
                    throw new IOException("Файл sing-box отличается от сборки.");
            }
            Directory.CreateDirectory(Path.Combine(stage, "private"));
            if (OperatingSystem.IsWindows()) {
                Directory.CreateDirectory(Path.Combine(stage, "app"));
                File.Copy(Exe, Path.Combine(stage, "app", "Tessera.exe")); File.Copy(SourceEngine,Path.Combine(stage,"app","sing-box.exe"));
                InstallXrayFiles(Path.Combine(stage, "app"), required: false);
                await Run(Path.Combine(Environment.SystemDirectory, "icacls.exe"), Path.Combine(stage,"private"),
                    "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F");
            } else if (OperatingSystem.IsMacOS()) {
                File.SetUnixFileMode(Path.Combine(stage,"private"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var installedBundle = Path.Combine(stage, "Tessera.app");
                await Run("/usr/bin/ditto", Bundle, installedBundle);
                await Run("/usr/sbin/chown", "-Rh", "root:wheel", installedBundle);
                await Run("/bin/chmod", "-R", "go-w", installedBundle);
                await Run("/bin/chmod", "755", Path.Combine(stage, Binary));
            } else throw new PlatformNotSupportedException();
            File.WriteAllText(Path.Combine(stage, "profile-path.txt"), profile);
            Directory.Move(stage, root);
            moved = true;
            if (OperatingSystem.IsWindows()) {
                var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
                await Run(sc, "create", "TesseraRouting", "binPath=", $"\"{Path.Combine(root,"app","Tessera.exe")}\" --service",
                    "start=", "auto", "DisplayName=", "Tessera routing");
                registered = true;
                await Run(sc, "start", "TesseraRouting");
                Profile.Write(ProtocolFile,ServiceProtocol);
            } else {
                WriteResource("service.plist", daemon, false);
                plistCreated = true;
                await Run("/bin/launchctl", "bootstrap", "system", daemon);
                registered = true;
            }
        } catch {
            if (registered && OperatingSystem.IsWindows()) await Run(Path.Combine(Environment.SystemDirectory,"sc.exe"), "delete", "TesseraRouting");
            if (plistCreated && !registered) File.Delete(daemon);
            Directory.Delete(moved ? root : stage, true);
            throw;
        }
    }

    static void WriteResource(string resource, string path, bool overwrite = true)
    {
        using var data = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource) ?? throw new IOException(resource);
        using var file = new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
        data.CopyTo(file);
    }
}
