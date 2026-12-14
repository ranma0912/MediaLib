#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaLib.Infrastructure;

/// <summary>更新检测结果。HasUpdate 仅在成功解析本地与远端版本且远端更高时为 true。</summary>
public sealed record UpdateCheckResult(
    string Current,
    string Latest,
    bool HasUpdate,
    string Name,
    string PublishedAt,
    string ReleaseUrl,
    string Message);

/// <summary>
/// 从代码托管平台的公开 Release 检测是否有新版本。仓库公开后 Release 接口匿名可读、无需令牌。
/// 首选 GitHub（api.github.com/repos/{repo}/releases/latest，字段齐全），失败自动回退 Gitee
/// （gitee.com/api/v5/repos/{repo}/releases 数组取首个）。可用配置项 MediaLib:UpdateSource 指定
/// github/gitee 强制单一来源，MediaLib:UpdateRepo 覆盖仓库（默认 ranma0912/MediaLib）。
/// 结果缓存 30 分钟，失败静默降级为“未能检测”，不影响服务启动与页面展示。
/// </summary>
public sealed class UpdateCheckService
{
    private static readonly Regex VersionRegex = new(
        @"^V?(\d+)\.(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly VersionService _versions;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private DateTime _fetchedAtUtc = DateTime.MinValue;
    private UpdateCheckResult? _cached;

    public UpdateCheckService(IHttpClientFactory httpFactory, IConfiguration config, VersionService versions)
    {
        _httpFactory = httpFactory;
        _config = config;
        _versions = versions;
    }

    private string Repo => (_config["MediaLib:UpdateRepo"] ?? "ranma0912/MediaLib").Trim();
    private string Source => (_config["MediaLib:UpdateSource"] ?? "github").Trim().ToLowerInvariant();

    public async Task<UpdateCheckResult> CheckAsync(bool force = false)
    {
        var current = _versions.Info.Version;
        if (!force && _cached is not null && DateTime.UtcNow - _fetchedAtUtc < CacheTtl)
            return _cached;

        await _gate.WaitAsync();
        try
        {
            if (!force && _cached is not null && DateTime.UtcNow - _fetchedAtUtc < CacheTtl)
                return _cached;

            var sources = Source switch
            {
                "gitee" => new[] { "gitee", "github" },
                "github" => new[] { "github", "gitee" },
                _ => new[] { "github", "gitee" }
            };

            // 指定单一来源（非 github/gitee）时视为只查该源；未知源直接降级。
            if (Source != "github" && Source != "gitee")
                sources = new[] { Source };

            foreach (var src in sources)
            {
                var result = await FetchAsync(src, current);
                if (result is not null) return Store(result, true);
            }
            return Store(new UpdateCheckResult(current, "", false, "", "", "", "未能检测更新（网络不可用）"), true);
        }
        finally { _gate.Release(); }
    }

    private async Task<UpdateCheckResult?> FetchAsync(string source, string current)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var client = _httpFactory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MediaLib-UpdateCheck/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

            string url, releaseUrlFallback;
            if (source == "gitee")
            {
                url = $"https://gitee.com/api/v5/repos/{Repo}/releases";
                releaseUrlFallback = $"https://gitee.com/{Repo}/releases";
            }
            else
            {
                url = $"https://api.github.com/repos/{Repo}/releases/latest";
                releaseUrlFallback = "";
            }

            using var resp = await client.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // GitHub latest 返回对象；Gitee releases 返回数组，取首个非草稿元素。
            JsonElement rel;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var found = false; rel = default;
                foreach (var item in root.EnumerateArray())
                {
                    if (Prop(item, "draft") == "true" || IsTrue(item, "draft") || IsTrue(item, "prerelease")) continue;
                    rel = item; found = true; break;
                }
                if (!found) return null;
            }
            else rel = root;

            if (rel.ValueKind != JsonValueKind.Object) return null;
            var tag = Prop(rel, "tag_name");
            if (string.IsNullOrEmpty(tag)) return null;
            var name = Prop(rel, "name");
            var published = FirstNonEmpty(Prop(rel, "published_at"), Prop(rel, "created_at"));
            var releaseUrl = FirstNonEmpty(Prop(rel, "html_url"), releaseUrlFallback);

            var hasUpdate = TryParse(current, out var cv) && TryParse(tag, out var lv) && Compare(lv, cv) > 0;
            var message = hasUpdate ? "发现新版本" :
                (TryParse(tag, out _) ? "当前已是最新版本" : "未能检测更新（远端版本号无效）");
            return new UpdateCheckResult(current, tag, hasUpdate, name, published, releaseUrl, message);
        }
        catch (Exception)
        {
            // 网络不可达、超时、JSON 损坏一律静默跳过，交由下一个来源或最终降级处理。
            return null;
        }
    }

    /// <summary>成功联网时缓存以防频繁打外网。</summary>
    private UpdateCheckResult Store(UpdateCheckResult result, bool cache)
    {
        if (cache) { _cached = result; _fetchedAtUtc = DateTime.UtcNow; }
        return result;
    }

    private static string Prop(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool IsTrue(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    private static bool TryParse(string text, out (int Major, int Minor, int Patch) v)
    {
        v = default;
        var m = VersionRegex.Match(text ?? "");
        if (!m.Success) return false;
        v = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
        return true;
    }

    private static int Compare((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
    {
        var c = a.Major.CompareTo(b.Major); if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor); if (c != 0) return c;
        return a.Patch.CompareTo(b.Patch);
    }
}
