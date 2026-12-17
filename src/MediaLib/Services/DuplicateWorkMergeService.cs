#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaLib.Data;
using MediaLib.Infrastructure;
using Microsoft.Data.Sqlite;

namespace MediaLib.Services;

/// <summary>
/// 启动迁移：合并“同名 + 同类型 + 同年”的重复作品。
/// 背景：works 的唯一键是 (source,external_id)，同一部剧/电影从 TMDB 与 AniDB，
/// 或以 movie:/tv: 两种前缀分别确认时，会生成多条作品；检索按 work_id 分组，
/// 于是同名作品在“媒体检索”列表出现两行。本服务把重复作品归并为一条，
/// 并把分集、角色、封面、匹配记录引用全部改挂到保留作品。
/// 幂等：无重复组时不改动；执行前在线备份，所有改动在单个事务内完成。
/// </summary>
public sealed class DuplicateWorkMergeService
{
    private static readonly Regex NonWord = new(@"[^\p{L}\p{N}]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly Db _db;
    private readonly ILogger<DuplicateWorkMergeService> _log;

    public DuplicateWorkMergeService(Db db, ILogger<DuplicateWorkMergeService> log)
    {
        _db = db;
        _log = log;
    }

    private static string Normalize(string title)
        => string.IsNullOrWhiteSpace(title) ? "" : NonWord.Replace(title, "").ToLowerInvariant();

    /// <summary>只读预览：返回将要合并的组数与将删除的重复作品数，不改动任何数据。</summary>
    public async Task<object> PreviewAsync()
    {
        var groups = await LoadGroupsAsync();
        return new
        {
            groups = groups.Count,
            worksToRemove = groups.Sum(g => g.Count - 1)
        };
    }

    public async Task<object> MergeAsync()
    {
        var groups = await LoadGroupsAsync();
        if (groups.Count == 0) return new { merged = 0, removed = 0, backup = "" };

        var backupPath = Path.Combine(AppPaths.BackupsDir, $"medialib-merge-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        await _db.BackupAsync(backupPath);

        var removed = 0;
        await using var c = _db.Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        try
        {
            foreach (var g in groups)
            {
                var target = g.OrderBy(w => w.Id).First();
                var sources = g.Where(w => w.Id != target.Id).OrderBy(w => w.Id).ToList();

                // 字段补全：目标为空且不受 protected_fields 保护时，取组内首个非空值补上。
                var members = new List<WorkInfo> { target };
                members.AddRange(sources);
                object? FirstNonEmpty(Func<WorkInfo, object?> select)
                {
                    foreach (var m in members)
                    {
                        var v = select(m);
                        if (!IsEmpty(v)) return v;
                    }
                    return null;
                }

                var protectedFields = ParseProtected(target.Protected);
                var sets = new List<string>();
                var values = new List<object>();
                void Fill(string col, Func<WorkInfo, object?> select)
                {
                    if (protectedFields.Contains(col)) return;
                    if (!IsEmpty(select(target))) return;
                    var v = FirstNonEmpty(select);
                    if (v == null) return;
                    sets.Add(col + "=$p" + values.Count);
                    values.Add(v);
                }
                Fill("original_title", w => w.OriginalTitle);
                Fill("overview", w => w.Overview);
                Fill("release_date", w => w.ReleaseDate);
                Fill("aliases", w => w.Aliases);
                Fill("year", w => w.Year);
                Fill("episode_count", w => w.EpisodeCount);
                Fill("season_count", w => w.SeasonCount);
                if (sets.Count > 0)
                {
                    values.Add(target.Id);
                    await _db.ExecuteCoreAsync(c, tx,
                        $"UPDATE works SET {string.Join(",", sets)} WHERE id=$p{values.Count - 1}", values.ToArray());
                }

                foreach (var s in sources)
                {
                    // 匹配记录：改挂到保留作品（唯一键不含 work_id，安全）。
                    await _db.ExecuteCoreAsync(c, tx,
                        "UPDATE match_records SET work_id=$p0 WHERE work_id=$p1", target.Id, s.Id);

                    // 分集：保留作品已有同 季/集 的丢弃，其余改挂，避免撞 UNIQUE(work_id,season_no,episode_no)。
                    var eps = await _db.QueryCoreAsync(c, tx,
                        "SELECT id,season_no,episode_no FROM episodes WHERE work_id=$p0", s.Id);
                    foreach (var ep in eps)
                    {
                        var dup = await _db.ScalarCoreAsync(c, tx,
                            "SELECT 1 FROM episodes WHERE work_id=$p0 AND season_no IS $p1 AND episode_no IS $p2 LIMIT 1",
                            target.Id, ep["season_no"] ?? DBNull.Value, ep["episode_no"] ?? DBNull.Value);
                        if (dup != null)
                            await _db.ExecuteCoreAsync(c, tx, "DELETE FROM episodes WHERE id=$p0", ep["id"]);
                        else
                            await _db.ExecuteCoreAsync(c, tx, "UPDATE episodes SET work_id=$p0 WHERE id=$p1", target.Id, ep["id"]);
                    }

                    // 角色：同 演员+角色 的丢弃，其余改挂，避免撞 ux_roles_work_person_role。
                    var roles = await _db.QueryCoreAsync(c, tx,
                        "SELECT id,person_id,role_name FROM roles WHERE work_id=$p0", s.Id);
                    foreach (var role in roles)
                    {
                        var dup = await _db.ScalarCoreAsync(c, tx,
                            "SELECT 1 FROM roles WHERE work_id=$p0 AND person_id=$p1 AND role_name IS $p2 LIMIT 1",
                            target.Id, role["person_id"], role["role_name"] ?? DBNull.Value);
                        if (dup != null)
                            await _db.ExecuteCoreAsync(c, tx, "DELETE FROM roles WHERE id=$p0", role["id"]);
                        else
                            await _db.ExecuteCoreAsync(c, tx, "UPDATE roles SET work_id=$p0 WHERE id=$p1", target.Id, role["id"]);
                    }

                    // 封面：保留作品已有图则丢弃从作品图，否则整行改挂（work_id 为主键）。
                    var hasPoster = await _db.ScalarCoreAsync(c, tx,
                        "SELECT 1 FROM work_posters WHERE work_id=$p0 LIMIT 1", target.Id);
                    if (hasPoster != null)
                        await _db.ExecuteCoreAsync(c, tx, "DELETE FROM work_posters WHERE work_id=$p0", s.Id);
                    else
                        await _db.ExecuteCoreAsync(c, tx, "UPDATE work_posters SET work_id=$p0 WHERE work_id=$p1", target.Id, s.Id);

                    await _db.ExecuteCoreAsync(c, tx, "DELETE FROM works WHERE id=$p0", s.Id);
                    removed++;
                }
            }
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }

        // 作品合并后标题/简介可能变化，全量重建 FTS 保证检索命中片段与新作品一致。
        await new CatalogService(_db).RefreshFtsAsync(Array.Empty<long>(), true);
        _log.LogInformation("启动合并重复作品：{Groups} 组、删除 {Removed} 条；备份 {Backup}", groups.Count, removed, backupPath);
        return new { merged = groups.Count, removed, backup = backupPath };
    }

    private async Task<List<List<WorkInfo>>> LoadGroupsAsync()
    {
        var rows = await _db.QueryAsync(@"SELECT id,title,original_title,overview,release_date,aliases,type,year,
              episode_count,season_count,protected_fields
            FROM works w
            WHERE EXISTS (SELECT 1 FROM match_records m WHERE m.work_id=w.id AND m.state='Selected')
            ORDER BY id");
        var byKey = new Dictionary<string, List<WorkInfo>>();
        foreach (var r in rows)
        {
            var info = new WorkInfo
            {
                Id = Convert.ToInt64(r["id"]),
                Title = r["title"] as string ?? "",
                OriginalTitle = r["original_title"],
                Overview = r["overview"],
                ReleaseDate = r["release_date"],
                Aliases = r["aliases"],
                Type = r["type"] as string ?? "",
                Year = r["year"],
                EpisodeCount = r["episode_count"],
                SeasonCount = r["season_count"],
                Protected = r["protected_fields"] as string
            };
            var year = IsEmpty(info.Year) ? -1 : Convert.ToInt64(info.Year);
            var key = Normalize(info.Title) + "\u0000" + info.Type.ToLowerInvariant() + "\u0000" + year;
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<WorkInfo>();
            list.Add(info);
        }
        return byKey.Values.Where(v => v.Count > 1).ToList();
    }

    private static bool IsEmpty(object? v)
        => v == null || v is DBNull || (v is string s && string.IsNullOrWhiteSpace(s));

    private static HashSet<string> ParseProtected(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var arr = JsonSerializer.Deserialize<string[]>(json);
            return arr == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(arr, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class WorkInfo
    {
        public long Id;
        public string Title = "", Type = "";
        public object? OriginalTitle, Overview, ReleaseDate, Aliases, Year, EpisodeCount, SeasonCount;
        public string? Protected;
    }
}
