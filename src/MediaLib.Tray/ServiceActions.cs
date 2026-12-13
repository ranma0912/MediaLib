using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using System.Windows.Forms;

namespace MediaLib.Tray;

internal static class ServiceActions
{
    internal const string ActionPrefix = "--service-action=";
    public const string ServiceName = "MediaLib";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    public static int Run(string action)
    {
        if (!IsAdministrator()) return Elevate(action);

        try
        {
            using var controller = new ServiceController(ServiceName);
            switch (action.ToLowerInvariant())
            {
                case "start":
                    Start(controller);
                    break;
                case "stop":
                    Stop(controller);
                    break;
                case "restart":
                    Restart(controller);
                    break;
                default:
                    MessageBox.Show($"未知的服务操作：{action}", "MediaLib 托盘", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"操作 MediaLib 服务失败：{ex.Message}", "MediaLib 托盘", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static int Elevate(string action)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Application.ExecutablePath,
                Arguments = $"{ActionPrefix}{action}",
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(startInfo);
            return 0;
        }
        catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException)
        {
            MessageBox.Show("管理 MediaLib 服务需要管理员权限，已取消提权。", "MediaLib 托盘", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static void Start(ServiceController controller)
    {
        controller.Refresh();
        if (controller.Status == ServiceControllerStatus.Running) return;
        if (controller.Status == ServiceControllerStatus.StartPending)
        {
            controller.WaitForStatus(ServiceControllerStatus.Running, WaitTimeout);
            return;
        }
        if (controller.Status != ServiceControllerStatus.Stopped)
            throw new InvalidOperationException($"当前状态 {controller.Status} 无法启动服务");

        controller.Start();
        controller.WaitForStatus(ServiceControllerStatus.Running, WaitTimeout);
    }

    private static void Stop(ServiceController controller)
    {
        controller.Refresh();
        if (controller.Status == ServiceControllerStatus.Stopped) return;
        if (controller.Status == ServiceControllerStatus.StopPending)
        {
            controller.WaitForStatus(ServiceControllerStatus.Stopped, WaitTimeout);
            return;
        }
        if (controller.Status != ServiceControllerStatus.Running)
            throw new InvalidOperationException($"当前状态 {controller.Status} 无法停止服务");

        controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, WaitTimeout);
    }

    private static void Restart(ServiceController controller)
    {
        controller.Refresh();
        if (controller.Status != ServiceControllerStatus.Stopped) Stop(controller);
        Start(controller);
    }
}
