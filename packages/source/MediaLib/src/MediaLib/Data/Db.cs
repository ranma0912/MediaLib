using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaLib.Infrastructure;

namespace MediaLib.Data;

/// <summary>SQLite 数据访问门面。所有写操作短事务，WAL 模式，外键开启。</summary>
public sealed class Db
{
    private readonly string _connectionString;

    public Db(IConfiguration cfg)
    {
        var conn = cfg.GetConnectionString("Default") ?? "Data Source=app_data/medialib.db;Cache=Shared";
        // 配置中仍写相对路径，运行时锚定到程序目录，避免工作目录漂移导致数据写到别处
        _connectionString = Regex.Replace(conn, @"(?<=Data Source=)[^;]+", m =>
        {
            var p = m.Value.Trim();
            return p.Length == 0 || Path.IsPathRooted(p) ? p : AppPaths.Resolve(p);
        }, RegexOptions.IgnoreCase);
        var dir = Path.GetDirectoryName(_connectionString.Replace("Data Source=", "", StringComparison.OrdinalIgnoreCase).Split(';')[0]);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public async Task InitAsync()
    {
        await using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; " + Schema.Sql;
            await cmd.ExecuteNonQueryAsync();
        }
        // 对照缓存结构升级：该表尚未发布，开发库若已有旧结构（唯一键/来源列/过期列不同）直接重建。
        using (var info = c.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(match_keyword_index)";
            using var reader = await info.ExecuteReaderAsync();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync()) columns.Add(reader["name"] as string ?? "");
            if (columns.Count > 0 && (!columns.Contains("work_id_source") || !columns.Contains("expires_at") || !columns.Contains("hit_count")))
            {
                using var rebuild = c.CreateCommand();
                rebuild.CommandText = "DROP TABLE match_keyword_index; " + Schema.KeywordIndexDdl;
                await rebuild.ExecuteNonQueryAsync();
            }
        }
        // 兼容升级：旧库已存在 works 表时补列（CREATE TABLE IF NOT EXISTS 不会加新列）
        using (var info = c.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(works)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, "release_date", StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = "ALTER TABLE works ADD COLUMN release_date TEXT";
                await alter.ExecuteNonQueryAsync();
            }
        }
        // 目录层级要素升级：works 补 region/genre/category 三列（新库已由 Schema.Sql 建出）
        foreach (var column in new[] { ("region", "TEXT"), ("genre", "TEXT"), ("category", "TEXT") })
        {
            using var info = c.CreateCommand();
            info.CommandText = "PRAGMA table_info(works)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, column.Item1, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = $"ALTER TABLE works ADD COLUMN {column.Item1} {column.Item2} NOT NULL DEFAULT ''";
                await alter.ExecuteNonQueryAsync();
            }
        }
        // 流程节点升级：新增 flow_stage 列（节点唯一真相源：Pending/Confirmed/Organized/Skipped，三段式）
        using (var info = c.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(media_files)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, "flow_stage", StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = "ALTER TABLE media_files ADD COLUMN flow_stage TEXT NOT NULL DEFAULT 'Pending'";
                await alter.ExecuteNonQueryAsync();
                // 按旧字段回填初始节点（幂等：仅本此补列时执行）
                using var backfill = c.CreateCommand();
                backfill.CommandText = @"
                    UPDATE media_files SET flow_stage='Organized' WHERE COALESCE(organize_state,'None')='Organized';
                    UPDATE media_files SET flow_stage='Skipped' WHERE flow_stage='Pending' AND match_state='Skipped';
                    UPDATE media_files SET flow_stage='Confirmed' WHERE flow_stage='Pending' AND match_state='Confirmed';";
                await backfill.ExecuteNonQueryAsync();
            }
        }
        using (var idx = c.CreateCommand())
        {
            idx.CommandText = "CREATE INDEX IF NOT EXISTS ix_media_flow_stage ON media_files(flow_stage);";
            await idx.ExecuteNonQueryAsync();
        }
        // 扫描完成时间：旧库补 scanned_at 列并用 updated_at 回填历史近似值（新库已由 Schema.Sql 建出）
        using (var info = c.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(media_files)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, "scanned_at", StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = "ALTER TABLE media_files ADD COLUMN scanned_at TEXT";
                await alter.ExecuteNonQueryAsync();
                using var backfill = c.CreateCommand();
                backfill.CommandText = "UPDATE media_files SET scanned_at=updated_at WHERE scanned_at IS NULL";
                await backfill.ExecuteNonQueryAsync();
            }
        }
        // 已整理清单：旧库补落盘时间/目标路径/整理方式三列，并从批次快照回填历史近似值
        var organizeColumns = new[] { "organized_at", "organize_target", "organize_op" };
        var addedOrganizeColumns = false;
        foreach (var column in organizeColumns)
        {
            using var info = c.CreateCommand();
            info.CommandText = "PRAGMA table_info(media_files)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, column, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = $"ALTER TABLE media_files ADD COLUMN {column} TEXT";
                await alter.ExecuteNonQueryAsync();
                addedOrganizeColumns = true;
            }
        }
        if (addedOrganizeColumns)
        {
            var batchRows = new List<(string Raw, string At)>();
            using (var batches = c.CreateCommand())
            {
                batches.CommandText = "SELECT before_after_snapshot,finished_at FROM operation_batches WHERE COALESCE(before_after_snapshot,'')<>'' ORDER BY id";
                using var br = await batches.ExecuteReaderAsync();
                while (await br.ReadAsync())
                    batchRows.Add((br["before_after_snapshot"] as string ?? "", br["finished_at"] as string ?? ""));
            }
            foreach (var (raw, at) in batchRows)
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (!item.TryGetProperty("mediaFileId", out var idEl)) continue;
                        var id = idEl.GetInt64();
                        var after = item.TryGetProperty("after", out var a) ? a.GetString() ?? "" : "";
                        var op = item.TryGetProperty("opType", out var o) ? o.GetString() ?? "" : "";
                        using var upd = c.CreateCommand();
                        upd.CommandText = @"UPDATE media_files SET
                            organize_target=COALESCE(organize_target,$p0),
                            organize_op=COALESCE(organize_op,$p1),
                            organized_at=COALESCE(organized_at,$p2)
                            WHERE id=$p3 AND COALESCE(organize_state,'None')='Organized'";
                        upd.Parameters.AddWithValue("$p0", after);
                        upd.Parameters.AddWithValue("$p1", op);
                        upd.Parameters.AddWithValue("$p2", at);
                        upd.Parameters.AddWithValue("$p3", id);
                        await upd.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception) { /* 历史批次快照格式异常时跳过，不影响启动 */ }
            }
        }
        // 安全加固：旧库补口令状态列（新库已由 Schema.Sql 建出）
        foreach (var column in new[] { "must_change_password", "initial_credential_issued" })
        {
            using var info = c.CreateCommand();
            info.CommandText = "PRAGMA table_info(app_users)";
            using var reader = await info.ExecuteReaderAsync();
            var exists = false;
            while (await reader.ReadAsync())
                if (string.Equals(reader["name"] as string, column, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
            if (!exists)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = $"ALTER TABLE app_users ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0";
                await alter.ExecuteNonQueryAsync();
            }
        }
    }

    public async Task<int> ExecuteAsync(string sql, params object[] args)
    {
        await using var c = Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        var n = await ExecuteCoreAsync(c, tx, sql, args);
        await tx.CommitAsync();
        return n;
    }

    public async Task<int> ExecuteCoreAsync(SqliteConnection c, SqliteTransaction tx, string sql, params object[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Bind(cmd, args);
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task<object> ScalarAsync(string sql, params object[] args)
    {
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, args);
        return await cmd.ExecuteScalarAsync();
    }

    public async Task<List<Dictionary<string, object>>> QueryAsync(string sql, params object[] args)
    {
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, args);
        await using var reader = await cmd.ExecuteReaderAsync();
        var result = new List<Dictionary<string, object>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object>();
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            result.Add(row);
        }
        return result;
    }

    public async Task<Dictionary<string, object>> FirstAsync(string sql, params object[] args)
    {
        var rows = await QueryAsync(sql, args);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>复用当前连接读取，避免写事务期间跨连接读被 SQLite 写锁阻塞。</summary>
    public async Task<List<Dictionary<string, object>>> QueryCoreAsync(SqliteConnection c, SqliteTransaction tx, string sql, params object[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Bind(cmd, args);
        await using var reader = await cmd.ExecuteReaderAsync();
        var result = new List<Dictionary<string, object>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object>();
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            result.Add(row);
        }
        return result;
    }

    public async Task<Dictionary<string, object>> FirstCoreAsync(SqliteConnection c, SqliteTransaction tx, string sql, params object[] args)
    {
        var rows = await QueryCoreAsync(c, tx, sql, args);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<object> ScalarCoreAsync(SqliteConnection c, SqliteTransaction tx, string sql, params object[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        Bind(cmd, args);
        return await cmd.ExecuteScalarAsync();
    }

    public async Task<int> CountAsync(string sql, params object[] args) => Convert.ToInt32(await ScalarAsync(sql, args));

    public static void Bind(SqliteCommand cmd, object[] args)
    {
        for (var i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
    }

    public static string Placeholders(int count) => string.Join(",", Enumerable.Range(0, count).Select(i => "$p" + i));

    /// <summary>在线备份（含 WAL 未 checkpoint 数据）。</summary>
    public async Task BackupAsync(string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        if (File.Exists(targetPath)) File.Delete(targetPath);
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"VACUUM INTO '{targetPath.Replace("'", "''")}'";
        await cmd.ExecuteNonQueryAsync();
    }

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static string NowText() => DateTime.UtcNow.ToString("o");
}

public static class Schema
{
    /// <summary>对照缓存表的独立 DDL，供旧结构升级时原样重建；需与 Sql 中同名表定义保持一致。</summary>
    public const string KeywordIndexDdl = @"
CREATE TABLE IF NOT EXISTS match_keyword_index (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 keyword TEXT NOT NULL,
 keyword_norm TEXT NOT NULL,
 file_path TEXT NOT NULL DEFAULT '',
 file_path_norm TEXT NOT NULL DEFAULT '',
 work_id INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
 work_type TEXT NOT NULL DEFAULT '',
 work_source TEXT NOT NULL DEFAULT '',
 work_id_source TEXT NOT NULL DEFAULT '',
 work_external_id TEXT NOT NULL DEFAULT '',
 work_title TEXT NOT NULL DEFAULT '',
 confirmed_at TEXT NOT NULL,
 expires_at TEXT NOT NULL DEFAULT '',
 hit_count INTEGER NOT NULL DEFAULT 0,
 UNIQUE(keyword_norm, file_path_norm, work_id)
);
CREATE INDEX IF NOT EXISTS ix_mki_keyword_norm ON match_keyword_index(keyword_norm);
CREATE INDEX IF NOT EXISTS ix_mki_file_path_norm ON match_keyword_index(file_path_norm);
CREATE INDEX IF NOT EXISTS ix_mki_expires_at ON match_keyword_index(expires_at);";

    public const string Sql = @"
CREATE TABLE IF NOT EXISTS media_files (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 path TEXT NOT NULL,
 path_norm TEXT NOT NULL UNIQUE,
 size INTEGER NOT NULL DEFAULT 0,
 mtime_utc TEXT NOT NULL,
 volume_id TEXT NOT NULL DEFAULT '',
 volume_fs TEXT NOT NULL DEFAULT '',
 container TEXT,
 ext TEXT NOT NULL DEFAULT '',
 hash TEXT,
 scan_state TEXT NOT NULL DEFAULT 'Indexed',
 match_state TEXT NOT NULL DEFAULT 'Pending',
 organize_state TEXT NOT NULL DEFAULT 'None',
 flow_stage TEXT NOT NULL DEFAULT 'Pending',
 created_at TEXT NOT NULL,
 updated_at TEXT NOT NULL,
 scanned_at TEXT,
 organized_at TEXT,
 organize_target TEXT,
 organize_op TEXT
);
CREATE INDEX IF NOT EXISTS ix_media_volume ON media_files(volume_id, organize_state);
CREATE INDEX IF NOT EXISTS ix_media_match ON media_files(match_state);
CREATE INDEX IF NOT EXISTS ix_media_flow_stage ON media_files(flow_stage);
CREATE TABLE IF NOT EXISTS works (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 title TEXT NOT NULL,
 original_title TEXT,
 aliases TEXT,
 type TEXT NOT NULL DEFAULT 'movie',
 year INTEGER,
 release_date TEXT,
 overview TEXT,
 episode_count INTEGER,
 season_count INTEGER,
 source TEXT,
 external_id TEXT,
 fetched_at TEXT,
 protected_fields TEXT,
 region TEXT NOT NULL DEFAULT '',
 genre TEXT NOT NULL DEFAULT '',
 category TEXT NOT NULL DEFAULT '',
 UNIQUE(source, external_id)
);
CREATE INDEX IF NOT EXISTS ix_works_title ON works(title);
-- 已确认作品封面：按 work_id 一份（works 本身 UNIQUE(source,external_id)），w185 小图以 BLOB 入库
CREATE TABLE IF NOT EXISTS work_posters (
 work_id INTEGER PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
 content_type TEXT NOT NULL DEFAULT 'image/jpeg',
 image BLOB NOT NULL,
 source_url TEXT,
 fetched_at TEXT NOT NULL
);
-- 缺封面自动补抓：每个作品仅一行，记录连续失败次数与冷却到期时间（成功即删除）
CREATE TABLE IF NOT EXISTS poster_backfill_attempts (
 work_id INTEGER PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
 failures INTEGER NOT NULL DEFAULT 0,
 last_attempt_at TEXT NOT NULL,
 last_error TEXT,
 next_retry_at TEXT
);
CREATE TABLE IF NOT EXISTS episodes (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 work_id INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
 season_no INTEGER,
 episode_no REAL,
 title TEXT,
 overview TEXT,
 external_id TEXT,
 UNIQUE(work_id, season_no, episode_no)
);
CREATE TABLE IF NOT EXISTS persons (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 name TEXT NOT NULL,
 aliases TEXT,
 external_id TEXT
);
CREATE INDEX IF NOT EXISTS ix_person_name ON persons(name);
CREATE TABLE IF NOT EXISTS roles (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 role_name TEXT NOT NULL,
 person_id INTEGER NOT NULL REFERENCES persons(id) ON DELETE RESTRICT,
 work_id INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_role_name ON roles(role_name);
CREATE TABLE IF NOT EXISTS match_records (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 media_file_id INTEGER NOT NULL REFERENCES media_files(id) ON DELETE CASCADE,
 work_id INTEGER REFERENCES works(id) ON DELETE SET NULL,
 source TEXT NOT NULL,
 external_id TEXT,
 confidence REAL NOT NULL DEFAULT 0,
 payload TEXT,
 field_sources TEXT,
 user_confirmed INTEGER NOT NULL DEFAULT 0,
 user_edited INTEGER NOT NULL DEFAULT 0,
 state TEXT NOT NULL DEFAULT 'Candidate',
 fetched_at TEXT,
 cache_expires_at TEXT,
 UNIQUE(media_file_id, source, external_id)
);
CREATE INDEX IF NOT EXISTS ix_match_state ON match_records(state);
CREATE INDEX IF NOT EXISTS ix_match_records_media_file_state ON match_records(media_file_id, state);
-- 检索关键词↔作品对照缓存：任何形式确认入库时记录「实际用于检索的关键词」与文件、作品要素。
-- 同一（关键词 + 文件名 + 作品）只保留一条最新记录；不同关键词/文件名对同一作品各记一条。
-- 退出机制沿用来源缓存：expires_at 到期即失效，由维护后台定期清理，查询侧也跳过过期行。
CREATE TABLE IF NOT EXISTS match_keyword_index (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 keyword TEXT NOT NULL,
 keyword_norm TEXT NOT NULL,
 file_path TEXT NOT NULL DEFAULT '',
 file_path_norm TEXT NOT NULL DEFAULT '',
 work_id INTEGER NOT NULL REFERENCES works(id) ON DELETE CASCADE,
 work_type TEXT NOT NULL DEFAULT '',
 work_source TEXT NOT NULL DEFAULT '',
 work_id_source TEXT NOT NULL DEFAULT '',
 work_external_id TEXT NOT NULL DEFAULT '',
 work_title TEXT NOT NULL DEFAULT '',
 confirmed_at TEXT NOT NULL,
 expires_at TEXT NOT NULL DEFAULT '',
 hit_count INTEGER NOT NULL DEFAULT 0,
 UNIQUE(keyword_norm, file_path_norm, work_id)
);
CREATE INDEX IF NOT EXISTS ix_mki_keyword_norm ON match_keyword_index(keyword_norm);
CREATE INDEX IF NOT EXISTS ix_mki_file_path_norm ON match_keyword_index(file_path_norm);
CREATE INDEX IF NOT EXISTS ix_mki_expires_at ON match_keyword_index(expires_at);
CREATE TABLE IF NOT EXISTS plan_sets (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 trigger TEXT NOT NULL DEFAULT 'manual',
 created_at TEXT NOT NULL,
 state TEXT NOT NULL DEFAULT 'Draft',
 item_count INTEGER NOT NULL DEFAULT 0,
 batch_id INTEGER
);
CREATE TABLE IF NOT EXISTS reorganize_plans (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 plan_set_id INTEGER NOT NULL REFERENCES plan_sets(id) ON DELETE CASCADE,
 media_file_id INTEGER NOT NULL REFERENCES media_files(id),
 source_path TEXT NOT NULL,
 target_path TEXT NOT NULL,
 op_type TEXT NOT NULL,
 strategy TEXT,
 fallback_reason TEXT,
 validation TEXT NOT NULL,
 conflict_flag INTEGER NOT NULL DEFAULT 0,
 excluded INTEGER NOT NULL DEFAULT 0,
 batch_id INTEGER,
 UNIQUE(plan_set_id, target_path)
);
CREATE INDEX IF NOT EXISTS ix_plan_batch ON reorganize_plans(batch_id);
CREATE TABLE IF NOT EXISTS operation_batches (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 type TEXT NOT NULL DEFAULT 'Reorganize',
 strategy TEXT NOT NULL,
 before_after_snapshot TEXT NOT NULL,
 created_at TEXT NOT NULL,
 finished_at TEXT,
 state TEXT NOT NULL DEFAULT 'Planned',
 operator TEXT NOT NULL,
 revocable INTEGER NOT NULL DEFAULT 1,
 trigger TEXT,
 revoke_results TEXT,
 summary TEXT
);
CREATE TABLE IF NOT EXISTS watch_events (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 root TEXT NOT NULL,
 path TEXT NOT NULL,
 old_path TEXT,
 event_type TEXT NOT NULL,
 first_at TEXT NOT NULL,
 last_at TEXT NOT NULL,
 stable_state TEXT NOT NULL DEFAULT 'WaitingStable',
 debounce_key TEXT NOT NULL UNIQUE,
 batch_id INTEGER,
 result TEXT,
 event_count INTEGER NOT NULL DEFAULT 1,
 samples TEXT
);
CREATE INDEX IF NOT EXISTS ix_watch_state ON watch_events(stable_state, last_at);
CREATE TABLE IF NOT EXISTS task_logs (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 task_id TEXT NOT NULL,
 task_type TEXT NOT NULL,
 level TEXT NOT NULL,
 message TEXT NOT NULL,
 state TEXT,
 file TEXT,
 api TEXT,
 elapsed_ms INTEGER,
 error_code TEXT,
 created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_tasklog_time ON task_logs(created_at, level);
CREATE TABLE IF NOT EXISTS backend_config (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 group_name TEXT NOT NULL,
 key TEXT NOT NULL,
 value TEXT,
 value_encrypted TEXT,
 value_type TEXT NOT NULL DEFAULT 'String',
 requires_restart INTEGER NOT NULL DEFAULT 0,
 effective_state TEXT NOT NULL DEFAULT 'Active',
 row_version INTEGER NOT NULL DEFAULT 0,
 updated_at TEXT NOT NULL,
 updated_by TEXT,
 migration_tag TEXT,
 UNIQUE(group_name, key)
);
CREATE TABLE IF NOT EXISTS config_version (
 id INTEGER PRIMARY KEY CHECK (id=1),
 version INTEGER NOT NULL DEFAULT 0,
 updated_at TEXT NOT NULL,
 updated_by TEXT
);
INSERT OR IGNORE INTO config_version(id,version,updated_at) VALUES(1,0,'');
CREATE TABLE IF NOT EXISTS audit_logs (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 user TEXT NOT NULL,
 action TEXT NOT NULL,
 target TEXT,
 result TEXT NOT NULL,
 at TEXT NOT NULL,
 trace_id TEXT
);
CREATE INDEX IF NOT EXISTS ix_audit_at ON audit_logs(at, user);
CREATE TABLE IF NOT EXISTS cache_entries (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 cache_type TEXT NOT NULL,
 source TEXT NOT NULL,
 cache_key TEXT NOT NULL UNIQUE,
 external_id TEXT,
 payload TEXT NOT NULL,
 fetched_at TEXT NOT NULL,
 expires_at TEXT,
 hit_count INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS tasks (
 id TEXT PRIMARY KEY,
 type TEXT NOT NULL,
 state TEXT NOT NULL,
 priority INTEGER NOT NULL DEFAULT 0,
 payload TEXT,
 resume_token TEXT,
 error_code TEXT,
 created_at TEXT NOT NULL,
 started_at TEXT,
 finished_at TEXT,
 operator TEXT,
 result TEXT,
 progress INTEGER NOT NULL DEFAULT 0,
 stage TEXT
);
CREATE TABLE IF NOT EXISTS app_users (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 user_name TEXT NOT NULL UNIQUE,
 password_hash TEXT NOT NULL,
 role TEXT NOT NULL DEFAULT 'R1',
 display_name TEXT,
 created_at TEXT NOT NULL,
 must_change_password INTEGER NOT NULL DEFAULT 0,
 initial_credential_issued INTEGER NOT NULL DEFAULT 0
);
-- SEC-003：登录限速与账户锁定状态（按用户名，跨重启持久化）
CREATE TABLE IF NOT EXISTS login_security (
 user_name TEXT PRIMARY KEY,
 attempts TEXT NOT NULL DEFAULT '',
 fail_count INTEGER NOT NULL DEFAULT 0,
 locked_until TEXT NOT NULL DEFAULT ''
);
CREATE VIRTUAL TABLE IF NOT EXISTS fts_media USING fts5(
 media_id UNINDEXED, title, overview, episode_title, role_name, person_name, file_name, path,
 tokenize='unicode61'
);
-- 历史上 roles 无唯一约束，重复确认入库会累积相同（作品/演员/角色）记录。
-- 启动时幂等清理重复行，并建立唯一索引防止继续累积；同一演员在同一作品的不同角色不受影响。
DELETE FROM roles WHERE id NOT IN (SELECT MIN(id) FROM roles GROUP BY work_id, person_id, role_name);
CREATE UNIQUE INDEX IF NOT EXISTS ux_roles_work_person_role ON roles(work_id, person_id, role_name);
";
}
