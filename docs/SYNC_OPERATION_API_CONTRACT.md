# Hợp đồng API thao tác đồng bộ LAN

Trạng thái: **đặc tả thiết kế, chưa triển khai endpoint ghi**.

Base path dự kiến: `/api/v1/`. Máy khách chỉ kết nối HTTPS với chứng thư máy chủ đã được hệ điều hành tin cậy hoặc được ghim theo cấu hình do bộ phận CNTT bệnh viện phê duyệt. Không tắt kiểm tra chứng thư.

## 1. Request

`POST /api/v1/sync/operations`

Headers bắt buộc:

- `Authorization: Bearer <token riêng của máy>`
- `Idempotency-Key: <OperationId GUID>`
- `Content-Type: application/json; charset=utf-8`

Body theo đúng cấu trúc hiện được `OfflineSyncWorker` gửi:

```json
{
  "operationId": "GUID",
  "clientId": "GUID",
  "appointmentId": "GUID SyncId",
  "operationType": "CreateAppointment | ChangeAppointment | ReturnAppointment | DeleteAppointment",
  "expectedRowVersion": 1,
  "createdAtUtc": "2026-12-01T10:00:00.0000000Z",
  "payload": {}
}
```

Quy tắc chung:

- ClientId trong body phải trùng ClientId suy ra từ Bearer token. Không tin ClientId do máy khách tự khai.
- Idempotency-Key phải trùng operationId trong body.
- appointmentId phải là GUID SyncId, không phải SQLite Id cục bộ.
- OperationId là khóa idempotency toàn hệ thống.
- RequestHash là SHA-256 của nguyên văn nội dung request UTF-8 nhận được. Máy khách lưu chính xác JSON đã serialize trong Outbox, mã hóa bằng Windows DPAPI; mọi lần retry gửi lại cùng nội dung byte, không serialize lại. Cùng OperationId và cùng hash phải trả lại đúng kết quả đã lưu; cùng OperationId nhưng khác hash phải bị từ chối.
- Kiểm tra token, áp dụng thay đổi nghiệp vụ, ghi SyncOperations và ghi audit liên quan phải nằm trong cùng transaction SQLite. Không trả thành công trước khi transaction commit.

## 2. Các loại thao tác

### CreateAppointment

Payload bắt buộc:

- `syncId`: phải bằng appointmentId.
- `createdAt`: thời điểm tạo lịch theo định dạng cục bộ hiện tại `yyyy-MM-ddTHH:mm:ss`.
- `patientCode`, `patientName`, `department`, `examCode`, `serviceName`, `injectionStatus`.
- `appointmentDate`: `yyyy-MM-dd`.
- `shift`.
- `status`: chỉ chấp nhận `Đã hẹn`.
- `createdAt`.
- `rowVersion`: phải bằng 1.

Máy chủ từ chối nếu SyncId đã tồn tại trong Appointments hoặc SyncTombstones. Tạo lịch và ghi idempotency record phải nguyên tử.

### ChangeAppointment

Payload bắt buộc:

- `syncId`, `appointmentDate`, `shift`.
- `expectedRowVersion`.
- `rowVersion`: phải bằng expectedRowVersion + 1.

Chỉ đổi lịch đang ở trạng thái `Đã hẹn`. UPDATE phải có điều kiện SyncId, trạng thái và RowVersion đồng thời; số dòng cập nhật phải đúng 1. Nếu không khớp, trả 409 Conflict cùng snapshot máy chủ đã loại bỏ thông tin không cần thiết.

### ReturnAppointment

Payload bắt buộc:

- `syncId`.
- `status`: chỉ chấp nhận `Đã trả lịch`.
- `returnedAt`: thời điểm trả lịch theo định dạng cục bộ hiện tại `yyyy-MM-ddTHH:mm:ss`.
- `expectedRowVersion`.
- `rowVersion`: phải bằng expectedRowVersion + 1.

Chỉ trả lịch đang `Đã hẹn`; cập nhật trạng thái, ReturnedAt và RowVersion trong một transaction. Trả lại lần nữa với OperationId khác không được coi là thành công mới.

### DeleteAppointment

Payload bắt buộc:

- `syncId`.
- `deletedAt` theo ISO 8601 UTC, có offset bằng `+00:00` hoặc `Z`.
- `expectedRowVersion`.

Máy chủ kiểm tra RowVersion hiện tại trước khi xóa. Trong cùng transaction, ghi SyncTombstones với RowVersion kế tiếp và DeletedByClientId, xóa bản ghi Appointments và ghi SyncOperations. Tombstone phải tồn tại lâu dài trong luồng đồng bộ để chặn thao tác cũ làm sống lại lịch. Xóa từng lịch được phép cho máy đã ghép đôi; xóa hàng loạt tuyệt đối không thuộc API này.

## 3. Response

Thành công lần đầu hoặc replay idempotent: HTTP 200. Các trường kết quả nghiệp vụ được giữ nguyên; trường `replayed` là `false` ở lần áp dụng đầu tiên và `true` ở các lần replay. Máy chủ giữ response gốc bất biến trong `SyncOperations` và tạo cờ replay cho từng response gửi ra.

```json
{
  "operationId": "GUID",
  "appointmentId": "GUID SyncId",
  "applied": true,
  "rowVersion": 2,
  "replayed": false
}
```

Khi replay, `replayed` là true. `operationId`, `appointmentId`, `applied` và `rowVersion` phải giống kết quả lần đầu; không chạy lại thao tác nghiệp vụ.

Mã lỗi dự kiến:

- 400: JSON hoặc trường dữ liệu sai.
- 401: token thiếu, sai hoặc đã thu hồi.
- 403: ClientId body không khớp danh tính token.
- 409: RowVersion cũ, lịch đã trả/xóa hoặc OperationId dùng lại với payload khác.
- 413: request vượt giới hạn kích thước.
- 500/503: lỗi máy chủ hoặc SQLite; máy khách được retry với nguyên OperationId.

Không đưa tên bệnh nhân, mã bệnh nhân, payload, token hoặc exception nội bộ vào log lỗi HTTP.

## 4. Trình tự transaction bắt buộc

1. Xác thực Bearer token và lấy ClientId thực.
2. Kiểm tra kích thước, JSON, GUID dạng D, header và ClientId body; tính SHA-256 trên nguyên văn UTF-8 request body làm RequestHash (retry phải giữ nguyên nội dung body).
3. Bắt đầu transaction ghi.
4. Tra SyncOperations theo OperationId:
   - Đã có và RequestHash giống: trả ResponseJson đã lưu, không áp dụng lần hai.
   - Đã có nhưng hash khác: rollback và trả 409.
5. Kiểm tra SyncTombstones và trạng thái/RowVersion lịch hiện tại.
6. Áp dụng đúng một thao tác nghiệp vụ.
7. Ghi SyncOperations với RequestHash và ResponseJson trong cùng transaction.
8. Ghi audit không chứa thông tin bệnh nhân không cần thiết.
9. Commit rồi mới trả HTTP 200.

## 5. Đồng bộ và xung đột

- Worker gửi tuần tự theo Sequence và giữ nguyên OperationId khi retry.
- Khi nhận 409, worker dừng tại thao tác xung đột; các thao tác sau không được vượt qua.
- Chỉ tiếp tục sau khi có giao diện xử lý xung đột và người dùng xác nhận cách giải quyết.
- Máy chủ hiện có GET /api/v1/sync/changes?after={cursor}&limit={1..500}, yêu cầu token riêng từng máy. Feed dùng Sequence tăng đơn điệu và chứa snapshot upsert hoặc tombstone. Vẫn cần quy tắc khởi tạo máy mới và quy trình hợp nhất dữ liệu ban đầu.
- Không tự động ghi đè dữ liệu cục bộ bằng GET trước khi có chiến lược merge đã kiểm thử.

## 6. Điều kiện mở khóa endpoint ghi

Chỉ bật endpoint sau khi có kiểm thử tự động bằng dữ liệu giả lập cho: retry cùng OperationId, tái sử dụng OperationId với payload khác, hai máy sửa cùng lịch, trả lịch đồng thời đổi lịch, xóa đồng thời với thao tác cũ, token bị thu hồi, ClientId giả mạo, máy chủ khởi động lại giữa transaction, mất mạng và phục hồi. Phải kiểm tra trên Windows 7 SP1 x64 và Windows 11.

**Trạng thái triển khai hiện tại:** POST /api/v1/sync/operations đã được nối vào LanApiServer nhưng chỉ hoạt động khi bật tường minh bằng enableWriteApi=true trong chế độ SyncClientRegistry; mặc định vẫn khóa và trả 503. PUT/DELETE không được hỗ trợ. OfflineSyncWorker chưa được bật trong ứng dụng. Không sử dụng dữ liệu bệnh nhân thật để thử nghiệm.


## 7. Change feed hiện thực

Mỗi thao tác tạo/đổi/trả/xóa được processor ghi vào bảng SyncChanges trong cùng transaction với Appointments, SyncOperations và tombstone tương ứng. Sequence là cursor tăng đơn điệu, không phụ thuộc đồng hồ máy khách.

Request:
- `GET /api/v1/sync/changes?after=0&limit=200`
- Bearer token riêng từng ClientId là bắt buộc; chế độ token chung cũ bị từ chối.
- after là số nguyên không âm; limit từ 1 đến 500.

Response gồm:
- `changes[]`: sequence, syncId, changeType, rowVersion, snapshot (JSON được đóng gói dạng chuỗi), changedAtUtc.
- `nextCursor`: sequence cuối cùng trả về, hoặc giữ nguyên cursor nếu không có dữ liệu.
- `hasMore`: true khi trang trả đủ số limit.

Endpoint này mới cung cấp dữ liệu thay đổi phía máy chủ. Client pull, lưu cursor bền vững, áp dụng snapshot không tạo Outbox và xử lý xung đột vẫn chưa triển khai. Không được bật Worker chỉ dựa trên việc endpoint đã tồn tại.
