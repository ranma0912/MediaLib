using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-06：作品档案入库与 FTS5 聚合刷写（应用层 bigram，写入/查询同策略）。</summary>
public sealed class CatalogService
{
    private readonly Db _db;
    public CatalogService(Db db) { _db = db; }

    public async Task<long> UpsertAsync(CandidateRecord rec, long mediaFileId, bool protectedFields = false)
    {
        await using var c = _db.Open();
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        var id = await UpsertCoreAsync(c, tx, rec, mediaFileId, protectedFields);
        await tx.CommitAsync();
        await RefreshFtsAsync(new[] { mediaFileId });
        return id;
    }

    private async Task<long> UpsertCoreAsync(SqliteConnection c, SqliteTransaction tx, CandidateRecord rec, long mediaFileId, bool protectedFields)
    {
        var now = Db.NowText();
        var aliases = JsonSerializer.Serialize(new[] { rec.OriginalTitle }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray());
        var existing = await _db.FirstCoreAsync(c, tx, "SELECT id,protected_fields FROM works WHERE source=$p0 AND external_id=$p1", rec.Source, rec.ExternalId);
        long workId;
        var workType = DetermineWorkType(rec);
        var category = DetermineCategory(workType);
        if (existing != null)
        {
            workId = Convert.ToInt64(existing["id"]);
            if (!string.IsNullOrWhiteSpace(rec.ReleaseDate))
                await _db.ExecuteCoreAsync(c, tx, "UPDATE works SET release_date=$p0 WHERE id=$p1 AND (release_date IS NULL OR release_date='')",
                    NormalizeDate(rec.ReleaseDate), workId);
            // 存量作品回填目录层级要素：仅补空值，不覆盖人工编辑
            await _db.ExecuteCoreAsync(c, tx, @"UPDATE works SET
                region=CASE WHEN COALESCE(region,'')='' THEN $p0 ELSE region END,
                genre=CASE WHEN COALESCE(genre,'')='' THEN $p1 ELSE genre END,
                category=CASE WHEN COALESCE(category,'')='' THEN $p2 ELSE category END
                WHERE id=$p3", rec.Region ?? "", rec.Genre ?? "", category, workId);
        }
        else
        {
            workId = Convert.ToInt64(await _db.ScalarCoreAsync(c, tx, @"INSERT INTO works(title,original_title,aliases,type,year,release_date,overview,episode_count,season_count,source,external_id,fetched_at,protected_fields,region,genre,category)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13,$p14,$p15) RETURNING id",
              rec.Title, rec.OriginalTitle, aliases, workType,
              rec.Year, NormalizeDate(rec.ReleaseDate), rec.Overview, rec.EpisodeCount, rec.SeasonCount, rec.Source, rec.ExternalId, now, protectedFields ? "[\"title\",\"overview\"]" : null,
              rec.Region ?? "", rec.Genre ?? "", category));
        }
        foreach (var ep in rec.Episodes.Take(500))
        {
            await _db.ExecuteCoreAsync(c, tx, @"INSERT INTO episodes(work_id,season_no,episode_no,title,overview,external_id)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5) ON CONFLICT(work_id,season_no,episode_no) DO UPDATE SET title=COALESCE(excluded.title,episodes.title),overview=COALESCE(excluded.overview,episodes.overview)",
              workId, ep.Season, ep.Episode, ep.Title, ep.Overview, ep.ExternalId);
        }
        foreach (var p in rec.Cast.Take(50))
        {
            await _db.ExecuteCoreAsync(c, tx, "INSERT INTO persons(name,external_id) VALUES($p0,$p1) ON CONFLICT DO NOTHING", p.Name, p.ExternalId);
            var pid = await _db.ScalarCoreAsync(c, tx, "SELECT id FROM persons WHERE name=$p0 ORDER BY id LIMIT 1", p.Name);
            // 同一作品重复确认时不再累积相同的演员/角色记录（角色不同则各自保留）
            await _db.ExecuteCoreAsync(c, tx, @"INSERT INTO roles(role_name,person_id,work_id)
              SELECT $p0,$p1,$p2 WHERE NOT EXISTS (
                SELECT 1 FROM roles WHERE work_id=$p2 AND person_id=$p1 AND role_name=$p0)",
              p.Character ?? "", Convert.ToInt64(pid), workId);
        }
        await _db.ExecuteCoreAsync(c, tx, "UPDATE media_files SET match_state='Confirmed',updated_at=$p0 WHERE id=$p1", now, mediaFileId);
        return workId;
    }

    /// <summary>大类别派生：movie→电影，其余（tv/anime）→剧集。媒体库仅覆盖影视，不接入音乐类别。</summary>
    private static string DetermineCategory(string workType) => workType == "movie" ? "电影" : "剧集";

    /// <summary>作品类型优先取候选的媒体类别前缀（movie:/tv:），兼容历史数据的启发式回退。</summary>
    private static string DetermineWorkType(CandidateRecord rec)
    {
        if (rec.Source == "AniDB") return "anime";
        var eid = rec.ExternalId ?? "";
        var colon = eid.IndexOf(':');
        if (colon > 0)
        {
            var prefix = eid[..colon];
            if (prefix == "movie") return "movie";
            if (prefix == "tv") return "tv";
        }
        return rec.SeasonCount > 1 || rec.Episodes.Count > 1 ? "tv" : "movie";
    }

    public static List<string> Tokenize(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var cjk = new StringBuilder();
        var latin = new StringBuilder();
        void FlushCjk()
        {
            var s = cjk.ToString();
            if (s.Length == 1) result.Add(s);
            else for (var i = 0; i < s.Length - 1; i++) result.Add(s.Substring(i, 2));
            cjk.Clear();
        }
        void FlushLatin()
        {
            if (latin.Length > 0) result.Add(latin.ToString().ToLowerInvariant());
            latin.Clear();
        }
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) && ch > 0x2E80) { FlushLatin(); cjk.Append(ch); }
            else if (char.IsLetterOrDigit(ch)) { FlushCjk(); latin.Append(ch); }
            else { FlushCjk(); FlushLatin(); }
        }
        FlushCjk(); FlushLatin();
        return result.Distinct().Take(200).ToList();
    }

    // 所有分词必须同时命中（AND），避免仅匹配到局部 bigram / 文件名 / 路径片段的无关结果混入。
    public static string QueryTokens(string q) => string.Join(" AND ", Tokenize(q).Select(t => "\"" + t.Replace("\"", "\"\"") + "\""));

    public async Task RefreshFtsAsync(IEnumerable<long> mediaIds, bool rebuildAll = false)
    {
        var ids = rebuildAll
            ? (await _db.QueryAsync("SELECT id FROM media_files")).Select(r => Convert.ToInt64(r["id"])).ToList()
            : mediaIds.Distinct().ToList();
        foreach (var id in ids)
        {
            var file = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", id);
            if (file == null) continue;
            var name = Path.GetFileName((string)file["path"]);
            var row = await _db.FirstAsync(@"SELECT w.title,w.overview,w.aliases,
                (SELECT group_concat(e.title,' ') FROM episodes e WHERE e.work_id=w.id) ep_titles,
                (SELECT group_concat(name,' ') FROM (
                   SELECT p.name AS name FROM roles r JOIN persons p ON p.id=r.person_id
                   WHERE r.work_id=w.id AND TRIM(p.name)<>''
                   GROUP BY p.name ORDER BY MIN(r.id)) ) cast_names
                FROM match_records m JOIN works w ON w.id=m.work_id
                WHERE m.media_file_id=$p0 AND m.state='Selected' LIMIT 1", id);
            var title = row?["title"] as string ?? name;
            var overview = row?["overview"] as string ?? "";
            var aliases = row?["aliases"] as string ?? "";
            var epTitles = row?["ep_titles"] as string ?? "";
            var cast = row?["cast_names"] as string ?? "";
            await _db.ExecuteAsync("DELETE FROM fts_media WHERE rowid=$p0", id);
            await _db.ExecuteAsync(@"INSERT INTO fts_media(rowid,media_id,title,overview,episode_title,role_name,person_name,file_name,path)
              VALUES($p0,$p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
              id, string.Join(" ", Tokenize(title + " " + aliases)), string.Join(" ", Tokenize(overview)),
              string.Join(" ", Tokenize(epTitles)), string.Join(" ", Tokenize(cast)),
              string.Join(" ", Tokenize(cast)), string.Join(" ", Tokenize(name)), string.Join(" ", Tokenize((string)file["path"])));
        }
    }

    /// <summary>兼容历史数据：从候选记录的原始响应中提取发行日期，回填到作品档案。</summary>
    public async Task<int> BackfillReleaseDatesAsync()
    {
        var rows = await _db.QueryAsync(@"SELECT w.id, m.payload FROM works w
          JOIN match_records m ON m.work_id=w.id
          WHERE w.release_date IS NULL OR w.release_date=''
          ORDER BY w.id, m.id DESC");
        var updated = new HashSet<long>();
        foreach (var r in rows)
        {
            var workId = Convert.ToInt64(r["id"]);
            if (updated.Contains(workId)) continue;
            var date = ExtractDate(r["payload"] as string);
            if (date == null) continue;
            await _db.ExecuteAsync("UPDATE works SET release_date=$p0 WHERE id=$p1 AND (release_date IS NULL OR release_date='')", date, workId);
            updated.Add(workId);
        }
        return updated.Count;
    }

    private static string ExtractDate(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var direct = ReadDate(root, "ReleaseDate") ?? ReadDate(root, "releaseDate")
                      ?? ReadDate(root, "release_date") ?? ReadDate(root, "first_air_date");
            if (direct != null) return direct;
            // match_records.payload 是 CandidateRecord 序列化结果，原始 TMDB 响应在 Payload 字段里
            if (root.TryGetProperty("Payload", out var nested) && nested.ValueKind == JsonValueKind.String)
                return ExtractDate(nested.GetString());
            if (root.TryGetProperty("payload", out var nested2) && nested2.ValueKind == JsonValueKind.String)
                return ExtractDate(nested2.GetString());
        }
        catch { }
        return null;
    }

    private static string ReadDate(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? NormalizeDate(v.GetString()) : null;

    private static string NormalizeDate(string date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        var s = date.Trim();
        if (Regex.IsMatch(s, @"^\d{4}-\d{2}-\d{2}")) return s[..10];
        if (DateTime.TryParse(s, out var d)) return d.ToString("yyyy-MM-dd");
        return s;
    }

    public async Task<object> RepairAsync()
    {
        var mediaCount = await _db.CountAsync("SELECT COUNT(*) FROM media_files");
        var ftsCount = await _db.CountAsync("SELECT COUNT(*) FROM fts_media");
        await RefreshFtsAsync(Array.Empty<long>(), true);
        var after = await _db.CountAsync("SELECT COUNT(*) FROM fts_media");
        return new { beforeMedia = mediaCount, beforeFts = ftsCount, afterFts = after, repaired = Math.Abs(after - ftsCount) };
    }
}
