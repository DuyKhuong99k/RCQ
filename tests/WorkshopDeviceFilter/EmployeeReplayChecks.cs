using Models.Repos.Models;
using Services;

internal static class EmployeeReplayChecks
{
    public static void Run(Action<bool, string> check)
    {
        var replay = new HqEmployeeReplay();
        var records = new[]
        {
            new NhanVienDaiThanh { MaNhanVien = "T3765", MaHoSo = "T3765", Name = "Trình", MNgay = new(2026, 12, 14) },
            new NhanVienDaiThanh { MaNhanVien = "T2850", MaHoSo = "T2850", Name = "Thủy", MNgay = new(2026, 10, 7) }
        };
        check(replay.Prepare(["A", "B"], records) == 2, "Chuẩn bị danh mục cho từng cân được chọn");
        check(replay.GetPage("C", true, 1, 1) is null && replay.GetPage("A", false, 1, 1) is null,
            "Không phát lại cho cân ngoài phạm vi hoặc tải tất cả trước khi chạy lượt cập nhật");
        var a = replay.GetPage("A", true, 1, 1);
        check(a is [{ Id: "T2850", NgayGioTao: "20261007000000" }], "Phát lại cả hồ sơ cũ, giữ ngày gốc");
        a = replay.GetPage("A", true, 2, 1);
        check(a is [{ Id: "T3765", MaSo: "T3765", Ten: "Trình" }], "T3765 nhận đúng mã và tên theo SQL");
        check(replay.GetPage("A", true, 3, 1) is [], "Tổng đúng bội số pageSize kết thúc bằng trang rỗng");
        records[0].Name = "Tên mới hơn";
        replay.Prepare(["A"], records);
        check(replay.GetPage("A", false, 1, 10) is [{ Id: "T2850" }, { Ten: "Trình" }],
            "Lượt thêm vẫn dùng cùng danh mục với lượt cập nhật nếu Hub bấm tải lại giữa chừng");
        check(replay.GetPage("A", true, 1, 10) is [{ Id: "T2850" }, { Ten: "Tên mới hơn" }] &&
            replay.GetPage("A", false, 1, 10)?.Length == 2 && replay.GetPage("A", true, 1, 10) is null,
            "Danh mục mới chờ lượt sau, hết lượt trở lại tải tăng dần");
        check(replay.GetPage("B", true, 1, 10) is [{ Id: "T2850" }, { Ten: "Trình" }], "Cân A không tiêu thụ lượt của cân B");
    }
}
