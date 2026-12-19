using System.Globalization;
using MediaLib.Data;
using MediaLib.Infrastructure;

namespace MediaLib.Services;

/// <summary>
/// 统一日志查询：把数据库任务日志（task_logs）与按日分割的后端运行日志
/// （app_data/logs/medialib-yyyyMMdd.log）合并为单一按时间倒序的数据源。
/// 两类日志级别、分类字段名不同，这里归一到同一组展示字段，并提供稳定 id
/// 供仪表板跳转到日志中心定位到具体记录。
/// </summary>
public sealed class UnifiedLogService
{
    private readonly Db _db;
    private readonly RuntimeLogService _runtime;

    public UnifiedLogService(Db db, RuntimeLogService runtime)
    { _db = db; _runtime = runtime; }

    /// <summary>
    /// 查询统一日志。level/category/keyword/from/to 均为可选筛选；
    /// focusId 命中时自动定位到其所在页，并在条目上标记 focused=true。
    /// </summary>
    public async Task<object> QueryAsync(
        int page, int size, string level, string category, string keyword,
        string from, string to, string focusId)
    {
        var all = await CollectAsync();

        if (!string.IsNullOrWhiteSpace(level))
            all = all.Where(x => string.Equals(x.Level, level, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(category))
            all = all.Where(x => x.Category != null && x.Category.Contains(category.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            all = all.Where(x => (x.Summary?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)
                              || (x.Detail?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)
                              || (x.Task?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }
        // 时间筛选：本地"yyyy-MM-dd HH:mm:ss.fff"定长，可按字典序比较日期边界。
        if (!string.IsNullOrWhiteSpace(from))
        {
            var f = from.Trim().Length <= 10 ? from.Trim() + " 00:00:00.000" : from.Trim();
            all = all.Where(x => string.CompareOrdinal(x.Time, f) >= 0).ToList();
        }
        if (!string.IsNullOrWhiteSpace(to))
        {
            var t = to.Trim().Length <= 10 ? to.Trim() + " 23:59:59.999" : to.Trim();
            all = all.Where(x => string.CompareOrdinal(x.Time, t) <= 0).ToList();
        }

        var ordered = all.OrderByDescending(x => x.SortKey).ThenByDescending(x => x.Seq).ToList();
        var total = ordered.Count;
        if (page < 1) page = 1;
        size = Math.Clamp(size, 1, 200);

        // 定位：仪表板点击的错误条目可能在任意页，找到后把页码改到它所在页。
        string focused = "";
        if (!string.IsNullOrWhiteSpace(focusId))
        {
            var idx = ordered.FindIndex(x => x.Id == focusId);
            if (idx >= 0)
            {
                page = idx / size + 1;
                focused = focusId;
            }
        }
        var items = ordered.Skip((page - 1) * size).Take(size).ToList();
        foreach (var it in items) it.Focused = it.Id == focused;
        // 详情字段不随列表下发给前端（点击时单独取），避免列表响应过大。
        var list = items.Select(x => new Dictionary<string, object>
        {
            ["id"] = x.Id, ["source"] = x.Source, ["time"] = x.Time, ["level"] = x.Level,
            ["task"] = x.Task, ["category"] = x.Category, ["summary"] = x.Summary, ["focused"] = x.Focused
        }).ToList();
        return new { items = list, total, page, size, focused };
    }

    /// <summary>按稳定 id 取单条完整详情，供日志中心展开与仪表板跳转使用。</summary>
    public async Task<object> DetailAsync(string id)
    {
        var all = await CollectAsync();
        var hit = all.FirstOrDefault(x => x.Id == id);
        if (hit == null) return null;
        return new Dictionary<string, object>
        {
            ["id"] = hit.Id, ["source"] = hit.Source, ["time"] = hit.Time, ["level"] = hit.Level,
            ["task"] = hit.Task, ["category"] = hit.Category, ["summary"] = hit.Summary,
            ["detail"] = hit.Detail, ["fields"] = hit.Fields
        };
    }

    /// <summary>仪表板「最严重错误」：仅 Error/Critical 且有错误分类的任务日志与运行日志，最近 10 条。</summary>
    public async Task<List<object>> SevereAsync(int limit = 10)
    {
        var all = await CollectAsync();
        return all.Where(x => IsSevere(x.Level, x.Source, x.Category))
            .OrderByDescending(x => x.SortKey).ThenByDescending(x => x.Seq)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(x => (object)new Dictionary<string, object>
            {
                ["id"] = x.Id, ["source"] = x.Source, ["time"] = x.Time, ["level"] = x.Level,
                ["task"] = x.Task, ["category"] = x.Category, ["summary"] = x.Summary
            }).ToList();
    }

    private static bool IsSevere(string level, string source, string category)
    {
        if (string.Equals(level, "Critical", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(level, "Error", StringComparison.OrdinalIgnoreCase)) return false;
        // 运行日志分类为 logger 名，任务日志分类为错误码；两者都算严重错误。
        return !string.IsNullOrWhiteSpace(category);
    }

    private async Task<List<UnifiedEntry>> CollectAsync()
    {
        var result = new List<UnifiedEntry>();
        long seq = 0;

        var rows = await _db.QueryAsync(
            "SELECT id,task_id,task_type,level,message,state,file,api,elapsed_ms,error_code,created_at FROM task_logs");
        foreach (var r in rows)
        {
            var rawTime = r["created_at"] as string ?? "";
            var local = ParseTaskTime(rawTime);
            var level = NormalizeLevel(r["level"] as string ?? "Info");
            var code = r["error_code"] as string ?? "";
            var taskType = r["task_type"] as string ?? "";
            var taskId = r["task_id"] as string ?? "";
            result.Add(new UnifiedEntry
            {
                Id = "task:" + Convert.ToInt64(r["id"]),
                Source = "任务日志",
                SortKey = local.Ticks,
                Seq = seq++,
                Time = local.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                Level = level,
                Task = taskType + (string.IsNullOrWhiteSpace(taskId) ? "" : " · " + taskId),
                Category = string.IsNullOrWhiteSpace(code) ? taskType : code,
                Summary = Truncate(r["message"] as string ?? ""),
                Detail = r["message"] as string ?? "",
                Fields = new
                {
                    id = Convert.ToInt64(r["id"]), task_id = taskId, task_type = taskType,
                    level = level, error_code = code, state = r["state"] as string ?? "",
                    file = r["file"] as string ?? "", api = r["api"] as string ?? "",
                    elapsed_ms = r["elapsed_ms"], created_at = rawTime
                }
            });
        }

        var rt = await _runtime.QueryAsync(1, 1000000, "", "");
        foreach (var x in rt.Items)
        {
            var local = ParseRuntimeTime(x.Time);
            result.Add(new UnifiedEntry
            {
                Id = $"runtime:{x.File}:{x.Line}",
                Source = "运行日志",
                SortKey = local.Ticks,
                Seq = seq++,
                Time = local.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                Level = NormalizeLevel(x.Level),
                Task = x.Category,
                Category = x.Category,
                Summary = Truncate(x.Message),
                Detail = string.IsNullOrWhiteSpace(x.Detail) ? x.Message : x.Message + "\n" + x.Detail,
                Fields = new
                {
                    file = x.File, line = x.Line, level = x.Level,
                    category = x.Category, message = x.Message, time = x.Time
                }
            });
        }
        return result;
    }

    private static DateTime ParseTaskTime(string s)
    {
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var utc))
            return utc.ToLocalTime();
        return DateTime.MinValue;
    }

    private static DateTime ParseRuntimeTime(string s)
    {
        if (DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var alt) ? alt : DateTime.MinValue;
    }

    private static string NormalizeLevel(string raw) => raw.ToUpperInvariant() switch
    {
        "DBG" or "DEBUG" => "Debug",
        "INF" or "INFO" => "Info",
        "WRN" or "WARNING" => "Warning",
        "ERR" or "ERROR" => "Error",
        "CRT" or "CRITICAL" or "FATAL" => "Critical",
        _ => string.IsNullOrWhiteSpace(raw) ? "Info" : raw
    };

    private static string Truncate(string s)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 200 ? s : s[..200] + "…";
    }

    private sealed class UnifiedEntry
    {
        public string Id { get; init; } = "";
        public string Source { get; init; } = "";
        public long SortKey { get; init; }
        public long Seq { get; init; }
        public string Time { get; init; } = "";
        public string Level { get; init; } = "";
        public string Task { get; init; } = "";
        public string Category { get; init; } = "";
        public string Summary { get; init; } = "";
        public string Detail { get; init; } = "";
        public object Fields { get; init; } = new();
        public bool Focused { get; set; }
    }
}
