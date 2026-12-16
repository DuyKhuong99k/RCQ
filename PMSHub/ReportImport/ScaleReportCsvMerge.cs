using System.Data;
using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Models.Repos.Models;
using Services;
using Vars;

namespace PMSHub.ReportImport;

public static class ScaleReportCsvMerge
{
    public sealed record TicketFields(string Lot, string Size, string Product, string Material,
        string? Employee, string Card, decimal Net, decimal Tare)
    {
        public static TicketFields From(HQ_PhieuCan row) => new(row.MaLo, row.MaSize, row.MaThanhPham,
            row.MaLoaiNguyenLieu, row.MaNhanVien, row.TheId, row.TrongLuong, row.TrongLuongTare);
    }
    public sealed record Correction(string Id, DateTime Time, TicketFields Before, TicketFields After);
    public sealed record Result(int Added, int Existing, int Nearest, int Manual, int Unresolved)
    {
        public IReadOnlyList<Correction> Corrections { get; init; } = [];
    }

    public static async Task<Result> RunAsync(ScaleReportSync.Report report, string workshop,
        string manualMaterial, bool save, CancellationToken cancellation = default,
        bool correctFromScale = false)
    {
        await using var db = new dbPMScontext();
        return await RunAsync(db, report, workshop, manualMaterial, save, cancellation, correctFromScale);
    }

    public static async Task<Result> RunAsync(dbPMScontext db, ScaleReportSync.Report report, string workshop,
        string manualMaterial, bool save, CancellationToken cancellation = default,
        bool correctFromScale = false)
    {
        var items = ScaleReportSync.Validate(report);
        if (items.Count == 0 || string.IsNullOrWhiteSpace(workshop))
            throw new ArgumentException("Thiếu phiếu hoặc xưởng đăng nhập.");
        await using var tx = save ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellation) : null;
        if (!await db.MayCans.AnyAsync(x => x.Id == report.Machine && x.WKv == AppKV.Hq && x.MaXuong == workshop, cancellation))
            throw new UnauthorizedAccessException("Cân không thuộc xưởng đăng nhập.");
        if (manualMaterial.Length != 0 && !await db.HqLoaiNguyenLieus.AnyAsync(x => x.Id == manualMaterial, cancellation))
            throw new ArgumentException("Mã nguyên liệu đã chọn không hợp lệ.");
        var nextDay = report.Day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var history = await db.LichSuXuongMayCans.AsNoTracking()
            .Where(x => x.MayCan == report.Machine && x.TuThoiGian < nextDay)
            .OrderByDescending(x => x.TuThoiGian).ToListAsync(cancellation);
        var saved = await db.HqPhieuCans.AsNoTracking()
            .Where(x => x.MayCan == report.Machine && x.Ngay == report.Day).ToListAsync(cancellation);
        var existing = saved.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var references = saved.Where(x => x.Status == 1 && x.MaXuong == workshop &&
                !string.IsNullOrWhiteSpace(x.MaLoaiNguyenLieu) &&
                ScaleWorkshopHistory.ResolveDescending(history, x.NgayGio) == workshop)
            .OrderBy(x => x.NgayGio).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var inserts = new List<HQ_PhieuCan>();
        var corrections = new List<Correction>();
        var originals = new List<HQ_PhieuCan>();
        int skipped = 0, nearest = 0, manual = 0, unresolved = 0;
        string? firstMissing = null;
        foreach (var item in items)
        {
            item.MaXuong = ScaleWorkshopHistory.RequireBackupWorkshop(
                ScaleWorkshopHistory.ResolveDescending(history, item.NgayGio), item.Id);
            if (item.MaXuong != workshop)
                throw new ArgumentException($"Phiếu {item.Id} không thuộc xưởng đăng nhập tại giờ cân. Không nạp file.");
            if (existing.TryGetValue(item.Id, out var previous))
            {
                if (previous.NgayGio != item.NgayGio || previous.MaXuong != item.MaXuong)
                    throw new ArgumentException($"Phiếu {item.Id} khác giờ cân hoặc xưởng đã lưu. Không ghi đè.");
                if (correctFromScale)
                {
                    var before = TicketFields.From(previous);
                    var after = TicketFields.From(item) with
                    {
                        // A legacy report does not carry this field. Never infer a replacement for an existing Id.
                        Material = string.IsNullOrWhiteSpace(item.MaLoaiNguyenLieu) ? before.Material : SameCode(before.Material, item.MaLoaiNguyenLieu),
                        Lot = SameCode(before.Lot, item.MaLo), Size = SameCode(before.Size, item.MaSize),
                        Product = SameCode(before.Product, item.MaThanhPham)
                    };
                    if (before != after)
                    {
                        corrections.Add(new(item.Id, item.NgayGio, before, after));
                        originals.Add(previous);
                        continue;
                    }
                }
                else if (previous.TrongLuong != item.TrongLuong || previous.TrongLuongTare != item.TrongLuongTare ||
                    previous.TheId != item.TheId ||
                    (!string.IsNullOrWhiteSpace(item.MaLoaiNguyenLieu) &&
                     !string.Equals(previous.MaLoaiNguyenLieu, item.MaLoaiNguyenLieu, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Phiếu {item.Id} khác dữ liệu đã lưu. Không ghi đè.");
                skipped++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(item.MaLoaiNguyenLieu))
            {
                var reference = FindNearest(references, item.NgayGio);
                if (reference != null) { item.MaLoaiNguyenLieu = reference.MaLoaiNguyenLieu; nearest++; }
                else if (manualMaterial.Length != 0) { item.MaLoaiNguyenLieu = manualMaterial; manual++; }
                else { firstMissing ??= item.Id; unresolved++; continue; }
            }
            inserts.Add(item);
        }
        if (save)
        {
            if (unresolved != 0)
                throw new ArgumentException($"Chọn nguyên liệu cho {unresolved} phiếu chưa có tham chiếu (ví dụ {firstMissing}). Chưa ghi SQL.");
            for (var i = 0; i < corrections.Count; i++)
            {
                var before = corrections[i].Before;
                var after = corrections[i].After;
                var row = db.Attach(originals[i]).Entity;
                row.MaLo = after.Lot;
                row.MaSize = after.Size;
                row.MaThanhPham = after.Product;
                row.MaLoaiNguyenLieu = after.Material;
                row.MaNhanVien = after.Employee;
                if (row.TheIdNhanVien == before.Card) row.TheIdNhanVien = after.Card;
                row.TheId = after.Card;
                row.TrongLuong = after.Net;
                row.TrongLuongTare = after.Tare;
            }
            db.HqPhieuCans.AddRange(inserts);
            await db.SaveChangesAsync(cancellation);
            await tx!.CommitAsync(cancellation);
        }
        return new(inserts.Count, skipped, nearest, manual, unresolved) { Corrections = corrections };
    }

    private static string SameCode(string existing, string incoming) =>
        string.Equals(existing, incoming, StringComparison.OrdinalIgnoreCase) ? existing : incoming;

    // Input is ordered by timestamp. On a tie prefer the earlier timestamp.
    public static HQ_PhieuCan? FindNearest(IReadOnlyList<HQ_PhieuCan> references, DateTime time)
    {
        int lo = 0, hi = references.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (references[mid].NgayGio < time) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return references.Count == 0 ? null : references[0];
        if (lo == references.Count || time - references[lo - 1].NgayGio <= references[lo].NgayGio - time)
            return references[lo - 1];
        return references[lo];
    }
}
