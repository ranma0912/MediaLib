using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaLib.Data;
using MediaLib.Models;
using MediaLib.Services;
using Microsoft.AspNetCore.DataProtection;

namespace MediaLib.Config;

public sealed record ConfigItem(string Group, string Key, string Value, string ValueType = "String", bool RequiresRestart = false, bool IsCredential = false);

/// <summary>不可变配置快照，读端唯一入口（SDD 3.3.1）。</summary>
public sealed class ConfigSnapshot
{
    private readonly Dictionary<string, string> _values;
    public long Version { get; }
    public ConfigSnapshot(Dictionary<string, string> values, long version) { _values = values; Version = version; }
    public string Str(string key, string fallback = "") => _values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;
    public int Int(string key, int fallback) => int.TryParse(Str(key), out var v) ? v : fallback;
    public bool Bool(string key, bool fallback) => bool.TryParse(Str(key), out var v) ? v : fallback;
    public double Double(string key, double fallback) => double.TryParse(Str(key), out var v) ? v : fallback;
    // 写库前已由 ConfigValidator 拦截非法 JSON（含全角引号）；此处 catch 仅作防御，
    // 正常情况下不会触发。若因历史脏数据触发，交由消费端（如 ScanService）报告为空并拒绝危险操作。
    public List<string> List(string key) { try { return JsonSerializer.Deserialize<List<string>>(Str(key, "[]")) ?? new(); } catch { return new(); } }
    public T Json<T>(string key, T fallback = default) { try { var s = Str(key); return string.IsNullOrEmpty(s) ? fallback : JsonSerializer.Deserialize<T>(s); } catch { return fallback; } }

    /// <summary>按行读取文本配置；空行保留给配置页展示，由消费端自行忽略注释。</summary>
    public List<string> Lines(string key) => Str(key)
        .Replace("\r\n", "\n").Replace('\r', '\n')
        .Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    public List<string> ScanRoots => List("scan.roots");
    public List<string> ExcludePatterns => List("scan.excludePatterns");
    public List<string> ExtWhitelist => List("scan.extWhitelist");
    public string TargetRoot => Str("strategy.targetRoot", "");
    public string DefaultStrategy => Str("strategy.default", "HardLink");
    public List<string> FallbackChain => List("strategy.fallbackChain");
    public string AutoConfirmMode => Str("strategy.autoConfirmMode", "Direct");
    public int DebounceMs => Int("watch.debounceMs", 500);
    public int StableSamples => Int("watch.stableSamples", 3);
    public int StableTimeoutMs => Int("watch.stableTimeoutMs", 60000);
    public int ProbeIntervalMs => Int("watch.probeIntervalMs", 1000);
    public int InternalBufferSize => Math.Min(Int("watch.internalBufferSize", 65536), 65536);
    public int SelfSuppressWindowMs => Int("watch.selfSuppressWindowMs", 5000);
    public bool WatchEnabled => Bool("watch.enabled", false);
    public int MatchThreshold => Int("match.autoThreshold", 85);
    public string Language => Str("match.language", "zh-CN");
    public int CacheTtlDays => Int("match.cacheTtlDays", 180);
    public string TmdbToken => Str("tmdb.credential");
    public string TmdbKey => Str("tmdb.apiKey");
    public string AnidbClient => Str("anidb.client", "medialib");
    public string AnidbClientVer => Str("anidb.clientver", "1");
    public List<string> ParseRules => Lines("parse.rules");
    public List<string> IgnoreRules => Lines("parse.ignoreRules");
    /// <summary>主类型优先级：按 genre id 顺序取首个命中的 TMDB 类型名；默认动画/纪录/家庭优先。</summary>
    public List<string> GenrePriority => List("template.genrePriority");
}

public sealed class ConfigService
{
    private readonly Db _db;
    private readonly IDataProtector _protector;
    private ConfigSnapshot _current = new(new(), 0);
    public event Action<ConfigSnapshot> Changed;
    public ConfigSnapshot Current => Volatile.Read(ref _current);

    public ConfigService(Db db, IDataProtectionProvider dpp)
    {
        _db = db;
        _protector = dpp.CreateProtector("medialib.backend.config.v1");
    }

    /// <summary>默认文件名解析规则：每行一条 .NET 正则，按配置顺序依次尝试。集数 1-4 位可带小数。</summary>
    public const string DefaultParseRules = @"# 每行一条 .NET 正则规则，按顺序尝试；# 开头为注释，空行忽略。
# 必须包含 (?<title>...)，可选 (?<season>...) (?<episode>...) (?<year>...) (?<tags>...)。
# 集数 (?<episode>...) 支持 1-4 位整数与小数（8.5 = 第 8 集下半 Part2）；小数由 ignoreRules 的 Part 映射产生。
^\[[^\]【】()（）]{1,60}\]\s*\[(?<title>[^\[\]【】()（）]{2,120}?)(?:\s*S(?<season>\d{1,2}))?\]\s*\[(?<episode>\d{1,4}(?:\.\d+)?)\]
^\[[^\]【】()（）]{1,60}\]\s*(?<title>.+?)\s*[-–—\s]\s*(?<episode>\d{1,4}(?:\.\d+)?)\s*(?:[\[【(（]|$)
^(?<title>.+?)\s*S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,4}(?:\.\d+)?)\b
^(?<title>.+?)\s*第\s*(?<episode>\d{1,4}(?:\.\d+)?)\s*[集话期]
^(?<title>.+?)\s*(?<year>(?:19|20)\d{2})\b
^(?<title>.+?)[\s._-]+(?<episode>\d{1,4}(?:\.\d+)?)(?:[\s._-]+(?:\d{3,4}[pPiI]|[24][kK]|WEB|HEVC|AVC|DDP|FLAC|BDRip|BluRay|AAC|H265|x265))\b";

    /// <summary>旧版默认解析规则：仅用于识别存量库是否仍是默认值，以便精确升级，不覆盖用户自定义。</summary>
    private const string OldDefaultParseRules = @"# 每行一条 .NET 正则规则，按顺序尝试；# 开头为注释，空行忽略。
# 必须包含 (?<title>...)，可选 (?<season>...) (?<episode>...) (?<year>...) (?<tags>...)。
^\[[^\]【】()（）]{1,60}\]\s*\[(?<title>[^\[\]【】()（）]{2,120}?)(?:\s*S(?<season>\d{1,2}))?\]\s*\[(?<episode>\d{1,3})\]
^\[[^\]【】()（）]{1,60}\]\s*(?<title>.+?)\s*[-–—\s]\s*(?<episode>\d{1,3})\s*(?:[\[【(（]|$)
^(?<title>.+?)\s*S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,3})\b
^(?<title>.+?)\s*第\s*(?<episode>\d{1,3})\s*[集话期]
^(?<title>.+?)\s*(?<year>(?:19|20)\d{2})\b";

    /// <summary>默认文件名忽略规则：含 Part 分部映射（可自行修改/停用），其余为示例注释。</summary>
    public const string DefaultIgnoreRules = @"# 每行一条：关键字 [=> 替换词]；re:正则 [=> 替换词]，省略 => 表示删除。
# Part 分部映射（可改）：上半 Part 1 → 整数集号；下半 Part 2 → 小数 .5（命名渲染为 E08 Part2）。
re:(\d{1,4})[\s._-]*[Pp][Aa][Rr][Tt][\s._-]*2\b=>$1.5
re:(\d{1,4})[\s._-]*[Pp][Aa][Rr][Tt][\s._-]*1\b=>$1
# 例：Lilith-Raws =>
# 例：re:^\[[^\]]{1,60}\]\s* =>
# 例：CHT => 简体";

    private const string OldDefaultIgnoreRules = @"# 每行一条：关键字 [=> 替换词]；re:正则 [=> 替换词]，省略 => 表示删除。
# 例：Lilith-Raws =>
# 例：re:^\[[^\]]{1,60}\]\s* =>
# 例：CHT => 简体";

    private static string NormRuleText(string s) => string.Join("\n",
        (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(x => x.Trim()).Where(x => x.Length > 0));

    public static IReadOnlyList<ConfigItem> Definitions { get; } = new[]
    {
        new ConfigItem("scan","roots","[]","Json"),
        new ConfigItem("scan","excludePatterns","[\"**/*.part\",\"**/*.tmp\",\"**/sample/**\",\"**/extras/**\",\"**/Thumbs.db\",\"**/#recycle/**\",\"**/._*\"]","Json"),
        new ConfigItem("scan","extWhitelist","[\"mkv\",\"mp4\",\"m4v\",\"mov\",\"avi\",\"wmv\",\"ts\",\"m2ts\",\"flv\",\"webm\",\"mpg\",\"mpeg\",\"vob\",\"rmvb\",\"rm\",\"3gp\",\"mp3\",\"flac\",\"aac\",\"m4a\",\"wav\",\"ogg\",\"opus\",\"wma\",\"ape\"]","Json"),
        new ConfigItem("scan","hashEnabled","false","Bool"),
        new ConfigItem("scan","recursive","true","Bool"),
        new ConfigItem("match","sourcePriority","[\"TMDB\",\"AniDB\"]","Json"),
        new ConfigItem("match","autoThreshold","85","Int"),
        new ConfigItem("match","language","zh-CN"),
        new ConfigItem("match","region","CN"),
        new ConfigItem("match","cacheTtlDays","180","Int"),
        new ConfigItem("tmdb","credential","","Credential",false,true),
        new ConfigItem("tmdb","apiKey","","Credential",false,true),
        new ConfigItem("tmdb","useBearer","true","Bool"),
        new ConfigItem("tmdb","timeoutMs","12000","Int"),
        new ConfigItem("tmdb","retryMax","2","Int"),
        new ConfigItem("tmdb","proxyUrl","http://127.0.0.1:19090","String",true),
        new ConfigItem("tmdb","maxRequestsPerSecond","10","Int"),
        new ConfigItem("anidb","client","medialib"),
        new ConfigItem("anidb","clientver","1"),
        new ConfigItem("anidb","udpCredential","","Credential",false,true),
        new ConfigItem("anidb","localUdpPort","0","Int",true),
        new ConfigItem("anidb","maxPagesPer2s","1","Int"),
        new ConfigItem("anidb","titleDumpPath",""),
        new ConfigItem("parse","rules",DefaultParseRules,"Lines"),
        new ConfigItem("parse","ignoreRules",DefaultIgnoreRules,"Lines"),
        new ConfigItem("parse","reparseOnChange","false","Bool"),
        new ConfigItem("template","movie","{title} ({year})/{title} ({year}).{ext}"),
        new ConfigItem("template","series","{title}/Season {season}/{title} - S{season}E{episode}{part} - {episode_title}.{ext}"),
        new ConfigItem("template","genrePriority","[\"16\",\"99\",\"10751\"]","Json"),
        new ConfigItem("template","illegalCharPolicy","ReplaceUnderscore"),
        new ConfigItem("template","longPathPrefix","false","Bool"),
        new ConfigItem("strategy","targetRoot",""),
        new ConfigItem("strategy","default","HardLink"),
        new ConfigItem("strategy","fallbackChain","[\"Copy\",\"Move\"]","Json"),
        new ConfigItem("strategy","conflictPolicy","Skip"),
        new ConfigItem("strategy","autoConfirmMode","Direct"),
        new ConfigItem("watch","enabled","false","Bool"),
        new ConfigItem("watch","debounceMs","500","Int"),
        new ConfigItem("watch","stableSamples","3","Int"),
        new ConfigItem("watch","stableTimeoutMs","60000","Int"),
        new ConfigItem("watch","probeIntervalMs","1000","Int"),
        new ConfigItem("watch","internalBufferSize","65536","Int"),
        new ConfigItem("watch","selfSuppressWindowMs","5000","Int"),
        new ConfigItem("watch","pollIntervalMs","60000","Int"),
        new ConfigItem("watch","connectionCheckIntervalMs","30000","Int"),
        new ConfigItem("watch","openProbeEnabled","false","Bool"),
        new ConfigItem("queue","maxConcurrencyByType","{\"Scan\":1,\"Match\":2,\"Reorganize\":1,\"Index\":1}","Json"),
        new ConfigItem("queue","retryBackoffMs","1000","Int"),
        new ConfigItem("exec","lockTimeoutMs","30000","Int"),
        new ConfigItem("auth","mode","App"),
        new ConfigItem("auth","auditEnabled","true","Bool"),
        new ConfigItem("ops","logLevel","Information"),
        new ConfigItem("ops","cachePath","app_data/cache"),
        new ConfigItem("ops","backupIntervalMinutes","720","Int"),
        new ConfigItem("ops","backupRetention","7","Int"),
        new ConfigItem("ops","retention.taskLogDays","90","Int"),
        new ConfigItem("ops","retention.watchEventDays","7","Int"),
        new ConfigItem("ops","retention.auditLogDays","365","Int"),
        new ConfigItem("poster","enabled","true","Bool"),
        new ConfigItem("poster","intervalHours","24","Int"),
        new ConfigItem("poster","batchSize","50","Int"),
        new ConfigItem("poster","maxFailures","5","Int"),
        new ConfigItem("poster","cooldownDays","7","Int"),
    };

    /// <summary>启动初始化；返回本次确认生效的待重启配置条数。</summary>
    public async Task<int> InitializeAsync()
    {
        foreach (var d in Definitions)
        {
            await _db.ExecuteAsync(@"INSERT OR IGNORE INTO backend_config
              (group_name,key,value,value_type,requires_restart,effective_state,updated_at)
              VALUES($p0,$p1,$p2,$p3,$p4,'Active',$p5)",
              d.Group, d.Key, d.Value, d.ValueType, d.RequiresRestart ? 1 : 0, Db.NowText());
        }
        await MigrateParseRulesAsync();
        await MigrateIgnoreRulesAsync();
        await MigrateSeriesTemplateAsync();
        await MigrateNetworkDefaultsAsync();
        var applied = await ApplyPendingRestartAsync("system");
        await ReloadAsync("system");
        return applied;
    }

    /// <summary>服务已重新启动，确认所有 PendingRestart 配置在本次启动中生效。</summary>
    private async Task<int> ApplyPendingRestartAsync(string updatedBy)
    {
        var pending = await _db.QueryAsync("SELECT group_name,key FROM backend_config WHERE effective_state='PendingRestart'");
        if (pending.Count == 0) return 0;
        await using var c = _db.Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        await _db.ExecuteCoreAsync(c, tx,
            "UPDATE backend_config SET effective_state='Active',updated_at=$p0,updated_by=$p1 WHERE effective_state='PendingRestart'",
            Db.NowText(), updatedBy);
        foreach (var row in pending)
            await _db.ExecuteCoreAsync(c, tx,
                "INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'配置重启生效',$p1,'成功',$p2)",
                updatedBy, $"{row["group_name"]}.{row["key"]}", Db.NowText());
        await tx.CommitAsync();
        return pending.Count;
    }

    /// <summary>把旧版 JSON 数组规则或 [] 占位值迁移为每行一条的文本规则。</summary>
    private async Task MigrateParseRulesAsync()
    {
        var rows = await _db.QueryAsync("SELECT value,value_type FROM backend_config WHERE group_name='parse' AND key='rules' LIMIT 1");
        if (rows.Count == 0) return;
        var raw = rows[0]["value"] as string ?? "";
        var type = rows[0]["value_type"] as string ?? "";
        var value = raw.Trim();
        if (string.IsNullOrEmpty(value) || value == "[]")
            value = DefaultParseRules;
        else if (value.StartsWith("[") && value.EndsWith("]"))
        {
            try
            {
                var legacy = JsonSerializer.Deserialize<List<string>>(value);
                value = legacy != null && legacy.Count > 0 ? string.Join(Environment.NewLine, legacy) : DefaultParseRules;
            }
            catch { value = DefaultParseRules; }
        }
        // 存量库仍是旧默认文本时精确升级到新版（放宽集数位数/小数/点分隔规则）；
        // 用户自定义规则一律原样保留。用规范化文本比较，容忍历史 \r\r\n 等换行差异。
        if (NormRuleText(value) == NormRuleText(OldDefaultParseRules)) value = DefaultParseRules;
        if (NormRuleText(value) == NormRuleText(raw) && type == "Lines") return;
        await _db.ExecuteAsync("UPDATE backend_config SET value=$p0,value_type='Lines' WHERE group_name='parse' AND key='rules'", value);
    }

    /// <summary>忽略规则升级：仅当仍是旧默认示例文本时升级到含 Part 映射的新默认，用户自定义原样保留。</summary>
    private async Task MigrateIgnoreRulesAsync()
    {
        var rows = await _db.QueryAsync("SELECT value,value_type FROM backend_config WHERE group_name='parse' AND key='ignoreRules' LIMIT 1");
        if (rows.Count == 0) return;
        var raw = rows[0]["value"] as string ?? "";
        var type = rows[0]["value_type"] as string ?? "";
        var value = raw.Trim();
        if (string.IsNullOrEmpty(value) || value == "[]") value = DefaultIgnoreRules;
        else if (value.StartsWith("[") && value.EndsWith("]"))
        {
            try
            {
                var legacy = JsonSerializer.Deserialize<List<string>>(value);
                value = legacy != null && legacy.Count > 0 ? string.Join(Environment.NewLine, legacy) : DefaultIgnoreRules;
            }
            catch { value = DefaultIgnoreRules; }
        }
        if (NormRuleText(value) == NormRuleText(OldDefaultIgnoreRules)) value = DefaultIgnoreRules;
        if (NormRuleText(value) == NormRuleText(raw) && type == "Lines") return;
        await _db.ExecuteAsync("UPDATE backend_config SET value=$p0,value_type='Lines' WHERE group_name='parse' AND key='ignoreRules'", value);
    }

    /// <summary>series 模板升级：仅当仍是旧默认（无 {part}）时加入 {part}，用户自定义模板原样保留。</summary>
    private async Task MigrateSeriesTemplateAsync()
    {
        const string old = "{title}/Season {season}/{title} - S{season}E{episode} - {episode_title}.{ext}";
        const string next = "{title}/Season {season}/{title} - S{season}E{episode}{part} - {episode_title}.{ext}";
        await _db.ExecuteAsync(@"UPDATE backend_config SET value=$p0,updated_at=$p1
            WHERE group_name='template' AND key='series' AND value=$p2", next, Db.NowText(), old);
    }

    /// <summary>
    /// 兼容升级：旧库保留着 V1.0.13 及以前的 TMDB 超时/重试出厂值（15s / 3 次）。
    /// 仅当用户未改过、仍是旧默认值时才迁移到新默认值（12s / 2 次）；自定义值原样保留。
    /// 注意：timeoutMs 的实际生效下限由 TmdbClient 兜底夹到 8000ms，避免误配过小导致代理延迟下频繁超时。
    /// </summary>
    private async Task MigrateNetworkDefaultsAsync()
    {
        var now = Db.NowText();
        await _db.ExecuteAsync(@"UPDATE backend_config SET value='12000',updated_at=$p0
            WHERE group_name='tmdb' AND key='timeoutMs' AND value='15000'", now);
        await _db.ExecuteAsync(@"UPDATE backend_config SET value='2',updated_at=$p0
            WHERE group_name='tmdb' AND key='retryMax' AND value='3'", now);
    }

    public async Task ReloadAsync(string updatedBy)
    {
        var rows = await _db.QueryAsync("SELECT group_name,key,value,value_encrypted,requires_restart,effective_state FROM backend_config");
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            var k = $"{r["group_name"]}.{r["key"]}";
            var enc = r["value_encrypted"] as string;
            dict[k] = string.IsNullOrEmpty(enc) ? r["value"] as string ?? "" : Unprotect(enc);
        }
        var version = Convert.ToInt64(await _db.ScalarAsync("SELECT version FROM config_version WHERE id=1"));
        var snap = new ConfigSnapshot(dict, version);
        Volatile.Write(ref _current, snap);
        Changed?.Invoke(snap);
        _ = updatedBy;
    }

    public List<object> List(bool includeCredentials = false)
    {
        var defs = Definitions.ToDictionary(d => d.Group + "." + d.Key);
        var result = new List<object>();
        foreach (var kv in defs)
        {
            var d = kv.Value;
            var raw = Current.Str(d.Group + "." + d.Key);
            result.Add(new
            {
                group = d.Group,
                key = d.Key,
                value = d.IsCredential && !includeCredentials ? Mask(raw) : raw,
                valueType = d.ValueType,
                requiresRestart = d.RequiresRestart,
                isCredential = d.IsCredential,
                configured = !string.IsNullOrEmpty(raw)
            });
        }
        return result;
    }

    public static string Mask(string value) => string.IsNullOrEmpty(value) ? "" : new string('*', Math.Min(12, value.Length));

    /// <summary>批量写库，单写者 + 全局版本递增 + 变更令牌。</summary>
    public async Task<int> UpdateAsync(List<ConfigItem> items, string updatedBy)
    {
        // 规则在写库前校验：无效规则直接拒绝整个配置保存，配置版本不变。
        var rules = items.FirstOrDefault(i => i.Group == "parse" && i.Key == "rules");
        if (rules != null)
        {
            var issues = ParseRuleValidator.Validate(rules.Value ?? "");
            if (issues.Count > 0)
                throw new AppException("E-CONFIG",
                    "文件名解析规则无效：" + string.Join("；", issues.Select(x => $"第{x.Line}行（{x.Message}）")), 422);
        }
        var ignoreRules = items.FirstOrDefault(i => i.Group == "parse" && i.Key == "ignoreRules");
        if (ignoreRules != null)
        {
            var issues = ParseIgnoreRuleValidator.Validate(ignoreRules.Value ?? "");
            if (issues.Count > 0)
                throw new AppException("E-CONFIG",
                    "文件名忽略规则无效：" + string.Join("；", issues.Select(x => $"第{x.Line}行（{x.Message}）")), 422);
        }
        var changed = 0;
        var restart = false;
        await using var c = _db.Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        foreach (var i in items)
        {
            var def = Definitions.FirstOrDefault(d => d.Group == i.Group && d.Key == i.Key);
            if (def == null) continue;
            var value = i.Value ?? "";
            var encrypted = def.IsCredential && value.Length > 0 ? Protect(value) : null;
            var n = await _db.ExecuteCoreAsync(c, tx, @"UPDATE backend_config SET value=$p0, value_encrypted=$p1,
                value_type=$p2, effective_state=$p3, row_version=row_version+1, updated_at=$p4, updated_by=$p5
                WHERE group_name=$p6 AND key=$p7",
                encrypted == null ? value : "", encrypted, def.ValueType,
                def.RequiresRestart ? "PendingRestart" : "Active", Db.NowText(), updatedBy, i.Group, i.Key);
            if (n > 0) { changed++; restart |= def.RequiresRestart; }
        }
        if (changed > 0)
        {
            await _db.ExecuteCoreAsync(c, tx, "UPDATE config_version SET version=version+1,updated_at=$p0,updated_by=$p1 WHERE id=1", Db.NowText(), updatedBy);
            foreach (var i in items)
                await _db.ExecuteCoreAsync(c, tx, @"INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'配置修改',$p1,'成功',$p2)",
                    updatedBy, i.Group + "." + i.Key, Db.NowText());
        }
        await tx.CommitAsync();
        if (changed > 0) await ReloadAsync(updatedBy);
        return changed;
    }

    public string Export()
    {
        var dict = new Dictionary<string, object>();
        foreach (var d in Definitions.Where(x => !x.IsCredential))
            dict[d.Group + "." + d.Key] = Current.Str(d.Group + "." + d.Key, d.Value);
        return JsonSerializer.Serialize(new { version = Current.Version, exportedAt = Db.NowText(), config = dict }, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task<int> ImportAsync(string json, string updatedBy)
    {
        using var doc = JsonDocument.Parse(json);
        var items = new List<ConfigItem>();
        foreach (var p in doc.RootElement.GetProperty("config").EnumerateObject())
        {
            var parts = p.Name.Split('.', 2);
            if (parts.Length != 2) continue;
            var def = Definitions.FirstOrDefault(d => d.Group == parts[0] && d.Key == parts[1]);
            if (def == null || def.IsCredential) continue;
            items.Add(new ConfigItem(def.Group, def.Key, p.Value.ToString(), def.ValueType, def.RequiresRestart));
        }
        return await UpdateAsync(items, updatedBy);
    }

    public bool HasPendingRestart => _db.CountAsync("SELECT COUNT(*) FROM backend_config WHERE effective_state='PendingRestart'").GetAwaiter().GetResult() > 0;

    private string Protect(string value) => _protector.Protect(Encoding.UTF8.GetBytes(value)) is var bytes ? Convert.ToBase64String(bytes) : "";
    private string Unprotect(string value) { try { return Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(value))); } catch { return ""; } }
}
