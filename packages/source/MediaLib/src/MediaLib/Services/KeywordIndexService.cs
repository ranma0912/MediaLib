using System.Text;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;

namespace MediaLib.Services;

/// <summary>
/// 检索关键词↔作品对照缓存：任何形式确认入库时记录「实际用于检索的关键词」与文件、作品要素，
/// 后续遇到相同关键词或文件名时先查此表，命中即可把历史作品置顶（仍继续查外部 API）。
/// 唯一粒度为（关键词 + 文件名 + 作品）：同一组只保留一条最新记录，不同关键词/文件名各记一条。
/// 退出机制沿用来源缓存：按 match.cacheTtlDays 计算 expires_at，查询跳过过期行，后台定期清理。
/// 始终启用，无独立开关；作品删除时记录随 work_id 级联删除。
/// </summary>
public sealed class KeywordIndexService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;

    public KeywordIndexService(Db db, ConfigService cfg) { _db = db; _cfg = cfg; }

    /// <summary>归一化关键词：小写、去掉空白与标点，仅保留字母/数字/中日韩字符，便于稳定等值命中。</summary>
    public static string Norm(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return "";
        var sb = new StringBuilder(keyword.Length);
        foreach (var ch in keyword)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private string ExpiryText()
    {
        var days = Math.Clamp(_cfg.Current.CacheTtlDays, 1, 180);
        return DateTime.UtcNow.AddDays(days).ToString("o");
    }

    /// <summary>
    /// 记录一条对照：关键词 + 文件名 + 作品要素。同一（关键词 + 文件名 + 作品）只保留最新一条。
    /// idSource 为作品 ID 的来源（如 TMDB / AniDB / manual）；关键词为空但文件名非空时也可按文件名记录。
    /// 关键词与文件名均为空、或作品要素缺失时静默跳过，不影响主入库流程。
    /// </summary>
    public async Task RecordAsync(string keyword, long fileId, long workId, string idSource = "")
    {
        var nk = Norm(keyword);
        if (workId <= 0) return;
        var work = await _db.FirstAsync("SELECT title,type,source,external_id FROM works WHERE id=$p0", workId);
        if (work == null) return;
        var file = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId);
        var path = file?["path"] as string ?? "";
        var pathNorm = string.IsNullOrWhiteSpace(path) ? "" : PathUtil.NormKey(path);
        if (nk.Length == 0 && pathNorm.Length == 0) return;
        var now = Db.NowText();
        await _db.ExecuteAsync(@"INSERT INTO match_keyword_index
            (keyword,keyword_norm,file_path,file_path_norm,work_id,work_type,work_source,work_id_source,work_external_id,work_title,confirmed_at,expires_at)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11)
            ON CONFLICT(keyword_norm,file_path_norm,work_id) DO UPDATE SET
            keyword=excluded.keyword,file_path=excluded.file_path,file_path_norm=excluded.file_path_norm,
            work_type=excluded.work_type,work_source=excluded.work_source,work_id_source=excluded.work_id_source,
            work_external_id=excluded.work_external_id,work_title=excluded.work_title,
            confirmed_at=excluded.confirmed_at,expires_at=excluded.expires_at",
            (keyword ?? "").Trim(), nk, path, pathNorm, workId,
            work["type"] as string ?? "", work["source"] as string ?? "", (idSource ?? "").Trim(),
            work["external_id"] as string ?? "", work["title"] as string ?? "", now, ExpiryText());
    }

    /// <summary>
    /// 按关键词或文件名查历史对照，返回去重的作品要素列表（命中历史即用于置顶）。
    /// 已过期记录不参与命中，并在命中时累加 hit_count；仅返回仍存在的作品（JOIN works）。
    /// </summary>
    public async Task<List<Hit>> LookupAsync(string keyword, string filePath)
    {
        var nk = Norm(keyword);
        var npath = string.IsNullOrWhiteSpace(filePath) ? "" : PathUtil.NormKey(filePath);
        var now = DateTime.UtcNow.ToString("o");
        const string where = @"WHERE (($p0<>'' AND {0}keyword_norm=$p0) OR ($p1<>'' AND {0}file_path_norm=$p1))
            AND ({0}expires_at='' OR {0}expires_at>$p2)";
        var updateWhere = string.Format(where, "");
        var selectWhere = string.Format(where, "k.");
        await _db.ExecuteAsync("UPDATE match_keyword_index SET hit_count=hit_count+1 " + updateWhere, nk, npath, now);
        var rows = await _db.QueryAsync(@"SELECT k.id,k.work_id,k.work_type,k.work_source,k.work_id_source,k.work_external_id,
            k.work_title,k.confirmed_at,k.expires_at,k.hit_count
            FROM match_keyword_index k JOIN works w ON w.id=k.work_id " + selectWhere + " ORDER BY k.confirmed_at DESC", nk, npath, now);
        var seen = new HashSet<long>();
        var result = new List<Hit>();
        foreach (var r in rows)
        {
            var wid = Convert.ToInt64(r["work_id"]);
            if (!seen.Add(wid)) continue;
            result.Add(new Hit
            {
                Id = Convert.ToInt64(r["id"]),
                WorkId = wid,
                Type = r["work_type"] as string ?? "",
                Source = r["work_source"] as string ?? "",
                IdSource = r["work_id_source"] as string ?? "",
                ExternalId = r["work_external_id"] as string ?? "",
                Title = r["work_title"] as string ?? "",
                ConfirmedAt = r["confirmed_at"] as string ?? "",
                ExpiresAt = r["expires_at"] as string ?? ""
            });
        }
        return result;
    }

    /// <summary>维护页只读列表：按确认时间倒序，含文件名、ID 来源与过期时间。</summary>
    public async Task<List<Hit>> ListAsync(int size)
    {
        var rows = await _db.QueryAsync(@"SELECT id,work_id,keyword,file_path,work_type,work_source,work_id_source,
            work_external_id,work_title,confirmed_at,expires_at,hit_count
            FROM match_keyword_index ORDER BY confirmed_at DESC LIMIT $p0", Math.Clamp(size, 1, 100000));
        return rows.Select(r => new Hit
        {
            Id = Convert.ToInt64(r["id"]),
            WorkId = Convert.ToInt64(r["work_id"]),
            Keyword = r["keyword"] as string ?? "",
            FilePath = r["file_path"] as string ?? "",
            Type = r["work_type"] as string ?? "",
            Source = r["work_source"] as string ?? "",
            IdSource = r["work_id_source"] as string ?? "",
            ExternalId = r["work_external_id"] as string ?? "",
            Title = r["work_title"] as string ?? "",
            ConfirmedAt = r["confirmed_at"] as string ?? "",
            ExpiresAt = r["expires_at"] as string ?? "",
            HitCount = Convert.ToInt64(r["hit_count"])
        }).ToList();
    }

    /// <summary>删除单条对照记录。</summary>
    public async Task<int> DeleteAsync(long id) => await _db.ExecuteAsync("DELETE FROM match_keyword_index WHERE id=$p0", id);

    /// <summary>清理已过期记录，供维护后台定期调用。</summary>
    public async Task<int> PurgeExpiredAsync()
        => await _db.ExecuteAsync("DELETE FROM match_keyword_index WHERE expires_at<>'' AND expires_at<=$p0", DateTime.UtcNow.ToString("o"));

    /// <summary>清空全部对照缓存。</summary>
    public async Task<int> ClearAsync() => await _db.ExecuteAsync("DELETE FROM match_keyword_index");

    public sealed class Hit
    {
        public long Id { get; set; }
        public long WorkId { get; set; }
        public string Keyword { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string Type { get; set; } = "";
        public string Source { get; set; } = "";
        public string IdSource { get; set; } = "";
        public string ExternalId { get; set; } = "";
        public string Title { get; set; } = "";
        public string ConfirmedAt { get; set; } = "";
        public string ExpiresAt { get; set; } = "";
        public long HitCount { get; set; }
    }
}
