using System.Text.Json;
using System.Text.RegularExpressions;
using Fluid;

namespace MediaLib.Config;

/// <summary>
/// 配置输入合规校验：写库前按 ValueType + key 特定规则逐项校验，
/// 防止中文全角引号 / 非法 JSON / 越界数值等脏数据静默写入后被消费端吞异常变默认值。
/// 前端 Settings.vue 保留同构规则，用于输入即时提示与保存拦截。
/// </summary>
public static class ConfigValidator
{
    public sealed record Issue(string Key, string Message);

    /// <summary>命名模板可用变量白名单。目录层级要素与兼容的历史变量都在此列。</summary>
    public static readonly HashSet<string> TemplateVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "category", "region", "genre", "title", "original_title", "year", "season",
        "episode", "part", "episode_title", "episode_count", "resolution", "source", "ext"
    };

    /// <summary>相对整理根目录的最大目录层数（末段为文件名，不计入）。</summary>
    public const int MaxDirectoryLevels = 3;

    /// <summary>Liquid 语言自身的标签/关键字，不参与变量白名单判定。</summary>
    private static readonly HashSet<string> LiquidKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "else", "elsif", "endif", "unless", "endunless", "for", "endfor", "case", "when", "endcase",
        "break", "continue", "assign", "capture", "endcapture", "include", "render", "comment", "endcomment", "raw", "endraw"
    };

    private static readonly FluidParser LiquidParser = new();

    /// <summary>
    /// 模板静态校验：Liquid 语法合法、变量在白名单内、末段含 ext、目录段数 ≤ 三层。
    /// 后端用 Fluid 真实解析，前端 Settings.vue 做同构的轻量闭合/配对检查。
    /// 运行时由 PlanService 对渲染后的实际段数再做一次动态校验（空变量与条件块会塌缩段）。
    /// </summary>
    public static Issue ValidateTemplate(string key, string template)
    {
        var raw = template ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return new Issue(key, "模板不能为空");

        // 旧版 {var} 单花括号先升级为 {{var}}，再用 Fluid 做真实语法解析
        var source = Regex.Replace(raw, @"(?<!\{)\{(\w+)\}(?!\})", m => "{{" + m.Groups[1].Value + "}}");
        if (!LiquidParser.TryParse(source, out _, out var errors))
            return new Issue(key, "Liquid 语法错误：" + string.Join("；", errors));

        // 提取 {{var}} 与 {% if/elsif/unless/case/when var %} 里的变量，排除 Liquid 关键字
        var names = Regex.Matches(source, @"\{\{\s*(\w+)")
            .Concat(Regex.Matches(source, @"\{%\s*(?:if|elsif|unless|case|when)\s+(\w+)"))
            .Select(m => m.Groups[1].Value)
            .Where(v => !LiquidKeywords.Contains(v) && !TemplateVariables.Contains(v))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count > 0)
            return new Issue(key, $"未知变量 {{{string.Join("}, {", names)}}}；可用变量：{string.Join(", ", TemplateVariables.OrderBy(x => x))}");

        var segments = raw.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return new Issue(key, "模板不能为空");
        if (!Regex.IsMatch(segments[^1], @"(?:\{\{\s*ext\s*\}\}|\{ext\})", RegexOptions.IgnoreCase))
            return new Issue(key, "模板末段（文件名）必须包含 {{ext}} 或 {ext}");
        var dirLevels = segments.Length - 1;
        if (dirLevels > MaxDirectoryLevels)
            return new Issue(key, $"目录层级 {dirLevels} 超过上限 {MaxDirectoryLevels}（相对整理根目录，文件名不计入）");
        return null;
    }

    // 枚举型配置项：值必须落在候选集合（大小写不敏感）。
    private static readonly Dictionary<string, string[]> Enums = new(StringComparer.OrdinalIgnoreCase)
    {
        ["auth.mode"] = new[] { "App", "None" },
        ["ops.logLevel"] = new[] { "Debug", "Information", "Warning", "Error" },
        ["template.illegalCharPolicy"] = new[] { "ReplaceUnderscore", "Remove", "ReplaceHyphen" },
        ["strategy.default"] = new[] { "HardLink", "Copy", "Move", "Symlink" },
        ["strategy.conflictPolicy"] = new[] { "Skip", "Overwrite", "Rename" },
        ["strategy.autoConfirmMode"] = new[] { "Direct", "Manual", "Off" },
        ["match.language"] = new[] { "zh-CN", "en-US", "ja-JP" },
    };

    // Int 型业务下限 / 上限（含边界）。未列出的仅要求可解析为非负整数。
    private static readonly Dictionary<string, (long? Min, long? Max)> IntRanges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["match.autoThreshold"] = (0, 100),
        ["tmdb.timeoutMs"] = (1000, 300000),
        ["tmdb.retryMax"] = (0, 10),
        ["tmdb.maxRequestsPerSecond"] = (1, 40),
        ["anidb.maxPagesPer2s"] = (1, 100),
        ["watch.internalBufferSize"] = (4096, 65536),
        ["ops.backupRetention"] = (1, 365),
        ["poster.intervalHours"] = (1, 168),
        ["poster.batchSize"] = (1, 1000),
        ["poster.maxFailures"] = (1, 100),
        ["poster.cooldownDays"] = (1, 365),
    };

    /// <summary>校验单个配置项，返回问题说明；null 表示合规。</summary>
    public static Issue Validate(ConfigItem item)
    {
        var key = item.Group + "." + item.Key;
        var value = item.Value ?? "";

        // 凭据项为空或用掩码表示保持原值，跳过校验。
        if (item.IsCredential) return null;

        // 全角/弯引号是本次事故根因：JSON 类型里必须显式拦截并给出可操作提示。
        if (item.ValueType == "Json" && HasFullWidthQuote(value))
            return new Issue(key, "包含中文全角引号（“ ” ‘ ’），请改为英文半角引号 \" ' ");

        // 枚举型配置在 Definitions 里未显式声明 ValueType（默认 String），
        // 因此必须优先按 key 校验取值，不能被后面的 String 分支放过。
        if (Enums.TryGetValue(key, out var enumValues) &&
            !enumValues.Any(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase)))
            return new Issue(key, $"取值必须是：{string.Join(" / ", enumValues)}");

        // 命名模板：静态校验变量白名单 + 目录层级上限
        if (key is "template.movie" or "template.series")
        {
            var tplIssue = ValidateTemplate(key, value);
            if (tplIssue != null) return tplIssue;
        }

        switch (item.ValueType)
        {
            case "Json":
                return ValidateJson(key, value);
            case "Int":
                return ValidateInt(key, value);
            case "Bool":
                return !bool.TryParse(value, out _)
                    ? new Issue(key, "必须为 true 或 false") : null;
            case "Lines":
            case "String":
            default: // 其余为自由文本配置（枚举已在上方优先校验）
                return null;
        }
    }

    /// <summary>校验一批配置，返回全部问题（供一次性反馈）。</summary>
    public static List<Issue> ValidateAll(IEnumerable<ConfigItem> items)
    {
        var issues = new List<Issue>();
        foreach (var i in items)
        {
            var issue = Validate(i);
            if (issue != null) issues.Add(issue);
        }
        return issues;
    }

    private static bool HasFullWidthQuote(string s) =>
        s.IndexOfAny(new[] { '\u201C', '\u201D', '\u2018', '\u2019', '\uFF02', '\uFF07' }) >= 0;

    private static Issue ValidateJson(string key, string value)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(value); }
        catch (JsonException) { return new Issue(key, "不是合法的 JSON，请检查括号、逗号与引号"); }
        using (doc)
        {
            // 数组型 JSON：元素必须是字符串且非空。
            if (key is "scan.roots" or "scan.excludePatterns" or "scan.extWhitelist" or "match.sourcePriority" or "strategy.fallbackChain" or "template.genrePriority")
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return new Issue(key, "必须是 JSON 数组，例如 [\"值1\",\"值2\"]");
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
                        return new Issue(key, "数组元素必须是非空字符串");
                }
                if (key == "scan.roots")
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var p = el.GetString()!;
                        if (p.Split('\\', '/').Any(s => s == "..")) return new Issue(key, "扫描根路径不能包含 .. 段");
                    }
                }
            }
            else if (key == "queue.maxConcurrencyByType")
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return new Issue(key, "必须是 JSON 对象，例如 {\"Scan\":1}");
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var n) || n < 1)
                        return new Issue(key, "各项并发数必须是不小于 1 的整数");
            }
        }
        return null;
    }

    private static Issue ValidateInt(string key, string value)
    {
        if (!long.TryParse(value, out var n)) return new Issue(key, "必须为整数");
        if (IntRanges.TryGetValue(key, out var range))
        {
            if (range.Min.HasValue && n < range.Min.Value) return new Issue(key, $"不能小于 {range.Min.Value}");
            if (range.Max.HasValue && n > range.Max.Value) return new Issue(key, $"不能大于 {range.Max.Value}");
        }
        else if (n < 0) return new Issue(key, "不能为负数");
        return null;
    }
}
