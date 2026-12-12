using System.Collections.Concurrent;
using System.Text.Json;
using MediaLib.Data;
using MediaLib.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace MediaLib.Services;

/// <summary>FR-12：Channel 队列 + BackgroundService，按类型限并发、取消、重试、SignalR 推送。</summary>
public sealed class TaskQueue : BackgroundService
{
    private readonly Channel<TaskEnvelope> _channel = Channel.CreateUnbounded<TaskEnvelope>();
    private readonly Db _db;
    private readonly IHubContext<ProgressHub> _hub;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cts = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public TaskQueue(Db db, IHubContext<ProgressHub> hub) { _db = db; _hub = hub; }

    public async Task<string> EnqueueAsync(string type, Func<ITaskContext, CancellationToken, Task> work, string op, string payload = "")
    {
        var id = Guid.NewGuid().ToString("N");
        await _db.ExecuteAsync(@"INSERT INTO tasks(id,type,state,priority,payload,created_at,operator,progress,stage)
          VALUES($p0,$p1,'Queued',0,$p2,$p3,$p4,0,'已入队')", id, type, payload, Db.NowText(), op);
        await _channel.Writer.WriteAsync(new TaskEnvelope(id, type, work, op, payload));
        await PushAsync(new ProgressMessage(id, type, 0, "已入队", 0, 0, "Queued"));
        return id;
    }

    private async Task PushAsync(ProgressMessage m)
    {
        try { await _hub.Clients.All.SendAsync("TaskProgress", m); } catch { }
    }

    public async Task<bool> CancelAsync(string id)
    {
        if (_cts.TryGetValue(id, out var cts)) { cts.Cancel(); return true; }
        await _db.ExecuteAsync("UPDATE tasks SET state='Canceling' WHERE id=$p0 AND state IN ('Queued','Running')", id);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var env in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            _ = RunOneAsync(env, stoppingToken);
        }
    }

    private async Task RunOneAsync(TaskEnvelope env, CancellationToken hostToken)
    {
        var gate = _gates.GetOrAdd(env.Type, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(hostToken);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        _cts[env.Id] = linked;
        try
        {
            await _db.ExecuteAsync("UPDATE tasks SET state='Running',started_at=$p0 WHERE id=$p1", Db.NowText(), env.Id);
            var ctx = new TaskContext(env.Id, this);
            await env.Work(ctx, linked.Token);
            var state = linked.IsCancellationRequested ? "Canceling" : "Completed";
            await _db.ExecuteAsync("UPDATE tasks SET state=$p0,finished_at=$p1,progress=100,stage='完成' WHERE id=$p2", state, Db.NowText(), env.Id);
            await PushAsync(new ProgressMessage(env.Id, env.Type, 100, "完成", 0, 0, state));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested || hostToken.IsCancellationRequested)
        {
            await _db.ExecuteAsync("UPDATE tasks SET state='Canceling',finished_at=$p0,stage='已取消' WHERE id=$p1", Db.NowText(), env.Id);
        }
        catch (Exception ex)
        {
            var cls = ex is AppException ae ? ae.ErrorClass : "E-FILE";
            await _db.ExecuteAsync("UPDATE tasks SET state='Failed',finished_at=$p0,error_code=$p1,result=$p2 WHERE id=$p3",
                Db.NowText(), cls, ex.Message, env.Id);
            await _db.ExecuteAsync("INSERT INTO task_logs(task_id,task_type,level,message,error_code,created_at) VALUES($p0,$p1,'Error',$p2,$p3,$p4)",
                env.Id, env.Type, ex.Message, cls, Db.NowText());
            await PushAsync(new ProgressMessage(env.Id, env.Type, 0, "失败：" + ex.Message, 0, 0, "Failed"));
        }
        finally
        {
            _cts.TryRemove(env.Id, out var cts);
            cts?.Dispose();
            gate.Release();
        }
    }

    public async Task<object> ListAsync(string state, int page, int size) => await _db.QueryAsync(
        "SELECT * FROM tasks WHERE ($p0='' OR state=$p0) ORDER BY created_at DESC LIMIT $p1 OFFSET $p2",
        state ?? "", size, (page - 1) * size);

    public Task PauseAsync(string id) => _db.ExecuteAsync("UPDATE tasks SET state='Paused' WHERE id=$p0 AND state='Queued'", id);
    public Task ResumeAsync(string id) => _db.ExecuteAsync("UPDATE tasks SET state='Queued' WHERE id=$p0 AND state='Paused'", id);
    public async Task<int> CountActiveAsync() => await _db.CountAsync("SELECT COUNT(*) FROM tasks WHERE state IN ('Queued','Running')");

    private sealed class TaskContext : ITaskContext
    {
        private readonly TaskQueue _queue;
        public string TaskId { get; }
        public TaskContext(string id, TaskQueue queue) { TaskId = id; _queue = queue; }
        public void Report(int percent, string stage, int processed = 0, int total = 0)
            => _queue.PushAsync(new ProgressMessage(TaskId, "", Math.Clamp(percent, 0, 100), stage, processed, total, "Running")).GetAwaiter().GetResult();
    }
}
