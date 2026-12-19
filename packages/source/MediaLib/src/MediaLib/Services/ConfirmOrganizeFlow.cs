using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>
/// 手动确认后的整理编排：确认即整理 + 同名文件联动。
/// 由匹配页「确认并入库」触发：先把该文件直接整理落盘；成功后，把待办节点中
/// 「源文件提取片名」相同的其它文件，复用首发文件的作品自动确认并整理。
/// 同名判定忽略大小写与多余空白、与集数无关（片名相同即视为同名）。
/// </summary>
public sealed class ConfirmOrganizeFlow
{
    private readonly Db _db;
    private readonly OrganizeService _organize;
    private readonly ParserService _parser;
    private readonly CatalogService _catalog;
    private readonly KeywordIndexService _keywords;

    public ConfirmOrganizeFlow(Db db, OrganizeService organize, ParserService parser, CatalogService catalog, KeywordIndexService keywords)
    { _db = db; _organize = organize; _parser = parser; _catalog = catalog; _keywords = keywords; }

    /// <summary>
    /// 整理首发文件；仅当物理落盘成功时，联动同名待确认文件。
    /// 同名文件复用首发作品（workId）与首发匹配记录的候选信息，不再逐个检索。
    /// </summary>
    public async Task<AutoOrganizeReport> OrganizeAndFollowAsync(
        long fileId, long workId, string user, ITaskContext ctx, CancellationToken ct)
    {
        var report = await _organize.OrganizeDirectAsync(
            new List<long> { fileId }, null, "confirm", user, ctx, ct);
        if (report.Organized > 0)
        {
            var followed = await FollowSameTitleAsync(fileId, workId, user, ctx, ct, report);
            if (followed > 0)
                ctx?.Report(100, $"整理完成，同名联动确认并整理 {followed} 个", report.Organized, report.Organized);
        }
        return report;
    }

    private async Task<int> FollowSameTitleAsync(
        long seedFileId, long workId, string user, ITaskContext ctx, CancellationToken ct, AutoOrganizeReport report)
    {
        var seed = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", seedFileId);
        if (seed == null) return 0;
        var title = Normalize(ExtractTitle((string)seed["path"]));
        if (string.IsNullOrWhiteSpace(title)) return 0;

        // 待确认节点 + 非首发文件中，按源文件解析片名筛选同名（片名在运行时解析，无法下推到 SQL）
        var rows = await _db.QueryAsync(
            "SELECT id,path FROM media_files WHERE flow_stage='Pending' AND id<>$p0", seedFileId);
        var sameIds = new List<long>();
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(Normalize(ExtractTitle((string)r["path"])), title, StringComparison.OrdinalIgnoreCase))
                sameIds.Add(Convert.ToInt64(r["id"]));
        }
        if (sameIds.Count == 0) return 0;

        // 首发文件的已选匹配记录：复用其 source/external_id/confidence/payload/作品
        var seedRec = await _db.FirstAsync(
            "SELECT source,external_id,confidence,payload FROM match_records WHERE media_file_id=$p0 AND state='Selected' LIMIT 1", seedFileId);
        var source = seedRec?["source"] as string ?? "manual";
        var externalId = seedRec?["external_id"] as string ?? "";
        var confidence = seedRec == null ? 1.0 : Convert.ToDouble(seedRec["confidence"]);
        var payload = seedRec?["payload"] as string;
        var now = Db.NowText();

        var confirmedIds = new List<long>();
        foreach (var id in sameIds)
        {
            ct.ThrowIfCancellationRequested();
            // 复用首发作品：先清该文件旧 Selected，再把已存在的候选升级为 Selected（或新建），其余候选作废
            await _db.ExecuteAsync("UPDATE match_records SET state='Ignored',user_confirmed=0 WHERE media_file_id=$p0 AND state='Selected'", id);
            await _db.ExecuteAsync(@"INSERT INTO match_records(media_file_id,source,external_id,confidence,payload,work_id,state,user_confirmed,fetched_at)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,'Selected',1,$p6)
                ON CONFLICT(media_file_id,source,external_id) DO UPDATE SET work_id=excluded.work_id,state='Selected',user_confirmed=1,payload=excluded.payload",
                id, source, externalId, confidence, payload, workId, now);
            await _db.ExecuteAsync("UPDATE match_records SET state='Ignored' WHERE media_file_id=$p0 AND state='Candidate'", id);
            // 节点守卫推进 Pending → Confirmed（并发下已被其它链路推进的不重复确认）
            var advanced = await _db.ExecuteAsync(
                "UPDATE media_files SET flow_stage='Confirmed',match_state='Confirmed',updated_at=$p0 WHERE id=$p1 AND flow_stage='Pending'",
                now, id);
            if (advanced == 0) continue;
            await _catalog.RefreshFtsAsync(new[] { id });
            // 检索关键词对照：同名联动文件用自身文件名解析片名，指向复用的首发作品。
            try
            {
                var linkedPath = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", id);
                var ownTitle = linkedPath == null ? "" : ExtractTitle((string)linkedPath["path"]);
                await _keywords.RecordAsync(ownTitle, id, workId, source);
            }
            catch { /* 对照记录失败不影响联动确认 */ }
            await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'同名联动确认',$p1,'成功',$p2)",
                user ?? "system", id, now);
            confirmedIds.Add(id);
        }
        if (confirmedIds.Count == 0) return 0;

        ctx?.Report(80, $"同名联动整理 {confirmedIds.Count} 个", confirmedIds.Count, confirmedIds.Count);
        var linked = await _organize.OrganizeDirectAsync(confirmedIds, null, "confirm-sametitle", user, ctx, ct);
        report.Organized += linked.Organized;
        report.OrganizeFailed += linked.OrganizeFailed;
        report.PlanConflicts += linked.PlanConflicts;
        report.OrganizedFiles.AddRange(linked.OrganizedFiles);
        return confirmedIds.Count;
    }

    private string ExtractTitle(string path)
    {
        var parsed = _parser.Parse(path);
        return parsed.Candidates.FirstOrDefault() ?? "";
    }

    private static string Normalize(string s) =>
        string.IsNullOrWhiteSpace(s) ? "" : string.Join(' ', s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
}
