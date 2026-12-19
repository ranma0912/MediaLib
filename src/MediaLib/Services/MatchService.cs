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
    private readonly PosterService _posters;
    private readonly KeywordIndexService _keywords;
    private readonly ILogger<MatchService> _logger;

    public MatchService(Db db, ParserService parser, TmdbClient tmdb, AnidbClient anidb, CatalogService catalog, PosterService posters, KeywordIndexService keywords, ILogger<MatchService> logger = null)
    { _db = db; _parser = parser; _tmdb = tmdb; _anidb = anidb; _catalog = catalog; _posters = posters; _keywords = keywords; _logger = logger; }

    /// <summary>
    /// 候选对照页用：只读返回本次实际用于检索的名称与命中规则明细。
    /// titleOverride 非空时为用户手工输入——检索旁路，不经过任何文件名规则、不做修饰，
    /// 因此诊断如实展示输入值本身（FromOverride=true），不展示文件名规则命中情况。
    /// </summary>
    public async Task<ParseTrace> TraceAsync(long fileId, string titleOverride = "")
    {
        var file = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId);
        if (file == null) throw new AppException("E-FILE", "文件不存在", 404);
        if (!string.IsNullOrWhiteSpace(titleOverride))
        {
            var input = titleOverride.Trim();
            return new ParseTrace(input, input, new List<string>(), "人工输入（检索旁路，未经文件名规则）", new List<string> { input }, true);
        }
        return _parser.Trace((string)file["path"]);
    }

    public async Task<List<object>> SearchForFileAsync(long fileId, string titleOverride, CancellationToken ct)
    {
        var file = await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId);
        if (file == null) throw new AppException("E-FILE", "文件不存在", 404);
        var parse = _parser.Parse((string)file["path"]);
        var overridden = !string.IsNullOrWhiteSpace(titleOverride);
        // 只使用文件名修正/解析出的候选（已不含父目录），TMDB 搜索原生覆盖原名/译名/also known as，
        // AniDB 用标题转储做别名匹配；若两源均无结果，直接返回空列表交人工检索，不再拿目录名兜底。
        var titles = (overridden ? new[] { titleOverride.Trim() } : parse.Candidates.Take(3))
            .Where(t => !string.IsNullOrWhiteSpace(t)).Take(3).ToList();
        if (titles.Count == 0) return new();
        // 人工输入是检索旁路：不经过任何文件名规则、不做任何修饰，原始输入直接提交检索。
        // 因此不从输入提取剧集数/年份——某些片名确实包含类似年代的数字或其它字符，
        // 这些字符应原样作为检索词，绝不能被当成 year 过滤条件或剧集判定而把结果查丢。
        // 电影与电视都查（hasEpisode=false）、不加年份过滤（year=null）。
        // 详情补全的类型沿用文件名解析结果：它来自文件上下文而非输入修饰，且 external_id 自带类型前缀优先。
        var hasEpisode = !overridden && parse.Episode.HasValue && parse.Candidates.Count > 0;
        var searchYear = overridden ? (int?)null : parse.Year;
        var searchType = parse.Type;
        var candidates = new List<CandidateRecord>();
        // 历史对照命中置顶：先用检索关键词或文件名查已确认过的作品，包装为高置信候选放最前。
        // 仍继续查外部 API（下方），并按 source|external_id 去重，避免同一作品重复出现。
        var fromHistory = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 去重：已出现过的 source|external_id
        var historyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 标记：来自历史对照的键
        try
        {
            var hits = await _keywords.LookupAsync(titles.FirstOrDefault() ?? "", (string)file["path"]);
            foreach (var hit in hits)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(hit.Source) || string.IsNullOrWhiteSpace(hit.ExternalId)) continue;
                var work = await _db.FirstAsync("SELECT title,original_title,overview,year,episode_count,release_date FROM works WHERE id=$p0", hit.WorkId);
                if (work == null) continue;
                var key = hit.Source + "|" + hit.ExternalId;
                if (!fromHistory.Add(key)) continue;
                historyKeys.Add(key);
                candidates.Add(new CandidateRecord(
                    hit.Source, hit.ExternalId,
                    work["title"] as string ?? hit.Title,
                    work["original_title"] as string ?? "",
                    work["overview"] as string ?? "",
                    work["year"] == null ? null : Convert.ToInt32(work["year"]),
                    work["episode_count"] == null ? null : Convert.ToInt32(work["episode_count"]),
                    null, new(), new(), 99.0, "", work["release_date"] as string ?? "", null));
            }
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "检索关键词对照命中失败（fileId={FileId}）", fileId); }
        foreach (var t in titles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var c in await _tmdb.SearchAsync(t, searchYear, hasEpisode, ct))
                    if (fromHistory.Add(c.Source + "|" + c.ExternalId)) candidates.Add(c);
            }
            catch (AppException) { }
            try
            {
                foreach (var c in await _anidb.SearchAsync(t, ct))
                    if (fromHistory.Add(c.Source + "|" + c.ExternalId)) candidates.Add(c);
            }
            catch (AppException) { }
        }
        // 详情补全（取前 3 个高置信候选）
        foreach (var cand in candidates.OrderByDescending(c => c.Confidence).Take(3))
        {
            try
            {
                var detail = cand.Source == "TMDB" ? await _tmdb.DetailsAsync(cand.ExternalId, searchType, ct) : await _anidb.HttpAnimeAsync(cand.ExternalId, ct);
                if (detail != null) candidates[candidates.IndexOf(cand)] = detail with { Confidence = cand.Confidence, Source = cand.Source };
            }
            catch (AppException) { }
        }
        // 放宽简介过滤：简介是加分项而非必需项。冷门番/短番/剧场版常在两个数据源都没有简介
        // （如 Chikuwa Wars / ちくわ戦記），旧逻辑简介不足 4 字符即整条丢弃，导致有标题、有外部 ID、
        // 有 poster 的有效候选被清空，表现为「检索不到任何作品」。现在仅丢弃既无简介、又无可用标题的
        // 空壳结果；有标题（>=2 字符）即保留，简介缺失不再成为否决条件。
        candidates = candidates.Where(IsUsableCandidate).ToList();
        foreach (var rec in candidates)
        {
            await _db.ExecuteAsync(@"INSERT INTO match_records(media_file_id,source,external_id,confidence,payload,fetched_at,state)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,'Candidate')
              ON CONFLICT(media_file_id,source,external_id) DO UPDATE SET confidence=excluded.confidence,payload=excluded.payload,fetched_at=excluded.fetched_at,state='Candidate'",
              fileId, rec.Source, rec.ExternalId, rec.Confidence, Api.J(rec), Db.NowText());
        }
        var idRows = await _db.QueryAsync("SELECT id,source,external_id FROM match_records WHERE media_file_id=$p0 AND state='Candidate'", fileId);
        var ids = idRows.ToDictionary(r => (string)r["source"] + "|" + (string)r["external_id"], r => Convert.ToInt64(r["id"]));
        return candidates.Select(c => new
        {
            recordId = ids.TryGetValue(c.Source + "|" + c.ExternalId, out var rid) ? rid : 0,
            source = c.Source, externalId = c.ExternalId, title = c.Title, originalTitle = c.OriginalTitle,
            posterUrl = c.PosterUrl,
            overview = Truncate(c.Overview, 220), year = c.Year, episodeCount = c.EpisodeCount,
            cast = c.Cast.Take(8).Select(p => new { p.Name, p.Character }), confidence = Math.Round(c.Confidence, 1),
            fromHistory = historyKeys.Contains(c.Source + "|" + c.ExternalId)
        }).Cast<object>().ToList();
    }

    /// <summary>
    /// 待确认列表：只返回自动处理判定为需人工的文件（NeedsReview）。
    /// 扫描入库的 Pending 文件由后台自动处理，不直接进人工列表；兼容历史 Conflict 残留。
    /// </summary>
    public async Task<object> PendingAsync(int page, int size)
    {
        var rows = await _db.QueryAsync(@"SELECT f.id,f.path,f.match_state,
            (SELECT COUNT(*) FROM match_records m WHERE m.media_file_id=f.id AND m.state='Candidate') candidates,
            (SELECT GROUP_CONCAT(DISTINCT w.title) FROM match_records m JOIN works w ON w.id=m.work_id
             WHERE m.media_file_id=f.id AND m.state IN ('Candidate','Conflict')) hit_title
            FROM media_files f WHERE f.match_state='NeedsReview' OR EXISTS
            (SELECT 1 FROM match_records m WHERE m.media_file_id=f.id AND m.state='Conflict')
            ORDER BY f.id LIMIT $p0 OFFSET $p1", size, (page - 1) * size);
        return rows;
    }

    /// <summary>
    /// 批量自动处理：对待办文件逐个检索媒体信息；候选恰好唯一的文件自动确认入库，
    /// 多候选/无候选/检索失败的文件置 NeedsReview 进入待确认列表供人工处理。
    /// fileIds 非空时只处理指定文件（供扫描/监视器新增文件用），为空则处理全部 Pending（手动兜底重跑）。
    /// report 为可选进度回调（percent, stage, processed, total）。
    /// </summary>
    public async Task<object> AutoProcessAsync(string user, CancellationToken ct, Action<int, string, int, int> report = null, IReadOnlyList<long> fileIds = null)
    {
        List<Dictionary<string, object>> files;
        if (fileIds != null && fileIds.Count > 0)
        {
            var ids = fileIds.Distinct().ToArray();
            files = new List<Dictionary<string, object>>();
            for (var i = 0; i < ids.Length; i += 400)
            {
                var chunk = ids.Skip(i).Take(400).ToArray();
                files.AddRange(await _db.QueryAsync(
                    "SELECT id FROM media_files WHERE match_state='Pending' AND id IN (" + Db.Placeholders(chunk.Length) + ")",
                    chunk.Select(x => (object)x).ToArray()));
            }
        }
        else
        {
            files = await _db.QueryAsync(@"SELECT id FROM media_files
                WHERE match_state IN ('Pending','NeedsReview') OR EXISTS
                (SELECT 1 FROM match_records m WHERE m.media_file_id=media_files.id AND m.state='Conflict')
                ORDER BY id LIMIT 5000");
        }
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
                        await MarkNeedReviewAsync(fileId);
                        details.Add(new { fileId, result = "noRecord", candidateCount = 1 });
                    }
                }
                else
                {
                    needManual++;
                    await MarkNeedReviewAsync(fileId);
                    details.Add(new { fileId, result = candidates.Count == 0 ? "noCandidate" : "multipleCandidates", candidateCount = candidates.Count });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failed++;
                await MarkNeedReviewAsync(fileId);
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

    /// <summary>把自动处理未能确认的文件标记为需人工复核，进入待确认列表。仅作用于仍处 Pending 节点的文件。</summary>
    private async Task MarkNeedReviewAsync(long fileId)
        => await _db.ExecuteAsync(
            "UPDATE media_files SET match_state='NeedsReview',updated_at=$p0 WHERE id=$p1 AND match_state='Pending'",
            Db.NowText(), fileId);

    public async Task<object> ConfirmAsync(long recordId, Dictionary<string, string> edits, string user, string searchKeyword = null)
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
        // 节点守卫：仅 Pending 节点可确认匹配为 Confirmed。跨节点确认（如已整理文件）拒绝。
        var advanced = await _db.ExecuteAsync(
            "UPDATE media_files SET flow_stage='Confirmed',updated_at=$p0 WHERE id=$p1 AND flow_stage='Pending'",
            Db.NowText(), fileId);
        if (advanced == 0)
            throw new AppException("E-STAGE", "该文件当前节点不允许确认匹配（仅待办节点可确认）", 409);
        var catalog = new CatalogService(_db);
        var workId = await catalog.UpsertAsync(rec, fileId, edits != null && edits.Count > 0);
        // 已确认作品封面入库（w185 / 按 work_id 一份）。失败不影响确认，最慢 15s；不同步等待到 UI 之外。
        await _posters.EnsureAsync(workId, rec.Source, rec.PosterUrl);
        await _db.ExecuteAsync(@"UPDATE match_records SET work_id=$p0,state='Selected',user_confirmed=1,user_edited=$p1,
            payload=COALESCE($p2,payload) WHERE id=$p3", workId, edits?.Count > 0 ? 1 : 0,
            edits?.Count > 0 ? JsonSerializer.Serialize(rec) : null, recordId);
        await _db.ExecuteAsync("UPDATE match_records SET state='Ignored' WHERE media_file_id=$p0 AND id<>$p1 AND state='Candidate'", fileId, recordId);
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at) VALUES($p0,'匹配确认',$p1,'成功',$p2)", user, recordId, Db.NowText());
        // 检索关键词↔作品对照：人工输入用输入值，自动确认用文件名解析片名。失败不影响主流程。
        try
        {
            var keyword = !string.IsNullOrWhiteSpace(searchKeyword)
                ? searchKeyword
                : (_parser.Parse((string)(await _db.FirstAsync("SELECT path FROM media_files WHERE id=$p0", fileId))["path"]).Candidates.FirstOrDefault());
            await _keywords.RecordAsync(keyword, fileId, workId, rec.Source);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "检索关键词对照记录失败（fileId={FileId}）", fileId); }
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
                    "UPDATE media_files SET match_state='Skipped',flow_stage='Skipped',updated_at=$p0 WHERE id=$p1 AND flow_stage='Pending' AND match_state IN ('Pending','Conflict','NeedsReview')", now, id);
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

    /// <summary>
    /// 候选可用性判定：简介不再作为否决条件。只要标题可用（>=2 字符）或简介充足（>=4 字符）即保留。
    /// 仅丢弃既无标题、又无简介的空壳结果，避免把无信息条目写入候选表。
    /// </summary>
    internal static bool IsUsableCandidate(CandidateRecord c)
    {
        if (c == null) return false;
        var title = (c.Title ?? "").Trim();
        var overview = (c.Overview ?? "").Trim();
        return title.Length >= 2 || overview.Length >= 4;
    }
}
