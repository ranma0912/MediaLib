using System.Text;
using System.Text.RegularExpressions;

namespace MediaLib.Infrastructure;

public static class PathUtil
{
    private static readonly Regex DriveLetter = new(@"^[A-Za-z]:", RegexOptions.Compiled);
    private static readonly Regex ReservedName = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>规范化路径；拒绝 .. 段与绝对路径注入。</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new AppException("E-PATH", "路径不能为空", 400);
        var p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\?\")) p = p[4..];
        if (p.Split('\\').Any(s => s == "..")) throw new AppException("E-PATH", "路径包含 .. 段，已拒绝", 400);
        if (!DriveLetter.IsMatch(p) && !p.StartsWith(@"\\")) p = Path.GetFullPath(p);
        while (p.EndsWith('\\') && p.Length > 3) p = p[..^1];
        return p;
    }

    /// <summary>NFC → 分隔符统一 → 去前缀 → 大小写折叠 → 去尾斜杠。</summary>
    public static string NormKey(string path)
    {
        var p = Normalize(path).Normalize(NormalizationForm.FormC);
        if (p.StartsWith(@"\\?\")) p = p[4..];
        return p.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
    }

    public static string FileName(string path) => Path.GetFileName(path);
    public static string Ext(string path) => (Path.GetExtension(path) ?? "").TrimStart('.').ToLowerInvariant();

    public static string VolumeId(string path)
    {
        var root = Path.GetPathRoot(Normalize(path)) ?? "";
        return root.TrimEnd('\\').ToUpperInvariant();
    }

    public static string VolumeFs(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Normalize(path));
            if (string.IsNullOrEmpty(root)) return "Unknown";
            if (root.StartsWith(@"\\")) return "UNC";
            return new DriveInfo(root).DriveFormat.ToUpperInvariant();
        }
        catch { return "Unknown"; }
    }

    public static string LongPath(string path)
    {
        var p = Normalize(path);
        return OperatingSystem.IsWindows() && !p.StartsWith(@"\\?\") && !p.StartsWith(@"\\") ? @"\\?\" + p : p;
    }

    public static string RelativeTo(string root, string path)
    {
        var r = NormKey(root).TrimEnd('\\') + "\\";
        var p = NormKey(path);
        return p.StartsWith(r) ? p[r.Length..].Replace('\\', '/') : p.Replace('\\', '/');
    }

    public static bool IsStrictChild(string root, string target) =>
        NormKey(target).StartsWith(NormKey(root).TrimEnd('\\') + "\\", StringComparison.Ordinal);

    /// <summary>glob → regex：支持 ** 跨目录、* 单段、? 单字符，大小写不敏感。</summary>
    public static bool MatchGlob(string relativePath, string pattern)
    {
        var p = pattern.Replace('\\', '/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '*' && i + 1 < p.Length && p[i + 1] == '*')
            {
                i++;
                if (i + 1 < p.Length && p[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                else sb.Append(".*");
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return Regex.IsMatch(relativePath, sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static bool IsExcluded(string root, string path, IEnumerable<string> patterns) =>
        patterns.Any(p => MatchGlob(RelativeTo(root, path), p));

    /// <summary>4.2.1 模板段清理：非法字符、保留名、结尾点空格、长度截断。</summary>
    public static string SanitizeSegment(string segment, string policy)
    {
        var s = (segment ?? "").Trim();
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (char.IsControl(c)) continue;
            if (IsIllegal(c))
            {
                if (policy == "Delete") continue;
                if (policy == "FullWidth") sb.Append(FullWidth(c));
                else { if (sb.Length == 0 || sb[^1] != '_') sb.Append('_'); }
            }
            else sb.Append(c);
        }
        s = Regex.Replace(sb.ToString(), "_+", "_").TrimEnd(' ', '.');
        var ext = Path.GetExtension(s);
        var stem = Path.GetFileNameWithoutExtension(s);
        if (ReservedName.IsMatch(stem)) s = stem + "_media" + ext;
        if (s.Length > 255) s = s[..(255 - Math.Min(ext.Length, 20))] + ext;
        return string.IsNullOrWhiteSpace(s) ? "unnamed" : s;
    }

    private static bool IsIllegal(char c) => "<>:\"/\\|?*".Contains(c) || c == '\0';

    private static char FullWidth(char c) => c switch
    {
        '<' => '＜', '>' => '＞', ':' => '：', '"' => '＂', '/' => '／', '\\' => '＼', '|' => '｜', '?' => '？', '*' => '＊',
        _ => c
    };

    /// <summary>检查路径上是否存在重解析点（联接点 / 符号链接）。</summary>
    public static bool HasReparsePoint(string path)
    {
        var current = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(current)) return false;
        var rest = path[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in rest)
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attr = File.GetAttributes(current);
                if ((attr & FileAttributes.ReparsePoint) != 0) return true;
            }
        }
        return false;
    }
}
