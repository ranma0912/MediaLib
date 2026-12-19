using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-03：TMDB v3 检索、详情与剧集，Bearer 优先，缓存与退避。</summary>
public sealed class TmdbClient
{
    // 进程级全局节流：TMDB 限制约 40 req/s（按 IP），本客户端保守默认 10 req/s，
    // 由统一静态门控制约所有检索/详情请求，避免批量检索瞬时并发触发 429。
    private static readonly SemaphoreSlim RateGate = new(1, 1);
    private static DateTime _lastRequestUtc = DateTime.MinValue;

    private readonly HttpClient _http;
    private readonly ConfigService _cfg;
    private readonly Db _db;

    public TmdbClient(IHttpClientFactory factory, ConfigService cfg, Db db)
    {
        // 具名客户端在 Program.cs 注册，按 tmdb.proxyUrl 走 HTTP/SOCKS5 代理；
        // 注意：HttpClient 一旦发出首个请求，Timeout 与 DefaultRequestHeaders 均不可再改。
        // 凭据与单次超时都在每次请求时从最新配置快照读取，配置热重载不触碰本实例属性。
        _http = factory.CreateClient("tmdb");
        _cfg = cfg; _db = db;
    }

    public bool Configured => !string.IsNullOrEmpty(_cfg.Current.TmdbToken) || !string.IsNullOrEmpty(_cfg.Current.TmdbKey);

    /// <summary>按配置的每秒请求数节流；间隔下限随 rps 计算，留足余量避免 429。</summary>
    private async Task ThrottleAsync(CancellationToken ct)
    {
        var rps = Math.Clamp(_cfg.Current.Int("tmdb.maxRequestsPerSecond", 10), 1, 40);
        var interval = TimeSpan.FromMilliseconds(1000.0 / rps);
        await RateGate.WaitAsync(ct);
        try
        {
            var wait = interval - (DateTime.UtcNow - _lastRequestUtc);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastRequestUtc = DateTime.UtcNow;
        }
        finally { RateGate.Release(); }
    }

    private string AuthQuery(string url)
    {
        var token = _cfg.Current.TmdbToken;
        var key = _cfg.Current.TmdbKey;
        return string.IsNullOrEmpty(key) || !string.IsNullOrEmpty(token) ? url : url + (url.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key);
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        if (!Configured) throw new AppException("E-AUTH", "尚未配置 TMDB 凭据", 422);
        var retries = Math.Clamp(_cfg.Current.Int("tmdb.retryMax", 2), 0, 5);
        for (var i = 0; i <= retries; i++)
        {
            try
            {
                await ThrottleAsync(ct);
                using var req = new HttpRequestMessage(HttpMethod.Get, AuthQuery(url));
                var token = _cfg.Current.TmdbToken;
                if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                // 下限 8000ms：代理握手 + TMDB 响应常需 1~3s，过短会误判超时导致大面积失败。
                var timeoutMs = Math.Max(8000, _cfg.Current.Int("tmdb.timeoutMs", 12000));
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

    /// <summary>检索候选。hasEpisode=true（文件名带剧集数）只查剧集/电视；否则电影与电视都查。</summary>
    public async Task<List<CandidateRecord>> SearchAsync(string title, int? year, bool hasEpisode, CancellationToken ct)
    {
        if (!Configured) return new();
        var lang = _cfg.Current.Language;
        var kinds = hasEpisode ? new[] { "tv" } : new[] { "movie", "tv" };
        var list = new List<CandidateRecord>();
        foreach (var kind in kinds)
        {
            ct.ThrowIfCancellationRequested();
            var key = $"tmdb:{kind}:{title.ToLowerInvariant()}:{year}";
            using var doc = await CachedAsync(key, () => GetAsync($"search/{kind}?query={Uri.EscapeDataString(title)}&language={Uri.EscapeDataString(lang)}&include_adult=false{(year.HasValue ? $"&year={year}" : "")}", ct));
            if (!doc.RootElement.TryGetProperty("results", out var results)) continue;
            var nameField = kind == "tv" ? "name" : "title";
            var dateField = kind == "tv" ? "first_air_date" : "release_date";
            foreach (var item in results.EnumerateArray().Take(8))
            {
                var id = item.GetProperty("id").GetInt32();
                var name = GetStr(item, nameField) ?? "";
                var score = 55.0 + (title.Equals(name, StringComparison.OrdinalIgnoreCase) ? 35 : Similarity(title, name) * 35);
                var date = GetStr(item, dateField);
                if (year.HasValue && GetYear(date) is var y && y.HasValue && Math.Abs(y.Value - year.Value) <= 1) score += 8;
                // external_id 带类型前缀，避免 movie/123 与 tv/123 在唯一键与缓存上串号
                list.Add(new CandidateRecord("TMDB", $"{kind}:{id}", name,
                    GetStr(item, "original_title") ?? GetStr(item, "original_name"),
                    GetStr(item, "overview"), GetYear(date),
                    null, null, new(), new(), Math.Min(99, score), item.GetRawText(), date,
                    PosterUrl(GetStr(item, "poster_path"))));
            }
        }
        return list.OrderByDescending(x => x.Confidence).ToList();
    }

    /// <summary>从带类型前缀的 external_id 解析 (媒体类型, 真实 TMDB id)；兼容历史纯数字 id。</summary>
    private static (string Kind, string Id) ParseExternalId(string externalId, string fallbackType)
    {
        if (!string.IsNullOrEmpty(externalId))
        {
            var idx = externalId.IndexOf(':');
            if (idx > 0)
            {
                var prefix = externalId[..idx];
                if (prefix is "tv" or "movie") return (prefix, externalId[(idx + 1)..]);
            }
        }
        var kind = fallbackType == "anime" || fallbackType == "tv" ? "tv" : "movie";
        return (kind, externalId ?? "");
    }

    public async Task<CandidateRecord> DetailsAsync(string externalId, string type, CancellationToken ct)
    {
        var (searchType, id) = ParseExternalId(externalId, type);
        using var doc = await CachedAsync($"tmdb:detail:{searchType}:{id}",
            () => GetAsync($"{searchType}/{id}?language={Uri.EscapeDataString(_cfg.Current.Language)}&append_to_response=credits", ct));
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
                using var ed = await CachedAsync($"tmdb:season:{id}:{no}", () => GetAsync($"tv/{id}/season/{no}?language={Uri.EscapeDataString(_cfg.Current.Language)}", ct));
                if (ed.RootElement.TryGetProperty("episodes", out var eps))
                    foreach (var e in eps.EnumerateArray())
                        episodes.Add(new EpisodeRecord(no, e.TryGetProperty("episode_number", out var en) ? en.GetDouble() : (double?)null,
                            GetStr(e, "name"), GetStr(e, "overview"), e.TryGetProperty("id", out var eid) ? eid.GetInt32().ToString() : ""));
            }
        return new CandidateRecord("TMDB", externalId,
            GetStr(root, searchType == "tv" ? "name" : "title") ?? "", GetStr(root, "original_title") ?? GetStr(root, "original_name"),
            GetStr(root, "overview"), GetYear(GetStr(root, searchType == "tv" ? "first_air_date" : "release_date")),
            root.TryGetProperty("number_of_episodes", out var nec) ? nec.GetInt32() : (int?)null,
            root.TryGetProperty("number_of_seasons", out var nse) ? nse.GetInt32() : (int?)null,
            episodes, cast, 95, root.GetRawText(),
            GetStr(root, searchType == "tv" ? "first_air_date" : "release_date"),
            PosterUrl(GetStr(root, "poster_path")),
            ExtractRegion(root), ExtractGenre(root, _cfg.Current.GenrePriority));
    }

    /// <summary>从详情 payload 取原产国（ISO 3166-1 alpha-2），取首个非空值；无则空串。</summary>
    public static string ExtractRegion(JsonElement root)
    {
        if (!root.TryGetProperty("origin_country", out var oc) || oc.ValueKind != JsonValueKind.Array) return "";
        foreach (var el in oc.EnumerateArray())
        {
            var code = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            if (!string.IsNullOrWhiteSpace(code)) return code.Trim().ToUpperInvariant();
        }
        return "";
    }

    /// <summary>
    /// 从详情 payload 取主类型名：按配置 genrePriority（genre id 列表）优先命中，
    /// 未配置或未命中则退回 TMDB 返回顺序的首项。仅取名称，不参与匹配判定。
    /// </summary>
    public static string ExtractGenre(JsonElement root, IEnumerable<string> priority)
    {
        if (!root.TryGetProperty("genres", out var gs) || gs.ValueKind != JsonValueKind.Array) return "";
        var entries = new List<(string Id, string Name)>();
        foreach (var g in gs.EnumerateArray())
        {
            var id = g.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
            var name = GetStr(g, "name");
            if (!string.IsNullOrWhiteSpace(name)) entries.Add((id, name));
        }
        if (entries.Count == 0) return "";
        foreach (var wanted in priority)
        {
            var hit = entries.FirstOrDefault(e => string.Equals(e.Id, wanted, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(hit.Name)) return hit.Name;
        }
        return entries[0].Name;
    }

    public static string GetStr(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    /// <summary>TMDB 海报小图（w92）；无海报路径时返回 null，前端不显示占位。</summary>
    private static string PosterUrl(string path) => !string.IsNullOrEmpty(path) && path.StartsWith('/')
        ? "https://image.tmdb.org/t/p/w92" + path : null;
    private static int? GetYear(string date) => DateTime.TryParse(date, out var d) ? d.Year : null;
    private static double Similarity(string a, string b)
    {
        var x = a.ToLowerInvariant().Replace(" ", ""); var y = b.ToLowerInvariant().Replace(" ", "");
        if (x == y) return 1.0;
        var common = x.Intersect(y).Count();
        return Math.Min(0.95, (double)common / Math.Max(x.Length, y.Length));
    }
}
