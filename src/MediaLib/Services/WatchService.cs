using System.Collections.Concurrent;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-15：FileSystemWatcher 监控池 + 事件去重 + 稳定判定 + 自触发抑制 + 补漏。</summary>
public sealed class WatchService : BackgroundService
{
    private readonly Db _db;
    private readonly ConfigService _cfg;
    private readonly TaskQueue _queue;
    private readonly ScanService _scan;
    private readonly PlanService _plans;
    private readonly MatchService _matches;
    private readonly ReorganizeService _reorganize;
    private readonly ParserService _parser;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, DateTime> _suppressed = new();
    private readonly ConcurrentDictionary<string, object> _health = new();
    private readonly Channel<WatchRawEvent> _events = Channel.CreateUnbounded<WatchRawEvent>();

    public WatchService(Db db, ConfigService cfg, TaskQueue queue, ScanService scan, PlanService plans,
        MatchService matches, ReorganizeService reorganize, ParserService parser)
    { _db = db; _cfg = cfg; _queue = queue; _scan = scan; _plans = plans; _matches = matches; _reorganize = reorganize; _parser = parser; }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _cfg.Changed += _ => Reconfigure();
        Reconfigure();
        await base.StartAsync(cancellationToken);
    }

    private void Reconfigure()
    {
        var cfg = _cfg.Current;
        var roots = new HashSet<string>(cfg.ScanRoots.Select(PathUtil.NormKey), StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _watchers.ToArray())
        {
            if (!cfg.WatchEnabled || !roots.Contains(kv.Key))
            {
                kv.Value.EnableRaisingEvents = false;
                kv.Value.Dispose();
                _watchers.TryRemove(kv.Key, out _);
            }
        }
        if (!cfg.WatchEnabled) return;
        foreach (var root in cfg.ScanRoots)
        {
            string key;
            try { key = PathUtil.NormKey(root); } catch { continue; }
            if (_watchers.ContainsKey(key) || !Directory.Exists(root)) continue;
            try
            {
                var w = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = cfg.InternalBufferSize,
                    Filter = "*.*"
                };
                w.Created += (_, e) => OnEvent(root, e.FullPath, "", "Created");
                w.Changed += (_, e) => OnEvent(root, e.FullPath, "", "Changed");
                w.Deleted += (_, e) => OnEvent(root, e.FullPath, "", "Deleted");
                w.Renamed += (_, e) => OnEvent(root, e.FullPath, e.OldFullPath, "Renamed");
                w.Error += (_, e) =>
                {
                    _health[root] = new { lastError = e.GetException()?.Message, at = DateTime.UtcNow.ToString("o") };
                    _ = _queue.EnqueueAsync("Maintenance", async (ctx, ct) => await _scan.ScanAsync(true, ctx, ct), "system", "WatcherError-Reconcile");
                };
                w.EnableRaisingEvents = true;
                _watchers[key] = w;
                _health[root] = new { enabled = true, at = DateTime.UtcNow.ToString("o") };
            }
            catch (Exception ex) { _health[root] = new { enabled = false, error = ex.Message }; }
        }
    }

    private void OnEvent(string root, string path, string oldPath, string type)
    {
        var key = PathUtil.NormKey(path);
        if (_suppressed.TryGetValue(key, out var until) && until > DateTime.UtcNow) return;
        _events.Writer.TryWrite(new WatchRawEvent(root, path, oldPath, type, DateTime.UtcNow));
    }

    public void Suppress(IEnumerable<string> paths)
    {
        var until = DateTime.UtcNow.AddMilliseconds(_cfg.Current.SelfSuppressWindowMs);
        foreach (var p in paths) _suppressed[PathUtil.NormKey(p)] = until;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(250, _cfg.Current.ProbeIntervalMs)));
        var consume = ConsumeAsync(stoppingToken);
        var stability = StabilityLoopAsync(timer, stoppingToken);
        await Task.WhenAll(consume, stability);
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        await foreach (var ev in _events.Reader.ReadAllAsync(ct))
        {
            var key = ev.Root + "|" + PathUtil.NormKey(ev.Path);
            var row = await _db.FirstAsync("SELECT * FROM watch_events WHERE debounce_key=$p0", key);
            if (row != null && (DateTime.UtcNow - DateTime.Parse((string)row["last_at"])).TotalMilliseconds < _cfg.Current.DebounceMs)
            {
                await _db.ExecuteAsync(@"UPDATE watch_events SET last_at=$p0,event_count=event_count+1,event_type=$p1,
                  stable_state='WaitingStable',samples=NULL,old_path=COALESCE($p2,old_path) WHERE id=$p3",
                  ev.At.ToString("o"), ev.Type, string.IsNullOrEmpty(ev.OldPath) ? null : ev.OldPath, row["id"]);
            }
            else
            {
                await _db.ExecuteAsync(@"INSERT OR REPLACE INTO watch_events
                  (root,path,old_path,event_type,first_at,last_at,stable_state,debounce_key,event_count)
                  VALUES($p0,$p1,$p2,$p3,$p4,$p4,'WaitingStable',$p5,1)",
                  ev.Root, ev.Path, string.IsNullOrEmpty(ev.OldPath) ? null : ev.OldPath, ev.Type, ev.At.ToString("o"), key);
            }
        }
    }

    private async Task StabilityLoopAsync(PeriodicTimer timer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(ct);
                var rows = await _db.QueryAsync("SELECT * FROM watch_events WHERE stable_state='WaitingStable' LIMIT 200");
                var cfg = _cfg.Current;
                foreach (var r in rows)
                {
                    var path = (string)r["path"];
                    if ((string)r["event_type"] == "Deleted")
                    {
                        await _db.ExecuteAsync("UPDATE watch_events SET stable_state='Processed',result='Deleted' WHERE id=$p0", r["id"]);
                        await _db.ExecuteAsync("UPDATE media_files SET scan_state='Missing',updated_at=$p0 WHERE path_norm=$p1", Db.NowText(), PathUtil.NormKey(path));
                        continue;
                    }
                    if (!File.Exists(path)) continue;
                    var probe = FileSystemOps.Probe(path);
                    var sample = $"{probe.Size}:{probe.Mtime}";
                    var samples = (r["samples"] as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                    if (samples.LastOrDefault() != sample) samples.Add(sample);
                    if (samples.Count >= cfg.StableSamples && samples.TakeLast(cfg.StableSamples).All(s => s == sample))
                    {
                        await _db.ExecuteAsync("UPDATE watch_events SET stable_state='Stable',samples=$p0 WHERE id=$p1", string.Join(',', samples.TakeLast(cfg.StableSamples)), r["id"]);
                        await SubmitPipelineAsync(Convert.ToInt64(r["id"]), path, ct);
                    }
                    else if ((DateTime.UtcNow - DateTime.Parse((string)r["first_at"])).TotalMilliseconds > cfg.StableTimeoutMs)
                    {
                        await _db.ExecuteAsync("UPDATE watch_events SET stable_state='Timeout',result='等待稳定超时' WHERE id=$p0", r["id"]);
                    }
                    else
                        await _db.ExecuteAsync("UPDATE watch_events SET samples=$p0,last_at=$p1 WHERE id=$p2", string.Join(',', samples.TakeLast(cfg.StableSamples)), DateTime.UtcNow.ToString("o"), r["id"]);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,error_code,created_at) VALUES('system','Watch','Error',$p0,'E-FILE',$p1)", ex.Message, Db.NowText()); }
        }
    }

    private async Task SubmitPipelineAsync(long eventId, string path, CancellationToken ct)
    {
        var id = await _queue.EnqueueAsync("WatchPipeline", async (ctx, c2) =>
        {
            await _scan.RegisterSingleAsync(path, _cfg.Current.Bool("scan.hashEnabled", false));
            ctx.Report(20, "增量登记完成");
            var row = await _db.FirstAsync("SELECT id,match_state FROM media_files WHERE path_norm=$p0", PathUtil.NormKey(path));
            if (row == null) return;
            var ms = (string)row["match_state"];
            // 已确认或人工跳过的文件不再自动入库
            if (ms != "Confirmed" && ms != "Skipped")
            {
                var parsed = _parser.Parse(path);
                // 复用手动流水线同一套匹配逻辑（优先命中本地缓存）
                await _matches.SearchForFileAsync(Convert.ToInt64(row["id"]), null, c2);
                if (_cfg.Current.Int("match.autoThreshold", 85) >= 80)
                {
                    var rec = await _db.FirstAsync("SELECT id FROM match_records WHERE media_file_id=$p0 AND state='Candidate' ORDER BY confidence DESC LIMIT 1", row["id"]);
                    if (rec != null) await _matches.ConfirmAsync(Convert.ToInt64(rec["id"]), null, "watch");
                }
            }
            ctx.Report(50, "匹配完成");
            var plan = await _plans.CreateAsync(new List<long> { Convert.ToInt64(row["id"]) }, null, null, "watchEvent:" + eventId, ct);
            using (var pdoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(plan)))
            {
                var planSetId = pdoc.RootElement.GetProperty("planSetId").GetInt64();
                if (_cfg.Current.AutoConfirmMode == "Pending")
                {
                    await _db.ExecuteAsync("UPDATE watch_events SET result='待人工确认' WHERE id=$p0", eventId);
                    return;
                }
                var confirmed = await _plans.ConfirmAsync(planSetId, "watch");
                using var cdoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(confirmed));
                var bid = cdoc.RootElement.GetProperty("batchId").GetInt64();
                Suppress(new[] { path });
                await _reorganize.ExecuteAsync(bid, ctx, c2);
                await _db.ExecuteAsync("UPDATE watch_events SET batch_id=$p0,result='已自动整理' WHERE id=$p1", bid, eventId);
            }
        }, "watch", path);
        await _db.ExecuteAsync("UPDATE watch_events SET result=$p0 WHERE id=$p1", "pipeline:" + id, eventId);
    }

    public object Health() => _health.ToDictionary(k => k.Key, v => v.Value);

    public async Task<object> EventsAsync(string state, int page, int size) => await _db.QueryAsync(
        "SELECT * FROM watch_events WHERE ($p0='' OR stable_state=$p0) ORDER BY last_at DESC LIMIT $p1 OFFSET $p2",
        state ?? "", size, (page - 1) * size);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var w in _watchers.Values) { w.EnableRaisingEvents = false; w.Dispose(); }
        _watchers.Clear();
        await base.StopAsync(cancellationToken);
    }
}
