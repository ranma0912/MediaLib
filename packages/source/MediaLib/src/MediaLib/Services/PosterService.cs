using MediaLib.Data;

namespace MediaLib.Services;

/// <summary>已确认作品封面：按 work_id 下载 w185 小图并以 BLOB 入库，同作品仅一份；失败 best-effort 不影响确认主流程。</summary>
public sealed class PosterService
{
    private readonly Db _db;
    private readonly IHttpClientFactory _factory;

    public PosterService(Db db, IHttpClientFactory factory)
    { _db = db; _factory = factory; }

    /// <summary>确认作品后调用：已有封面则跳过；否则下载并入库。全程吞掉异常，绝不阻断确认。</summary>
    public async Task EnsureAsync(long workId, string source, string posterUrl)
    {
        if (workId <= 0 || string.IsNullOrWhiteSpace(posterUrl)) return;
        try
        {
            var exists = await _db.ScalarAsync("SELECT 1 FROM work_posters WHERE work_id=$p0", workId);
            if (exists != null) return;

            var url = ToW185(posterUrl);
            var client = source == "TMDB" ? _factory.CreateClient("tmdb") : _factory.CreateClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) return;
            var contentType = res.Content.Headers.ContentType?.MediaType;
            if (contentType == null || !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                contentType = "image/jpeg";
            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            if (bytes.Length == 0 || bytes.Length > 2 * 1024 * 1024) return;

            await _db.ExecuteAsync(@"INSERT INTO work_posters(work_id,content_type,image,source_url,fetched_at)
                VALUES($p0,$p1,$p2,$p3,$p4) ON CONFLICT(work_id) DO NOTHING",
                workId, contentType, bytes, url, Db.NowText());
        }
        catch { /* 网络/图床失败：保留占位，确认流程不中断 */ }
    }

    /// <summary>检索列表用：这些作品是否已有入库封面（一次查询批量判定）。</summary>
    public async Task<HashSet<long>> ExistingIdsAsync(IEnumerable<long> workIds)
    {
        var ids = workIds.Where(x => x > 0).Distinct().ToList();
        var result = new HashSet<long>();
        if (ids.Count == 0) return result;
        foreach (var r in await _db.QueryAsync(
            "SELECT work_id FROM work_posters WHERE work_id IN (" + string.Join(',', ids.Select((_, i) => "$p" + i)) + ")",
            ids.Cast<object>().ToArray()))
            result.Add(Convert.ToInt64(r["work_id"]));
        return result;
    }

    public async Task<(byte[] bytes, string contentType)?> ReadAsync(long workId)
    {
        var row = await _db.FirstAsync("SELECT content_type,image FROM work_posters WHERE work_id=$p0", workId);
        if (row == null || row["image"] == null) return null;
        return ((byte[])row["image"], row["content_type"] as string ?? "image/jpeg");
    }

    /// <summary>TMDB 展示图是 w92，入库统一升至 w185；AniDB 原图不改写。仅替换路径段，域名仍受下载端白名单约束。</summary>
    private static string ToW185(string url)
    {
        if (!url.Contains("/t/p/w92/", StringComparison.OrdinalIgnoreCase)) return url;
        return url.Replace("/t/p/w92/", "/t/p/w185/");
    }
}
