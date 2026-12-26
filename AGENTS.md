# AGENTS.md: RCQ-ProductMaterialWorkshop

Hệ thống PMS nhà máy: cân sản lượng, chấm công tại cân/xưởng, danh mục, báo cáo, tính lương. Luồng đang phát triển chính là **HQ** (`AppKV.Hq`). Các khu khác (Fillet, Định Hình, Xếp Khuôn, Phụ Phẩm...) là mã cũ vẫn phải chạy đúng.

## 1. Công nghệ
- .NET 8, solution `PMS_Net7.sln` (tên cũ, target là `net8.0`). Nullable/warning cũ rất nhiều: không sửa warning ngoài phạm vi.
- `PMSHub`: Blazor Server + SignalR + MVC API. UI Syncfusion Blazor 25.1.41, Blazored.LocalStorage, ClosedXML.
- `WebAPI`: REST + JWT. `PMS`: ASP.NET MVC (web quản trị, báo cáo), gọi `WebAPI` qua HTTP.
- SQL Server. **EF Core** (`dbPMScontext`) và **Dapper** (`Dao`) dùng song song. JSON: Newtonsoft. MVVM: CommunityToolkit.Mvvm.

## 2. Thư mục
| Thư mục | Vai trò |
|---|---|
| `PMSHub/` | Host hub: `Program.cs` (DI, middleware), `Controllers/` (API cho firmware), `Components/Pages/` (`Devices.razor` là màn chính), `ReportImport/` |
| `Services/` | Nghiệp vụ hub. HQ: `CommitService.HqOnline.cs`, `CommitService.HqBackup.cs`, `Hq*.cs`, `Scale*.cs`. Khu cũ: `CommitService.cs` (~8.500 dòng), `MayCansService.cs` |
| `WebAPI/Controllers/` | CRUD theo bảng, `[Route("api/[controller]/[action]")]`, `[Authorize]` |
| `PMS/Controllers/`, `PMS/Views/` | Web MVC; gọi API qua `Middlewares/MethodRESTFulAPIHelpers` |
| `Models/Repos/` | `dbPMScontext*.cs`, entity trong `Models/`, `Migrations/` |
| `Dao/Repos/HQ/` | Dapper, mỗi bảng một class: `qrInsert/qrUpdate/qrDelete/qrGetAll`. "HQ" ở đây chỉ là namespace, chứa cả khu cũ |
| `ViewModels/Repos/HQ/` | `*ViewModel.Instance`: singleton tĩnh, `Items` = cache danh mục trong RAM. `Repos/Hubs/IServices`: interface của hub |
| `AppViewModels/`, `AppModels/` | Cấu hình. `Base.Ins.ConnectionString` (Dapper) và `ConnectionString2` (EF) phải trỏ cùng một DB |
| `Vars/` | `AppKV` (khu vực), `Vars.Hubs` (DTO firmware: `DataLite`, `DataLiteRes`, `DataCoummunication`, `ClientInfo`) |
| `Interface/`, `SLMP/`, `PLCSlmpEx/` | PLC. `EAD/`: mã hóa. `ToolsEx/`, `Handlers/`: tiện ích |
| `tests/` | Console harness, **không phải xUnit** |
| `docs/`, `docs/sql/` | Quyết định thiết kế HQ và script SQL. Đọc trước khi sửa luồng HQ |

## 3. Luồng dữ liệu chính
**Cân online HQ** (đường nóng):
```
firmware → /chathub ChatHub.SendData("LITE") → CommunicationService.Route
→ CommitService.CommitLite → CommitHqLite
   HqScaleSelection.Capture → HqOnlineWeightWriter.ForMachine (tuần tự theo máy, chờ tối đa 15s)
   → SaveAsync: tx ReadCommitted, applock thẻ → máy → Id, tra Id, kiểm tra ca, INSERT HQ_PhieuCan, COMMIT
→ HqOnlineUi (UI, tách khỏi luồng lưu) → HqOnlineResponse (tổng) → SETNHANVIEN → ReceiveData
```
`SaveStatus`: `SAVED` / `NOT_SAVED` / `UNKNOWN`.

**Chấm công tại cân**: `SendData("CHAMCONG")` → `ScaleAttendanceProcessor.Process` → `ScaleOnlineAttendanceService.Process` → `CheckInOut` (ca gốc) + `ScaleAttendanceScan` (từng lượt quẹt, ngữ cảnh ca).

**Backup phiếu HQ**: WSS `PHIEUCANADD/PHIEUCANADDS` → `HqWeightBackupProcessor`; HTTP `POST api/data/post|postsilent` → `HqHttpBackupWriter`. Xưởng lấy từ `LichSuXuongMayCan` tại giờ cân.

**Đồng bộ chấm công offline của cân**: `POST api/chamcong/post` → `ChamCongController` → `ScaleSharedAttendanceService.Process`. Lượt cũ hơn lịch sử thẻ bị trả 409 `OUT_OF_ORDER`. Khi gửi bù: chấm công trước, phiếu cân sau.

**Chấm công tại xưởng** (độc lập với cân): `/workshophub` hoặc `POST api/chamcongtaixuong/post` → `AttendanceProcessor.Save` → `ChamCongTaiXuong`.

**Danh mục**: sửa ở WebAPI → tín hiệu ký HMAC `/api/catalog-refresh/changed` → `CatalogSignalQueue` → `HubCatalogSignalWorker` → `HubEmployeeCardCatalog` (thay nguyên danh sách). Có polling dự phòng.

**Nhật ký giao tiếp**: `/NhatKyGiaoTiepCan` đọc `ScaleTraceJournal` (`Services/HqTicketTrace.cs`): chỉ ghi khi bật, chỉ trong RAM, không phải bằng chứng đối soát phiếu.

**Khởi động**: `HqDatabaseStartup.InitializeAsync` lỗi thì dừng app, không nhận cân. Job nền: `DeviceHeartbeatMonitor`, `ScaleAttendanceDayCloseService`, `WorkshopAttendanceDayCloseService`.

## 4. Quy ước đặt tên
- Nghiệp vụ dùng tiếng Việt không dấu PascalCase: `PhieuCan`, `ThanhPham`, `NguyenLieu`, `NhanVien`, `Lo`, `Xuong`, `TheTu`. Hạ tầng dùng tiếng Anh.
- Khóa/mã: `MaXxx`; `HQ_*` dùng khóa `Id`, bảng cũ thường dùng `Ma`. Không suy đoán, mở entity để xem.
- Bảng `HQ_X` ↔ entity `HQ_X` ↔ `Dao.Repos.HQ.HQ_X` ↔ `HQ_XViewModel` ↔ `HQ_XsController`. Hậu tố `_U`/`_D` là nhật ký sửa/xóa.
- `VmXxx` trên `IMainService` là ViewModel. `MayCan` là máy cân, `WKv` là khu, `AType` là biến thể quy trình.
- Tên sai chính tả là hợp đồng, **không đổi**: `DataCoummunication`, `DataTranfer`, `PropetyName`, `SesssionService`.
- Script SQL: `docs/sql/yyyyMMdd-MoTa.sql`, chạy lại được, không nhúng vào startup.

## 5. Quy tắc bắt buộc
**Lưu phiếu HQ**
1. Không báo thành công trước `COMMIT`. Lỗi tổng/UI/log sau commit vẫn trả `SAVED`.
2. Không tự retry INSERT. Cùng `Id` thì đối chiếu rồi trả lại phiếu cũ, không ghi đè.
3. Giữ thứ tự khóa **thẻ → máy → Id** và tên resource applock. Không nới/thu hẹp khóa.
4. Không đổi isolation, không thêm `NOLOCK`, không chuyển sang hàng đợi ghi nền.
5. Không truy vấn danh mục bằng SQL trong đường cân online; dùng cache.
6. Không thêm cooldown kiểu "cùng số ký thì bỏ qua".
7. Trọng lượng `decimal(18,3)`, là net: không trừ bì lần hai, không làm tròn ngầm.

**Ca và xưởng**
8. Ngữ cảnh ca = thành phẩm + nguyên liệu + xưởng. Thẻ nhóm cũng cần ca khi cân online; ngoại lệ nhóm cũ chỉ có trong backup.
9. Phiếu cũ phải lấy xưởng từ `LichSuXuongMayCan` theo giờ cân, không lấy xưởng hiện tại của máy. Không có lịch sử tại giờ cân thì **không lưu phiếu**.
10. Giờ nghiệp vụ là UTC+7: dùng `ScaleWorkshopHistory.BusinessNow()`, không dùng `DateTime.Now` trong code HQ mới.
11. Không tạo giờ Ra giả. Thiếu Ra thì `Isforget = 1`.

**Tương thích**
12. Không đổi tên lệnh, khóa JSON, kiểu dữ liệu, thứ tự phản hồi với firmware. Thông báo HMI ≤ 40 ký tự và ≤ 64 byte UTF-8.
13. Không gửi lại lệnh/phản hồi đã timeout trên cùng kết nối; giữ cơ chế abort của `HqFirmwareSend`.

**An toàn khi sửa**
14. Không ghi secret vào code, log, tài liệu. Repo đang còn secret cũ: không sao chép giá trị ra ngoài.
15. Không dùng cấu hình/DB nhà máy để test. Test SQL chỉ chạy LocalDB với `--sql-localdb`.
16. Không ghi đè trên server: `appsettings*.json`, `wwwroot/JsonFuFunc/DatabaseConnectSetting.json`, `DataProtection-Keys/`, `App_Data/attendance-mode.json`. Publish cả project, không chép lẻ DLL.
17. Không tự chạy script SQL/migration. Riêng `docs/sql/20261017-ToiUuHieuNangHQPhieuCan.sql` Phần 2 bật RCSI `WITH ROLLBACK IMMEDIATE` (ngắt kết nối đang chạy): cần DBA duyệt.
18. Mỗi thay đổi một mục đích. Không reformat file lớn (`CommitService.cs`, `Devices.razor`, `NhanVienViewModel.cs`, `XuLyPhieuCanController.cs`).

**Viết code**
19. Bảng mới/luồng mới: EF async + `CancellationToken`, `using` cho context. Không dùng `.Result`/`.Wait()`.
20. SQL phải có tham số, không nối chuỗi. Dùng `throw;`, không dùng `throw e;`.
21. Cập nhật cache danh mục bằng cách đọc xong rồi gán `Items` mới; không `Clear()` danh sách đang dùng.
22. Log HQ qua `HqFirmwareSend.Log`; job nền dùng `ILogger`.

## 6. Build và kiểm tra
Chạy từ thư mục gốc. Nhiều harness tham chiếu DLL trong `PMSHub/bin/Release`, nên **phải build PMSHub trước**, nếu không sẽ test DLL cũ.
```powershell
dotnet build PMSHub/PMSHub.csproj -c Release
dotnet run --project tests/<Ten> -c Release -p:HubBuildConfiguration=Release          # không SQL
dotnet run --project tests/<Ten> -c Release -p:HubBuildConfiguration=Release -- --sql-localdb
```
| Sửa phần | Harness |
|---|---|
| Cân online | `HqOnlineWeight` (`--sql-localdb`), `HqStableSwipe`, `HqWssLoad` (`--sql-localdb`) |
| Backup | `HqWeightBackup`, `HqHttpBackup` (`--sql-localdb`) |
| Chấm công/ca | `ScaleAttendanceProtocol`, `ScaleSharedAttendance`, `ScaleOnlineWorkContext` (`--sql-localdb`), `HqAttendanceDiagnosis` (`--sql-localdb`) |
| UI/máy/thẻ chức năng | `WorkshopDeviceFilter`, `HqFunctionCards` (`--sql-localdb`) |

`tests/HqWeightDuplicate` và `tests/WssResponseDelay` chỉ còn `bin/obj`, không chạy được. Việc tối ưu nằm ở `OPTIMIZATION_PLAN.md`.
