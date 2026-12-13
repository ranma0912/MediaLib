using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediaLib.Data;
using MediaLib.Infrastructure;

namespace MediaLib.Auth;

public static class Permissions
{
    public static readonly Dictionary<string, string[]> Matrix = new()
    {
        ["view"] = new[] { "R1", "R2", "R3", "R4" },
        ["export"] = new[] { "R1", "R2", "R3", "R4" },
        ["match"] = new[] { "R2", "R4" },
        ["organize"] = new[] { "R3", "R4" },
        ["watch"] = new[] { "R4" },
        ["config"] = new[] { "R4" },
        ["audit"] = new[] { "R4" },
    };

    public static bool Can(string role, string permission) =>
        Matrix.TryGetValue(permission, out var roles) && roles.Contains(role);
}

public sealed class AuthService
{
    /// <summary>首次启动生成的一次性管理员凭据文件（相对应用目录）。口令只写在本文件，绝不写入日志或前端页面。</summary>
    public const string InitialCredentialRelativePath = "app_data/initial-admin-credential.txt";
    private const string LegacyDefaultPassword = "MediaLib@2026";

    private readonly Db _db;
    public AuthService(Db db) { _db = db; }

    public async Task InitializeAsync()
    {
        var count = Convert.ToInt32(await _db.ScalarAsync("SELECT COUNT(*) FROM app_users"));
        if (count == 0)
        {
            var initialPassword = GenerateInitialPassword();
            await CreateUserAsync("admin", initialPassword, "R4", "系统管理员");
            await _db.ExecuteAsync("UPDATE app_users SET must_change_password=1,initial_credential_issued=1 WHERE user_name='admin'");
            WriteInitialCredential(initialPassword);
            return;
        }
        await MigrateLegacyDefaultPasswordAsync();
        await EnsureCredentialRecoverableAsync();
    }

    /// <summary>
    /// 防死锁：新库生成过随机口令但凭据文件丢失且尚未改密时，轮换口令并重建凭据文件。
    /// 只对带 issued 标记的账号生效；存量默认口令账号不会触发，也不会被重置。
    /// </summary>
    private async Task EnsureCredentialRecoverableAsync()
    {
        if (HasInitialCredential()) return;
        var row = await _db.FirstAsync("SELECT must_change_password,initial_credential_issued FROM app_users WHERE user_name='admin'");
        if (row == null) return;
        if (Convert.ToInt32(row["must_change_password"] ?? 0) != 1) return;
        if (Convert.ToInt32(row["initial_credential_issued"] ?? 0) != 1) return;
        var password = GenerateInitialPassword();
        await _db.ExecuteAsync("UPDATE app_users SET password_hash=$p0 WHERE user_name='admin'", Hash(password));
        WriteInitialCredential(password);
    }

    /// <summary>存量库检测：admin 仍在使用公开默认口令时只置强制改密标记，不重置口令，避免现有登录失效。</summary>
    private async Task MigrateLegacyDefaultPasswordAsync()
    {
        var row = await _db.FirstAsync("SELECT password_hash FROM app_users WHERE user_name='admin'");
        if (row == null) return;
        if (Verify(LegacyDefaultPassword, row["password_hash"] as string))
            await _db.ExecuteAsync("UPDATE app_users SET must_change_password=1 WHERE user_name='admin'");
    }

    public static string GenerateInitialPassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>新口令强度校验：返回错误提示，null 表示通过。</summary>
    public static string ValidatePassword(string password, string userName)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 12)
            return "新密码长度至少 12 位";
        if (password == LegacyDefaultPassword || password.Equals(userName, StringComparison.OrdinalIgnoreCase))
            return "新密码不能与默认密码或用户名相同";
        return null;
    }

    public async Task<bool> NeedsPasswordChangeAsync(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var value = await _db.ScalarAsync("SELECT must_change_password FROM app_users WHERE user_name=$p0", name);
        return Convert.ToInt32(value ?? 0) == 1;
    }

    public static bool HasInitialCredential() => File.Exists(AppPaths.Resolve(InitialCredentialRelativePath));

    private static void WriteInitialCredential(string password)
    {
        var path = AppPaths.Resolve(InitialCredentialRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var text = new StringBuilder()
            .AppendLine("MediaLib 初始管理员凭据（一次性文件）")
            .AppendLine()
            .AppendLine("用户名：admin")
            .AppendLine("初始密码：" + password)
            .AppendLine("生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
            .AppendLine()
            .AppendLine("首次登录后系统会强制修改密码；改密成功后本文件会自动删除。")
            .AppendLine("请仅在服务器本地查看本文件，勿通过网页、邮件或聊天工具传递。")
            .ToString();
        File.WriteAllText(path, text, new UTF8Encoding(false));
        if (OperatingSystem.IsWindows()) RestrictAclOnWindows(path);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { /* 非关键：文件已写入，权限收紧失败不影响启动 */ }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictAclOnWindows(string path)
    {
        try
        {
            // 仅 SYSTEM 与 Administrators 可读，移除继承权限（服务以 LocalSystem 运行时仍可读）
            var file = new FileInfo(path);
            var security = file.GetAccessControl();
            security.SetSecurityDescriptorSddlForm("O:SYG:SYD:PAI(A;;FA;;;SY)(A;;FA;;;BA)");
            file.SetAccessControl(security);
        }
        catch { /* 权限收紧失败时保留文件，由管理员自行保护 */ }
    }

    private static void DeleteInitialCredential()
    {
        try
        {
            var path = AppPaths.Resolve(InitialCredentialRelativePath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 删除失败不阻断改密，下次启动仍可重试 */ }
    }

    public async Task<bool> ChangePasswordAsync(string name, string oldPassword, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(newPassword)) return false;
        if (ValidatePassword(newPassword, name) != null) return false;
        var row = await _db.FirstAsync("SELECT password_hash FROM app_users WHERE user_name=$p0", name);
        if (row == null || !Verify(oldPassword, row["password_hash"] as string)) return false;
        await _db.ExecuteAsync("UPDATE app_users SET password_hash=$p0,must_change_password=0 WHERE user_name=$p1", Hash(newPassword), name);
        DeleteInitialCredential();
        return true;
    }

    /// <summary>强制改密专用：会话已认证且处于待改密状态，无需再次提交旧口令。</summary>
    public async Task<bool> ForceChangePasswordAsync(string name, string newPassword)
    {
        if (string.IsNullOrEmpty(name) || ValidatePassword(newPassword, name) != null) return false;
        if (!await NeedsPasswordChangeAsync(name)) return false;
        await _db.ExecuteAsync("UPDATE app_users SET password_hash=$p0,must_change_password=0 WHERE user_name=$p1", Hash(newPassword), name);
        DeleteInitialCredential();
        return true;
    }

    public async Task<bool> CreateUserAsync(string name, string password, string role, string display)
    {
        if (await _db.CountAsync("SELECT COUNT(*) FROM app_users WHERE user_name=$p0", name) > 0) return false;
        await _db.ExecuteAsync("INSERT INTO app_users(user_name,password_hash,role,display_name,created_at) VALUES($p0,$p1,$p2,$p3,$p4)",
            name, Hash(password), role, display, Db.NowText());
        return true;
    }

    public async Task<Dictionary<string, object>> VerifyAsync(string name, string password)
    {
        var row = await _db.FirstAsync("SELECT * FROM app_users WHERE user_name=$p0", name);
        if (row == null) return null;
        if (!Verify(password, row["password_hash"] as string)) return null;
        return row;
    }

    public async Task<bool> ExistsAsync(string name) =>
        await _db.FirstAsync("SELECT id FROM app_users WHERE user_name=$p0", name) != null;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(hash);
    }

    public static bool Verify(string password, string stored)
    {
        try
        {
            var parts = stored.Split(':');
            var salt = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch { return false; }
    }

    public async Task AuditAsync(HttpContext ctx, string action, string target, string result)
    {
        var user = ctx.User?.Identity?.Name ?? "anonymous";
        await _db.ExecuteAsync("INSERT INTO audit_logs(user,action,target,result,at,trace_id) VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
            user, action, target, result, Db.NowText(), ctx.TraceIdentifier);
    }
}

public static class AuthExt
{
    public static string Role(this ClaimsPrincipal user) => user.FindFirst("role")?.Value ?? "R1";
    public static string Display(this ClaimsPrincipal user) => user.FindFirst("display")?.Value ?? user.Identity?.Name ?? "匿名";

    public static void Require(this HttpContext ctx, string permission)
    {
        if (!ctx.User.Identity?.IsAuthenticated ?? true)
            throw new AppException("E-AUTH", "请先登录", 401);
        if (!Permissions.Can(ctx.User.Role(), permission))
            throw new AppException("E-AUTH", $"当前角色无权执行该操作（需要 {permission} 权限）", 403);
    }
}
