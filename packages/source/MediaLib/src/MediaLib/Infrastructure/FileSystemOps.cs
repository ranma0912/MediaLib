using System.Runtime.InteropServices;

namespace MediaLib.Infrastructure;

/// <summary>文件系统操作统一封装：只读内容、Unicode 长路径、错误码映射。</summary>
public static class FileSystemOps
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public static void Move(string src, string dst)
    {
        if (File.Exists(dst)) throw new AppException("E-CONFLICT", "目标文件已存在", 409);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(PathUtil.LongPath(src), PathUtil.LongPath(dst));
    }

    public static void Copy(string src, string dst)
    {
        if (File.Exists(dst)) throw new AppException("E-CONFLICT", "目标文件已存在", 409);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var drive = Path.GetPathRoot(dst);
        if (!string.IsNullOrEmpty(drive) && DriveInfo.GetDrives().Any(d => d.Name.Equals(drive, StringComparison.OrdinalIgnoreCase)))
        {
            var info = DriveInfo.GetDrives().First(d => d.Name.Equals(drive, StringComparison.OrdinalIgnoreCase));
            if (info.AvailableFreeSpace < new FileInfo(src).Length)
                throw new AppException("E-SPACE", $"目标卷空间不足（需要 {new FileInfo(src).Length} 字节）", 422);
        }
        File.Copy(PathUtil.LongPath(src), PathUtil.LongPath(dst));
    }

    public static void CreateHardLink(string src, string dst)
    {
        if (File.Exists(dst)) throw new AppException("E-CONFLICT", "目标链接已存在", 409);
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
