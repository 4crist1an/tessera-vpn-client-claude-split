using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace ClaudeSplit;

[SupportedOSPlatform("windows")]
internal static class WindowsBackground
{
    private const string ServiceName = "TesseraRouting";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    internal static ServiceControllerStatus? ServiceStatus() {
        using var service = new ServiceController(ServiceName);
        try { return service.Status; }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 }) {
            return null;
        }
    }

    internal static bool ServiceStopped {
        get {
            try { return ServiceStatus() == ServiceControllerStatus.Stopped; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal static Task StartServiceAsync() => Elevate("Не удалось запустить службу Tessera.", "--start-routing");

    internal static async Task StopAsync() {
        if (ServiceStatus() is not (null or ServiceControllerStatus.Stopped) || ZapretRelease.ProcessState().Own)
            await Elevate("Не удалось остановить фоновые процессы Tessera.", "--stop-background", ZapretRelease.Root);
    }

    internal static void StartService() {
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.StopPending)
            service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
    }

    internal static void Stop(string zapretRoot) {
        ZapretRelease.Stop(zapretRoot);
        if (ServiceStatus() is null or ServiceControllerStatus.Stopped) return;
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.StartPending)
            service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
            service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    private static async Task Elevate(string error, params string[] arguments) {
        var executable = Environment.ProcessPath ?? throw new IOException("Не найден файл Tessera.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try {
            using var worker = Process.Start(info) ?? throw new IOException(error);
            await worker.WaitForExitAsync();
            if (worker.ExitCode != 0) throw new IOException(error);
        } catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) {
            throw new IOException("Подтверждение прав администратора отменено.", ex);
        }
    }
}
