using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;

namespace MediaLib.Services;

/// <summary>FR-13/NFR-11：备份、保留期清理、WAL 一致性、索引重建与校验修复。</summary>
public sealed class MaintenanceService : BackgroundService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly ILogger<MaintenanceService> _log;
    private readonly CatalogService _catalog;

    public MaintenanceService(Db db, ConfigService cfg, ILogger<MaintenanceService> log, CatalogService catalog)
    { _db = db; _cfg = cfg; _log = log; _catalog = catalog; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var minutes = Math.Max(30, _cfg.Current.Int("ops.backupIntervalMinutes", 720));
            try { await Task.Delay(TimeSpan.FromMinutes(minutes), ct); }
            catch (OperationCanceledException) { break; }
            try { await BackupAsync(); } catch (Exception e) { _log.LogWarning(e, "自动备份失败"); }
            await CleanupAsync();
        }
    }

    public async Task<string> BackupAsync()
    {
        var dir = AppPaths.BackupsDir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"medialib-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        await _db.BackupAsync(path);
        var keep = Math.Max(1, _cfg.Current.Int("ops.backupRetention", 7));
        foreach (var old in Directory.GetFiles(dir, "medialib-*.db").OrderByDescending(f => f).Skip(keep))
            File.Delete(old);
        return Path.GetFullPath(path);
    }

    public async Task CleanupAsync()
    {
        var c = _cfg.Current;
        await _db.ExecuteAsync("DELETE FROM task_logs WHERE created_at < $p0", DateTime.UtcNow.AddDays(-c.Int("ops.retention.taskLogDays", 90)).ToString("o"));
        await _db.ExecuteAsync("DELETE FROM watch_events WHERE stable_state='Processed' AND last_at < $p0", DateTime.UtcNow.AddDays(-c.Int("ops.retention.watchEventDays", 7)).ToString("o"));
        await _db.ExecuteAsync("DELETE FROM audit_logs WHERE at < $p0", DateTime.UtcNow.AddDays(-c.Int("ops.retention.auditLogDays", 365)).ToString("o"));
    }

    public async Task<object> ReindexAsync()
    {
        await _catalog.RefreshFtsAsync(Array.Empty<long>(), true);
        return new { rebuilt = await _db.CountAsync("SELECT COUNT(*) FROM fts_media") };
    }

    public async Task<object> RepairAsync() => await _catalog.RepairAsync();

    public async Task<object> RestoreAsync(string backupPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath)) throw new AppException("E-FILE", "备份文件不存在", 404);
        var dbPath = AppPaths.DbPath;
        await _db.BackupAsync(dbPath + ".before-restore");
        File.Copy(backupPath, dbPath, true);
        return new { restored = true, note = "请重启服务以重新加载数据库与配置" };
    }

    public async Task<object> HealthAsync() => new
    {
        status = "Healthy",
        uptimeSeconds = (long)(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
        files = await _db.CountAsync("SELECT COUNT(*) FROM media_files"),
        ftsRows = await _db.CountAsync("SELECT COUNT(*) FROM fts_media"),
        pendingMatches = await _db.CountAsync("SELECT COUNT(*) FROM media_files WHERE match_state IN ('Pending','Conflict')"),
        activeTasks = await _db.CountAsync("SELECT COUNT(*) FROM tasks WHERE state IN ('Queued','Running')"),
        pendingEvents = await _db.CountAsync("SELECT COUNT(*) FROM watch_events WHERE stable_state IN ('WaitingStable','Stable')"),
        configVersion = await _db.ScalarAsync("SELECT version FROM config_version WHERE id=1"),
        errorsLast24h = await _db.CountAsync("SELECT COUNT(*) FROM task_logs WHERE level='Error' AND created_at > $p0", DateTime.UtcNow.AddDays(-1).ToString("o"))
    };
}
