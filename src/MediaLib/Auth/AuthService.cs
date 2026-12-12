using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediaLib.Data;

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
    private readonly Db _db;
    public AuthService(Db db) { _db = db; }

    public async Task InitializeAsync()
    {
        var count = Convert.ToInt32(await _db.ScalarAsync("SELECT COUNT(*) FROM app_users"));
        if (count == 0)
            await CreateUserAsync("admin", "MediaLib@2026", "R4", "系统管理员");
    }

    public async Task<bool> ChangePasswordAsync(string name, string oldPassword, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(newPassword)) return false;
        var row = await _db.FirstAsync("SELECT password_hash FROM app_users WHERE user_name=$p0", name);
        if (row == null || !Verify(oldPassword, row["password_hash"] as string)) return false;
        await _db.ExecuteAsync("UPDATE app_users SET password_hash=$p0 WHERE user_name=$p1", Hash(newPassword), name);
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
