using System.Runtime.InteropServices;

namespace MediaLib.Infrastructure;

/// <summary>文件系统操作统一封装：只读内容、Unicode 长路径、错误码映射。</summary>
public static class FileSystemOps
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>移动/覆盖落盘。overwrite=true 时直接覆盖已存在的目标（与 Copy 的覆盖语义一致）。</summary>
    public static void Move(string src, string dst, bool overwrite = false)
    {
        if (File.Exists(dst) && !overwrite) throw new AppException("E-CONFLICT", "目标文件已存在", 409);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(PathUtil.LongPath(src), PathUtil.LongPath(dst), overwrite);
    }

    /// <summary>复制/覆盖落盘。overwrite=true 时直接覆盖已存在的目标。</summary>
    public static void Copy(string src, string dst, bool overwrite = false)
    {
        if (File.Exists(dst) && !overwrite) throw new AppException("E-CONFLICT", "目标文件已存在", 409);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var drive = Path.GetPathRoot(dst);
        if (!string.IsNullOrEmpty(drive) && DriveInfo.GetDrives().Any(d => d.Name.Equals(drive, StringComparison.OrdinalIgnoreCase)))
        {
            var info = DriveInfo.GetDrives().First(d => d.Name.Equals(drive, StringComparison.OrdinalIgnoreCase));
            if (info.AvailableFreeSpace < new FileInfo(src).Length)
                throw new AppException("E-SPACE", $"目标卷空间不足（需要 {new FileInfo(src).Length} 字节）", 422);
        }
        File.Copy(PathUtil.LongPath(src), PathUtil.LongPath(dst), overwrite);
    }

    /// <summary>
    /// 硬链接落盘。overwrite=true 时先删除已存在的目标链接再重建——CreateHardLinkW 本身不支持覆盖，
    /// 这是 HardLink 策略下 overwrite 与其它策略「直接覆盖」的物理语义差异所在。
    /// </summary>
    public static void CreateHardLink(string src, string dst, bool overwrite = false)
    {
        if (File.Exists(dst))
        {
            if (!overwrite) throw new AppException("E-CONFLICT", "目标链接已存在", 409);
            File.Delete(PathUtil.LongPath(dst));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        if (!CreateHardLinkW(PathUtil.LongPath(dst), PathUtil.LongPath(src), IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            var msg = err switch
            {
                17 => "目标已存在（E-CONFLICT）",
                18 => "源与目标不在同一卷，硬链接不可用（E-VOLUME）",
                31 => "设备不支持硬链接，可能不是 NTFS 卷（E-VOLUME）",
                1301 => "硬链接数超过 1023 上限（E-LINKLIMIT）",
                5 => "权限不足（E-FILE）",
                _ => $"创建硬链接失败，Win32 错误码 {err}（E-FILE）"
            };
            var cls = err is 17 ? "E-CONFLICT" : err is 18 or 31 ? "E-VOLUME" : err == 1301 ? "E-LINKLIMIT" : "E-FILE";
            throw new AppException(cls, msg, 422);
        }
    }

    public static void Delete(string path)
    {
        if (File.Exists(path)) File.Delete(PathUtil.LongPath(path));
    }

    /// <summary>
    /// Rename 冲突策略：为目标生成尚未占用的自动重命名路径，格式 name_1.ext / name_2.ext …
    /// 同时排除磁盘已存在文件与 reserved（本批次已规划目标，避免同批次互相覆盖）。
    /// </summary>
    public static string NextAvailableName(string target, IEnumerable<string> reserved = null)
    {
        var dir = Path.GetDirectoryName(target)!;
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        var taken = new HashSet<string>(reserved ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(candidate) && !taken.Contains(PathUtil.NormKey(candidate)))
            {
                taken.Add(PathUtil.NormKey(candidate));
                return candidate;
            }
        }
    }

    /// <summary>执行期落盘决策：Skip=跳过物理操作但视为已整理；Overwrite=覆盖/重建；Target=最终落盘路径。</summary>
    public sealed record ExecuteDecision(string Target, bool Skip, bool Overwrite);

    /// <summary>
    /// 执行前复查目标占用（规划后到执行间可能被外部写入），按冲突策略给出最终落盘决策。
    /// plannedSkip 为规划期已判定 Skip 的目标，直接跳过物理操作。
    /// </summary>
    public static ExecuteDecision Decide(string plannedTarget, string conflictPolicy, bool plannedSkip = false)
    {
        if (plannedSkip) return new ExecuteDecision(plannedTarget, true, false);
        if (!File.Exists(plannedTarget)) return new ExecuteDecision(plannedTarget, false, false);
        return conflictPolicy switch
        {
            "Overwrite" => new ExecuteDecision(plannedTarget, false, true),
            "Rename" => new ExecuteDecision(NextAvailableName(plannedTarget), false, false),
            _ => new ExecuteDecision(plannedTarget, true, false) // Skip
        };
    }

    public static (long Size, string Mtime) Probe(string path)
    {
        var fi = new FileInfo(PathUtil.LongPath(path));
        return (fi.Length, fi.LastWriteTimeUtc.ToString("o"));
    }

    public static bool TryOpenRead(string path)
    {
        try { using var fs = new FileStream(PathUtil.LongPath(path), FileMode.Open, FileAccess.Read, FileShare.None); return fs.Length >= 0; }
        catch { return false; }
    }

    public static string DetectContainer(string path)
    {
        var ext = PathUtil.Ext(path);
        return ext switch
        {
            "mkv" or "webm" => "Matroska", "mp4" or "m4v" or "mov" => "MP4", "avi" => "AVI",
            "ts" or "m2ts" => "MPEG-TS", "flac" => "FLAC", "mp3" => "MP3", "wav" => "WAV",
            _ => ext.ToUpperInvariant()
        };
    }
}
