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


## Offline-first: nền tảng Outbox đã thêm

- Thêm mô hình thao tác tạo lịch/đổi lịch/trả hẹn và trạng thái hàng đợi.
- Chuyển bảng Outbox và SyncConflicts vào chính `appointments.db`; payload được mã hóa bằng DPAPI CurrentUser.
- Lưu `ClientId` ổn định theo từng bản cài đặt trong `SyncClientIdentity`.
- Thao tác tạo lịch, đổi lịch, trả hẹn và xóa một lịch đơn lẻ hiện ghi Outbox trong cùng transaction SQLite với thay đổi lịch.
- Xóa một lịch đơn lẻ tạo thao tác DeleteAppointment có SyncId và RowVersion kỳ vọng trước khi xóa bản ghi cục bộ; phía máy chủ cần triển khai tombstone thay vì xóa vật lý để bảo toàn chống ghi trùng.
- Thêm worker gửi tuần tự, giữ OperationId khi retry, lưu HTTP 409 thành xung đột.
- Thêm khôi phục thao tác đang gửi sau khi ứng dụng đóng đột ngột.
- Chi tiết: `docs/OFFLINE_FIRST_IMPLEMENTATION.md`.

**Chưa đủ điều kiện bật sử dụng:** API máy chủ nhận giao dịch `POST /api/v1/sync/operations` chưa có; chưa có cache/bản nháp offline, giao diện trạng thái, xử lý xung đột hoặc nối các nút nghiệp vụ vào Outbox. Vì vậy hiện tại ứng dụng chưa hỗ trợ người dùng thao tác offline thực tế. Không phát hành hoặc dùng dữ liệu bệnh nhân thật ở trạng thái này.

## Cập nhật giai đoạn mã định danh và phiên bản lịch

Đã bổ sung vào nhánh triển khai:

- Cột `SyncId` dạng GUID để nhận diện cùng một lịch giữa các cơ sở dữ liệu; không dùng `Appointments.Id` vì đây là ID tự tăng cục bộ trên từng máy.
- Cột `RowVersion` để chuẩn bị kiểm soát cập nhật đồng thời.
- Khi ứng dụng khởi tạo cơ sở dữ liệu cũ, các lịch hiện có được cấp `SyncId` một lần và giữ ổn định ở những lần mở sau.
- Tạo unique index cho `SyncId`.
- Lịch mới được cấp GUID ngay khi ghi; thao tác đổi lịch và trả hẹn tăng `RowVersion`.

**Giới hạn hiện tại:** Outbox đã được ghi nguyên tử cùng thao tác tạo/đổi/trả/xóa một lịch đơn lẻ, nhưng chưa có API ghi phía máy chủ, xác thực riêng từng ClientId, giao diện trạng thái/xung đột hoặc cấu hình bật worker. Worker vẫn chưa được bật. Xóa hàng loạt hiện vẫn là thao tác dọn dữ liệu cục bộ, chưa phát sinh sự kiện xóa đồng bộ; không dùng chức năng này khi đã kết nối nhiều máy cho đến khi có quy trình dọn dữ liệu toàn hệ thống an toàn.
- Chưa có kiểm thử tích hợp hai máy Windows 7/11. Không sử dụng để vận hành.


## Quy tắc quyền dữ liệu và xóa toàn bộ lịch (yêu cầu đã chốt)

- Các máy khách được ngang quyền đối với nghiệp vụ lịch: tạo lịch, đổi lịch, trả hẹn và xóa từng lịch đơn lẻ. Không phân vai trò máy khách theo kiểu máy này chỉ xem còn máy khác được sửa.
- Máy chủ là nơi lưu dữ liệu lịch chính thức. Máy khách gửi thao tác qua API HTTPS; máy chủ kiểm tra, ghi nhận và là nguồn dữ liệu để các máy cùng đọc/đồng bộ. Không chia sẻ file SQLite qua SMB.
- Xóa từng lịch đơn lẻ vẫn là thao tác nghiệp vụ đồng bộ, có kiểm tra RowVersion và tombstone để tránh lịch cũ bị đồng bộ ngược trở lại.
- Xóa toàn bộ lịch là quyền quản trị riêng của máy chủ. Máy khách không có API hoặc quyền thực hiện thao tác này; chỉ giao diện quản trị chạy trực tiếp trên máy chủ mới được phép yêu cầu xóa.
- Trước khi xóa toàn bộ, máy chủ phải yêu cầu nhập đúng mật khẩu cố định `0000`, sau đó hiển thị xác nhận cuối cùng kèm số lượng lịch bị ảnh hưởng. Sai mật khẩu hoặc hủy xác nhận thì tuyệt đối không xóa.
- Việc kiểm tra quyền và mật khẩu phải nằm ở phía máy chủ, không chỉ ẩn nút trên giao diện máy khách. Không được tạo endpoint xóa toàn bộ có thể gọi từ máy khách.
- Mật khẩu `0000` là yêu cầu vận hành đã chọn nhưng có độ mạnh thấp; cần giới hạn số lần thử, không ghi mật khẩu vào log và chỉ cho phép thao tác từ phiên quản trị cục bộ trên máy chủ.

**Trạng thái:** Đây là đặc tả đã chốt, chưa phải chức năng đã triển khai. API ghi, quản lý quyền và luồng xóa toàn bộ vẫn phải được phát triển và kiểm thử bằng dữ liệu giả lập trước khi bật Worker.


## Chuẩn bị cấu trúc dữ liệu phía máy chủ

Đã thêm các bảng nền tảng vào khởi tạo SQLite:

- `SyncClients`: danh sách máy khách, hash token, trạng thái thu hồi và thời điểm hoạt động. Token gốc không được lưu trong bảng.
- `SyncOperations`: khóa OperationId, mã máy khách, mã lịch, loại thao tác, hash yêu cầu và phản hồi đã áp dụng để chuẩn bị chống ghi trùng.
- `SyncTombstones`: lưu dấu xóa cùng RowVersion để ngăn thao tác cũ làm sống lại lịch đã xóa.
- `SyncAdminAudit`: nhật ký thao tác quản trị tại máy chủ, gồm số bản ghi bị ảnh hưởng.

**Giới hạn:** Hiện mới tạo schema. Chưa có code xác thực token theo từng máy, chưa ghi/đọc các bảng này trong giao dịch API, chưa có endpoint đồng bộ ghi và chưa có giao diện quản trị xóa toàn bộ. Không được coi đây là chức năng đồng bộ đã hoạt động.


## Đăng ký và xác thực token từng máy (nền tảng)

Đã thêm `LanSync/SyncClientRegistry.cs`:

- Mỗi máy có `ClientId`, tên hiển thị và token riêng.
- Chỉ lưu SHA-256 của token trong bảng `SyncClients`, không lưu token gốc.
- Xác thực trả về ClientId đã đăng ký; token bị thu hồi không được chấp nhận.
- Có thể thu hồi token của một máy; mọi máy vẫn cùng quyền nghiệp vụ.
- Token yêu cầu tối thiểu 32 ký tự ngẫu nhiên.

**Chưa hoàn tất:** Registry chưa được nối vào `LanApiServer`, chưa có giao diện cấp token/ghép đôi máy khách và chưa có luồng lưu token an toàn trên máy khách. Không dùng Registry trực tiếp để cấp máy mới cho tới khi có quy trình quản trị cục bộ đáng tin cậy.


## Cấp phát token cho máy trạm (nền tảng, chưa có giao diện)

- `SyncClientRegistry.GenerateBearerToken()` tạo token ngẫu nhiên 256-bit bằng bộ sinh số ngẫu nhiên mật mã.
- `RegisterNewClient(displayName, out clientId)` tạo ClientId GUID và đăng ký máy với quyền thao tác lịch ngang nhau.
- Token thô chỉ được trả về đúng một lần cho mã gọi; registry chỉ lưu SHA-256 hash. Không ghi token thô vào log, SQLite, hoặc file cấu hình.
- Người quản trị máy chủ phải chuyển token đến máy trạm qua kênh nội bộ đáng tin cậy. Chưa có giao diện ghép đôi/cấp phát token và chưa có cơ chế lưu token DPAPI ở client.
- Không bật API ghi hoặc OfflineSyncWorker chỉ vì đã có helper cấp token. API ghi vẫn phải chờ xử lý giao dịch nguyên tử, idempotency, RowVersion, tombstone và kiểm thử tích hợp.


## Ghép đôi máy trạm và lưu thông tin xác thực (nền tảng)

Đã thêm hai lớp độc lập, chưa nối vào giao diện hoặc API công khai:

- `SyncPairingService`: máy chủ quản trị cục bộ tạo mã ghép đôi 8 chữ số, hiệu lực 5 phút. Chỉ lưu SHA-256 của mã. Mã chỉ được tiêu thụ một lần; việc đánh dấu đã dùng và tạo bản ghi `SyncClients` diễn ra trong cùng transaction SQLite.
- `SyncClientCredentialStore`: lưu ClientId và bearer token trên máy trạm bằng DPAPI `CurrentUser`; file được ghi dưới dạng mã hóa và thay thế nguyên tử. Có thể đọc lại hoặc xóa thông tin ghép đôi của người dùng Windows hiện tại.
- Khi ghép đôi thành công, token gốc chỉ được trả về một lần từ phương thức Pair. Mã gọi trong tương lai phải truyền token qua HTTPS và lưu bằng credential store; không ghi token ra log.

**Giới hạn và điều kiện trước khi sử dụng:** Chưa có UI tạo/nhập mã, chưa có endpoint ghép đôi HTTPS, chưa có quy trình xác nhận danh tính máy chủ/chứng thư ở máy khách, chưa có giao diện thu hồi và chưa có kiểm thử hai máy. Mã ghép đôi 8 chữ số chỉ được tạo từ phiên quản trị cục bộ đáng tin cậy, không được phơi ra Internet hoặc endpoint không xác thực. Không coi chức năng ghép đôi LAN là đã sẵn sàng vận hành.


## API đọc dùng xác thực token riêng từng máy

Đã bổ sung overload constructor cho `LanApiServer` nhận HTTPS prefix và `SyncClientRegistry`:

- Request Bearer token được xác thực qua hash token trong `SyncClients`; token không xác định hoặc đã thu hồi nhận HTTP 401.
- Chế độ registry không kiểm tra vai trò scheduler/returner/admin: mọi máy đã ghép đôi có quyền đọc lịch ngang nhau.
- Constructor cũ dùng `LanServerOptions` vẫn được giữ để không phá vỡ tích hợp hiện tại; chế độ cũ tiếp tục dùng token chung và kiểm tra role cũ.
- API POST/PUT/DELETE vẫn trả HTTP 501, không có đường ghi dữ liệu mới được bật.

**Lưu ý:** Đây là thay đổi lớp API, chưa nối máy chủ vào vòng đời ứng dụng, chưa có giao diện ghép đôi và chưa chuyển danh sách lịch trên giao diện sang API. Khi khởi tạo chế độ registry, ứng dụng phải gọi `Database.Initialize()` trước để bảo đảm schema tồn tại. Chưa coi tính năng LAN là sẵn sàng triển khai.


## Bảo vệ thứ tự Outbox khi gặp xung đột

- Worker gửi tuần tự theo Sequence.
- Khi máy chủ trả HTTP 409, thao tác hiện tại được chuyển sang trạng thái Conflict và worker dừng lượt đồng bộ ngay tại đó.
- Các thao tác đứng sau không được gửi vượt qua xung đột chưa xử lý. Đây là lựa chọn bảo thủ để tránh thao tác đổi lịch/trả hẹn/xóa lịch sau đó làm sai thứ tự nghiệp vụ.
- Sau khi có giao diện xử lý xung đột và quy trình tiếp tục đồng bộ, worker mới được phép chạy lại.
- Đây chưa phải bộ xử lý xung đột hoàn chỉnh; API ghi phía máy chủ vẫn chưa bật.


## Đặc tả API ghi đồng bộ

Đã bổ sung `docs/SYNC_OPERATION_API_CONTRACT.md` làm hợp đồng cho endpoint `POST /api/v1/sync/operations`. Tài liệu chốt cấu trúc request hiện worker gửi, quy tắc idempotency, kiểm tra ClientId theo token, RowVersion cho tạo/đổi/trả/xóa, tombstone, mã phản hồi và ranh giới transaction.

Đây mới là đặc tả để tránh viết lệch giao thức giữa worker và máy chủ. **Chưa có processor thực thi và endpoint ghi vẫn trả HTTP 501; Worker chưa được bật.** Các bài kiểm thử tích hợp bằng dữ liệu giả lập là điều kiện bắt buộc trước khi mở khóa.


## Bộ kiểm tra request thao tác đồng bộ (chưa áp dụng ghi dữ liệu)

Đã thêm `LanSync/SyncOperationRequest.cs` để phân tích và kiểm tra chặt request theo đúng định dạng hiện tại của OfflineSyncWorker:

- Giới hạn body 256 KB và giới hạn độ sâu JSON.
- Kiểm tra GUID OperationId/AppointmentId, Idempotency-Key trùng OperationId.
- Đối chiếu ClientId trong body với ClientId lấy từ token đã xác thực.
- Chỉ chấp nhận 4 loại thao tác đã định nghĩa.
- Kiểm tra ngày theo yyyy-MM-dd, trạng thái tạo/trả lịch và RowVersion kỳ vọng.
- Kiểm tra SyncId trong payload trùng AppointmentId.

Lớp này chỉ xác thực dữ liệu đầu vào, **không mở endpoint và không ghi cơ sở dữ liệu**. Cần kiểm thử đơn vị cho request hợp lệ, thiếu trường, sai kiểu, sai ClientId, sai Idempotency-Key và RowVersion không liên tục trước khi nối vào processor giao dịch.


## Hash yêu cầu và siết kiểm tra payload

- Bộ kiểm tra `SyncOperationRequest` tính SHA-256 trên nguyên văn UTF-8 của request body để chuẩn bị kiểm tra idempotency phía máy chủ.
- GUID `OperationId` và `AppointmentId` yêu cầu đúng định dạng `D`; payload tạo lịch bắt buộc có `createdAt`.
- Hợp đồng API đã ghi rõ retry cùng OperationId phải giữ nguyên nội dung request body để hash không thay đổi.
- Thay đổi chỉ tăng độ chặt của parser; chưa có processor ghi SQLite và endpoint POST/PUT/DELETE vẫn trả 501.


## Bảo đảm request retry và kiểm tra timestamp

- Outbox lưu JSON request đã serialize một lần, mã hóa bằng DPAPI CurrentUser; worker gửi lại nguyên nội dung này cho mọi lần retry để SHA-256 raw-body không đổi.
- Cơ sở dữ liệu cũ được nâng cấp thêm cột ProtectedRequestBody; các hàng đợi cũ được chuyển đổi một lần khi claim thao tác, trước khi gửi.
- Bộ kiểm tra request xác thực timestamp tạo/trả theo đúng định dạng cục bộ hiện workflow đang phát ra (`yyyy-MM-ddTHH:mm:ss`) và timestamp xóa theo ISO-8601 UTC.
- Đây vẫn là nền tảng kỹ thuật. Chưa có processor giao dịch phía máy chủ, endpoint ghi vẫn khóa HTTP 501 và worker chưa được nối vào ứng dụng.


## Bộ xử lý giao dịch SQLite phía máy chủ (đã thêm, chưa nối HTTP)

Đã thêm `LanSync/SyncOperationProcessor.cs` ở dạng lớp độc lập, nhận chuỗi kết nối SQLite của máy chủ và request đã được xác thực:

- Mỗi thao tác chạy trong transaction SQLite Serializable.
- Kiểm tra OperationId trước khi áp dụng; cùng ClientId + RequestHash trả lại response đã lưu, khác client/hash bị từ chối.
- Tạo lịch kiểm tra SyncId trùng và ghi lịch + AuditLog + SyncOperations trong cùng transaction.
- Đổi lịch/trả lịch dùng điều kiện đồng thời SyncId + trạng thái + RowVersion kỳ vọng.
- Xóa một lịch kiểm tra RowVersion, ghi SyncTombstones, xóa lịch và ghi idempotency record trong cùng transaction.
- Tombstone được kiểm tra trước các thao tác để chặn lịch đã xóa bị tạo/sửa/trả lại từ request cũ.

**Giới hạn quan trọng:** Processor hiện chưa được nối vào `LanApiServer`; endpoint POST/PUT/DELETE vẫn trả HTTP 501. Chưa có test project/integration tests, chưa xác minh hai request đồng thời trên SQLite, chưa có change feed/tombstone download, UI xử lý xung đột hoặc cấu hình chứng thư HTTPS. Không bật worker và không dùng dữ liệu bệnh nhân thật. Cần kiểm thử tự động trước khi nối endpoint.


## Cập nhật kiểm thử tự động (đang xác minh CI)

Đã tạo project `tests/PatientAppointmentManager.Tests` chạy trên Windows runner với .NET Framework 4.8, dùng SQLite tạm và dữ liệu giả lập. Các kiểm thử hiện có:
- Tạo lịch và gửi lại cùng OperationId: chỉ có một bản ghi, response replay đánh dấu `replayed=true`.
- Dùng lại OperationId với request body khác: bị từ chối xung đột.
- ClientId đã xác thực không khớp request: bị từ chối, không ghi lịch.

Workflow Windows đã được bổ sung bước chạy test. Mã kiểm thử được loại khỏi compile của ứng dụng WPF chính. Cần chờ CI xác nhận trên commit mới nhất; chưa được coi là test đã đạt cho tới khi job xanh.

**Các việc vẫn phải làm trước khi bật đồng bộ:** test Change/Return/Delete và RowVersion; test cạnh tranh hai request; API change feed có cursor và tombstone; client pull/apply an toàn không phát sinh Outbox vòng lặp; giao diện xem trạng thái/xung đột; cấu hình TLS và ghép đôi đã xác minh chứng thư. Worker tiếp tục ở trạng thái chưa được khởi chạy tự động.


## API nhận thao tác đồng bộ HTTPS (đã nối, khóa mặc định)

Đã nối route `POST /api/v1/sync/operations` vào `LanApiServer` theo chế độ xác thực token riêng từng máy:

- Route chỉ hoạt động khi khởi tạo máy chủ bằng overload registry và truyền rõ `enableWriteApi: true`.
- Mặc định `enableWriteApi=false`; nếu chưa bật, endpoint trả HTTP 503 `write_api_disabled`.
- Chỉ nhận POST; không mở PUT/DELETE và không có endpoint xóa hàng loạt.
- Body bị giới hạn 256 KB cả khi Content-Length không được cung cấp; UTF-8 sai định dạng bị từ chối.
- Kiểm tra Idempotency-Key, ClientId đã xác thực và toàn bộ payload trước khi gọi processor.
- HTTP 200 trả JSON kết quả gốc; 400 dữ liệu sai; 401 token thiếu/sai; 403 ClientId không khớp; 409 xung đột RowVersion/idempotency; 413 body quá lớn; 503 khi endpoint chưa bật.
- Processor vẫn ghi thao tác và idempotency record trong cùng transaction SQLite.

**Chưa bật trong ứng dụng:** Chưa có cấu hình UI để truyền `enableWriteApi: true`, chưa có kiểm thử HTTP end-to-end qua chứng thư HTTPS, chưa có change feed/pull, chưa có conflict UI. Vì vậy không bật cờ này trên máy đang lưu lịch thật và không bật Worker. Trước khi sử dụng phải xác minh TLS/chứng thư và kiểm thử nhiều máy trên dữ liệu giả.


## Change feed phía máy chủ (đã thêm nền tảng)

- Thêm bảng `SyncChanges` có Sequence tăng đơn điệu làm cursor, SyncId, loại thay đổi, RowVersion, snapshot JSON và thời điểm UTC.
- Processor ghi change feed trong cùng transaction với thao tác lịch và idempotency record. Tạo/đổi/trả phát snapshot upsert; xóa phát tombstone snapshot.
- Thêm API đọc `GET /api/v1/sync/changes?after={cursor}&limit={1..500}`; mọi request cần Bearer token hợp lệ. API trả danh sách thay đổi, `nextCursor` và `hasMore`.
- Cursor không dựa trên thời gian máy khách, tránh bỏ sót thay đổi do lệch đồng hồ.

**Chưa hoàn tất đồng bộ hai chiều:** Chưa có client pull worker, chưa có cơ chế áp dụng snapshot vào SQLite cục bộ mà không phát sinh Outbox, chưa có lưu cursor bền vững hoặc xử lý lịch đã chỉnh sửa offline. API đọc change feed mới là một nửa đường đi. Không bật Worker và không dùng vận hành nhiều máy ở giai đoạn này.


## Cập nhật phục hồi bootstrap sau CI #202

Commit `b87e2ae` đã được GitHub Actions xác nhận **success** (run #202). Bộ test mới kiểm tra tình huống lỗi ở pha chép tombstone sau khi appointment đã được chép:

- Transaction rollback: kết nối mới không nhìn thấy appointment chép dở, cursor hoặc `SyncBootstrapState`.
- Staging vẫn giữ trạng thái `Validated`, có thể retry cùng snapshot sau khi sửa nguyên nhân lỗi.
- Backup trước lần kích hoạt lỗi vẫn tồn tại và vượt `PRAGMA integrity_check`.
- Retry thành công ghi đủ appointment, tombstone, cursor bằng watermark, trạng thái `Ready` và staging `Activated`.

### Giới hạn backup và phục hồi còn mở

- Backup được tạo bằng SQLite online backup API trước khi bắt đầu thay đổi database chính; file có tên duy nhất dạng `.prebootstrap-<UTC>-<GUID>.bak` nằm cạnh database chính.
- Backup được mở ReadOnly và chỉ tiếp tục nếu `PRAGMA integrity_check` trả về `ok`. Nếu tạo/kiểm tra backup thất bại, activation dừng trước khi sửa database chính.
- Backup là bản sao toàn bộ database, có thể chứa dữ liệu bệnh nhân. Cần bảo vệ quyền truy cập thư mục, không gửi backup lên nơi lưu trữ không được phê duyệt và chỉ dùng dữ liệu giả trong kiểm thử.
- Mỗi lần thử activation tạo một backup mới. Hiện chưa có chính sách retention, dọn backup tự động hoặc giao diện khôi phục; không tự xóa các file này.
- Chưa có kiểm thử tiến trình bị kill/mất điện đúng thời điểm commit, phục hồi sau crash trên Windows 7/11, hoặc xác minh filesystem/phần cứng thực tế. Rollback test hiện tại chỉ chứng minh xử lý exception trong tiến trình, không chứng minh hard-crash recovery.
- Việc ép `journal_mode=DELETE` và `synchronous=FULL` là điều kiện kỹ thuật cần thiết cho transaction ATTACH kiểu rollback-journal, không phải bảo đảm tuyệt đối trước lỗi thiết bị lưu trữ hay filesystem.

**Cổng còn mở:** hoàn thiện kiểm thử hard-crash/recovery trên môi trường Windows có dữ liệu giả; quy trình restore được kiểm soát; chính sách bảo vệ và retention backup; sau đó mới chuyển sang HTTP pull client. Không bật API ghi, không tự khởi động worker và không nối applier/UI.


## Diễn tập khôi phục backup vào database tách biệt

Đã bổ sung bài kiểm thử dùng SQLite online backup API để chép file backup trước bootstrap sang một database phục hồi mới, không ghi đè database live. Bài kiểm tra xác nhận database phục hồi vượt `integrity_check`, giữ lại dữ liệu đánh dấu có trước bootstrap và không chứa lịch được nhập từ snapshot; database live sau activation vẫn có snapshot và trạng thái Ready.

Đây là kiểm thử khả năng đọc/khôi phục backup ở cấp SQLite trên Windows CI, **không phải** quy trình restore chính thức của ứng dụng, không ghi đè file database đang sử dụng và không thay thế diễn tập hard-crash/mất điện trên Windows 7/11.


## Bổ sung kiểm thử nội dung backup khi database đang ở WAL mode

Bài kiểm thử `Activate_ConvertsWalToRollbackJournalAndCreatesVerifiedBackup` được mở rộng: tạo một bảng đánh dấu và commit dữ liệu giả khi database live đang ở WAL mode trước khi gọi activation; sau đó mở backup chỉ đọc và xác nhận dữ liệu đánh dấu vẫn tồn tại. Bài kiểm tra này xác nhận online backup giữ lại dữ liệu đã commit trước bootstrap trong kịch bản database đang cấu hình WAL. Nó không mô phỏng kill process hoặc chứng minh power-loss recovery.


## Cập nhật thiết kế kích hoạt bootstrap: transaction một database

Thiết kế ATTACH hai database và chuyển journal mode sang DELETE đã được thay thế vì gây lỗi khóa SQLite và làm tăng độ phức tạp recovery.

Thiết kế hiện tại:
- Không dùng `ATTACH`, không thay đổi `journal_mode`; database chính có thể tiếp tục ở WAL.
- Đọc staging trong transaction riêng, kiểm tra metadata, số lượng và SHA-256; materialize các hàng đã xác thực trước khi ghi live.
- Tạo backup online của live database trước khi thay đổi.
- Ghi Appointments, SyncTombstones, SyncPullState và SyncBootstrapState=Ready trong một transaction duy nhất trên database live.
- Sau khi live commit, cập nhật BootstrapStageInfo.State=Activated trong transaction riêng ở staging.
- Nếu tiến trình dừng sau live commit nhưng trước khi staging được đánh dấu, lần chạy lại so khớp ServerKey, SnapshotId, watermark, checksum và counts với trạng thái Ready; nếu khớp thì không chép lại, chỉ hoàn tất marker staging.
- Nếu trạng thái live đã tồn tại nhưng không khớp snapshot, thao tác từ chối và không ghi đè.

Giới hạn: retry idempotent được kiểm thử bằng mô phỏng trạng thái dừng giữa hai transaction; đây chưa phải hard-process-crash test. Backup vẫn được tạo trước mỗi lần gọi Activate, chưa có retention hoặc giao diện restore. API ghi vẫn tắt, Worker không tự chạy, chưa nối UI/SyncChangeApplier và chưa dùng dữ liệu thật.


## Ghi chú hiệu lực tài liệu sau thay đổi activation ở commit 736bb27

Các mục lịch sử phía trên mô tả ATTACH, super-journal, ép `journal_mode=DELETE` và transaction trên hai database là thiết kế cũ, không còn phản ánh mã hiện tại. Thiết kế có hiệu lực là transaction một database được mô tả ở mục "Cập nhật thiết kế kích hoạt bootstrap: transaction một database" bên dưới.

Kết quả CI #213 trên commit `736bb27`: build WPF thành công, 26/26 kiểm thử LAN đạt, artifact được upload. Các bài test WAL xác nhận giữ nguyên WAL và backup chứa marker đã commit. Bài retry xác nhận trạng thái live Ready có thể được đối chiếu để hoàn tất marker staging mà không chép trùng.

**Chưa đạt hard-crash recovery:** chưa có bằng chứng tiến trình bị kill khi transaction live thực sự đang mở; chưa thử trên Windows 7/11; chưa thử power-loss. Không được coi test rollback exception hoặc test retry mô phỏng là thay thế cho các phép thử đó.


## Kết quả kiểm thử bổ sung sau commit 736bb27

- Commit `8fcd231`: CI #214 **SUCCESS**. Chủ yếu đồng bộ lại chú thích mã nguồn và tài liệu theo kiến trúc activation một database.
- Commit `fafcdef`: CI #215 **SUCCESS**. Build WPF thành công; toàn bộ **27/27** kiểm thử LAN đạt; artifact Windows được tạo.
- Kiểm thử mới `Activate_RejectsMismatchedExistingReadyStateWithoutOverwriting` xác nhận khi live database đã có trạng thái Ready nhưng snapshotId/watermark/checksum không khớp, activation phải từ chối; không chép appointments/tombstones và không sửa trạng thái Ready hiện hữu.

**Cổng còn mở không đổi:** chưa có process-crash test C được chứng minh trên Windows 7/11, chưa có power-loss test D, chưa có quy trình restore UI/retention backup. Không bật API ghi, không tự khởi động worker, không nối applier/UI và không merge nhánh LAN.


## Ghi chú dọn tài liệu lịch sử

Các đoạn lịch sử "Cập nhật phục hồi bootstrap sau CI #202", "Bổ sung kiểm thử nội dung backup khi database đang ở WAL mode" và các ghi chú trước commit `736bb27` có nhắc transaction ATTACH, super-journal hoặc ép journal_mode=DELETE. Đây là mô tả lịch sử của thiết kế đã bị thay thế, không phải yêu cầu hoặc hành vi hiện tại. Thiết kế hiện tại duy nhất là transaction trên live database, giữ nguyên journal mode, như mục "Cập nhật thiết kế kích hoạt bootstrap: transaction một database".

Kết quả CI #216 trên commit `ff93d27`: **SUCCESS**. CI #215 xác nhận 27/27 bài kiểm thử LAN đạt; CI #216 xác nhận commit cập nhật tài liệu được build thành công. Chưa có test C process-crash hợp lệ và chưa có test D power-loss.


## Kết quả SQLite process-crash harness độc lập: CI #237

Commit `70eb1c5` bổ sung harness chạy bằng tiến trình con trên Windows CI. Harness xác nhận tiến trình con đã mở transaction SQLite, thực hiện INSERT chưa commit, phát tín hiệu kèm PID rồi giữ transaction mở; tiến trình cha xác minh tiến trình còn sống và kết thúc nó. Kết nối mới sau đó chạy `PRAGMA integrity_check`, xác nhận marker đã commit còn nguyên và marker chưa commit không tồn tại.

Log CI #237 ghi nhận:
- `PASS: DELETE mode recovered after killing PID recorded by the child.`
- `PASS: WAL mode recovered after killing PID recorded by the child.`
- `PASS: process-crash recovery verified for DELETE and WAL modes.`

Build WPF, kiểm thử LAN Sync Processor và upload artifact đều thành công trong CI #237.

**Phạm vi bằng chứng:** đây là process-crash recovery của SQLite độc lập, trên Windows Server 2022 runner và phiên bản System.Data.SQLite của harness. Không phải kiểm thử kill process trong chính transaction của `SyncBootstrapStagingImporter.Activate()`; không phải power-loss test; chưa có bằng chứng chạy trên Windows 7 hoặc Windows 11 thực tế. Cổng hard-crash importer C và power-loss D vẫn mở. Các điều kiện rollout an toàn tiếp tục giữ nguyên.
