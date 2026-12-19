using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-04：AniDB HTTP/UDP 只读客户端。全局限流（≤1 页/2 秒）、强制缓存、不解析网页 HTML。</summary>
public sealed class AnidbClient
{
    private readonly ConfigService _cfg;
    private readonly Db _db;
    private readonly HttpClient _http;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private DateTime _lastRequest = DateTime.MinValue;

    public AnidbClient(IHttpClientFactory factory, ConfigService cfg, Db db)
    {
        _cfg = cfg; _db = db;
        _http = factory.CreateClient();
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public bool Configured => !string.IsNullOrWhiteSpace(_cfg.Current.AnidbClient);

    private async Task ThrottleAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            // 合规硬下限：AniDB HTTP/UDP API 要求单客户端每 2 秒不超过 1 次请求。
            // 配置项仅允许在 1~3 间调节展示，但有效间隔不得低于 2 秒，避免误配触发封禁。
            var pages = Math.Clamp(_cfg.Current.Int("anidb.maxPagesPer2s", 1), 1, 3);
            var interval = TimeSpan.FromSeconds(Math.Max(2.0, 2.0 / pages));
            var wait = interval - (DateTime.UtcNow - _lastRequest);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastRequest = DateTime.UtcNow;
        }
        finally { Gate.Release(); }
    }

    private string ClientParams() => $"client={Uri.EscapeDataString(_cfg.Current.AnidbClient)}&clientver={Uri.EscapeDataString(_cfg.Current.AnidbClientVer)}&protover=1";

    public async Task<CandidateRecord> HttpAnimeAsync(string aid, CancellationToken ct)
    {
        if (!Configured) return null;
        var key = $"anidb:anime:{aid}";
        var cached = await _db.FirstAsync("SELECT payload,expires_at FROM cache_entries WHERE cache_key=$p0", key);
        if (cached != null && DateTime.TryParse(cached["expires_at"] as string, out var exp) && exp > DateTime.UtcNow)
            return ParseAnimeXml((string)cached["payload"]);
        await ThrottleAsync(ct);
        var url = $"http://api.anidb.net:9001/httpapi?request=anime&aid={Uri.EscapeDataString(aid)}&{ClientParams()}";
        var res = await _http.GetAsync(url, ct);
        if (res.StatusCode == HttpStatusCode.Forbidden || res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new AppException("E-RATE", "AniDB 限流或封禁，已停止重试并排队", 429, true);
        res.EnsureSuccessStatusCode();
        var xml = await res.Content.ReadAsStringAsync(ct);
        await _db.ExecuteAsync(@"INSERT INTO cache_entries(cache_type,source,cache_key,external_id,payload,fetched_at,expires_at)
          VALUES('detail','AniDB',$p0,$p1,$p2,$p3,$p4) ON CONFLICT(cache_key) DO UPDATE SET payload=excluded.payload,fetched_at=excluded.fetched_at,expires_at=excluded.expires_at",
          key, aid, xml, Db.NowText(), DateTime.UtcNow.AddDays(30).ToString("o"));
        return ParseAnimeXml(xml);
    }

    private static CandidateRecord ParseAnimeXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var anime = doc.Root;
            if (anime == null) return null;
            var titles = anime.Elements("title").ToList();
            var title = titles.FirstOrDefault(t => t.Attribute("lang")?.Value == "zh-Hans")?.Value
                        ?? titles.FirstOrDefault(t => t.Attribute("type")?.Value == "official")?.Value
                        ?? titles.FirstOrDefault()?.Value ?? "";
            var episodes = anime.Element("episodes")?.Elements("episode").Select(e =>
                new EpisodeRecord(e.Attribute("no") != null && int.TryParse(e.Attribute("no")!.Value, out var no) ? no : null,
                    null, e.Element("title")?.Value, null, e.Attribute("id")?.Value)).Take(200).ToList() ?? new();
            return new CandidateRecord("AniDB", anime.Attribute("id")?.Value ?? "", title,
                titles.FirstOrDefault()?.Value, anime.Element("description")?.Value,
                int.TryParse(anime.Element("year")?.Value, out var y) ? y : null,
                int.TryParse(anime.Element("episodecount")?.Value, out var ec) ? ec : episodes.Count,
                null, episodes, new(), 90, "{}", anime.Element("startdate")?.Value?.Trim(),
                anime.Element("picture")?.Value?.Trim());
        }
        catch { return null; }
    }

    public async Task<List<CandidateRecord>> SearchAsync(string title, CancellationToken ct)
    {
        if (!Configured) return new();
        var matches = await FindMatchesAsync(title, ct);
        var result = new List<CandidateRecord>();
        foreach (var m in matches.Take(5))
        {
            ct.ThrowIfCancellationRequested();
            var rec = await HttpAnimeAsync(m.Aid, ct);
            if (rec == null) continue;
            // 短名前缀命中的是「别名 → 官方全称」推断，不如全等命中可靠，
            // 置信度压到 80（TMDB 全等 90、模糊 55~90），避免把推断结果挤到精确结果前面。
            result.Add(m.Exact ? rec : rec with { Confidence = Math.Min(rec.Confidence, 80) });
        }
        return result;
    }

    /// <summary>标题转储（每日至多一次）做别名 → aid 离线映射。返回 aid 与是否全等命中。</summary>
    private async Task<List<TitleMatch>> FindMatchesAsync(string title, CancellationToken ct)
    {
        var dumpPath = _cfg.Current.Str("anidb.titleDumpPath");
        string content = null;
        if (!string.IsNullOrEmpty(dumpPath) && File.Exists(dumpPath))
            content = await File.ReadAllTextAsync(dumpPath, ct);
        else
        {
            var row = await _db.FirstAsync("SELECT payload,fetched_at FROM cache_entries WHERE cache_key='anidb:titles'");
            if (row != null && DateTime.TryParse(row["fetched_at"] as string, out var at) && (DateTime.UtcNow - at).TotalHours < 24)
                content = row["payload"] as string;
            else
            {
                try
                {
                    await ThrottleAsync(ct);
                    var bytes = await _http.GetByteArrayAsync("https://anidb.net/api/anime-titles.dat.gz", ct);
                    using var ms = new MemoryStream(bytes);
                    using var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionMode.Decompress);
                    using var sr = new StreamReader(gz, Encoding.UTF8);
                    content = await sr.ReadToEndAsync(ct);
                    await _db.ExecuteAsync(@"INSERT INTO cache_entries(cache_type,source,cache_key,payload,fetched_at,expires_at)
                      VALUES('titleDump','AniDB','anidb:titles',$p0,$p1,$p2) ON CONFLICT(cache_key) DO UPDATE SET payload=excluded.payload,fetched_at=excluded.fetched_at",
                      content, Db.NowText(), DateTime.UtcNow.AddDays(1).ToString("o"));
                }
                catch { content = row?["payload"] as string; }
            }
        }
        return MatchTitles(content, title);
    }

    /// <summary>单条标题匹配的辅助记录：aid、是否全等、标题类型优先级、规范化长度。</summary>
    internal sealed record TitleMatch(string Aid, bool Exact, int TypeRank, int TitleLength);

    /// <summary>标题规范化：保留字母数字（含 CJK）并统一小写，丢弃空格与标点。</summary>
    internal static string NormalizeTitle(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    /// <summary>
    /// 词边界前缀：规范化后的 original 以 needle 开头，且 needle 在原串中的结束位置
    /// 紧跟分隔符或到串尾。避免 "One" 误命中 "OnePieceFan"，但允许
    /// "Chikuwa Senki" 命中 "Chikuwa Senki: Ore no Kawaii de Chikyuu Shinryaku"。
    /// </summary>
    private static bool HasBoundaryPrefix(string original, string needle)
    {
        var i = 0;
        foreach (var ch in original)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                if (i == needle.Length) return true;
                continue;
            }
            if (i >= needle.Length) return false;
            if (char.ToLowerInvariant(ch) != needle[i]) return false;
            i++;
        }
        return i == needle.Length;
    }

    /// <summary>
    /// 纯函数：从标题转储中匹配检索词。全等优先，其次短名的词边界前缀；
    /// 短词（规范化后 &lt;4 字符）不做前缀推断，防止单字母/季号误命中。
    /// 排序：全等 → 官方主标题(type 1/4) → 短标题(3) → 别名(2) → 更短标题。
    /// </summary>
    internal static List<TitleMatch> MatchTitles(string content, string title)
    {
        var result = new List<TitleMatch>();
        var needle = NormalizeTitle(title);
        if (needle.Length < 2 || string.IsNullOrEmpty(content)) return result;
        var allowPrefix = needle.Length >= 4;
        foreach (var line in content.Split('\n'))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split('|');
            if (parts.Length < 4) continue;
            var original = parts[3].Trim();
            var normalized = NormalizeTitle(original);
            if (normalized.Length < needle.Length) continue;
            var exact = normalized == needle;
            if (!exact && !(allowPrefix && HasBoundaryPrefix(original, needle))) continue;
            var typeRank = parts[1].Trim() switch { "1" => 0, "4" => 1, "3" => 2, "2" => 3, _ => 4 };
            result.Add(new TitleMatch(parts[0].Trim(), exact, typeRank, normalized.Length));
        }
        // 同一 aid 可能有多条标题命中，只保留最优先的一条，避免占满 Take(5) 名额。
        return result
            .OrderBy(m => m.Exact ? 0 : 1)
            .ThenBy(m => m.TypeRank)
            .ThenBy(m => m.TitleLength)
            .GroupBy(m => m.Aid, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>UDP API：AUTH → ANIME，用于剧集级信息；无账号时返回 null 由 HTTP/TMDB 补充。</summary>
    public async Task<CandidateRecord> UdpAnimeAsync(string title, CancellationToken ct)
    {
        var row = await _db.FirstAsync("SELECT value,value_encrypted FROM backend_config WHERE group_name='anidb' AND key='udpCredential'");
        if (row == null) return null;
        var cred = row["value_encrypted"] as string;
        if (string.IsNullOrEmpty(cred)) return null;
        var localPort = _cfg.Current.Int("anidb.localUdpPort", 0);
        using var udp = new UdpClient(localPort);
        udp.Client.ReceiveTimeout = 8000;
        var addresses = await System.Net.Dns.GetHostAddressesAsync("api.anidb.info", ct);
        var ep = new IPEndPoint(addresses.First(), 9000);
        try
        {
            var session = await SendUdpAsync(udp, ep, $"AUTH {cred} {_cfg.Current.AnidbClient} {_cfg.Current.AnidbClientVer}", ct);
            if (string.IsNullOrEmpty(session)) return null;
            var response = await SendUdpAsync(udp, ep, $"ANIME {session} aname={Uri.EscapeDataString(title)}", ct);
            if (response == null || !response.StartsWith("ANIME")) return null;
            var aid = response.Split('|').FirstOrDefault()?.Split(' ').ElementAtOrDefault(2);
            return aid == null ? null : await HttpAnimeAsync(aid, ct);
        }
        catch { return null; }
    }

    private static async Task<string> SendUdpAsync(UdpClient udp, IPEndPoint ep, string command, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(command);
        udp.Connect(ep);
        await udp.SendAsync(bytes, ct);
        var res = await udp.ReceiveAsync(ct);
        return Encoding.UTF8.GetString(res.Buffer);
    }
}
