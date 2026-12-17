#nullable enable
using MediaLib.Data;
using MediaLib.Infrastructure;
using Microsoft.Data.Sqlite;

namespace MediaLib.Services;

/// <summary>
/// 启动迁移：把 episodes.episode_no 从 INTEGER 重建为 REAL，以支持小数集数（8.5 = 第 8 集下半 Part2）。
/// 幂等：列已是 REAL 时不改动；执行前在线备份，改表在单事务内完成，失败回滚，随后全量重建 FTS。
/// 与 DuplicateWorkMergeService 相同的备份/事务/日志风格。
/// </summary>
public sealed class EpisodeDecimalMigrationService
{
    private readonly Db _db;
    private readonly ILogger<EpisodeDecimalMigrationService> _log;

    public EpisodeDecimalMigrationService(Db db, ILogger<EpisodeDecimalMigrationService> log)
    {
        _db = db;
        _log = log;
    }

    private async Task<bool> NeedsMigrationAsync()
    {
        var cols = await _db.QueryAsync("PRAGMA table_info(episodes)");
        var col = cols.FirstOrDefault(r =>
            string.Equals(r["name"] as string, "episode_no", StringComparison.OrdinalIgnoreCase));
        if (col == null) return false;
        var type = (col["type"] as string ?? "").Trim().ToUpperInvariant();
        return type != "REAL";
    }

    public async Task<object> MigrateAsync()
    {
        if (!await NeedsMigrationAsync()) return new { migrated = 0, backup = "" };

        var backupPath = Path.Combine(AppPaths.BackupsDir, $"medialib-episode-real-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        await _db.BackupAsync(backupPath);

        await using var c = _db.Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        try
        {
            await _db.ExecuteCoreAsync(c, tx, @"CREATE TABLE episodes_new (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 work_id INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
 season_no INTEGER,
 episode_no REAL,
 title TEXT,
 overview TEXT,
 external_id TEXT,
 UNIQUE(work_id, season_no, episode_no)
)");
            await _db.ExecuteCoreAsync(c, tx,
                "INSERT INTO episodes_new(id,work_id,season_no,episode_no,title,overview,external_id) " +
                "SELECT id,work_id,season_no,CAST(episode_no AS REAL),title,overview,external_id FROM episodes");
            await _db.ExecuteCoreAsync(c, tx, "DROP TABLE episodes");
            await _db.ExecuteCoreAsync(c, tx, "ALTER TABLE episodes_new RENAME TO episodes");
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }

        // 分集标题参与 FTS 聚合，表重建后全量重建保证检索命中片段一致。
        await new CatalogService(_db).RefreshFtsAsync(Array.Empty<long>(), true);
        _log.LogInformation("episodes.episode_no 已迁移为 REAL；备份 {Backup}", backupPath);
        return new { migrated = 1, backup = backupPath };
    }
}
