using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;
using Microsoft.Data.Sqlite;

namespace MediaLib.Services;

public sealed class ScanService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    public ScanService(Db db, ConfigService cfg) { _db = db; _cfg = cfg; }

    /// <summary>clear=true 时先清空此前所有扫描结果（媒体文件索引及依赖记录），再从源目录全量重扫。</summary>
    public async Task<Dictionary<string, object>> ScanAsync(bool incremental, ITaskContext ctx, CancellationToken ct, bool clear = false)
    {
        var cfg = _cfg.Current;
        var added = 0; var changed = 0; var missing = 0; var failed = 0; var total = 0;
        var errors = new List<object>();
        // 本次新增/变更文件的 id：扫描完成后仅供自动匹配处理这批文件，而非全量待办
        var touchedIds = new List<long>();
        var roots = cfg.ScanRoots;

        // 全量扫描防呆：清空索引前必须确认扫描根有效，否则拒绝清空，
        // 避免配置解析失败（如全角引号导致空列表）时误删既有文件索引。
        if (clear)
        {
            var validRoots = roots.Count(r =>
            {
                try { return Directory.Exists(PathUtil.Normalize(r)); }
                catch { return false; }
            });
            if (validRoots == 0)
                throw new AppException("E-SCAN-ROOT",
                    roots.Count == 0
                        ? "扫描根目录为空或配置格式无效（请检查是否为英文半角引号的 JSON 数组），未清空既有索引"
                        : "配置的扫描根目录均不存在或无权限访问，未清空既有索引", 422);
        }

        if (clear)
        {
            ct.ThrowIfCancellationRequested();
            ctx?.Report(0, "清除既有扫描结果", 0, roots.Count);
            // 按外键依赖顺序清理：先删引用 media_files 的预演明细，再删匹配记录与文件索引。
            // 保留 works 作品档案、operation_batches 历史批次与 task_logs（新扫描会追加记录）。
            await using (var clearConn = _db.Open())
            await using (var clearTx = (SqliteTransaction)await clearConn.BeginTransactionAsync())
            {
                try
                {
                    await _db.ExecuteCoreAsync(clearConn, clearTx, "DELETE FROM reorganize_plans");
                    await _db.ExecuteCoreAsync(clearConn, clearTx, "DELETE FROM match_records");
                    await _db.ExecuteCoreAsync(clearConn, clearTx, "DELETE FROM media_files");
                    await clearTx.CommitAsync();
                }
                catch { await clearTx.RollbackAsync(); throw; }
            }
            ctx?.Report(1, "既有扫描结果已清除，开始全量扫描", 0, roots.Count);
        }

        ctx?.Report(2, "准备扫描", 0, roots.Count);
        for (var ri = 0; ri < roots.Count; ri++)
        {
            ct.ThrowIfCancellationRequested();
            string root;
            try { root = PathUtil.Normalize(roots[ri]); }
            catch (AppException e) { failed++; errors.Add(new { path = roots[ri], error = e.Message }); continue; }
            if (!Directory.Exists(root)) { failed++; errors.Add(new { path = root, error = "扫描根不存在或无权限" }); continue; }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var conn = _db.Open();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = cfg.Bool("scan.recursive", true), IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(root, "*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    var ext = PathUtil.Ext(file);
                    if (cfg.ExtWhitelist.Count > 0 && !cfg.ExtWhitelist.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
                    if (PathUtil.IsExcluded(root, file, cfg.ExcludePatterns)) continue;
                    var key = PathUtil.NormKey(file);
                    seen.Add(key);
                    var probe = FileSystemOps.Probe(file);
                    var old = await _db.FirstCoreAsync(conn, tx, "SELECT size,mtime_utc FROM media_files WHERE path_norm=$p0", key);
                    if (old != null && incremental && Convert.ToInt64(old["size"]) == probe.Size && (old["mtime_utc"] as string) == probe.Mtime)
                        continue;
                    if (old != null) changed++; else added++;
                    touchedIds.Add(await UpsertCoreAsync(conn, tx, file, probe.Size, probe.Mtime, ctx is null));
                    total++;
                }
                // 标记未出现的文件为缺失（仅全量扫描执行）
                if (!incremental)
                {
                    var rows = await _db.QueryCoreAsync(conn, tx, "SELECT id,path_norm FROM media_files WHERE path_norm LIKE $p0", PathUtil.NormKey(root).TrimEnd('\\') + "\\%");
                    foreach (var r in rows)
                    {
                        if (!seen.Contains((string)r["path_norm"]))
                        {
                            await _db.ExecuteCoreAsync(conn, tx, "UPDATE media_files SET scan_state='Missing',updated_at=$p0 WHERE id=$p1", Db.NowText(), r["id"]);
                            missing++;
                        }
                    }
                }
                await tx.CommitAsync();
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                failed++;
                errors.Add(new { path = root, error = ex.Message });
            }
            ctx?.Report((ri + 1) * 100 / Math.Max(1, roots.Count), $"扫描根 {ri + 1}/{roots.Count} 完成", ri + 1, roots.Count);
        }
        var report = new Dictionary<string, object>
        {
            ["added"] = added, ["changed"] = changed, ["missing"] = missing,
            ["failed"] = failed, ["total"] = total, ["errors"] = errors,
            ["touchedIds"] = touchedIds
        };
        await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,state,created_at,error_code) VALUES($p0,'Scan','Info',$p1,'Completed',$p2,NULL)",
            ctx?.TaskId ?? "manual", $"扫描完成：新增 {added}，变更 {changed}，缺失 {missing}，失败 {failed}；明细：{Api.J(errors)}", Db.NowText());
        return report;
    }

    public async Task RegisterSingleAsync(string path, bool hashEnabled = false)
    {
        var probe = FileSystemOps.Probe(path);
        await using var conn = _db.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        await UpsertCoreAsync(conn, tx, path, probe.Size, probe.Mtime, hashEnabled);
        await tx.CommitAsync();
    }

    /// <summary>登记/更新单个文件，返回其 media_files.id（供扫描后自动匹配锁定本次新增/变更文件）。</summary>
    private async Task<long> UpsertCoreAsync(SqliteConnection conn, SqliteTransaction tx, string file, long size, string mtime, bool hashEnabled)
    {
        var norm = PathUtil.NormKey(file);
        var hash = hashEnabled ? ComputeHash(file) : null;
        var volume = PathUtil.VolumeId(file);
        await _db.ExecuteCoreAsync(conn, tx, @"INSERT INTO media_files
          (path,path_norm,size,mtime_utc,volume_id,volume_fs,container,ext,hash,scan_state,match_state,organize_state,created_at,updated_at,scanned_at)
          VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,'Indexed','Pending','None',$p9,$p9,$p9)
          ON CONFLICT(path_norm) DO UPDATE SET
          path=excluded.path,size=excluded.size,mtime_utc=excluded.mtime_utc,volume_id=excluded.volume_id,
          volume_fs=excluded.volume_fs,container=excluded.container,hash=COALESCE(excluded.hash,media_files.hash),
          scan_state='Indexed',updated_at=excluded.updated_at,scanned_at=excluded.scanned_at",
          file, norm, size, mtime, volume, PathUtil.VolumeFs(file), FileSystemOps.DetectContainer(file),
          PathUtil.Ext(file), hash, Db.NowText());
        var id = await _db.ScalarCoreAsync(conn, tx, "SELECT id FROM media_files WHERE path_norm=$p0", norm);
        return Convert.ToInt64(id);
    }

    private static string ComputeHash(string file)
    {
        try
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var fs = new FileStream(PathUtil.LongPath(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return null; }
    }
}
