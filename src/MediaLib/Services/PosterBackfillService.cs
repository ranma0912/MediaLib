using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>
/// 定期为「已入库但缺封面」的作品自动补抓海报：缓存优先（Selected 候选 payload 的 PosterUrl），
/// 无缓存 URL 时按 external_id 调 TMDB/AniDB 详情接口兜底；下载与入库复用 PosterService（w185 / 按 work_id 一份）。
/// 连续失败达到阈值后进入冷却期，避免对确无海报的作品反复空耗请求。全程 best-effort，不阻断其他流程。
/// </summary>
public sealed class PosterBackfillService : BackgroundService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly PosterService _posters;
    private readonly TmdbClient _tmdb;
    private readonly AnidbClient _anidb;
    private readonly ILogger<PosterBackfillService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private object _lastRun;

    public PosterBackfillService(Db db, ConfigService cfg, PosterService posters,
        TmdbClient tmdb, AnidbClient anidb, ILogger<PosterBackfillService> log)
    { _db = db; _cfg = cfg; _posters = posters; _tmdb = tmdb; _anidb = anidb; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // 启动后先静置一个检查周期再跑首轮，避开启动迁移/扫描的资源高峰。
        var lastRunUtc = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(5), ct); }
            catch (OperationCanceledException) { break; }
            var c = _cfg.Current;
            if (!c.Bool("poster.enabled", true)) continue;
            var intervalHours = Math.Clamp(c.Int("poster.intervalHours", 24), 1, 168);
            // 每 5 分钟 tick 一次，按配置间隔决定是否执行；配置改动（含关闭）在下一 tick 自然生效。
            if ((DateTime.UtcNow - lastRunUtc).TotalHours < intervalHours) continue;
            lastRunUtc = DateTime.UtcNow;
            try { await RunOnceAsync(null, ct, "system"); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { _log.LogWarning(e, "封面补抓执行失败"); }
        }
    }

    /// <summary>执行一轮补抓。report(percent, stage, processed, total) 可选，供手动触发任务推送进度。</summary>
    public async Task<object> RunOnceAsync(Action<int, string, int, int> report, CancellationToken ct, string trigger)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var c = _cfg.Current;
            var batch = Math.Clamp(c.Int("poster.batchSize", 50), 1, 1000);
            var maxFailures = Math.Clamp(c.Int("poster.maxFailures", 5), 1, 100);
            var cooldownDays = Math.Clamp(c.Int("poster.cooldownDays", 7), 1, 365);
            var now = DateTime.UtcNow;
            var nowText = now.ToString("o");

            var rows = await _db.QueryAsync(@"SELECT w.id,w.title,w.source,w.external_id,w.type,
                    a.failures,a.next_retry_at
                FROM works w
                LEFT JOIN work_posters p ON p.work_id=w.id
                LEFT JOIN poster_backfill_attempts a ON a.work_id=w.id
                WHERE p.work_id IS NULL AND (a.next_retry_at IS NULL OR a.next_retry_at<=$p0)
                ORDER BY w.id LIMIT $p1", nowText, batch);

            var total = rows.Count;
            var success = 0; var failed = 0; var noUrl = 0; var fromCache = 0; var fromDetail = 0;
            var processed = 0;
            report?.Invoke(0, $"已就绪，缺封面待补 {total} 部", 0, total);

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var workId = Convert.ToInt64(row["id"]);
                var source = row["source"] as string ?? "";
                var externalId = row["external_id"] as string ?? "";
                var type = row["type"] as string ?? "";
                var failures = row["failures"] == null ? 0 : Convert.ToInt32(row["failures"]);
                try
                {
                    var (url, fromCacheSource) = await ResolveUrlAsync(workId, source, externalId, type, ct);
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        noUrl++;
                        await BumpAttemptAsync(workId, failures, maxFailures, cooldownDays, now, "缓存与详情均无海报 URL");
                    }
                    else
                    {
                        if (fromCacheSource) fromCache++; else fromDetail++;
                        await _posters.EnsureAsync(workId, source, url);
                        var ok = await _db.ScalarAsync("SELECT 1 FROM work_posters WHERE work_id=$p0", workId) != null;
                        if (ok) { success++; await ClearAttemptAsync(workId); }
                        else
                        {
                            failed++;
                            await BumpAttemptAsync(workId, failures, maxFailures, cooldownDays, now, "海报下载或入库未成功");
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    failed++;
                    _log.LogDebug(e, "作品 {WorkId} 封面补抓异常", workId);
                    try { await BumpAttemptAsync(workId, failures, maxFailures, cooldownDays, now, e.Message); } catch { }
                }
                processed++;
                var percent = total == 0 ? 100 : (int)Math.Floor(processed * 100.0 / total);
                report?.Invoke(percent, $"已处理 {processed}/{total}（成功 {success} · 失败 {failed} · 无 URL {noUrl}）", processed, total);
            }

            var result = new
            {
                trigger,
                at = DateTime.UtcNow.ToString("o"),
                candidates = total,
                success,
                failed,
                noUrl,
                fromCache,
                fromDetail
            };
            Volatile.Write(ref _lastRun, result);
            _log.LogInformation("封面补抓完成：候选 {Candidates} · 成功 {Success} · 失败 {Failed} · 无URL {NoUrl} · 缓存 {FromCache} · 详情 {FromDetail}",
                total, success, failed, noUrl, fromCache, fromDetail);
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>URL 来源：优先 Selected 候选 payload 中缓存的 PosterUrl；否则按 external_id 调详情接口取最新。返回 (url, 是否来自缓存)。</summary>
    private async Task<(string url, bool fromCache)> ResolveUrlAsync(long workId, string source, string externalId, string type, CancellationToken ct)
    {
        var recRow = await _db.FirstAsync(@"SELECT payload FROM match_records
            WHERE work_id=$p0 AND state='Selected' AND payload IS NOT NULL LIMIT 1", workId);
        if (recRow != null && recRow["payload"] is string payload)
        {
            try
            {
                var rec = JsonSerializer.Deserialize<CandidateRecord>(payload);
                if (rec != null && !string.IsNullOrWhiteSpace(rec.PosterUrl))
                    return (rec.PosterUrl, true);
            }
            catch (JsonException) { }
        }
        if (string.IsNullOrWhiteSpace(externalId)) return (null, false);
        try
        {
            CandidateRecord detail = source == "AniDB"
                ? await _anidb.HttpAnimeAsync(externalId, ct)
                : await _tmdb.DetailsAsync(externalId, type, ct);
            return (string.IsNullOrWhiteSpace(detail?.PosterUrl) ? null : detail.PosterUrl, false);
        }
        catch (AppException) { return (null, false); }
    }

    private Task ClearAttemptAsync(long workId) => _db.ExecuteAsync("DELETE FROM poster_backfill_attempts WHERE work_id=$p0", workId);

    private async Task BumpAttemptAsync(long workId, int failures, int maxFailures, int cooldownDays, DateTime now, string error)
    {
        var nextFailures = failures + 1;
        // 达到阈值：进入冷却期并重置计数，到期后再给一轮机会（详情有缓存，实际网络请求有限）。
        var cooling = nextFailures >= maxFailures;
        var nextRetry = cooling ? now.AddDays(cooldownDays).ToString("o") : null;
        if (cooling) nextFailures = 0;
        await _db.ExecuteAsync(@"INSERT INTO poster_backfill_attempts(work_id,failures,last_attempt_at,last_error,next_retry_at)
            VALUES($p0,$p1,$p2,$p3,$p4)
            ON CONFLICT(work_id) DO UPDATE SET failures=excluded.failures,last_attempt_at=excluded.last_attempt_at,
              last_error=excluded.last_error,next_retry_at=excluded.next_retry_at",
            workId, nextFailures, now.ToString("o"), error ?? "", nextRetry);
    }

    /// <summary>运维页状态：缺封面数/冷却数/最近一轮结果/当前配置。</summary>
    public async Task<object> StatusAsync()
    {
        var c = _cfg.Current;
        var now = DateTime.UtcNow.ToString("o");
        var result = Volatile.Read(ref _lastRun);
        var status = new
        {
            enabled = c.Bool("poster.enabled", true),
            intervalHours = Math.Clamp(c.Int("poster.intervalHours", 24), 1, 168),
            batchSize = Math.Clamp(c.Int("poster.batchSize", 50), 1, 1000),
            cooldownDays = Math.Clamp(c.Int("poster.cooldownDays", 7), 1, 365),
            maxFailures = Math.Clamp(c.Int("poster.maxFailures", 5), 1, 100),
            missing = await _db.CountAsync(@"SELECT COUNT(*) FROM works w
                LEFT JOIN work_posters p ON p.work_id=w.id WHERE p.work_id IS NULL"),
            cooling = await _db.CountAsync("SELECT COUNT(*) FROM poster_backfill_attempts WHERE next_retry_at>$p0", now),
            tracked = await _db.CountAsync("SELECT COUNT(*) FROM poster_backfill_attempts"),
            lastRun = result
        };
        return status;
    }
}
