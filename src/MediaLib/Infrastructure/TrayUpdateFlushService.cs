namespace MediaLib.Infrastructure;

/// <summary>
/// 定时把暂存的托盘更新落盘。旧版托盘不会响应退出请求，主更新完成后先暂存托盘文件；
/// 待托盘退出（用户退出托盘或重新登录）由本服务自动应用，避免覆盖被锁定的 exe/dll。
/// </summary>
public sealed class TrayUpdateFlushService : BackgroundService
{
    private readonly TrayUpdateCoordinator _coordinator;
    private readonly ILogger<TrayUpdateFlushService> _logger;

    public TrayUpdateFlushService(TrayUpdateCoordinator coordinator, ILogger<TrayUpdateFlushService> logger)
    {
        _coordinator = coordinator;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await _coordinator.FlushPendingAsync(); }
            catch (Exception ex) { _logger.LogDebug(ex, "检查托盘暂存更新时出错"); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
