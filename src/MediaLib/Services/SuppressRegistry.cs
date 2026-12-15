using System.Collections.Concurrent;
using MediaLib.Config;
using MediaLib.Infrastructure;

namespace MediaLib.Services;

/// <summary>
/// 自触发抑制注册表：整理落盘前登记源/目标路径，FileSystemWatcher 在抑制窗口内忽略这些路径的事件，
/// 避免整理动作被当成新文件重新入库。独立单例，供 OrganizeService 登记与 WatchService 判定共用，
/// 避免两者互相注入造成 DI 循环依赖。
/// </summary>
public sealed class SuppressRegistry
{
    private readonly ConfigService _cfg;
    private readonly ConcurrentDictionary<string, DateTime> _suppressed = new(StringComparer.OrdinalIgnoreCase);

    public SuppressRegistry(ConfigService cfg) { _cfg = cfg; }

    /// <summary>登记路径，在自触发抑制窗口内忽略其 watcher 事件。</summary>
    public void Suppress(IEnumerable<string> paths)
    {
        var until = DateTime.UtcNow.AddMilliseconds(_cfg.Current.SelfSuppressWindowMs);
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            _suppressed[PathUtil.NormKey(p)] = until;
        }
    }

    /// <summary>路径当前是否处于抑制窗口内。</summary>
    public bool IsSuppressed(string key)
        => _suppressed.TryGetValue(key, out var until) && until > DateTime.UtcNow;
}
