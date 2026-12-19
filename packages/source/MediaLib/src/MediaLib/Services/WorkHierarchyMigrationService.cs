using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;

namespace MediaLib.Services;

/// <summary>
/// 启动迁移：为存量 works 回填 region / genre / category 三个目录层级要素（仅补空值）。
/// 数据来源是已确认匹配记录的 payload（TMDB 详情原始 JSON），不触发任何外部 API 请求；
/// 幂等：三列均有值或无可解析 payload 时不改动。失败按作品隔离，不影响启动。
/// </summary>
public sealed class WorkHierarchyMigrationService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly ILogger<WorkHierarchyMigrationService> _log;

    public WorkHierarchyMigrationService(Db db, ConfigService cfg, ILogger<WorkHierarchyMigrationService> log)
    { _db = db; _cfg = cfg; _log = log; }

    public async Task<object> MigrateAsync()
    {
        var rows = await _db.QueryAsync(@"SELECT w.id, w.type,
            COALESCE(w.region,'') region, COALESCE(w.genre,'') genre, COALESCE(w.category,'') category,
            (SELECT m.payload FROM match_records m WHERE m.work_id=w.id AND m.state='Selected' AND COALESCE(m.payload,'')<>'' LIMIT 1) payload
            FROM works w WHERE COALESCE(w.region,'')='' OR COALESCE(w.genre,'')='' OR COALESCE(w.category,'')=''");
        var priority = _cfg.Current.GenrePriority;
        var filled = 0;
        foreach (var r in rows)
        {
            try
            {
                var region = (string)r["region"];
                var genre = (string)r["genre"];
                var category = (string)r["category"];
                var payload = r["payload"] as string ?? "";
                var type = (string)r["type"];
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    if (string.IsNullOrEmpty(region)) region = TmdbClient.ExtractRegion(root);
                    if (string.IsNullOrEmpty(genre)) genre = TmdbClient.ExtractGenre(root, priority);
                }
                if (string.IsNullOrEmpty(category)) category = type == "movie" ? "电影" : "剧集";
                if (string.IsNullOrEmpty(region) && string.IsNullOrEmpty(genre) && string.IsNullOrEmpty(category)) continue;
                await _db.ExecuteAsync(@"UPDATE works SET region=$p0,genre=$p1,category=$p2 WHERE id=$p3",
                    region, genre, category, r["id"]);
                filled++;
            }
            catch (JsonException) { /* 非 TMDB JSON（如 AniDB 载荷）跳过，不影响其他作品 */ }
            catch (Exception ex) { _log.LogWarning("作品 {Id} 目录层级回填失败：{Error}", r["id"], ex.Message); }
        }
        if (filled > 0) _log.LogInformation("作品目录层级回填完成：{Count} 条", filled);
        return new { filled };
    }
}
