using AppModels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Services;

public sealed class HubCatalogSignalOptions
{
    public string? SharedKey { get; set; }
}

public sealed class HubCatalogSignalWorker(CatalogSignalQueue queue, HubEmployeeCardCatalog catalog,
    ILogger<HubCatalogSignalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var area = await queue.ReadBatchAsync(TimeSpan.FromSeconds(2), stoppingToken);
                // Do not lose an accepted signal to a brief SQL outage or manual refresh.
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        await catalog.RefreshSignaledAsync((HubEmployeeCardCatalog.Changes)area, stoppingToken);
                        break;
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        if (attempt == 3) logger.LogWarning(ex, "Không tải được danh mục {Area} từ thông báo API; giữ dữ liệu đã có.", area);
                        else await Task.Delay(TimeSpan.FromSeconds(5 * attempt), stoppingToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
