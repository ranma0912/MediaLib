using System.Diagnostics;

namespace MediaLib.Infrastructure;

/// <summary>
/// 后端侧托盘协同：写退出请求/读取回执，并在托盘退出后把暂存的托盘文件落盘。
/// 服务模式与进程模式共用同一套文件协议；托盘进程位于用户会话，只依赖绝对路径信号文件。
/// </summary>
public sealed class TrayUpdateCoordinator
{
    private string UpdatesDir => AppPaths.Resolve("app_data/updates");
    private string TrayDir => Path.Combine(UpdatesDir, "tray");

    /// <summary>确保信号目录存在且普通用户可写（托盘以当前登录用户身份运行，可能非管理员）。</summary>
    public void EnsureTrayDir() => EnsureTrayDirCore(TrayDir);

    /// <summary>托盘是否仍在运行。服务进程可见各用户会话的进程名。</summary>
    public bool IsTrayRunning() => IsTrayRunningCore();

    /// <summary>
    /// 写退出请求并等待托盘确认。返回 true 表示托盘文件可直接覆盖；
    /// 返回 false 表示托盘未配合（旧版本托盘或超时），helper 应改为暂存托盘文件。
    /// </summary>
    public async Task<bool> RequestExitAsync(string requestId, string target, TimeSpan timeout)
    {
        EnsureTrayDir();
        // 任何遗留回执都必须清除，否则可能误判本次请求已被确认。
        TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.AckPath(TrayDir));
        TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.ReadyPath(TrayDir));

        TrayUpdateProtocol.Write(TrayUpdateProtocol.RequestPath(TrayDir), new TrayExitRequest
        {
            RequestId = requestId,
            Target = target,
            BaseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            UpdatesDir = AppPaths.Resolve("app_data/updates"),
            CreatedUtc = DateTime.UtcNow.ToString("o")
        });

        if (!IsTrayRunning()) return true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var ack = TrayUpdateProtocol.Read<TrayExitAck>(TrayUpdateProtocol.AckPath(TrayDir));
            // 收到托盘回执即视为协同成功：托盘已拉起自身会话内的重启器并正在退出。
            // 真正的文件覆盖由 helper 再次等待托盘进程消失，避免此处 12 秒窗口误判。
            if (ack is not null && ack.RequestId == requestId && ack.LauncherStarted) return true;
            await Task.Delay(250);
        }
        return !IsTrayRunning();
    }

    public void WriteReady(TrayReady ready)
    {
        var trayDir = Path.Combine(AppPaths.Resolve("app_data/updates"), "tray");
        EnsureTrayDirCore(trayDir);
        TrayUpdateProtocol.Write(TrayUpdateProtocol.ReadyPath(trayDir), ready);
    }

    /// <summary>托盘退出后把暂存的新版托盘文件落盘。由后台服务定期调用，兼容旧版托盘升级场景。</summary>
    public Task FlushPendingAsync()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        var trayDir = Path.Combine(AppPaths.Resolve("app_data/updates"), "tray");
        var pending = TrayUpdateProtocol.PendingPath(trayDir);
        var stage = TrayUpdateProtocol.Read<TrayStageManifest>(TrayUpdateProtocol.StagePath(trayDir));
        if (stage is null) return Task.CompletedTask;
        if (IsTrayRunning()) return Task.CompletedTask;

        try
        {
            foreach (var rel in stage.Files)
            {
                var normalized = rel.Replace('\\', '/').TrimStart('/');
                if (normalized.Contains("..", StringComparison.Ordinal)) continue;
                var src = Path.Combine(pending, normalized.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(src)) continue;
                var dst = Path.Combine(AppContext.BaseDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
                var dir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(src, dst, true);
            }
            WriteReady(new TrayReady
            {
                RequestId = stage.RequestId,
                Applied = true,
                Staged = false,
                Message = "托盘程序已更新",
                FinishedUtc = DateTime.UtcNow.ToString("o")
            });
            try { Directory.Delete(pending, true); } catch { /* 残留暂存目录不影响功能 */ }
            TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.RequestPath(trayDir));
            TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.AckPath(trayDir));
            TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.ReadyPath(trayDir));
        }
        catch { /* 下次轮询重试，避免打断主服务 */ }
        return Task.CompletedTask;
    }

    private static bool IsTrayRunningCore()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("MediaLibTray"))
            {
                using (p)
                {
                    try { if (!p.HasExited) return true; } catch { /* 进程刚退出 */ }
                }
            }
        }
        catch { /* 权限不足时按未运行处理，避免卡住更新 */ }
        return false;
    }

    private static void EnsureTrayDirCore(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var sid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
            var info = new DirectoryInfo(dir);
            var sec = info.GetAccessControl();
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                sid,
                System.Security.AccessControl.FileSystemRights.Modify,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(sec);
        }
        catch { /* 非管理员环境可能无权限改 ACL，目录可写即可正常工作 */ }
    }
}
