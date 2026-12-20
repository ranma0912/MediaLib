using System.Text.RegularExpressions;
using Fluid;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>模板渲染 + 冲突/卷/空间/路径校验。只读计算目标路径，不建预演集合、不落盘、不推进节点。</summary>
public sealed class PlanService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly ParserService _parser;
    public PlanService(Db db, ConfigService cfg, ParserService parser) { _db = db; _cfg = cfg; _parser = parser; }

    /// <summary>
    /// 集号渲染：整数 → D2（8→"08"，无后缀）；.5 → 整数部分 + Part2 变量（8.5→"08" + " Part2"）。
    /// 其它小数保留小数形式避免丢信息。注意 double 不能用 D2 格式，须先取整数部分。
    /// </summary>
    private static (string Episode, string Part) FormatEpisode(double? ep)
    {
        if (!ep.HasValue) return ("", "");
        var whole = (long)Math.Floor(ep.Value);
        var frac = ep.Value - whole;
        if (frac >= 0.499 && frac <= 0.501) return (whole.ToString("D2"), " Part2");
        if (frac < 0.001) return (whole.ToString("D2"), "");
        return (ep.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), "");
    }

    /// <summary>
    /// 只读计算目标路径与冲突：供直接整理（手动/自动/监控）与前端预览共用。
    /// 不写 plan_sets / reorganize_plans，不改变 flow_stage，磁盘零写入。
    /// </summary>
    public async Task<List<PlanDraft>> PrepareTargetsAsync(List<long> fileIds, string strategy, string templateKey, CancellationToken ct,
        IReadOnlyDictionary<long, string> sourceOverrides = null)
    {
        var result = new List<PlanDraft>();
        if (fileIds == null || fileIds.Count == 0) return result;
        var cfg = _cfg.Current;
        var targetRoot = cfg.TargetRoot;
        if (string.IsNullOrWhiteSpace(targetRoot)) throw new AppException("E-PATH", "请先在「整理策略与命名模板」配置目标根目录", 422);
        targetRoot = PathUtil.Normalize(targetRoot);
        var tpl = templateKey == "movie" ? cfg.Str("template.movie") : cfg.Str("template.series");
        var defaultStrategy = string.IsNullOrWhiteSpace(strategy) ? cfg.DefaultStrategy : strategy;
        var conflictPolicy = cfg.Str("strategy.conflictPolicy", "Skip");
        // 本批次已规划目标：Overwrite 允许多个文件收敛到同一目标；Rename 逐个改名；Skip 视同已占。
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plannedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in fileIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var file = await _db.FirstAsync("SELECT * FROM media_files WHERE id=$p0", id);
            if (file == null) continue;
            var src = (string)file["path"];
            // 重整理时物理来源是上次落盘路径，但解析季/集与技术标签仍用原始源文件名，避免落盘名干扰判定。
            var physicalSrc = sourceOverrides != null && sourceOverrides.TryGetValue(id, out var overridden) && !string.IsNullOrWhiteSpace(overridden)
                ? overridden : src;
            var draft = new PlanDraft { FileId = id, SourcePath = src, PhysicalSourcePath = physicalSrc, Strategy = defaultStrategy };
            // 节点守卫：仅 Confirmed 节点可直接整理
            var stage = file["flow_stage"] as string ?? FlowService.Pending;
            if (stage != FlowService.Confirmed)
            {
                draft.Conflict = true; draft.ErrorClass = "E-STAGE";
                draft.Validation.Add($"当前节点 {stage}，仅已确认节点可直接整理");
                result.Add(draft); continue;
            }
            var work = await _db.FirstAsync(@"SELECT w.* FROM match_records m JOIN works w ON w.id=m.work_id
                WHERE m.media_file_id=$p0 AND m.state='Selected' LIMIT 1", id);
            if (work == null)
            {
                draft.Conflict = true; draft.ErrorClass = "E-CONFLICT";
                draft.Validation.Add("未确认匹配记录，无法生成目标路径");
                result.Add(draft); continue;
            }
            var parsed = _parser.Parse(src);
            var (epText, partText) = FormatEpisode(parsed.Episode);
            var workType = work["type"] as string ?? "movie";
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = (string)work["title"], ["original_title"] = work["original_title"] as string ?? "",
                ["year"] = work["year"]?.ToString() ?? "", ["season"] = parsed.Season?.ToString("D2") ?? "01",
                ["episode"] = epText, ["part"] = partText, ["episode_title"] = "",
                ["episode_count"] = work["episode_count"]?.ToString() ?? "", ["resolution"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "^\\d+p$", RegexOptions.IgnoreCase)) ?? "",
                ["source"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "Rip|BluRay|WEB", RegexOptions.IgnoreCase)) ?? "",
                ["ext"] = PathUtil.Ext(src),
                ["category"] = workType == "movie" ? "电影" : "剧集",
                ["region"] = work["region"] as string ?? "",
                ["genre"] = work["genre"] as string ?? ""
            };
            if (parsed.Episode.HasValue)
            {
                var ep = await _db.FirstAsync("SELECT title FROM episodes WHERE work_id=$p0 AND season_no=$p1 AND episode_no=$p2",
                    work["id"], parsed.Season ?? 1, parsed.Episode.Value);
                if (ep != null) vars["episode_title"] = ep["title"] as string ?? "";
            }
            var rendered = Render(tpl, vars);
            var renderedSegments = rendered.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            // 运行时动态校验：静态模板段数合规，但空变量（如无 region/genre）会塌缩段，
            // 这里按实际渲染结果复核层数，防止模板在部分作品上生成超深目录。
            if (renderedSegments.Length == 0 || renderedSegments.Length - 1 > ConfigValidator.MaxDirectoryLevels)
            {
                draft.Conflict = true; draft.ErrorClass = "E-PATH";
                draft.Validation.Add($"渲染后目录层级 {Math.Max(0, renderedSegments.Length - 1)} 超过上限 {ConfigValidator.MaxDirectoryLevels}（模板 {templateKey}）");
                result.Add(draft); continue;
            }
            var relative = string.Join('\\', renderedSegments
                .Select(s => PathUtil.SanitizeSegment(s, cfg.Str("template.illegalCharPolicy", "ReplaceUnderscore"))));
            var dst = Path.Combine(targetRoot, relative);
            draft.TargetPath = dst;
            var opType = defaultStrategy;
            try
            {
                if (!PathUtil.IsStrictChild(targetRoot, dst)) throw new AppException("E-PATH", "目标路径不在目标根目录内");
                if (PathUtil.HasReparsePoint(dst)) throw new AppException("E-PATH", "目标路径上存在重解析点");

                // 冲突消解：磁盘已存在 或 本批次已规划同一目标，均按 strategy.conflictPolicy 处理。
                // Skip：目标视为已整理，不落盘、源文件保留；Overwrite：允许收敛，执行期覆盖/重建；
                // Rename：自动改名 name_N.ext 后落盘。
                var key = PathUtil.NormKey(dst);
                // 重整理的新目标与当前落盘路径相同：只更新作品信息，不按冲突策略改名或覆盖自身。
                var sameAsPhysical = string.Equals(PathUtil.NormKey(physicalSrc), key, StringComparison.OrdinalIgnoreCase);
                var targetTaken = !sameAsPhysical && (File.Exists(dst) || seenTargets.Contains(key));
                if (sameAsPhysical)
                {
                    draft.SkipAsOrganized = true;
                    draft.Validation.Add("新目标与当前落盘路径一致，仅更新作品信息");
                }
                else if (targetTaken)
                {
                    if (conflictPolicy == "Rename")
                    {
                        var renamed = FileSystemOps.NextAvailableName(dst, seenTargets.Concat(plannedTargets));
                        if (!PathUtil.IsStrictChild(targetRoot, renamed)) throw new AppException("E-PATH", "自动改名后目标不在目标根目录内");
                        if (PathUtil.HasReparsePoint(renamed)) throw new AppException("E-PATH", "自动改名后目标路径上存在重解析点");
                        draft.RenamedFrom = dst;
                        draft.TargetPath = renamed;
                        dst = renamed;
                        draft.Validation.Add($"目标已存在，按 Rename 策略自动改名为 {Path.GetFileName(dst)}");
                    }
                    else if (conflictPolicy == "Overwrite")
                        draft.Validation.Add("目标已存在，按 Overwrite 策略覆盖/重建目标");
                    else
                    {
                        draft.SkipAsOrganized = true;
                        draft.Validation.Add("目标已存在，按 Skip 策略视为已整理（源文件保留）");
                    }
                }
                seenTargets.Add(PathUtil.NormKey(dst));
                plannedTargets.Add(PathUtil.NormKey(draft.TargetPath));

                var sameVolume = PathUtil.VolumeId(physicalSrc).Equals(PathUtil.VolumeId(dst), StringComparison.OrdinalIgnoreCase);
                var dstFs = PathUtil.VolumeFs(dst);
                if (opType == "HardLink" && (!sameVolume || !dstFs.Equals("NTFS", StringComparison.OrdinalIgnoreCase)))
                {
                    draft.Validation.Add($"硬链接要求同卷 NTFS，当前源卷 {PathUtil.VolumeId(src)} / 目标卷 {PathUtil.VolumeId(dst)} ({dstFs})");
                    var next = NextFallback(defaultStrategy, cfg.FallbackChain);
                    if (next == null) throw new AppException("E-VOLUME", string.Join("；", draft.Validation));
                    opType = next;
                }
                if (opType == "Copy")
                {
                    var need = Convert.ToInt64(file["size"]);
                    if (TryAvailable(dst, out var available) && available < need)
                        throw new AppException("E-SPACE", $"复制所需 {need} 字节，可用 {available} 字节");
                }
                if (opType == "Move" && !sameVolume) draft.Validation.Add("跨卷移动为复制+删除，非原子操作，且不继承原安全描述符");
            }
            catch (AppException e)
            {
                draft.Conflict = true; draft.ErrorClass = e.ErrorClass;
                draft.Validation.Add(e.Message);
            }
            draft.OpType = draft.Conflict ? "Skip" : opType;
            result.Add(draft);
        }
        return result;
    }

    /// <summary>只读预览：为已确认入库的文件渲染目标路径，不落库、不建预演集合、不改动磁盘。</summary>
    public async Task<object> ListConfirmedAsync(string templateKey, int page, int size)
    {
        if (page < 1) page = 1;
        if (size < 1) size = 20;
        size = Math.Clamp(size, 1, 100000);
        var cfg = _cfg.Current;
        var targetRoot = cfg.TargetRoot;
        if (string.IsNullOrWhiteSpace(targetRoot)) throw new AppException("E-PATH", "请先在「整理策略与命名模板」配置目标根目录", 422);
        targetRoot = PathUtil.Normalize(targetRoot);
        var tpl = templateKey == "movie" ? cfg.Str("template.movie") : cfg.Str("template.series");
        var illegal = cfg.Str("template.illegalCharPolicy", "ReplaceUnderscore");

        var rows = await _db.QueryAsync(@"SELECT f.id file_id,f.path,f.size,f.match_state,f.organize_state,
          w.id work_id,w.title,w.original_title,w.year,w.type,w.episode_count,w.region,w.genre,
          (SELECT title FROM episodes e WHERE e.work_id=w.id LIMIT 1) sample_episode_title
          FROM media_files f
          JOIN match_records m ON m.media_file_id=f.id AND m.state='Selected'
          JOIN works w ON w.id=m.work_id
          WHERE f.match_state='Confirmed' AND COALESCE(f.flow_stage,'Confirmed')='Confirmed'
          ORDER BY w.title,f.id");
        var items = new List<object>();
        foreach (var r in rows)
        {
            var src = (string)r["path"];
            var parsed = _parser.Parse(src);
            var (epText, partText) = FormatEpisode(parsed.Episode);
            var rowType = r["type"] as string ?? "movie";
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = (string)r["title"], ["original_title"] = r["original_title"] as string ?? "",
                ["year"] = r["year"]?.ToString() ?? "", ["season"] = parsed.Season?.ToString("D2") ?? "01",
                ["episode"] = epText, ["part"] = partText, ["episode_title"] = r["sample_episode_title"] as string ?? "",
                ["episode_count"] = r["episode_count"]?.ToString() ?? "",
                ["resolution"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "^\\d+p$", RegexOptions.IgnoreCase)) ?? "",
                ["source"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "Rip|BluRay|WEB", RegexOptions.IgnoreCase)) ?? "",
                ["ext"] = PathUtil.Ext(src),
                ["category"] = rowType == "movie" ? "电影" : "剧集",
                ["region"] = r["region"] as string ?? "",
                ["genre"] = r["genre"] as string ?? ""
            };
            var rendered = Render(tpl, vars);
            var relative = string.Join('\\', rendered.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => PathUtil.SanitizeSegment(s, illegal)));
            var dst = Path.Combine(targetRoot, relative);
            items.Add(new
            {
                fileId = r["file_id"],
                hitTitle = r["title"],
                sourcePath = src,
                targetPath = dst,
                organizeState = r["organize_state"],
                type = r["type"]
            });
        }
        var total = items.Count;
        var paged = items.Skip((page - 1) * size).Take(size).ToList();
        return new { items = paged, total, page, size };
    }

    /// <summary>
    /// Liquid 模板解析器的单例入口（FluidParser 解析线程安全，TemplateContext 每次渲染新建）。
    /// 用 Fluid 作为唯一渲染引擎：旧版 {var} 单花括号占位符在渲染前统一升级为 {{var}}，
    /// 因此存量模板零改动可用，同时支持 {{ }} / {% if %} 等完整 Liquid 语法。
    /// </summary>
    private static readonly FluidParser LiquidParser = new();

    /// <summary>把旧版 {var} 单花括号占位符转成 Liquid 的 {{var}}；已有的 {{ }} 与 {% %} 不动。</summary>
    private static readonly Regex LegacyVarPattern = new(@"(?<!\{)\{(\w+)\}(?!\})", RegexOptions.Compiled);

    public static string Render(string template, Dictionary<string, string> vars)
    {
        var source = LegacyVarPattern.Replace(template ?? "", m => "{{" + m.Groups[1].Value + "}}");
        if (!LiquidParser.TryParse(source, out var parsed, out var errors))
            throw new AppException("E-PATH", "命名模板语法错误：" + string.Join("；", errors), 422);

        var context = new TemplateContext();
        foreach (var kv in vars)
            // 空值不注入：Liquid 中未定义变量即 nil，{% if year %} 对 nil 判假；
            // 若注入空字符串，Liquid 会判为真，导致空括号/空目录段残留。
            if (!string.IsNullOrEmpty(kv.Value))
                context.SetValue(kv.Key, kv.Value);

        var s = parsed.Render(context);
        s = Regex.Replace(s, @"[ \t]*-[ \t]*(?=[\\/]|$)", "");
        s = Regex.Replace(s, @"[\\/]{2,}", "/");
        return s.Trim();
    }

    private static string NextFallback(string current, List<string> chain)
    {
        var index = chain.IndexOf(current);
        return index >= 0 && index + 1 < chain.Count ? chain[index + 1] : chain.FirstOrDefault(c => c != current && c != "Skip");
    }

    private static bool TryAvailable(string path, out long available)
    {
        available = long.MaxValue;
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.Name.Equals(root, StringComparison.OrdinalIgnoreCase));
            if (drive != null) { available = drive.AvailableFreeSpace; return true; }
            return false;
        }
        catch { return false; }
    }
}

/// <summary>单个文件的目标路径计算结果（只读，未落盘）。</summary>
public sealed class PlanDraft
{
    public long FileId { get; set; }
    public string SourcePath { get; set; } = "";
    /// <summary>实际执行物理操作的来源；普通整理等于 SourcePath，重整理为上次落盘路径。</summary>
    public string PhysicalSourcePath { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string OpType { get; set; } = "";
    public string Strategy { get; set; } = "";
    public bool Conflict { get; set; }
    public string ErrorClass { get; set; } = "";
    public List<string> Validation { get; set; } = new();
    /// <summary>冲突策略=Skip 且目标已存在：不执行物理落盘，但视为已整理（源文件保留）。</summary>
    public bool SkipAsOrganized { get; set; }
    /// <summary>冲突策略=Rename 时经自动改名后的最终落盘路径（TargetPath 同步更新为此值）。</summary>
    public string RenamedFrom { get; set; } = "";
}
