using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Models.Repos.Models;
using Vars;

internal static class ReloadComparison
{
    public static async Task RunAsync()
    {
        ThreadPool.SetMinThreads(100, 100); // Same setting as PMSHub for both query paths.
        Dapper.SqlMapper.AddTypeHandler(new Models.Repos.Handler.DateOnlyTypeHandler());
        foreach (var size in new[] { (Machines: 12, Tickets: 12_000), (Machines: 36, Tickets: 100_000) })
        {
            var name = "RCQ_ReloadCompare_" + Guid.NewGuid().ToString("N");
            var connection = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=True;TrustServerCertificate=True;Database=" + name;
            await using var fixture = new ReloadDb(connection);
            var day = new DateOnly(2026, 10, 22);
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            const int recentLimit = 15;
            const string selected = "97000000";
            const string workshop = "1";
            try
            {
                await fixture.Database.EnsureCreatedAsync();
                fixture.AddRange(Enumerable.Range(0, size.Machines).Select(i => new MayCan
                {
                    Id = (97000000 + i).ToString(), DisplayName = "RELOAD TEST", WKv = AppKV.Hq, MaXuong = workshop, Idx = i,
                    Par1 = "", Par2 = "", Par3 = "", Par4 = "", SCode = ""
                }));
                await fixture.SaveChangesAsync();
                await fixture.Database.ExecuteSqlInterpolatedAsync($@"
                    WITH N AS (SELECT TOP ({size.Tickets}) ROW_NUMBER() OVER(ORDER BY (SELECT NULL))-1 AS n
                        FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                    INSERT dbo.HQ_PhieuCan
                    (Id,STT,Ngay,NgayGio,MayCan,MaLo,MaSize,MaThanhPham,MaLoaiNguyenLieu,MaNhanVien,
                     MaNhanVienPhucVu,MaNhanVienBanKiem,TrongLuong,TrongLuongTare,ChiSanLuong,Status,TheId,TheIdNhanVien,GhiChu,MaXuong)
                    SELECT 'RELOAD.'+CONVERT(varchar(20),n),0,{midnight},DATEADD(second, CONVERT(int,n/{size.Machines}), {midnight}),
                        CONVERT(varchar(50),97000000+n%{size.Machines}),'L01','20X20','CM','XOAITUOI','AB','','',
                        1.520,0.710,1,1,'0001234567','0001234567','',CASE WHEN n%11=0 THEN '2' ELSE '1' END FROM N;");
                if (await fixture.Set<HQ_PhieuCan>().CountAsync() != size.Tickets) throw new InvalidOperationException("Fixture row count mismatch.");
                var expectedDetail = (await fixture.Set<HQ_PhieuCan>().AsNoTracking()
                    .Where(x => x.MayCan == selected && x.Ngay == day && x.MaXuong == workshop)
                    .ToListAsync()).OrderByDescending(x => x.NgayGio).ThenByDescending(x => x.Id, StringComparer.Ordinal)
                    .Take(recentLimit).Select(x => x.Id).ToArray();
                var legacy = new Dao.Repos.HQ.HQ_PhieuCan(connection);
                var before = new List<double>(); var after = new List<double>(); var details = new List<double>();
                for (var round = 0; round < 36; round++)
                {
                    // Alternate the order to reduce caching/order bias. Skip the first 6 warm-up pairs.
                    foreach (var old in round % 2 == 0 ? new[] { true, false } : new[] { false, true })
                    {
                        var tick = Stopwatch.GetTimestamp();
                        await using var db = new ReloadDb(connection);
                        var catalog = old
                            ? db.Set<MayCan>().AsNoTracking().OrderBy(x => x.Idx).ToList()
                            : await db.Set<MayCan>().AsNoTracking().OrderBy(x => x.Idx).ToListAsync();
                        var recent = old ? legacy.GetsLast<HQ_PhieuCan>(midnight, recentLimit) : [];
                        var elapsed = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                        if (catalog.Count != size.Machines || recent.Count != (old ? size.Machines * recentLimit : 0))
                            throw new InvalidOperationException("Catalog or legacy recent-ticket count mismatch.");
                        if (round >= 6) (old ? before : after).Add(elapsed);
                    }
                    var detailStart = Stopwatch.GetTimestamp();
                    await using var detailDb = new ReloadDb(connection);
                    // Same filters, order and cap as MayCansService.LoadRecentHqAsync.
                    var byScale = await detailDb.Set<HQ_PhieuCan>().AsNoTracking()
                        .Where(x => x.MayCan == selected && x.Ngay == day && x.MaXuong == workshop)
                        .OrderByDescending(x => x.NgayGio).ThenByDescending(x => x.Id).Take(recentLimit).ToListAsync();
                    var detailMs = Stopwatch.GetElapsedTime(detailStart).TotalMilliseconds;
                    if (!byScale.Select(x => x.Id).SequenceEqual(expectedDetail, StringComparer.Ordinal))
                        throw new InvalidOperationException("Detail selected the wrong scale/workshop or wrong rows.");
                    if (round >= 6) details.Add(detailMs);
                }
                Console.WriteLine("RELOAD " + JsonSerializer.Serialize(new
                {
                    size.Machines, size.Tickets, LegacyTicketRows = size.Machines * recentLimit,
                    NewTicketRows = 0, DetailTicketRows = expectedDetail.Length,
                    Before = Stats(before), After = Stats(after), OneDetail = Stats(details)
                }));
            }
            finally { await fixture.Database.EnsureDeletedAsync(); }
            Console.WriteLine("CLEANUP: GUID LocalDB fixture removed; no factory SQL or IIS.");
        }
    }

    private static object Stats(List<double> samples)
    {
        samples.Sort();
        double P(double p) => Math.Round(samples[(int)Math.Ceiling(samples.Count * p) - 1], 2);
        return new { Count = samples.Count, P50ms = P(.50), P95ms = P(.95) };
    }

    private sealed class ReloadDb(string connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder b) => b.UseSqlServer(connection);
        protected override void OnModelCreating(ModelBuilder m)
        {
            m.Entity<MayCan>();
            m.Entity<HQ_PhieuCan>().HasIndex(x => new { x.Ngay, x.MayCan, x.NgayGio });
        }
    }
}
