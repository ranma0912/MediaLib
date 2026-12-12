using System.Text.RegularExpressions;

namespace MediaLib.Services;

public sealed record ParseRuleIssue(int Line, string Pattern, string Message);

/// <summary>源文件名解析规则校验：配置保存前拦截无效正则，运行时也复用同一判定标准。</summary>
public static class ParseRuleValidator
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    public static bool TryCompile(string pattern, out Regex regex, out string error)
    {
        regex = null;
        error = "";
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "规则为空";
            return false;
        }
        try
        {
            regex = new Regex(pattern, Options, MatchTimeout);
            if (!regex.GetGroupNames().Any(g => g.Equals("title", StringComparison.OrdinalIgnoreCase)))
            {
                regex = null;
                error = "缺少 (?<title>...) 捕获组";
                return false;
            }
            return true;
        }
        catch (ArgumentException ex)
        {
            regex = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>校验多行配置；空行与 # 注释行跳过，行号按原始文本保留。</summary>
    public static List<ParseRuleIssue> Validate(string text)
    {
        var issues = new List<ParseRuleIssue>();
        if (string.IsNullOrWhiteSpace(text)) return issues;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var pattern = lines[i].Trim();
            if (pattern.Length == 0 || pattern.StartsWith("#")) continue;
            if (!TryCompile(pattern, out _, out var error))
                issues.Add(new ParseRuleIssue(i + 1, pattern, error));
        }
        return issues;
    }
}
