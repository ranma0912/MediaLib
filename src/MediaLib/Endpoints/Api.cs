using System.Text;
using System.Text.Json;
using MediaLib.Auth;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Infrastructure;
using MediaLib.Models;
using MediaLib.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Security.Claims;

namespace MediaLib.Endpoints;

public static class Api
{
    public static IResult Ok(object data, HttpContext ctx) => Results.Json(new
    {
        data,
        traceId = ctx.TraceIdentifier,
        serverTimeUtc = DateTime.UtcNow.ToString("o")
    });

    private static string S(JsonElement e, string k, string def = "") => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;
    private static long L(JsonElement e, string k, long def = 0) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt64(out var n) ? n : def;
    private static bool B(JsonElement e, string k, bool def = false) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
    private static List<long> Ls(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Where(x => x.TryGetInt64(out _)).Select(x => x.GetInt64()).ToList() : new();
    private static Dictionary<string, string> Dict(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object
        ? v.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString()) : new();
    private static async Task<JsonElement> Body(HttpContext ctx)
    {
        try { return await ctx.Request.ReadFromJsonAsync<JsonElement>(); }
        catch { return default; }
    }
    private static string Q(HttpContext ctx, string key, string def = "") => ctx.Request.Query[key].FirstOrDefault() ?? def;
    private static int Qi(HttpContext ctx, string key, int def) => int.TryParse(Q(ctx, key), out var v) ? v : def;

    public static void MapAll(WebApplication app)
    {
        MapAuth(app);
        MapQuery(app);
        MapWorkflow(app);
        MapOps(app);
        MapSystem(app);
    }

    private static void MapSystem(WebApplication app)
    {
        app.MapGet("/api/system/restart-info", (HttpContext ctx, RestartSupervisor supervisor) =>
        {
            ctx.Require("config");
            return Ok(new
            {
                mode = supervisor.Mode,
                serviceName = supervisor.ServiceName,
                pending = false
            }, ctx);
        });

        app.MapPost("/api/system/restart", async (HttpContext ctx, RestartSupervisor supervisor, TaskQueue queue, AuthService auth, IHostApplicationLifetime lifetime) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var force = B(b, "force");

            var active = await queue.CountActiveAsync();
            if (active > 0 && !force)
                throw new AppException("E-STATE", $"当前有 {active} 个任务正在执行，请等待完成后再重启；如确需立即重启请使用强制选项", 409);

            if (!supervisor.TryBegin())
                throw new AppException("E-STATE", "已有重启任务正在执行，请勿重复提交", 409);

            try
            {
                var script = supervisor.Prepare();
                var mode = supervisor.Mode;
                await auth.AuditAsync(ctx, "重启服务", mode, force ? "已调度(强制)" : "已调度");

                // 先启动分离式 helper，再安排本次进程退出，确保响应能正常返回给前端。
                supervisor.Launch(script);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    lifetime.StopApplication();
                });

                return Ok(new
                {
                    scheduled = true,
                    mode,
                    serviceName = supervisor.ServiceName,
                    activeTasks = active,
                    message = "服务正在重启，页面将在恢复后自动刷新"
                }, ctx);
            }
            catch
            {
                supervisor.Reset();
                throw;
            }
        });

        // 应用内自更新：需 config 权限。prepare 仅下载校验不动现有文件；apply 调度进程外 helper 替换并重启；status 供前端轮询。
        app.MapGet("/api/system/update/status", (HttpContext ctx, SelfUpdateService updates) =>
            Ok(updates.GetStatus(), ctx)).AllowAnonymous();
        // 确认更新结果提示：仅把 done/failed 终态收尾为 idle 以清除「需重载」提示，不改程序文件/配置；幂等。
        app.MapPost("/api/system/update/ack", (HttpContext ctx, SelfUpdateService updates) =>
            Ok(updates.Acknowledge(), ctx)).AllowAnonymous();
        app.MapPost("/api/system/update/prepare", async (HttpContext ctx, SelfUpdateService updates, AuthService auth) =>
        {
            ctx.Require("config");
            var status = await updates.PrepareAsync();
            await auth.AuditAsync(ctx, "准备自更新", status.Target, status.Phase);
            return Ok(status, ctx);
        });
        app.MapPost("/api/system/update/apply", async (HttpContext ctx, SelfUpdateService updates, AuthService auth, IHostApplicationLifetime lifetime) =>
        {
            ctx.Require("config");
            var status = await updates.ApplyAsync(lifetime, ctx.User.Identity?.Name ?? "");
            await auth.AuditAsync(ctx, "应用自更新", status.Target, "已调度");
            return Ok(status, ctx);
        });
    }

    private static void MapAuth(WebApplication app)
    {
        app.MapGet("/api/auth/captcha", (HttpContext ctx, LoginSecurityService sec) =>
        {
            ctx.Response.Headers["Cache-Control"] = "no-store";
            return Results.Text(sec.IssueCaptcha(ctx), "image/svg+xml");
        }).AllowAnonymous();

        app.MapPost("/api/auth/login", async (HttpContext ctx, AuthService auth, LoginSecurityService sec) =>
        {
            var b = await Body(ctx);
            var loginName = S(b, "userName");
            var password = S(b, "password");
            Dictionary<string, object> user;
            try
            {
                // 闸门 1：按用户名限速（不区分 IP），每次尝试都计入，含验证码错误与不存在的用户。
                await sec.CheckRateAsync(loginName);
                // 闸门 2：验证码一次性校验。
                sec.ValidateCaptcha(ctx, S(b, "captcha"));
                // 闸门 3：账户锁定期内直接拒绝（即便密码正确）。
                await sec.EnsureNotLockedAsync(loginName);

                user = await auth.VerifyAsync(loginName, password);
                if (user == null)
                {
                    // 仅真实用户的密码错误计入连续失败（用户不存在/验证码错误不计，避免被他人锁号）。
                    if (await auth.ExistsAsync(loginName)) await sec.RecordPasswordFailureAsync(loginName);
                    throw new AppException("E-AUTH", "用户名或密码错误", 401);
                }
            }
            catch (AppException ex)
            {
                try { await auth.AuditAsync(ctx, "登录", loginName, "拒绝：" + ex.Message); }
                catch (Exception auditEx) { app.Logger.LogWarning(auditEx, "登录拒绝审计写入失败"); }
                throw;
            }

            await sec.ClearFailuresAsync((string)user["user_name"]);
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, (string)user["user_name"]),
                new("role", (string)user["role"]),
                new("display", user["display_name"] as string ?? (string)user["user_name"])
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7) });
            await auth.AuditAsync(ctx, "登录", (string)user["user_name"], "成功");
            return Ok(new
            {
                authenticated = true,
                user = (string)user["user_name"],
                userName = (string)user["user_name"],
                role = (string)user["role"],
                display = user["display_name"],
                mustChangePassword = Convert.ToInt32(user["must_change_password"] ?? 0) == 1
            }, ctx);
        }).AllowAnonymous();

        app.MapPost("/api/auth/change-password", async (HttpContext ctx, AuthService auth) =>
        {
            ctx.Require("view");
            var b = await Body(ctx);
            var name = ctx.User.Identity?.Name ?? "";
            var ok = await auth.ChangePasswordAsync(name, S(b, "oldPassword"), S(b, "newPassword"));
            if (!ok) throw new AppException("E-AUTH", "原密码错误，或新密码不满足强度要求（至少 12 位且不同于默认口令/用户名）", 400);
            await auth.AuditAsync(ctx, "修改密码", name, "成功");
            return Ok(new { changed = true }, ctx);
        });

        // 首次登录专用改密：只返回一次性凭据文件路径，不向前端暴露任何口令内容
        app.MapGet("/api/auth/initial-credential", (HttpContext ctx) => Ok(new
        {
            available = AuthService.HasInitialCredential(),
            path = AuthService.InitialCredentialRelativePath
        }, ctx)).AllowAnonymous();

        app.MapPost("/api/auth/force-change-password", async (HttpContext ctx, AuthService auth) =>
        {
            ctx.Require("view");
            var name = ctx.User.Identity?.Name ?? "";
            var b = await Body(ctx);
            var newPassword = S(b, "newPassword");
            var invalid = AuthService.ValidatePassword(newPassword, name);
            if (invalid != null) throw new AppException("E-AUTH", invalid, 400);
            if (!await auth.ForceChangePasswordAsync(name, newPassword))
                throw new AppException("E-AUTH", "当前状态不允许强制改密", 403);
            await auth.AuditAsync(ctx, "首次改密", name, "成功");
            return Ok(new { changed = true }, ctx);
        });

        app.MapPost("/api/auth/logout", async (HttpContext ctx, AuthService auth) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Ok(new { loggedOut = true }, ctx);
        });

        app.MapGet("/api/auth/status", async (HttpContext ctx, AuthService auth) => Ok(new
        {
            authenticated = ctx.User.Identity?.IsAuthenticated ?? false,
            user = ctx.User.Identity?.Name ?? "",
            role = ctx.User.Role(),
            display = ctx.User.Display(),
            mustChangePassword = await auth.NeedsPasswordChangeAsync(ctx.User.Identity?.Name)
        }, ctx)).AllowAnonymous();

        app.MapGet("/api/roles", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("config");
            return Ok(await db.QueryAsync("SELECT id,user_name,role,display_name FROM app_users ORDER BY id"), ctx);
        });
        app.MapPut("/api/roles", async (HttpContext ctx, Db db, AuthService auth) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            await db.ExecuteAsync("UPDATE app_users SET role=$p0 WHERE id=$p1", S(b, "role"), L(b, "id"));
            await auth.AuditAsync(ctx, "角色分配", S(b, "role"), "成功");
            return Ok(new { updated = true }, ctx);
        });
        app.MapPost("/api/users", async (HttpContext ctx, AuthService auth) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var ok = await auth.CreateUserAsync(S(b, "userName"), S(b, "password"), S(b, "role", "R1"), S(b, "display"));
            await auth.AuditAsync(ctx, "创建用户", S(b, "userName"), ok ? "成功" : "已存在");
            return Ok(new { created = ok }, ctx);
        });
        // 关键操作审计：服务端按时间(from/to)、用户、动作、对象(target)、结果筛选 + 分页。
        // at 为 UTC "o" 格式定长字符串，可直接字典序比较；from 为含起算点，to 为次日零点（不含）。
        // 文本条件统一用 instr(lower(...)) 做包含匹配，避免 LIKE 通配符被当成查询语法。
        app.MapGet("/api/audit", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("audit");
            var where = new List<string>();
            var args = new List<object>();

            var from = Q(ctx, "from").Trim();
            var to = Q(ctx, "to").Trim();
            if (from.Length > 0) { where.Add($"at >= $p{args.Count}"); args.Add(from); }
            if (to.Length > 0) { where.Add($"at < $p{args.Count}"); args.Add(to); }

            void Contains(string column, string key)
            {
                var val = Q(ctx, key).Trim();
                if (val.Length == 0) return;
                where.Add($"instr(lower({column}), lower($p{args.Count})) > 0");
                args.Add(val);
            }
            Contains("user", "user");
            Contains("action", "action");
            Contains("target", "target");
            Contains("result", "result");

            var filter = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
            var page = Math.Max(1, Qi(ctx, "page", 1));
            var size = Math.Clamp(Qi(ctx, "size", 30), 1, 100000);
            var total = await db.CountAsync("SELECT COUNT(*) FROM audit_logs" + filter, args.ToArray());
            args.Add(size);
            args.Add((page - 1) * size);
            var items = await db.QueryAsync(
                "SELECT id,user,action,target,result,at FROM audit_logs" + filter +
                $" ORDER BY at DESC, id DESC LIMIT $p{args.Count - 2} OFFSET $p{args.Count - 1}",
                args.ToArray());
            return Ok(new { items, total, page, size }, ctx);
        });
    }

    private static void MapQuery(WebApplication app)
    {
        app.MapGet("/api/dashboard", async (HttpContext ctx, MaintenanceService maintenance, WatchService watch, TaskQueue queue, Db db, ResourceMonitor resources, UnifiedLogService unifiedLogs) =>
        {
            ctx.Require("view");
            var health = await maintenance.HealthAsync();
            return Ok(new
            {
                health,
                watchers = watch.Health(),
                activeTasks = await queue.CountActiveAsync(),
                // 只展示最严重错误（Error/Critical），带统一 id 供点击跳转到日志中心定位
                recentAlerts = await unifiedLogs.SevereAsync(10),
                resources = resources.Sample(),
                compliance = new
                {
                    statement = "本产品使用 TMDB API，但未经 TMDB 认可或认证。",
                    logoLink = "https://www.themoviedb.org"
                }
            }, ctx);
        });

        app.MapGet("/api/search", async (HttpContext ctx, SearchService search) =>
        {
            ctx.Require("view");
            return Ok(await search.SearchAsync(Q(ctx, "q"), Q(ctx, "type"),
                int.TryParse(Q(ctx, "year"), out var y) ? y : null, Q(ctx, "container"), Q(ctx, "volume"),
                Q(ctx, "status"), Q(ctx, "actor"), Qi(ctx, "page", 1), Qi(ctx, "size", 20), Q(ctx, "sort", "relevance")), ctx);
        });
        app.MapGet("/api/search/works", async (HttpContext ctx, SearchService search) =>
        {
            ctx.Require("view");
            return Ok(await search.SearchWorksAsync(Q(ctx, "q"), Q(ctx, "type"),
                int.TryParse(Q(ctx, "year"), out var y) ? y : null, Q(ctx, "container"), Q(ctx, "volume"),
                Q(ctx, "status"), Q(ctx, "actor"), Qi(ctx, "page", 1), Qi(ctx, "size", 20), Q(ctx, "sort", "relevance")), ctx);
        });
        app.MapGet("/api/search/suggest", async (HttpContext ctx, SearchService search) =>
        {
            ctx.Require("view");
            return Ok(await search.SuggestAsync(Q(ctx, "field", "title")), ctx);
        });
        app.MapGet("/api/search/export", async (HttpContext ctx, SearchService search) =>
        {
            ctx.Require("export");
            var data = await search.SearchAsync(Q(ctx, "q"), Q(ctx, "type"), null, Q(ctx, "container"), Q(ctx, "volume"),
                Q(ctx, "status"), Q(ctx, "actor"), 1, 100, "title");
            ctx.Response.Headers["Content-Disposition"] = "attachment; filename=search-result.json";
            return Results.Json(data);
        });

        app.MapGet("/api/files", async (HttpContext ctx, Db db, ParserService parser) =>
        {
            ctx.Require("view");
            var root = Q(ctx, "root"); var state = Q(ctx, "state"); var q = Q(ctx, "q").Trim();
            var page = Math.Max(1, Qi(ctx, "page", 1));
            var size = Math.Clamp(Qi(ctx, "size", 30), 1, 100000);
            // 服务端分页：先按条件统计总数，再只对当前页行做文件名解析，避免全表解析与大 JSON 传输。
            // q 同时覆盖源文件路径与文件名（文件名是路径末段）；LIKE 通配符转义，避免用户输入被当成模式。
            static string Like(string s) => "%" + s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var args = new List<object>();
            var where = new StringBuilder(" WHERE 1=1 ");
            void Add(string clause, object value) { where.Append(" AND ").Append(clause.Replace("$p", "$p" + args.Count)); args.Add(value); }
            if (!string.IsNullOrEmpty(root)) Add("path LIKE $p ESCAPE '\\'", root.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
            if (!string.IsNullOrEmpty(state)) Add("scan_state=$p", state);
            if (!string.IsNullOrEmpty(q)) Add("path LIKE $p ESCAPE '\\'", Like(q));
            var total = await db.CountAsync("SELECT COUNT(*) FROM media_files" + where, args.ToArray());
            var listArgs = new List<object>(args) { size, (page - 1) * size };
            var rows = await db.QueryAsync(@"SELECT * FROM media_files" + where +
              " ORDER BY id DESC LIMIT $p" + args.Count + " OFFSET $p" + (args.Count + 1), listArgs.ToArray());
            var data = rows.Select(f =>
            {
                var p = parser.Parse((string)f["path"]);
                var d = new Dictionary<string, object>(f, StringComparer.OrdinalIgnoreCase)
                {
                    ["parsed_title"] = p.Candidates.FirstOrDefault() ?? "",
                    ["parsed_season"] = p.Season,
                    ["parsed_episode"] = p.Episode,
                    ["parsed_type"] = p.Type
                };
                return d;
            }).ToList();
            return Ok(new { items = data, total, page, size }, ctx);
        });
        app.MapGet("/api/files/{id:long}", async (long id, HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            var f = await db.FirstAsync("SELECT * FROM media_files WHERE id=$p0", id);
            if (f == null) throw new AppException("E-FILE", "文件不存在", 404);
            return Ok(f, ctx);
        });
        app.MapGet("/api/files/{id:long}/match", async (long id, HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync(@"SELECT m.*,w.title,w.original_title,w.overview,w.year,w.type
              FROM match_records m LEFT JOIN works w ON w.id=m.work_id WHERE m.media_file_id=$p0 ORDER BY m.confidence DESC", id), ctx);
        });
        app.MapGet("/api/works", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync("SELECT * FROM works ORDER BY id DESC LIMIT $p0", Qi(ctx, "size", 50)), ctx);
        });
        // 单作品档案详情：供媒体检索列表点击后弹出的详情框加载完整字段（含入库封面标记）。
        app.MapGet("/api/works/{id:long}", async (long id, HttpContext ctx, Db db, PosterService posters) =>
        {
            ctx.Require("view");
            var rows = await db.QueryAsync("SELECT * FROM works WHERE id=$p0", id);
            if (rows.Count == 0) throw new AppException("E-WORK", "作品档案不存在", 404);
            rows[0]["hasPoster"] = (await posters.ExistingIdsAsync([id])).Count > 0;
            return Ok(rows[0], ctx);
        });
        app.MapGet("/api/works/{id:long}/episodes", async (long id, HttpContext ctx, Db db, ParserService parser) =>
        {
            ctx.Require("view");
            var eps = await db.QueryAsync("SELECT * FROM episodes WHERE work_id=$p0 ORDER BY season_no,episode_no", id);
            // 已整理文件按原始扫描文件名解析季/集（与整理链路同一 ParserService），落盘路径取 organize_target。
            var files = await db.QueryAsync(@"SELECT f.path,f.organize_target,f.organize_op,f.organized_at
                FROM media_files f
                WHERE f.flow_stage='Organized' AND f.organize_state='Organized'
                  AND EXISTS (SELECT 1 FROM match_records m WHERE m.media_file_id=f.id AND m.state='Selected' AND m.work_id=$p0)
                ORDER BY f.organized_at,f.id", id);
            var byEp = new Dictionary<(int Season, double Episode), List<object>>();
            foreach (var f in files)
            {
                var parsed = parser.Parse(f["path"] as string ?? "");
                if (!parsed.Episode.HasValue) continue;
                var key = (parsed.Season ?? 1, parsed.Episode.Value);
                if (!byEp.TryGetValue(key, out var list)) byEp[key] = list = new List<object>();
                var full = f["organize_target"] as string;
                if (string.IsNullOrWhiteSpace(full)) full = f["path"] as string ?? "";
                list.Add(new { path = full, file_name = Path.GetFileName(full), organize_op = f["organize_op"], organized_at = f["organized_at"] });
            }
            foreach (var e in eps)
            {
                var list = new List<object>();
                if (e["season_no"] != null && e["episode_no"] != null &&
                    byEp.TryGetValue((Convert.ToInt32(e["season_no"]), Convert.ToDouble(e["episode_no"])), out var found))
                    list = found;
                e["organized_files"] = list;
            }
            return Ok(eps, ctx);
        });
        app.MapGet("/api/works/{id:long}/cast", async (long id, HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync(@"SELECT p.name,r.role_name,p.external_id FROM roles r JOIN persons p ON p.id=r.person_id
              WHERE r.work_id=$p0 AND TRIM(p.name)<>'' AND TRIM(COALESCE(r.role_name,''))<>''
              GROUP BY p.name,r.role_name ORDER BY MIN(r.id)", id), ctx);
        });
        // 检索关键词对照缓存：取代旧的来源缓存管理接口，旧 /api/caches 已废弃。
        app.MapGet("/api/keyword-cache", async (HttpContext ctx, KeywordIndexService keywords) =>
        {
            ctx.Require("view");
            return Ok(await keywords.ListAsync(Qi(ctx, "size", 100000)), ctx);
        });
        app.MapDelete("/api/keyword-cache/{id:long}", async (long id, HttpContext ctx, KeywordIndexService keywords) =>
        {
            ctx.Require("config");
            return Ok(new { deleted = await keywords.DeleteAsync(id) }, ctx);
        });
        app.MapPost("/api/keyword-cache/clear", async (HttpContext ctx, KeywordIndexService keywords) =>
        {
            ctx.Require("config");
            return Ok(new { deleted = await keywords.ClearAsync() }, ctx);
        });
        app.MapPost("/api/keyword-cache/purge", async (HttpContext ctx, KeywordIndexService keywords) =>
        {
            ctx.Require("config");
            return Ok(new { deleted = await keywords.PurgeExpiredAsync() }, ctx);
        });
    }

    private static void MapWorkflow(WebApplication app)
    {
        app.MapPost("/api/scans", async (HttpContext ctx, TaskQueue queue, ScanService scan, AutoMatchQueue auto) =>
        {
            ctx.Require("organize");
            var b = await Body(ctx);
            var incremental = B(b, "incremental", true);
            var clear = B(b, "clear", false);
            // 用户名在回调外取（后台任务内不能捕获 HttpContext）；扫描完成后只对本次新增/变更文件入队自动匹配
            var user = ctx.User.Identity.Name;
            var id = await queue.EnqueueAsync("Scan", async (c, ct) =>
            {
                var report = await scan.ScanAsync(incremental, c, ct, clear);
                if (report.TryGetValue("touchedIds", out var raw) && raw is List<long> ids && ids.Count > 0)
                    await auto.EnqueueAsync(user ?? "system", ids);
            }, user, clear ? "scan-full-rebuild" : "scan");
            return Ok(new { taskId = id }, ctx);
        });
        app.MapGet("/api/scan-reports", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync("SELECT * FROM task_logs WHERE task_type='Scan' ORDER BY id DESC LIMIT $p0", Math.Clamp(Qi(ctx, "size", 100000), 1, 1000000)), ctx);
        });

        app.MapGet("/api/matches/pending", async (HttpContext ctx, MatchService matches) =>
        {
            ctx.Require("view");
            return Ok(await matches.PendingAsync(Qi(ctx, "page", 1), Qi(ctx, "size", 50)), ctx);
        });
        app.MapPost("/api/matches/search", async (HttpContext ctx, MatchService matches, ConfigService cfg) =>
        {
            ctx.Require("match");
            var b = await Body(ctx);
            var fileId = L(b, "fileId");
            var title = S(b, "title");
            var items = await matches.SearchForFileAsync(fileId, title, ctx.RequestAborted);
            // 诊断信息如实展示本次实际用于检索的名称：自动解析时为文件名规则结果，
            // 人工输入（检索旁路）时为输入值本身；只读且不改变检索结果；match 权限(R2/R4)均可见。
            var trace = await matches.TraceAsync(fileId, title);
            return Ok(new { candidates = items, trace }, ctx);
        });
        // 封面小图同源代理：浏览器不必直连外部图床；只允许白名单主机，避免 SSRF。
        app.MapGet("/api/matches/poster", async (HttpContext ctx, IHttpClientFactory factory) =>
        {
            ctx.Require("view");
            string[] allowed = { "image.tmdb.org", "cdn.anidb.net", "img7.anidb.net", "anidb.net" };
            if (!Uri.TryCreate(Q(ctx, "url"), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                !allowed.Contains(uri.Host.ToLowerInvariant()))
                return Results.BadRequest();
            try
            {
                // TMDB 走配置代理的具名客户端；AniDB 图床走默认客户端。
                var client = uri.Host.Equals("image.tmdb.org", StringComparison.OrdinalIgnoreCase)
                    ? factory.CreateClient("tmdb") : factory.CreateClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!res.IsSuccessStatusCode) return Results.StatusCode(502);
                // 跟随跳转后再次校验主机，防止白名单域名跳转到内网地址。
                var final = res.RequestMessage?.RequestUri;
                if (final == null || !allowed.Contains(final.Host.ToLowerInvariant())) return Results.BadRequest();
                var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
                ctx.Response.Headers.CacheControl = "public, max-age=86400";
                return Results.Bytes(bytes, res.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
            }
            catch { return Results.StatusCode(502); }
        });
        // 已确认作品封面：从 work_posters 读取入库 BLOB，不再依赖外部图床。
        app.MapGet("/api/search/poster", async (HttpContext ctx, PosterService posters) =>
        {
            ctx.Require("view");
            var id = Qi(ctx, "workId", 0);
            if (id <= 0) return Results.BadRequest();
            var data = await posters.ReadAsync(id);
            if (data == null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Bytes(data.Value.bytes, data.Value.contentType);
        });
        app.MapPost("/api/matches/auto", async (HttpContext ctx, AutoMatchQueue auto) =>
        {
            // 全自动链路会在确认后直接物理落盘（渲染路径+冲突校验+执行整理），因此需要 match + organize 双权限，
            // 避免把物理整理能力下放给仅有匹配权限的账号。
            ctx.Require("match");
            ctx.Require("organize");
            // 入队到专用后台队列独立执行，HTTP 立即返回 taskId；进度经 SignalR 推送，可用 /api/matches/auto/status 轮询。
            var (taskId, created) = await auto.EnqueueAsync(ctx.User.Identity.Name);
            return Ok(new { taskId, created }, ctx);
        });
        app.MapGet("/api/matches/auto/status", async (HttpContext ctx, AutoMatchQueue auto) =>
        {
            ctx.Require("view");
            var id = Q(ctx, "taskId");
            if (string.IsNullOrWhiteSpace(id)) throw new AppException("E-PARAM", "缺少 taskId", 400);
            var status = await auto.StatusAsync(id);
            if (status == null) throw new AppException("E-FILE", "任务不存在", 404);
            return Ok(status, ctx);
        });
        app.MapPost("/api/matches/auto/cancel", async (HttpContext ctx, AutoMatchQueue auto) =>
        {
            ctx.Require("match");
            var b = await Body(ctx);
            var id = S(b, "taskId");
            if (string.IsNullOrWhiteSpace(id)) throw new AppException("E-PARAM", "缺少 taskId", 400);
            return Ok(new { cancelled = await auto.CancelAsync(id) }, ctx);
        });
        // 手动确认即整理：确认入库后把该文件入队直接整理落盘；整理成功再联动同名待确认文件。
        // 返回 taskId 供前端跟踪进度；自动检索链路与目录监控链路仍走各自的确认后整理，不经过此端点。
        app.MapPost("/api/matches/{id:long}/confirm", async (long id, HttpContext ctx, MatchService matches, AuthService auth,
            ConfirmOrganizeFlow flow, TaskQueue queue) =>
        {
            ctx.Require("match");
            var b = await Body(ctx);
            var user = ctx.User.Identity.Name;
            var keyword = S(b, "keyword");
            var result = await matches.ConfirmAsync(id, Dict(b, "edits"), user, keyword);
            await auth.AuditAsync(ctx, "匹配确认", id.ToString(), "成功");
            var workId = Convert.ToInt64(result.GetType().GetProperty("workId")?.GetValue(result) ?? 0);
            var fileId = Convert.ToInt64(result.GetType().GetProperty("mediaFileId")?.GetValue(result) ?? 0);
            if (!Permissions.Can(ctx.User.Role(), "organize"))
                return Ok(new { result, taskId = "", note = "已确认入库；当前角色无整理权限，未自动整理" }, ctx);
            var taskId = await queue.EnqueueAsync("Reorganize",
                (c, ct) => flow.OrganizeAndFollowAsync(fileId, workId, user, c, ct), user, "confirm:" + fileId);
            return Ok(new { result, taskId }, ctx);
        });
        app.MapPost("/api/matches/{id:long}/ignore", async (long id, HttpContext ctx, MatchService matches) =>
        {
            ctx.Require("match");
            return Ok(new { ignored = await matches.IgnoreAsync(id) }, ctx);
        });
        // 批量/单个跳过：将待办文件标记为 Skipped，不做入库。body: { fileIds: number[] }
        app.MapPost("/api/matches/skip", async (HttpContext ctx, MatchService matches) =>
        {
            ctx.Require("match");
            var b = await Body(ctx);
            var ids = Ls(b, "fileIds");
            var skipped = await matches.SkipFilesAsync(ids, ctx.User.Identity.Name);
            return Ok(new { skipped, requested = ids.Count }, ctx);
        });
        // 流程节点概览：三段式（Pending→Confirmed→Organized）+ 跳过旁支，节点互斥，合计为全部文件
        app.MapGet("/api/flow/stages", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            var rows = await db.QueryAsync(@"SELECT flow_stage AS stage,COUNT(*) AS count FROM media_files GROUP BY flow_stage");
            var counts = rows.ToDictionary(r => (string)r["stage"], r => Convert.ToInt64(r["count"]));
            long C(string s) => counts.TryGetValue(s, out var v) ? v : 0L;
            // 历史库残留的 Planned 记录计入已确认（启动时已归位，此处兜底展示）
            var confirmedCount = C(FlowService.Confirmed) + C(FlowService.Planned);
            return Ok(new
            {
                stages = new[]
                {
                    new { key = FlowService.Pending, label = "匹配待办", count = C(FlowService.Pending) },
                    new { key = FlowService.Confirmed, label = "已确认", count = confirmedCount },
                    new { key = FlowService.Organized, label = "已整理", count = C(FlowService.Organized) },
                    new { key = FlowService.Skipped, label = "已跳过", count = C(FlowService.Skipped) }
                }
            }, ctx);
        });
        // 按节点列出文件（含命中片名），供逐节点展示
        app.MapGet("/api/flow/files", async (HttpContext ctx, FlowService flow) =>
        {
            ctx.Require("view");
            return Ok(await flow.ListStageAsync(Q(ctx, "stage", FlowService.Pending), Qi(ctx, "page", 1), Qi(ctx, "size", 50)), ctx);
        });
        // 已确认待整理文件列表（未整理），供匹配页直接整理勾选
        app.MapGet("/api/matches/confirmed", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync(@"SELECT f.id,f.path,f.match_state,f.organize_state,
                (SELECT title FROM match_records m JOIN works w ON w.id=m.work_id
                 WHERE m.media_file_id=f.id AND m.state='Selected' LIMIT 1) hit_title
                FROM media_files f WHERE f.match_state='Confirmed' AND COALESCE(f.organize_state,'None')<>'Organized'
                ORDER BY f.id"), ctx);
        });
        // 已整理落盘文件清单：展示扫描源文件、上次落盘目标、整理方式与落盘时间，供重整理勾选
        app.MapGet("/api/matches/organized", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync(@"SELECT f.id,f.path source_path,f.organize_target target_path,
                f.organize_op organize_op,f.organized_at organized_at,w.id work_id,w.title hit_title
                FROM media_files f
                LEFT JOIN match_records m ON m.media_file_id=f.id AND m.state='Selected'
                LEFT JOIN works w ON w.id=m.work_id
                WHERE f.flow_stage='Organized' AND f.organize_state='Organized'
                ORDER BY COALESCE(f.organized_at,f.updated_at) DESC,f.id DESC"), ctx);
        });
        app.MapPost("/api/organize/reassign", async (HttpContext ctx, TaskQueue queue, ReassignOrganizeService reassign) =>
        {
            ctx.Require("match");
            ctx.Require("organize");
            var b = await Body(ctx);
            var ids = Ls(b, "fileIds");
            if (ids.Count == 0) throw new AppException("E-PARAM", "fileIds 不能为空", 400);
            if (ids.Count > 10000) throw new AppException("E-PARAM", "单次重整理最多 10000 个文件", 400);
            var recordId = L(b, "recordId");
            if (recordId <= 0) throw new AppException("E-PARAM", "请先检索并选择新作品", 400);
            var edits = Dict(b, "edits");
            var keyword = S(b, "keyword");
            var user = ctx.User.Identity.Name;
            var taskId = await queue.EnqueueAsync("Reorganize",
                (c, ct) => reassign.ReassignAndOrganizeAsync(ids, recordId, edits, user, keyword, c, ct), user,
                "reassign:" + string.Join(",", ids));
            return Ok(new { taskId, requested = ids.Count }, ctx);
        });
        app.MapPost("/api/matches/{id:long}/retry", async (long id, HttpContext ctx, Db db, MatchService matches, ConfigService cfg) =>
        {
            ctx.Require("match");
            var row = await db.FirstAsync("SELECT media_file_id FROM match_records WHERE id=$p0", id);
            if (row == null) throw new AppException("E-FILE", "记录不存在", 404);
            var items = await matches.SearchForFileAsync(Convert.ToInt64(row["media_file_id"]), null, ctx.RequestAborted);
            return Ok(new { candidates = items }, ctx);
        });

        app.MapGet("/api/plans", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync("SELECT * FROM plan_sets ORDER BY id DESC LIMIT $p0", Math.Clamp(Qi(ctx, "size", 100000), 1, 1000000)), ctx);
        });
        app.MapGet("/api/plans/confirmed", async (HttpContext ctx, PlanService plans) =>
        {
            ctx.Require("view");
            return Ok(await plans.ListConfirmedAsync(Q(ctx, "template", "series"), Qi(ctx, "page", 1), Qi(ctx, "size", 20)), ctx);
        });
        app.MapGet("/api/plans/{id:long}", async (long id, HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(new
            {
                planSetId = id,
                items = await db.QueryAsync("SELECT * FROM reorganize_plans WHERE plan_set_id=$p0", id),
                set = await db.FirstAsync("SELECT * FROM plan_sets WHERE id=$p0", id)
            }, ctx);
        });
        // 直接整理：已确认文件渲染路径 → 冲突校验 → 执行互斥落盘，不经预演/批次确认，无回退。
        // 入队异步执行，HTTP 立即返回 taskId；进度经 SignalR 推送，可用 /api/tasks 轮询。
        app.MapPost("/api/organize/direct", async (HttpContext ctx, TaskQueue queue, OrganizeService organize) =>
        {
            ctx.Require("organize");
            var b = await Body(ctx);
            var ids = Ls(b, "fileIds");
            if (ids.Count == 0) throw new AppException("E-PATH", "fileIds 不能为空", 400);
            if (ids.Count > 10000) throw new AppException("E-PATH", "单次整理最多 10000 个文件", 400);
            var strategy = S(b, "strategy");
            var user = ctx.User.Identity.Name;
            var taskId = await queue.EnqueueAsync("Reorganize",
                (c, ct) => organize.OrganizeDirectAsync(ids, strategy, "manual", user, c, ct), user, string.Join(",", ids));
            return Ok(new { taskId, requested = ids.Count }, ctx);
        });

        // 批次历史只读查询（保留供审计/追溯；不再有撤销与重试入口）
        app.MapGet("/api/batches", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(await db.QueryAsync("SELECT * FROM operation_batches ORDER BY id DESC LIMIT $p0", Math.Clamp(Qi(ctx, "size", 100000), 1, 1000000)), ctx);
        });
        app.MapGet("/api/batches/{id:long}", async (long id, HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(new
            {
                batch = await db.FirstAsync("SELECT * FROM operation_batches WHERE id=$p0", id),
                items = await db.QueryAsync("SELECT * FROM reorganize_plans WHERE batch_id=$p0", id)
            }, ctx);
        });

        app.MapGet("/api/tasks", async (HttpContext ctx, TaskQueue queue) =>
        {
            ctx.Require("view");
            return Ok(await queue.ListAsync(Q(ctx, "state"), Qi(ctx, "page", 1), Qi(ctx, "size", 50)), ctx);
        });
        app.MapPost("/api/tasks/{id}/cancel", async (string id, HttpContext ctx, TaskQueue queue) =>
        {
            ctx.Require("organize");
            return Ok(new { cancelled = await queue.CancelAsync(id) }, ctx);
        });
        app.MapPost("/api/tasks/{id}/pause", async (string id, HttpContext ctx, TaskQueue queue) =>
        {
            ctx.Require("organize");
            await queue.PauseAsync(id); return Ok(new { paused = true }, ctx);
        });
        app.MapPost("/api/tasks/{id}/resume", async (string id, HttpContext ctx, TaskQueue queue) =>
        {
            ctx.Require("organize");
            await queue.ResumeAsync(id); return Ok(new { resumed = true }, ctx);
        });
    }

    private static void MapOps(WebApplication app)
    {
        app.MapGet("/api/watch/events", async (HttpContext ctx, WatchService watch) =>
        {
            ctx.Require("view");
            return Ok(await watch.EventsAsync(Q(ctx, "state"), Qi(ctx, "page", 1), Qi(ctx, "size", 50)), ctx);
        });
        app.MapGet("/api/watch/health", (HttpContext ctx, WatchService watch) =>
        {
            ctx.Require("view");
            return Ok(watch.Health(), ctx);
        });
        app.MapGet("/api/watch/suppressed", (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            return Ok(Array.Empty<object>(), ctx);
        });
        app.MapPost("/api/watch/reconcile", async (HttpContext ctx, TaskQueue queue, ScanService scan) =>
        {
            ctx.Require("watch");
            var id = await queue.EnqueueAsync("Maintenance", (c, ct) => scan.ScanAsync(true, c, ct), ctx.User.Identity.Name, "manual-reconcile");
            return Ok(new { taskId = id }, ctx);
        });
        app.MapPost("/api/watch/roots/{id}/start", async (string id, HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("watch");
            await cfg.UpdateAsync(new() { new("watch", "enabled", "true", "Bool") }, ctx.User.Identity.Name);
            return Ok(new { enabled = true }, ctx);
        });
        app.MapPost("/api/watch/roots/{id}/stop", async (string id, HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("watch");
            await cfg.UpdateAsync(new() { new("watch", "enabled", "false", "Bool") }, ctx.User.Identity.Name);
            return Ok(new { enabled = false }, ctx);
        });
        app.MapPost("/api/watch/roots/{id}/rebuild", async (string id, HttpContext ctx, TaskQueue queue, ScanService scan) =>
        {
            ctx.Require("watch");
            var taskId = await queue.EnqueueAsync("Maintenance", (c, ct) => scan.ScanAsync(true, c, ct), ctx.User.Identity.Name, "watch-rebuild");
            return Ok(new { taskId }, ctx);
        });

        // 统一日志：任务日志 + 后端运行日志合并为单一按时间倒序数据源。
        // 支持时间(from/to)、级别(level)、分类(category)、概要(keyword)筛选；
        // focus 传入条目 id 时自动定位到其所在页并标记 focused，供仪表板跳转。
        app.MapGet("/api/logs/unified", async (HttpContext ctx, UnifiedLogService logs) =>
        {
            ctx.Require("view");
            return Ok(await logs.QueryAsync(
                Qi(ctx, "page", 1), Qi(ctx, "size", 30),
                Q(ctx, "level"), Q(ctx, "category"), Q(ctx, "q"),
                Q(ctx, "from"), Q(ctx, "to"), Q(ctx, "focus"), Q(ctx, "source")), ctx);
        });
        app.MapGet("/api/logs/unified/detail", async (HttpContext ctx, UnifiedLogService logs) =>
        {
            ctx.Require("view");
            var item = await logs.DetailAsync(Q(ctx, "id"));
            return item == null ? Results.NotFound(new { error = "日志条目不存在" }) : Ok(item, ctx);
        });

        // 任务日志：服务端分页，按日志时间倒序；第一页即最近 size 条，避免一次性拉取全表。
        app.MapGet("/api/logs", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("view");
            var level = Q(ctx, "level");
            var errorCode = Q(ctx, "errorCode");
            var page = Math.Max(1, Qi(ctx, "page", 1));
            var size = Math.Clamp(Qi(ctx, "size", 30), 1, 200);
            const string where = " WHERE ($p0='' OR level=$p0) AND ($p1='' OR error_code=$p1)";
            var total = await db.CountAsync("SELECT COUNT(*) FROM task_logs" + where, level, errorCode);
            var rows = await db.QueryAsync("SELECT * FROM task_logs" + where +
              " ORDER BY created_at DESC, id DESC LIMIT $p2 OFFSET $p3",
              level, errorCode, size, (page - 1) * size);
            return Ok(new { items = rows, total, page, size }, ctx);
        });
        // 后端运行日志：读取按日分割的 .log 文本文件，跨文件按时间倒序分页。
        app.MapGet("/api/logs/runtime", async (HttpContext ctx, RuntimeLogService runtime) =>
        {
            ctx.Require("view");
            var page = Math.Max(1, Qi(ctx, "page", 1));
            var size = Math.Clamp(Qi(ctx, "size", 30), 1, 200);
            var r = await runtime.QueryAsync(page, size, Q(ctx, "level"), Q(ctx, "q"));
            return Ok(new { items = r.Items, total = r.Total, page, size }, ctx);
        });
        app.MapGet("/api/logs/export", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("export");
            ctx.Response.Headers["Content-Disposition"] = "attachment; filename=task-logs.json";
            return Results.Json(await db.QueryAsync("SELECT * FROM task_logs ORDER BY id DESC LIMIT 5000"));
        });

        // 旧的「缓存与维护」页面及其手动维护接口已整体下线；后台自动备份、保留期清理、封面补抓仍按配置静默运行。

        app.MapGet("/api/config", (HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("config");
            return Ok(new { version = cfg.Current.Version, items = cfg.List(), pendingRestart = cfg.HasPendingRestart }, ctx);
        });
        app.MapPut("/api/config", async (HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var items = new List<ConfigItem>();
            foreach (var p in b.EnumerateObject())
            {
                var parts = p.Name.Split('.', 2);
                if (parts.Length != 2) continue;
                // 按 Definitions 补齐 ValueType/IsCredential，否则 ConfigValidator 会因默认 String
                // 跳过 Int 范围、Bool、Json 校验（数值越界等脏数据被静默写入）。
                var def = ConfigService.Definitions.FirstOrDefault(d => d.Group == parts[0] && d.Key == parts[1]);
                items.Add(new ConfigItem(parts[0], parts[1], p.Value.ToString(),
                    def?.ValueType ?? "String", def?.RequiresRestart ?? false, def?.IsCredential ?? false));
            }
            // 写库前逐项校验：任一配置不合规则整批拒绝，避免脏数据静默生效。
            var issues = ConfigValidator.ValidateAll(items);
            if (issues.Count > 0)
                throw new AppException("E-CONFIG",
                    "配置未保存：" + string.Join("；", issues.Select(i => $"{i.Key} {i.Message}")), 422);
            var n = await cfg.UpdateAsync(items, ctx.User.Identity.Name);
            return Ok(new { updated = n, version = cfg.Current.Version }, ctx);
        });

        // 通用配置校验：前端保存前逐项调用，错误定位到具体 key。
        app.MapPost("/api/config/validate", async (HttpContext ctx) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var items = new List<ConfigItem>();
            foreach (var p in b.EnumerateObject())
            {
                var parts = p.Name.Split('.', 2);
                if (parts.Length != 2) continue;
                // 与 PUT /api/config 同构：按 Definitions 补齐 ValueType，保证预校验与写库校验一致。
                var def = ConfigService.Definitions.FirstOrDefault(d => d.Group == parts[0] && d.Key == parts[1]);
                items.Add(new ConfigItem(parts[0], parts[1], p.Value.ToString(),
                    def?.ValueType ?? "String", def?.RequiresRestart ?? false, def?.IsCredential ?? false));
            }
            var issues = ConfigValidator.ValidateAll(items);
            return Ok(new { valid = issues.Count == 0, issues }, ctx);
        });
        app.MapPost("/api/config/import", async (HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            return Ok(new { imported = await cfg.ImportAsync(S(b, "json"), ctx.User.Identity.Name) }, ctx);
        });
        app.MapGet("/api/config/export", (HttpContext ctx, ConfigService cfg) =>
        {
            ctx.Require("config");
            ctx.Response.Headers["Content-Disposition"] = "attachment; filename=medialib-config.json";
            return Results.Text(cfg.Export(), "application/json");
        });
        app.MapPost("/api/config/test-connection", (HttpContext ctx, ConfigService cfg, TmdbClient tmdb, AnidbClient anidb) =>
        {
            ctx.Require("config");
            return Ok(new { tmdbConfigured = tmdb.Configured, anidbConfigured = anidb.Configured }, ctx);
        });

        // 文件名规则只读查询：待办文件页「设置文件名规则」悬浮框用，match 权限(R2/R4)即可读取。
        // 返回原文（含注释），供展示与导入导出；写入仍走需 config 权限的 PUT /api/config。
        app.MapGet("/api/parse/rules", (HttpContext ctx, ConfigService cfg, ParserService parser) =>
        {
            ctx.Require("match");
            return Ok(new
            {
                rules = cfg.Current.Str("parse.rules"),
                ignoreRules = cfg.Current.Str("parse.ignoreRules"),
                ruleCount = parser.RuleCount,
                ignoreRuleCount = parser.IgnoreRuleCount
            }, ctx);
        });

        // 保存前校验解析规则：语法错误或缺少 title 捕获组会在写库前被拒绝。
        app.MapPost("/api/config/validate-parse-rules", async (HttpContext ctx) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var issues = ParseRuleValidator.Validate(S(b, "rules"));
            return Ok(new { valid = issues.Count == 0, issues }, ctx);
        });

        // 保存前校验忽略/替换规则：语法错误或非法替换引用会在写库前被拒绝。
        app.MapPost("/api/config/validate-ignore-rules", async (HttpContext ctx) =>
        {
            ctx.Require("config");
            var b = await Body(ctx);
            var issues = ParseIgnoreRuleValidator.Validate(S(b, "rules"));
            return Ok(new { valid = issues.Count == 0, issues }, ctx);
        });

        // 配置解析规则后可直接预览命中情况，无需重新扫描文件。
        // match 权限(R2/R4)：悬浮框中只读用户也可预览规则命中效果（纯只读，不写库）。
        app.MapPost("/api/parse/test", async (HttpContext ctx, ParserService parser) =>
        {
            ctx.Require("match");
            var b = await Body(ctx);
            var path = S(b, "path", S(b, "fileName"));
            if (string.IsNullOrWhiteSpace(path))
                throw new AppException("E-PARAM", "请提供待解析的文件名或路径", 422);
            var result = parser.Parse(path);
            return Ok(new
            {
                path,
                preprocessed = parser.Preprocess(path),
                ruleCount = parser.RuleCount,
                ignoreRuleCount = parser.IgnoreRuleCount,
                result
            }, ctx);
        });

        app.MapGet("/api/about", (HttpContext ctx, VersionService versions) => Ok(new
        {
            product = "MediaLib 媒体文件管理工具",
            statement = "本产品使用 TMDB API，但未经 TMDB 认可或认证。",
            logoLink = "https://www.themoviedb.org",
            rules = new[] { "不播放媒体文件", "不改写媒体文件内容与容器内元数据", "无本地客户端或代理" },
            version = versions.Info.Version,
            edition = versions.Info.Edition,
            buildDate = versions.Info.BuildDate,
            releaseNote = versions.Info.ReleaseNote,
            releaseNoteUrl = string.IsNullOrEmpty(versions.Info.ReleaseNote) ? "" : "/api/about/release-note"
        }, ctx)).AllowAnonymous();
        // 更新检测：匿名可用，从公开版本清单判断本地版本是否落后；失败静默降级为“未能检测”。
        // force=1 跳过 30 分钟缓存（关于页“重新检测”用）。
        app.MapGet("/api/about/update-check", async (HttpContext ctx, UpdateCheckService updates) =>
            Ok(await updates.CheckAsync(Q(ctx, "force") == "1"), ctx)).AllowAnonymous();
        // 版本说明正文：仅读取 VERSION.txt 中登记的 docs/release-notes/*.txt，路径在 VersionService 内校验。
        app.MapGet("/api/about/release-note", (HttpContext ctx, VersionService versions) =>
        {
            ctx.Require("view");
            var text = versions.ReadReleaseNote();
            if (text is null) throw new AppException("E-FILE", "版本说明文件不存在", 404);
            return Results.Text(text, "text/plain", Encoding.UTF8);
        });
    }
}
