# Trạng thái đồng bộ LAN: phạm vi triển khai an toàn

Ngày cập nhật: 2026-12-01

## Trạng thái đã xác minh

- Nhánh làm việc: `feature/lan-sync-implementation`.
- Commit change feed `acbea84`: build và test CI đã thành công ở lượt #169.
- Commit bảo vệ change feed `1d03ebe`: đã thêm chặn khi không dùng per-client registry; CI #171 đang chạy tại thời điểm ghi tài liệu.
- Commit kiểm thử đồng thời/replay `b648012`: đã thêm test; CI #172 đang chạy tại thời điểm ghi tài liệu.
- Commit cập nhật hợp đồng `64876ef`: CI #173 đang chạy tại thời điểm ghi tài liệu.
- Lượt #168 đã thành công trước các commit gần nhất.

## Những điều đã có trong mã nguồn

- API đọc `GET /sync/changes?after={cursor}&limit={1..500}`, yêu cầu Bearer token. Change feed phân trang theo Sequence.
- Change feed yêu cầu per-client token registry; legacy fixed-token mode bị từ chối đối với route change feed.
- API ghi `POST /sync/operations` đã được nối nhưng mặc định `enableWriteApi=false`; khi bị khóa trả 503 `write_api_disabled`.
- Parser xác thực GUID, Idempotency-Key, ClientId từ token, payload và RowVersion.
- Processor ghi thao tác nghiệp vụ, idempotency record và change feed trong cùng transaction SQLite.
- SyncClientRegistry chỉ lưu SHA-256 token hash và hỗ trợ thu hồi token.
- OfflineSyncStore lưu request body đã bảo vệ bằng Windows DPAPI để retry với cùng OperationId/body.
- OfflineSyncWorker gửi tuần tự, dừng khi gặp 409; Worker chưa được tự động khởi chạy trong ứng dụng.
- `SyncChangeApplier` đã được thêm để áp dụng từng change-feed entry trong transaction, lưu cursor cùng transaction và ghi nhận xung đột khi Outbox còn thao tác chưa đồng bộ. Bộ xử lý không tạo Outbox khi áp dụng thay đổi từ máy chủ.
- `SyncChangeApplier` hiện là thành phần độc lập, chưa được nối vào Worker/UI; chỉ được dùng sau khi hoàn tất bootstrap/snapshot ban đầu và kiểm thử hợp nhất dữ liệu.

## Các cổng còn phải qua trước khi bật ghi/Worker

1. CI của các commit #171, #172, #173 phải hoàn tất xanh trên đúng HEAD.
2. Bổ sung kiểm thử HTTP integration cho: bearer sai/bị thu hồi, ClientId giả mạo, POST khi khóa mặc định (503), replay qua HTTP, 409 RowVersion, body quá lớn, cursor/limit sai.
3. Kiểm tra change feed trả snapshot theo kiểu JSON object nhất quán thay vì JSON lồng dạng chuỗi; kiểm thử consumer parse đúng.
4. Bổ sung và kiểm thử retry policy cho các lỗi tạm thời như 408/429/5xx và tình trạng 401/403 do token/quyền: không retry vô hạn sai cách, không đánh mất Outbox, có trạng thái chờ quản trị viên làm mới token.
5. Kiểm thử cạnh tranh SQLite có nhiều client sửa cùng một SyncId; xác minh unique OperationId, RowVersion, audit, tombstone.
6. Thiết kế pull/apply vào SQLite máy trạm sao cho thay đổi đến từ server không tạo Outbox ngược; lưu cursor chỉ sau khi apply transaction thành công.
7. Hoàn thiện seed/snapshot ban đầu, ghép đôi, thu hồi máy và UI cấu hình server/client.
8. Kiểm thử phục hồi mất mạng, restart giữa request/commit, backup/restore và Windows 7 SP1 x64 + Windows 11 bằng dữ liệu giả lập.

## Chính sách hiện tại

- Không merge nhánh LAN vào nhánh phát hành.
- Không bật API ghi trên máy bệnh viện.
- Không bật Worker tự động.
- Không thử bằng dữ liệu bệnh nhân thật.
- Giữ HTTPS với certificate validation; không hạ xuống HTTP hoặc tắt kiểm tra chứng thư.
- Chỉ cân nhắc bật sau khi toàn bộ cổng kiểm thử ở trên được xác nhận.