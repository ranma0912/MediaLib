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
    private readonly SuppressRegistry _suppress;
    private readonly AutoMatchQueue _auto;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, object> _health = new();
    private readonly Channel<WatchRawEvent> _events = Channel.CreateUnbounded<WatchRawEvent>();

    public WatchService(Db db, ConfigService cfg, TaskQueue queue, ScanService scan,
        SuppressRegistry suppress, AutoMatchQueue auto)
    { _db = db; _cfg = cfg; _queue = queue; _scan = scan; _suppress = suppress; _auto = auto; }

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
        if (_suppress.IsSuppressed(key)) return;
        _events.Writer.TryWrite(new WatchRawEvent(root, path, oldPath, type, DateTime.UtcNow));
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
                        await SubmitPipelineAsync(Convert.ToInt64(r["id"]), (string)r["root"], path, ct);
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

    private async Task SubmitPipelineAsync(long eventId, string root, string path, CancellationToken ct)
    {
        // 登记后统一入队自动匹配：唯一候选自动确认并整理，多候选/无候选/检索失败置 NeedsReview
        // 进待确认列表供人工处理。与主动扫描走完全相同的判定逻辑，不再在监视器内单独做阈值确认。
        var id = await _queue.EnqueueAsync("WatchPipeline", async (ctx, c2) =>
        {
            // 与主动扫描同一道入库闸口：命中排除规则则不登记、不进自动匹配，并在监视事件留痕。
            // 配置热加载：每次入队执行时读当前配置，改规则后新事件立即生效，不追溯已入库记录。
            var excludes = _cfg.Current.ExcludePatterns;
            if (excludes.Count > 0 && !string.IsNullOrWhiteSpace(root) && PathUtil.IsExcluded(root, path, excludes))
            {
                await _db.ExecuteAsync("UPDATE watch_events SET result=$p0 WHERE id=$p1", "被排除规则跳过", eventId);
                ctx.Report(100, "被排除规则跳过");
                return;
            }
            await _scan.RegisterSingleAsync(path, _cfg.Current.Bool("scan.hashEnabled", false));
            ctx.Report(30, "增量登记完成");
            var row = await _db.FirstAsync("SELECT id,match_state FROM media_files WHERE path_norm=$p0", PathUtil.NormKey(path));
            if (row == null)
            {
                await _db.ExecuteAsync("UPDATE watch_events SET result='登记失败' WHERE id=$p0", eventId);
                return;
            }
            var ms = (string)row["match_state"];
            if (ms == "Confirmed" || ms == "Skipped")
            {
                await _db.ExecuteAsync("UPDATE watch_events SET result='已确认/已跳过，跳过自动处理' WHERE id=$p0", eventId);
                return;
            }
            var (taskId, _) = await _auto.EnqueueAsync("watch", new[] { Convert.ToInt64(row["id"]) });
            ctx.Report(100, "已入队自动匹配");
            await _db.ExecuteAsync("UPDATE watch_events SET result=$p0 WHERE id=$p1", "auto:" + taskId, eventId);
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
