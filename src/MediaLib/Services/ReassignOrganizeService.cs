using System.Text.Json;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>
/// 已整理文件的重整理：重新指定作品信息后，从上次落盘路径（而非扫描源路径）物理移动到新目标。
/// 为避免留下重复副本，本链路强制使用 Move 策略；新目标与当前落盘路径一致时仅更新元数据。
/// 失败时恢复原作品关联与已整理状态，不把文件退回待确认。
/// </summary>
public sealed class ReassignOrganizeService
{
    private readonly Db _db;
    private readonly CatalogService _catalog;
    private readonly PosterService _posters;
    private readonly OrganizeService _organize;
    private readonly ParserService _parser;
    private readonly KeywordIndexService _keywords;

    public ReassignOrganizeService(Db db, CatalogService catalog, PosterService posters, OrganizeService organize,
        ParserService parser, KeywordIndexService keywords)
    {
        _db = db; _catalog = catalog; _posters = posters; _organize = organize; _parser = parser; _keywords = keywords;
    }

    /// <summary>
    /// recordId 必须是由 /api/matches/search 为 selected 文件检索出的候选记录；其 payload 携带新作品信息。
    /// 选中的多个文件统一改为该作品；每个文件仍按自身文件名解析季/集与技术标签。
    /// </summary>
    public async Task<AutoOrganizeReport> ReassignAndOrganizeAsync(
        List<long> fileIds, long recordId, Dictionary<string, string> edits, string user, string keyword,
        ITaskContext ctx, CancellationToken ct)
    {
        if (fileIds == null || fileIds.Count == 0) return new AutoOrganizeReport();
        var distinct = fileIds.Distinct().ToList();

        var recRow = await _db.FirstAsync("SELECT * FROM match_records WHERE id=$p0", recordId)
            ?? throw new AppException("E-FILE", "候选记录不存在", 404);
        var rec = JsonSerializer.Deserialize<CandidateRecord>((string)recRow["payload"])
            ?? throw new AppException("E-FILE", "候选内容无效");
        if (edits != null)
        {
            if (edits.TryGetValue("title", out var t)) rec = rec with { Title = t };
            if (edits.TryGetValue("overview", out var o)) rec = rec with { Overview = o };
        }
        var changedFields = edits?.Count > 0;
        var workId = await _catalog.UpsertAsync(rec, distinct[0], changedFields);
        await _posters.EnsureAsync(workId, rec.Source, rec.PosterUrl);

        var previous = new Dictionary<long, PrevState>();
        var sources = new Dictionary<long, string>();
        var changed = new List<long>();
        var now = Db.NowText();

        foreach (var fileId in distinct)
        {
            ct.ThrowIfCancellationRequested();
            var file = await _db.FirstAsync(
                "SELECT id,organize_target,organize_op,organized_at FROM media_files WHERE id=$p0 AND flow_stage='Organized' AND organize_state='Organized'",
                fileId);
            if (file == null)
                throw new AppException("E-STAGE", "仅已整理文件可重整理", 409);

            var landed = file["organize_target"] as string ?? "";
            if (string.IsNullOrWhiteSpace(landed) || !File.Exists(landed))
                throw new AppException("E-FILE", "上次落盘文件不存在，无法重整理", 404);

            var oldRec = await _db.FirstAsync(
                "SELECT id FROM match_records WHERE media_file_id=$p0 AND state='Selected' LIMIT 1", fileId);
            previous[fileId] = new PrevState(
                oldRec == null ? 0 : Convert.ToInt64(oldRec["id"]),
                landed,
                file["organize_op"] as string ?? "",
                file["organized_at"] as string ?? "");
            sources[fileId] = landed;

            await _db.ExecuteAsync(
                "UPDATE match_records SET state='Ignored',user_confirmed=0 WHERE media_file_id=$p0 AND state='Selected'", fileId);
            await _db.ExecuteAsync(@"INSERT INTO match_records(media_file_id,source,external_id,confidence,payload,work_id,state,user_confirmed,user_edited,fetched_at)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,'Selected',1,$p6,$p7)
                ON CONFLICT(media_file_id,source,external_id) DO UPDATE SET
                    work_id=excluded.work_id,state='Selected',user_confirmed=1,user_edited=excluded.user_edited,payload=excluded.payload",
                fileId, rec.Source, rec.ExternalId, rec.Confidence, JsonSerializer.Serialize(rec), workId,
                changedFields ? 1 : 0, now);
            await _db.ExecuteAsync(
                "UPDATE media_files SET match_state='Confirmed',flow_stage='Confirmed',organize_state='None',updated_at=$p0 WHERE id=$p1",
                now, fileId);
            changed.Add(fileId);
        }

        async Task RestoreAsync(long fileId)
        {
            if (!previous.TryGetValue(fileId, out var p)) return;
            var restored = await _db.ExecuteAsync(@"UPDATE media_files SET
                    flow_stage='Organized',organize_state='Organized',match_state='Confirmed',
                    organize_target=$p0,organize_op=$p1,organized_at=$p2,updated_at=$p3
                    WHERE id=$p4 AND flow_stage='Confirmed'",
                p.Target, p.Op, p.OrganizedAt, Db.NowText(), fileId);
            if (restored <= 0) return;
            await _db.ExecuteAsync(
                "UPDATE match_records SET state='Ignored',user_confirmed=0 WHERE media_file_id=$p0 AND state='Selected'", fileId);
            if (p.RecordId > 0)
                await _db.ExecuteAsync("UPDATE match_records SET state='Selected',user_confirmed=1 WHERE id=$p0", p.RecordId);
        }

        try
        {
            // 强制 Move：重整理是「把已落盘文件换个位置」，不复制出第二份。
            var report = await _organize.OrganizeDirectAsync(changed, "Move", "reorganize-existing", user, ctx, ct, sources, RestoreAsync);
            if (report.Organized > 0)
            {
                foreach (var fileId in changed)
                {
                    try
                    {
                        var row = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId);
                        var mappedKeyword = !string.IsNullOrWhiteSpace(keyword)
                            ? keyword
                            : (row == null ? "" : _parser.Parse((string)row["path"]).Candidates.FirstOrDefault());
                        await _keywords.RecordAsync(mappedKeyword, fileId, workId, rec.Source);
                    }
                    catch { /* 对照索引失败不影响重整理 */ }
                }
                await _db.ExecuteAsync(
                    "INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'重整理',$p1,'成功',$p2)",
                    user ?? "system", string.Join(",", changed) + "→work:" + workId, Db.NowText());
            }
            return report;
        }
        catch
        {
            foreach (var fileId in changed) await RestoreAsync(fileId);
            throw;
        }
    }

    private sealed record PrevState(long RecordId, string Target, string Op, string OrganizedAt);
}
