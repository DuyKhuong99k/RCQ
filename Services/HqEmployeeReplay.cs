using System.Globalization;
using Models.Repos.Models;

namespace Services;

// An explicit, Hub-local replay. Do not rewrite MNgay or create thousands of SQL journal rows.
public sealed class HqEmployeeReplay
{
    public sealed record Row(string Id, string? MaSo, string? Ten, bool IsPhucVu, bool IsBanKiem, string NgayGioTao);
    private sealed record Catalog(Row[] Rows, DateTimeOffset ExpiresAt);
    private sealed record Run(Catalog Catalog, DateTimeOffset LastRequest, bool UpdatesSent = false);
    private sealed class Machine
    {
        public Catalog? Pending;
        public Run? Active;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Machine> _machines = new(StringComparer.OrdinalIgnoreCase);

    public int Prepare(IEnumerable<string> machineIds, IEnumerable<NhanVienDaiThanh> employees)
    {
        var rows = employees.OrderBy(x => x.MaNhanVien, StringComparer.Ordinal).Select(x => new Row(
            x.MaNhanVien, x.MaHoSo, x.Name, x.IsPhucVu, x.IsBanKiem,
            x.MNgay.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture))).ToArray();
        var ids = machineIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var catalog = new Catalog(rows, DateTimeOffset.UtcNow.AddHours(2));
        lock (_gate)
        {
            foreach (var id in ids)
            {
                if (!_machines.TryGetValue(id, out var machine)) _machines[id] = machine = new();
                machine.Pending = catalog;
            }
        }
        return ids.Length;
    }

    public Row[]? GetPage(string machineId, bool updates, int pageIndex, int pageSize)
    {
        if (pageIndex < 1 || pageSize < 1) return null;
        lock (_gate)
        {
            if (!_machines.TryGetValue(machineId, out var machine)) return null;
            var now = DateTimeOffset.UtcNow;
            if (machine.Active is { } old && now - old.LastRequest > TimeSpan.FromMinutes(15))
            {
                machine.Pending ??= old.Catalog;
                machine.Active = null;
            }
            if (machine.Pending is { } queued && now >= queued.ExpiresAt) machine.Pending = null;
            if (machine.Active is null && machine.Pending is null)
            {
                _machines.Remove(machineId);
                return null;
            }

            // Only the firmware's update pass can start an explicit replay. "Download all"
            // calls Gets alone and cannot consume a pending repair without updating local IDs.
            if (machine.Active is null && updates && pageIndex == 1 && machine.Pending is { } pending)
            {
                machine.Active = new(pending, now);
                machine.Pending = null;
            }
            if (machine.Active is not { } active || (!updates && !active.UpdatesSent)) return null;

            var rows = active.Catalog.Rows;
            var offset = (long)(pageIndex - 1) * pageSize;
            var count = offset >= rows.Length ? 0 : Math.Min(pageSize, rows.Length - (int)offset);
            Row[] page = count == 0 ? [] : rows.AsSpan((int)offset, count).ToArray();
            machine.Active = active with { LastRequest = now, UpdatesSent = updates ? count < pageSize : active.UpdatesSent };
            // A short (or empty) page terminates each legacy download pass. The insert pass is last.
            if (!updates && count < pageSize)
            {
                machine.Active = null;
                if (machine.Pending is null) _machines.Remove(machineId);
            }
            return page;
        }
    }
}
