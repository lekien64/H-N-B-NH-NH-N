# Trạng thái triển khai LAN

Nhánh: `feature/lan-sync-implementation`

## Đã thêm trong giai đoạn nền tảng

- Khung máy chủ LAN dùng `HttpListener`, tương thích .NET Framework 4.8 / C# 7.3.
- Chỉ chấp nhận HTTPS prefix; không tự tạo chứng thư và không tự mở firewall.
- Xác thực Bearer token với so sánh thời gian cố định.
- Endpoint đọc `GET /api/v1/health`.
- Endpoint đọc `GET /api/v1/appointments` với bộ lọc ngày, buổi, trạng thái, tiêm thuốc.
- Phản hồi JSON không chứa các cột nội bộ phục vụ sắp xếp.
- Endpoint ghi POST/PUT/DELETE bị khóa rõ ràng (HTTP 501) cho đến khi hoàn tất kiểm soát đồng thời và quyền theo vai trò.

## Chưa hoàn thành, chưa dùng để cài tại bệnh viện

- Chưa có giao diện chọn Máy chủ/Máy khách trong phần Cài đặt.
- Chưa nối vòng đời máy chủ vào MainWindow.
- Chưa có màn hình ghép đôi, cấp token, lưu token bằng DPAPI hoặc quản lý thu hồi máy khách.
- Chưa có client HttpClient và chưa chuyển màn hình danh sách sang đọc API.
- Chưa có API tạo lịch, đổi lịch, trả hẹn; chưa có RowVersion, idempotency key hoặc nhật ký client.
- Chưa có cơ chế nhập/hợp nhất hai cơ sở dữ liệu ban đầu.
- Chưa cấu hình chứng thư HTTPS hoặc Windows Firewall.
- Chưa chạy build/kiểm thử trên Windows 7 và Windows 11.

## Quy tắc an toàn

Không mở API qua HTTP thuần. Không chia sẻ file SQLite qua SMB. Không bật ghi từ máy khách cho đến khi hoàn thành RowVersion, idempotency, kiểm tra quyền và kiểm thử xung đột. Chỉ dùng dữ liệu giả lập trong giai đoạn phát triển.
