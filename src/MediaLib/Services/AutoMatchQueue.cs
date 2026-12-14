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
    private readonly PlanService _plans;
    private readonly ReorganizeService _reorganize;
    private readonly WatchService _watch;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cts = new();
    private const string TaskType = "AutoMatch";

    public AutoMatchQueue(Db db, IHubContext<ProgressHub> hub, MatchService matches, ConfigService cfg,
        PlanService plans, ReorganizeService reorganize, WatchService watch)
    { _db = db; _hub = hub; _matches = matches; _cfg = cfg; _plans = plans; _reorganize = reorganize; _watch = watch; }

    /// <summary>入队一个自动匹配任务；若已有排队的任务则直接复用，返回 taskId 与是否新入队。</summary>
    public async Task<(string taskId, bool created)> EnqueueAsync(string user)
    {
        // 去重：已存在排队或运行中的自动匹配任务时，不重复创建，返回同一 taskId 供前端跟踪
        var existing = await _db.FirstAsync(
            $"SELECT id FROM tasks WHERE type='{TaskType}' AND state IN ('Queued','Running') ORDER BY created_at DESC LIMIT 1");
        if (existing != null) return (Convert.ToString(existing["id"])!, false);

        var id = Guid.NewGuid().ToString("N");
        await _db.ExecuteAsync(@"INSERT INTO tasks(id,type,state,priority,payload,created_at,operator,progress,stage)
          VALUES($p0,$p1,'Queued',0,$p2,$p3,$p4,0,'已入队，等待执行')",
          id, TaskType, "", Db.NowText(), user);
        await _channel.Writer.WriteAsync(new AutoMatchEnvelope(id, user));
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
            // 进度分段：检索+自动确认占 0~60%，自动整理落盘占 60~100%
            var result = await _matches.AutoProcessAsync(env.User, linked.Token, (percent, stage, processed, total) =>
            {
                var p = (int)Math.Floor(percent * 0.6);
                // 回调是同步委托，用 GetAwaiter 推送进度（SignalR 推送失败被内部吞掉，不会阻塞业务）
                _db.ExecuteAsync("UPDATE tasks SET progress=$p0,stage=$p1 WHERE id=$p2", p, stage, env.Id)
                   .GetAwaiter().GetResult();
                PushAsync(new ProgressMessage(env.Id, TaskType, p, stage, processed, total, "Running"))
                   .GetAwaiter().GetResult();
            });

            if (linked.IsCancellationRequested)
            {
                await _db.ExecuteAsync("UPDATE tasks SET state='Canceling',finished_at=$p0,stage='已取消' WHERE id=$p1",
                    Db.NowText(), env.Id);
                await PushAsync(new ProgressMessage(env.Id, TaskType, 0, "已取消", 0, 0, "Canceling"));
                return;
            }

            // 自动整理：把本轮自动确认的文件按作品类型分组，批量生成预演 → 建批次 → 串行落盘。
            // 无需人工再次确认；只有物理落盘成功的记录才进入「已整理」列表，冲突/失败留在原节点供人工处理。
            string resultJson;
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(result)))
            {
                var root = doc.RootElement;
                var confirmed = root.GetProperty("confirmed").EnumerateArray()
                    .Select(e => (fileId: e.GetProperty("fileId").GetInt64(), workType: e.GetProperty("workType").GetString() ?? "tv"))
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
    /// 对本轮自动确认的文件按作品类型分组，批量生成预演 → 建批次 → 串行落盘，无需人工再次确认。
    /// 只把物理落盘成功的记录返回为 organizedFiles；冲突/失败留在原节点供人工处理。
    /// report 的 percent 为整体 0~100（调用方按 60~100 区间传入）。
    /// </summary>
    public async Task<AutoOrganizeReport> OrganizeConfirmedAsync(
        IReadOnlyList<(long fileId, string workType)> confirmed, string user, CancellationToken ct,
        Action<int, string, int, int> report = null)
    {
        var result = new AutoOrganizeReport();
        if (confirmed == null || confirmed.Count == 0) return result;
        // movie 用 template.movie，其余（tv/anime）用 template.series
        var groups = confirmed.GroupBy(x => x.workType == "movie" ? "movie" : "series").ToList();
        var groupCount = groups.Count;
        for (var gi = 0; gi < groups.Count; gi++)
        {
            ct.ThrowIfCancellationRequested();
            var group = groups[gi];
            var ids = group.Select(x => x.fileId).Distinct().ToList();
            var basePct = 60 + gi * 40 / groupCount;
            var span = 40 / groupCount;
            try
            {
                report?.Invoke(basePct, $"正在生成整理预演（第 {gi + 1}/{groups.Count} 组，{ids.Count} 个）", gi, groups.Count);
                var plan = await _plans.CreateAsync(ids, null, group.Key, "auto-match", ct);
                using var pdoc = JsonDocument.Parse(JsonSerializer.Serialize(plan));
                var planSetId = pdoc.RootElement.GetProperty("planSetId").GetInt64();
                result.PlanConflicts += pdoc.RootElement.GetProperty("conflicts").GetArrayLength();
                // 抑制自触发扫描：仅无冲突条目的目标路径需要（与手动确认端点一致）
                var targets = pdoc.RootElement.GetProperty("items").EnumerateArray()
                    .Where(i => !i.GetProperty("conflict").GetBoolean())
                    .Select(i => i.GetProperty("targetPath").GetString()!)
                    .Where(s => !string.IsNullOrEmpty(s));
                _watch.Suppress(targets);

                // 整组全冲突时无可执行条目，ConfirmAsync 会抛错：计为冲突留原节点，跳过落盘即可。
                var executable = pdoc.RootElement.GetProperty("items").EnumerateArray()
                    .Count(i => !i.GetProperty("conflict").GetBoolean());
                if (executable == 0) continue;

                var confirm = await _plans.ConfirmAsync(planSetId, user);
                using var cdoc = JsonDocument.Parse(JsonSerializer.Serialize(confirm));
                var batchId = cdoc.RootElement.GetProperty("batchId").GetInt64();
                report?.Invoke(basePct, $"整理批次 {batchId} 正在落盘", gi, groups.Count);

                var ctx = new BridgeTaskContext("auto-organize", (p, stage, processed, total) =>
                    report?.Invoke(basePct + (int)Math.Floor(p * span / 100.0), "整理落盘 · " + stage, processed, total));
                var exec = await _reorganize.ExecuteAsync(batchId, ctx, ct);
                using var edoc = JsonDocument.Parse(JsonSerializer.Serialize(exec));
                foreach (var r in edoc.RootElement.GetProperty("results").EnumerateArray())
                {
                    if (r.GetProperty("status").GetString() == "Success")
                    {
                        result.Organized++;
                        result.OrganizedFiles.Add(new
                        {
                            planId = r.GetProperty("PlanId").GetInt64(),
                            fileId = r.TryGetProperty("MediaFileId", out var mf) && mf.TryGetInt64(out var mfv) ? mfv : 0L,
                            before = r.TryGetProperty("before", out var bf) ? bf.GetString() : null,
                            after = r.TryGetProperty("after", out var af) ? af.GetString() : null,
                            opType = r.TryGetProperty("opType", out var ot) ? ot.GetString() : null
                        });
                    }
                    else result.OrganizeFailed++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 单组整理失败隔离：不阻断其它分组，受影响文件留在当前节点供人工处理。
                result.OrganizeFailed += ids.Count;
                await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,error_code,created_at) VALUES($p0,'AutoMatch','Error',$p1,$p2,$p3)",
                    "auto-organize", $"自动整理分组失败（{group.Key}）：{ex.Message}", ex is AppException ae ? ae.ErrorClass : "E-FILE", Db.NowText());
            }
        }
        return result;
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

    private sealed record AutoMatchEnvelope(string Id, string User);
}
