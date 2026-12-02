# Kế hoạch bootstrap dữ liệu cho LAN Sync

## Mục tiêu và trạng thái

Tài liệu này chốt quy trình khởi tạo máy khách trước khi cho phép nhận change feed. Hiện tại `SyncChangeApplier` chỉ áp dụng từng change đã có thứ tự; nó KHÔNG phải công cụ nhập dữ liệu ban đầu. Không gọi applier trên một database đang chứa lịch độc lập chưa được đối chiếu.

Trạng thái: endpoint đọc snapshot ban đầu đã được thêm ở `GET /sync/bootstrap` (chỉ chế độ per-client registry). Endpoint trả snapshot đầy đủ có watermark trong một SQLite transaction và từ chối snapshot vượt 12 MiB. Staging importer đã xác thực schema/đếm bản ghi/SyncId và checksum nội dung staging. Trước kích hoạt, importer tạo bản sao lưu SQLite bằng online backup API, kiểm tra integrity_check và giữ nguyên file backup. Kích hoạt ép cả database chính và staging về rollback journal (DELETE) cùng synchronous=FULL trước transaction ATTACH, từ chối tiếp tục nếu không xác nhận được journal mode. Điều này cho phép SQLite dùng super-journal để bảo đảm transaction đa database sau sự cố tiến trình trên filesystem hỗ trợ semantics SQLite. Vẫn cần kiểm thử crash/recovery thực tế trên Windows 7/11 và đánh giá sự cố mất điện/phần cứng. API ghi vẫn phải tắt và OfflineSyncWorker không được tự khởi động.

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
- Ứng dụng đóng đột ngột trước, trong và ngay sau khi commit transaction đa database; mở lại phải thấy hoặc toàn bộ snapshot/cursor/Ready và stage Activated, hoặc không có thay đổi nào ở database chính.
- Bản backup trước kích hoạt phải tồn tại, vượt integrity_check và không chứa dữ liệu snapshot vừa nhập.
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
1. Đã bổ sung checksum staging và xác minh lại trước kích hoạt.
2. Đã bổ sung bản sao lưu SQLite được kiểm tra integrity_check và ép rollback journal/synchronous=FULL cho transaction ATTACH; còn phải kiểm thử crash/recovery trên Windows 7/11.
3. Tiếp theo hoàn thiện kiểm thử phục hồi và rà soát đường dẫn backup/khôi phục.
4. Sau khi cổng an toàn đạt mới triển khai HTTP change-feed client có kiểm soát, giữ nguyên TLS và không tự bật worker.
5. Tiếp tục xử lý xung đột, kiểm thử hai chiều bằng dữ liệu giả; cuối cùng mới xem xét nối Worker/UI và bật API ghi.

 
## Cập nhật phục hồi và backup sau CI #202

GitHub Actions run #202 xác nhận thành công bài kiểm thử rollback khi tombstone insert thất bại và retry lại cùng snapshot.

### Đã được kiểm thử tự động
- Exception trong pha copy tombstone sau khi appointment đã insert làm rollback toàn bộ transaction.
- Kết nối SQLite mới không nhìn thấy appointment/cursor/bootstrap state dở dang.
- Staging giữ trạng thái `Validated`; sau khi sửa schema lỗi có thể retry cùng snapshot và hoàn tất.
- Backup trước activation còn tồn tại và vượt `PRAGMA integrity_check`.

### Chưa được kiểm thử, không được coi là đạt
- Kill process hoặc mất điện ở các thời điểm trước/trong/sau commit.
- Crash recovery thực tế trên Windows 7 SP1 x64 và Windows 11.
- Khôi phục ứng dụng từ backup theo quy trình đã diễn tập.
- Quyền truy cập thư mục backup, retention, dọn dẹp và phục hồi sidecar.
- Kiểm thử filesystem/phần cứng khác nhau.

### Lưu ý vận hành backup
Backup là bản sao toàn bộ SQLite database và có thể chứa dữ liệu bệnh nhân. File được tạo cạnh database chính, tên duy nhất dạng `.prebootstrap-<UTC>-<GUID>.bak`. Mỗi lần thử activation tạo một file mới, kể cả lần thử thất bại. Hiện chưa có retention hoặc tự động xóa; không xóa thủ công khi chưa có bản sao lưu được xác minh và quy trình phục hồi. Phải bảo vệ quyền truy cập thư mục và không đồng bộ các file này tới dịch vụ cloud chưa được phê duyệt.

Không bật API ghi, không khởi chạy OfflineSyncWorker, không nối applier với UI và không merge vào nhánh phát hành. Chỉ chuyển sang HTTP pull client sau khi các cổng phục hồi, backup và kiểm thử hệ điều hành được xử lý.


## Diễn tập khôi phục backup

Bộ test hiện xác minh backup trước bootstrap có thể được sao chép bằng SQLite online backup API sang một database phục hồi riêng; database phục hồi phải vượt `integrity_check`, giữ dữ liệu trước bootstrap và không chứa snapshot mới. Test không ghi đè database live.

Đây chưa phải giao diện/quy trình restore chính thức. Không phục hồi đè lên database đang mở; cần đóng ứng dụng, tạo thêm bản sao an toàn và xác minh trước khi thay thế thủ công. Hard-crash/power-loss recovery trên Windows 7/11 vẫn là cổng kiểm thử chưa đạt.
