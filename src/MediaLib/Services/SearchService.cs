using System.Text;
using MediaLib.Data;

namespace MediaLib.Services;

/// <summary>FR-09：FTS5 bm25 检索 + 组合筛选 + 命中片段高亮。</summary>
public sealed class SearchService
{
    private readonly Db _db;
    private readonly ParserService _parser;
    private readonly PosterService _posters;
    public SearchService(Db db, ParserService parser, PosterService posters) { _db = db; _parser = parser; _posters = posters; }

    public async Task<object> SearchAsync(string q, string type, int? year, string container, string volume,
        string status, string actor, int page, int size, string sort)
    {
        if (page < 1) page = 1;
        if (size is not (20 or 50 or 100)) size = 20;
        var args = new List<object>();
        var where = new StringBuilder(" WHERE 1=1 ");
        void Add(string clause, object value) { where.Append(" AND ").Append(clause.Replace("$p", "$p" + args.Count)); args.Add(value); }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var match = CatalogService.QueryTokens(q);
            if (string.IsNullOrWhiteSpace(match)) match = "\"" + q.Replace("\"", "\"\"") + "\"";
            Add("fts_media MATCH $p", match);
        }
        if (!string.IsNullOrEmpty(type)) Add("w.type=$p", type);
        if (year.HasValue) Add("w.year=$p", year.Value);
        if (!string.IsNullOrEmpty(container)) Add("f.ext=$p", container.ToLowerInvariant());
        if (!string.IsNullOrEmpty(volume)) Add("f.volume_id LIKE $p", "%" + volume + "%");
        if (!string.IsNullOrEmpty(status)) Add("(f.match_state=$p OR f.organize_state=$p)", status);
        if (!string.IsNullOrEmpty(actor))
            Add("EXISTS (SELECT 1 FROM roles r JOIN persons p ON p.id=r.person_id WHERE r.work_id=w.id AND (p.name LIKE $p OR r.role_name LIKE $p))", "%" + actor + "%");

        var from = @" FROM fts_media JOIN media_files f ON f.id=fts_media.media_id
          LEFT JOIN match_records m ON m.media_file_id=f.id AND m.state='Selected'
          LEFT JOIN works w ON w.id=m.work_id ";
        var order = sort switch
        {
            "year" => "w.year DESC", "title" => "w.title COLLATE NOCASE ASC", "updated" => "f.updated_at DESC",
            _ => string.IsNullOrWhiteSpace(q) ? "f.id DESC" : "bm25(fts_media) ASC"
        };
        var listArgs = new List<object>(args) { size, (page - 1) * size };
        var rows = await _db.QueryAsync(@"SELECT f.id,f.path,f.size,f.ext,f.volume_id,f.volume_fs,f.match_state,f.organize_state,
          w.title,w.original_title,w.overview,w.year,w.release_date,w.type,
          (SELECT group_concat(name,'、') FROM (
             SELECT p.name AS name FROM roles r JOIN persons p ON p.id=r.person_id
             WHERE r.work_id=w.id AND TRIM(p.name)<>''
             GROUP BY p.name ORDER BY MIN(r.id))) cast_names,
          (SELECT group_concat(role_name,'、') FROM (
             SELECT r.role_name AS role_name FROM roles r
             WHERE r.work_id=w.id AND TRIM(COALESCE(r.role_name,''))<>''
             GROUP BY r.role_name ORDER BY MIN(r.id))) role_names " + from + where +
          " ORDER BY " + order + " LIMIT $p" + args.Count + " OFFSET $p" + (args.Count + 1), listArgs.ToArray());
        var total = await _db.CountAsync("SELECT COUNT(*)" + from + where, args.ToArray());
        var items = rows.Select(r => new Dictionary<string, object>
        {
            ["id"] = r["id"], ["path"] = r["path"], ["size"] = r["size"], ["ext"] = r["ext"],
            ["volume"] = r["volume_id"], ["matchState"] = r["match_state"], ["organizeState"] = r["organize_state"],
            ["title"] = Highlight(r["title"] as string, q), ["originalTitle"] = r["original_title"],
            ["overview"] = Highlight(Truncate(r["overview"] as string, 180), q),
            ["year"] = r["year"], ["releaseDate"] = r["release_date"], ["type"] = r["type"], ["cast"] = r["cast_names"], ["roles"] = r["role_names"]
        }).Cast<object>().ToList();
        return new { items, total, page, size };
    }

    /// <summary>FR-09 列表视图：按每部剧集/电影聚合为一行。
    /// 片名=文件名解析出的片名；命中片名=匹配命中的作品正式片名；状态=该作品下所有文件的汇总状态。</summary>
    public async Task<object> SearchWorksAsync(string q, string type, int? year, string container, string volume,
        string status, string actor, int page, int size, string sort)
    {
        if (page < 1) page = 1;
        if (size < 1) size = 20;
        size = Math.Clamp(size, 1, 100000);
        var args = new List<object>();
        // 媒体检索只展示已完成匹配的作品：必须关联到 works 且文件已确认。
        // 未匹配的 Pending/Unknown 文件属于「待办文件」页，不应出现在本列表。
        var where = new StringBuilder(" WHERE f.match_state='Confirmed' AND w.id IS NOT NULL ");
        void Add(string clause, object value) { where.Append(" AND ").Append(clause.Replace("$p", "$p" + args.Count)); args.Add(value); }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var match = CatalogService.QueryTokens(q);
            if (string.IsNullOrWhiteSpace(match)) match = "\"" + q.Replace("\"", "\"\"") + "\"";
            Add("fts_media MATCH $p", match);
        }
        if (!string.IsNullOrEmpty(type)) Add("w.type=$p", type);
        if (year.HasValue) Add("w.year=$p", year.Value);
        if (!string.IsNullOrEmpty(container)) Add("f.ext=$p", container.ToLowerInvariant());
        if (!string.IsNullOrEmpty(volume)) Add("f.volume_id LIKE $p", "%" + volume + "%");
        if (!string.IsNullOrEmpty(status)) Add("(f.match_state=$p OR f.organize_state=$p)", status);
        if (!string.IsNullOrEmpty(actor))
            Add("EXISTS (SELECT 1 FROM roles r JOIN persons p ON p.id=r.person_id WHERE r.work_id=w.id AND (p.name LIKE $p OR r.role_name LIKE $p))", "%" + actor + "%");

        var from = @" FROM fts_media JOIN media_files f ON f.id=fts_media.media_id
          LEFT JOIN match_records m ON m.media_file_id=f.id AND m.state='Selected'
          LEFT JOIN works w ON w.id=m.work_id ";
        // 先按文件取回命中行（含所属作品），再在内存中按作品聚合，避免 FTS 多行导致分页错乱。
        var rows = await _db.QueryAsync(@"SELECT f.id file_id,f.path,f.match_state,f.organize_state,
          w.id work_id,w.title,w.original_title,w.overview,w.year,w.release_date,w.type,
          (SELECT group_concat(name,'、') FROM (
             SELECT p.name AS name FROM roles r JOIN persons p ON p.id=r.person_id
             WHERE r.work_id=w.id AND TRIM(p.name)<>''
             GROUP BY p.name ORDER BY MIN(r.id))) cast_names,
          (SELECT group_concat(role_name,'、') FROM (
             SELECT r.role_name AS role_name FROM roles r
             WHERE r.work_id=w.id AND TRIM(COALESCE(r.role_name,''))<>''
             GROUP BY r.role_name ORDER BY MIN(r.id))) role_names " + from + where +
          " ORDER BY " + (string.IsNullOrWhiteSpace(q) ? "f.id DESC" : "bm25(fts_media) ASC") + " LIMIT 100000", args.ToArray());

        // 每行对应一部已匹配作品（work_id > 0）；同一作品的多个文件聚合为一行。
        var groups = new List<WorkRow>();
        var byKey = new Dictionary<string, WorkRow>();
        foreach (var r in rows)
        {
            var workId = r["work_id"] == null || r["work_id"] is DBNull ? 0 : Convert.ToInt64(r["work_id"]);
            var fileId = Convert.ToInt64(r["file_id"]);
            var key = workId > 0 ? "w" + workId : "f" + fileId;
            if (!byKey.TryGetValue(key, out var g))
            {
                var parsed = _parser.Parse((string)r["path"]);
                g = new WorkRow
                {
                    Key = key, WorkId = workId,
                    // 片名：从文件名解析；命中片名：匹配到的作品正式片名
                    ParsedTitle = parsed.Candidates.FirstOrDefault() ?? Path.GetFileNameWithoutExtension((string)r["path"]),
                    HitTitle = r["title"] as string ?? "",
                    Overview = r["overview"] as string ?? "",
                    Cast = r["cast_names"] as string ?? "", Roles = r["role_names"] as string ?? "",
                    Year = r["year"], ReleaseDate = r["release_date"] as string ?? "", Type = r["type"] as string ?? ""
                };
                byKey[key] = g; groups.Add(g);
            }
            g.FileCount++;
            var ms = r["match_state"] as string ?? "";
            var os = r["organize_state"] as string ?? "";
            var level = os == "Organized" ? 3 : (ms == "Confirmed" ? 2 : (ms == "Pending" ? 1 : 0));
            if (level > g.StateLevel) g.StateLevel = level;
        }

        groups = sort switch
        {
            "year" => groups.OrderByDescending(g => g.Year is DBNull ? 0 : Convert.ToInt32(g.Year)).ToList(),
            "title" => groups.OrderBy(g => g.HitTitle, StringComparer.OrdinalIgnoreCase).ToList(),
            "updated" => groups.OrderByDescending(g => g.Key).ToList(),
            _ => groups
        };
        var total = groups.Count;
        var paged = groups.Skip((page - 1) * size).Take(size).ToList();
        var posterIds = await _posters.ExistingIdsAsync(paged.Select(g => g.WorkId));
        var items = paged.Select(g => new Dictionary<string, object>
        {
            ["key"] = g.Key,
            ["workId"] = g.WorkId,
            ["hasPoster"] = posterIds.Contains(g.WorkId),
            ["parsedTitle"] = g.ParsedTitle,
            ["hitTitle"] = Highlight(g.HitTitle, q),
            ["overview"] = Highlight(Truncate(g.Overview, 180), q),
            ["cast"] = g.Cast,
            ["roles"] = g.Roles,
            ["year"] = g.Year,
            ["releaseDate"] = g.ReleaseDate,
            ["type"] = g.Type,
            ["status"] = g.StateLevel switch { 3 => "Organized", 2 => "Confirmed", 1 => "Pending", _ => "Unknown" },
            ["fileCount"] = g.FileCount
        }).Cast<object>().ToList();
        return new { items, total, page, size };
    }

    private sealed class WorkRow
    {
        public string Key = "", ParsedTitle = "", HitTitle = "", Overview = "", Cast = "", Roles = "", Type = "";
        public long WorkId;
        public object Year = DBNull.Value;
        public string ReleaseDate = "";
        public int StateLevel, FileCount;
    }

    public async Task<object> SuggestAsync(string field)
    {
        var column = field switch { "actor" => "person_name", "role" => "role_name", _ => "title" };
        return await _db.QueryAsync($"SELECT DISTINCT {column} AS value FROM fts_media WHERE {column}<>'' LIMIT 50");
    }

    private static string Highlight(string text, string q)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(q)) return text ?? "";
        var index = text.IndexOf(q, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return text;
        return text[..index] + "<mark>" + text.Substring(index, q.Length) + "</mark>" + text[(index + q.Length)..];
    }

    private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";
}
