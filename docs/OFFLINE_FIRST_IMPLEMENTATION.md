# Offline-first cho máy khách Sổ hẹn CT

## Đã thêm vào nhánh

- Outbox nằm trong cùng `appointments.db` với lịch hẹn; không truy cập file SQLite máy chủ qua SMB.
- OperationId GUID ổn định cho từng thao tác; gồm ClientId, AppointmentId, loại thao tác, payload, RowVersion kỳ vọng, thời điểm UTC và số lần thử.
- Payload được mã hóa bằng Windows DPAPI CurrentUser; file hàng đợi không lưu JSON bệnh nhân dạng rõ.
- Payload Outbox được mã hóa bằng DPAPI CurrentUser.
- Tạo/đổi/trả/xóa một lịch đơn lẻ và ghi Outbox dùng chung một kết nối và transaction SQLite, tránh tình trạng lưu lịch thành công nhưng mất sự kiện đồng bộ khi ứng dụng đóng đột ngột.
- Xóa một lịch đơn lẻ phát sinh DeleteAppointment, mang theo SyncId và RowVersion kỳ vọng để máy chủ xử lý tombstone có kiểm soát.
- Xóa hàng loạt hiện vẫn là dọn dữ liệu cục bộ, chưa đồng bộ; cần khóa chức năng này trên môi trường nhiều máy cho đến khi có cơ chế quản trị xóa hàng loạt.
- Worker gửi tuần tự và giữ nguyên OperationId khi thử lại.
- HTTP 409 được lưu thành xung đột, giữ nguyên thao tác và phản hồi máy chủ.
- Khi khởi động lại, các thao tác đang gửi được đưa về Pending để gửi lại an toàn.
- Hỗ trợ mô hình thao tác tạo lịch, đổi lịch, trả hẹn và xóa lịch đơn lẻ.

## Cách tích hợp

1. `Database.Initialize()` tạo một ClientId ổn định trong bảng `SyncClientIdentity`.
2.  Các hàm `Database.Add`, `UpdateAppointmentSchedule`, `Return` và `DeleteAppointment` ghi payload đã mã hóa vào Outbox trong cùng transaction với cập nhật lịch.
3. `OfflineSyncStore` dùng chung file `appointments.db` để đọc/gửi hàng đợi và ghi trạng thái.
4. Khi máy chủ sẵn sàng, dùng `GetSummary` để hiển thị trạng thái và gọi Worker sau khi đã cấu hình xác thực.

## Chưa bật vận hành

Worker dự kiến gọi POST /api/v1/sync/operations qua HTTPS. Endpoint này chưa được triển khai ở máy chủ. Không kích hoạt worker từ giao diện và không phát hành dùng thật cho đến khi máy chủ xử lý transaction nguyên tử gồm kiểm tra vai trò, idempotency key, AppointmentId ổn định, RowVersion, chuyển trạng thái trả hẹn một chiều và AuditLog.

Commit hiện đã nối các hàm nghiệp vụ tạo/đổi/trả lịch với Outbox nguyên tử. Tuy vậy, đây chưa phải Offline-first hoàn chỉnh: chưa có API ghi máy chủ, xác thực theo từng ClientId, cấu hình worker, UI trạng thái/xung đột, đồng bộ danh sách từ máy chủ hoặc kiểm thử tích hợp Windows 7/11. Ứng dụng chưa tự đồng bộ khi có mạng và chưa được bật sử dụng thực tế.

Chỉ thử bằng dữ liệu giả lập. Cần IT bệnh viện phê duyệt lưu trữ cục bộ, chứng thư HTTPS và chính sách bảo vệ dữ liệu trước khi triển khai dữ liệu thật.


## Quy tắc quyền dữ liệu đã chốt cho mô hình nhiều máy

- Mọi máy khách ngang quyền đối với lịch: được tạo, đổi, trả hẹn và xóa từng lịch đơn lẻ. Các thao tác phải được máy chủ tiếp nhận và đồng bộ tới các máy khác.
- Máy chủ giữ dữ liệu lịch chính thức; máy khách không truy cập trực tiếp tệp SQLite của máy chủ.
- Xóa toàn bộ lịch chỉ được thực hiện từ giao diện quản trị chạy trực tiếp trên máy chủ. Máy khách không được gọi API để xóa toàn bộ.
- Máy chủ bắt buộc yêu cầu mật khẩu `0000` và một bước xác nhận cuối cùng hiển thị số lượng lịch sắp xóa. Nhập sai hoặc hủy thì không thay đổi dữ liệu.
- Mật khẩu phải được kiểm tra tại máy chủ, không chỉ dựa vào việc ẩn nút trên máy khách; cần giới hạn thử sai và không ghi mật khẩu vào nhật ký.

Đây là yêu cầu thiết kế đã thống nhất, chưa phải chức năng đã có. Chưa bật đồng bộ thật hoặc phát hành cho đến khi API và kiểm thử an toàn hoàn tất.


## Chuẩn bị bảng phía máy chủ

Cơ sở dữ liệu hiện được khởi tạo thêm các bảng `SyncClients`, `SyncOperations`, `SyncTombstones` và `SyncAdminAudit` để chuẩn bị quản lý máy khách, chống ghi trùng, lưu dấu xóa và nhật ký quản trị.

Các bảng này mới là cấu trúc lưu trữ, chưa được API sử dụng. Việc đồng bộ hai chiều, xử lý xung đột và xóa toàn bộ có xác thực vẫn chưa triển khai. Worker tiếp tục phải tắt.


## Token riêng cho từng máy

Đã thêm lớp `SyncClientRegistry` để đăng ký ClientId, xác thực token riêng, ghi nhận lần hoạt động và thu hồi máy khách. Cơ sở dữ liệu chỉ lưu SHA-256 của token. Các máy được xác thực riêng nhưng không phân cấp quyền tạo/đổi/trả/xóa lịch đơn lẻ.

Lớp này hiện mới là nền tảng, chưa được nối vào API hoặc giao diện ghép đôi. Chưa có cấp phát token thực tế cho máy khách; tiếp tục giữ Worker tắt.
