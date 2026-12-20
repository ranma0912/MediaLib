using System.Collections.Concurrent;
using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-08：批次执行、失败隔离、执行互斥与按批次撤销。</summary>
public sealed class ReorganizeService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly CatalogService _catalog;
    private readonly MatchService _matches;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public ReorganizeService(Db db, ConfigService cfg, CatalogService catalog, MatchService matches)
    { _db = db; _cfg = cfg; _catalog = catalog; _matches = matches; }

    public async Task<object> ExecuteAsync(long batchId, ITaskContext ctx, CancellationToken ct)
    {
        var batch = await _db.FirstAsync("SELECT * FROM operation_batches WHERE id=$p0", batchId);
        if (batch == null) throw new AppException("E-FILE", "批次不存在", 404);
        if (batch["state"] as string is "Revoked" or "Revoking") throw new AppException("E-CONFLICT", "批次已撤销", 409);
        await _db.ExecuteAsync("UPDATE operation_batches SET state='Running' WHERE id=$p0", batchId);
        var items = JsonSerializer.Deserialize<List<SnapshotItem>>((string)batch["before_after_snapshot"],
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        var results = new List<object>();
        var ok = 0; var fail = 0; var skip = 0;
        ctx?.Report(0, "开始执行", 0, items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            var key = PathUtil.NormKey(item.Before);
            var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromMilliseconds(_cfg.Current.Int("exec.lockTimeoutMs", 30000)), ct))
            {
                fail++;
                results.Add(new { item.PlanId, status = "Failed", reason = "执行锁超时，已跳过" });
                continue;
            }
            try
            {
                // 执行前复查目标占用：按冲突策略决定跳过/覆盖/改名（规划后可能被外部写入）
                var conflictPolicy = _cfg.Current.Str("strategy.conflictPolicy", "Skip");
                var decision = FileSystemOps.Decide(item.After, conflictPolicy);
                var finalTarget = decision.Target;
                if (!decision.Skip)
                {
                    switch (item.OpType)
                    {
                        case "Copy": FileSystemOps.Copy(item.Before, finalTarget, decision.Overwrite); break;
                        case "HardLink": FileSystemOps.CreateHardLink(item.Before, finalTarget, decision.Overwrite); break;
                        default: FileSystemOps.Move(item.Before, finalTarget, decision.Overwrite); break;
                    }
                }
                // 文件清单只反映源目录扫描结果：源文件字段（path/path_norm/size/ext/container）始终保留，
                // 整理仅以 organize_state 标记状态；目标路径记录在批次快照中供检索与历史路径恢复使用。
                // 节点推进：Confirmed → Organized（与物理落盘成功同事务语义；Skip 视为已整理同样推进）
                var organizedAt = Db.NowText();
                await _db.ExecuteAsync(@"UPDATE media_files SET organize_state='Organized',flow_stage='Organized',
                    organized_at=$p0,organize_target=$p1,organize_op=$p2,updated_at=$p3 WHERE id=$p4",
                    organizedAt, finalTarget, decision.Skip ? "Skip" : item.OpType, organizedAt, item.MediaFileId);
                await _catalog.RefreshFtsAsync(new[] { item.MediaFileId });
                ok++;
                if (decision.Skip) skip++;
                results.Add(new { item.PlanId, item.MediaFileId, status = "Success", before = item.Before, after = finalTarget, opType = decision.Skip ? "Skip" : item.OpType, skippedAsOrganized = decision.Skip });
            }
            catch (Exception ex)
            {
                fail++;
                var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
                results.Add(new { item.PlanId, status = "Failed", before = item.Before, after = item.After, reason = ex.Message, errorClass = cls });
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,file,error_code,created_at) VALUES($p0,'Reorganize','Error',$p1,$p2,$p3,$p4)",
                    ctx?.TaskId ?? batchId.ToString(), ex.Message, item.Before, cls, Db.NowText());
            }
            finally { gate.Release(); }
            ctx?.Report((i + 1) * 100 / Math.Max(1, items.Count), $"执行 {i + 1}/{items.Count}", i + 1, items.Count);
        }
        var state = fail == 0 ? "Done" : ok > 0 ? "PartiallyCompleted" : "Failed";
        var summary = new { success = ok, failed = fail, skipped = skip, total = items.Count };
        await _db.ExecuteAsync("UPDATE operation_batches SET state=$p0,finished_at=$p1,summary=$p2 WHERE id=$p3", state, Db.NowText(), Api.J(summary), batchId);
        await _db.ExecuteAsync("UPDATE plan_sets SET state='Done' WHERE batch_id=$p0", batchId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'重整理执行',$p1,$p2,$p3)",
            batch["operator"] as string ?? "system", batchId, state, Db.NowText());
        return new { batchId, state, summary, results };
    }

    /// <summary>
    /// 历史数据修复：旧版整理曾把 media_files 的源文件路径改写为目标路径。
    /// 依据批次快照把仍处于目标路径、且标记为 Organized 的记录恢复为源路径（幂等）。
    /// </summary>
    public async Task<int> RestoreSourcePathsAsync()
    {
        var batches = await _db.QueryAsync("SELECT before_after_snapshot FROM operation_batches ORDER BY id");
        var restored = 0;
        var touched = new List<long>();
        foreach (var b in batches)
        {
            var raw = b["before_after_snapshot"] as string;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            List<SnapshotItem> items;
            try { items = JsonSerializer.Deserialize<List<SnapshotItem>>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
            catch { continue; }
            foreach (var item in items)
            {
                var row = await _db.FirstAsync("SELECT id,path,path_norm,organize_state FROM media_files WHERE id=$p0", item.MediaFileId);
                if (row == null) continue;
                var curPath = (string)row["path"];
                if ((string)row["organize_state"] != "Organized") continue;
                // 仅当当前路径正是该批次写入的目标路径时才回退（避免误改已变更的记录）
                if (!string.Equals(curPath, item.After, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(PathUtil.NormKey(curPath), PathUtil.NormKey(item.After), StringComparison.OrdinalIgnoreCase)) continue;
                var sourceNorm = PathUtil.NormKey(item.Before);
                // 若源路径已被其他记录占用则跳过，避免 path_norm 唯一约束冲突
                var occupied = await _db.ScalarAsync("SELECT COUNT(*) FROM media_files WHERE path_norm=$p0 AND id<>$p1", sourceNorm, item.MediaFileId);
                if (Convert.ToInt64(occupied) > 0) continue;
                var n = await _db.ExecuteAsync("UPDATE media_files SET path=$p0,path_norm=$p1 WHERE id=$p2 AND path_norm=$p3",
                    item.Before, sourceNorm, item.MediaFileId, row["path_norm"]);
                if (n > 0) { restored++; touched.Add(item.MediaFileId); }
            }
        }
        if (touched.Count > 0) await _catalog.RefreshFtsAsync(touched);
        return restored;
    }

    private sealed class SnapshotItem
    {
        public long PlanId { get; set; }
        public long MediaFileId { get; set; }
        public string Before { get; set; }
        public string After { get; set; }
        public string OpType { get; set; }
    }
}
