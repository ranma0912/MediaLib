using System.Security.Cryptography;
using System.Text;
using MediaLib.Data;
using Microsoft.AspNetCore.DataProtection;

namespace MediaLib.Auth;

/// <summary>
/// SEC-003：登录限速（同用户每分钟 4 次）、账户锁定（连续 5 次密码错误锁定 30 分钟）
/// 与四汉字图形验证码。状态按用户名持久化于 login_security，验证码答案由 DataProtection
/// 加密后置于一次性 HttpOnly Cookie，不落库、不写日志。
/// </summary>
public sealed class LoginSecurityService
{
    private const int MaxAttemptsPerMinute = 4;
    private const int MaxPasswordFailures = 5;
    private static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromMilliseconds(60_000);
    private static readonly TimeSpan CaptchaTtl = TimeSpan.FromMinutes(5);
    private const string CaptchaCookie = "medialib.captcha";

    // 避免形近字，全部为常见简体汉字；每次随机取 4 个不重复字。
    private static readonly char[] Hanzi =
        "天地人和风云雨雪山川湖海日月星辰春夏秋冬金石林森龙虎凤鹤梅兰竹菊莲松柏桃李杏梨葡蕉樱桂柳枫橙柚枣荷棠".ToCharArray();

    private static readonly string[] StrokeColors = { "#1d4ed8", "#b91c1c", "#047857", "#7c3aed", "#0f172a" };

    private readonly Db _db;
    private readonly IDataProtector _protector;

    public LoginSecurityService(Db db, IDataProtectionProvider provider)
    {
        _db = db;
        _protector = provider.CreateProtector("MediaLib.LoginCaptcha.v1");
    }

    /// <summary>生成验证码 SVG，并把答案加密写入一次性 Cookie。前端须在每次登录前重新获取。</summary>
    public string IssueCaptcha(HttpContext ctx)
    {
        var used = new HashSet<char>();
        var chars = new char[4];
        for (var i = 0; i < chars.Length; i++)
        {
            char c;
            do { c = Hanzi[RandomNumberGenerator.GetInt32(Hanzi.Length)]; } while (!used.Add(c));
            chars[i] = c;
        }

        var payload = new string(chars) + "|" + DateTimeOffset.UtcNow.Add(CaptchaTtl).ToUnixTimeMilliseconds();
        ctx.Response.Cookies.Append(CaptchaCookie, _protector.Protect(payload), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps,
            Path = "/",
            MaxAge = CaptchaTtl
        });

        return RenderSvg(chars);
    }

    /// <summary>校验验证码，无论成败都立即清除 Cookie，杜绝重放。</summary>
    public void ValidateCaptcha(HttpContext ctx, string input)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(input)) throw new AppException("E-CAPTCHA", "请输入图形验证码", 400);
            if (!ctx.Request.Cookies.TryGetValue(CaptchaCookie, out var token) || string.IsNullOrEmpty(token))
                throw new AppException("E-CAPTCHA", "验证码已失效，请刷新后重试", 400);

            string answer;
            try
            {
                var plain = _protector.Unprotect(token);
                var sep = plain.IndexOf('|');
                answer = plain[..sep];
                var expires = long.Parse(plain[(sep + 1)..]);
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expires)
                    throw new AppException("E-CAPTCHA", "验证码已过期，请刷新后重试", 400);
            }
            catch (AppException) { throw; }
            catch { throw new AppException("E-CAPTCHA", "验证码无效，请刷新后重试", 400); }

            if (!string.Equals(input.Trim(), answer, StringComparison.Ordinal))
                throw new AppException("E-CAPTCHA", "验证码错误", 400);
        }
        finally
        {
            ctx.Response.Cookies.Delete(CaptchaCookie, new CookieOptions
            {
                Path = "/",
                SameSite = SameSiteMode.Lax,
                Secure = ctx.Request.IsHttps
            });
        }
    }

    /// <summary>频率闸门：同用户 60 秒滑动窗口内最多 4 次尝试，超出返回 429。</summary>
    public async Task CheckRateAsync(string userName)
    {
        var attempts = new List<long>();
        var row = await _db.FirstAsync("SELECT attempts FROM login_security WHERE user_name=$p0", userName);
        if (row?["attempts"] is string s && s.Length > 0)
            foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (long.TryParse(part, out var t)) attempts.Add(t);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cutoff = now - (long)AttemptWindow.TotalMilliseconds;
        attempts = attempts.Where(t => t > cutoff).ToList();
        if (attempts.Count >= MaxAttemptsPerMinute)
            throw new AppException("E-RATE-LIMIT", "登录尝试过于频繁，请一分钟后再试", 429);
        attempts.Add(now);

        await UpsertAsync(userName, "attempts", string.Join(',', attempts));
    }

    /// <summary>锁定检查：已锁定直接抛 423；锁定期满自动解锁并清零失败计数。</summary>
    public async Task EnsureNotLockedAsync(string userName)
    {
        var row = await _db.FirstAsync("SELECT locked_until FROM login_security WHERE user_name=$p0", userName);
        if (row?["locked_until"] is not string s || string.IsNullOrEmpty(s) || !long.TryParse(s, out var until)) return;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < until)
        {
            var minutes = (int)Math.Ceiling((until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 60_000.0);
            throw new AppException("E-LOCKED", $"账号已锁定，请在约 {Math.Max(1, minutes)} 分钟后重试", 423);
        }
        await _db.ExecuteAsync("UPDATE login_security SET locked_until='', fail_count=0 WHERE user_name=$p0", userName);
    }

    /// <summary>仅真实用户的密码错误计入连续失败；第 5 次起锁定 30 分钟。</summary>
    public async Task RecordPasswordFailureAsync(string userName)
    {
        var row = await _db.FirstAsync("SELECT fail_count FROM login_security WHERE user_name=$p0", userName);
        var fail = row?["fail_count"] == null ? 0 : Convert.ToInt32(row["fail_count"]);
        fail++;
        if (fail >= MaxPasswordFailures)
        {
            var until = DateTimeOffset.UtcNow.Add(LockDuration).ToUnixTimeMilliseconds();
            await _db.ExecuteAsync(@"INSERT INTO login_security(user_name,fail_count,locked_until) VALUES($p0,$p1,$p2)
                ON CONFLICT(user_name) DO UPDATE SET fail_count=excluded.fail_count, locked_until=excluded.locked_until",
                userName, 0, until.ToString());
        }
        else
        {
            await UpsertAsync(userName, "fail_count", fail.ToString());
        }
    }

    /// <summary>登录成功后中断连续失败序列（限速窗口独立保留，自然过期）。</summary>
    public async Task ClearFailuresAsync(string userName) =>
        await _db.ExecuteAsync("UPDATE login_security SET fail_count=0, locked_until='' WHERE user_name=$p0", userName);

    private async Task UpsertAsync(string userName, string column, string value)
    {
        var sql = $@"INSERT INTO login_security(user_name,{column}) VALUES($p0,$p1)
            ON CONFLICT(user_name) DO UPDATE SET {column}=excluded.{column}";
        await _db.ExecuteAsync(sql, userName, value);
    }

    private static string RenderSvg(char[] chars)
    {
        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"180\" height=\"60\" viewBox=\"0 0 180 60\">");
        sb.Append("<rect width=\"180\" height=\"60\" fill=\"#f7f9fc\"/>");
        for (var i = 0; i < 4; i++)
        {
            var x1 = RandomNumberGenerator.GetInt32(180);
            var y1 = RandomNumberGenerator.GetInt32(60);
            var x2 = RandomNumberGenerator.GetInt32(180);
            var y2 = RandomNumberGenerator.GetInt32(60);
            sb.Append($"<line x1=\"{x1}\" y1=\"{y1}\" x2=\"{x2}\" y2=\"{y2}\" stroke=\"#cbd5e1\" stroke-width=\"1\"/>");
        }
        for (var i = 0; i < chars.Length; i++)
        {
            var x = 24 + i * 40 + RandomNumberGenerator.GetInt32(-7, 8);
            var y = 42 + RandomNumberGenerator.GetInt32(-7, 8);
            var angle = RandomNumberGenerator.GetInt32(-28, 29);
            var size = RandomNumberGenerator.GetInt32(24, 31);
            var color = StrokeColors[RandomNumberGenerator.GetInt32(StrokeColors.Length)];
            sb.Append($"<text x=\"{x}\" y=\"{y}\" font-size=\"{size}\" font-family=\"SimHei,Microsoft YaHei,sans-serif\" fill=\"{color}\" transform=\"rotate({angle} {x} {y})\">{chars[i]}</text>");
        }
        sb.Append("</svg>");
        return sb.ToString();
    }
}
