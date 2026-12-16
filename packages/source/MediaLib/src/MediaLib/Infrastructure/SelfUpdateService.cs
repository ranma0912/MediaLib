using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaLib.Models;

namespace MediaLib.Infrastructure;

/// <summary>
/// 自更新流程状态。由进程外 helper 写入 status.json，前端轮询读取。
/// Phase: idle/preparing/ready/applying/verifying/done/failed；OK 表示最终成功。
/// </summary>
public sealed class UpdateStatus
{
    public string Phase { get; set; } = "idle";
    public bool Ok { get; set; }
    public string Current { get; set; } = "";
    public string Target { get; set; } = "";
    public string Message { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public bool NeedsFrontendReload { get; set; }
    public string DownloadUrl { get; set; } = "";
    /// <summary>托盘协同状态：idle/restarting/staging/updated/pending/failed。</summary>
    public string TrayState { get; set; } = "";
    public string TrayMessage { get; set; } = "";
}

/// <summary>
/// 应用内自更新（下载 Release 发布包 → 校验 → 备份 → 进程外替换 → 重启 → 失败回滚）。
/// 关键约束：
///  - 运行中的 DLL/EXE 被进程锁定，替换必须由独立 helper 在旧进程退出后执行；
///  - 现场 appsettings.json 与 app_data/ 永不覆盖；VERSION.txt 随新包更新；
///  - 任何阶段失败自动回滚到备份并重启旧版本，状态写入 app_data/updates/status.json；
///  - 仅 Windows + config 权限可用（权限在端点层校验）。
/// </summary>
public sealed class SelfUpdateService
{
    private const string ServiceModeEnv = "MEDIALIB_AS_SERVICE";
    private static readonly Regex VersionRegex = new(@"^V?(\d+)\.(\d+)\.(\d+)", RegexOptions.IgnoreCase);
    private static readonly JsonSerializerOptions StatusJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] ProtectedNames = { "appsettings.json" };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly VersionService _versions;
    private readonly TrayUpdateCoordinator _tray;
    private readonly ILogger<SelfUpdateService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string UpdateDir => AppPaths.Resolve("app_data/updates");
    private string PendingZip => Path.Combine(UpdateDir, "pending", "release.zip");
    private string ManifestPath => Path.Combine(UpdateDir, "manifest.json");
    private string StatusPath => Path.Combine(UpdateDir, "status.json");
    private string BackupRoot => Path.Combine(UpdateDir, "backup");
    private string BaseDir => AppContext.BaseDirectory;
    private string Repo => (_config["MediaLib:UpdateRepo"] ?? "ranma0912/MediaLib").Trim();
    private string ServiceName => _config["MediaLib:WindowsServiceName"] ?? "MediaLib";
    private bool IsServiceMode => Environment.GetEnvironmentVariable(ServiceModeEnv) == "true";

    public SelfUpdateService(IHttpClientFactory httpFactory, IConfiguration config, VersionService versions, TrayUpdateCoordinator tray, ILogger<SelfUpdateService> logger)
    {
        _httpFactory = httpFactory;
        _config = config;
        _versions = versions;
        _tray = tray;
        _logger = logger;
    }

    private sealed class Manifest
    {
        public string Target { get; set; } = "";
        public string Current { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public string DownloadUrl { get; set; } = "";
        public string BackupDir { get; set; } = "";
        public bool NeedsFrontendReload { get; set; }
        public string CreatedUtc { get; set; } = "";
        public string TrayRequestId { get; set; } = "";
    }

    private sealed class UpdatePlan
    {
        public string Tag { get; set; } = "";
        public string Name { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public List<string> DownloadUrls { get; set; } = new();
    }

    public UpdateStatus GetStatus()
    {
        try
        {
            if (File.Exists(StatusPath))
                return JsonSerializer.Deserialize<UpdateStatus>(File.ReadAllText(StatusPath), StatusJsonOptions) ?? new UpdateStatus();
        }
        catch { /* 状态文件损坏时返回 idle，不阻断 */ }
        return new UpdateStatus { Current = _versions.Info.Version };
    }

    private void WriteStatus(UpdateStatus s)
    {
        Directory.CreateDirectory(UpdateDir);
        s.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
        var tmp = StatusPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s), Encoding.UTF8);
        File.Move(tmp, StatusPath, true);
    }

    /// <summary>
    /// 确认更新结果提示：把 done/failed 等终态收尾为 idle，避免「更新完成需重载」提示常驻。
    /// 仅清除状态标记，不改动任何程序文件或现场配置；重复调用幂等。
    /// </summary>
    public UpdateStatus Acknowledge()
    {
        var cur = GetStatus();
        // 仅在终态时收尾；进行中状态不可被确认，避免打断更新流程的提示。
        if (cur.Phase is "done" or "failed" or "idle")
        {
            WriteStatus(new UpdateStatus
            {
                Phase = "idle",
                Ok = false,
                Current = string.IsNullOrEmpty(_versions.Info.Version) ? cur.Current : _versions.Info.Version,
                Target = cur.Target,
                Message = "",
                NeedsFrontendReload = false,
                DownloadUrl = "",
                TrayState = "",
                TrayMessage = ""
            });
        }
        return GetStatus();
    }

    /// <summary>准备更新：解析最新 Release → 下载发布包 → 校验 → 生成 manifest。不替换任何文件。</summary>
    public async Task<UpdateStatus> PrepareAsync()
    {
        if (!OperatingSystem.IsWindows())
            throw new AppException("E-PLATFORM", "应用内更新仅支持 Windows 部署", 422);

        await _gate.WaitAsync();
        try
        {
            var current = _versions.Info.Version;
            WriteStatus(new UpdateStatus { Phase = "preparing", Current = current, Message = "正在解析最新版本…" });

            var plan = await ResolveLatestAsync();
            if (plan is null || string.IsNullOrEmpty(plan.DownloadUrl))
            {
                var s = new UpdateStatus { Phase = "failed", Current = current, Message = "无法获取最新发布包（版本清单不可达）" };
                WriteStatus(s); return s;
            }
            if (!TryParse(current, out var cv) || !TryParse(plan.Tag, out var lv) || Compare(lv, cv) <= 0)
            {
                var s = new UpdateStatus { Phase = "idle", Current = current, Target = plan.Tag, Ok = true, Message = "当前已是最新版本，无需更新" };
                WriteStatus(s); return s;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(PendingZip)!);
            // 依次尝试候选下载地址：Gitee（国内直连快）优先，GitHub 作为兜底；任一成功即校验。
            var downloaded = false;
            string lastError = "";
            foreach (var url in plan.DownloadUrls)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    var client = _httpFactory.CreateClient();
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("MediaLib-SelfUpdate/1.0");
                    using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    if (!resp.IsSuccessStatusCode) { lastError = $"HTTP {(int)resp.StatusCode}"; continue; }
                    using var fs = new FileStream(PendingZip, FileMode.Create, FileAccess.Write, FileShare.None);
                    await resp.Content.CopyToAsync(fs, cts.Token);
                    if (fs.Length < 1024) { lastError = "下载内容过小"; continue; }
                    plan.DownloadUrl = url;
                    downloaded = true;
                    break;
                }
                catch (Exception ex) { lastError = ex.Message; }
            }
            if (!downloaded)
            {
                var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = "发布包下载失败：" + lastError };
                WriteStatus(s); return s;
            }

            // 校验：zip 结构完整、含主程序与 VERSION.txt、版本号确实高于当前。
            string pkgVersion;
            bool needsReload;
            try
            {
                using var zip = ZipFile.OpenRead(PendingZip);
                if (zip.GetEntry("MediaLib.deps.json") is null)
                {
                    var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = "发布包结构无效（缺少 MediaLib.deps.json）" };
                    WriteStatus(s); return s;
                }
                // 托盘是发布包的一部分：缺失时拒绝更新，避免主服务升级而托盘留在旧版本。
                foreach (var trayName in new[] { "MediaLibTray.exe", "MediaLibTray.dll", "MediaLibTray.deps.json", "MediaLibTray.runtimeconfig.json" })
                {
                    if (zip.GetEntry(trayName) is null)
                    {
                        var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = $"发布包结构无效（缺少 {trayName}）" };
                        WriteStatus(s); return s;
                    }
                }
                var verEntry = zip.GetEntry("VERSION.txt");
                if (verEntry is null)
                {
                    var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = "发布包缺少 VERSION.txt" };
                    WriteStatus(s); return s;
                }
                using var vr = new StreamReader(verEntry.Open());
                pkgVersion = ParseVersionFromText(await vr.ReadToEndAsync());
                // 前端是否需要重载：比较 index.html 是否变化（存在则按内容哈希判断）。
                needsReload = await FrontendChangedAsync(zip);
            }
            catch (Exception ex)
            {
                var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = "发布包校验失败：" + ex.Message };
                WriteStatus(s); return s;
            }

            if (!TryParse(pkgVersion, out var pv) || Compare(pv, cv) <= 0)
            {
                var s = new UpdateStatus { Phase = "failed", Current = current, Target = plan.Tag, Message = $"包内版本（{pkgVersion}）未高于当前版本，已拒绝更新" };
                WriteStatus(s); return s;
            }

            string sha;
            using (var sha256 = SHA256.Create())
            using (var fs = File.OpenRead(PendingZip))
                sha = Convert.ToHexString(await sha256.ComputeHashAsync(fs)).ToLowerInvariant();

            var manifest = new Manifest
            {
                Target = pkgVersion,
                Current = current,
                Sha256 = sha,
                Size = new FileInfo(PendingZip).Length,
                DownloadUrl = plan.DownloadUrl,
                BackupDir = Path.Combine(BackupRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")),
                NeedsFrontendReload = needsReload,
                CreatedUtc = DateTime.UtcNow.ToString("o")
            };
            Directory.CreateDirectory(UpdateDir);
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest), Encoding.UTF8);

            var ready = new UpdateStatus
            {
                Phase = "ready", Current = current, Target = pkgVersion, Ok = false,
                Message = $"已下载并校验 {pkgVersion}（{manifest.Size / 1024 / 1024}MB），等待安装",
                NeedsFrontendReload = needsReload, DownloadUrl = plan.DownloadUrl
            };
            WriteStatus(ready);
            return ready;
        }
        finally { _gate.Release(); }
    }

    /// <summary>应用更新：备份 → 生成进程外 helper → 启动 helper → 调度本进程退出。</summary>
    public async Task<UpdateStatus> ApplyAsync(IHostApplicationLifetime lifetime, string user)
    {
        await _gate.WaitAsync();
        try
        {
            var manifest = LoadManifest();
            if (manifest is null)
                throw new AppException("E-STATE", "没有已准备的更新，请先下载更新包", 409);
            if (manifest.Target == _versions.Info.Version)
                throw new AppException("E-STATE", "当前版本已是目标版本", 409);

            var current = _versions.Info.Version;
            // 先消化上一次残留的托盘暂存更新，再为本轮更新申请托盘退出。
            await _tray.FlushPendingAsync();
            var requestId = Guid.NewGuid().ToString("N");
            var trayDirect = await _tray.RequestExitAsync(requestId, manifest.Target, TimeSpan.FromSeconds(12));
            manifest.TrayRequestId = requestId;
            var trayState = trayDirect ? "restarting" : "staging";
            var trayMessage = trayDirect
                ? "托盘已确认退出，替换完成后将在用户会话自动重启"
                : "旧版托盘未响应退出请求，托盘文件将暂存，退出后自动应用";

            WriteStatus(new UpdateStatus
            {
                Phase = "applying", Current = current, Target = manifest.Target,
                Message = "正在备份当前程序文件…", NeedsFrontendReload = manifest.NeedsFrontendReload,
                DownloadUrl = manifest.DownloadUrl, TrayState = trayState, TrayMessage = trayMessage
            });

            // 备份将被覆盖的文件（zip 内条目，排除受保护文件与 app_data）。
            BackupCurrentFiles(manifest.BackupDir);

            var helper = BuildHelperScript(manifest, requestId, trayDirect);

            WriteStatus(new UpdateStatus
            {
                Phase = "verifying", Current = current, Target = manifest.Target,
                Message = "已调度更新，服务即将重启并在后台完成替换…", NeedsFrontendReload = manifest.NeedsFrontendReload,
                DownloadUrl = manifest.DownloadUrl, TrayState = trayState, TrayMessage = trayMessage
            });

            LaunchHelper(helper);
            _ = Task.Run(async () => { await Task.Delay(300); lifetime.StopApplication(); });

            return new UpdateStatus
            {
                Phase = "verifying", Current = current, Target = manifest.Target,
                Message = "更新已调度，服务正在重启", NeedsFrontendReload = manifest.NeedsFrontendReload,
                DownloadUrl = manifest.DownloadUrl, UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
                TrayState = trayState, TrayMessage = trayMessage
            };
        }
        finally { _gate.Release(); }
    }

    private async Task<UpdatePlan> ResolveLatestAsync()
    {
        // 版本解析与下载分离：从 GitHub/Gitee 的 /releases/latest 收集候选并按版本号取最大，
        // 不依赖列表返回顺序（Gitee /releases 按创建时间升序，首项是最旧版本，曾导致取到 V1.0.18 而短路）。
        // 下载仍 Gitee 优先（国内直连快）、GitHub 兜底。
        var client = _httpFactory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MediaLib-SelfUpdate/1.0");
        var candidates = new List<(string Tag, string Name)>();

        async Task CollectLatestAsync(string url)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var resp = await client.GetAsync(url, cts.Token);
                if (!resp.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                var t = GetStr(doc.RootElement, "tag_name");
                if (!string.IsNullOrEmpty(t)) candidates.Add((t, GetStr(doc.RootElement, "name")));
            }
            catch { /* 单源失败不影响另一源 */ }
        }

        await CollectLatestAsync($"https://gitee.com/api/v5/repos/{Repo}/releases/latest");
        await CollectLatestAsync($"https://api.github.com/repos/{Repo}/releases/latest");

        // 两源 latest 都不可用时，退回 Gitee 列表遍历全部条目（仍按版本号取最大，不信返回顺序）。
        if (candidates.Count == 0)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var resp = await client.GetAsync($"https://gitee.com/api/v5/repos/{Repo}/releases", cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                    foreach (var rel in doc.RootElement.EnumerateArray())
                    {
                        var t = GetStr(rel, "tag_name");
                        if (!string.IsNullOrEmpty(t)) candidates.Add((t, GetStr(rel, "name")));
                    }
                }
            }
            catch { /* 最终返回 null */ }
        }
        if (candidates.Count == 0) return null;

        var best = candidates
            .OrderByDescending(x => TryParse(x.Tag, out var v) ? v : (-1, -1, -1))
            .First();
        var tag = best.Tag;
        var name = best.Name;

        var giteeUrl = $"https://gitee.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/MediaLib-Release-{tag}.zip";
        var githubUrl = $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/MediaLib-Release-{tag}.zip";
        return new UpdatePlan { Tag = tag, Name = name, DownloadUrl = giteeUrl, DownloadUrls = new List<string> { giteeUrl, githubUrl } };
    }

    private static string GetStr(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private async Task<bool> FrontendChangedAsync(ZipArchive zip)
    {
        try
        {
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').EndsWith("wwwroot/index.html"));
            if (entry is null) return true;
            var local = Path.Combine(BaseDir, "wwwroot", "index.html");
            if (!File.Exists(local)) return true;
            byte[] remote, current;
            using (var s = entry.Open()) using (var ms = new MemoryStream()) { await s.CopyToAsync(ms); remote = ms.ToArray(); }
            current = await File.ReadAllBytesAsync(local);
            return !remote.AsSpan().SequenceEqual(current);
        }
        catch { return true; }
    }

    private void BackupCurrentFiles(string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        using var zip = ZipFile.OpenRead(PendingZip);
        foreach (var entry in zip.Entries)
        {
            var rel = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(rel) || rel.EndsWith("/")) continue;
            var first = rel.Split('/')[0];
            if (first.Equals("app_data", StringComparison.OrdinalIgnoreCase)) continue;
            if (ProtectedNames.Any(p => rel.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;
            var src = Path.Combine(BaseDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(src)) continue;
            var dst = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, true);
        }
    }

    private Manifest LoadManifest()
    {
        try { return File.Exists(ManifestPath) ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(ManifestPath)) : null; }
        catch { return null; }
    }

    /// <summary>生成 PowerShell helper：等待旧进程退出 → 停服 → 解压覆盖/暂存托盘 → 校验 → 启服；失败则回滚。用 cmd 启动器脱离进程树并绕过执行策略。</summary>
    private string BuildHelperScript(Manifest m, string requestId, bool trayDirect)
    {
        var pid = Environment.ProcessId;
        var baseDir = BaseDir.TrimEnd(Path.DirectorySeparatorChar);
        var pending = PendingZip;
        var backup = m.BackupDir;
        var statusPath = StatusPath;
        var manifestPath = ManifestPath;
        var svc = ServiceName;
        var mode = IsServiceMode ? "service" : "process";
        var cmdLine = GetCurrentCommandLine();
        var cwd = Directory.GetCurrentDirectory();
        var dir = Path.Combine(Path.GetTempPath(), "medialib-update");
        Directory.CreateDirectory(dir);
        // 进程模式重启脚本：原命令行独占一行，由 helper 用 Start-Process 直接执行，避免引号嵌套解析问题。
        var restartCmdFile = Path.Combine(dir, $"restart-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(restartCmdFile, "@echo off\r\n" + cmdLine + "\r\n", Encoding.Default);
        // 健康检查地址跟随实际监听端口（发布默认 5080，隔离测试用 --Kestrel 覆盖为 8050）。
        var listenUrl = _config["Kestrel:Endpoints:Http:Url"] ?? "http://0.0.0.0:5080";
        var healthUrl = BuildHealthUrl(listenUrl);

        // 托盘协作路径：托盘未确认退出时只写暂存目录，不覆盖运行中的 exe/dll。
        var trayDir = Path.Combine(AppPaths.Resolve("app_data/updates"), "tray");
        var trayPending = TrayUpdateProtocol.PendingPath(trayDir);
        var trayReady = TrayUpdateProtocol.ReadyPath(trayDir);
        var trayStage = TrayUpdateProtocol.StagePath(trayDir);
        if (!trayDirect) Directory.CreateDirectory(trayPending);
        var doneState = trayDirect ? "updated" : "pending";
        var doneMsg = trayDirect
            ? "托盘程序已替换并在用户会话自动重启"
            : "托盘程序已暂存，退出托盘或重新登录后自动生效";

        // PowerShell 脚本内容由本进程自身信息拼接，非外部用户输入；对单引号做转义。
        var q = new Func<string, string>(v => "'" + (v ?? "").Replace("'", "''") + "'");

        var ps = new StringBuilder();
        ps.AppendLine("$ErrorActionPreference='Stop'");
        ps.AppendLine($"$baseDir={q(baseDir)}; $pending={q(pending)}; $backup={q(backup)}; $status={q(statusPath)}; $manifest={q(manifestPath)}; $restartCmd={q(restartCmdFile)}");
        ps.AppendLine($"$trayDir={q(trayDir)}; $trayPending={q(trayPending)}; $trayReady={q(trayReady)}; $trayStage={q(trayStage)}; $trayReq={q(requestId)}; $trayDirect=" + (trayDirect ? "$true" : "$false"));
        ps.AppendLine($"$pid0={pid}; $svc={q(svc)}; $mode={q(mode)}; $target={q(m.Target)}; $current={q(m.Current)}; $needReload=" + (m.NeedsFrontendReload ? "$true" : "$false") + $"; $trayDoneState={q(doneState)}; $trayDoneMsg={q(doneMsg)}");
        ps.AppendLine("function Write-St($phase,$ok,$msg,$ts='',$tm=''){ $o=@{phase=$phase;ok=[bool]$ok;current=$current;target=$target;message=$msg;updatedAtUtc=(Get-Date).ToUniversalTime().ToString('o');needsFrontendReload=[bool]$needReload;downloadUrl='';trayState=$ts;trayMessage=$tm}; [IO.File]::WriteAllText($status,($o|ConvertTo-Json -Compress),(New-Object Text.UTF8Encoding($false))) }");
        ps.AppendLine("function Write-Ready($applied,$staged,$rolledBack,$msg){ $o=@{requestId=$trayReq;applied=[bool]$applied;staged=[bool]$staged;rolledBack=[bool]$rolledBack;message=$msg;finishedUtc=(Get-Date).ToUniversalTime().ToString('o')}; [IO.File]::WriteAllText($trayReady,($o|ConvertTo-Json -Compress),(New-Object Text.UTF8Encoding($false))) }");
        ps.AppendLine("function Wait-Pid { param($p) $t=0; while ((Get-Process -Id $p -ErrorAction SilentlyContinue) -and $t -lt 90) { Start-Sleep -Seconds 1; $t++ } }");
        ps.AppendLine("function Wait-Tray { param($wait) $t=0; while ($wait -and (Get-Process -Name MediaLibTray -ErrorAction SilentlyContinue) -and $t -lt 30) { Start-Sleep -Seconds 1; $t++ } }");
        ps.AppendLine("try {");
        ps.AppendLine("  Wait-Pid $pid0");
        ps.AppendLine("  if ($mode -eq 'service') { sc.exe stop $svc | Out-Null; $t=0; while ((sc.exe query $svc | Select-String 'STOPPED') -eq $null -and $t -lt 20) { Start-Sleep -Seconds 1; $t++ } }");
        ps.AppendLine("  Wait-Tray $trayDirect");
        ps.AppendLine("  Write-St 'applying' $false '正在替换程序文件…' 'applying' '正在与托盘协同'");
        ps.AppendLine("  Add-Type -AssemblyName System.IO.Compression.FileSystem");
        ps.AppendLine("  $zip=[IO.Compression.ZipFile]::OpenRead($pending)");
        ps.AppendLine("  $stageFiles=@()");
        ps.AppendLine("  try {");
        ps.AppendLine("    foreach ($e in $zip.Entries) {");
        ps.AppendLine("      $rel=$e.FullName -replace '\\\\','/'; if (-not $rel -or $rel.EndsWith('/')) { continue }");
        ps.AppendLine("      $first=($rel -split '/')[0]; if ($first -ieq 'app_data') { continue }; if ($rel -ieq 'appsettings.json') { continue }");
        ps.AppendLine("      $isTray=$rel -like 'MediaLibTray.*'");
        ps.AppendLine("      if ($isTray -and -not $trayDirect) { $dst=[IO.Path]::Combine($trayPending,($rel -replace '/',[IO.Path]::DirectorySeparatorChar)); $stageFiles += $rel }");
        ps.AppendLine("      else { $dst=[IO.Path]::Combine($baseDir,($rel -replace '/',[IO.Path]::DirectorySeparatorChar)) }");
        ps.AppendLine("      $dir=[IO.Path]::GetDirectoryName($dst); if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }");
        ps.AppendLine("      $stream=$e.Open(); $fs=[IO.File]::Open($dst,[IO.FileMode]::Create,[IO.FileAccess]::Write,[IO.FileShare]::None); try { $stream.CopyTo($fs) } finally { $fs.Dispose(); $stream.Dispose() }");
        ps.AppendLine("    }");
        ps.AppendLine("  } finally { $zip.Dispose() }");
        ps.AppendLine("  if (-not $trayDirect) { $stageObj=@{requestId=$trayReq;target=$target;files=@($stageFiles);createdUtc=(Get-Date).ToUniversalTime().ToString('o')}; [IO.File]::WriteAllText($trayStage,($stageObj|ConvertTo-Json -Compress),(New-Object Text.UTF8Encoding($false))) }");
        ps.AppendLine("  Write-Ready $trayDirect (-not $trayDirect) $false '程序文件已替换'");
        ps.AppendLine("  Remove-Item $manifest -Force -ErrorAction SilentlyContinue");
        ps.AppendLine("  Write-St 'verifying' $false '程序文件已替换，正在重启服务…' $trayDoneState $trayDoneMsg");
        ps.AppendLine("  if ($mode -eq 'service') { sc.exe start $svc | Out-Null }");
        ps.AppendLine("  else { Start-Process -FilePath $restartCmd -WorkingDirectory " + q(cwd) + " -WindowStyle Hidden }");
        ps.AppendLine("  $ok=$false; $t=0; while ($t -lt 60) { Start-Sleep -Seconds 1; try { $r=Invoke-WebRequest -UseBasicParsing " + q(healthUrl) + " -TimeoutSec 2; if ($r.StatusCode -eq 200) { $ok=$true; break } } catch {}; $t++ }");
        ps.AppendLine("  if (-not $ok) { throw '更新后健康检查未通过' }");
        ps.AppendLine("  Write-St 'done' $true '更新完成' $trayDoneState $trayDoneMsg");
        ps.AppendLine("} catch {");
        ps.AppendLine("  $err=$_.Exception.Message");
        ps.AppendLine("  Write-Ready $false $false $true ('更新失败，已回滚：' + $err)");
        ps.AppendLine("  if (-not $trayDirect) { Remove-Item $trayStage -Force -ErrorAction SilentlyContinue; Remove-Item $trayPending -Recurse -Force -ErrorAction SilentlyContinue }");
        ps.AppendLine("  Write-St 'applying' $false ('更新失败，正在回滚：' + $err) 'failed' ('托盘更新未生效：' + $err)");
        ps.AppendLine("  try { if (Test-Path $backup) { Get-ChildItem $backup -Recurse -File | ForEach-Object { $rel=$_.FullName.Substring($backup.Length).TrimStart('\\','/'); $dst=[IO.Path]::Combine($baseDir,$rel); $d=[IO.Path]::GetDirectoryName($dst); if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }; Copy-Item $_.FullName $dst -Force } } } catch {}");
        ps.AppendLine("  if ($mode -eq 'service') { sc.exe stop $svc | Out-Null; $t=0; while ((sc.exe query $svc | Select-String 'STOPPED') -eq $null -and $t -lt 20) { Start-Sleep -Seconds 1; $t++ }; sc.exe start $svc | Out-Null }");
        ps.AppendLine("  else { Start-Process -FilePath $restartCmd -WorkingDirectory " + q(cwd) + " -WindowStyle Hidden }");
        ps.AppendLine("  Start-Sleep -Seconds 3");
        ps.AppendLine("  Write-St 'failed' $false ('更新失败已回滚到旧版本：' + $err) 'failed' ('托盘程序保持旧版本：' + $err)");
        ps.AppendLine("}");

        var psFile = Path.Combine(dir, $"update-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(psFile, ps.ToString(), Encoding.UTF8);

        var cmdFile = Path.Combine(dir, $"update-{Guid.NewGuid():N}.cmd");
        var cmd = "@echo off\r\npowershell.exe -NoProfile -ExecutionPolicy Bypass -File \"" + psFile + "\"\r\ndel \"%~f0\" >nul 2>&1\r\n";
        File.WriteAllText(cmdFile, cmd, Encoding.Default);
        return cmdFile;
    }

    private void LaunchHelper(string scriptPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetTempPath()
        };
        Process.Start(psi);
        _logger.LogWarning("已调度应用自更新 helper={Script}", scriptPath);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetCommandLineW();
    private static string GetCurrentCommandLine() => Marshal.PtrToStringUni(GetCommandLineW()) ?? "MediaLib.exe";

    private static string BuildHealthUrl(string listenUrl)
    {
        // 从 Kestrel 绑定地址提取端口，统一探测 127.0.0.1，避免 0.0.0.0 不可直接请求。
        var port = "5080";
        var m = Regex.Match(listenUrl ?? "", @":(\d+)\s*$");
        if (m.Success) port = m.Groups[1].Value;
        return $"http://127.0.0.1:{port}/health/live";
    }

    private static readonly Regex AnyVersionRegex = new(@"V?\d+\.\d+\.\d+", RegexOptions.IgnoreCase);
    private static string ParseVersionFromText(string text)
    {
        var m = AnyVersionRegex.Match(text ?? ""); return m.Success ? m.Value : "";
    }
    private static bool TryParse(string text, out (int Major, int Minor, int Patch) v)
    {
        v = default; var m = VersionRegex.Match(text ?? ""); if (!m.Success) return false;
        v = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)); return true;
    }
    private static int Compare((int Major, int Minor, int Patch) a, (int Major, int Minor, int Patch) b)
    {
        var c = a.Major.CompareTo(b.Major); if (c != 0) return c; c = a.Minor.CompareTo(b.Minor); return c != 0 ? c : a.Patch.CompareTo(b.Patch);
    }
}
