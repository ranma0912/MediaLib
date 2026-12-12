using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MediaLib.Models;

namespace MediaLib.Infrastructure;

/// <summary>
/// 服务进程重启调度器：通过前端 API 触发，返回一个“已调度”响应后，
/// 启动一个与当前进程解耦的独立 helper 进程，由 helper 等待当前进程退出后重新拉起服务。
/// 两种部署模式：
///  - 普通进程模式：helper 等待当前 PID 消失，再用原命令行/工作目录启动新进程；
///  - Windows 服务模式：helper 调用 sc stop / sc start 重启对应服务。
/// 同一时刻只允许一次重启调度；helper 与当前进程无父子依赖关系，避免父进程退出被连带终止。
/// </summary>
public sealed class RestartSupervisor
{
    private const string ServiceModeEnv = "MEDIALIB_AS_SERVICE";
    private const string ServiceNameKey = "MediaLib:WindowsServiceName";
    private const int MaxWaitSeconds = 90;

    private readonly IConfiguration _configuration;
    private readonly ILogger<RestartSupervisor> _logger;
    private int _scheduled;

    public RestartSupervisor(IConfiguration configuration, ILogger<RestartSupervisor> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsServiceMode => Environment.GetEnvironmentVariable(ServiceModeEnv) == "true";

    public string Mode => IsServiceMode ? "service" : "process";

    public string ServiceName => _configuration[ServiceNameKey] ?? "MediaLib";

    /// <summary>尝试占用一次性重启调度槽；重复请求返回 false。</summary>
    public bool TryBegin() => Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0;

    public void Reset() => Interlocked.Exchange(ref _scheduled, 0);

    /// <summary>生成 helper 脚本并返回其路径。脚本内容只含当前进程的启动信息，不来自用户输入。</summary>
    public string Prepare()
    {
        if (!OperatingSystem.IsWindows())
            throw new AppException("E-PLATFORM", "自动重启仅支持 Windows 部署", 422);

        var pid = Environment.ProcessId;
        var script = IsServiceMode
            ? BuildServiceRestartScript(pid, ServiceName)
            : BuildProcessRestartScript(pid, Directory.GetCurrentDirectory(), GetCurrentCommandLine(), AppContext.BaseDirectory);

        var dir = Path.Combine(Path.GetTempPath(), "medialib-restart");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"restart-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(file, script, Encoding.Default);
        return file;
    }

    /// <summary>启动 helper 后即刻返回。UseShellExecute 让 helper 脱离当前进程树。</summary>
    public void Launch(string scriptPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetTempPath()
        };
        Process.Start(psi);
        _logger.LogWarning("已调度服务重启（{Mode}），helper={Script}, pid={Pid}", Mode, scriptPath, Environment.ProcessId);
    }

    private string BuildServiceRestartScript(int pid, string serviceName)
    {
        var svc = Escape(serviceName);
        return $"""
@echo off
setlocal
rem 等待本进程释放端口与数据库锁后再操作 SCM
:waitpid
tasklist /FI "PID eq {pid}" 2>nul | find /I /N "{pid}" >nul
if not errorlevel 1 (
  ping -n 2 127.0.0.1 >nul
  goto waitpid
)
sc stop "{svc}" >nul 2>&1
:waitstop
sc query "{svc}" | find /I "STOPPED" >nul
if errorlevel 1 (
  ping -n 2 127.0.0.1 >nul
  goto waitstop
)
sc start "{svc}" >nul 2>&1
endlocal
del "%~f0" >nul 2>&1
""";
    }

    private string BuildProcessRestartScript(int pid, string workingDirectory, string commandLine, string baseDirectory)
    {
        var cwd = Escape(string.IsNullOrWhiteSpace(workingDirectory) ? baseDirectory : workingDirectory);
        var cmd = EscapeCommand(commandLine);
        return $"""
@echo off
setlocal
set /a tries=0
:waitpid
tasklist /FI "PID eq {pid}" 2>nul | find /I /N "{pid}" >nul
if errorlevel 1 goto launch
set /a tries+=1
if %tries% geq {MaxWaitSeconds} goto launch
ping -n 2 127.0.0.1 >nul
goto waitpid
:launch
cd /d "{cwd}"
{cmd}
endlocal
del "%~f0" >nul 2>&1
""";
    }

    /// <summary>把完整命令行中的特殊字符做 CMD 转义，避免 helper 脚本解析出错。</summary>
    private static string EscapeCommand(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return "dotnet MediaLib.dll";
        // 当前进程命令行是本进程自身的启动参数，非外部输入；仅做最小转义保持原样执行。
        return commandLine.Replace("%", "%%");
    }

    private static string Escape(string value) => (value ?? "").Replace("&", "^&").Replace("%", "%%");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetCommandLineW();

    private static string GetCurrentCommandLine() => Marshal.PtrToStringUni(GetCommandLineW()) ?? "";
}
