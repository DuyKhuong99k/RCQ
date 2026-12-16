-- Chạy từ SSMS. Chỉ đọc; không sửa schema, lịch sử hay phiếu cân.
USE [PMS_HQ];
GO
IF DB_NAME() <> N'PMS_HQ'
    THROW 50000, N'Hãy chọn đúng database PMS_HQ.', 1;

DECLARE @MaCan varchar(100) = NULL;      -- Ví dụ: '7779400'; NULL = tất cả cân
DECLARE @GioPhieu datetime2(7) = NULL;   -- Ví dụ: '2026-12-04T09:25:58'; giờ VN

SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS SqlServer;

-- 1. Bảng/hàm chính của luồng cân, chấm công, lịch sử và quản lý cân.
SELECT v.Ten, v.Loai, CASE WHEN OBJECT_ID(N'dbo.' + v.Ten, v.Loai) IS NULL
    THEN N'THIẾU HOẶC KHÔNG CÓ QUYỀN XEM' ELSE N'CÓ' END AS KetQua
FROM (VALUES (N'MayCan',N'U'),(N'XiNghiep',N'U'),(N'HQ_PhieuCan',N'U'),
    (N'CheckInOut',N'U'),(N'ScaleAttendanceScan',N'U'),(N'LichSuXuongMayCan',N'U'),
    (N'fn_XuongMayCanTaiThoiDiem',N'FN')) v(Ten,Loai);

-- 2. Chỉ liệt kê các cột chưa thấy. Kết quả rỗng = đã thấy đủ cột trong danh sách.
SELECT v.Bang, v.Cot
FROM (VALUES
    (N'MayCan',N'Id'),(N'MayCan',N'MaXuong'),(N'MayCan',N'WKv'),(N'MayCan',N'MType'),
    (N'MayCan',N'AType'),(N'MayCan',N'IPAddr'),(N'MayCan',N'Idx'),(N'MayCan',N'DisplayName'),
    (N'MayCan',N'IsSuDungMauThanhPham'),(N'XiNghiep',N'Ma'),(N'XiNghiep',N'SuDung'),
    (N'LichSuXuongMayCan',N'Id'),(N'LichSuXuongMayCan',N'MayCan'),
    (N'LichSuXuongMayCan',N'MaXuong'),(N'LichSuXuongMayCan',N'TuThoiGian'),
    (N'CheckInOut',N'Id'),(N'CheckInOut',N'VaoId'),(N'CheckInOut',N'MaXuong'),
    (N'CheckInOut',N'MaSoMay'),(N'CheckInOut',N'ThoiGian'),(N'CheckInOut',N'MaChamCong'),
    (N'CheckInOut',N'TrangThai'),(N'CheckInOut',N'CaDem'),(N'CheckInOut',N'Isforget'),
    (N'ScaleAttendanceScan',N'Id'),(N'ScaleAttendanceScan',N'VaoId'),
    (N'ScaleAttendanceScan',N'MaSoMay'),(N'ScaleAttendanceScan',N'ThoiGian'),
    (N'ScaleAttendanceScan',N'TrangThai'),(N'ScaleAttendanceScan',N'MaThanhPham'),
    (N'ScaleAttendanceScan',N'MaLoaiNguyenLieu'),(N'ScaleAttendanceScan',N'MaXuong'),
    (N'HQ_PhieuCan',N'Id'),(N'HQ_PhieuCan',N'Ngay'),(N'HQ_PhieuCan',N'NgayGio'),
    (N'HQ_PhieuCan',N'MayCan'),(N'HQ_PhieuCan',N'MaXuong'),(N'HQ_PhieuCan',N'MaLoaiNguyenLieu'),
    (N'HQ_PhieuCan',N'MaThanhPham'),(N'HQ_PhieuCan',N'MaNhanVien'),(N'HQ_PhieuCan',N'TheIdNhanVien'),
    (N'HQ_PhieuCan',N'TrongLuong'),(N'HQ_PhieuCan',N'TrongLuongTare'),
    (N'HQ_PhieuCan',N'ChiSanLuong'),(N'HQ_PhieuCan',N'Status')
) v(Bang,Cot)
WHERE COL_LENGTH(N'dbo.' + v.Bang, v.Cot) IS NULL
ORDER BY v.Bang,v.Cot;

-- 3. Kiểm tra danh mục + lịch sử; không đọc bảng phiếu cân.
-- Dùng SQL động có tham số để vẫn trả phần 1-2 khi bảng/cột lịch sử chưa tồn tại.
IF COL_LENGTH(N'dbo.MayCan',N'Id') IS NULL OR COL_LENGTH(N'dbo.MayCan',N'MaXuong') IS NULL
   OR COL_LENGTH(N'dbo.LichSuXuongMayCan',N'MayCan') IS NULL
   OR COL_LENGTH(N'dbo.LichSuXuongMayCan',N'MaXuong') IS NULL
   OR COL_LENGTH(N'dbo.LichSuXuongMayCan',N'TuThoiGian') IS NULL
BEGIN
    SELECT N'Bỏ qua kiểm tra lịch sử: thiếu bảng/cột hoặc quyền xem.' AS KetQua;
    RETURN;
END;

DECLARE @BayGio datetime2(7) = CONVERT(datetime2(7), SWITCHOFFSET(SYSDATETIMEOFFSET(), '+07:00'));
EXEC sys.sp_executesql N'
SELECT m.Id AS MaCan, m.MaXuong AS XuongDanhMuc, dau.TuThoiGian AS MocDauTien,
    hien.TuThoiGian AS MocHienTai, hien.MaXuong AS XuongTheoLichSuHienTai,
    CASE WHEN dau.TuThoiGian IS NULL THEN N''CHƯA CÓ LỊCH SỬ''
         WHEN hien.TuThoiGian IS NULL THEN N''CHƯA CÓ MỐC HIỆU LỰC''
         WHEN NULLIF(LTRIM(RTRIM(hien.MaXuong)),N'''') IS NULL THEN N''MỐC HIỆN TẠI KHÔNG CÓ XƯỞNG''
         WHEN LTRIM(RTRIM(hien.MaXuong)) <> ISNULL(LTRIM(RTRIM(m.MaXuong)),N'''') THEN N''LỆCH XƯỞNG DANH MỤC''
         ELSE N''OK'' END AS KiemTraHienTai,
    @GioPhieu AS GioPhieuKiemTra, lucCan.TuThoiGian AS MocApDungChoPhieu, lucCan.MaXuong AS XuongTaiGioPhieu,
    CASE WHEN @GioPhieu IS NULL THEN NULL
         WHEN lucCan.TuThoiGian IS NULL THEN N''KHÔNG CÓ MỐC <= GIỜ PHIẾU''
         WHEN NULLIF(LTRIM(RTRIM(lucCan.MaXuong)),N'''') IS NULL THEN N''MỐC ÁP DỤNG KHÔNG CÓ XƯỞNG''
         ELSE N''CÓ XƯỞNG TẠI GIỜ PHIẾU'' END AS KiemTraPhieuCu
FROM dbo.MayCan m
OUTER APPLY (SELECT TOP(1) h.TuThoiGian FROM dbo.LichSuXuongMayCan h
    WHERE h.MayCan = CONVERT(varchar(100), m.Id) ORDER BY h.TuThoiGian) dau
OUTER APPLY (SELECT TOP(1) h.TuThoiGian,h.MaXuong FROM dbo.LichSuXuongMayCan h
    WHERE h.MayCan = CONVERT(varchar(100), m.Id) AND h.TuThoiGian <= @BayGio ORDER BY h.TuThoiGian DESC) hien
OUTER APPLY (SELECT TOP(1) h.TuThoiGian,h.MaXuong FROM dbo.LichSuXuongMayCan h
    WHERE h.MayCan = CONVERT(varchar(100), m.Id) AND h.TuThoiGian <= @GioPhieu ORDER BY h.TuThoiGian DESC) lucCan
WHERE @MaCan IS NULL OR m.Id = @MaCan
ORDER BY m.Id;', N'@MaCan varchar(100), @GioPhieu datetime2(7), @BayGio datetime2(7)', @MaCan, @GioPhieu, @BayGio;
