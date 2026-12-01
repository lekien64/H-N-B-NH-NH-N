# Thiết kế đồng bộ LAN cho Sổ hẹn CT (2 máy)

## 1. Quyết định kiến trúc

- Máy 1 là máy chủ LAN và là nguồn dữ liệu chuẩn. Máy này luôn bật trong giờ làm việc.
- Máy 2 là máy khách LAN.
- Giữ SQLite hiện tại trên máy 1. Chỉ tiến trình máy chủ trên máy 1 được mở trực tiếp file `%LOCALAPPDATA%\\PatientAppointmentManager\\appointments.db`.
- Máy 2 không mở/chia sẻ file SQLite qua SMB/Windows Share. Máy 2 gọi API qua mạng LAN.
- Google Drive tiếp tục chỉ làm sao lưu/khôi phục, không tham gia đồng bộ trực tiếp.
- Chưa cần Supabase hay máy chủ Internet cho mô hình 2 máy cùng LAN.

## 2. Sơ đồ

```text
Máy 1 (Windows, luôn bật)
  Sổ hẹn CT - chế độ Máy chủ
    - WPF giao diện hẹn bệnh nhân
    - LAN API (HttpListener, .NET Framework 4.8)
    - SQLite cục bộ (nguồn dữ liệu chuẩn)
    - Google Drive backup
            |
            | HTTPS trong mạng LAN
            |
Máy 2 (Windows)
  Sổ hẹn CT - chế độ Máy khách
    - WPF giao diện trả hẹn
    - LAN API client (HttpClient)
    - Không mở SQLite lịch hẹn cục bộ
```

## 3. Tương thích nền tảng

Dự án hiện là WPF `.NET Framework 4.8`, C# 7.3, SQLite 1.0.119 và CefSharp 109. Giữ nguyên các thành phần này để không phá khả năng chạy Windows 7 SP1 đã đặt ra. Dùng `HttpListener`/ `HttpClient` có sẵn trong .NET Framework thay vì bắt buộc thêm runtime ASP.NET Core mới.

## 4. API dự kiến

Base URL ví dụ: `https://<IP-may-1>:47821/api/v1`. Port chỉ là đề xuất, cần kiểm tra không bị phần mềm khác sử dụng.

| API | Mục đích | Quyền |
|---|---|---|
| GET /health | Kiểm tra máy chủ và phiên bản | Máy đã ghép đôi |
| GET /appointments?from=&to=&shift=&status= | Tải danh sách theo bộ lọc | Máy hẹn/trả |
| GET /appointments/{id} | Xem chi tiết | Máy hẹn/trả |
| POST /appointments | Tạo lịch | Máy hẹn |
| PUT /appointments/{id}/schedule | Đổi ngày/buổi | Máy hẹn |
| POST /appointments/{id}/return | Trả hẹn | Máy trả |
| GET /changes?since= | Lấy các thay đổi kể từ cursor | Máy hẹn/trả |

Mọi thao tác ghi phải chạy transaction trên máy 1, ghi AuditLog và trả về bản ghi mới cùng row_version. Không cung cấp API xóa cứng lịch trong luồng đồng bộ thông thường.

## 5. Đồng bộ giao diện

- Máy khách tải dữ liệu khi mở màn hình danh sách.
- Máy chủ phát thông báo thay đổi qua SignalR/WebSocket nếu phù hợp; phương án đơn giản ban đầu là polling có điều kiện mỗi 3-5 giây hoặc long-polling. Cần chọn sau khi kiểm thử mạng và thư viện tương thích.
- Khi có thay đổi, máy khách tải lại phần dữ liệu bị ảnh hưởng, không tải toàn bộ bảng nếu không cần.
- Sau khi mất mạng, máy khách chuyển sang trạng thái chỉ xem dữ liệu cache gần nhất kèm nhãn "Dữ liệu có thể chưa mới". Không cho tạo/đổi/trả hẹn khi mất kết nối máy chủ. Khi kết nối lại, gọi GET /changes để bù thay đổi.
- Máy 1 cập nhật giao diện cục bộ ngay sau khi transaction thành công.

## 6. Chống xung đột

- Bổ sung `ServerId` GUID ổn định cho mỗi lịch; không dùng riêng Mã BN làm khóa.
- Thêm `RowVersion` tăng sau mỗi cập nhật.
- Client gửi row_version đã đọc khi đổi lịch/trả hẹn.
- Nếu row_version hiện tại trên máy chủ khác với bản client gửi, trả HTTP 409 Conflict; giao diện hiển thị dữ liệu mới nhất và yêu cầu người dùng xác nhận lại.
- Trả hẹn là thao tác một chiều trong luồng thường: chỉ chuyển từ "Đã hẹn" sang "Đã trả lịch". Nếu lịch đã được máy kia trả, máy tiếp theo nhận thông báo "Lịch đã được trả trước đó".
- Không tự động đưa lịch đã trả về trạng thái đang hẹn.

## 7. Ghép đôi và bảo mật

Dữ liệu gồm họ tên, mã bệnh nhân và lịch khám, vì vậy không được mở API không xác thực chỉ vì đang ở mạng nội bộ.

- Máy chủ chỉ bind vào địa chỉ LAN riêng, không bind `0.0.0.0` nếu không cần thiết; không mở port trên router ra Internet.
- Dùng HTTPS với chứng thư được IT bệnh viện cấp hoặc chứng thư nội bộ được cài tin cậy trên hai máy. Không dùng HTTP thuần cho dữ liệu bệnh nhân.
- Ghép đôi máy khách bằng mã dùng một lần do máy chủ tạo; sau ghép đôi, cấp token riêng cho từng máy và lưu bằng Windows DPAPI CurrentUser.
- Giới hạn quyền theo vai trò: máy hẹn (tạo/đổi lịch), máy trả (trả hẹn), quản trị (cấu hình/backup). Vai trò là quyền ứng dụng, không thay thế tài khoản người dùng Windows.
- Ghi nhật ký máy/client ID, người dùng Windows, thao tác và thời điểm. Không ghi token hoặc thông tin xác thực vào log.
- Firewall Windows chỉ cho phép port API từ subnet LAN bệnh viện đã được IT xác nhận.

## 8. Khởi động và độ sẵn sàng

- Máy 1 có lựa chọn "Bật máy chủ LAN" và trạng thái rõ ràng: Đang chạy / Chưa chạy / Mất chứng thư / Lỗi cổng.
- Có thể cấu hình tự khởi động ứng dụng khi đăng nhập Windows; không cài Windows Service ở giai đoạn đầu để giảm thay đổi.
- Nếu máy 1 tắt, máy 2 báo "Không kết nối được máy chủ Sổ hẹn CT"; không chuyển âm thầm sang ghi SQLite riêng.
- Máy 1 nên có IP tĩnh hoặc DHCP reservation do IT bệnh viện cấu hình. Không tự giả định IP.
- Có backup cục bộ trước thao tác khôi phục và backup Google Drive theo lịch hiện có.

## 9. Chuyển dữ liệu ban đầu (rất quan trọng)

Hai máy có thể đang chứa hai cơ sở dữ liệu SQLite riêng. Không được chỉ lấy một máy rồi bỏ máy kia.

1. Tạm dừng thao tác hẹn/trả trên cả hai máy trong thời gian chuyển đổi.
2. Tạo backup SQLite riêng của từng máy và kiểm tra `PRAGMA integrity_check = ok`.
3. Đọc và đối chiếu hai tập dữ liệu, hiển thị báo cáo: chỉ có máy 1, chỉ có máy 2, trùng hoàn toàn, trùng khóa nhưng khác ngày/buổi/trạng thái.
4. Dùng định danh hiện có (nếu có) hoặc tạo `ServerId`. Với dữ liệu cũ chưa có ID, dùng cặp Mã BN + Mã chỉ định làm khóa đối chiếu ban đầu, đồng thời phát hiện trường hợp cùng cặp nhưng khác ngày hẹn để người dùng xem xét; không tự gộp mù.
5. Khi cùng một lịch có một bản "Đã trả hẹn" và một bản "Đã hẹn", ưu tiên không làm sống lại lịch đã trả. Nếu ngày/buổi khác nhau, đưa vào danh sách xung đột để người dùng quyết định, không tự chọn dữ liệu.
6. Import vào máy 1 trong transaction; đối chiếu số lượng trước/sau và lập báo cáo.
7. Chỉ sau khi người dùng xác nhận dữ liệu trung tâm đầy đủ mới bật chế độ máy khách trên máy 2. Giữ bản SQLite gốc của cả hai máy để có thể quay lui.

## 10. Phạm vi triển khai theo giai đoạn

### Giai đoạn A - nền tảng
- Tạo LAN API trên máy 1, health check, xác thực ghép đôi, TLS, log.
- Tạo cấu hình vai trò Máy chủ/Máy khách.
- Chưa thay các thao tác SQLite hiện tại cho đến khi API được kiểm thử.

### Giai đoạn B - đọc dữ liệu
- Máy 2 đọc danh sách và bộ lọc qua API.
- So sánh số bản ghi với máy 1.
- Kiểm tra cập nhật sau khi tạo lịch trên máy 1.

### Giai đoạn C - ghi dữ liệu
- Chuyển tạo/đổi lịch trên máy 1 và trả hẹn trên máy 2 qua API.
- Kiểm thử hai thao tác đồng thời và HTTP 409.
- Ghi nhật ký đầy đủ.

### Giai đoạn D - vận hành
- Ghép đôi, firewall, tự khởi động, cảnh báo mất mạng.
- Sao lưu/khôi phục và diễn tập quay lui.
- Chạy thử với dữ liệu kiểm thử trước, chưa dùng dữ liệu bệnh nhân thật cho đến khi được IT/bệnh viện phê duyệt.

## 11. Tiêu chí nghiệm thu

- Máy 1 tạo lịch, máy 2 thấy trong tối đa 5 giây.
- Máy 2 trả hẹn, máy 1 thấy trạng thái mới trong tối đa 5 giây.
- Không phát sinh bản ghi trùng do gửi lại yêu cầu.
- Hai máy cùng cập nhật một lịch: phát hiện xung đột, không ghi đè im lặng.
- Máy 1 mất kết nối: máy 2 không cho ghi dữ liệu.
- Máy chủ khởi động lại: dữ liệu không mất, máy khách kết nối lại.
- Backup/restore không làm lịch đã trả biến thành lịch đang hẹn.
- Máy 2 không truy cập trực tiếp file SQLite của máy 1.

## 12. Các điểm cần bệnh viện/IT xác nhận trước khi bật dữ liệu thật

- Cho phép lưu dữ liệu lịch hẹn trên máy 1 và truy cập từ máy 2 qua LAN.
- Địa chỉ IP cố định/DHCP reservation.
- Chứng thư HTTPS nội bộ và quy tắc firewall.
- Phạm vi người dùng được phép xem tên/mã bệnh nhân và nhật ký.
- Quy trình sao lưu, lưu giữ và phục hồi.
