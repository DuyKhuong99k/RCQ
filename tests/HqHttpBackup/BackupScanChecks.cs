using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Models.Repos.Models;
using Newtonsoft.Json.Linq;
using Services;
using Vars;
using Vars.Hubs;

/// <summary>WSS backup picks each ticket's swipe from one sorted lookup per card. Compared with filtering and
/// sorting the whole list for every ticket, as before. Own LocalDB.</summary>
internal static class BackupScanChecks
{
    private const string Machine = "97000001";

    public static async Task<int> RunAsync()
    {
        var connection = @"Server=(localdb)\MSSQLLocalDB;Database=RCQ_BackupScanTest_" + Guid.NewGuid().ToString("N") +
            ";Integrated Security=True;TrustServerCertificate=True";
        using var schema = new SchemaDb(connection);
        var previousConnection = AppViewModels.Base.Ins.ConnectionString2;
        try
        {
            schema.Database.EnsureCreated();
            AppViewModels.Base.Ins.ConnectionString2 = connection;
            schema.Add(new MayCan { Id = Machine, DisplayName = "BACKUP", WKv = AppKV.Hq, MaXuong = "1", SCode = "", Par1 = "", Par2 = "", Par3 = "", Par4 = "" });
            schema.Add(new LichSuXuongMayCan { MayCan = Machine, MaXuong = "1", TuThoiGian = new DateTime(2026, 1, 1) });
            var random = new Random(8);
            var number = 0;
            int saved = 0, rejected = 0, ties = 0;
            for (var round = 0; round < 60; round++)
            {
                var start = new DateTime(2026, 6, 1, 6, 0, 0).AddDays(round);
                var history = new List<CheckInOut>();
                var cards = new[] { $"SCAN{round}A", $"SCAN{round}B" };
                foreach (var card in cards)
                {
                    schema.Add(new TheTu { MaTheTu = card, MaNhanVien = "NV" + card, PCName = "TEST" });
                    schema.Add(new NhanVienDaiThanh { MaNhanVien = "NV" + card, MaHoSo = card, Name = card, IsHuman = true });
                    // Older than the preloaded window: only the fallback query can find it.
                    if (random.Next(2) == 0) Add(card, start.AddHours(-30), "Vào");
                    Add(card, start, "Vào");
                    for (var i = random.Next(0, 5); i > 0; i--)
                        Add(card, start.AddMinutes(random.Next(0, 6)), new[] { "Vào", "Ra", "Khác" }[random.Next(3)]);
                }
                void Add(string card, DateTime at, string status)
                {
                    // Equal times with Ids that SQL and .NET may order differently.
                    var id = $"{card}{new[] { ".", "-", "_", ".AUTO.", "a", "B" }[random.Next(6)]}{++number}";
                    var row = new CheckInOut { Id = id, MaChamCong = card, MaSoMay = random.Next(6) == 0 ? 97000002 : 97000001,
                        TenMay = "A", ThoiGian = at, TrangThai = status, MaXuong = "1" };
                    history.Add(row); schema.Add(row);
                }
                await schema.SaveChangesAsync();
                schema.ChangeTracker.Clear();
                ties += history.GroupBy(x => (x.MaChamCong, x.ThoiGian)).Count(x => x.Count() > 1);

                var seconds = Enumerable.Range(-1, 330).OrderBy(_ => random.Next()).Take(random.Next(1, 4))
                    .Append(random.Next(0, 6) * 60).Distinct().ToArray();
                var tickets = seconds.Select(second =>
                {
                    var time = start.AddSeconds(second).ToString("yyyyMMddHHmmss");
                    return new DataCoummunication { Id = Machine + "." + time, NgayGio = time, MayCan = Machine, TheId = cards[random.Next(2)],
                        MaLo = "L", MaSize = "S", MaThanhPham = "PERF", MaLoaiNguyenLieu = "NL", TrongLuong = 1.4m };
                }).ToArray();
                string? expected = null;
                foreach (var ticket in tickets)
                {
                    var error = OldDecision(schema, history, ticket);
                    if (error == null) continue;
                    expected = $"Phiếu {ticket.Id}: {error}";
                    break;
                }
                var reply = HqWeightBackupProcessor.Process(tickets, new ClientInfo { Id = Machine }, "PHIEUCANADDS", 16, true);
                var actual = reply.Item1 ? null : (string?)JObject.Parse(reply.Item2)["ErrorString"];
                var ids = tickets.Select(x => x.Id).ToArray();
                var rows = await schema.Set<HQ_PhieuCan>().CountAsync(x => ids.Contains(x.Id));
                if (reply.Item1 != (expected == null) || actual != expected || rows != (expected == null ? ids.Length : 0))
                    throw new Exception($"FAIL: đợt {round}: cũ={expected ?? "lưu"}, mới={actual ?? "lưu"}, số dòng={rows}");
                if (expected == null) saved++; else rejected++;
            }
            if (saved < 10 || rejected < 10 || ties < 10)
                throw new Exception($"FAIL: dữ liệu thử chưa đủ loại: lưu={saved}, từ chối={rejected}, trùng giờ={ties}");
            Console.WriteLine($"PASS: 60 đợt backup chọn lượt quẹt như cách cũ: {saved} lưu, {rejected} từ chối, {ties} nhóm lượt trùng giờ");
            return 1;
        }
        finally
        {
            AppViewModels.Base.Ins.ConnectionString2 = previousConnection;
            schema.Database.EnsureDeleted();
        }
    }

    private static string? OldDecision(SchemaDb schema, List<CheckInOut> history, DataCoummunication ticket)
    {
        var time = DateTime.ParseExact(ticket.NgayGio!, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var scan = history.Where(x => x.TrangThai is "Vào" or "Ra")
            .Where(x => x.MaChamCong == ticket.TheId && x.ThoiGian <= time)
            .OrderByDescending(x => x.ThoiGian).ThenByDescending(x => x.Id).FirstOrDefault();
        var error = HqWeightBackupProcessor.ValidateHistoricalScan(scan, int.Parse(Machine), time, 16);
        if (error == null && scan?.ThoiGian != time) return null;
        using var db = new Models.Repos.dbPMScontext(); // pinned to this LocalDB by RunAsync
        return (string?)typeof(ScaleSharedAttendanceService).GetMethod("HistoricalWeightError", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { db, ticket.TheId!, int.Parse(Machine), time, ticket.MaThanhPham!, 16 });
    }
}
