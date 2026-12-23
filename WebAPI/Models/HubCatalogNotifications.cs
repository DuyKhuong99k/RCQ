using System.Globalization;
using AppModels;
using Microsoft.Extensions.Options;

namespace WebAPI.Models;

public sealed class HubCatalogNotificationsOptions
{
    public string? SharedKey { get; set; }
    public string[] Targets { get; set; } = [];
}

public sealed class HubCatalogNotifications : BackgroundService
{
    public const string ClientName = "HubCatalogNotifications";
    private readonly CatalogSignalQueue _queue = new();
    private readonly HttpClient _client;
    private readonly ILogger<HubCatalogNotifications> _logger;
    private readonly string? _key;
    private readonly Uri[] _targets;

    public HubCatalogNotifications(IHttpClientFactory clients, IOptions<HubCatalogNotificationsOptions> options,
        ILogger<HubCatalogNotifications> logger)
    {
        _client = clients.CreateClient(ClientName);
        _logger = logger;
        _key = options.Value.SharedKey;
        _targets = options.Value.Targets.Select(target =>
                Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null)
            .OfType<Uri>().Distinct().ToArray();
    }

    public void Committed(CatalogArea area)
    {
        if (CatalogChangeSignal.ValidKey(_key) && _targets.Length > 0) _queue.Add(area);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_targets.Length == 0 || !CatalogChangeSignal.ValidKey(_key))
        {
            _logger.LogInformation("Chưa cấu hình HubCatalogNotifications; không gửi thông báo danh mục.");
            return;
        }
        try
        {
            while (true)
            {
                var area = await _queue.ReadBatchAsync(TimeSpan.FromSeconds(1), stoppingToken);
                await Task.WhenAll(_targets.Select(target => NotifyAsync(target, area, stoppingToken)));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task NotifyAsync(Uri target, CatalogArea area, CancellationToken token)
    {
        var url = $"{target.AbsoluteUri.TrimEnd('/')}{CatalogChangeSignal.Path}?area={(int)area}";
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Add(CatalogChangeSignal.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
                request.Headers.Add(CatalogChangeSignal.SignatureHeader, CatalogChangeSignal.Sign(_key!, area, timestamp));
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode == System.Net.HttpStatusCode.Accepted) return;
                if ((int)response.StatusCode is >= 400 and < 500 && (int)response.StatusCode is not (408 or 429))
                {
                    _logger.LogWarning("Hub {Hub} từ chối thông báo danh mục {Area}: HTTP {Status}.", target, area, response.StatusCode);
                    return;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && (ex is HttpRequestException || ex is OperationCanceledException)) { }
            if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt * 2), token);
        }
        _logger.LogWarning("Chưa gửi được thông báo danh mục {Area} tới Hub {Hub} sau 3 lần.", area, target);
    }
}
