using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;

namespace MediaLib.Services;

/// <summary>FR-13/NFR-11：后台自动备份、保留期清理与检索对照缓存退出。原手动维护接口已下线。</summary>
public sealed class MaintenanceService : BackgroundService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly ILogger<MaintenanceService> _log;
    private readonly KeywordIndexService _keywords;

    public MaintenanceService(Db db, ConfigService cfg, ILogger<MaintenanceService> log, KeywordIndexService keywords)
    { _db = db; _cfg = cfg; _log = log; _keywords = keywords; }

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
        // 检索对照缓存与来源缓存同策略：到期即退出，由后台统一清理。
        try { await _keywords.PurgeExpiredAsync(); }
        catch (Exception e) { _log.LogWarning(e, "检索对照缓存过期清理失败"); }
    }

    public async Task<object> HealthAsync() => new
    {
        status = "Healthy",
        uptimeSeconds = (long)(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
        files = await _db.CountAsync("SELECT COUNT(*) FROM media_files"),
        ftsRows = await _db.CountAsync("SELECT COUNT(*) FROM fts_media"),
        pendingMatches = await _db.CountAsync("SELECT COUNT(*) FROM media_files WHERE match_state='NeedsReview'"),
        activeTasks = await _db.CountAsync("SELECT COUNT(*) FROM tasks WHERE state IN ('Queued','Running')"),
        pendingEvents = await _db.CountAsync("SELECT COUNT(*) FROM watch_events WHERE stable_state IN ('WaitingStable','Stable')"),
        configVersion = await _db.ScalarAsync("SELECT version FROM config_version WHERE id=1"),
        errorsLast24h = await _db.CountAsync("SELECT COUNT(*) FROM task_logs WHERE level='Error' AND created_at > $p0", DateTime.UtcNow.AddDays(-1).ToString("o"))
    };
}
