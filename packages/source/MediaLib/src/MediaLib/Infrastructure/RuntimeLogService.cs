using System.Text;
using System.Text.RegularExpressions;

namespace MediaLib.Infrastructure;

/// <summary>
/// 后端运行日志只读查询：解析 app_data/logs/medialib-yyyyMMdd.log（由 DailyFileLoggerProvider 写入），
/// 跨日志文件按时间倒序分页。日志文件以 FileShare.ReadWrite 追加，读取时必须允许共享，避免占用写入。
/// </summary>
public sealed class RuntimeLogService
{
    private readonly string _directory;

    // 单行格式：yyyy-MM-dd HH:mm:ss.fff [级别] [分类] 消息；缩进的异常堆栈属于上一条日志的续行。
    private static readonly Regex HeaderRegex = new(
        @"^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<level>[A-Z]{3})\] \[(?<category>[^\]]*)\] (?<message>.*)$",
        RegexOptions.Compiled);

    public RuntimeLogService(IConfiguration configuration)
    {
        _directory = AppPaths.Resolve(configuration["MediaLib:LogDirectory"] ?? "app_data/logs");
    }

    /// <summary>返回当前筛选条件下的某一页；Total 为筛选后的总条数。</summary>
    public Task<(List<RuntimeLogEntry> Items, int Total)> QueryAsync(
        int page, int size, string level = "", string keyword = "")
    {
        var all = new List<RuntimeLogEntry>();
        if (Directory.Exists(_directory))
        {
            // 文件名带日期：倒序即最近日期优先。
            var files = Directory.GetFiles(_directory, "medialib-*.log")
                .OrderByDescending(Path.GetFileName)
                .ToArray();

            long seq = 0;
            foreach (var path in files)
            {
                var name = Path.GetFileName(path);
                RuntimeLogEntry current = null;
                var lineNo = 0;
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(fs, new UTF8Encoding(false));
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        lineNo++;
                        var m = HeaderRegex.Match(line);
                        if (m.Success)
                        {
                            current = new RuntimeLogEntry
                            {
                                Time = m.Groups["time"].Value,
                                Level = m.Groups["level"].Value,
                                Category = m.Groups["category"].Value,
                                Message = m.Groups["message"].Value,
                                File = name,
                                Line = lineNo,
                                Seq = ++seq
                            };
                            all.Add(current);
                        }
                        else if (current != null && !string.IsNullOrWhiteSpace(line))
                        {
                            // 异常堆栈/续行归属上一条日志；限制长度避免单条过大。
                            if (current.Detail.Length < 8000)
                                current.Detail += line + "\n";
                        }
                    }
                }
                catch (IOException) { }                  // 日志滚动或短暂占用时跳过本次读取
                catch (UnauthorizedAccessException) { }
            }
        }

        if (!string.IsNullOrWhiteSpace(level))
            all = all.Where(x => string.Equals(x.Level, level, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            all = all.Where(x => x.Message.Contains(k, StringComparison.OrdinalIgnoreCase)
                              || x.Category.Contains(k, StringComparison.OrdinalIgnoreCase)
                              || x.Detail.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // 时间字符串定长且零填充，可直接字典序倒序；同毫秒按原始写入顺序倒序（后写的在前）。
        var ordered = all.OrderByDescending(x => x.Time).ThenByDescending(x => x.Seq).ToList();
        var items = ordered.Skip((page - 1) * size).Take(size).ToList();
        return Task.FromResult((items, ordered.Count));
    }
}

/// <summary>一条后端运行日志（含归属它的异常堆栈续行）。</summary>
public sealed class RuntimeLogEntry
{
    public string Time { get; set; } = "";
    public string Level { get; set; } = "";
    public string Category { get; set; } = "";
    public string Message { get; set; } = "";
    public string Detail { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }
    public long Seq { get; set; }
}
