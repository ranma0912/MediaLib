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
                // 执行前复查目标占用：外部占用则跳过，绝不覆盖
                if (File.Exists(item.After))
                    throw new AppException("E-CONFLICT", "目标在执行前被外部占用，已跳过");
                switch (item.OpType)
                {
                    case "Copy": FileSystemOps.Copy(item.Before, item.After); break;
                    case "HardLink": FileSystemOps.CreateHardLink(item.Before, item.After); break;
                    default: FileSystemOps.Move(item.Before, item.After); break;
                }
                // 文件清单只反映源目录扫描结果：源文件字段（path/path_norm/size/ext/container）始终保留，
                // 整理仅以 organize_state 标记状态；目标路径记录在批次快照中供撤销与检索批次使用。
                await _db.ExecuteAsync("UPDATE media_files SET organize_state='Organized',updated_at=$p0 WHERE id=$p1",
                    Db.NowText(), item.MediaFileId);
                await _catalog.RefreshFtsAsync(new[] { item.MediaFileId });
                ok++;
                results.Add(new { item.PlanId, status = "Success", before = item.Before, after = item.After, opType = item.OpType });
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

    public async Task<object> RevokeAsync(long batchId, ITaskContext ctx, CancellationToken ct)
    {
        var batch = await _db.FirstAsync("SELECT * FROM operation_batches WHERE id=$p0", batchId);
        if (batch == null) throw new AppException("E-FILE", "批次不存在", 404);
        var snapshot = JsonSerializer.Deserialize<List<SnapshotItem>>((string)batch["before_after_snapshot"],
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        await _db.ExecuteAsync("UPDATE operation_batches SET state='Revoking' WHERE id=$p0", batchId);
        var results = new List<object>();
        var ok = 0; var fail = 0;
        for (var i = 0; i < snapshot.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = snapshot[i];
            // 逆操作按 opType 区分：HardLink/Copy 只删除目标副本，Move 则移动回原路径。
            if (!File.Exists(item.After))
            {
                results.Add(new { item.PlanId, status = "Skipped", reason = "目标文件不存在，跳过" });
                continue;
            }
            if (item.OpType is not ("HardLink" or "Copy") && File.Exists(item.Before))
            {
                results.Add(new { item.PlanId, status = "Skipped", reason = "原路径已被占用，跳过回移" });
                continue;
            }
            try
            {
                if (item.OpType is "HardLink" or "Copy") FileSystemOps.Delete(item.After);
                else FileSystemOps.Move(item.After, item.Before);
                // 源文件路径始终未变，撤销仅清除整理状态标记。
                await _db.ExecuteAsync("UPDATE media_files SET organize_state='None',updated_at=$p0 WHERE id=$p1",
                    Db.NowText(), item.MediaFileId);
                await _catalog.RefreshFtsAsync(new[] { item.MediaFileId });
                ok++;
                results.Add(new { item.PlanId, status = "Success", note = item.OpType == "HardLink" ? "仅删除新链接，源文件与其他链接未改动" : "已恢复" });
            }
            catch (Exception ex)
            {
                fail++;
                results.Add(new { item.PlanId, status = "Failed", reason = ex.Message });
            }
            ctx?.Report((i + 1) * 100 / Math.Max(1, snapshot.Count), $"撤销 {i + 1}/{snapshot.Count}", i + 1, snapshot.Count);
        }
        var state = fail == 0 ? "Revoked" : ok > 0 ? "PartiallyRevoked" : "Failed";
        await _db.ExecuteAsync("UPDATE operation_batches SET state=$p0,finished_at=$p1,revoke_results=$p2 WHERE id=$p3", state, Db.NowText(), Api.J(results), batchId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'批次撤销',$p1,$p2,$p3)", "system", batchId, state, Db.NowText());
        return new { batchId, state, success = ok, failed = fail, results };
    }

    /// <summary>
    /// 按文件回退（跨环节）：把选中的已整理文件先撤销物理整理（回退到源路径、清 organize_state），
    /// 再撤销匹配确认（Confirmed→Pending），使文件直接回到「匹配待办」。
    /// 物理逆操作按批次快照逐文件查找；HardLink/Copy 删除目标副本，Move 回移源文件。
    /// 未找到快照或目标缺失时仅清状态标记并给出提示，不中断其余文件。
    /// </summary>
    public async Task<object> RollbackFilesToPendingAsync(List<long> fileIds, string user, CancellationToken ct)
    {
        if (fileIds == null || fileIds.Count == 0) return new { reverted = 0, needAttention = 0, requested = 0, detail = new List<object>() };
        var distinct = fileIds.Distinct().ToList();
        var detail = new List<object>();
        var toRollbackMatch = new List<long>();
        int reverted = 0, needAttention = 0;

        // 汇总所有已完成/部分完成的批次快照，建立 mediaFileId → 逆操作项（取最后一次成功整理）。
        var batches = await _db.QueryAsync("SELECT id,before_after_snapshot FROM operation_batches WHERE state IN ('Done','PartiallyCompleted') ORDER BY id");
        var byFile = new Dictionary<long, SnapshotItem>();
        foreach (var b in batches)
        {
            var raw = b["before_after_snapshot"] as string;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            List<SnapshotItem> items;
            try { items = JsonSerializer.Deserialize<List<SnapshotItem>>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
            catch { continue; }
            foreach (var item in items) byFile[item.MediaFileId] = item; // 后写覆盖前写 → 最后一次
        }

        foreach (var id in distinct)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.FirstAsync("SELECT id,path,organize_state,match_state FROM media_files WHERE id=$p0", id);
            if (row == null) { detail.Add(new { fileId = id, result = "Skipped", reason = "文件不存在" }); needAttention++; continue; }
            var orgState = row["organize_state"] as string ?? "";
            var matchState = row["match_state"] as string ?? "";

            // 未整理：若已确认则直接走匹配回退；否则无需处理。
            if (orgState != "Organized")
            {
                if (matchState == "Confirmed") { toRollbackMatch.Add(id); detail.Add(new { fileId = id, result = "MatchOnly", note = "未整理，仅撤销匹配" }); }
                else { detail.Add(new { fileId = id, result = "Skipped", reason = $"当前状态 {matchState}/{orgState}，无需回退" }); needAttention++; }
                continue;
            }

            if (!byFile.TryGetValue(id, out var item) || string.IsNullOrEmpty(item.After))
            {
                // 无快照：无法定位目标文件，仅清整理标记，交由后续匹配回退，提示人工核对物理文件。
                await _db.ExecuteAsync("UPDATE media_files SET organize_state='None',updated_at=$p0 WHERE id=$p1", Db.NowText(), id);
                await _catalog.RefreshFtsAsync(new[] { id });
                if (matchState == "Confirmed") toRollbackMatch.Add(id);
                detail.Add(new { fileId = id, result = "StateReset", note = "未找到整理快照，已清整理标记；请人工核对物理文件" });
                needAttention++;
                continue;
            }

            var key = PathUtil.NormKey(item.After);
            var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromMilliseconds(_cfg.Current.Int("exec.lockTimeoutMs", 30000)), ct))
            {
                detail.Add(new { fileId = id, result = "Failed", reason = "执行锁超时，未回退" });
                needAttention++;
                continue;
            }
            try
            {
                if (!File.Exists(item.After))
                {
                    // 目标已不在（可能已被外部移动/整批撤销），只清状态。
                    await _db.ExecuteAsync("UPDATE media_files SET organize_state='None',updated_at=$p0 WHERE id=$p1", Db.NowText(), id);
                    if (matchState == "Confirmed") toRollbackMatch.Add(id);
                    detail.Add(new { fileId = id, result = "StateReset", note = "目标文件不存在，已清整理标记" });
                    needAttention++;
                }
                else if (item.OpType is not ("HardLink" or "Copy") && File.Exists(item.Before))
                {
                    detail.Add(new { fileId = id, result = "Failed", reason = "源路径已被占用，跳过回移以避免覆盖" });
                    needAttention++;
                }
                else
                {
                    if (item.OpType is "HardLink" or "Copy") FileSystemOps.Delete(item.After);
                    else FileSystemOps.Move(item.After, item.Before);
                    await _db.ExecuteAsync("UPDATE media_files SET organize_state='None',updated_at=$p0 WHERE id=$p1", Db.NowText(), id);
                    await _catalog.RefreshFtsAsync(new[] { id });
                    if (matchState == "Confirmed") toRollbackMatch.Add(id);
                    reverted++;
                    detail.Add(new { fileId = id, result = "Success", before = item.Before, after = item.After, opType = item.OpType });
                }
            }
            catch (Exception ex)
            {
                var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
                detail.Add(new { fileId = id, result = "Failed", reason = ex.Message, errorClass = cls });
                needAttention++;
            }
            finally { gate.Release(); }
            ct.ThrowIfCancellationRequested();
        }

        // 联动撤销匹配：此时文件 organize_state 已为 None，满足匹配回退前置条件。
        object matchResult = new { rolledBack = 0, skipped = 0 };
        if (toRollbackMatch.Count > 0)
            matchResult = await _matches.RollbackToPendingAsync(toRollbackMatch, user);

        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'回退至匹配待办',$p1,$p2,$p3)",
            user, string.Join(",", distinct), reverted > 0 ? "成功" : "需关注", Db.NowText());
        return new { reverted, needAttention, requested = distinct.Count, matchResult, detail };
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
