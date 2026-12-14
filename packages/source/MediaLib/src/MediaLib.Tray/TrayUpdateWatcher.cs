using System.Diagnostics;
using System.Text;
using System.Windows.Forms;
using MediaLib.Infrastructure;

namespace MediaLib.Tray;

/// <summary>
/// 托盘侧协同：轮询后端的退出请求，在自身用户会话拉起独立重启器后退出。
/// 重启器等待 helper 写完 ready.json，应用暂存文件（若有）并重新启动新版托盘。
/// 仅托盘常规模式启用；--service-action= 提权路径不启动。
/// </summary>
internal sealed class TrayUpdateWatcher
{
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private string _lastRequestId = "";

    public TrayUpdateWatcher()
    {
        _timer = new System.Threading.Timer(_ => SafeTick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() => _timer.Change(TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(1));
    public void Stop() => _timer.Change(Timeout.Infinite, Timeout.Infinite);

    private void SafeTick()
    {
        try { Tick(); } catch { /* 协同失败不影响托盘常驻 */ }
    }

    private void Tick()
    {
        if (!OperatingSystem.IsWindows()) return;
        var request = ReadRequest(out var requestPath);
        if (request is null || string.IsNullOrWhiteSpace(request.RequestId)) return;
        var trayDir = TrayUpdateProtocol.TrayDirFromUpdates(request.UpdatesDir);
        var readyPath = TrayUpdateProtocol.ReadyPath(trayDir);

        // 新托盘被重启器拉起后会看到上一轮请求和 ready：清掉信号，避免再次退出形成循环。
        var ready = TrayUpdateProtocol.Read<TrayReady>(readyPath);
        if (ready is not null && ready.RequestId == request.RequestId)
        {
            ClearSignals(trayDir);
            lock (_gate) _lastRequestId = request.RequestId;
            return;
        }

        lock (_gate)
        {
            if (_lastRequestId == request.RequestId) return;
            _lastRequestId = request.RequestId;
        }

        if (string.IsNullOrWhiteSpace(request.BaseDir) ||
            !File.Exists(Path.Combine(request.BaseDir, "MediaLibTray.exe")))
        {
            lock (_gate) _lastRequestId = "";
            return;
        }

        string launcher;
        try { launcher = BuildRelauncher(request, trayDir, requestPath); }
        catch
        {
            lock (_gate) _lastRequestId = "";
            return;
        }
        if (!Launch(launcher))
        {
            lock (_gate) _lastRequestId = "";
            return;
        }

        TrayUpdateProtocol.Write(TrayUpdateProtocol.AckPath(trayDir), new TrayExitAck
        {
            RequestId = request.RequestId,
            LauncherStarted = true,
            AckedUtc = DateTime.UtcNow.ToString("o")
        });
        // 必须用 Environment.Exit 立即结束进程；Application.Exit 由后台线程调用时
        // 可能要等消息循环处理，导致 helper 误以为托盘仍占用文件。
        Environment.Exit(0);
    }

    private static TrayExitRequest ReadRequest(out string requestPath)
    {
        requestPath = "";
        try
        {
            // 托盘无法复用后端 AppPaths：从自身安装目录推导更新目录，与后端常规部署一致。
            var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var updatesDir = Path.Combine(baseDir, "app_data", "updates");
            requestPath = TrayUpdateProtocol.RequestPath(TrayUpdateProtocol.TrayDirFromUpdates(updatesDir));
            var request = TrayUpdateProtocol.Read<TrayExitRequest>(requestPath);
            if (request is null || string.IsNullOrWhiteSpace(request.UpdatesDir)) return request;
            // 后端在请求中写明绝对路径，优先使用，规避工作目录差异。
            requestPath = TrayUpdateProtocol.RequestPath(TrayUpdateProtocol.TrayDirFromUpdates(request.UpdatesDir));
            return TrayUpdateProtocol.Read<TrayExitRequest>(requestPath) ?? request;
        }
        catch { return null; }
    }

    private static void ClearSignals(string trayDir)
    {
        TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.RequestPath(trayDir));
        TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.AckPath(trayDir));
        TrayUpdateProtocol.TryDelete(TrayUpdateProtocol.ReadyPath(trayDir));
    }

    private static string BuildRelauncher(TrayExitRequest request, string trayDir, string requestPath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "medialib-tray-update");
        Directory.CreateDirectory(dir);

        var ready = TrayUpdateProtocol.ReadyPath(trayDir);
        var pending = TrayUpdateProtocol.PendingPath(trayDir);
        var stage = TrayUpdateProtocol.StagePath(trayDir);
        var ack = TrayUpdateProtocol.AckPath(trayDir);
        var log = Path.Combine(trayDir, "relaunch.log");

        var psFile = Path.Combine(dir, $"tray-relaunch-{Guid.NewGuid():N}.ps1");
        var cmdFile = Path.Combine(dir, $"tray-relaunch-{Guid.NewGuid():N}.cmd");
        var q = new Func<string, string>(v => "'" + (v ?? "").Replace("'", "''") + "'");

        var ps = new StringBuilder();
        ps.AppendLine("$ErrorActionPreference='Stop'");
        ps.AppendLine($"$baseDir={q(request.BaseDir)}; $trayDir={q(trayDir)}; $ready={q(ready)}; $pending={q(pending)}; $stage={q(stage)}; $req={q(requestPath)}; $ack={q(ack)}; $log={q(log)}; $reqId={q(request.RequestId)}");
        ps.AppendLine("function Log($m){ [IO.File]::AppendAllText($log, ((Get-Date).ToString('o') + ' ' + $m + [Environment]::NewLine)) }");
        ps.AppendLine("Log 'tray relauncher started'");
        ps.AppendLine("$r=$null; $t=0");
        ps.AppendLine("while ($t -lt 480) { if (Test-Path $ready) { try { $c=Get-Content $ready -Raw -Encoding UTF8 | ConvertFrom-Json; if ($c.requestId -eq $reqId) { $r=$c; break } } catch { Log ('ready parse failed: ' + $_.Exception.Message) } }; Start-Sleep -Milliseconds 500; $t++ }");
        ps.AppendLine("if ($null -eq $r) { Log ('timeout; ready exists=' + (Test-Path $ready) + '; starting existing tray'); Start-Process -FilePath (Join-Path $baseDir 'MediaLibTray.exe') -WorkingDirectory $baseDir; Remove-Item $req,$ack -Force -ErrorAction SilentlyContinue; exit }");
        ps.AppendLine("Log ('ready applied=' + $r.applied + ' staged=' + $r.staged + ' rolledBack=' + $r.rolledBack)");
        ps.AppendLine("if ($r.staged) { try { $m=Get-Content $stage -Raw | ConvertFrom-Json; foreach ($f in $m.files) { $src=Join-Path $pending $f; if (Test-Path $src) { $dst=Join-Path $baseDir $f; $d=Split-Path $dst; if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }; Copy-Item $src $dst -Force } }; Remove-Item $pending -Recurse -Force -ErrorAction SilentlyContinue; Log 'staged tray files applied' } catch { Log ('apply staged failed: ' + $_.Exception.Message) } }");
        ps.AppendLine("Start-Process -FilePath (Join-Path $baseDir 'MediaLibTray.exe') -WorkingDirectory $baseDir");
        ps.AppendLine("Log 'new tray started'");
        ps.AppendLine("Remove-Item $req,$ack,$ready -Force -ErrorAction SilentlyContinue");

        File.WriteAllText(psFile, ps.ToString(), new UTF8Encoding(false));
        var cmd = "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"" + psFile + "\"\r\ndel \"%~f0\" >nul 2>&1\r\n";
        File.WriteAllText(cmdFile, cmd, Encoding.Default);
        return cmdFile;
    }

    private static bool Launch(string scriptPath)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetTempPath()
            };
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }
}
