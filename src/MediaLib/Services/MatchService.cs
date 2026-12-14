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
        var overridden = !string.IsNullOrWhiteSpace(titleOverride);
        var titles = overridden ? new[] { titleOverride } : parse.Candidates.Take(3);
        // 手工输入片名时按输入文本重新判断剧集数/年份：原文件名可能带集数（如 "- 08"），
        // 但用户输入的可能是电影名，沿用旧解析会把检索限定成 tv 导致查不到。
        var searchParse = overridden ? _parser.Parse(titleOverride) : parse;
        // 同时提取到片名与剧集数 → 只检索剧集/电视类，不检索电影类；
        // 仅提取到片名（无剧集数）→ 电影与电视都检索。AniDB 本身即剧集类来源，始终参与。
        var hasEpisode = searchParse.Episode.HasValue && (overridden || searchParse.Candidates.Count > 0);
        var candidates = new List<CandidateRecord>();
        foreach (var t in titles)
        {
            ct.ThrowIfCancellationRequested();
            try { candidates.AddRange(await _tmdb.SearchAsync(t, searchParse.Year, hasEpisode, ct)); }
            catch (AppException) { }
            try { candidates.AddRange(await _anidb.SearchAsync(t, ct)); }
            catch (AppException) { }
        }
        // 详情补全（取前 3 个高置信候选）
        foreach (var cand in candidates.OrderByDescending(c => c.Confidence).Take(3))
        {
            try
            {
                var detail = cand.Source == "TMDB" ? await _tmdb.DetailsAsync(cand.ExternalId, searchParse.Type, ct) : await _anidb.HttpAnimeAsync(cand.ExternalId, ct);
                if (detail != null) candidates[candidates.IndexOf(cand)] = detail with { Confidence = cand.Confidence, Source = cand.Source };
            }
            catch (AppException) { }
        }
        // 简介不足 4 个字符的结果视为无效，不入库也不返回（两个来源统一过滤）。
        candidates = candidates.Where(c => (c.Overview ?? "").Trim().Length >= 4).ToList();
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

    /// <summary>批量自动处理：对所有待办文件逐个检索媒体信息；本次检索候选恰好唯一的文件自动确认入库。report 为可选进度回调（percent, stage, processed, total）。</summary>
    public async Task<object> AutoProcessAsync(string user, CancellationToken ct, Action<int, string, int, int> report = null)
    {
        var files = await _db.QueryAsync(@"SELECT id FROM media_files
            WHERE match_state IN ('Pending','Conflict') OR EXISTS
            (SELECT 1 FROM match_records m WHERE m.media_file_id=media_files.id AND m.state='Conflict')
            ORDER BY id LIMIT 5000");
        var details = new List<object>();
        // 本轮自动确认成功的 fileId + 作品类型：供 AutoMatchQueue 按类型分组选命名模板并批量自动整理落盘。
        var confirmed = new List<object>();
        int autoConfirmed = 0, needManual = 0, failed = 0;
        var total = files.Count;
        var processed = 0;
        report?.Invoke(0, $"已就绪，共 {total} 个待处理文件", 0, total);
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
                        // 取该作品的媒体类别：movie 用 template.movie，其余（tv/anime）用 template.series
                        var wt = await _db.ScalarAsync(@"SELECT w.type FROM works w
                            JOIN match_records m ON m.work_id=w.id WHERE m.media_file_id=$p0 AND m.state='Selected' LIMIT 1", fileId);
                        confirmed.Add(new { fileId, workType = wt?.ToString() ?? "tv" });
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
            processed++;
            var percent = total == 0 ? 100 : (int)Math.Floor(processed * 100.0 / total);
            report?.Invoke(percent, $"已处理 {processed}/{total}（自动确认 {autoConfirmed} · 需人工 {needManual} · 失败 {failed}）", processed, total);
        }
        report?.Invoke(100, "完成", total, total);
        return new
        {
            total = files.Count,
            autoConfirmed,
            needManual,
            failed,
            confirmed,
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
        var fileId = Convert.ToInt64(row["media_file_id"]);
        // 节点守卫：仅 Pending 节点可确认匹配为 Confirmed。跨节点确认（如已预演/已整理文件）拒绝。
        var advanced = await _db.ExecuteAsync(
            "UPDATE media_files SET flow_stage='Confirmed',updated_at=$p0 WHERE id=$p1 AND flow_stage='Pending'",
            Db.NowText(), fileId);
        if (advanced == 0)
            throw new AppException("E-STAGE", "该文件当前节点不允许确认匹配（仅待办节点可确认）", 409);
        var catalog = new CatalogService(_db);
        var workId = await catalog.UpsertAsync(rec, fileId, edits != null && edits.Count > 0);
        await _db.ExecuteAsync(@"UPDATE match_records SET work_id=$p0,state='Selected',user_confirmed=1,user_edited=$p1,
            payload=COALESCE($p2,payload) WHERE id=$p3", workId, edits?.Count > 0 ? 1 : 0,
            edits?.Count > 0 ? JsonSerializer.Serialize(rec) : null, recordId);
        await _db.ExecuteAsync("UPDATE match_records SET state='Ignored' WHERE media_file_id=$p0 AND id<>$p1 AND state='Candidate'", fileId, recordId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'匹配确认',$p1,'成功',$p2)", user, recordId, Db.NowText());
        return new { workId, mediaFileId = fileId, confirmed = true };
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
                    "UPDATE media_files SET match_state='Skipped',flow_stage='Skipped',updated_at=$p0 WHERE id=$p1 AND flow_stage='Pending' AND match_state IN ('Pending','Conflict')", now, id);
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

    /// <summary>
    /// 匹配回退（逐级）：把选中的 Confirmed 节点文件退回 Pending 节点。
    /// 清除 Selected 匹配记录与作品关联并刷新 FTS；作品档案本身保留为历史，不删除。
    /// 仅处理 flow_stage='Confirmed' 的文件；Planned/Organized 节点须先逐级回退到 Confirmed。
    /// </summary>
    public async Task<object> RollbackToPendingAsync(List<long> fileIds, string user)
    {
        if (fileIds == null || fileIds.Count == 0) return new { rolledBack = 0, skipped = 0, requested = 0 };
        var distinct = fileIds.Distinct().ToList();
        var now = Db.NowText();
        var rolledBack = new List<long>();
        var skipped = new List<object>();
        await using var conn = _db.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        try
        {
            foreach (var id in distinct)
            {
                var row = await _db.FirstCoreAsync(conn, tx, "SELECT flow_stage,match_state FROM media_files WHERE id=$p0", id);
                if (row == null) { skipped.Add(new { fileId = id, reason = "文件不存在" }); continue; }
                var stage = row["flow_stage"] as string ?? FlowService.Pending;
                var matchState = row["match_state"] as string ?? "";
                if (stage != FlowService.Confirmed)
                {
                    var hint = stage == FlowService.Planned ? "请先从预演节点回退到已确认" :
                               stage == FlowService.Organized ? "请先从已整理节点逐级回退" : $"当前节点 {stage}";
                    skipped.Add(new { fileId = id, reason = $"{hint}，仅已确认节点可回退至待办" });
                    continue;
                }

                // 断开作品关联并重置匹配记录：Selected → Candidate，清 user 标记；其余记录回到 Candidate 供重新检索。
                await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE match_records SET work_id=NULL,state='Candidate',user_confirmed=0,user_edited=0 WHERE media_file_id=$p0 AND state='Selected'", id);
                await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE match_records SET work_id=NULL,state='Candidate' WHERE media_file_id=$p0 AND state IN ('Ignored','Conflict')", id);
                // 节点守卫回退：Confirmed → Pending，同时复位匹配状态标记
                var n = await _db.ExecuteCoreAsync(conn, tx,
                    "UPDATE media_files SET match_state='Pending',flow_stage='Pending',updated_at=$p0 WHERE id=$p1 AND flow_stage='Confirmed'", now, id);
                if (n <= 0) { skipped.Add(new { fileId = id, reason = "节点已被并发改动，跳过" }); continue; }
                rolledBack.Add(id);
            }
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }

        if (rolledBack.Count > 0)
        {
            // FTS 聚合依赖 Selected 记录；关联清除后重建这些文件的索引，避免命中已撤销的作品信息。
            await _catalog.RefreshFtsAsync(rolledBack);
            await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'匹配回退',$p1,'成功',$p2)",
                user, string.Join(",", rolledBack), Db.NowText());
        }
        return new { rolledBack = rolledBack.Count, skipped = skipped.Count, requested = distinct.Count, skippedDetail = skipped };
    }

    private static long CandidateRecordId(object candidate)
    {
        var prop = candidate.GetType().GetProperty("recordId");
        var value = prop?.GetValue(candidate);
        return value == null ? 0 : Convert.ToInt64(value);
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";
}
