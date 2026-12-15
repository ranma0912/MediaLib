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
        List<long> fileIds, string strategy, string trigger, string user, ITaskContext ctx, CancellationToken ct)
    {
        var report = new AutoOrganizeReport();
        if (fileIds == null || fileIds.Count == 0) return report;
        var distinct = fileIds.Distinct().ToList();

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
            drafts.AddRange(await _plans.PrepareTargetsAsync(g.ToList(), strategy, g.Key, ct));

        report.PlanConflicts = drafts.Count(d => d.Conflict);
        var now = Db.NowText();
        var snapshot = drafts.Where(d => !d.Conflict).Select(d => new
        {
            planId = 0L, mediaFileId = d.FileId, before = d.SourcePath, after = d.TargetPath, opType = d.OpType
        }).ToList();

        // 批次记录仅作审计/历史路径恢复依据（不可撤销）：取消预演与批次确认后不再产生 Draft 预演集合。
        var batchId = Convert.ToInt64(await _db.ScalarAsync(
            @"INSERT INTO operation_batches(strategy,before_after_snapshot,created_at,state,operator,revocable,trigger)
              VALUES($p0,$p1,$p2,'Planned',$p3,0,$p4) RETURNING id",
            _cfg.Current.DefaultStrategy, Api.J(snapshot), now, user ?? "system", trigger ?? "manual"));

        var executable = drafts.Where(d => !d.Conflict).ToList();
        ctx?.Report(0, "开始整理", 0, executable.Count);
        for (var i = 0; i < executable.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var d = executable[i];
            var key = PathUtil.NormKey(d.SourcePath);
            var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromMilliseconds(_cfg.Current.Int("exec.lockTimeoutMs", 30000)), ct))
            {
                report.OrganizeFailed++;
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,'E-LOCK',$p3)",
                    ctx?.TaskId ?? batchId.ToString(), "执行锁超时，已跳过", d.SourcePath, Db.NowText());
                continue;
            }
            try
            {
                // 锁内复查节点：并发下文件可能已被其它整理推进，避免重复落盘
                var stageRow = await _db.FirstAsync("SELECT flow_stage FROM media_files WHERE id=$p0", d.FileId);
                if (stageRow == null || (stageRow["flow_stage"] as string ?? FlowService.Pending) != FlowService.Confirmed)
                    throw new AppException("E-STAGE", "文件节点已变更，跳过整理");

                // 执行前复查目标占用：外部占用则跳过，绝不覆盖
                if (File.Exists(d.TargetPath)) throw new AppException("E-CONFLICT", "目标在执行前被外部占用，已跳过");
                // 自触发抑制：覆盖物理动作涉及的源与目标路径（Move 会删除源、创建目标）
                _suppress.Suppress(new[] { d.SourcePath, d.TargetPath });

                switch (d.OpType)
                {
                    case "Copy": FileSystemOps.Copy(d.SourcePath, d.TargetPath); break;
                    case "HardLink": FileSystemOps.CreateHardLink(d.SourcePath, d.TargetPath); break;
                    default: FileSystemOps.Move(d.SourcePath, d.TargetPath); break;
                }
                // 节点守卫推进：Confirmed → Organized（与物理整理成功同事务语义）
                var n = await _db.ExecuteAsync(
                    "UPDATE media_files SET organize_state='Organized',flow_stage='Organized',updated_at=$p0 WHERE id=$p1 AND flow_stage='Confirmed'",
                    Db.NowText(), d.FileId);
                if (n <= 0) throw new AppException("E-STAGE", "物理已落盘但节点并发变更，请人工核对");
                await _catalog.RefreshFtsAsync(new[] { d.FileId });
                report.Organized++;
                report.OrganizedFiles.Add(new
                {
                    planId = 0L, fileId = d.FileId, before = d.SourcePath, after = d.TargetPath, opType = d.OpType
                });
            }
            catch (Exception ex)
            {
                report.OrganizeFailed++;
                var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,$p3,$p4)",
                    ctx?.TaskId ?? batchId.ToString(), ex.Message, d.SourcePath, cls, Db.NowText());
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
}
