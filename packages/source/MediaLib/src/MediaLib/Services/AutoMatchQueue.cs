using System.Collections.Concurrent;
using System.Text.Json;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Hubs;
using MediaLib.Models;
using Microsoft.AspNetCore.SignalR;

namespace MediaLib.Services;

/// <summary>
/// 自动匹配的专用串行队列：独立 Channel + 独立后台线程，与通用 TaskQueue 完全隔离，
/// 避免批量自动匹配（可能数千文件、逐个 TMDB/AniDB 检索）长期占用通用任务队列。
/// 进度经 SignalR TaskProgress 推送，并落库到 tasks 表供轮询与历史查询。
/// </summary>
public sealed class AutoMatchQueue : BackgroundService
{
    private readonly Channel<AutoMatchEnvelope> _channel = Channel.CreateUnbounded<AutoMatchEnvelope>();
    private readonly Db _db;
    private readonly IHubContext<ProgressHub> _hub;
    private readonly MatchService _matches;
    private readonly ConfigService _cfg;
    private readonly OrganizeService _organize;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cts = new();
    private const string TaskType = "AutoMatch";

    public AutoMatchQueue(Db db, IHubContext<ProgressHub> hub, MatchService matches, ConfigService cfg,
        OrganizeService organize)
    { _db = db; _hub = hub; _matches = matches; _cfg = cfg; _organize = organize; }

    /// <summary>
    /// 入队一个自动匹配任务；若已有排队的任务则直接复用，返回 taskId 与是否新入队。
    /// fileIds 非空时只处理指定文件（扫描/监视器新增文件用），为空则处理全部待办（手动兜底重跑）。
    /// </summary>
    public async Task<(string taskId, bool created)> EnqueueAsync(string user, IReadOnlyList<long> fileIds = null)
    {
        var payload = fileIds == null || fileIds.Count == 0 ? "" : string.Join(",", fileIds.Distinct());
        // 去重：已存在排队或运行中的自动匹配任务时，复用同一 taskId 供前端跟踪。
        // 指定 fileIds 的增量批次与全量兜底 payload 不同，各自独立去重，避免新建文件被已有全量任务吞掉或反之。
        var existing = await _db.FirstAsync(
            $"SELECT id FROM tasks WHERE type='{TaskType}' AND state IN ('Queued','Running') AND COALESCE(payload,'')=$p0 ORDER BY created_at DESC LIMIT 1",
            payload);
        if (existing != null) return (Convert.ToString(existing["id"])!, false);

        var id = Guid.NewGuid().ToString("N");
        await _db.ExecuteAsync(@"INSERT INTO tasks(id,type,state,priority,payload,created_at,operator,progress,stage)
          VALUES($p0,$p1,'Queued',0,$p2,$p3,$p4,0,'已入队，等待执行')",
          id, TaskType, payload, Db.NowText(), user);
        await _channel.Writer.WriteAsync(new AutoMatchEnvelope(id, user, payload));
        await PushAsync(new ProgressMessage(id, TaskType, 0, "已入队，等待执行", 0, 0, "Queued"));
        return (id, true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 串行处理：自动匹配内部会写 match_records 与确认入库，须避免并发执行互相干扰
        await foreach (var env in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            await RunOneAsync(env, stoppingToken);
        }
    }

    private async Task RunOneAsync(AutoMatchEnvelope env, CancellationToken hostToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        _cts[env.Id] = linked;
        try
        {
            await _db.ExecuteAsync("UPDATE tasks SET state='Running',started_at=$p0,stage='正在检索媒体信息' WHERE id=$p1",
                Db.NowText(), env.Id);
            await PushAsync(new ProgressMessage(env.Id, TaskType, 0, "正在检索媒体信息", 0, 0, "Running"));

            _matches.SetCacheDays(_cfg.Current.CacheTtlDays);
            // payload 中带 fileIds 时只处理本次新增/变更文件，否则全量兜底
            var fileIds = ParseFileIds(env.Payload);
            // 进度分段：检索+自动确认占 0~60%，自动整理落盘占 60~100%
            var result = await _matches.AutoProcessAsync(env.User, linked.Token, (percent, stage, processed, total) =>
            {
                var p = (int)Math.Floor(percent * 0.6);
                // 回调是同步委托，用 GetAwaiter 推送进度（SignalR 推送失败被内部吞掉，不会阻塞业务）
                _db.ExecuteAsync("UPDATE tasks SET progress=$p0,stage=$p1 WHERE id=$p2", p, stage, env.Id)
                   .GetAwaiter().GetResult();
                PushAsync(new ProgressMessage(env.Id, TaskType, p, stage, processed, total, "Running"))
                   .GetAwaiter().GetResult();
            }, fileIds);

            if (linked.IsCancellationRequested)
            {
                await _db.ExecuteAsync("UPDATE tasks SET state='Canceling',finished_at=$p0,stage='已取消' WHERE id=$p1",
                    Db.NowText(), env.Id);
                await PushAsync(new ProgressMessage(env.Id, TaskType, 0, "已取消", 0, 0, "Canceling"));
                return;
            }

            // 自动整理：把本轮自动确认的文件直接渲染路径并串行落盘（不再生成预演、不再请求确认批次）。
            // 只有物理落盘成功的记录才进入「已整理」列表，冲突/失败留在已确认节点供人工处理。
            string resultJson;
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(result)))
            {
                var root = doc.RootElement;
                var confirmed = root.GetProperty("confirmed").EnumerateArray()
                    .Select(e => e.GetProperty("fileId").GetInt64())
                    .ToList();
                var org = await OrganizeConfirmedAsync(confirmed, env.User, linked.Token,
                    (p, stage, processed, total) => Report(env.Id, p, stage, processed, total));
                var finalResult = new
                {
                    total = root.GetProperty("total").GetInt32(),
                    autoConfirmed = root.GetProperty("autoConfirmed").GetInt32(),
                    needManual = root.GetProperty("needManual").GetInt32(),
                    failed = root.GetProperty("failed").GetInt32(),
                    organized = org.Organized,
                    organizeFailed = org.OrganizeFailed,
                    planConflicts = org.PlanConflicts,
                    organizedFiles = org.OrganizedFiles,
                    details = root.GetProperty("details")
                };
                resultJson = JsonSerializer.Serialize(finalResult);
            }

            await _db.ExecuteAsync("UPDATE tasks SET state='Completed',finished_at=$p0,progress=100,stage='完成',result=$p1 WHERE id=$p2",
                Db.NowText(), resultJson, env.Id);
            await PushAsync(new ProgressMessage(env.Id, TaskType, 100, "完成", 0, 0, "Completed"));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || hostToken.IsCancellationRequested)
        {
            await _db.ExecuteAsync("UPDATE tasks SET state='Canceling',finished_at=$p0,stage='已取消' WHERE id=$p1", Db.NowText(), env.Id);
            await PushAsync(new ProgressMessage(env.Id, TaskType, 0, "已取消", 0, 0, "Canceling"));
        }
        catch (Exception ex)
        {
            var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
            await _db.ExecuteAsync("UPDATE tasks SET state='Failed',finished_at=$p0,error_code=$p1,result=$p2 WHERE id=$p3",
                Db.NowText(), cls, ex.Message, env.Id);
            await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,error_code,created_at) VALUES($p0,$p1,'Error',$p2,$p3,$p4)",
                env.Id, TaskType, ex.Message, cls, Db.NowText());
            await PushAsync(new ProgressMessage(env.Id, TaskType, 0, "失败：" + ex.Message, 0, 0, "Failed"));
        }
        finally
        {
            _cts.TryRemove(env.Id, out var cts);
            cts?.Dispose();
        }
    }

    /// <summary>取消正在执行或排队的任务。返回 true 表示已通知运行中的任务立即停止。</summary>
    public async Task<bool> CancelAsync(string id)
    {
        if (_cts.TryGetValue(id, out var cts)) { cts.Cancel(); return true; }
        await _db.ExecuteAsync($"UPDATE tasks SET state='Canceling' WHERE id=$p0 AND type='{TaskType}' AND state IN ('Queued','Running')", id);
        return false;
    }

    /// <summary>查询指定任务的状态与结果（供前端轮询兜底）。</summary>
    public async Task<object> StatusAsync(string id)
    {
        var row = await _db.FirstAsync($"SELECT id,type,state,progress,stage,result,error_code,created_at,started_at,finished_at FROM tasks WHERE id=$p0 AND type='{TaskType}'", id);
        if (row == null) return null;
        return new
        {
            taskId = Convert.ToString(row["id"]),
            type = Convert.ToString(row["type"]),
            state = Convert.ToString(row["state"]),
            progress = Convert.ToInt32(row["progress"]),
            stage = Convert.ToString(row["stage"]),
            result = Convert.ToString(row["result"]),
            errorCode = Convert.ToString(row["error_code"]),
            createdAt = Convert.ToString(row["created_at"]),
            startedAt = Convert.ToString(row["started_at"]),
            finishedAt = Convert.ToString(row["finished_at"])
        };
    }

    /// <summary>
    /// 对本轮自动确认的文件直接渲染路径并串行落盘（不再生成预演、不再请求确认批次）。
    /// 只把物理落盘成功的记录返回为 organizedFiles；冲突/失败留在已确认节点供人工处理。
    /// report 的 percent 为整体 0~100（调用方按 60~100 区间传入）。
    /// </summary>
    public async Task<AutoOrganizeReport> OrganizeConfirmedAsync(
        IReadOnlyList<long> confirmed, string user, CancellationToken ct,
        Action<int, string, int, int> report = null)
    {
        if (confirmed == null || confirmed.Count == 0) return new AutoOrganizeReport();
        report?.Invoke(60, "正在整理落盘", 0, confirmed.Count);
        var ctx = new BridgeTaskContext("auto-organize", (p, stage, processed, total) =>
            report?.Invoke(60 + (int)Math.Floor(p * 40 / 100.0), "整理落盘 · " + stage, processed, total));
        try
        {
            var r = await _organize.OrganizeDirectAsync(confirmed.ToList(), null, "auto-match", user, ctx, ct);
            report?.Invoke(100, "整理完成", confirmed.Count, confirmed.Count);
            return r;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 整理失败隔离：受影响文件留在当前节点供人工处理。
            await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,error_code,created_at) VALUES($p0,'AutoMatch','Error',$p1,$p2,$p3)",
                "auto-organize", $"自动整理失败：{ex.Message}", ex is AppException ae ? ae.ErrorClass : "E-FILE", Db.NowText());
            return new AutoOrganizeReport { OrganizeFailed = confirmed.Count };
        }
    }

    /// <summary>解析 task payload 中的 fileId 列表；空表示全量兜底。</summary>
    private static IReadOnlyList<long> ParseFileIds(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        var ids = new List<long>();
        foreach (var part in payload.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (long.TryParse(part.Trim(), out var id)) ids.Add(id);
        return ids.Count > 0 ? ids : null;
    }

    /// <summary>同步上报进度（供整理阶段的 ITaskContext 桥接回调使用）。</summary>
    private void Report(string id, int percent, string stage, int processed, int total)
    {
        _db.ExecuteAsync("UPDATE tasks SET progress=$p0,stage=$p1 WHERE id=$p2", percent, stage, id)
           .GetAwaiter().GetResult();
        PushAsync(new ProgressMessage(id, TaskType, percent, stage, processed, total, "Running"))
           .GetAwaiter().GetResult();
    }

    private async Task PushAsync(ProgressMessage m)
    {
        try { await _hub.Clients.All.SendAsync("TaskProgress", m); } catch { }
    }

    /// <summary>把 ReorganizeService.ExecuteAsync 需要的 ITaskContext 桥接到本队列的进度上报。</summary>
    private sealed class BridgeTaskContext : ITaskContext
    {
        private readonly Action<int, string, int, int> _report;
        public string TaskId { get; }
        public BridgeTaskContext(string taskId, Action<int, string, int, int> report)
        { TaskId = taskId; _report = report; }
        public void Report(int percent, string stage, int processed = 0, int total = 0)
            => _report(percent, stage, processed, total);
    }

    private sealed record AutoMatchEnvelope(string Id, string User, string Payload);
}
