# Khôi phục hợp nhất dữ liệu

Nhánh `feature/restore-merge` bổ sung lựa chọn khi khôi phục từ file SQLite và Google Drive:

1. **Khôi phục thay thế**: giữ nguyên hành vi cũ, sao lưu DB hiện tại rồi thay DB bằng bản sao lưu.
2. **Khôi phục hợp nhất**: giữ mọi lịch đang có ở máy hiện tại, thêm lịch chỉ có trong bản sao lưu, không xóa lịch.

## Quy tắc hợp nhất

- Khóa đối chiếu lịch: Mã bệnh nhân + Mã chỉ định + ngày hẹn + buổi.
- Nếu đã có đúng lịch ở cả hai nguồn, không tạo bản ghi trùng.
- Nếu một bản là `Đã trả lịch` / `Đã trả hẹn` và bản còn lại là `Đã hẹn`, trạng thái sau hợp nhất là đã trả.
- Nếu cùng Mã bệnh nhân + Mã chỉ định nhưng khác ngày hoặc buổi, không tự chọn lịch. Bản ghi nguồn bị bỏ qua và hiển thị trong báo cáo xung đột (tối đa 20 ví dụ).
- Lịch chỉ có trong DB hiện tại được giữ nguyên.
- Mỗi lần hợp nhất đều tạo bản sao lưu DB hiện tại trước khi thay đổi.

## Giới hạn cần lưu ý

- Giai đoạn này báo cáo xung đột để người dùng rà soát; chưa có màn hình giải quyết từng xung đột ngay trong ứng dụng.
- Không nhập AuditLog của DB nguồn vì ID SQLite có thể khác sau khi nhập.
- Cần kiểm thử với bản sao lưu thật đã ẩn danh, đặc biệt các DB cũ có schema khác phiên bản.
- Chưa tuyên bố build thành công cho đến khi GitHub Actions hoàn tất.
