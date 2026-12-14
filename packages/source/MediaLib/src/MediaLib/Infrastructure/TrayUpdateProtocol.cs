using System.Text.Json;

namespace MediaLib.Infrastructure;

/// <summary>
/// 主服务与托盘之间的自更新协作协议。文件放在安装目录 app_data/updates/tray，
/// 由后端创建并授予普通用户写权限；托盘在自身用户会话内读取请求、写回执并拉起重启器。
/// 该文件由托盘项目以链接方式共用，避免两端协议漂移。
/// </summary>
public static class TrayUpdateProtocol
{
    public const string SubDir = "app_data/updates/tray";
    public const string RequestFile = "exit-request.json";
    public const string AckFile = "exit-ack.json";
    public const string ReadyFile = "ready.json";
    public const string PendingDir = "pending";
    public const string StageFile = "stage.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string ResolveTrayDir(string baseDir) => Path.GetFullPath(Path.Combine(baseDir, SubDir));
    public static string TrayDirFromUpdates(string updatesDir) => Path.GetFullPath(Path.Combine(updatesDir, "tray"));

    public static string RequestPath(string trayDir) => Path.Combine(trayDir, RequestFile);
    public static string AckPath(string trayDir) => Path.Combine(trayDir, AckFile);
    public static string ReadyPath(string trayDir) => Path.Combine(trayDir, ReadyFile);
    public static string PendingPath(string trayDir) => Path.Combine(trayDir, PendingDir);
    public static string StagePath(string trayDir) => Path.Combine(PendingPath(trayDir), StageFile);

    public static T Read<T>(string path) where T : class
    {
        try
        {
            return !File.Exists(path) ? null : JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
        }
        catch { return null; }
    }

    public static void Write(string path, object value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions), System.Text.Encoding.UTF8);
        File.Move(tmp, path, true);
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 状态文件清理失败不影响主流程 */ }
    }
}

/// <summary>后端通知托盘退出。baseDir/updatesDir 使用绝对路径，避免服务与托盘基准目录不一致。</summary>
public sealed class TrayExitRequest
{
    public string RequestId { get; set; } = "";
    public string Target { get; set; } = "";
    public string BaseDir { get; set; } = "";
    public string UpdatesDir { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
}

/// <summary>托盘确认：已在自身会话拉起重启器，即将退出。</summary>
public sealed class TrayExitAck
{
    public string RequestId { get; set; } = "";
    public bool LauncherStarted { get; set; }
    public string AckedUtc { get; set; } = "";
}

/// <summary>helper 写入的替换结果。托盘重启器据此决定直接启动、应用暂存文件或保持原样。</summary>
public sealed class TrayReady
{
    public string RequestId { get; set; } = "";
    public bool Applied { get; set; }
    public bool Staged { get; set; }
    public bool RolledBack { get; set; }
    public string Message { get; set; } = "";
    public string FinishedUtc { get; set; } = "";
}

/// <summary>托盘文件未能直接替换时的暂存清单，待托盘退出后由后端或重启器应用。</summary>
public sealed class TrayStageManifest
{
    public string RequestId { get; set; } = "";
    public string Target { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string CreatedUtc { get; set; } = "";
}
