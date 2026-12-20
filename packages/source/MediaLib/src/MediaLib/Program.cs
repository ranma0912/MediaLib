using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using MediaLib;
using MediaLib.Auth;
using MediaLib.Config;
using MediaLib.Data;
using MediaLib.Endpoints;
using MediaLib.Hubs;
using MediaLib.Infrastructure;
using MediaLib.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Console;

var builder = WebApplication.CreateBuilder(args);
var runningAsService = Environment.GetEnvironmentVariable("MEDIALIB_AS_SERVICE") == "true";
if (runningAsService)
    builder.Host.UseWindowsService();
else
    WindowsConsoleIcon.Apply(Path.Combine(AppContext.BaseDirectory, "Assets", "blue.ico"));

// 运行日志：控制台维持原级别，另写入按自然日分割的 .log 文件（默认 Debug 级）。
var logDirectory = AppPaths.Resolve(builder.Configuration["MediaLib:LogDirectory"] ?? "app_data/logs");
var fileLogLevel = Enum.TryParse<LogLevel>(builder.Configuration["MediaLib:FileLogLevel"], true, out var parsedLevel)
    ? parsedLevel
    : LogLevel.Debug;
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Debug);
builder.Logging.AddConsole(options => options.FormatterName = "safe");
builder.Logging.AddConsoleFormatter<SafeConsoleFormatter, SafeConsoleFormatterOptions>();
builder.Logging.AddFilter<ConsoleLoggerProvider>((category, level) =>
    level >= (category.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase) ? LogLevel.Warning : LogLevel.Information));
builder.Logging.AddFilter<DailyFileLoggerProvider>((_, level) => level >= fileLogLevel);
builder.Logging.AddProvider(new DailyFileLoggerProvider(logDirectory));

builder.Services.Configure<JsonOptions>(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.WriteIndented = false;
});

var keysPath = AppPaths.Resolve(builder.Configuration.GetSection("MediaLib:DataProtectionKeys").Value ?? "app_data/keys");
Directory.CreateDirectory(keysPath);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
    .SetApplicationName("MediaLib");

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "medialib.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.LoginPath = "/login";
        o.AccessDeniedPath = "/403";
        o.ExpireTimeSpan = TimeSpan.FromDays(7);
    });
builder.Services.AddAuthorization();
builder.Services.AddSignalR();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<TrayUpdateCoordinator>();
builder.Services.AddHostedService<TrayUpdateFlushService>();
// TMDB 走可配置的 HTTP 代理（生产机直连不通）。代理属于运行时配置，随配置快照读取；
// 具名客户端复用 handler 池，避免逐请求新建。AniDB 仍用默认客户端直连（日志正常，无需代理）。
builder.Services.AddHttpClient("tmdb", (sp, client) =>
    {
        client.BaseAddress = new Uri("https://api.themoviedb.org/3/");
    })
    .ConfigurePrimaryHttpMessageHandler(sp =>
    {
        var handler = new SocketsHttpHandler();
        var proxyUrl = sp.GetRequiredService<ConfigService>().Current.Str("tmdb.proxyUrl");
        if (Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            handler.Proxy = new WebProxy(uri);
            handler.UseProxy = true;
        }
        else handler.UseProxy = false; // 未配置或非法代理时显式直连，避免继承系统代理导致不可控
        handler.ConnectTimeout = TimeSpan.FromSeconds(10); // 仅 TCP/TLS 建连阶段；整体超时仍由 TmdbClient 兜底
        return handler;
    });

builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<ConfigService>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<LoginSecurityService>();
builder.Services.AddSingleton<ParserService>();
builder.Services.AddSingleton<KeywordIndexService>();
builder.Services.AddSingleton<ScanService>();
builder.Services.AddSingleton<TmdbClient>();
builder.Services.AddSingleton<AnidbClient>();
builder.Services.AddSingleton<MatchService>();
builder.Services.AddSingleton<FlowService>();
builder.Services.AddSingleton<CatalogService>();
builder.Services.AddSingleton<DuplicateWorkMergeService>();
builder.Services.AddSingleton<EpisodeDecimalMigrationService>();
builder.Services.AddSingleton<WorkHierarchyMigrationService>();
builder.Services.AddSingleton<PosterService>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddSingleton<PlanService>();
builder.Services.AddSingleton<SuppressRegistry>();
builder.Services.AddSingleton<OrganizeService>();
builder.Services.AddSingleton<ConfirmOrganizeFlow>();
builder.Services.AddSingleton<ReassignOrganizeService>();
builder.Services.AddSingleton<ReorganizeService>();
builder.Services.AddSingleton<MaintenanceService>();
builder.Services.AddSingleton<PosterBackfillService>();
builder.Services.AddSingleton<ResourceMonitor>();
builder.Services.AddSingleton<VersionService>();
builder.Services.AddSingleton<UpdateCheckService>();
builder.Services.AddSingleton<SelfUpdateService>();
builder.Services.AddSingleton<RuntimeLogService>();
builder.Services.AddSingleton<UnifiedLogService>();
builder.Services.AddSingleton<RestartSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskQueue>());
builder.Services.AddSingleton<TaskQueue>();
builder.Services.AddSingleton<AutoMatchQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoMatchQueue>());
builder.Services.AddSingleton<WatchService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WatchService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MaintenanceService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<PosterBackfillService>());

var app = builder.Build();

var db = app.Services.GetRequiredService<Db>();
await db.InitAsync();
var cfg = app.Services.GetRequiredService<ConfigService>();
var appliedPendingConfigs = await cfg.InitializeAsync();
if (appliedPendingConfigs > 0) app.Logger.LogInformation("启动后已确认 {Count} 项待重启配置生效", appliedPendingConfigs);
var authBootstrap = app.Services.GetRequiredService<AuthService>();
await authBootstrap.InitializeAsync();
if (AuthService.HasInitialCredential())
    app.Logger.LogInformation("已生成初始管理员凭据文件：{Path}（口令不写入日志，请在服务器本地查看）", AuthService.InitialCredentialRelativePath);

// 流程简化：三段式状态机（Pending→Confirmed→Organized）取消预演与回退。
// 旧版四节点中的 Planned 记录归位到 Confirmed（未物理落盘，可重新直接整理），幂等执行。
var legacyPlanned = await db.ExecuteAsync(
    "UPDATE media_files SET flow_stage='Confirmed' WHERE flow_stage='Planned'");
if (legacyPlanned > 0) app.Logger.LogInformation("已将 {Count} 条历史预演节点记录归位到已确认", legacyPlanned);

// 兼容历史数据：旧版整理会把源文件路径改写为目标路径，启动时依据批次快照幂等恢复源路径，
// 使文件清单始终反映源目录扫描结果（整理状态仅以 organize_state 标记）。
var restoredPaths = await app.Services.GetRequiredService<ReorganizeService>().RestoreSourcePathsAsync();
if (restoredPaths > 0) app.Logger.LogInformation("已恢复 {Count} 条被整理改写的历史源文件路径", restoredPaths);

// 兼容历史数据：旧版只保存发行年份，从候选响应中回填完整发行日期
var backfilledDates = await app.Services.GetRequiredService<CatalogService>().BackfillReleaseDatesAsync();
if (backfilledDates > 0) app.Logger.LogInformation("已回填 {Count} 部作品的发行日期", backfilledDates);

// 兼容历史数据：合并“同名+同类型+同年”的重复作品（如 TMDB 与 AniDB 各入库一条），
// 使媒体检索不再出现同名两行。幂等执行；仅当检测到重复组时才在线备份并改库。
await app.Services.GetRequiredService<DuplicateWorkMergeService>().MergeAsync();

// 兼容升级：episodes.episode_no 由 INTEGER 重建为 REAL，支持小数集数（8.5 = 第 8 集下半 Part2）。
// 幂等执行；仅当列类型仍为 INTEGER 时才在线备份并改表。须在合并作品之后执行。
var migratedEpisodes = await app.Services.GetRequiredService<EpisodeDecimalMigrationService>().MigrateAsync();
if (migratedEpisodes != null) app.Logger.LogInformation("分集集数已升级为小数支持：{Result}", System.Text.Json.JsonSerializer.Serialize(migratedEpisodes));

// 目录层级要素：为存量作品从已缓存的 TMDB 详情回填地区/主类型/大类别（不联网，幂等）。
var migratedHierarchy = await app.Services.GetRequiredService<WorkHierarchyMigrationService>().MigrateAsync();
if (migratedHierarchy != null) app.Logger.LogInformation("作品目录层级回填：{Result}", System.Text.Json.JsonSerializer.Serialize(migratedHierarchy));


app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    ctx.Response.ContentType = "application/json; charset=utf-8";
    if (ex is AppException ae)
    {
        ctx.Response.StatusCode = ae.Status;
        await ctx.Response.WriteAsJsonAsync(new { errorClass = ae.ErrorClass, message = ae.Message, traceId = ctx.TraceIdentifier, retryable = ae.Retryable });
    }
    else
    {
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { errorClass = "E-INDEX", message = "服务器内部错误，请查看日志", traceId = ctx.TraceIdentifier, retryable = true });
        app.Logger.LogError(ex, "未处理异常");
    }
}));

// 业务异常（AppException）属于可预期结果：在框架异常处理器之后、终节点之前捕获，
// 直接写出结构化响应，避免产生误导性的 "unhandled exception" 错误日志。
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (AppException ae)
    {
        if (ctx.Response.HasStarted) throw;
        ctx.Response.StatusCode = ae.Status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsJsonAsync(new
        {
            errorClass = ae.ErrorClass,
            message = ae.Message,
            traceId = ctx.TraceIdentifier,
            retryable = ae.Retryable
        });
    }
});

app.UseAuthentication();
app.UseAuthorization();

// 首次登录强制改密：mark 未清除前，已认证会话只能调用改密/状态/登出相关 API。
// 直接写响应而不抛 AppException：本中间件位于业务异常处理器之后，且属于请求级门禁。
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? string.Empty;
    if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || ctx.User?.Identity?.IsAuthenticated != true)
    {
        await next();
        return;
    }
    var allowed = path.StartsWith("/api/auth/change-password", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/auth/force-change-password", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/auth/status", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/auth/logout", StringComparison.OrdinalIgnoreCase);
    if (!allowed && await ctx.RequestServices.GetRequiredService<AuthService>().NeedsPasswordChangeAsync(ctx.User.Identity.Name))
    {
        ctx.Response.StatusCode = 403;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsJsonAsync(new
        {
            errorClass = "E-PASSWORD-REQUIRED",
            message = "首次登录必须先修改管理员密码",
            traceId = ctx.TraceIdentifier,
            retryable = false
        });
        return;
    }
    await next();
});

app.MapHub<ProgressHub>("/hubs/progress");
app.MapGet("/health/live", () => Results.Text("OK", "text/plain"));
MediaLib.Endpoints.Api.MapAll(app);

var webRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
if (Directory.Exists(webRoot))
{
    var provider = new FileExtensionContentTypeProvider();
    provider.Mappings[".js"] = "application/javascript";
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(webRoot) });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(webRoot), ContentTypeProvider = provider });
    app.MapFallback(async ctx =>
    {
        var indexPath = Path.Combine(webRoot, "index.html");
        if (File.Exists(indexPath)) await ctx.Response.SendFileAsync(indexPath);
        else ctx.Response.StatusCode = 404;
    });
}

app.Logger.LogInformation("MediaLib 已启动，监听 {Urls}", string.Join(", ", builder.WebHost.GetSetting("urls") ?? "默认端口"));
await app.RunAsync();

/// <summary>
/// 直接运行时把当前控制台窗口图标设为 blue.ico。dotnet run 与 start.bat 共用同一入口，
/// 服务模式不调用，避免 Session 0 中产生无意义的 UI 操作。
/// </summary>
internal static class WindowsConsoleIcon
{
    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x00000010;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, string name, uint type, int cx, int cy, uint load);

    public static void Apply(string iconPath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(iconPath)) return;
        try
        {
            // 源图标含 32/48/64/128 四档，控制台标题栏最接近 32x32。
            var handle = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 32, 32, LoadFromFile);
            if (handle != IntPtr.Zero) SetConsoleIcon(handle);
        }
        catch (EntryPointNotFoundException)
        {
            // 极少数裁剪版系统可能没有该导出，忽略即可，不影响业务启动。
        }
    }
}
