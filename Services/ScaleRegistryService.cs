using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Models.Repos.Models;
using Vars;

namespace Services;

public static class ScaleRegistryService
{
    public static async Task<List<MayCan>> ListAsync(int userId, string workshop)
    {
        await using var db = new dbPMScontext();
        await RequireAdminAsync(db, userId, workshop);
        return await db.MayCans.AsNoTracking().Where(x => x.WKv == AppKV.Hq && x.MaXuong == workshop)
            .OrderBy(x => x.Id).ToListAsync();
    }

    public sealed record WorkshopOption(string Code, string Name);

    public static async Task<List<WorkshopOption>> ListWorkshopsAsync(int userId, string workshop)
    {
        await using var db = new dbPMScontext();
        await RequireAdminAsync(db, userId, workshop);
        return await db.XiNghiep.AsNoTracking().Where(x => x.SuDung == true).OrderBy(x => x.Ma)
            .Select(x => new WorkshopOption(x.Ma, x.Ten ?? x.Ma)).ToListAsync();
    }

    public static async Task SaveAsync(ConfirmedAttendanceAdministrator admin, string workshop, string targetWorkshop,
        string id, string name, AppType mode, MayCan config, MayCan? original, bool delete, Func<string, bool> isConnected)
    {
        await using var db = new dbPMScontext();
        await RequireAdminAsync(db, admin.Id, workshop);
        id = original?.Id ?? id.Trim();
        name = name.Trim();
        if (original == null && (id.Length is < 1 or > 50 || !id.All(char.IsAsciiDigit)))
            throw new ArgumentException("Mã cân mới phải gồm chữ số, đúng mã trên thiết bị.");
        if (!delete && name.Length is < 1 or > 500)
            throw new ArgumentException("Tên cân phải có từ 1 đến 500 ký tự.");
        if (!delete && (config.MType is not ("BOARD" or "DESKTOP" or "NONE") || config.IPAddr?.Length > 200))
            throw new ArgumentException("Loại máy hoặc địa chỉ IP không hợp lệ.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        var resource = "ScaleWorkshop:" + id;
        await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource={resource},@LockMode='Exclusive',
                @LockOwner='Transaction',@LockTimeout=5000;
            IF @result<0 THROW 51001,N'Không thể khóa lịch sử xưởng của cân.',1;");
        var item = await db.MayCans.SingleOrDefaultAsync(x => x.Id == id);
        if (original == null)
        {
            if (item != null || await db.LichSuXuongMayCans.AnyAsync(x => x.MayCan == id))
                throw new ArgumentException("Mã cân đã tồn tại hoặc từng được sử dụng. Không cấp lại mã cũ.");
            if (!Enum.IsDefined(mode))
                throw new ArgumentException("Hình thức cân không hợp lệ.");
            if (string.IsNullOrWhiteSpace(targetWorkshop) || targetWorkshop.Length > 50 ||
                !await db.XiNghiep.AnyAsync(x => x.SuDung == true && x.Ma == targetWorkshop))
                throw new ArgumentException("Xưởng đã chọn không hợp lệ hoặc không còn sử dụng.");
            item = new MayCan
            {
                Id = id, MaXuong = targetWorkshop, WKv = AppKV.Hq, AType = mode,
                SCode = "", Par1 = "", Par2 = "", Par3 = "", Par4 = ""
            };
            db.MayCans.Add(item);
            var now = ScaleWorkshopHistory.BusinessNow();
            db.LichSuXuongMayCans.Add(new LichSuXuongMayCan
            {
                MayCan = id, MaXuong = targetWorkshop, TuThoiGian = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond))
            });
        }
        else
        {
            if (item == null || item.WKv != AppKV.Hq || item.MaXuong != workshop ||
                item.DisplayName != original.DisplayName)
                throw new ArgumentException("Thông tin cân đã thay đổi. Vui lòng mở lại trang và kiểm tra.");
            if (delete)
            {
                if (isConnected(id) || await db.HqPhieuCans.AnyAsync(x => x.MayCan == id) ||
                    (int.TryParse(id, out var machineNumber) &&
                    await db.CheckInOuts.AnyAsync(x => x.MaSoMay == machineNumber)))
                    throw new ArgumentException("Cân đang kết nối hoặc đã có dữ liệu cân/chấm công. Không thể xóa.");
                db.MayCans.Remove(item);
            }
        }
        if (!delete && item != null)
        {
            item.DisplayName = name;
            item.MType = config.MType;
            item.Idx = config.Idx;
            item.IPAddr = string.IsNullOrWhiteSpace(config.IPAddr) ? null : config.IPAddr.Trim();
            item.IsSuDungMauThanhPham = config.IsSuDungMauThanhPham;
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task<NguoiDung> RequireAdminAsync(dbPMScontext db, int userId, string workshop)
    {
        var user = await db.NguoiDungs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == userId && x.IsActive == true && x.IsAdmin == true);
        if (user == null)
            throw new UnauthorizedAccessException("Chỉ quản trị viên đang hoạt động được quản lý máy cân.");
        if (string.IsNullOrWhiteSpace(workshop) || workshop.Length > 50 ||
            !await db.XiNghiep.AnyAsync(x => x.Ma == workshop && x.SuDung == true))
            throw new UnauthorizedAccessException("Chưa xác định xưởng đang sử dụng.");
        return user;
    }
}
