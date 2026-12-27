# OPTIMIZATION_PLAN.md

Đọc `AGENTS.md` trước. **Trọng tâm: phiếu cân HQ và chấm công online. Chính xác và không mất dữ liệu trước, tốc độ sau.** Mỗi Step một commit. Số dòng là gợi ý, tìm theo tên hàm.

**Cơ sở:** đọc mã tĩnh, chưa build, chưa chạy với cân, chưa đo trên DB xưởng. "Cần xác nhận" là suy luận từ mã.
**V0 (verify chung):** `dotnet build PMSHub/PMSHub.csproj -c Release` không lỗi mới, rồi chạy harness ghi trong Step (cách chạy: `AGENTS.md` mục 6).

## Hiện trạng khi mất mạng
| Tình huống | Hub đang làm | Còn hở | Step |
|---|---|---|---|
| Online, mạng tốt | Khóa thẻ → máy → Id, kiểm tra ca, INSERT, COMMIT rồi mới báo xong | Không | 8 |
| Đứt mạng trước khi gói tới Hub | Hub không biết có phiếu | Chỉ cân mới giữ được | N1 | **Quan trọng nhất.** Theo hướng người dùng chọn (không thêm lưu SD/RAM): cân online không nhận được trả lời thì gửi lại **đúng Id và nội dung cũ**, tối đa 3 lần, rồi báo không kết nối được server. Thời gian chờ đề xuất 10s, 15s, 30s (chưa đo ở xưởng). Trong lúc gửi lại phải khóa lô/size/thành phẩm và không nhận phiếu mới. Đề xuất: hết 3 lần vẫn giữ phiếu đó và Id đó: chưa có trả lời không có nghĩa là chưa lưu. |
| SQL lỗi/timeout quanh lúc COMMIT | Đọc lại Id để biết đã lưu hay chưa (Step 1) | SQL chết hẳn thì vẫn `UNKNOWN` | 2 |
| COMMIT xong, đứt mạng trước khi cân nhận trả lời | Phiếu còn trong SQL, chỉ ghi Console | Như trên; Hub không phân biệt được với rổ thật thứ hai | 2, N1 |
| Cân offline gửi bù qua HTTP | Chống trùng theo Id, giữ giờ gốc, xưởng theo lịch sử; chỉ trả 200 sau COMMIT | Phiếu thiếu lịch sử xưởng **không được lưu** (người dùng chốt). Phiếu bị từ chối chỉ có log Console | 2, 5 |
| Gửi bù qua WSS theo đợt | Một phiếu lỗi thì cả đợt không lưu | Phiếu tốt bị kẹt theo | 4 |
| Lượt quẹt offline tới muộn hơn lượt mới | Từ chối `OUT_OF_ORDER`/409 | Lượt quẹt không được lưu ở server | 9 |
| Ca Vào mở lúc offline | Chỉ lưu thành phẩm, thiếu nguyên liệu/xưởng | Có mạng lại thì cân online bị từ chối "Ca cũ thiếu mã" | 10 |

## Danh sách Step
| Step | Việc | Ưu tiên | Rủi ro sửa |
|---|---|---|---|
| 1 | Xác minh phiếu `UNKNOWN` bằng cách đọc lại Id | **Đã có trong mã** | |
| 2 | Nhật ký phiếu bền trên đĩa và tự kiểm tra lại | **Đã xong** | |
| 3 | Gỡ bảng và trang `HQ_ChoDoiSoat` | **Đã xong** | |
| 4 | Đợt WSS: phiếu lỗi không chặn phiếu tốt | Cao | Vừa |
| 5 | Cùng Id nhưng khác `STT` | Chờ xác nhận | Thấp |
| 6 | Cân HQ luôn đi đường HQ | Cao | Vừa |
| 7 | Phát hiện phiếu có giờ tương lai | Vừa | Thấp |
| 8 | Rút ngắn thời gian giữ khóa | **Đã xong mã**, cần index trước khi deploy | |
| 9 | Ghi lại lượt quẹt offline bị từ chối | Cao | Thấp |
| 10 | Ca offline đủ nguyên liệu và xưởng | Cao | Vừa |
| 11 | Chấm công: xác minh sau lỗi, làm mới cache | Vừa | Thấp |
| 12 | Nhật ký giao tiếp: thêm máy chấm công | Cao (yêu cầu mới) | Thấp |
| 13 | WorkshopHub không chặn thread | Vừa | Thấp |

Thứ tự còn lại: 6 → 4 → 9 → 10 → 12 → 11 → 13 → 7. Step 4 và 9 ghi vào nhật ký của Step 2. Các Step khác độc lập.

**Người dùng đã chốt (2026-12-26):** chỉ lưu phiếu khi `LichSuXuongMayCan` có xưởng tại giờ cân. Thiếu lịch sử thì **không lưu**, không lấy xưởng hiện tại của máy để thay. Người dùng cũng cho biết bảng `HQ_ChoDoiSoat` không cần thiết; kế hoạch này bỏ bảng.

---

# Phần A: Phiếu cân

## Step 1: Xác minh phiếu UNKNOWN (đã có trong mã 2026-12-26, không làm lại)
**Mục tiêu:** khi ghi SQL lỗi giữa chừng, trả lời chắc chắn "đã lưu" hoặc "chưa lưu" nếu chứng minh được, để công nhân không quẹt lại một phiếu đã có.

**File:** `Services/HqOnlineWeightWriter.cs`, `Services/CommitService.HqOnline.cs`, `Services/ScaleOnlineMessages.cs`

**Thay đổi:**
- Thêm `HqOnlineWeightWriter.VerifyAsync(Func<dbPMScontext> createDb, DataLite data, string machine)`, trả `Found(item) | Absent | Conflict`:
  - context và transaction **mới**, `CancellationTokenSource` riêng 8s, command timeout 5s;
  - lấy applock `HQWeightBackup:<Id>` (Transaction, 5000ms), rồi mới đọc Id. Khóa này do transaction ghi cũ giữ, nên lấy được khóa nghĩa là transaction cũ đã kết thúc: thấy dòng là đã lưu, không thấy là chưa lưu;
  - có dòng thì so bằng `MatchesRequest`. Chỉ đọc, **không INSERT**.
- `CommitHqLiteCore`: thêm `catch` cho `SqlException | DbUpdateException | OperationCanceledException` ngay quanh `SaveAsync` (context cũ đã dispose):
  - `Found`: `result = new(item, true, null)`, đi tiếp luồng cũ (UI, tổng, `SAVED`);
  - `Absent`: `Fail("Chưa lưu phiếu. Quẹt lại")` với `NOT_SAVED`;
  - `Conflict`: `Fail(ConflictError)`;
  - `VerifyAsync` lỗi: ném lại lỗi **gốc**, giữ `UNKNOWN` như cũ.
- Không bọc phần sau COMMIT (UI, tổng, SETNHANVIEN).

**Verify:** V0 + `HqOnlineWeight --sql-localdb`, `HqStableSwipe`. Thêm check: (a) interceptor ném lỗi **sau** COMMIT: trả `SAVED`, đúng 1 dòng, 1 lần thêm UI; (b) ném lỗi **trước** COMMIT: `NOT_SAVED`, 0 dòng; (c) kết nối khác giữ khóa Id > 5s: `UNKNOWN`; (d) SQL tắt hẳn: `UNKNOWN`, không treo quá ngân sách.

## Step 2: Nhật ký phiếu bền trên đĩa và tự kiểm tra lại (đã xong 2026-12-27, không làm lại)
**Mục tiêu:** mọi phiếu ổn định đã tới Hub đều có dấu vết, kể cả khi SQL chết, Hub bị tắt hoặc phiếu bị từ chối. Hiện `HqFirmwareSend.Log` chỉ ghi Console; `ScaleTraceJournal` chỉ nằm trong RAM và chỉ chạy khi bật.

**File:** `Services/HqTicketJournal.cs` (mới), `Services/HqTicketRecheckService.cs` (mới, `BackgroundService`), `Services/CommitService.HqOnline.cs`, `Services/HqWeightBackupProcessor.cs`, `Services/ChatHub.cs` (`DeliverHqReply`), `PMSHub/Controllers/DataController.cs` (`SaveHqHttp`), `PMSHub/Program.cs`, `.gitignore`

**Thay đổi:**
- File `App_Data/ticket-journal/yyyyMMdd.jsonl` (ngoài `wwwroot`), giữ 30 ngày. Dòng: `utc, event, source, machine, id, card, time, kg, tare, lot, size, product, material, saveStatus, reason`.
- Sự kiện online: `RX` (sau khi `RequestError == null`, trước SQL), `RESULT` (`SAVED/NOT_SAVED/UNKNOWN`), `REPLY` (`SENT/UNCONFIRMED`).
- Sự kiện gửi bù: `REJECT` khi HTTP hoặc WSS backup ném `ArgumentException` (gồm thiếu lịch sử xưởng), kèm lý do và JSON gốc tối đa 8KB. **Chỉ để tra cứu**: vẫn không lưu phiếu, giữ nguyên 400/503 và nội dung trả về. Cùng `(id, hash nội dung, lý do)` chỉ ghi một lần mỗi ngày.
- Một luồng ghi duy nhất qua `Channel`. `RX` chờ `FlushAsync` tối đa 200ms rồi đi tiếp; lỗi đĩa chỉ báo log, **không** chặn hoặc đổi kết quả phiếu.
- `HqTicketRecheckService`: lúc khởi động đọc file hôm nay và hôm qua, sau đó chạy mỗi 5 phút. Với `RX` quá 2 phút mà chưa có `SAVED/NOT_SAVED`: đọc `HQ_PhieuCan` theo Id, ghi `RECHECK` với `SAVED` hoặc `ABSENT` và `LogWarning` khi `ABSENT`. Đọc SQL lỗi thì thử lại lần sau.
- `SAVED` + `UNCONFIRMED`, sau đó cùng máy, thẻ, kg, bì trong 2 phút có Id khác: ghi `SUSPECT_DUP` với hai Id. **Không chặn, không xóa, không gộp.**
- Không bao giờ tự INSERT `HQ_PhieuCan` từ nhật ký. Không tạo bảng hoặc trang mới.

**Verify:** V0 + `HqOnlineWeight`, `HqHttpBackup`, `HqWssLoad` (đều `--sql-localdb`), `HqWeightBackup`. Kill tiến trình giữa `RX` và COMMIT, mở lại: có dòng `RECHECK`. Tắt SQL rồi cân 5 phiếu: đủ 5 dòng `RX`. Gửi phiếu trước mốc lịch sử xưởng 3 lần: 400, 0 dòng trong `HQ_PhieuCan`, 1 dòng `REJECT`; bổ sung lịch sử rồi cân gửi lại cùng Id: lưu 1 phiếu. Thư mục chỉ đọc: cân vẫn lưu bình thường.

## Step 3: Gỡ bảng và trang HQ_ChoDoiSoat (đã xong 2026-12-26, không làm lại)
Đã gỡ khỏi mã nguồn; `HqHttpBackup`, `HqOnlineWeight`, `HqWeightBackup`, `HqStableSwipe` đạt. Không tạo lại bảng này. `_da-go-20261226/` là bản sao lưu, không commit.

## Step 4: Đợt WSS không bị một phiếu lỗi chặn
**Mục tiêu:** `HqWeightBackupProcessor.Process` chạy cả đợt `PHIEUCANADDS` trong một transaction; một phiếu sai làm toàn bộ phiếu tốt không được lưu, và gửi lại vẫn kẹt như vậy.

**File:** `Services/HqWeightBackupProcessor.cs`

**Thay đổi:**
- Tách thân hàm thành `ProcessOnce(records, ...)`. Đường nhanh giữ nguyên: cả đợt một transaction.
- Nếu đợt > 1 phiếu ném `ArgumentException`: rollback, rồi gọi `ProcessOnce` cho **từng phiếu**, mỗi phiếu một transaction, thứ tự `NgayGio, Id`. Phiếu lỗi ghi `REJECT` vào nhật ký (Step 2). Lỗi SQL thì dừng, không chạy tiếp.
- Id trùng trong đợt: nội dung giống hệt thì gộp; khác nội dung thì không lưu bản nào, ghi `REJECT` cho từng bản.
- **Phản hồi giữ kiểu cũ:** còn phiếu lỗi thì vẫn trả lỗi cho cả đợt, thông báo nêu số đã lưu/số lỗi và Id lỗi đầu tiên. Lần gửi lại, phiếu đã lưu được nhận ra theo Id. Chỉ trả kết quả từng phiếu sau khi bên Nhúng đồng ý (N4).

**Verify:** V0 + `HqWeightBackup`, `HqHttpBackup --sql-localdb`. Đợt 10 phiếu, phiếu 5 thiếu ca: SQL có 9; gửi lại: vẫn 9, không trùng; đồng bộ chấm công rồi gửi lại: đủ 10, trả thành công. SQL lỗi ở phiếu 4: 3 phiếu trước còn, đợt báo lỗi, gửi lại đủ.

## Step 5: Cùng Id nhưng khác STT *(chỉ làm khi đã xác nhận)*
**Mục tiêu:** phiếu online luôn lưu `STT = 0`; đường gửi bù lấy `STT` từ cân, và `MatchesExisting` yêu cầu bằng nhau. Nếu cân gửi lại một phiếu đã lưu online với `STT` khác 0, phiếu bị báo "Id đã có dữ liệu khác" mãi.

**Điều kiện:** bên Nhúng xác nhận (N3) hoặc nhật ký Step 2 có trường hợp chỉ lệch `STT`. Harness hiện **chủ ý** coi lệch STT là xung đột, nên cần người dùng duyệt đổi quy tắc.

**File:** `Services/HqWeightBackupProcessor.cs` (`MatchesExisting`), `tests/HqWeightBackup/Program.cs`, `tests/HqHttpBackup/Program.cs`

**Thay đổi:** thay `saved.STT == requested.STT` bằng `(saved.STT == 0 || requested.STT == 0 || saved.STT == requested.STT)`. Không cập nhật STT đã lưu. Các trường khác giữ so sánh chặt.

**Verify:** V0 + hai harness trên: 0 so với 5 được nhận là phiếu cũ, 3 so với 5 vẫn 400; số dòng không đổi.

## Step 6: Cân HQ luôn đi đường HQ
**Mục tiêu:** `UserService.Set` ghi `mayCan.WKv = wType` do client gửi. `wType` sai làm cân HQ rơi sang nhánh cũ, bỏ qua kiểm tra ca và chống trùng. `SendSelectedData/2` dùng reflection ghi mọi property của `MayCan`.

**File:** `Services/UserService.cs`, `Services/ChatHub.cs`

**Thay đổi:**
- `UserService.Set`: khi `mayCan.WKv == AppKV.Hq`, giữ khu theo catalog cho cả `MayCan` và `ClientInfo`, bỏ qua `wType`, log nếu lệch. Khu khác giữ nguyên.
- `SendSelectedData/2`: whitelist tên property (`HashSet<string>`, `Ordinal`), lấy từ `HqScaleSelection.IsSelector`, `switch` trong `SendSelectedData2` và danh sách bên Nhúng xác nhận. Tên lạ: bỏ qua và log.

**Verify:** V0 + `HqStableSwipe`, `WorkshopDeviceFilter`, `HqAttendanceDiagnosis --sql-localdb`. Máy HQ gọi `Auth` với `wType` khu khác vẫn vào `CommitHqLite`. Thử một cân thật trước khi triển khai.

## Step 7: Phát hiện phiếu có giờ tương lai
**Mục tiêu:** đường gửi bù từ chối giờ tương lai, đường online thì không. Đồng hồ cân chạy nhanh làm phiếu rơi sai ngày/ca.

**File:** `Services/CommitService.HqOnline.cs`, `Services/ScaleOnlineMessages.cs`, `ScaleAttendanceOptions`

**Thay đổi:** thêm `FutureTimeToleranceSeconds` (mặc định 120) và `RejectFutureTime` (mặc định `false`). Trong `prepare` (Id mới, không áp dụng cho gửi lại): `time > BusinessNow() + tolerance` thì ghi log máy và độ lệch; chỉ khi `RejectFutureTime = true` mới từ chối "Giờ cân sai. Kiểm tra giờ máy". Bật từ chối là quyết định của người dùng sau khi xem log.

**Verify:** V0 + `HqOnlineWeight --sql-localdb`. Lệch +60s: lưu; +10 phút: lưu và có log; bật cờ: `NOT_SAVED`, 0 dòng; gửi lại Id đã lưu vẫn `SAVED`.

## Step 8: Rút ngắn thời gian giữ khóa (đã xong mã 2026-12-27, không làm lại)
**Trước khi deploy:** chạy `docs/sql/20261227-IndexScaleAttendanceScanThoiGian.sql` trên DB xưởng, ngoài giờ sản xuất.

**Mục tiêu:** mỗi phiếu đang tính MAX trên **toàn bộ lịch sử thẻ** trong lúc giữ khóa; backup lọc và sắp lại toàn bộ lượt quẹt cho từng phiếu.

**File:** `Services/ScaleProductionAttendancePolicy.cs`, `Services/ScaleOnlineAttendanceService.cs`, `Services/ScaleSharedAttendanceService.cs`, `Services/HqWeightBackupProcessor.cs`

**Thay đổi:**
- `AttendanceTimes(db, card, DateTime after)`: đặt `ThoiGian > after` vào từng nhánh trước `Concat`. Nơi gọi: `latest != null` thay cho `latest > time`. Giữ một round trip và thông báo.
- `ScaleOnlineAttendanceService.Process` và `ScaleSharedAttendanceService.Process`: truy vấn `newest`/`latestTime` và `LatestScanTime` thêm cùng điều kiện khoảng.
- Backup: `preloadedScans.ToLookup(x => x.MaChamCong, StringComparer.Ordinal)`, lấy phần tử đầu có `ThoiGian <= item.NgayGio` (đã sắp giảm dần). Giữ truy vấn dự phòng.
- DBA kiểm tra các index trong `docs/sql/20261018-HqOnlineWorkContext.sql` đã có trên DB xưởng chưa (script `20261023-KiemTraTrienKhaiHQ-ReadOnly.sql`).

**Verify:** V0 + `HqOnlineWeight`, `ScaleOnlineWorkContext`, `HqHttpBackup` (đều `--sql-localdb`), `ScaleSharedAttendance`, `HqWeightBackup`. Biên: lượt quẹt đúng bằng giờ cân được nhận, muộn 1 giây bị từ chối. So logical reads trước/sau với thẻ nhiều lịch sử.

---

# Phần B: Chấm công

## Step 9: Ghi lại lượt quẹt offline bị từ chối
**Mục tiêu:** `POST api/chamcong/post` trả 409 `OUT_OF_ORDER` khi thẻ đã có lượt mới hơn; máy tại xưởng trả HTTP **200** kèm `success=false`, nên thiết bị chỉ xét mã HTTP có thể coi là xong. Cần có dấu vết trên server để quản lý bổ sung công.

**File:** `PMSHub/Controllers/ChamCongController.cs`, `PMSHub/Controllers/ChamCongTaiXuongController.cs`, `Services/WorkshopHub.cs` (cần nhật ký của Step 2)

**Thay đổi:**
- Khi kết quả là `OUT_OF_ORDER`, `MISSING_CHECK_IN`, `MULTIPLE_OPEN_SHIFTS`, `INVALID_SHIFT`, `INVALID_TRANSFER`, `ID_CONFLICT` hoặc thẻ chưa đăng ký: ghi `REJECT`, `source = CHAMCONG_HTTP | CHAMCONG_XUONG`, kèm lý do và JSON gốc. Gửi lại cùng nội dung chỉ ghi một lần mỗi ngày.
- **Giữ nguyên** mã HTTP và JSON trả về thiết bị.
- Không ghi: quẹt lặp (`AlreadyRecorded`), JSON sai, chấm công đang tắt.
- `AttendanceProcessor.Save` cho nơi gọi biết mã lý do nội bộ, không đưa vào JSON.
- **Không tự chèn vào giữa lịch sử, không tự tạo giờ Ra**: chèn muộn có thể đổi ca và phiếu đã lưu. Quản lý sửa bằng chức năng chấm công sẵn có.

**Verify:** V0 + `ScaleSharedAttendance`, `HqAttendanceDiagnosis --sql-localdb`. Vào 07:00 online cân A, Ra 11:00 offline cân B, Vào 13:00 online, sau đó B gửi bù 5 lần: 409, 1 dòng `REJECT`, `CheckInOut` không đổi.

## Step 10: Ca offline đủ nguyên liệu và xưởng
**Mục tiêu:** `ScaleSharedAttendanceService.Scan` chỉ lưu `MaThanhPham`. `ScaleWorkContext.FromSnapshot` cần đủ ba mã, nên ca mở lúc offline bị từ chối cân online cho đến khi quẹt Ra rồi Vào lại.

**File:** `PMSHub/Controllers/ChamCongController.cs`, `Services/ScaleSharedAttendanceService.cs`

**Thay đổi:**
- `ChamCongPostRequest` thêm `string? MaLoaiNguyenLieu` (tùy chọn). Có gửi thì kiểm tra tồn tại trong `HqLoaiNguyenLieus` như mã thành phẩm; sai thì 400.
- Nhánh tạo `newShift`: có nguyên liệu và `newShift.MaXuong` (lấy từ lịch sử xưởng tại giờ quẹt) thì ghi cả ba mã vào `ScaleAttendanceScan`.
- Không gửi nguyên liệu: giữ hành vi cũ. **Không** lấy nguyên liệu đang chọn hiện tại để đoán.
- Chỉ có tác dụng sau khi firmware gửi trường này (N5).

**Verify:** V0 + `ScaleSharedAttendance`, `ScaleOnlineWorkContext --sql-localdb`. Gửi bù Vào có đủ mã rồi cân online cùng ngữ cảnh: lưu được. Khác nguyên liệu: bị từ chối đúng thông báo. Payload cũ: kết quả như trước.

## Step 11: Chấm công online: xác minh sau lỗi và làm mới cache
**Mục tiêu:** lỗi quanh COMMIT đang trả "Vui lòng thử lại" dù có thể đã lưu; log chỉ có tên kiểu lỗi. `_productNameCache` không hết hạn; `_cardEmployeeCache`, `_deviceCache` giữ dữ liệu cũ tới 60s sau khi đổi thẻ/máy.

**File:** `Services/ScaleAttendanceProcessor.cs`, `Services/HubEmployeeCardCatalog.cs`, `Services/MayCansService.cs`

**Thay đổi:**
- `catch` cuối của `Process`: với lỗi SQL, mở context mới, khóa thẻ (`LockCard`), tìm `ChamCongId` trong `CheckInOuts` và `ScaleAttendanceScans`. Có và khớp thẻ/trạng thái/máy: trả `Success(..., duplicated: true)`. Không có: `SERVER_ERROR` như cũ. Không ghi lại. Log thêm mã lỗi SQL, không ghi chuỗi kết nối.
- `_productNameCache`: TTL 60s, không giữ `null`.
- Thêm `InvalidateEmployees()`, `InvalidateDevices()`; gọi sau khi `HubEmployeeCardCatalog.RefreshCoreAsync` publish và sau `MayCansService.ApplyCatalog/Update`.

**Verify:** V0 + `ScaleAttendanceProtocol`, `HqAttendanceDiagnosis --sql-localdb`. Ném lỗi sau COMMIT: trả thành công, 1 lượt. Đổi nhân viên của thẻ, phát tín hiệu: lượt kế tiếp nhận người mới.

## Step 12: Nhật ký giao tiếp: thêm máy chấm công
**Mục tiêu:** trang `/NhatKyGiaoTiepCan` xem được cả gói của máy chấm công tại xưởng, cùng chấm công gửi từ cân. Hiện trang chỉ liệt kê cân HQ; `WorkshopHub`, `api/chamcongtaixuong/post`, `api/chamcong/post` không ghi trace; heartbeat chỉ trace cân; lệnh `CHAMCONG` của cân có trace nhưng không có JSON và Id lượt quẹt.

**File:** `Services/HqTicketTrace.cs`, `Services/ChatHub.cs`, `Services/WorkshopHub.cs`, `PMSHub/Controllers/{ChamCongTaiXuongController,ChamCongController,DeviceController}.cs`, `PMSHub/Components/Pages/ScaleCommunicationJournal.razor`

**Thay đổi:**
- `enum ScaleTraceKind { Scale, Attendance }`; thêm `Kind` vào `Capture`, `ScaleTraceEntry`, `ScaleTraceStatus`, và tham số `kind` (mặc định `Scale`) cho `Start/Targets/Receive/Search`. Capture có thể là `Scale`, `Attendance` hoặc cả hai (`null`). Mã máy chấm công và mã cân có thể trùng, nên luôn so cả `Kind`.
- Máy chấm công: khi (và chỉ khi) `Targets(Attendance, device)`, lấy `WorkshopCode` từ `ThietBiChamCongTaiXuong` theo `DeviceCode`; không tin `Xuong` trong payload. Không bật trace thì không thêm truy vấn SQL.
  - `ChamCongTaiXuongController.Post`: `HTTP_REQUEST_JSON` → `HTTP_RESULT` (kèm JSON trả về, cả nhánh 400).
  - `WorkshopHub`: `Register` → `REGISTERED`, `CheckIn` → `CHAMCONG_RESULT`, `OnDisconnectedAsync` → `DISCONNECTED`. Dùng `HUB_RX`, `HUB_TX_START`, `HUB_TX_DONE`. Lấy mã máy của kết nối từ `Context.Items`, gán trong `Register`.
  - `DeviceController.Heartbeat`: không phải cân HQ thì thử `Attendance`.
- Chấm công từ cân (`Scale`): `ChatHub.SendData` truyền JSON cho cả `CHAMCONG`, `ticketId = ChamCongId`; đánh dấu JSON trả về. `ChamCongController.Post`: trace request/response cho cân HQ.
- `Sanitize`: thêm `ChamCongId, TrangThai, ThoiGian, Time, Cadem, Isforget, MaThietBi, Xuong, success, duplicated, message, MessStr, Code`. Mã thẻ (`TheId`, `MaTheTu`) chỉ hiện 4 ký tự cuối; `api/chamcong/post` gửi mã thẻ trong `Id`, cần che tương tự ở route này. Không hiện tên/mã nhân viên.
- Trang: tiêu đề "Nhật ký giao tiếp cân và máy chấm công"; thêm chọn **Loại máy** (Tất cả/Cân/Máy chấm công) ở phần bật và phần lọc; danh sách máy chấm công lấy theo `WorkshopCode` của xưởng đang đăng nhập; nhãn chiều "Máy → Hub", "Hub → máy"; cột "Máy / Id". Giữ route và bước xác nhận quản trị.
- Heartbeat dày có thể đẩy sự kiện khác khỏi 8.192 mốc: thêm ô "Ẩn heartbeat" (mặc định bật) và **không ghi** heartbeat khi ô này bật lúc Start.
- Kiểm tra trước: giá trị `WorkshopCode` trong DB có đúng mã xưởng của phiên đăng nhập không. Máy không khớp thì liệt kê "chưa gán xưởng", chỉ quản trị thấy.

**Verify:** V0 + `HqAttendanceDiagnosis --sql-localdb`, `HqStableSwipe`, `WorkshopDeviceFilter`. Bật JSON cho một máy chấm công, quẹt qua HTTP và SignalR: thấy đủ gói đến và trả lời, mã thẻ bị che. Máy xưởng khác không hiện. Quẹt Vào trên cân: có JSON và Id lượt quẹt. Tắt trace: không có truy vấn SQL thêm. Phiếu cân hiện như trước.

## Step 13: WorkshopHub không chặn thread
**Mục tiêu:** `Register`, `OnDisconnectedAsync`, `CheckIn` chạy EF đồng bộ; `AttendanceProcessor.Save` in JSON ra Console khi đang giữ khóa thẻ.

**File:** `Services/WorkshopHub.cs`, `PMSHub/Controllers/ChamCongTaiXuongController.cs`, `tests/HqAttendanceDiagnosis/WorkshopAttendanceChecks.cs`

**Thay đổi:** xóa khối `Console.WriteLine(JsonSerializer...)`. Thêm `SaveAsync` với cùng thứ tự khóa → tra Id → trạng thái → INSERT → COMMIT, chuyển mọi nơi gọi rồi bỏ `Save`. `Register`/`OnDisconnectedAsync` dùng EF async; `LastSeen` lấy giờ SQL như `UpdateDeviceHeartbeat`. JSON trả về không đổi.

**Verify:** V0 + `HqAttendanceDiagnosis --sql-localdb`. 50 lượt đồng thời cùng thẻ chỉ sinh chuỗi Vào/Ra hợp lệ; gửi lại cùng Id trả `duplicated = true`; ngắt kết nối thì `IsOnline = 0`.

---

# Phần C: Đề xuất cho bên Nhúng (Codex không sửa)
Hub không thể cứu phiếu chưa từng tới Hub, cũng không phân biệt được "quẹt lại một rổ" với "hai rổ thật" khi Id khác nhau. Chi tiết firmware: `OPTIMIZATION_PLAN.md` trong thư mục PhanBach.

| # | Đề nghị / câu hỏi |
|---|---|
| N1 | **Quan trọng nhất.** Ở chế độ online, lưu phiếu xuống SD (`Status=0`) kèm Id trước khi gửi. Mất kết nối hoặc `SaveStatus=UNKNOWN`: gửi lại **đúng Id và nội dung cũ**. Chỉ xóa khi nhận `SAVED` hoặc HTTP 200. Hiện cân có giữ phiếu online đang chờ không? |
| N2 | HTTP 400/409/503: giữ file, không cấp Id mới, giãn cách lần gửi. Tự quét cả thư mục các ngày trước. |
| N3 | `STT` trong JSON gửi bù là bao nhiêu? Có khi nào cân gửi bù phiếu đã gửi online không? |
| N4 | `PHIEUCANADDS`: cân có đọc được kết quả từng phiếu và đánh dấu theo Id không? |
| N5 | Đồng bộ chấm công gửi thêm `MaLoaiNguyenLieu` tại giờ quẹt. |
| N6 | Khi có mạng lại: gửi chấm công từ cũ đến mới, xong mới gửi phiếu cân, xong mới cho quẹt online. |
| N7 | Máy chấm công tại xưởng: lưu lượt quẹt khi server lỗi; đọc `success` trong JSON, không chỉ mã HTTP. |
| N8 | Bản firmware nào đang chạy ở xưởng? |

# Phần D: Làm sau
Chưa cần cho đợt này. Khi làm, viết lại thành Step đầy đủ.

| Việc | File | Hướng sửa |
|---|---|---|
| Báo cáo thành phẩm nhiều ngày chỉ ra ngày đầu | `Dao/Repos/HQ/HQ_PhieuCan.cs` `GetTongHopThanhPhams` | `toDate = toDate.Date` (đang gán `fromDate.Date`) |
| Dashboard HQ trả dữ liệu của người khác | `WebAPI/Controllers/HQ_PhieuCansController.cs` | Truy vấn theo tham số, cache theo key |
| `Reload()` danh mục làm rỗng cache | `ViewModels/Repos/HQ/HQ_{Size,ThanhPham,LoaiNguyenLieu}ViewModel.cs`... | Đọc xong mới gán `Items` (mẫu `HQ_LoViewModel.ReloadHq`) |
| Devices bỏ lần cập nhật cuối | `PMSHub/Components/Pages/Devices.razor` `MayCanChangedHandler` | Throttle có lần vẽ cuối |
| DAO dùng `@Ma` không tồn tại | `Dao/Repos/HQ/HQ_{Size,ThanhPham,LoChiTiet}.cs` | Đổi sang `Id`, đúng cột entity |
| Job đóng ngày, index trùng *(đo trước)* | `Services/*DayCloseService.cs`, `docs/sql` | Index theo `ThoiGian` |
| `.Result`, SQL nối chuỗi | `PMS/Controllers`, `Dao/Repos` | `await`/`Query`, tham số hóa |
| DI trùng, DbContext dùng chung, code chết | `PMSHub/Program.cs`, `Services/MainViewModel.cs` | Một instance, context theo thao tác |
| Tách `CommitLite`, CRUD lặp | `Services/CommitService.cs`, `Dao/Repos` | Chỉ di chuyển, có test trước |

Người dùng đã tạm bỏ (2026-12-26), không tự làm: lộ cấu hình DB, lưu phiếu XepKhuonRaCoi.

# Không làm
Hàng đợi ghi phiếu nền, tự retry INSERT, báo thành công trước COMMIT, chặn phiếu theo "cùng thẻ cùng kg", đổi Id/giờ của phiếu cũ, tự chèn lượt quẹt vào giữa lịch sử, `NOLOCK`, nới/bỏ applock, đổi isolation, cache tổng.
