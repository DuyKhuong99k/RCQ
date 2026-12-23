using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Services;

public sealed class HubEmployeeCardCatalogMonitorOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 60;
}

public sealed class HubEmployeeCardCatalogMonitor(
    HubEmployeeCardCatalog catalog,
    IOptions<HubEmployeeCardCatalogMonitorOptions> options,
    ILogger<HubEmployeeCardCatalogMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled) return;
        var interval = TimeSpan.FromSeconds(Math.Clamp(settings.IntervalSeconds, 30, 1800));
        var failed = false;
        try
        {
            while (true)
            {
                // Stagger sites sharing the database; never catch up missed ticks in a burst.
                await Task.Delay(interval + TimeSpan.FromSeconds(Random.Shared.Next(0, 11)), stoppingToken);
                try
                {
                    await catalog.RefreshChangedAsync(stoppingToken);
                    failed = false;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    if (!failed)
                        logger.LogWarning(ex, "Chưa làm mới được Nhân viên/Thẻ nhân viên từ SQL; giữ danh mục đang dùng.");
                    failed = true;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
