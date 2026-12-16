using System.Text.RegularExpressions;

namespace MediaLib.Services;

public sealed record IgnoreRuleIssue(int Line, string Rule, string Message);

/// <summary>按字面匹配，或按正则匹配后替换；空替换词表示忽略（删除）。</summary>
public sealed record IgnoreRule(string Text, string Pattern, string Replacement, bool IsRegex, Regex CompiledRegex)
{
    public string Apply(string input) => IsRegex
        ? CompiledRegex.Replace(input, Replacement)
        : input.Replace(Pattern, Replacement, StringComparison.OrdinalIgnoreCase);

    /// <summary>该规则是否会命中当前输入；用于按顺序记录链式预处理中实际生效的规则。</summary>
    public bool IsMatch(string input) => IsRegex
        ? CompiledRegex.IsMatch(input)
        : input.Contains(Pattern, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 文件名忽略/替换规则校验：每行一条。
/// 字面模式：关键字 [=&gt; 替换词]；正则模式：re:正则 [=&gt; 替换词]。
/// 保存前与运行时共用同一套解析标准，避免非法规则写库或在运行时抛异常。
/// </summary>
public static class ParseIgnoreRuleValidator
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    public const string Separator = "=>";
    public const string RegexPrefix = "re:";
    private const int MaxLength = 200;

    /// <summary>解析单行规则；注释行与空行由调用方跳过。</summary>
    public static bool TryParse(string line, out IgnoreRule rule, out string error)
    {
        rule = null;
        error = "";
        if (string.IsNullOrWhiteSpace(line))
        {
            error = "规则为空";
            return false;
        }

        var text = line.Trim();
        var first = text.IndexOf(Separator, StringComparison.Ordinal);
        if (first >= 0 && text.IndexOf(Separator, first + Separator.Length, StringComparison.Ordinal) >= 0)
        {
            error = $"每条规则最多只能包含一个 {Separator}";
            return false;
        }

        var keyword = (first >= 0 ? text.Substring(0, first) : text).Trim();
        var replacement = first >= 0 ? text.Substring(first + Separator.Length).Trim() : "";
        if (keyword.Length == 0)
        {
            error = "关键字不能为空";
            return false;
        }
        if (keyword.Length > MaxLength || replacement.Length > MaxLength)
        {
            error = $"关键字与替换词长度均不能超过 {MaxLength} 个字符";
            return false;
        }

        if (keyword.StartsWith(RegexPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var pattern = keyword.Substring(RegexPrefix.Length).Trim();
            if (pattern.Length == 0)
            {
                error = "re: 后必须填写正则表达式";
                return false;
            }
            try
            {
                var regex = new Regex(pattern, Options, MatchTimeout);
                // 静态检查替换词中的 $1 / ${name} 引用：无匹配时 Regex.Replace 不会解析替换串，
                // 因此不能依赖试替换，必须在保存阶段直接核对组号与组名。
                if (!ValidateReplacement(regex, replacement, out var replacementError))
                {
                    error = replacementError;
                    return false;
                }
                rule = new IgnoreRule(text, pattern, replacement, true, regex);
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        rule = new IgnoreRule(text, keyword, replacement, false, null);
        return true;
    }

    private static bool ValidateReplacement(Regex regex, string replacement, out string error)
    {
        error = "";
        var names = regex.GetGroupNames();
        var maxNumber = regex.GetGroupNumbers().DefaultIfEmpty(0).Max();
        for (var i = 0; i < replacement.Length; i++)
        {
            if (replacement[i] != '$' || i + 1 >= replacement.Length) continue;
            var next = replacement[i + 1];
            if (next == '$' || next == '&' || next == '`' || next == '\'' || next == '+') { i++; continue; }
            if (next == '{')
            {
                var close = replacement.IndexOf('}', i + 2);
                if (close < 0) { error = "替换词中的 ${ 缺少 }"; return false; }
                var name = replacement.Substring(i + 2, close - i - 2);
                if (name.Length == 0 || !names.Contains(name, StringComparer.Ordinal))
                {
                    error = $"替换词引用了不存在的捕获组 {name}";
                    return false;
                }
                i = close;
                continue;
            }
            if (char.IsDigit(next))
            {
                var j = i + 1;
                var digits = 0;
                while (j < replacement.Length && char.IsDigit(replacement[j]) && digits < 2) { j++; digits++; }
                var number = int.Parse(replacement.Substring(i + 1, j - i - 1));
                if (number > maxNumber)
                {
                    error = $"替换词引用了不存在的捕获组 ${number}";
                    return false;
                }
                i = j - 1;
            }
        }
        return true;
    }

    /// <summary>校验多行配置；空行与 # 注释行跳过，行号按原始文本保留。</summary>
    public static List<IgnoreRuleIssue> Validate(string text)
    {
        var issues = new List<IgnoreRuleIssue>();
        if (string.IsNullOrWhiteSpace(text)) return issues;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (!TryParse(line, out _, out var error))
                issues.Add(new IgnoreRuleIssue(i + 1, line, error));
        }
        return issues;
    }
}
