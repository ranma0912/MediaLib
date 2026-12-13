using MediaLib.Data;

namespace MediaLib.Services;

/// <summary>
/// 流程节点状态机（四节点 + 跳过旁支），节点互斥：一个文件同一时刻只处于一个 flow_stage。
/// 正向：Pending → Confirmed → Planned → Organized
/// 回退：Organized → Planned → Confirmed → Pending（逐级，禁止跨级）
/// 所有转换以 SQL WHERE flow_stage=expected + 受影响行数做守卫，天然并发互斥。
/// </summary>
public sealed class FlowService
{
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Planned = "Planned";
    public const string Organized = "Organized";
    public const string Skipped = "Skipped";

    private static readonly string[] Ordered = { Pending, Confirmed, Planned, Organized };

    private readonly Db _db;
    public FlowService(Db db) { _db = db; }

    /// <summary>节点合法性：未知节点视为非法。</summary>
    public static bool IsValid(string stage) => stage == Skipped || Ordered.Contains(stage);

    /// <summary>当前节点在正向链中的序号（-1 表示不在链上，如 Skipped）。</summary>
    public static int Index(string stage) => Array.IndexOf(Ordered, stage);

    /// <summary>target 是否为 from 的正向下一节点。</summary>
    public static bool IsNext(string from, string target)
    {
        var i = Index(from);
        return i >= 0 && i + 1 < Ordered.Length && Ordered[i + 1] == target;
    }

    /// <summary>target 是否为 from 的逐级上一节点（回退只允许一级）。</summary>
    public static bool IsPrev(string from, string target)
    {
        var i = Index(from);
        return i > 0 && Ordered[i - 1] == target;
    }

    /// <summary>读取文件当前节点；文件不存在返回 null。</summary>
    public async Task<string> StageOfAsync(long fileId)
    {
        var row = await _db.FirstAsync("SELECT flow_stage FROM media_files WHERE id=$p0", fileId);
        return row == null ? null : (row["flow_stage"] as string ?? Pending);
    }

    /// <summary>
    /// 守卫式推进：仅当文件当前处于 expected 节点时更新为 target，返回实际更新数。
    /// 调用方须检查返回值，0 表示节点不符（已被推进/回退/跨级），应终止该文件的后续动作。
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

    /// <summary>按节点列出文件（含命中片名、预演目标路径），供前端按节点分区展示与回退。</summary>
    public async Task<object> ListStageAsync(string stage, int page, int size)
    {
        if (!IsValid(stage)) throw new AppException("E-PARAM", "未知流程节点", 400);
        if (page < 1) page = 1;
        if (size < 1) size = 20;
        size = Math.Clamp(size, 1, 100000);
        var rows = await _db.QueryAsync(@"SELECT f.id,f.path,f.match_state,f.organize_state,f.flow_stage,
            (SELECT title FROM match_records m JOIN works w ON w.id=m.work_id
             WHERE m.media_file_id=f.id AND m.state='Selected' LIMIT 1) hit_title,
            (SELECT rp.target_path FROM reorganize_plans rp JOIN plan_sets ps ON ps.id=rp.plan_set_id
             WHERE rp.media_file_id=f.id AND ps.state='Draft' LIMIT 1) planned_target
            FROM media_files f WHERE f.flow_stage=$p0
            ORDER BY f.id LIMIT $p1 OFFSET $p2", stage, size, (page - 1) * size);
        var total = await _db.CountAsync("SELECT COUNT(*) FROM media_files WHERE flow_stage=$p0", stage);
        return new { stage, items = rows, total, page, size };
    }
}
