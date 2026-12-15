using MediaLib.Data;

namespace MediaLib.Services;

/// <summary>
/// 流程节点状态机（三段 + 跳过旁支），节点互斥：一个文件同一时刻只处于一个 flow_stage。
/// 正向：Pending → Confirmed → Organized（已确认后直接整理落盘，不再经过预演/批次确认）。
/// 取消全部回退：节点只前进不后退；历史库中的 Planned 记录在启动时归位到 Confirmed。
/// 所有转换以 SQL WHERE flow_stage=expected + 受影响行数做守卫，天然并发互斥。
/// </summary>
public sealed class FlowService
{
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Organized = "Organized";
    public const string Skipped = "Skipped";
    /// <summary>历史遗留节点：旧版四节点状态机的预演节点，新版不再产生，启动时归位到 Confirmed。</summary>
    public const string Planned = "Planned";

    private static readonly string[] Ordered = { Pending, Confirmed, Organized };

    private readonly Db _db;
    public FlowService(Db db) { _db = db; }

    /// <summary>节点合法性：Skipped 旁支与三段正向链为合法；Planned 仅作历史识别，不再视为流程节点。</summary>
    public static bool IsValid(string stage) => stage == Skipped || Ordered.Contains(stage);

    /// <summary>当前节点在正向链中的序号（-1 表示不在链上）。</summary>
    public static int Index(string stage) => Array.IndexOf(Ordered, stage);

    /// <summary>target 是否为 from 的正向下一节点。</summary>
    public static bool IsNext(string from, string target)
    {
        var i = Index(from);
        return i >= 0 && i + 1 < Ordered.Length && Ordered[i + 1] == target;
    }

    /// <summary>读取文件当前节点；文件不存在返回 null。</summary>
    public async Task<string> StageOfAsync(long fileId)
    {
        var row = await _db.FirstAsync("SELECT flow_stage FROM media_files WHERE id=$p0", fileId);
        return row == null ? null : (row["flow_stage"] as string ?? Pending);
    }

    /// <summary>
    /// 守卫式推进：仅当文件当前处于 expected 节点时更新为 target，返回实际更新数。
    /// 调用方须检查返回值，0 表示节点不符（已被推进/跨级），应终止该文件的后续动作。
    /// </summary>
    public async Task<int> AdvanceAsync(SqliteConnection conn, SqliteTransaction tx, long fileId, string expected, string target, string updatedAt)
        => await _db.ExecuteCoreAsync(conn, tx,
            "UPDATE media_files SET flow_stage=$p0,updated_at=$p1 WHERE id=$p2 AND flow_stage=$p3",
            target, updatedAt, fileId, expected);

    /// <summary>非事务版推进（用于单条简单转换）。</summary>
    public async Task<int> AdvanceAsync(long fileId, string expected, string target)
        => await _db.ExecuteAsync(
            "UPDATE media_files SET flow_stage=$p0,updated_at=$p1 WHERE id=$p2 AND flow_stage=$p3",
            target, Db.NowText(), fileId, expected);

    /// <summary>按节点列出文件（含命中片名），供前端按节点分区展示。</summary>
    public async Task<object> ListStageAsync(string stage, int page, int size)
    {
        if (!IsValid(stage)) throw new AppException("E-PARAM", "未知流程节点", 400);
        if (page < 1) page = 1;
        if (size < 1) size = 20;
        size = Math.Clamp(size, 1, 100000);
        var rows = await _db.QueryAsync(@"SELECT f.id,f.path,f.match_state,f.organize_state,f.flow_stage,
            (SELECT title FROM match_records m JOIN works w ON w.id=m.work_id
             WHERE m.media_file_id=f.id AND m.state='Selected' LIMIT 1) hit_title
            FROM media_files f WHERE f.flow_stage=$p0
            ORDER BY f.id LIMIT $p1 OFFSET $p2", stage, size, (page - 1) * size);
        var total = await _db.CountAsync("SELECT COUNT(*) FROM media_files WHERE flow_stage=$p0", stage);
        return new { stage, items = rows, total, page, size };
    }
}
