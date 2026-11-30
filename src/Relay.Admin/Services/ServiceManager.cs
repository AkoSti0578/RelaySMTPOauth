using System.ServiceProcess;
using Relay.Core;

namespace Relay.Admin.Services;

/// <summary>Start/stop/status of the Windows service.</summary>
public static class ServiceManager
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    /// <summary>Null when the service is not installed.</summary>
    public static ServiceControllerStatus? GetStatus()
    {
        try
        {
            using var controller = new ServiceController(ProductInfo.ServiceName);
            return controller.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static string Describe(ServiceControllerStatus? status) => status switch
    {
        null => "Niet geïnstalleerd",
        ServiceControllerStatus.Running => "Actief",
        ServiceControllerStatus.Stopped => "Gestopt",
        ServiceControllerStatus.StartPending => "Wordt gestart…",
        ServiceControllerStatus.StopPending => "Wordt gestopt…",
        ServiceControllerStatus.Paused => "Gepauzeerd",
        _ => status.ToString()!,
    };

    public static Task StartAsync() => Task.Run(() =>
    {
        using var controller = new ServiceController(ProductInfo.ServiceName);
        if (controller.Status != ServiceControllerStatus.Running)
        {
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        }
    });

    public static Task StopAsync() => Task.Run(() =>
    {
        using var controller = new ServiceController(ProductInfo.ServiceName);
        if (controller.Status != ServiceControllerStatus.Stopped)
        {
            controller.Stop();
            controller.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
        }
    });

    public static async Task RestartAsync()
    {
        await StopAsync();
        await StartAsync();
    }
}
