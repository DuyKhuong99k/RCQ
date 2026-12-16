using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Models.Repos.Models;

namespace Services;

public static class ScaleWorkshopHistory
{
    public static string RequireBackupWorkshop(string? workshop, string ticketId)
    {
        if (string.IsNullOrWhiteSpace(workshop) || workshop.Length > 50)
            throw new ArgumentException($"Phiếu {ticketId}: chưa xác định xưởng tại giờ backup. Kiểm tra lịch sử chuyển xưởng.");
        return workshop;
    }

    // The callers load one machine's history in descending effective-time order.
    public static string? ResolveDescending(IReadOnlyList<LichSuXuongMayCan> history, DateTime time)
    {
        var start = 0;
        var end = history.Count;
        while (start < end)
        {
            var mid = start + (end - start) / 2;
            if (history[mid].TuThoiGian > time) start = mid + 1;
            else end = mid;
        }
        return start < history.Count ? history[start].MaXuong : null;
    }

    // Never infer an old workshop from today's MayCan configuration.
    public static string? Resolve(dbPMScontext db, string machine, DateTime time) =>
        db.LichSuXuongMayCans.AsNoTracking().Where(x => x.MayCan == machine && x.TuThoiGian <= time)
            .OrderByDescending(x => x.TuThoiGian).Select(x => x.MaXuong).FirstOrDefault();

    public static string? Resolve(IEnumerable<LichSuXuongMayCan> history, string machine, DateTime time) =>
        history.Where(x => x.MayCan == machine && x.TuThoiGian <= time)
            .OrderByDescending(x => x.TuThoiGian).Select(x => x.MaXuong).FirstOrDefault();

    public static Task<string?> ResolveAsync(dbPMScontext db, string machine, DateTime time,
        CancellationToken cancellation) => db.LichSuXuongMayCans.AsNoTracking()
            .Where(x => x.MayCan == machine && x.TuThoiGian <= time)
            .OrderByDescending(x => x.TuThoiGian).Select(x => x.MaXuong).FirstOrDefaultAsync(cancellation);

    public static DateTime BusinessNow() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).DateTime;
}
