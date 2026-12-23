using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using AppModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PMSHub.Controllers;
using Services;
using WebAPI.Models;

internal static class CatalogSignalChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        const string key = "fixture-key-only-000000000000000000000000";
        var oldHub = new CatalogSignalQueue();
        var newHub = new CatalogSignalQueue();
        var hits = new ConcurrentDictionary<string, int>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = CatalogChangeSignal.Sign(key, CatalogArea.Employees, now);
        IActionResult Receive(CatalogSignalQueue queue, CatalogArea area, string time, string proof)
        {
            var endpoint = new CatalogRefreshController(queue, Options.Create(new HubCatalogSignalOptions { SharedKey = key }))
                { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            endpoint.Request.Headers[CatalogChangeSignal.TimestampHeader] = time;
            endpoint.Request.Headers[CatalogChangeSignal.SignatureHeader] = proof;
            return endpoint.Changed(area);
        }
        check(Receive(oldHub, CatalogArea.Cards, now.ToString(CultureInfo.InvariantCulture), signature) is UnauthorizedResult &&
              Receive(oldHub, CatalogArea.Employees, (now - 120).ToString(CultureInfo.InvariantCulture),
                  CatalogChangeSignal.Sign(key, CatalogArea.Employees, now - 120)) is UnauthorizedResult,
            "Thông báo sai mục hoặc hết hạn không được xếp tải ở Hub");

        using var client = new HttpClient(new FakeHandler(request =>
        {
            var host = request.RequestUri!.Host;
            var hit = hits.AddOrUpdate(host, 1, (_, count) => count + 1);
            if (host == "new-hub.invalid" && hit == 1) return HttpStatusCode.ServiceUnavailable;
            var area = (CatalogArea)int.Parse(request.RequestUri.Query[6..], CultureInfo.InvariantCulture);
            var result = Receive(host == "old-hub.invalid" ? oldHub : newHub, area,
                request.Headers.GetValues(CatalogChangeSignal.TimestampHeader).Single(),
                request.Headers.GetValues(CatalogChangeSignal.SignatureHeader).Single());
            return result is AcceptedResult ? HttpStatusCode.Accepted : HttpStatusCode.Unauthorized;
        }));
        using var sender = new HubCatalogNotifications(new ClientFactory(client), Options.Create(new HubCatalogNotificationsOptions
        {
            SharedKey = key, Targets = ["http://old-hub.invalid:5152", "http://new-hub.invalid:5153"]
        }), NullLogger<HubCatalogNotifications>.Instance);
        sender.Committed(CatalogArea.Employees);
        sender.Committed(CatalogArea.Cards);
        await sender.StartAsync(limit.Token);
        var areas = await Task.WhenAll(oldHub.ReadBatchAsync(TimeSpan.Zero, limit.Token), newHub.ReadBatchAsync(TimeSpan.Zero, limit.Token));
        await sender.StopAsync(limit.Token);
        check(areas.All(area => area == (CatalogArea.Employees | CatalogArea.Cards)), "API gom đúng hai loại và gửi tới cả hai Hub giả lập");
        check(hits["old-hub.invalid"] == 1 && hits["new-hub.invalid"] == 2,
            "Một Hub lỗi tạm thời chỉ gửi lại Hub lỗi, không gửi lại Hub đã nhận");
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpStatusCode> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(send(request)));
    }
}
