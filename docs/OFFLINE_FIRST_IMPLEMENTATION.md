# Offline-first cho máy khách Sổ hẹn CT

## Đã thêm vào nhánh

- Outbox SQLite riêng trên máy khách, không truy cập file SQLite máy chủ qua SMB.
- OperationId GUID ổn định cho từng thao tác; gồm ClientId, AppointmentId, loại thao tác, payload, RowVersion kỳ vọng, thời điểm UTC và số lần thử.
- Payload được mã hóa bằng Windows DPAPI CurrentUser; file hàng đợi không lưu JSON bệnh nhân dạng rõ.
- SQLite bật WAL và synchronous FULL.
- Worker gửi tuần tự và giữ nguyên OperationId khi thử lại.
- HTTP 409 được lưu thành xung đột, giữ nguyên thao tác và phản hồi máy chủ.
- Khi khởi động lại, các thao tác đang gửi được đưa về Pending để gửi lại an toàn.
- Hỗ trợ mô hình thao tác tạo lịch, đổi lịch và trả hẹn.

## Cách tích hợp

1. Khởi tạo OfflineSyncStore(clientId) trên máy khách.
2. Khi người dùng xác nhận tạo/đổi/trả, gọi Enqueue với AppointmentId ổn định, payload JSON và RowVersion hiện có.
3. Dùng GetSummary để hiển thị Chờ đồng bộ, Đang đồng bộ, Đã đồng bộ, Có xung đột và Lỗi.
4. Khi mạng sẵn sàng, gọi OfflineSyncWorker.SynchronizePendingAsync.
5. Xung đột phải được người dùng xem xét; không tự ghi đè hoặc bỏ hàng đợi.

## Chưa bật vận hành

Worker dự kiến gọi POST /api/v1/sync/operations qua HTTPS. Endpoint này chưa được triển khai ở máy chủ. Không kích hoạt worker từ giao diện và không phát hành dùng thật cho đến khi máy chủ xử lý transaction nguyên tử gồm kiểm tra vai trò, idempotency key, AppointmentId ổn định, RowVersion, chuyển trạng thái trả hẹn một chiều và AuditLog.

Commit này là nền tảng Outbox/worker, chưa phải Offline-first hoàn chỉnh. Chưa có cache danh sách/bản nháp cục bộ, chưa nối các nút tạo/đổi/trả hiện tại vào Outbox, chưa có API ghi máy chủ, màn hình xung đột, hoặc kiểm thử tích hợp Windows 7/11. Ứng dụng hiện tại chưa tự chuyển thao tác sang offline khi mất mạng.

Chỉ thử bằng dữ liệu giả lập. Cần IT bệnh viện phê duyệt lưu trữ cục bộ, chứng thư HTTPS và chính sách bảo vệ dữ liệu trước khi triển khai dữ liệu thật.
