using System.Globalization;
using System.Text.RegularExpressions;
using MediaLib.Config;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-02：文件名与父目录线索提取。配置规则优先，内置启发式解析兜底。</summary>
public sealed class ParserService
{
    // 集数：1-4 位整数或小数（8.5 = 第 8 集下半 Part2）。小数由 ignoreRules 的 Part 映射规则产生，
    // 引擎只负责正确识别捕获组中的小数，不写死任何 "Part 2 => .5" 语义。
    private const string Ep = @"\d{1,4}(?:\.\d+)?";
    private static readonly Regex SeasonEpisode = new(@"(?:S(?<s>\d{1,2})[\s._-]*)?(?:E|EP)(?<e>" + Ep + @")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonExplicit = new(@"S(?<s>\d{1,2})\s*E(?<e>" + Ep + @")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ChineseEpisode = new(@"第\s*(?<e>" + Ep + @")\s*[集话期]", RegexOptions.Compiled);
    // 点分隔命名：片名.100.1080p.WEB-DL...，集数后面紧跟分辨率/编码等技术参数（需后视锁定）。
    private static readonly Regex DottedEpisode = new(@"(?<![0-9])(?<e>" + Ep + @")(?=[\s._-]+(?:\d{3,4}[pPiI]|[24][kK]|WEB|H[\s._-]?26[45]|x26[45]|HEVC|AVC|BDRip|BluRay|AAC|DDP|FLAC))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // 字幕组常见写法：[组名] 片名 - 08 [标签...] 或 [组名] 片名 08 [标签...]
    // 正文末尾的裸数字即集数；用后顾断言避免命中年份中间，\d{1,4} 支持四位集数与小数
    private static readonly Regex TrailingNumberEpisode = new(@"(?<![0-9])(?<e>" + Ep + @")\s*$", RegexOptions.Compiled);
    private static readonly Regex Year = new(@"(?<!\d)(19|20)\d{2}(?!\d)", RegexOptions.Compiled);
    private static readonly Regex Tech = new(@"\b(2160p|1080p|720p|480p|4K|HDR|HDR10|HEVC|AVC|10bit|8bit|H264|H265|x264|x265|WEB-DL|WEBRip|WEB|BDRip|BluRay|DVDRip|REMUX|FLAC|AAC|AC3|EAC3|DDP|CHS|CHT|GB|BIG5|MKV|MP4|MOV|AVI|TS|M2TS|VOB|RMVB|FLV|WMV|Baha|思考|字幕组|压制组)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Bracket = new(@"[\[【(（]([^\]】)）]{1,60})[\]】)）]", RegexOptions.Compiled);

    // 季标记：S2 / S02 / Season 2（大小写不敏感）。同一正则用于配置规则命中后的片名清理与内置兜底解析。
    private static readonly Regex BracketSeason = new(@"(?<!\d)(?:S|Season\s*)(?<s>\d{1,2})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PureNumber = new(@"^" + Ep + @"$", RegexOptions.Compiled);
    // 发布组常把文件哈希放进方括号（如 [Gecko] ... [EBB2E5AE]），此前会被当成第二个检索片名，
    // 拿去 TMDB/AniDB 乱搜并消耗 AniDB 的 2 秒/次配额。8/16/32 位纯十六进制一律不作为候选。
    private static readonly Regex HashTag = new(@"^(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{16}|[0-9A-Fa-f]{32})$", RegexOptions.Compiled);
    // 技术标签后紧跟的发布组后缀，如 AAC-LeagueWEB / H264-Group：去掉 "-组名" 部分，避免污染片名
    private static readonly Regex ReleaseSuffix = new(@"(?:2160p|1080p|720p|480p|4K|WEB-DL|WEBRip|BDRip|BluRay|DVDRip|REMUX|H264|H265|x264|x265|HEVC|AAC|FLAC|AC3|EAC3|DDP|10bit)-(?<g>[A-Za-z][A-Za-z0-9]*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConfigService _config;
    private readonly ILogger<ParserService> _logger;
    private RuleSet _rules;
    private IgnoreRuleSet _ignoreRules;

    public ParserService(ConfigService config, ILogger<ParserService> logger)
    {
        _config = config;
        _logger = logger;
        _rules = BuildRules(_config.Current.ParseRules);
        _ignoreRules = BuildIgnoreRules(_config.Current.IgnoreRules);
        _config.Changed += snapshot =>
        {
            Volatile.Write(ref _rules, BuildRules(snapshot.ParseRules));
            Volatile.Write(ref _ignoreRules, BuildIgnoreRules(snapshot.IgnoreRules));
        };
    }

    /// <summary>当前生效的配置规则条数（不含注释与无效规则）。</summary>
    public int RuleCount => Volatile.Read(ref _rules).Rules.Count;
    public int IgnoreRuleCount => Volatile.Read(ref _ignoreRules).Rules.Count;

    public ParseResult Parse(string path)
    {
        var original = Path.GetFileNameWithoutExtension(path) ?? "";
        var normalized = Preprocess(path);
        var name = string.IsNullOrWhiteSpace(normalized) ? original : normalized;
        var configured = TryConfiguredRules(name, path);
        return configured ?? ParseBuiltIn(path, name);
    }

    /// <summary>按配置顺序执行忽略/替换规则，返回预处理后的文件名（不含扩展名）。</summary>
    public string Preprocess(string path) => PreprocessWithTrace(path, out _);

    /// <summary>与 Preprocess 同一套执行逻辑，额外返回按顺序命中的忽略/替换规则原文。</summary>
    private string PreprocessWithTrace(string path, out List<string> matchedRules)
    {
        var name = Path.GetFileNameWithoutExtension(path) ?? "";
        matchedRules = new List<string>();
        foreach (var rule in Volatile.Read(ref _ignoreRules).Rules)
        {
            try
            {
                // 链式规则：判断命中时基于当前（上一条处理过的）名称，与 Apply 顺序一致。
                if (rule.IsMatch(name) && !matchedRules.Contains(rule.Text, StringComparer.Ordinal))
                    matchedRules.Add(rule.Text);
                name = rule.Apply(name);
            }
            catch (RegexMatchTimeoutException)
            {
                _logger.LogWarning("文件名忽略规则匹配超时，已跳过：{Rule}", rule.Text);
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning("文件名忽略规则执行失败，已跳过：{Rule} - {Message}", rule.Text, ex.Message);
            }
        }
        return Regex.Replace(name, @"\s+", " ").Trim();
    }

    /// <summary>候选对照页用：汇总源文件名、规则处理后名称、命中规则与实际检索片名。全程只读，不改变解析行为。</summary>
    public ParseTrace Trace(string path)
    {
        var original = Path.GetFileNameWithoutExtension(path) ?? "";
        var preprocessed = PreprocessWithTrace(path, out var matchedIgnoreRules);
        var name = string.IsNullOrWhiteSpace(preprocessed) ? original : preprocessed;
        // 与 Parse 使用完全相同的规则匹配路径，保证展示的命中规则与检索所用结果一致。
        // 候选只允许来自文件名本身（含文件名内的分段），不含父目录信息。
        var configured = TryConfiguredRules(name, path);
        var result = configured ?? ParseBuiltIn(path, name);
        var matchedParseRule = configured != null
            ? (result.MatchedRule ?? "配置规则")
            : "内置解析（未命中配置规则）";
        // 检索实际使用的是 parse.Candidates.Take(3)，这里如实展示前三条。
        var searchTitles = result.Candidates.Take(3).ToList();
        return new ParseTrace(original, preprocessed, matchedIgnoreRules, matchedParseRule, searchTitles);
    }

    private sealed record PatternRule(string Pattern, Regex Regex);
    private sealed record RuleSet(IReadOnlyList<PatternRule> Rules);
    private sealed record IgnoreRuleSet(IReadOnlyList<IgnoreRule> Rules);

    private IgnoreRuleSet BuildIgnoreRules(List<string> lines)
    {
        var rules = new List<IgnoreRule>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            // 与保存时校验使用同一标准；历史库中的异常配置仅跳过，不影响应用启动。
            if (!ParseIgnoreRuleValidator.TryParse(line, out var rule, out var error))
            {
                _logger.LogWarning("文件名忽略规则第 {Line} 行无效，已忽略：{Message}", i + 1, error);
                continue;
            }
            rules.Add(rule);
        }
        return new IgnoreRuleSet(rules);
    }

    private RuleSet BuildRules(List<string> lines)
    {
        var rules = new List<PatternRule>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            // 与保存时校验使用同一标准；历史库中的异常配置仅跳过，不影响应用启动。
            if (!ParseRuleValidator.TryCompile(line, out var regex, out var error))
            {
                _logger.LogWarning("文件名解析规则第 {Line} 行无效，已忽略：{Message}", i + 1, error);
                continue;
            }
            rules.Add(new PatternRule(line, regex));
        }
        return new RuleSet(rules);
    }

    /// <summary>按配置顺序逐条尝试，首个能提取出有效片名的规则立即生效。</summary>
    private ParseResult TryConfiguredRules(string name, string path)
    {
        foreach (var rule in Volatile.Read(ref _rules).Rules)
        {
            Match match;
            try { match = rule.Regex.Match(name); }
            catch (RegexMatchTimeoutException)
            {
                _logger.LogWarning("文件名解析规则匹配超时，已跳过：{Pattern}", rule.Pattern);
                continue;
            }
            if (!match.Success) continue;

            var title = Regex.Replace(match.Groups["title"].Value.Replace("　", " "), @"[._]+", " ");
            title = Clean(Tech.Replace(title, " ")).Trim(" -_–—[]【】()（）".ToCharArray());
            title = Clean(title);

            // 替换规则（如「第二季 => S2」）产生的季标记可能落入 title：
            // 配置规则命中会短路内置兜底，这里补做季提取与剔除，避免检索词带上 S2/Season 2。
            var titleSeason = BracketSeason.Match(title);
            if (titleSeason.Success)
            {
                title = Clean(BracketSeason.Replace(title, " ")).Trim(" -_–—[]【】()（）".ToCharArray());
                title = Clean(title);
            }
            if (!IsUsableTitle(title)) continue;

            var season = CaptureInt(match, "season")
                         ?? (titleSeason?.Success == true && int.TryParse(titleSeason.Groups["s"].Value, out var ts) ? ts : (int?)null);
            var episode = CaptureDouble(match, "episode");
            var year = CaptureInt(match, "year");
            if (year.HasValue && (year < 1900 || year > 2099)) year = null;
            if (year == null)
            {
                var titleYear = Year.Match(title);
                if (titleYear.Success)
                {
                    year = int.Parse(titleYear.Value);
                    title = Clean(title.Replace(titleYear.Value, " "));
                }
            }

            var tags = new List<string>();
            if (match.Groups["tags"].Success)
                tags.AddRange(Regex.Split(match.Groups["tags"].Value, @"[\s,，、|]+")
                    .Select(t => t.Trim()).Where(t => t.Length > 0));
            tags.AddRange(Tech.Matches(name).Select(m => m.Value));
            var techTags = tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var candidates = new List<string>();
            AddCandidate(candidates, title);
            // 兜底只用文件名本身，不再用父目录名（如 source/Downloads）兜底，避免检索噪音与混淆。
            if (candidates.Count == 0) AddCandidate(candidates, Path.GetFileNameWithoutExtension(path) ?? name);

            var confidence = 0.70 + (title.Length >= 3 ? 0.12 : 0) + (episode.HasValue ? 0.10 : 0)
                             + (season.HasValue ? 0.03 : 0) + (year.HasValue ? 0.05 : 0)
                             + (techTags.Count > 0 ? 0.03 : 0);
            var type = DetermineType(name, episode, year);
            return new ParseResult(candidates, type, season, episode, year, techTags,
                Math.Min(0.98, confidence), false, rule.Pattern);
        }
        return null;
    }

    private static int? CaptureInt(Match match, string group)
    {
        if (!match.Groups[group].Success) return null;
        var digits = Regex.Match(match.Groups[group].Value, @"\d{1,4}").Value;
        return int.TryParse(digits, out var value) ? value : null;
    }

    private static double? CaptureDouble(Match match, string group)
    {
        if (!match.Groups[group].Success) return null;
        var num = Regex.Match(match.Groups[group].Value, @"\d{1,4}(?:\.\d+)?").Value;
        return double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? ParseEpisode(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool IsUsableTitle(string value) =>
        value.Length >= 2 && !PureNumber.IsMatch(value) && !Tech.IsMatch(value);

    private static void AddCandidate(List<string> candidates, string value)
    {
        value = Clean(value);
        if (value.Length >= 2 && !HashTag.IsMatch(value) && !candidates.Contains(value, StringComparer.OrdinalIgnoreCase)) candidates.Add(value);
    }

    private static string DetermineType(string name, double? episode, int? year) =>
        episode != null ? (LooksAnime(name) ? "anime" : "tv")
        : LooksAnime(name) ? "anime"
        : year != null ? "movie" : "unknown";

    /// <summary>内置启发式解析：配置规则全部未命中时兜底，保持历史行为不变。</summary>
    private ParseResult ParseBuiltIn(string path, string name)
    {
        var original = Path.GetFileNameWithoutExtension(path) ?? "";
        var tags = Tech.Matches(name).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // 去掉末尾技术标签后的发布组后缀，如 AAC-LeagueWEB → AAC
        var rs = ReleaseSuffix.Match(name);
        if (rs.Success) name = name.Substring(0, rs.Index + rs.Length - rs.Groups["g"].Length - 1);

        // 方括号分段文件名（字幕组常见）：[组名][片名 S2][12][1080P]...
        var bracketFields = Bracket.Matches(name).Select(m => Clean(m.Groups[1].Value)).Where(s => s.Length >= 1).ToList();
        var body = Bracket.Replace(name, " ");
        body = Regex.Replace(body, @"[._]+", " ").Trim();

        var season = (int?)null; double? episode = null;
        var sm = SeasonExplicit.Match(body);
        if (sm.Success) { season = int.Parse(sm.Groups["s"].Value); episode = ParseEpisode(sm.Groups["e"].Value); }
        else
        {
            var em = SeasonEpisode.Match(body);
            if (em.Success) { if (em.Groups["s"].Success) season = int.Parse(em.Groups["s"].Value); episode = ParseEpisode(em.Groups["e"].Value); }
        }
        if (episode == null)
        {
            var cm = ChineseEpisode.Match(body);
            if (cm.Success) episode = ParseEpisode(cm.Groups["e"].Value);
        }
        var bodySeason = BracketSeason.Match(body);
        if (bodySeason.Success && season == null) season = int.Parse(bodySeason.Groups["s"].Value);

        // 未在 S/E、第N集 中取到集数时，尝试点分隔格式（"片名.100.1080p.WEB-DL"），
        // 再尝试正文结尾的裸集数（"片名 - 08" / "片名 08"）。
        // 季标记（S2/Season 2）里的数字不是集号：遮掉后再匹配，避免「某剧 S2」把 2 当集数。
        // 只用于集数检测；片名清洗仍用原始 body，标题中的季标记按既有逻辑剔除。
        var episodeBody = BracketSeason.Replace(body, " ");
        Match trailingEpisode = null;
        if (episode == null)
        {
            var dm = DottedEpisode.Match(episodeBody);
            if (dm.Success && !Year.IsMatch(dm.Groups["e"].Value))
            {
                episode = ParseEpisode(dm.Groups["e"].Value);
                trailingEpisode = dm;
            }
        }
        if (episode == null)
        {
            var tn = TrailingNumberEpisode.Match(episodeBody);
            if (tn.Success && !Year.IsMatch(tn.Groups["e"].Value))
            {
                episode = ParseEpisode(tn.Groups["e"].Value);
                trailingEpisode = tn;
            }
        }

        // 从括号字段中补充：片名里的 "S2"、独立的 "[12]" 集数字段
        // 含 S<n> 的括号字段一定是片名；正文已含片名时不拼接，避免把组名拼到片名后
        string bracketTitle = "";
        foreach (var field in bracketFields)
        {
            var clean = Clean(field);
            if (clean.Length == 0 || Tech.IsMatch(clean) || Year.IsMatch(clean)) continue;

            var bs = BracketSeason.Match(clean);
            if (bs.Success)
            {
                if (season == null) season = int.Parse(bs.Groups["s"].Value);
                bracketTitle = BracketSeason.Replace(clean, " ").Trim();
            }

            if (PureNumber.IsMatch(clean) && episode == null) { episode = ParseEpisode(clean); continue; }
            var em2 = SeasonEpisode.Match(clean);
            if (em2.Success)
            {
                if (em2.Groups["s"].Success && season == null) season = int.Parse(em2.Groups["s"].Value);
                if (episode == null) episode = ParseEpisode(em2.Groups["e"].Value);
            }
            if (bracketTitle.Length == 0 && clean.Length >= 2 && !PureNumber.IsMatch(clean)) bracketTitle = clean;
        }
        if (body.Length < 2 && bracketTitle.Length > 0) body = bracketTitle;
        var ym = Year.Match(body);
        var year = ym.Success ? int.Parse(ym.Value) : (int?)null;

        // 从片名中剔除技术标签、年份、季集标记
        var title = body;
        if (sm.Success) title = title.Replace(sm.Value, " ");
        else if (SeasonEpisode.IsMatch(title)) title = SeasonEpisode.Replace(title, " ");
        title = BracketSeason.Replace(title, " ");
        title = ChineseEpisode.Replace(title, " ");
        if (ym.Success) title = title.Replace(ym.Value, " ");
        title = Tech.Replace(title, " ");
        // 若集数来自正文裸数字（结尾或点分隔后），把该数字从片名去掉（不依赖替换后的位置）。
        if (trailingEpisode != null && episode == ParseEpisode(trailingEpisode.Groups["e"].Value))
        {
            var epText = Regex.Escape(trailingEpisode.Groups["e"].Value);
            title = Regex.Replace(title, @"(?<![0-9])" + epText + @"(?![0-9])", " ");
        }
        title = Regex.Replace(title, @"\s+", " ").Trim(" -_–—".ToCharArray());
        title = Clean(title);

        var candidates = new List<string>();
        AddCandidate(candidates, title);
        // 正文已解析出片名时，文件名开头方括号通常是发布组名（如 [Lilith-Raws]），
        // 不应作为检索候选，否则整名/组名优先命中导致检索不到真正的作品。
        var bracketStart = 0;
        if (body.Length >= 2 && bracketFields.Count > 0) bracketStart = 1;
        for (var i = bracketStart; i < bracketFields.Count; i++)
        {
            var field = bracketFields[i];
            if (!Tech.IsMatch(field) && !PureNumber.IsMatch(field) && !BracketSeason.IsMatch(field)) AddCandidate(candidates, field);
        }
        // 父目录不再作为候选；兜底仍取文件名分段，最后才用原始文件名。
        if (candidates.Count == 0) AddCandidate(candidates, original);

        var type = DetermineType(name, episode, year);
        var confidence = 0.45 + (title.Length >= 3 ? 0.25 : 0) + (year != null ? 0.1 : 0) + (episode != null ? 0.15 : 0) + (tags.Count > 0 ? 0.05 : 0);
        return new ParseResult(candidates, type, season, episode, year, tags, Math.Min(0.98, confidence), title.Length < 3 || candidates.Count == 0, "内置解析");
    }

    private static bool LooksAnime(string name) => Bracket.IsMatch(name) || name.Contains("OVA", StringComparison.OrdinalIgnoreCase) || name.Contains("剧场版");

    private static string Clean(string s)
    {
        s = s.Replace("　", " ").Trim();
        s = Regex.Replace(s, @"^\d{1,3}[\s._-]+", "");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
