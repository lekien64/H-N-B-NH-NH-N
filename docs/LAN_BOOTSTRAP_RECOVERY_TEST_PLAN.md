# Kế hoạch kiểm thử phục hồi bootstrap sau sự cố tiến trình

## Phạm vi

Tài liệu này là kế hoạch kiểm thử bổ sung cho `SyncBootstrapStagingImporter.Activate`. Đây không phải bằng chứng rằng hard-crash recovery đã đạt. Chỉ dùng database và snapshot giả lập, trong máy ảo hoặc máy thử nghiệm có thể khôi phục.

Không chạy thử bằng database bệnh nhân thật. Không thực hiện thử nghiệm mất điện trên máy đang vận hành.

## Phân biệt các mức bằng chứng

| Mức | Phép thử | Điều có thể kết luận |
|---|---|---|
| A | Exception có kiểm soát trong transaction | Transaction rollback khi tiến trình còn hoạt động |
| B | Sao chép backup sang database khác, integrity_check | Backup có thể đọc và khôi phục ở cấp SQLite |
| C | Buộc dừng tiến trình khi transaction thực sự đang mở | SQLite recovery sau process crash tại điểm đã quan sát |
| D | Tắt nguồn máy ảo/host khi transaction đang commit | Hành vi sau power-loss trong môi trường cụ thể đã thử |

CI hiện đạt A và B. C và D chưa được thực hiện. Không dùng kết quả A/B để tuyên bố C/D đạt.

## Chuẩn bị môi trường

1. Dùng Windows 7 SP1 x64 và Windows 11 riêng biệt; ghi rõ phiên bản Windows, SQLite/System.Data.SQLite, loại ổ đĩa và filesystem.
2. Tạo VM snapshot trước mỗi lượt thử. Không dùng máy làm việc hoặc máy lưu dữ liệu thật.
3. Tạo database live giả có một bản ghi đánh dấu `RecoveryMarker`, một số lịch giả và schema đầy đủ.
4. Tạo snapshot bootstrap giả có appointment và tombstone; ghi lại snapshotId, watermark, số lượng và checksum.
5. Xác minh staging ở trạng thái `Validated`, database live chưa có `SyncBootstrapState` và chưa có dữ liệu snapshot.
6. Ghi nhận đường dẫn live DB, staging DB, backup dự kiến và tất cả sidecar liên quan: `-journal`, `-wal`, `-shm`.
7. Đảm bảo thư mục chứa database và backup chỉ cho tài khoản thử nghiệm truy cập. Backup có thể chứa toàn bộ dữ liệu, vì vậy không đưa ra thư mục chia sẻ hoặc cloud.

## Harness process-crash SQLite độc lập

Đã bổ sung `tests/SqliteCrashHarness` để kiểm tra riêng cơ chế SQLite recovery trên runner Windows:
- Tiến trình con mở transaction, ghi một marker chưa commit rồi mới phát tín hiệu kèm PID.
- Tiến trình con giữ transaction mở và không commit/rollback.
- Tiến trình cha xác minh PID và tiến trình còn sống, sau đó terminate tiến trình con.
- Kết nối mới kiểm tra `PRAGMA integrity_check`, marker đã commit còn nguyên và marker chưa commit không xuất hiện.
- Chạy riêng cho journal mode DELETE và WAL.

Harness này cung cấp bằng chứng process-crash ở cấp SQLite trên OS/SQLite version của runner. Nó KHÔNG chứng minh `SyncBootstrapStagingImporter.Activate` đã bị ngắt giữa live transaction; kiểm thử C của importer vẫn chưa đạt cho đến khi có quan sát trực tiếp transaction của chính Activate. Harness cũng không kiểm thử power-loss hoặc Windows 7. Chi tiết cách chạy nằm trong `docs/SQLITE_PROCESS_CRASH_HARNESS.md`.

## Kiểm thử C: process crash

Chỉ công nhận lượt thử nếu có bằng chứng tiến trình bị kết thúc khi transaction activation còn đang mở, không phải trước transaction hoặc sau khi commit xong.

1. Dùng một tiến trình con riêng để gọi importer thật trên database giả. Không thêm cờ debug, sleep, callback hoặc failpoint vào mã production.
2. Dùng công cụ quan sát bên ngoài để ghi lại PID, thời điểm bắt đầu Activate, thời điểm transaction/journal xuất hiện và thời điểm tiến trình bị kết thúc.
3. Kết thúc tiến trình con ngay khi đã xác nhận transaction còn mở. Nếu không quan sát được cửa sổ transaction, đánh dấu lượt thử là *không hợp lệ*, không tính là pass.
4. Mở database bằng một tiến trình/kết nối mới, không tái sử dụng connection của tiến trình bị dừng.
5. Chạy `PRAGMA integrity_check` trên live DB và staging DB.
6. Kiểm tra tính toàn vẹn all-or-none của live DB:
   - **Trạng thái trước activation:** không có appointment/tombstone snapshot, không có cursor mới, không có `SyncBootstrapState=Ready`; `RecoveryMarker` còn nguyên.
   - **Trạng thái sau activation:** có đủ appointments và tombstones theo snapshot, cursor bằng watermark, bootstrap state là Ready, staging là Activated; `RecoveryMarker` còn nguyên.
   - Bất kỳ trạng thái trộn lẫn nào, thiếu marker, integrity_check khác `ok`, hoặc database không mở được đều là FAIL.
7. Ghi lại trạng thái staging, backup và sidecar sau recovery. Không tự xóa journal/WAL/SHM bằng tay trước khi SQLite có cơ hội recovery.

Nếu không thể chứng minh tiến trình bị dừng trong lúc transaction còn mở, không được báo hard-crash test thành công. Có thể cần một harness thử nghiệm riêng có cơ chế điều phối bên ngoài; không thêm test hook vào production chỉ để làm chậm transaction.

## Kiểm thử D: power-loss trong VM

1. Chỉ thực hiện sau khi kiểm thử C đã có kết quả và VM snapshot có thể phục hồi.
2. Lặp lại trên VM dùng database giả, chủ động ngắt nguồn VM tại thời điểm commit đã được quan sát.
3. Sau khi khởi động lại, không sửa/xóa sidecar. Mở database bằng SQLite và chạy `PRAGMA integrity_check`.
4. Áp dụng cùng tiêu chí all-or-none ở kiểm thử C.
5. Lặp lại nhiều lần và ghi nhận filesystem, virtual disk controller, cache/write-through settings và thời điểm ngắt.
6. Kết quả chỉ áp dụng cho cấu hình VM đã thử. Không suy rộng thành bảo đảm cho mọi ổ đĩa, filesystem hoặc mất điện vật lý.

## Kiểm thử backup và quyền truy cập

- Trước mỗi activation, xác nhận backup được tạo với tên duy nhất và không ghi đè backup cũ.
- Xác nhận backup vượt `PRAGMA integrity_check`.
- Với database live đang ở WAL mode, ghi và commit một marker giả trước activation; xác nhận marker xuất hiện trong backup chỉ đọc sau activation.
- Khôi phục backup vào database mới, tách biệt; không ghi đè live DB đang mở.
- Xác nhận bản phục hồi có `RecoveryMarker`, không chứa snapshot mới, và integrity_check trả `ok`.
- Xác nhận người dùng Windows không được cấp quyền không thể đọc backup. Kiểm tra quyền kế thừa từ thư mục cha.
- Kiểm tra các file backup cũ không bị tự xóa; hiện chưa có retention/restore UI.

## Biên bản cho mỗi lượt thử

Ghi tối thiểu:
- OS/build, kiến trúc, SQLite/System.Data.SQLite version.
- Filesystem và loại đĩa/VM storage.
- Commit SHA và test snapshotId.
- Live/staging/backup paths (chỉ đường dẫn test, không chứa thông tin nhạy cảm).
- PID, mốc thời gian và bằng chứng transaction đang mở khi kill/power-off.
- Kết quả integrity_check của live, staging và recovery copy.
- Số appointment/tombstone, cursor, bootstrap state, staging state trước/sau.
- Sidecar tồn tại sau recovery.
- Kết luận PASS/FAIL/INVALID và người thực hiện.

## Cổng an toàn sau kiểm thử

Cho đến khi có kết quả C trên cả Windows 7 và Windows 11, cùng quy trình backup/restore được duyệt:
- Giữ `_writeApiEnabled = false`.
- Không tự khởi động `OfflineSyncWorker`.
- Không nối `SyncChangeApplier` vào UI hoặc worker.
- Không bật đồng bộ hai chiều và không merge nhánh LAN vào nhánh phát hành.
- Không dùng dữ liệu bệnh nhân thật.

Ngay cả khi C đạt, D và kiểm thử filesystem/phần cứng vẫn là phạm vi riêng; không tuyên bố bảo đảm trước mất điện hoặc hỏng thiết bị chỉ từ process-crash test.


## Cập nhật kiến trúc activation

Không còn dùng transaction đa database hoặc super-journal. Activation hiện thực hiện:
1. Đọc staging trong transaction riêng, kiểm tra checksum/counts và nạp các hàng giả lập đã xác thực.
2. Tạo backup live database bằng SQLite online backup API.
3. Ghi appointments, tombstones, cursor và bootstrap Ready trong một transaction duy nhất của live database. Không đổi WAL sang DELETE.
4. Sau live commit, đánh dấu staging Activated trong transaction riêng.

Nếu tiến trình dừng sau bước 3, staging vẫn có thể là Validated. Lần gọi lại phải xác nhận trạng thái Ready trên live khớp chính xác ServerKey, SnapshotId, watermark, SHA-256 và counts; chỉ khi khớp mới bỏ qua copy và hoàn tất staging marker. Mọi trạng thái khác phải từ chối, không ghi đè.

Kiểm thử WAL mới xác nhận WAL được giữ nguyên và marker đã commit vẫn nằm trong backup. Kiểm thử retry mô phỏng tình huống live commit thành công nhưng staging marker chưa cập nhật. Hai kiểm thử này không thay thế process-crash test C hoặc power-loss test D ở trên.


## Lưu ý về thiết kế hiện hành

Phần mô tả activation hiện hành ở cuối tài liệu là nguồn chuẩn. Những mô tả cũ về ATTACH, super-journal hoặc ép chuyển live database sang DELETE chỉ là lịch sử và không còn áp dụng sau commit `736bb27`. Mã hiện tại dùng một transaction duy nhất trên live database, không thay đổi WAL; staging marker được cập nhật sau live commit và hoàn tất bằng retry idempotent khi live Ready khớp snapshot.


## Bằng chứng hiện có và giới hạn quan sát

CI #215 đã chạy 27/27 test thành công trên Windows Server 2022 runner. CI #216 cũng thành công sau cập nhật tài liệu. Đây là bằng chứng cho build và unit/integration tests trên runner, không phải process-crash test C trên Windows 7 hoặc Windows 11.

Không dùng việc thấy file `-wal` hoặc `-journal` xuất hiện đơn lẻ làm bằng chứng transaction đang mở: sidecar có thể tồn tại ngoài khoảng thời gian transaction đang ghi. Một lượt C hợp lệ phải ghi được thời điểm bắt đầu transaction từ tiến trình con, xác nhận tiến trình còn sống và transaction chưa commit, sau đó mới terminate tiến trình và kiểm tra trạng thái sau recovery. Nếu không quan sát chắc chắn được trạng thái này mà không thêm hook vào production, đánh dấu INVALID và giữ cổng đóng.


## Kết quả harness process-crash SQLite độc lập trên CI #237

Commit `70eb1c5` thêm `tests/SqliteCrashHarness` và chạy trên Windows Server 2022 runner. Harness tạo database giả trong thư mục tạm, không sử dụng dữ liệu ứng dụng. Tiến trình con chỉ phát tín hiệu kèm PID sau khi transaction đã thực hiện INSERT chưa commit; tiến trình cha xác nhận PID và tiến trình còn sống rồi terminate child. Kết nối mới kiểm tra integrity và khả năng rollback.

Log CI ghi nhận PASS cho cả DELETE và WAL:
- DELETE: marker committed còn nguyên, marker uncommitted bị loại bỏ, integrity_check thành công.
- WAL: marker committed còn nguyên, marker uncommitted bị loại bỏ, integrity_check thành công.

**Phân loại:** đây là kiểm thử process-crash của SQLite engine, KHÔNG phải kiểm thử C của `SyncBootstrapStagingImporter.Activate()`. Không chứng minh power-loss recovery và không chứng minh tương thích Windows 7/11 thực tế. C của importer vẫn chưa đạt; D vẫn chưa thực hiện. Không thay đổi cổng an toàn rollout.
