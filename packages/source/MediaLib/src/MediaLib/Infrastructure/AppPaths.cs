namespace MediaLib.Infrastructure;

/// <summary>
/// 应用内部路径统一解析入口。源码、配置中一律使用相对路径（如 app_data/medialib.db），
/// 由本类在运行时确定基准目录并解析，避免路径硬编码到某台机器的绝对位置。
/// 普通启动沿用当前工作目录（与既有部署行为一致）；以 Windows 服务启动时工作目录
/// 通常是 System32，此时改用程序所在目录，防止数据库与密钥写到错误位置。
/// 用户显式配置的绝对路径保持原样，不做改写。
/// </summary>
public static class AppPaths
{
    private static string BaseDir =>
        Environment.GetEnvironmentVariable("MEDIALIB_AS_SERVICE") == "true"
            ? AppContext.BaseDirectory
            : Directory.GetCurrentDirectory();

    /// <summary>把相对路径解析为完整路径；已是绝对路径则原样返回。</summary>
    public static string Resolve(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return BaseDir;
        return Path.IsPathRooted(relativePath)
            ? Path.GetFullPath(relativePath)
            : Path.GetFullPath(Path.Combine(BaseDir, relativePath));
    }

    public static string DataDir => Resolve(Path.Combine("app_data"));
    public static string KeysDir => Resolve(Path.Combine("app_data", "keys"));
    public static string CacheDir => Resolve(Path.Combine("app_data", "cache"));
    public static string BackupsDir => Resolve(Path.Combine("app_data", "backups"));
    public static string DbPath => Resolve(Path.Combine("app_data", "medialib.db"));
}
