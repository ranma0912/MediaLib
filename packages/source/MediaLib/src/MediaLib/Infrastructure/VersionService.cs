#nullable enable
using System.Text.RegularExpressions;

namespace MediaLib.Infrastructure;

/// <summary>
/// 版本信息唯一真相源：读取部署目录下的 VERSION.txt（发布包内已有），供侧栏与「关于」页展示。
/// 发布/源码包更新 VERSION.txt 后无需改前端代码；开发态无该文件时回退为“开发构建”。
/// </summary>
public sealed class VersionService
{
    private static readonly Regex ReleaseNotePathRegex = new(
        @"docs/release-notes/[A-Za-z0-9._-]+\.txt", RegexOptions.Compiled);

    private readonly string _rootDir;
    public VersionInfo Info { get; }

    public VersionService()
    {
        // 优先程序目录（Windows 服务与常规部署一致），其次当前工作目录（源码调试）。
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "VERSION.txt"),
            AppPaths.Resolve("VERSION.txt")
        };
        var file = candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        VersionInfo info;
        if (file is null)
        {
            info = new VersionInfo("开发构建", "未打包", "", "");
            _rootDir = AppContext.BaseDirectory;
        }
        else
        {
            _rootDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? AppContext.BaseDirectory;
            string version = "未标注", edition = "", buildDate = "", releaseNote = "";
            try
            {
                foreach (var line in File.ReadAllLines(file))
                {
                    var colon = line.IndexOf(':');
                    if (colon < 0) continue;
                    var key = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (key == "版本")
                    {
                        var parts = value.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                        version = parts.Length > 0 ? parts[0] : "未标注";
                        edition = parts.Length > 1 ? parts[1].Trim().Trim('（', '）', '(', ')') : "";
                    }
                    else if (key == "构建日期") buildDate = value;
                    else if (key == "版本说明")
                    {
                        // 只接受发布说明目录内的相对 .txt，避免 VERSION.txt 被改写后读取任意路径。
                        var m = ReleaseNotePathRegex.Match(value);
                        if (m.Success) releaseNote = m.Value;
                    }
                }
            }
            catch (IOException) { Info = new VersionInfo("开发构建", "版本文件读取失败", "", ""); _rootDir = AppContext.BaseDirectory; return; }
            catch (UnauthorizedAccessException) { Info = new VersionInfo("开发构建", "版本文件读取失败", "", ""); _rootDir = AppContext.BaseDirectory; return; }
            info = new VersionInfo(version, edition, buildDate, releaseNote);
        }
        Info = info;
    }

    /// <summary>读取版本说明正文；无对应文件返回 null。</summary>
    public string? ReadReleaseNote()
    {
        var relative = Info.ReleaseNote;
        if (string.IsNullOrEmpty(relative) || !ReleaseNotePathRegex.IsMatch(relative)) return null;
        try
        {
            var full = Path.GetFullPath(Path.Combine(_rootDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            var root = Path.GetFullPath(_rootDir) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
            return File.ReadAllText(full);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

public sealed record VersionInfo(string Version, string Edition, string BuildDate, string ReleaseNote);
