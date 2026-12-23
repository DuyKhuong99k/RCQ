using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using AppModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Models.Repos.Models;
using MvvmHelpers;
using Newtonsoft.Json.Linq;
using PMSHub.Controllers;
using Services;
using ViewModels.Repos.Hubs.IServices;
using WebAPI.Controllers;
using WebAPI.Models;

internal static class CatalogSignalSqlChecks
{
    public static async Task Run(DbContext schema, string connection, Action<bool, string> check)
    {
        var sql = new SqlConnectionStringBuilder(connection);
        if (sql.DataSource != @"(localdb)\MSSQLLocalDB" ||
            !sql.InitialCatalog.StartsWith("RCQ_AttendanceDiag_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(sql.InitialCatalog["RCQ_AttendanceDiag_".Length..], "N", out _))
            throw new InvalidOperationException("Refusing to use a non-fixture SQL database.");

        const string secret = "local-fixture-key-12345678901234567890";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var first = Hub(connection);
        var second = Hub(connection);
        var calls = new ConcurrentDictionary<(string host, CatalogArea area), int>();
        var client = new HttpClient(new Handler(request =>
        {
            var host = request.RequestUri!.Host;
            var area = (CatalogArea)int.Parse(request.RequestUri.Query[6..]);
            var call = calls.AddOrUpdate((host, area), 1, (_, count) => count + 1);
            if (host == "new.invalid" && area == CatalogArea.Employees && call == 1) return HttpStatusCode.ServiceUnavailable;
            var state = host == "old.invalid" ? first : second;
            var receiver = new CatalogRefreshController(state.Queue, Options.Create(new HubCatalogSignalOptions { SharedKey = secret }))
                { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            foreach (var header in request.Headers) receiver.Request.Headers[header.Key] = header.Value.ToArray();
            return receiver.Changed(area) is AcceptedResult ? HttpStatusCode.Accepted : HttpStatusCode.Unauthorized;
        }));
        using var sender = new HubCatalogNotifications(new Factory(client), Options.Create(new HubCatalogNotificationsOptions
            { SharedKey = secret, Targets = ["http://old.invalid:5152", "http://new.invalid:5153"] }),
            NullLogger<HubCatalogNotifications>.Instance);
        using var a = new HubCatalogSignalWorker(first.Queue, first.Catalog, NullLogger<HubCatalogSignalWorker>.Instance);
        using var b = new HubCatalogSignalWorker(second.Queue, second.Catalog, NullLogger<HubCatalogSignalWorker>.Instance);
        await first.Catalog.RefreshAsync(limit.Token);
        await second.Catalog.RefreshAsync(limit.Token);
        var firstCards = first.Main.VmThe.Items;
        var secondCards = second.Main.VmThe.Items;
        await Task.WhenAll(sender.StartAsync(limit.Token), a.StartAsync(limit.Token), b.StartAsync(limit.Token));
        try
        {
            const string id = "FIXTURE_T3765";
            await using (var db = new TestDb(connection, schema.Model))
            {
                var api = new NhanVienDaiThanhsController(db, sender);
                check(await api.InsertNhanVien(new() { MaNhanVien = id, MaHoSo = "HS01", Name = "Thử nhân viên tiếng Việt", Xuong = "2" }) is OkObjectResult,
                    "WebAPI thực sự INSERT hồ sơ và trả thành công trên SQL cách ly");
            }
            await Until(() => Current(first, id)?.MaHoSo == "HS01" && Current(second, id)?.MaHoSo == "HS01");
            check(Current(second, id)?.Name == "Thử nhân viên tiếng Việt" &&
                ReferenceEquals(firstCards, first.Main.VmThe.Items) && ReferenceEquals(secondCards, second.Main.VmThe.Items),
                "Hai Hub đọc đúng nhân viên vừa commit từ SQL, không tải thẻ theo tín hiệu Nhân viên");
            check(calls[("old.invalid", CatalogArea.Employees)] == 1 && calls[("new.invalid", CatalogArea.Employees)] == 2,
                "Hub mới lỗi HTTP tạm thời; chỉ Hub đó nhận thêm một lần");

            await using (var db = new TestDb(connection, schema.Model))
            {
                var api = new NhanVienDaiThanhsController(db, sender);
                check(await api.UpdateNhanVien(id, new() { MaNhanVien = id, MaHoSo = "HS02", Name = "Tên mới", Xuong = "2" }) is OkObjectResult,
                    "WebAPI thực sự UPDATE hồ sơ nhân viên trên SQL cách ly");
            }
            await Until(() => Current(first, id)?.MaHoSo == "HS02" && Current(second, id)?.MaHoSo == "HS02");
            check(await schema.Set<HQ_NhanVien_U>().AnyAsync(x => x.MaNhanVien == id && x.MaHoSo == "HS02", limit.Token),
                "Sửa mã hồ sơ cập nhật cả hai Hub và giữ đúng nhật ký HQ_NhanVien_U");

            var hitsAfterUpdate = calls.Values.Sum();
            await using (var db = new TestDb(connection, schema.Model))
            {
                var api = new NhanVienDaiThanhsController(db, sender);
                check(await api.InsertNhanVien(new() { MaNhanVien = id }) is BadRequestObjectResult,
                    "WebAPI từ chối mã nhân viên trùng trên SQL thực");
            }
            await Task.Delay(1400, limit.Token);
            check(calls.Values.Sum() == hitsAfterUpdate, "Ca lưu bị từ chối không gửi tín hiệu làm mới");

            var firstPeople = first.Main.VmNhanVien.Items;
            var secondPeople = second.Main.VmNhanVien.Items;
            var card = new TheTu { MaTheTu = "FIXTURE_CARD_001", MaNhanVien = id, NgayGio = new DateTime(2026, 10, 10), PCName = "TEST_ONLY" };
            schema.Add(card);
            await schema.SaveChangesAsync(limit.Token);
            sender.Committed(CatalogArea.Cards);
            await Until(() => first.Main.VmThe.Items.Any(x => x.MaTheTu == card.MaTheTu) && second.Main.VmThe.Items.Any(x => x.MaTheTu == card.MaTheTu));
            check(ReferenceEquals(firstPeople, first.Main.VmNhanVien.Items) && ReferenceEquals(secondPeople, second.Main.VmNhanVien.Items) &&
                  second.Main.VmThe.Items.Single(x => x.MaTheTu == card.MaTheTu).MaSo == "HS02",
                "Hai Hub nhận thẻ mới và JOIN đúng mã hồ sơ từ SQL, không tải lại danh mục Nhân viên");

            card.MaNhanVien = null; // deliberately keep the original timestamp
            await schema.SaveChangesAsync(limit.Token);
            sender.Committed(CatalogArea.Cards);
            await Until(() => first.Main.VmThe.Items.Single().MaNhanVien is null && second.Main.VmThe.Items.Single().MaNhanVien is null);
            check(second.Main.VmThe.Items.Single().NgayGio == card.NgayGio, "Hai Hub nhận thay đổi người gắn thẻ dù NgayGio không đổi");

            schema.Remove(card);
            await schema.SaveChangesAsync(limit.Token);
            sender.Committed(CatalogArea.Cards);
            await Until(() => first.Main.VmThe.Items.Count == 0 && second.Main.VmThe.Items.Count == 0);
            check(!await schema.Set<TheTu>().AnyAsync(limit.Token), "Xóa thẻ dưới SQL được phản ánh trên cả hai Hub");

            await using (var db = new TestDb(connection, schema.Model))
            {
                var api = new NhanVienDaiThanhsController(db, sender);
                check(await api.DeleteNhanVien(id) is OkObjectResult, "WebAPI thực sự DELETE hồ sơ trên SQL cách ly");
            }
            await Until(() => Current(first, id) is null && Current(second, id) is null);
            check(await schema.Set<HQ_NhanVien_D>().AnyAsync(x => x.MaNhanVien == id, limit.Token) &&
                  !await schema.Set<NhanVienDaiThanh>().AnyAsync(x => x.MaNhanVien == id, limit.Token),
                "Xóa hồ sơ cập nhật cả hai Hub và giữ lịch sử HQ_NhanVien_D");

            var machines = Enumerable.Range(1, 12).Select(i => $"98765{i:00}").ToArray();
            var now = DateTime.Now.AddHours(-2);
            var weighAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond);
            schema.AddRange(machines.Select(machine => new LichSuXuongMayCan
                { MayCan = machine, MaXuong = "2", TuThoiGian = weighAt.AddDays(-1) }));
            await schema.SaveChangesAsync(limit.Token);
            HQ_PhieuCan MakeTicket(int i) => HqHttpBackupWriter.Parse(JObject.FromObject(new
            {
                Id = $"{machines[i]}.{weighAt:yyyyMMddHHmmss}", MayCan = machines[i], NgayGio = $"{weighAt:yyyyMMddHHmmss}",
                MaLo = "TEST_LO", MaSize = "20X20", MaThanhPham = "CT", MaLoaiNguyenLieu = "001",
                MaNhanVien = $"TEST_NV_{i:00}", TheId = $"TEST_CARD_{i:00}", TrongLuongNhan = 2 + i, TrongLuongTare = 0
            }), machines[i]);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writes = machines.Select((_, i) => Task.Run(async () =>
            {
                await start.Task.WaitAsync(limit.Token);
                await using var db = new TestDb(connection, schema.Model);
                return HqHttpBackupWriter.Save(db, MakeTicket(i));
            }, limit.Token)).ToArray();
            var reads = new[] { first, second }.Select(async hub =>
            {
                await start.Task.WaitAsync(limit.Token);
                await hub.Catalog.RefreshSignaledAsync(HubEmployeeCardCatalog.Changes.Employees | HubEmployeeCardCatalog.Changes.Cards, limit.Token);
            }).ToArray();
            start.SetResult();
            await Task.WhenAll(reads.Concat(writes));
            var stored = await schema.Set<HQ_PhieuCan>().AsNoTracking().ToListAsync(limit.Token);
            check(writes.All(x => x.Result.Inserted) && stored.Count == 12 && stored.Select(x => x.Id).Distinct().Count() == 12 &&
                  stored.All(x => x.NgayGio == weighAt && x.MaXuong == "2" && x.TrongLuong == 2 + Array.IndexOf(machines, x.MayCan)),
                "12 cân giả gửi cùng giây trong lúc hai Hub đọc danh mục: SQL đủ 12 phiếu, đúng cân/xưởng/giờ/trọng lượng");
            await using var retryDb = new TestDb(connection, schema.Model);
            check(!HqHttpBackupWriter.Save(retryDb, MakeTicket(0)).Inserted && await schema.Set<HQ_PhieuCan>().CountAsync(limit.Token) == 12,
                "Gửi lại cùng Id và dữ liệu vẫn thành công, không ghi trùng sau lượt đọc danh mục");
        }
        finally
        {
            await Task.WhenAll(sender.StopAsync(CancellationToken.None), a.StopAsync(CancellationToken.None), b.StopAsync(CancellationToken.None));
            client.Dispose();
        }

        async Task Until(Func<bool> condition)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            while (!condition()) await Task.Delay(50, deadline.Token);
        }
    }

    private static NhanVienDaiThanh? Current(State state, string id) => state.Main.VmNhanVien.Items.SingleOrDefault(x => x.MaNhanVien == id);
    private sealed record State(IMainService Main, CatalogSignalQueue Queue, HubEmployeeCardCatalog Catalog);
    private static State Hub(string connection)
    {
        object Cache<T>(string property, ObservableRangeCollection<T> items)
        {
            var type = typeof(IMainService).GetProperty(property)!.PropertyType;
            var vm = RuntimeHelpers.GetUninitializedObject(type);
            type.GetProperty("Items")!.SetValue(vm, items);
            return vm;
        }
        var e = Cache("VmNhanVien", new ObservableRangeCollection<NhanVienDaiThanh>());
        var c = Cache("VmThe", new ObservableRangeCollection<TheTu>());
        var vm = DispatchProxy.Create<IMainService, ServiceProxy>();
        ((ServiceProxy)(object)vm).Handler = (method, _) => method.Name switch
            { "get_VmNhanVien" => e, "get_VmThe" => c, _ => throw new InvalidOperationException(method.Name) };
        return new(vm, new CatalogSignalQueue(), new FixtureCatalog(vm, connection));
    }
    private sealed class FixtureCatalog(IMainService main, string connection) : HubEmployeeCardCatalog(main)
    { protected override SqlConnection CreateConnection() => new(connection); }
    private sealed class Factory(HttpClient client) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => client; }
    private sealed class Handler(Func<HttpRequestMessage, HttpStatusCode> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(send(request))); }
}
