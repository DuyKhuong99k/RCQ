using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Models.Repos;
using Models.Repos.Models;
using Newtonsoft.Json.Linq;
using PMSHub.Controllers;
using Vars;
using ViewModels.Repos.Hubs.IServices;

if (args is ["--sql-localdb", "reload"])
{
    await ReloadComparison.RunAsync();
    return;
}
if (args.Length != 2 || args[0] != "--sql-localdb" || args[1] is not ("before" or "after" or "kept-a"))
    throw new InvalidOperationException("Explicit --sql-localdb before|after|kept-a required; never read factory config.");
ThreadPool.SetMinThreads(100, 100); // Same starting condition as PMSHub.
var name = "RCQ_HttpCompare_" + Guid.NewGuid().ToString("N");
var connection = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True;Database=" + name;
using var schema = new FixtureDb(connection);
var start = new DateTime(2026, 10, 22, 8, 0, 0);
var devices = Enumerable.Range(0, 36).Select(i => (Device: new MayCan
{
    Id = (97000000 + i).ToString(CultureInfo.InvariantCulture), DisplayName = "A/B", WKv = AppKV.Hq, MaXuong = "1"
}, Card: (2000000000L + i).ToString(CultureInfo.InvariantCulture), Net: 1m + i * .023m)).ToArray();
var lookup = devices.ToDictionary(x => x.Device.Id, x => x.Device);
var machines = Proxy<IMayCansService>((m, a) => m.Name switch
{
    "Find" => lookup.GetValueOrDefault((string)a![0]!),
    "NotifyItemChanged" => null,
    _ => throw new InvalidOperationException(m.Name)
});
var main = Proxy<IMainService>((m, _) => throw new InvalidOperationException(m.Name));
var endpoint = typeof(DataController).GetMethod("PostSilent")!;
var asyncEndpoint = endpoint.GetParameters().Length == 2;
if (asyncEndpoint != (args[1] == "after")) throw new InvalidOperationException("Incorrect Hub binary for this variant.");
var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(DataController).Assembly.Location)));
Console.WriteLine($"VARIANT {args[1]} Async={asyncEndpoint} HubSHA256={hash}");

try
{
    await schema.Database.EnsureCreatedAsync();
    schema.AddRange(devices.Select(x => new LichSuXuongMayCan
        { MayCan = x.Device.Id, MaXuong = "1", TuThoiGian = start.AddDays(-1) }));
    await schema.SaveChangesAsync();
    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();
    app.MapPost("/backup-test", async (HttpContext context) =>
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var controller = new BenchController(machines, main, connection, schema.Model);
        var response = endpoint.Invoke(controller, asyncEndpoint ? [body, context.RequestAborted] : [body]);
        var action = (ObjectResult)(response is Task<IActionResult> pending ? await pending : (IActionResult)response!);
        return Results.Text(JObject.FromObject(action.Value!).ToString(Newtonsoft.Json.Formatting.None),
            "application/json", statusCode: action.StatusCode);
    });
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single()), Timeout = TimeSpan.FromSeconds(30) };
    var expected = new Dictionary<string, Expected>();
    var round = 0;
    foreach (var concurrency in new[] { 12, 36 })
    {
        var latencies = new List<double>();
        var bursts = new List<double>();
        const int warm = 8, measured = 40;
        for (var pass = 0; pass < warm + measured; pass++)
        {
            var time = start.AddMinutes(round++);
            var stamp = time.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = devices.Take(concurrency).Select(async d =>
            {
                var id = d.Device.Id + "." + stamp;
                expected.Add(id, new(d.Device.Id, d.Card, d.Net, time));
                var json = new JObject { ["Id"] = id, ["NgayGio"] = stamp, ["Ngay"] = stamp[..8],
                    ["MayCan"] = d.Device.Id, ["TheId"] = d.Card, ["TrongLuongNhan"] = d.Net,
                    ["TrongLuongTare"] = .710m, ["MaNhanVien"] = "AB", ["MaLo"] = "L01", ["MaSize"] = "20X20",
                    ["MaThanhPham"] = "CM", ["MaLoaiNguyenLieu"] = "XOAITUOI", ["STT"] = 0 };
                using var data = new StringContent(json.ToString(Newtonsoft.Json.Formatting.None));
                data.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                await release.Task;
                var sent = Stopwatch.GetTimestamp();
                using var reply = await client.PostAsync("/backup-test", data);
                var text = await reply.Content.ReadAsStringAsync();
                var elapsed = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                var result = JObject.Parse(text);
                if ((int)reply.StatusCode != 200 || (string?)result["Id"] != id || (bool?)result["duplicated"] != false)
                    throw new InvalidOperationException($"Bad ACK {id} HTTP {(int)reply.StatusCode}: {text}");
                return elapsed;
            }).ToArray();
            var released = Stopwatch.GetTimestamp();
            release.SetResult();
            var samples = await Task.WhenAll(tasks);
            var burstMs = Stopwatch.GetElapsedTime(released).TotalMilliseconds;
            if (pass >= warm) { latencies.AddRange(samples); bursts.Add(burstMs); }
        }
        latencies.Sort(); bursts.Sort();
        Console.WriteLine("RESULT " + System.Text.Json.JsonSerializer.Serialize(new
        {
            variant = args[1], concurrency, measured = latencies.Count,
            p50Ms = P(latencies, .5), p95Ms = P(latencies, .95), p99Ms = P(latencies, .99), maxMs = latencies[^1],
            batchP95Ms = P(bursts, .95), totalBatchMs = bursts.Sum()
        }));
    }
    await app.StopAsync();

    // This block is deliberately after all timing samples.
    var rows = await schema.Set<HQ_PhieuCan>().AsNoTracking().ToListAsync();
    var duplicate = rows.Count - rows.Select(x => x.Id).Distinct().Count();
    var savedIds = rows.Select(x => x.Id).ToHashSet();
    var missing = expected.Keys.Count(x => !savedIds.Contains(x));
    var extra = rows.Count(x => !expected.ContainsKey(x.Id));
    var wrong = rows.Count(x => expected.TryGetValue(x.Id, out var e) &&
        (x.MayCan != e.Machine || x.TheId != e.Card || x.TheIdNhanVien != e.Card || x.TrongLuong != e.Net ||
         x.TrongLuongTare != .710m || x.NgayGio != e.Time || x.MaXuong != "1" || x.MaNhanVien != "AB" ||
         x.MaLoaiNguyenLieu != "XOAITUOI" || x.MaThanhPham != "CM" || x.MaSize != "20X20" || x.MaLo != "L01" || x.Status != 1));
    Console.WriteLine($"VERIFY expected={expected.Count} sql={rows.Count} missing={missing} duplicate={duplicate} wrong={wrong} extra={extra}");
    if (missing + duplicate + wrong + extra != 0) Environment.ExitCode = 1;
}
finally { await schema.Database.EnsureDeletedAsync(); }

static double P(List<double> values, double p) => values[(int)Math.Ceiling(p * values.Count) - 1];
static T Proxy<T>(Func<MethodInfo, object?[]?, object?> invoke) where T : class
{
    var proxy = DispatchProxy.Create<T, Stub>();
    ((Stub)(object)proxy).InvokeMethod = invoke;
    return proxy;
}
public class Stub : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> InvokeMethod = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => InvokeMethod(method!, args);
}
record Expected(string Machine, string Card, decimal Net, DateTime Time);
sealed class BenchController(IMayCansService machines, IMainService main, string connection, IModel model) : DataController(machines, main)
{
    protected override dbPMScontext CreateHqBackupDb() => new BenchDb(connection, model);
}
sealed class BenchDb(string connection, IModel model) : dbPMScontext(new DbContextOptionsBuilder<dbPMScontext>().UseSqlServer(connection).UseModel(model).Options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder b) { }
}
sealed class FixtureDb(string connection) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder b) => b.UseSqlServer(connection);
    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<HQ_PhieuCan>().HasIndex(x => new { x.MayCan, x.NgayGio });
        m.Entity<LichSuXuongMayCan>().HasIndex(x => new { x.MayCan, x.TuThoiGian });
    }
}
