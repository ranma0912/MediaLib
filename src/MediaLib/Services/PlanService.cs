using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-07：模板渲染 + 冲突/卷/空间/路径校验，预演严格只读磁盘。</summary>
public sealed class PlanService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly ParserService _parser;
    public PlanService(Db db, ConfigService cfg, ParserService parser) { _db = db; _cfg = cfg; _parser = parser; }

    public async Task<object> CreateAsync(List<long> fileIds, string strategy, string templateKey, string trigger, CancellationToken ct)
    {
        if (fileIds == null || fileIds.Count == 0) throw new AppException("E-PATH", "fileIds 不能为空", 400);
        if (fileIds.Count > 10000) throw new AppException("E-PATH", "单次预演最多 10000 个文件", 400);
        var cfg = _cfg.Current;
        var targetRoot = cfg.TargetRoot;
        if (string.IsNullOrWhiteSpace(targetRoot)) throw new AppException("E-PATH", "请先在「整理策略与命名模板」配置目标根目录", 422);
        targetRoot = PathUtil.Normalize(targetRoot);
        var tpl = templateKey == "movie" ? cfg.Str("template.movie") : cfg.Str("template.series");
        var defaultStrategy = string.IsNullOrWhiteSpace(strategy) ? cfg.DefaultStrategy : strategy;
        var now = Db.NowText();

        var planSetId = Convert.ToInt64(await _db.ScalarAsync("INSERT INTO plan_sets(trigger,created_at,state) VALUES($p0,$p1,'Draft') RETURNING id", trigger, now));

        var results = new List<object>();
        var conflicts = new List<object>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 数据库层唯一键为 (plan_set_id, target_path)：无论冲突原因（批次内重复/目标已存在），
        // 同一批次内每条入库记录的 target_path 都必须唯一，否则整批 INSERT 触发 SQLite Error 19。
        var usedDbTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var spaceNeeded = 0L;

        await using var conn = _db.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        foreach (var id in fileIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var file = await _db.FirstCoreAsync(conn, tx, "SELECT * FROM media_files WHERE id=$p0", id);
            if (file == null) continue;
            // 节点守卫：仅 Confirmed 节点可生成预演；已预演/已整理/待办须先逐级回退到 Confirmed
            var fileStage = file["flow_stage"] as string ?? FlowService.Pending;
            if (fileStage != FlowService.Confirmed)
            {
                conflicts.Add(new { mediaFileId = id, path = file["path"] as string ?? "", reason = $"当前节点 {fileStage}，仅已确认节点可生成预演" });
                continue;
            }
            var src = (string)file["path"];
            var work = await _db.FirstCoreAsync(conn, tx, @"SELECT w.* FROM match_records m JOIN works w ON w.id=m.work_id
                WHERE m.media_file_id=$p0 AND m.state='Selected' LIMIT 1", id);
            if (work == null) { conflicts.Add(new { mediaFileId = id, path = src, reason = "未确认匹配记录，无法生成目标路径" }); continue; }
            var parsed = _parser.Parse(src);
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = (string)work["title"], ["original_title"] = work["original_title"] as string ?? "",
                ["year"] = work["year"]?.ToString() ?? "", ["season"] = parsed.Season?.ToString("D2") ?? "01",
                ["episode"] = parsed.Episode?.ToString("D2") ?? "", ["episode_title"] = "",
                ["episode_count"] = work["episode_count"]?.ToString() ?? "", ["resolution"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "^\\d+p$", RegexOptions.IgnoreCase)) ?? "",
                ["source"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "Rip|BluRay|WEB", RegexOptions.IgnoreCase)) ?? "",
                ["ext"] = PathUtil.Ext(src)
            };
            if (parsed.Episode.HasValue)
            {
                var ep = await _db.FirstCoreAsync(conn, tx, "SELECT title FROM episodes WHERE work_id=$p0 AND season_no=$p1 AND episode_no=$p2",
                    work["id"], parsed.Season ?? 1, parsed.Episode.Value);
                if (ep != null) vars["episode_title"] = ep["title"] as string ?? "";
            }
            var rendered = Render(tpl, vars);
            var relative = string.Join('\\', rendered.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => PathUtil.SanitizeSegment(s, cfg.Str("template.illegalCharPolicy", "ReplaceUnderscore"))));
            var dst = Path.Combine(targetRoot, relative);
            var validation = new List<string>();
            string opType = defaultStrategy;
            try
            {
                if (!PathUtil.IsStrictChild(targetRoot, dst)) throw new AppException("E-PATH", "目标路径不在目标根目录内");
                if (PathUtil.HasReparsePoint(dst)) throw new AppException("E-PATH", "目标路径上存在重解析点");
                if (seenTargets.Contains(PathUtil.NormKey(dst))) throw new AppException("E-CONFLICT", "本批次目标路径重复");
                if (File.Exists(dst)) throw new AppException("E-CONFLICT", "目标文件已存在");
                seenTargets.Add(PathUtil.NormKey(dst));

                var srcVol = PathUtil.VolumeId(src);
                var dstVol = PathUtil.VolumeId(dst);
                var sameVolume = srcVol.Equals(dstVol, StringComparison.OrdinalIgnoreCase);
                var dstFs = PathUtil.VolumeFs(dst);
                if (opType == "HardLink" && (!sameVolume || !dstFs.Equals("NTFS", StringComparison.OrdinalIgnoreCase)))
                {
                    validation.Add($"硬链接要求同卷 NTFS，当前源卷 {srcVol} / 目标卷 {dstVol} ({dstFs})");
                    var next = NextFallback(defaultStrategy, cfg.FallbackChain);
                    if (next == null) throw new AppException("E-VOLUME", string.Join("；", validation));
                    opType = next;
                }
                if (opType == "Copy")
                {
                    var size = Convert.ToInt64(file["size"]);
                    spaceNeeded += size;
                    if (TryAvailable(dst, out var available) && available < spaceNeeded)
                        throw new AppException("E-SPACE", $"复制所需 {spaceNeeded} 字节，可用 {available} 字节");
                }
                if (opType == "Move" && !sameVolume) validation.Add("跨卷移动为复制+删除，非原子操作，且不继承原安全描述符");
            }
            catch (AppException e) { validation.Add(e.Message); conflicts.Add(new { mediaFileId = id, path = src, target = dst, reason = e.Message, errorClass = e.ErrorClass }); }

            var conflict = validation.Count > 0;
            // 唯一键 (plan_set_id, target_path) 不允许同批次出现重复目标路径。冲突项仍要落库供前端
            // 展示并人工排除，但若真实目标路径已被本批次占用，改用带文件 id 的占位路径入库，避免
            // SQLite Error 19 导致整批 500。这类占位项必为 conflict，不会进入确认/执行环节。
            var storedTarget = dst;
            if (!usedDbTargets.Add(PathUtil.NormKey(dst)))
            {
                if (!conflict) // 正常项不应走到这里；保险起见仍标记冲突
                {
                    conflict = true;
                    validation.Add("本批次目标路径重复");
                    conflicts.Add(new { mediaFileId = id, path = src, target = dst, reason = "本批次目标路径重复", errorClass = "E-CONFLICT" });
                }
                var n = 1;
                storedTarget = $"{dst}.重复冲突-{id}";
                while (!usedDbTargets.Add(PathUtil.NormKey(storedTarget))) storedTarget = $"{dst}.重复冲突-{id}-{++n}";
            }
            await _db.ExecuteCoreAsync(conn, tx, @"INSERT INTO reorganize_plans(plan_set_id,media_file_id,source_path,target_path,op_type,strategy,fallback_reason,validation,conflict_flag)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)",
              planSetId, id, src, storedTarget, conflict ? "Skip" : opType, defaultStrategy, string.Join("；", validation),
              Api.J(new { ok = !conflict, messages = validation, sameVolume = PathUtil.VolumeId(src) == PathUtil.VolumeId(dst) }), conflict ? 1 : 0);
            // 节点推进：非冲突条目由 Confirmed → Planned（进入预演节点）。冲突条目留在 Confirmed 供修正后重试。
            if (!conflict)
                await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE media_files SET flow_stage='Planned',updated_at=$p0 WHERE id=$p1 AND flow_stage='Confirmed'", now, id);
            results.Add(new { mediaFileId = id, sourcePath = src, targetPath = dst, opType = conflict ? "Skip" : opType, validation, conflict });
        }
        await _db.ExecuteCoreAsync(conn, tx, "UPDATE plan_sets SET item_count=$p0 WHERE id=$p1", results.Count, planSetId);
        await tx.CommitAsync();
        return new { planSetId, items = results, conflicts, summary = new { total = results.Count, conflicts = conflicts.Count, spaceNeeded } };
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
          w.id work_id,w.title,w.original_title,w.year,w.type,w.episode_count,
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
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["title"] = (string)r["title"], ["original_title"] = r["original_title"] as string ?? "",
                ["year"] = r["year"]?.ToString() ?? "", ["season"] = parsed.Season?.ToString("D2") ?? "01",
                ["episode"] = parsed.Episode?.ToString("D2") ?? "", ["episode_title"] = r["sample_episode_title"] as string ?? "",
                ["episode_count"] = r["episode_count"]?.ToString() ?? "",
                ["resolution"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "^\\d+p$", RegexOptions.IgnoreCase)) ?? "",
                ["source"] = parsed.TechTags.FirstOrDefault(t => Regex.IsMatch(t, "Rip|BluRay|WEB", RegexOptions.IgnoreCase)) ?? "",
                ["ext"] = PathUtil.Ext(src)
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

    public async Task<object> ConfirmAsync(long planSetId, string user)
    {
        var plans = await _db.QueryAsync("SELECT * FROM reorganize_plans WHERE plan_set_id=$p0 AND excluded=0 AND conflict_flag=0", planSetId);
        if (plans.Count == 0) throw new AppException("E-PATH", "预演集合没有可执行的条目", 422);
        var snapshot = plans.Select(p => new
        {
            planId = p["id"], mediaFileId = p["media_file_id"], before = p["source_path"], after = p["target_path"], opType = p["op_type"]
        }).ToList();
        var batchId = Convert.ToInt64(await _db.ScalarAsync(@"INSERT INTO operation_batches(strategy,before_after_snapshot,created_at,state,operator,revocable,trigger)
          VALUES($p0,$p1,$p2,'Planned',$p3,1,$p4) RETURNING id", _cfg.Current.DefaultStrategy, Api.J(snapshot), Db.NowText(), user, planSetId.ToString()));
        await _db.ExecuteAsync("UPDATE plan_sets SET state='Confirmed',batch_id=$p0 WHERE id=$p1", batchId, planSetId);
        await _db.ExecuteAsync("UPDATE reorganize_plans SET batch_id=$p0 WHERE plan_set_id=$p1 AND excluded=0 AND conflict_flag=0", batchId, planSetId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'预演确认',$p1,'成功',$p2)", user, batchId, Db.NowText());
        return new { batchId, planSetId, itemCount = plans.Count };
    }

    public async Task ExcludeAsync(long planId, bool excluded) =>
        await _db.ExecuteAsync("UPDATE reorganize_plans SET excluded=$p0 WHERE id=$p1", excluded ? 1 : 0, planId);

    /// <summary>
    /// 逐级回退（Planned → Confirmed）：把处于预演节点的文件退回已确认节点。
    /// 仅处理当前 flow_stage='Planned' 的文件：清除其在 Draft 预演集合中的计划条目，并复位节点。
    /// 已进入执行批次（Organized）的文件不受理，须先走整理回退。
    /// </summary>
    public async Task<object> RollbackPlannedToConfirmedAsync(List<long> fileIds, string user)
    {
        if (fileIds == null || fileIds.Count == 0) return new { rolledBack = 0, skipped = 0, requested = 0 };
        var distinct = fileIds.Distinct().ToList();
        var now = Db.NowText();
        var rolledBack = new List<long>();
        var skipped = new List<object>();
        await using var conn = _db.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        try
        {
            foreach (var id in distinct)
            {
                var row = await _db.FirstCoreAsync(conn, tx, "SELECT flow_stage FROM media_files WHERE id=$p0", id);
                if (row == null) { skipped.Add(new { fileId = id, reason = "文件不存在" }); continue; }
                var stage = row["flow_stage"] as string ?? FlowService.Pending;
                if (stage != FlowService.Planned)
                {
                    var hint = stage == FlowService.Organized ? "请先从已整理节点回退" :
                               stage == FlowService.Confirmed ? "已在已确认节点" : $"当前节点 {stage}";
                    skipped.Add(new { fileId = id, reason = $"{hint}，仅预演节点可回退至已确认" });
                    continue;
                }
                // 删除该文件在 Draft 预演集合中的计划条目（尚未执行，故无物理副作用），并清空所属空集合标记
                await _db.ExecuteCoreAsync(conn, tx,
                    @"DELETE FROM reorganize_plans WHERE media_file_id=$p0 AND plan_set_id IN (SELECT id FROM plan_sets WHERE state='Draft')", id);
                var n = await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE media_files SET flow_stage='Confirmed',updated_at=$p0 WHERE id=$p1 AND flow_stage='Planned'", now, id);
                if (n <= 0) { skipped.Add(new { fileId = id, reason = "节点已被并发改动，跳过" }); continue; }
                rolledBack.Add(id);
            }
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        if (rolledBack.Count > 0)
            await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'预演回退',$p1,'成功',$p2)",
                user, string.Join(",", rolledBack), Db.NowText());
        return new { rolledBack = rolledBack.Count, skipped = skipped.Count, requested = distinct.Count, skippedDetail = skipped };
    }

    public static string Render(string template, Dictionary<string, string> vars)
    {
        var s = Regex.Replace(template, @"\{(\w+)\}", m => vars.TryGetValue(m.Groups[1].Value, out var v) ? v : "");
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
