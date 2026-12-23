# API báo hai Hub tải danh mục

Phạm vi: Nhân viên và Thẻ nhân viên. Không đổi Lô, firmware, cấu trúc hoặc dữ liệu SQL. Cần cập nhật WebAPI và hai Hub; không cần cập nhật site PMS/Báo cáo. Nên đối chiếu cấu hình IIS và dùng môi trường thử trước khi thay WebAPI nhà máy vì bản backup không chứng minh toàn bộ source trùng bản đang chạy.

1. Tạo một khóa ngẫu nhiên riêng (ít nhất 32 ký tự), giữ ngoài source. Trên cả hai site Hub và site WebAPI, cấu hình `HubCatalogNotifications__SharedKey` bằng cùng khóa.
2. Trên site WebAPI, đặt `HubCatalogNotifications__Targets__0` và `HubCatalogNotifications__Targets__1` thành URL gốc của hai Hub mà API truy cập được (gồm port hoặc đường dẫn ứng dụng nếu có). Dùng HTTPS nếu có. Không nhập `/api/catalog-refresh/changed` vào URL gốc. Đồng hồ các site cần đồng bộ.
3. Khi đã xác nhận thử tín hiệu tới cả hai Hub, đặt `EmployeeCardCatalogRefresh__Enabled=false` trên hai Hub để bỏ truy vấn kiểm tra định kỳ. Hoặc đặt `EmployeeCardCatalogRefresh__IntervalSeconds=1800` (giữ `Enabled=true`) nếu muốn một lần đối chiếu mỗi 30 phút để phòng thông báo mất khi IIS restart hoặc Hub ngừng lâu.

Thông báo chỉ chứa loại danh mục, không gửi hồ sơ. API xếp lệnh vào bộ nhớ sau khi lưu, không chờ HTTP trước khi trả kết quả. Nếu một Hub mất mạng, API thử lại tối đa ba lần cho Hub đó. HTTP 202 nghĩa là Hub đã nhận yêu cầu làm mới, không phải đã tải xong và không phải cân đã nhận dữ liệu. Hàng chờ ở bộ nhớ nên không bảo đảm phát lại sau khi tiến trình khởi động lại. Nút tải lại thủ công vẫn hoạt động; firmware offline vẫn cần thao tác Down phù hợp.
