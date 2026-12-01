# Kế hoạch bootstrap dữ liệu cho LAN Sync

## Mục tiêu và trạng thái

Tài liệu này chốt quy trình khởi tạo máy khách trước khi cho phép nhận change feed. Hiện tại `SyncChangeApplier` chỉ áp dụng từng change đã có thứ tự; nó KHÔNG phải công cụ nhập dữ liệu ban đầu. Không gọi applier trên một database đang chứa lịch độc lập chưa được đối chiếu.

Trạng thái: endpoint đọc snapshot ban đầu đã được thêm ở `GET /sync/bootstrap` (chỉ chế độ per-client registry). Endpoint trả snapshot đầy đủ có watermark trong một SQLite transaction và từ chối snapshot vượt 12 MiB. Staging importer đã triển khai: xác thực schema/đếm bản ghi/SyncId, tính SHA-256 và ghi vào database staging riêng. Cơ chế kích hoạt nguyên tử có điều kiện đã được triển khai ở mức thư viện: chỉ chấp nhận database máy khách trống (Appointments, Outbox, SyncTombstones, SyncPullState và SyncBootstrapState đều phải trống), chép lịch/tombstone, ghi cursor và trạng thái Ready trong một transaction SQLite có attach staging. Đã có kiểm thử cho nhập staging và kích hoạt/từ chối database có lịch. Chưa có HTTP pull client, giao diện bootstrap, sao lưu tự động trước kích hoạt hoặc kiểm thử crash/recovery đa nền tảng. API ghi vẫn phải tắt và OfflineSyncWorker không được tự khởi động.

## 1. Vì sao phải bootstrap trước

- Mỗi database cũ tự sinh SyncId riêng cho từng lịch. Cùng một lịch có thể có SyncId khác nhau trên hai máy.
- Nếu máy khách bắt đầu kéo feed từ cursor 0, nó chỉ nhận những thay đổi được ghi vào SyncChanges, không nhận toàn bộ lịch tồn tại trước đó.
- Nếu nhập snapshot không đồng bộ với watermark của feed, có thể bỏ sót thay đổi phát sinh trong lúc nhập hoặc áp dụng lặp thay đổi cũ.
- Vì vậy, không được tự đặt cursor bằng sequence hiện tại nếu chưa có snapshot đầy đủ tương ứng cùng thời điểm.

## 2. Quy trình đề xuất

### Giai đoạn A: chuẩn bị và kiểm tra

1. Tạm dừng thao tác tạo, đổi và trả lịch trên tất cả máy.
2. Tạo bản sao lưu riêng của từng database; không ghi đè bản gốc.
3. Chạy `PRAGMA integrity_check` trên từng bản sao và yêu cầu kết quả `ok`.
4. Ghi nhận số lượng lịch, số lịch đang hẹn, số lịch đã trả và thời điểm backup.
5. Kiểm tra phiên bản schema và các cột `SyncId`, `RowVersion`.

### Giai đoạn B: đối chiếu các database hiện có

Tạo báo cáo đối chiếu, không tự hợp nhất:
- Chỉ có ở máy chủ.
- Chỉ có ở từng máy khách.
- Cùng Mã BN + Mã chỉ định và dữ liệu lịch giống nhau.
- Cùng Mã BN + Mã chỉ định nhưng khác ngày, buổi, trạng thái hoặc khoa/phòng.
- Trạng thái đã trả ở máy này nhưng còn đang hẹn ở máy khác.
- Nhiều lịch hợp lệ cho cùng bệnh nhân/mã chỉ định.

Mã BN + Mã chỉ định chỉ là khóa gợi ý để đối chiếu dữ liệu cũ, không phải khóa đồng bộ lâu dài. Không tự gộp các trường hợp khác ngày/buổi hoặc khác trạng thái. Người quản trị phải quyết định từng nhóm xung đột.

### Giai đoạn C: chuẩn hóa dữ liệu trung tâm

1. Chọn database máy chủ làm bản nền.
2. Nhập các lịch chỉ có ở máy khách sau khi người quản trị duyệt báo cáo.
3. Với lịch được xác nhận là cùng một lịch, giữ một SyncId chuẩn; lưu lại ánh xạ SyncId cũ sang SyncId chuẩn trong báo cáo kiểm toán.
4. Nếu hai bản ghi không thể khẳng định là cùng lịch, giữ riêng và yêu cầu quyết định thủ công.
5. Bảo toàn trạng thái đã trả; không được biến lịch đã trả thành đang hẹn do thứ tự nhập.
6. Ghi AuditLog/SyncAdminAudit cho số lượng thêm, bỏ qua và các quyết định hợp nhất.
7. Chạy integrity_check và so sánh số liệu trước/sau.

Không thực hiện bước này trên database đang được sử dụng. Luôn thao tác trên bản sao đã backup và có quy trình quay lui.

## 3. Giao thức snapshot nhất quán cần triển khai

Máy chủ cần cung cấp endpoint bootstrap có xác thực theo từng client. Endpoint phải trả:
- `snapshotId`: mã phiên snapshot.
- `watermark`: sequence lớn nhất của SyncChanges tại đúng thời điểm snapshot.
- `appointments`: toàn bộ lịch thuộc phạm vi đồng bộ, gồm SyncId, RowVersion và các trường nghiệp vụ.
- `tombstones`: tombstone cần thiết để ngăn lịch đã xóa bị sống lại.
- `schemaVersion` và `apiVersion`.

Yêu cầu kỹ thuật:
1. Đọc watermark và toàn bộ dữ liệu snapshot trong cùng một SQLite read transaction nhất quán.
2. Không lấy watermark trước rồi đọc lịch sau bằng các kết nối/transaction độc lập.
3. Phân trang phải gắn với cùng snapshotId và cùng watermark; không được tạo snapshot mới giữa các trang.
4. Máy khách tải vào vùng staging riêng, kiểm tra schema, số lượng, SHA-256 và các khóa duy nhất trước khi kích hoạt. Importer hiện ghi staging vào một database riêng và không sửa dữ liệu đang chạy.
5. Chỉ sau khi snapshot đầy đủ được xác nhận mới được kích hoạt. Bộ kích hoạt hiện chỉ cho phép database trống, chép lịch và tombstone cùng ghi `SyncPullState.Cursor = watermark` và `SyncBootstrapState.State = Ready` trong một transaction; database có lịch, Outbox, tombstone hoặc trạng thái bootstrap sẽ bị từ chối. `AuditLog`, cài đặt và các bảng khác không bị xóa.
6. Nếu tải lỗi, hủy staging và giữ nguyên database đang hoạt động.
7. Sau bootstrap, kéo feed từ `after=watermark`; mỗi change được áp dụng cùng transaction với việc tăng cursor.
8. Nếu server không còn giữ được phần feed sau watermark hoặc phát hiện sequence không liên tục, dừng đồng bộ và yêu cầu bootstrap lại có kiểm soát.

Không được sử dụng `SyncChangeApplier` để nhập snapshot từng dòng như change feed. Cần một importer riêng, có staging và kích hoạt nguyên tử.

## 4. Trạng thái máy khách

Mỗi serverKey cần có trạng thái bootstrap rõ ràng:
- `NotStarted`: chưa bootstrap, không được pull/apply.
- `Downloading`: đang tải snapshot vào staging.
- `Ready`: snapshot đã kích hoạt và watermark đã lưu.
- `NeedsReseed`: snapshot/feed không còn nhất quán hoặc schema không tương thích.

Chỉ trạng thái `Ready` mới được phép gọi change-feed applier. Không suy luận trạng thái Ready chỉ từ việc cursor bằng 0 hoặc có bản ghi trong bảng SyncPullState.

## 5. Kiểm thử bắt buộc trước khi nối Worker/UI

- Snapshot nhỏ, rỗng và nhiều trang.
- Lịch được cập nhật trong lúc tải snapshot: thay đổi phải xuất hiện sau watermark.
- Lịch bị xóa trong lúc tải snapshot: tombstone phải được phản ánh sau watermark.
- Mất mạng giữa các trang: staging dở dang không ảnh hưởng database đang hoạt động.
- Ứng dụng đóng đột ngột trước và sau khi kích hoạt snapshot.
- Snapshot checksum sai, thiếu trang, lặp trang hoặc sai schema.
- Hai máy khách bootstrap đồng thời.
- Máy khách đã có lịch cục bộ chưa đối chiếu: từ chối bootstrap ghi đè và yêu cầu quy trình nhập/đối chiếu.
- Sau bootstrap, replay change không tạo bản ghi trùng và không tạo Outbox.
- Kiểm thử Windows 7 SP1 x64 và Windows 11 bằng dữ liệu giả.

## 6. Cổng an toàn

Cho đến khi toàn bộ kiểm thử trên đạt:
- Không bật `_writeApiEnabled`.
- Không tự khởi động `OfflineSyncWorker`.
- Không kết nối applier với giao diện hoặc luồng ghi lịch.
- Không thử nghiệm bằng dữ liệu bệnh nhân thật.
- Không tắt xác thực TLS/chứng thư.
- Không merge nhánh triển khai LAN vào nhánh phát hành.

## 7. Tiến độ và bước triển khai tiếp theo

Đã có endpoint bootstrap snapshot, staging importer và kích hoạt nguyên tử. `SyncChangeApplier` hiện bắt buộc phải tìm thấy `SyncBootstrapState.State = Ready` cho đúng `serverKey` trước khi đọc cursor hoặc thay đổi dữ liệu. Thiếu trạng thái, sai máy chủ hoặc trạng thái khác `Ready` đều bị từ chối trong transaction.

Các bước tiếp theo:
1. Bổ sung kiểm tra tính toàn vẹn staging tại thời điểm kích hoạt, không chỉ kiểm tra số lượng bản ghi.
2. Xây dựng kiểm thử crash/recovery và chiến lược sao lưu trước kích hoạt.
3. Triển khai HTTP change-feed client có kiểm soát, giữ nguyên TLS và không tự bật worker.
4. Xây dựng quy trình xử lý xung đột và kiểm thử hai chiều bằng dữ liệu giả.
5. Chỉ sau khi các cổng an toàn đạt mới xem xét nối Worker/UI và bật API ghi.
