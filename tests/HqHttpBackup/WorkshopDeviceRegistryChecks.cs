using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Models.Repos.Models;
using Services;

internal static class WorkshopDeviceRegistryChecks
{
    // Caller owns a disposable LocalDB database and has pinned the firmware hub's connection to it.
    public static async Task<int> RunAsync(DbContext schema, Func<dbPMScontext> factory)
    {
        var checks = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var admin = new NguoiDung { UserName = "FAKE_REGISTRY_ADMIN", Password = "TEST", DefaultKey = "", IsActive = true, IsAdmin = true };
        var operatorUser = new NguoiDung { UserName = "FAKE_OPERATOR", Password = "TEST", DefaultKey = "", IsActive = true, IsAdmin = false };
        schema.AddRange(admin, operatorUser,
            new XiNghiep { Ma = "WA", Ten = "Xưởng A", CodeId = "WA", SuDung = true },
            new XiNghiep { Ma = "WB", Ten = "Xưởng B", CodeId = "WB", SuDung = true },
            new XiNghiep { Ma = "OLD", Ten = "Không dùng", CodeId = "OLD", SuDung = false },
            new WorkshopDevice { DeviceCode = "UNASSIGNED", DeviceName = "Máy cũ", WorkshopCode = "OLD" });
        await schema.SaveChangesAsync(token);

        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAIL: workshop registry: " + label);
            checks++;
            Console.WriteLine("PASS: workshop registry: " + label);
        }
        async Task Reject<T>(Func<Task> action, string label) where T : Exception
        {
            try { await action(); }
            catch (T) { Check(true, label); return; }
            Check(false, label);
        }

        const string code = "WS_REG_TEST";
        var registry = new WorkshopDeviceRegistry(factory);
        Task Add(string workshop) => registry.SaveAsync(admin.Id, "WA", workshop, code, "Máy thử", null, token);
        var list = await registry.ListAsync(admin.Id, "WA", token);
        Check(list.Workshops.Select(x => x.Code).SequenceEqual(new[] { "WA", "WB" }) &&
            list.Devices.Any(x => x.Code == "UNASSIGNED"), "Chỉ chọn xưởng hoạt động, có thể gán máy cũ chưa có xưởng");
        await Reject<UnauthorizedAccessException>(() => registry.ListAsync(operatorUser.Id, "WA", token), "Không có quyền quản trị không mở được danh mục");
        foreach (var invalid in new[] { "", "NOT_FOUND", "OLD" })
            await Reject<ArgumentException>(() => Add(invalid), "Không thêm máy với xưởng trống/sai/ngừng dùng");

        await Add("WA");
        var option = (await registry.ListAsync(admin.Id, "WA", token)).Devices.Single(x => x.Code == code);
        Check(option.Name == "Máy thử" && option.Workshop == "WA" && !option.Online, "Thêm máy với đúng tên và xưởng");
        await Reject<ArgumentException>(() => Add("WA"), "Chặn mã máy trùng");
        await Reject<ArgumentException>(() => registry.SaveAsync(admin.Id, "WA", "", code, "Sửa", option, token),
            "Sửa cũng bắt buộc chọn xưởng");
        await Reject<ArgumentException>(() => registry.SaveAsync(admin.Id, "WB", "WB", code, "Sửa", option, token),
            "Không được sửa máy thuộc xưởng hoạt động khác");

        schema.Add(new WorkshopAttendance { Id = "WS_REG_TEST.20261225120000",
            ThietBi = code, Xuong = "WA", ThoiGian = new DateTime(2026, 12, 25, 12, 0, 0), TrangThai = "Vào" });
        await schema.SaveChangesAsync(token);
        await registry.SaveAsync(admin.Id, "WA", "WB", code, "Máy đã đổi tên", option, token);
        var moved = (await registry.ListAsync(admin.Id, "WB", token)).Devices.Single(x => x.Code == code);
        Check(moved.Name == "Máy đã đổi tên" && moved.Workshop == "WB" &&
            !(await registry.ListAsync(admin.Id, "WA", token)).Devices.Any(x => x.Code == code), "Đổi tên và chuyển xưởng, mã máy giữ nguyên");

        string? target = null;
        var caller = Proxy<ISingleClientProxy>((method, args) =>
        {
            if (method.Name != "SendCoreAsync") throw new InvalidOperationException(method.Name);
            target = (string?)args![0];
            return Task.CompletedTask;
        });
        using var hub = new WorkshopHub
        {
            Context = new RegistryConnection(),
            Clients = Proxy<IHubCallerClients>((method, _) => method.Name == "get_Caller" ? caller : throw new InvalidOperationException(method.Name))
        };
        await hub.Register(code, "WA", "Tên firmware cũ");
        var online = await schema.Set<WorkshopDevice>().AsNoTracking().SingleAsync(x => x.DeviceCode == code, token);
        Check(online.WorkshopCode == "WB" && online.DeviceName == moved.Name && online.IsOnline && target == "REGISTERED",
            "Firmware đăng ký lại không ghi đè tên hoặc xưởng, vẫn cập nhật kết nối");
        await Reject<ArgumentException>(() => registry.DeleteAsync(admin.Id, "WB", moved, token), "Không xóa máy đang online");
        await hub.OnDisconnectedAsync(null);
        await registry.DeleteAsync(admin.Id, "WB", moved, token);
        Check(!await schema.Set<WorkshopDevice>().AnyAsync(x => x.DeviceCode == code, token) &&
            await schema.Set<WorkshopAttendance>().AnyAsync(x => x.ThietBi == code && x.Xuong == "WA", token),
            "Xóa máy offline không xóa hoặc chuyển các lượt chấm công đã ghi");
        return checks;
    }

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, MockService>();
        ((MockService)(object)proxy).Handler = handler;
        return proxy;
    }

    private sealed class RegistryConnection : HubCallerContext
    {
        public override string ConnectionId => "TEST_WORKSHOP_REGISTRY";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }
}
