using System.Text.Json;
using MediaLib.Data;
using MediaLib.Models;

namespace MediaLib.Services;

/// <summary>FR-05：双来源候选、字段级合并与人工确认。</summary>
public sealed class MatchService
{
    private readonly Db _db;
    private readonly ParserService _parser;
    private readonly TmdbClient _tmdb;
    private readonly AnidbClient _anidb;
    private readonly CatalogService _catalog;

    public MatchService(Db db, ParserService parser, TmdbClient tmdb, AnidbClient anidb, CatalogService catalog)
    { _db = db; _parser = parser; _tmdb = tmdb; _anidb = anidb; _catalog = catalog; }

    public async Task<List<object>> SearchForFileAsync(long fileId, string titleOverride, CancellationToken ct)
    {
        var file = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId);
        if (file == null) throw new AppException("E-FILE", "文件不存在", 404);
        var parse = _parser.Parse((string)file["path"]);
        var titles = string.IsNullOrWhiteSpace(titleOverride) ? parse.Candidates.Take(3) : new[] { titleOverride };
        var candidates = new List<CandidateRecord>();
        foreach (var t in titles)
        {
            ct.ThrowIfCancellationRequested();
            try { candidates.AddRange(await _tmdb.SearchAsync(t, parse.Year, parse.Type, ct)); }
            catch (AppException) { }
            try { candidates.AddRange(await _anidb.SearchAsync(t, ct)); }
            catch (AppException) { }
        }
        // 详情补全（取前 3 个高置信候选）
        foreach (var cand in candidates.OrderByDescending(c => c.Confidence).Take(3))
        {
            try
            {
                var detail = cand.Source == "TMDB" ? await _tmdb.DetailsAsync(cand.ExternalId, parse.Type, ct) : await _anidb.HttpAnimeAsync(cand.ExternalId, ct);
                if (detail != null) candidates[candidates.IndexOf(cand)] = detail with { Confidence = cand.Confidence, Source = cand.Source };
            }
            catch (AppException) { }
        }
        foreach (var rec in candidates)
        {
            await _db.ExecuteAsync(@"INSERT INTO match_records(media_file_id,source,external_id,confidence,payload,fetched_at,cache_expires_at,state)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,'Candidate')
              ON CONFLICT(media_file_id,source,external_id) DO UPDATE SET confidence=excluded.confidence,payload=excluded.payload,fetched_at=excluded.fetched_at,state='Candidate'",
              fileId, rec.Source, rec.ExternalId, rec.Confidence, Api.J(rec),
              Db.NowText(), DateTime.UtcNow.AddDays(Math.Min(180, _cfgDays)).ToString("o"));
        }
        var idRows = await _db.QueryAsync("SELECT id,source,external_id FROM match_records WHERE media_file_id=$p0 AND state='Candidate'", fileId);
        var ids = idRows.ToDictionary(r => (string)r["source"] + "|" + (string)r["external_id"], r => Convert.ToInt64(r["id"]));
        return candidates.Select(c => new
        {
            recordId = ids.TryGetValue(c.Source + "|" + c.ExternalId, out var rid) ? rid : 0,
            source = c.Source, externalId = c.ExternalId, title = c.Title, originalTitle = c.OriginalTitle,
            overview = Truncate(c.Overview, 220), year = c.Year, episodeCount = c.EpisodeCount,
            cast = c.Cast.Take(8).Select(p => new { p.Name, p.Character }), confidence = Math.Round(c.Confidence, 1)
        }).Cast<object>().ToList();
    }

    private int _cfgDays = 180;
    public void SetCacheDays(int days) => _cfgDays = days;

    public async Task<object> PendingAsync(int page, int size)
    {
        var rows = await _db.QueryAsync(@"SELECT f.id,f.path,f.match_state,
            (SELECT COUNT(*) FROM match_records m WHERE m.media_file_id=f.id AND m.state='Candidate') candidates
            FROM media_files f WHERE f.match_state IN ('Pending','Conflict') OR EXISTS
            (SELECT 1 FROM match_records m WHERE m.media_file_id=f.id AND m.state='Conflict')
            ORDER BY f.id LIMIT $p0 OFFSET $p1", size, (page - 1) * size);
        return rows;
    }

    /// <summary>批量自动处理：对所有待办文件逐个检索媒体信息；本次检索候选恰好唯一的文件自动确认入库。</summary>
    public async Task<object> AutoProcessAsync(string user, CancellationToken ct)
    {
        var files = await _db.QueryAsync(@"SELECT id FROM media_files
            WHERE match_state IN ('Pending','Conflict') OR EXISTS
            (SELECT 1 FROM match_records m WHERE m.media_file_id=media_files.id AND m.state='Conflict')
            ORDER BY id LIMIT 5000");
        var details = new List<object>();
        int autoConfirmed = 0, needManual = 0, failed = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var fileId = Convert.ToInt64(f["id"]);
            try
            {
                var candidates = await SearchForFileAsync(fileId, null, ct);
                if (candidates.Count == 1)
                {
                    // 本次检索候选唯一：用返回对象自带的 recordId 精确确认，避免库中历史残留候选干扰。
                    var recId = CandidateRecordId(candidates[0]);
                    if (recId > 0)
                    {
                        await ConfirmAsync(recId, null, user);
                        autoConfirmed++;
                        details.Add(new { fileId, result = "autoConfirmed", candidateCount = 1 });
                    }
                    else
                    {
                        needManual++;
                        details.Add(new { fileId, result = "noRecord", candidateCount = 1 });
                    }
                }
                else
                {
                    needManual++;
                    details.Add(new { fileId, result = candidates.Count == 0 ? "noCandidate" : "multipleCandidates", candidateCount = candidates.Count });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                details.Add(new { fileId, result = "failed", error = ex.Message });
            }
        }
        return new
        {
            total = files.Count,
            autoConfirmed,
            needManual,
            failed,
            details
        };
    }

    public async Task<object> ConfirmAsync(long recordId, Dictionary<string, string> edits, string user)
    {
        var row = await _db.FirstAsync("SELECT * FROM match_records WHERE id=$p0", recordId);
        if (row == null) throw new AppException("E-FILE", "匹配记录不存在", 404);
        var rec = JsonSerializer.Deserialize<CandidateRecord>((string)row["payload"]);
        if (edits != null)
        {
            if (edits.TryGetValue("title", out var t)) rec = rec with { Title = t };
            if (edits.TryGetValue("overview", out var o)) rec = rec with { Overview = o };
        }
        var catalog = new CatalogService(_db);
        var workId = await catalog.UpsertAsync(rec, Convert.ToInt64(row["media_file_id"]), edits != null && edits.Count > 0);
        await _db.ExecuteAsync(@"UPDATE match_records SET work_id=$p0,state='Selected',user_confirmed=1,user_edited=$p1,
            payload=COALESCE($p2,payload) WHERE id=$p3", workId, edits?.Count > 0 ? 1 : 0,
            edits?.Count > 0 ? JsonSerializer.Serialize(rec) : null, recordId);
        await _db.ExecuteAsync("UPDATE match_records SET state='Ignored' WHERE media_file_id=$p0 AND id<>$p1 AND state='Candidate'", row["media_file_id"], recordId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'匹配确认',$p1,'成功',$p2)", user, recordId, Db.NowText());
        return new { workId, mediaFileId = row["media_file_id"], confirmed = true };
    }

    public async Task<int> IgnoreAsync(long recordId)
        => await _db.ExecuteAsync("UPDATE match_records SET state='Ignored' WHERE id=$p0", recordId);

    /// <summary>将待办文件标记为 Skipped：不做匹配、不入库，从待办列表移除，保留文件记录。</summary>
    public async Task<int> SkipFilesAsync(List<long> fileIds, string user)
    {
        if (fileIds == null || fileIds.Count == 0) return 0;
        var distinct = fileIds.Distinct().ToList();
        var now = Db.NowText();
        await using var conn = _db.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        var count = 0;
        try
        {
            foreach (var id in distinct)
            {
                var n = await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE media_files SET match_state='Skipped',updated_at=$p0 WHERE id=$p1 AND match_state IN ('Pending','Conflict')", now, id);
                if (n <= 0) continue;
                // 清除该文件的候选记录，避免后续检索残留；作品档案不改动
                await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE match_records SET state='Ignored' WHERE media_file_id=$p0 AND state IN ('Candidate','Conflict')", id);
                count++;
            }
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        if (count > 0)
            await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'跳过入库',$p1,'成功',$p2)",
                user, string.Join(",", distinct), Db.NowText());
        return count;
    }

    private static long CandidateRecordId(object candidate)
    {
        var prop = candidate.GetType().GetProperty("recordId");
        var value = prop?.GetValue(candidate);
        return value == null ? 0 : Convert.ToInt64(value);
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";
}
