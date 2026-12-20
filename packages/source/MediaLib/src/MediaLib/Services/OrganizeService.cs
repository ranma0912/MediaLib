using System.Collections.Concurrent;
using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>
/// 直接整理统一入口：已确认文件渲染目标路径 → 冲突校验 → 执行互斥落盘 → 推进到已整理。
/// 手动整理、全自动链路、目录监控三条路径共用；不再生成预演集合、不再请求确认批次、不提供回退。
/// 保留执行互斥（per-file 锁，键为规范化的源路径）与自触发抑制（Suppress 源/目标路径）。
/// </summary>
public sealed class OrganizeService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly PlanService _plans;
    private readonly CatalogService _catalog;
    private readonly SuppressRegistry _suppress;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public OrganizeService(Db db, ConfigService cfg, PlanService plans, CatalogService catalog, SuppressRegistry suppress)
    { _db = db; _cfg = cfg; _plans = plans; _catalog = catalog; _suppress = suppress; }

    /// <summary>
    /// 直接整理选中的已确认文件。模板按作品类型自动选择（movie→template.movie，其余→template.series）。
    /// 每条执行前复查目标未被外部占用，绝不覆盖；失败单条隔离；仅物理落盘成功的文件进入「已整理」。
    /// </summary>
    public async Task<AutoOrganizeReport> OrganizeDirectAsync(
        List<long> fileIds, string strategy, string trigger, string user, ITaskContext ctx, CancellationToken ct,
        IReadOnlyDictionary<long, string> sourceOverrides = null, Func<long, Task> revertOverride = null)
    {
        var report = new AutoOrganizeReport();
        if (fileIds == null || fileIds.Count == 0) return report;
        var distinct = fileIds.Distinct().ToList();
        Task RevertAsync(long id, string reason) => revertOverride != null
            ? revertOverride(id) : RevertToPendingAsync(id, reason);

        // 按作品类型分组选命名模板：与全自动链路保持一致，避免手动整理需要用户再选模板。
        // 分块查询规避 SQLite 参数数量上限（每块 500）。
        var typeByFile = new Dictionary<long, string>();
        for (var off = 0; off < distinct.Count; off += 500)
        {
            var chunk = distinct.Skip(off).Take(500).ToList();
            var rows = await _db.QueryAsync(@"SELECT m.media_file_id, COALESCE(w.type,'tv') work_type
                FROM match_records m LEFT JOIN works w ON w.id=m.work_id
                WHERE m.state='Selected' AND m.media_file_id IN (" + string.Join(',', chunk.Select((_, i) => "$p" + i)) + ")",
                chunk.Cast<object>().ToArray());
            foreach (var r in rows)
                typeByFile[Convert.ToInt64(r["media_file_id"])] =
                    (r["work_type"] as string ?? "tv") == "movie" ? "movie" : "series";
        }

        var drafts = new List<PlanDraft>();
        foreach (var g in distinct.GroupBy(id => typeByFile.TryGetValue(id, out var t) ? t : "series"))
            drafts.AddRange(await _plans.PrepareTargetsAsync(g.ToList(), strategy, g.Key, ct, sourceOverrides));

        report.PlanConflicts = drafts.Count(d => d.Conflict);
        var now = Db.NowText();
        var snapshot = drafts.Where(d => !d.Conflict).Select(d => new
        {
            planId = 0L, mediaFileId = d.FileId, before = d.PhysicalSourcePath, after = d.TargetPath, opType = d.OpType
        }).ToList();

        // 批次记录仅作审计/历史路径恢复依据（不可撤销）：取消预演与批次确认后不再产生 Draft 预演集合。
        var batchId = Convert.ToInt64(await _db.ScalarAsync(
            @"INSERT INTO operation_batches(strategy,before_after_snapshot,created_at,state,operator,revocable,trigger)
              VALUES($p0,$p1,$p2,'Planned',$p3,0,$p4) RETURNING id",
            _cfg.Current.DefaultStrategy, Api.J(snapshot), now, user ?? "system", trigger ?? "manual"));

        // 路径冲突的文件同样属于整理异常：退回待确认，不滞留在待整理列表
        foreach (var conflict in drafts.Where(d => d.Conflict))
            await RevertAsync(conflict.FileId, (string.IsNullOrEmpty(conflict.ErrorClass) ? "E-CONFLICT" : conflict.ErrorClass) + ":目标路径冲突/策略不满足");

        var executable = drafts.Where(d => !d.Conflict).ToList();
        ctx?.Report(0, "开始整理", 0, executable.Count);
        for (var i = 0; i < executable.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var d = executable[i];
            // 重整理时物理来源是上一次落盘路径；普通链路仍用扫描登记的源文件路径。
            var phys = string.IsNullOrWhiteSpace(d.PhysicalSourcePath) ? d.SourcePath : d.PhysicalSourcePath;
            var key = PathUtil.NormKey(phys);
            var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromMilliseconds(_cfg.Current.Int("exec.lockTimeoutMs", 30000)), ct))
            {
                report.OrganizeFailed++;
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,'E-LOCK',$p3)",
                    ctx?.TaskId ?? batchId.ToString(), "执行锁超时，已跳过", phys, Db.NowText());
                await RevertAsync(d.FileId, "E-LOCK:执行锁超时");
                continue;
            }
            try
            {
                // 锁内复查节点：并发下文件可能已被其它整理推进，避免重复落盘
                var stageRow = await _db.FirstAsync("SELECT flow_stage FROM media_files WHERE id=$p0", d.FileId);
                if (stageRow == null || (stageRow["flow_stage"] as string ?? FlowService.Pending) != FlowService.Confirmed)
                    throw new AppException("E-STAGE", "文件节点已变更，跳过整理");

                // 执行前复查目标占用：按冲突策略决定跳过/覆盖/改名（规划后可能被外部写入）。
                var conflictPolicy = _cfg.Current.Str("strategy.conflictPolicy", "Skip");
                var decision = FileSystemOps.Decide(d.TargetPath, conflictPolicy, d.SkipAsOrganized);
                var finalTarget = decision.Target;
                // 重整理若新目标就是当前落盘路径，不做物理移动，仅更新作品信息与元数据。
                var noOp = string.Equals(PathUtil.NormKey(phys), PathUtil.NormKey(finalTarget), StringComparison.OrdinalIgnoreCase);
                // 自触发抑制：覆盖物理动作涉及的源与目标路径（Move 会删除源、创建目标；Rename/Overwrite 会改写目标）
                _suppress.Suppress(new[] { phys, finalTarget });

                if (!decision.Skip && !noOp)
                {
                    switch (d.OpType)
                    {
                        case "Copy": FileSystemOps.Copy(phys, finalTarget, decision.Overwrite); break;
                        case "HardLink": FileSystemOps.CreateHardLink(phys, finalTarget, decision.Overwrite); break;
                        default: FileSystemOps.Move(phys, finalTarget, decision.Overwrite); break;
                    }
                }
                var skipped = decision.Skip || noOp;
                var organizedAt = Db.NowText();
                // 节点守卫推进：Confirmed → Organized（与物理落盘成功同事务语义；Skip 视为已整理同样推进）
                var n = await _db.ExecuteAsync(
                    "UPDATE media_files SET organize_state='Organized',flow_stage='Organized',organized_at=$p0,organize_target=$p1,organize_op=$p2,updated_at=$p3 WHERE id=$p4 AND flow_stage='Confirmed'",
                    organizedAt, finalTarget, skipped ? "Skip" : d.OpType, organizedAt, d.FileId);
                if (n <= 0) throw new AppException("E-STAGE", "落盘成功后节点并发变更，请人工核对");
                await _catalog.RefreshFtsAsync(new[] { d.FileId });
                report.Organized++;
                if (skipped) report.SkippedAsOrganized++;
                report.OrganizedFiles.Add(new
                {
                    planId = 0L, fileId = d.FileId, before = phys, after = finalTarget,
                    opType = skipped ? "Skip" : d.OpType, target = finalTarget,
                    renamedFrom = d.RenamedFrom, skippedAsOrganized = skipped
                });
            }
            catch (Exception ex)
            {
                report.OrganizeFailed++;
                var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,$p3,$p4)",
                    ctx?.TaskId ?? batchId.ToString(), ex.Message, phys, cls, Db.NowText());
                // 整理异常退回：仅仍在 Confirmed 节点的文件退回待确认（E-STAGE 已被其它链路推进的不误伤）
                await RevertAsync(d.FileId, cls + ":" + ex.Message);
            }
            finally { gate.Release(); }
            ctx?.Report((i + 1) * 100 / Math.Max(1, executable.Count), $"整理 {i + 1}/{executable.Count}", i + 1, executable.Count);
        }

        var state = report.OrganizeFailed == 0 && report.PlanConflicts == 0 ? "Done"
            : report.Organized > 0 ? "PartiallyCompleted" : "Failed";
        var summary = new { success = report.Organized, failed = report.OrganizeFailed, conflicts = report.PlanConflicts, total = drafts.Count };
        await _db.ExecuteAsync("UPDATE operation_batches SET state=$p0,finished_at=$p1,summary=$p2 WHERE id=$p3", state, Db.NowText(), Api.J(summary), batchId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'直接整理',$p1,$p2,$p3)",
            user ?? "system", batchId, state, Db.NowText());
        return report;
    }

    /// <summary>
    /// 整理异常退回：把单个文件从已确认节点退回待确认节点，使其从「待整理列表」消失、
    /// 重新出现在「待确认列表」供重新检索确认。用 flow_stage='Confirmed' 作节点守卫，
    /// 避免并发下已被其它链路推进（E-STAGE，例如物理已落盘）的文件被误伤。
    /// 同时清除该文件的 Selected 匹配记录，避免旧作品信息干扰二次确认。
    /// </summary>
    public async Task<bool> RevertToPendingAsync(long fileId, string reason)
    {
        var now = Db.NowText();
        // 节点守卫：仅仍处 Confirmed 的文件才退回
        var n = await _db.ExecuteAsync(
            "UPDATE media_files SET flow_stage='Pending',match_state='NeedsReview',updated_at=$p0 WHERE id=$p1 AND flow_stage='Confirmed'",
            now, fileId);
        if (n <= 0) return false;
        // 清除已选匹配记录，使文件回到待确认可重新检索（作品档案 work 本身保留，供档案页追溯）
        await _db.ExecuteAsync(
            "UPDATE match_records SET state='Ignored',user_confirmed=0 WHERE media_file_id=$p0 AND state='Selected'", fileId);
        await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,'E-REVERT',$p3)",
            "revert", $"整理异常已退回待确认：{reason}", fileId.ToString(), now);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'整理异常退回待确认',$p1,$p2,$p3)",
            "system", fileId, reason, now);
        return true;
    }
}
