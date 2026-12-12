using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-03：TMDB v3 检索、详情与剧集，Bearer 优先，缓存与退避。</summary>
public sealed class TmdbClient
{
    private readonly HttpClient _http;
    private readonly ConfigService _cfg;
    private readonly Db _db;

    public TmdbClient(IHttpClientFactory factory, ConfigService cfg, Db db)
    {
        _http = factory.CreateClient();
        _http.BaseAddress = new Uri("https://api.themoviedb.org/3/");
        // 注意：HttpClient 一旦发出首个请求，Timeout 与 DefaultRequestHeaders 均不可再改。
        // 因此凭据与超时都在每次请求时从最新配置快照读取，配置热重载不再触碰本实例属性。
        _cfg = cfg; _db = db;
    }

    public bool Configured => !string.IsNullOrEmpty(_cfg.Current.TmdbToken) || !string.IsNullOrEmpty(_cfg.Current.TmdbKey);

    private string AuthQuery(string url)
    {
        var token = _cfg.Current.TmdbToken;
        var key = _cfg.Current.TmdbKey;
        return string.IsNullOrEmpty(key) || !string.IsNullOrEmpty(token) ? url : url + (url.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key);
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        if (!Configured) throw new AppException("E-AUTH", "尚未配置 TMDB 凭据", 422);
        var retries = Math.Min(3, _cfg.Current.Int("tmdb.retryMax", 3));
        for (var i = 0; i <= retries; i++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, AuthQuery(url));
                var token = _cfg.Current.TmdbToken;
                if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var timeoutMs = Math.Max(5000, _cfg.Current.Int("tmdb.timeoutMs", 15000));
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
                var res = await _http.SendAsync(req, timeoutCts.Token);
                var body = await res.Content.ReadAsStringAsync(ct);
                if (res.StatusCode == HttpStatusCode.Unauthorized) throw new AppException("E-AUTH", "TMDB 凭据无效（401）", 422);
                if (res.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (i == retries) throw new AppException("E-RATE", "TMDB 请求被限流（429），请稍后重试", 429, true);
                    var delay = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, i));
                    await Task.Delay(delay, ct);
                    continue;
                }
                if (!res.IsSuccessStatusCode) throw new AppException("E-NET", $"TMDB 返回 {(int)res.StatusCode}", 503, true);
                return JsonDocument.Parse(body);
            }
            catch (AppException) { throw; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception e) when (i < retries) { _ = e; await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, i)), ct); }
        }
        throw new AppException("E-NET", "TMDB 请求超时或网络不可达", 503, true);
    }

    private async Task<JsonDocument> CachedAsync(string cacheKey, Func<Task<JsonDocument>> fetch)
    {
        var row = await _db.FirstAsync("SELECT payload,expires_at FROM cache_entries WHERE cache_key=$p0", cacheKey);
        if (row != null && row["expires_at"] is string exp && DateTime.TryParse(exp, out var dt) && dt > DateTime.UtcNow)
        {
            await _db.ExecuteAsync("UPDATE cache_entries SET hit_count=hit_count+1 WHERE cache_key=$p0", cacheKey);
            return JsonDocument.Parse((string)row["payload"]);
        }
        var doc = await fetch();
        var payload = doc.RootElement.GetRawText();
        var expires = DateTime.UtcNow.AddDays(Math.Min(180, _cfg.Current.CacheTtlDays));
        await _db.ExecuteAsync(@"INSERT INTO cache_entries(cache_type,source,cache_key,payload,fetched_at,expires_at)
          VALUES('query','TMDB',$p0,$p1,$p2,$p3) ON CONFLICT(cache_key) DO UPDATE SET payload=excluded.payload,fetched_at=excluded.fetched_at,expires_at=excluded.expires_at",
          cacheKey, payload, Db.NowText(), expires.ToString("o"));
        return JsonDocument.Parse(payload);
    }

    public async Task<List<CandidateRecord>> SearchAsync(string title, int? year, string type, CancellationToken ct)
    {
        if (!Configured) return new();
        var lang = _cfg.Current.Language;
        var searchType = type == "anime" || type == "tv" ? "tv" : "movie";
        var key = $"tmdb:{searchType}:{title.ToLowerInvariant()}:{year}";
        var method = searchType == "tv" ? "tv" : "movie";
        using var doc = await CachedAsync(key, () => GetAsync($"search/{method}?query={Uri.EscapeDataString(title)}&language={Uri.EscapeDataString(lang)}&include_adult=false{(year.HasValue ? $"&year={year}" : "")}", ct));
        var list = new List<CandidateRecord>();
        if (!doc.RootElement.TryGetProperty("results", out var results)) return list;
        foreach (var item in results.EnumerateArray().Take(8))
        {
            var id = item.GetProperty("id").GetInt32();
            var name = GetStr(item, searchType == "tv" ? "name" : "title");
            var score = 55.0 + (title.Equals(name, StringComparison.OrdinalIgnoreCase) ? 35 : Similarity(title, name) * 35);
            if (year.HasValue && GetYear(GetStr(item, searchType == "tv" ? "first_air_date" : "release_date")) is var y && y.HasValue && Math.Abs(y.Value - year.Value) <= 1) score += 8;
            list.Add(new CandidateRecord("TMDB", id.ToString(), name, GetStr(item, "original_title") ?? GetStr(item, "original_name"),
                GetStr(item, "overview"), GetYear(GetStr(item, searchType == "tv" ? "first_air_date" : "release_date")),
                null, null, new(), new(), Math.Min(99, score), item.GetRawText(),
                GetStr(item, searchType == "tv" ? "first_air_date" : "release_date")));
        }
        return list.OrderByDescending(x => x.Confidence).ToList();
    }

    public async Task<CandidateRecord> DetailsAsync(string externalId, string type, CancellationToken ct)
    {
        var searchType = type == "anime" || type == "tv" ? "tv" : "movie";
        using var doc = await CachedAsync($"tmdb:detail:{searchType}:{externalId}",
            () => GetAsync($"{searchType}/{externalId}?language={Uri.EscapeDataString(_cfg.Current.Language)}&append_to_response=credits", ct));
        var root = doc.RootElement;
        var cast = new List<PersonRecord>();
        if (root.TryGetProperty("credits", out var credits) && credits.TryGetProperty("cast", out var arr))
            foreach (var c in arr.EnumerateArray().Take(20))
                cast.Add(new PersonRecord(GetStr(c, "name") ?? "", GetStr(c, "character") ?? "", c.TryGetProperty("id", out var cid) ? cid.GetInt32().ToString() : ""));
        var episodes = new List<EpisodeRecord>();
        if (searchType == "tv" && root.TryGetProperty("seasons", out var seasons))
            foreach (var s in seasons.EnumerateArray())
            {
                var no = s.TryGetProperty("season_number", out var sn) ? sn.GetInt32() : 0;
                if (no <= 0) continue;
                using var ed = await CachedAsync($"tmdb:season:{externalId}:{no}", () => GetAsync($"tv/{externalId}/season/{no}?language={Uri.EscapeDataString(_cfg.Current.Language)}", ct));
                if (ed.RootElement.TryGetProperty("episodes", out var eps))
                    foreach (var e in eps.EnumerateArray())
                        episodes.Add(new EpisodeRecord(no, e.TryGetProperty("episode_number", out var en) ? en.GetInt32() : null,
                            GetStr(e, "name"), GetStr(e, "overview"), e.TryGetProperty("id", out var eid) ? eid.GetInt32().ToString() : ""));
            }
        return new CandidateRecord("TMDB", externalId,
            GetStr(root, searchType == "tv" ? "name" : "title") ?? "", GetStr(root, "original_title") ?? GetStr(root, "original_name"),
            GetStr(root, "overview"), GetYear(GetStr(root, searchType == "tv" ? "first_air_date" : "release_date")),
            root.TryGetProperty("number_of_episodes", out var nec) ? nec.GetInt32() : (int?)null,
            root.TryGetProperty("number_of_seasons", out var nse) ? nse.GetInt32() : (int?)null,
            episodes, cast, 95, root.GetRawText(),
            GetStr(root, searchType == "tv" ? "first_air_date" : "release_date"));
    }

    public static string GetStr(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? GetYear(string date) => DateTime.TryParse(date, out var d) ? d.Year : null;
    private static double Similarity(string a, string b)
    {
        var x = a.ToLowerInvariant().Replace(" ", ""); var y = b.ToLowerInvariant().Replace(" ", "");
        if (x == y) return 1.0;
        var common = x.Intersect(y).Count();
        return Math.Min(0.95, (double)common / Math.Max(x.Length, y.Length));
    }
}
