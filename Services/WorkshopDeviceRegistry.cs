using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Models.Repos.Models;

namespace Services;

public sealed class WorkshopDeviceRegistry(Func<dbPMScontext> createDb)
{
    public sealed record DeviceOption(string Code, string Name, string Workshop, bool Online);
    public sealed record WorkshopOption(string Code, string Name);
    public sealed record Catalog(List<DeviceOption> Devices, List<WorkshopOption> Workshops);

    public async Task<Catalog> ListAsync(int admin, string workshop, CancellationToken token)
    {
        await using var db = createDb();
        await RequireAdminAsync(db, admin, workshop, token);
        var devices = await InScope(db, workshop).AsNoTracking().OrderBy(x => x.DeviceCode)
            .Select(x => new DeviceOption(x.DeviceCode, x.DeviceName, x.WorkshopCode, x.IsOnline)).ToListAsync(token);
        var workshops = await db.XiNghiep.AsNoTracking().Where(x => x.SuDung == true).OrderBy(x => x.Ma)
            .Select(x => new WorkshopOption(x.Ma, x.Ten ?? x.Ma)).ToListAsync(token);
        return new(devices, workshops);
    }

    public async Task SaveAsync(int admin, string workshop, string targetWorkshop, string code, string name,
        DeviceOption? original, CancellationToken token)
    {
        code = original?.Code ?? code.Trim();
        name = name.Trim();
        if (original == null && (code.Length is < 1 or > 50 || code.Any(char.IsControl) || code.Any(char.IsWhiteSpace)))
            throw new ArgumentException("Mã máy phải từ 1 đến 50 ký tự, không có khoảng trắng.");
        if (name.Length is < 1 or > 200 || name.Any(char.IsControl))
            throw new ArgumentException("Tên máy phải từ 1 đến 200 ký tự và không chứa ký tự điều khiển.");
        if (string.IsNullOrWhiteSpace(targetWorkshop) || targetWorkshop.Length > 100)
            throw new ArgumentException("Vui lòng chọn xưởng từ danh sách.");

        await using var db = createDb();
        await RequireAdminAsync(db, admin, workshop, token);
        var selected = await db.XiNghiep.AsNoTracking().Where(x => x.Ma == targetWorkshop && x.SuDung == true)
            .Select(x => x.Ma).SingleOrDefaultAsync(token)
            ?? throw new ArgumentException("Xưởng đã chọn không hợp lệ hoặc không còn sử dụng.");
        if (original != null)
        {
            var count = await InScope(db, workshop)
                .Where(x => x.DeviceCode == code && x.WorkshopCode == original.Workshop && x.DeviceName == original.Name)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.DeviceName, name)
                    .SetProperty(x => x.WorkshopCode, selected), token);
            if (count != 1) throw new ArgumentException("Thông tin máy đã thay đổi. Vui lòng mở lại hộp thoại.");
            return;
        }

        if (await db.ThietBiChamCongTaiXuongs.AnyAsync(x => x.DeviceCode == code, token))
            throw new ArgumentException("Mã máy chấm công đã tồn tại.");
        db.ThietBiChamCongTaiXuongs.Add(new WorkshopDevice { DeviceCode = code, DeviceName = name, WorkshopCode = selected });
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException ex) when (AttendanceRecordId.IsDuplicate(ex))
        { throw new ArgumentException("Mã máy chấm công đã tồn tại.", ex); }
    }

    public async Task DeleteAsync(int admin, string workshop, DeviceOption original, CancellationToken token)
    {
        await using var db = createDb();
        await RequireAdminAsync(db, admin, workshop, token);
        var count = await InScope(db, workshop).Where(x =>
            x.DeviceCode == original.Code && x.WorkshopCode == original.Workshop && x.DeviceName == original.Name && !x.IsOnline)
            .ExecuteDeleteAsync(token);
        if (count != 1)
            throw new ArgumentException("Máy đang kết nối hoặc thông tin đã thay đổi. Vui lòng kiểm tra lại.");
    }

    // Old auto-registered devices may report an empty or obsolete workshop code.
    private static IQueryable<WorkshopDevice> InScope(dbPMScontext db, string workshop) =>
        db.ThietBiChamCongTaiXuongs.Where(x => x.WorkshopCode == workshop ||
            !db.XiNghiep.Any(w => w.Ma == x.WorkshopCode && w.SuDung == true));

    private static async Task RequireAdminAsync(dbPMScontext db, int admin, string workshop, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(workshop) || !await db.NguoiDungs.AnyAsync(x =>
            x.Id == admin && x.IsAdmin == true && x.IsActive == true, token) ||
            !await db.XiNghiep.AnyAsync(x => x.Ma == workshop && x.SuDung == true, token))
            throw new UnauthorizedAccessException("Chỉ quản trị viên đang hoạt động được quản lý máy ở xưởng hợp lệ.");
    }
}
