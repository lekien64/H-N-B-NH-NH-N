# Sổ hẹn CT – mapping dữ liệu cho bản Internet

## Phạm vi dữ liệu đã được bệnh viện phê duyệt theo xác nhận của người triển khai
Chỉ đồng bộ các trường tối thiểu cần thiết để lập và quản lý lịch hẹn:
- Mã bệnh nhân (PatientCode).
- Tên bệnh nhân (PatientName).
- Khoa/phòng (Department), mã chỉ định (ExamCode) và tên dịch vụ (ServiceName) để nhận diện đúng lịch CT.
- Trạng thái tiêm thuốc cản quang (InjectionStatus).
- Ngày hẹn (AppointmentDate), buổi (Shift), trạng thái (Status).
- Thời điểm tạo và trả hẹn (CreatedAt, ReturnedAt) cùng thông tin audit cần thiết.

Không đồng bộ hồ sơ bệnh án, chẩn đoán, kết quả chụp, hình ảnh, thông tin điều trị, tài khoản đăng nhập website bệnh viện, lịch sử trình duyệt hoặc dữ liệu SavedLogins.

Mã BN và tên BN vẫn phải được bảo vệ như dữ liệu cá nhân có thể nhận diện người bệnh. Chỉ người dùng thuộc tổ chức được phân quyền mới được đọc dữ liệu.

## Mapping SQLite hiện tại
| SQLite | Supabase | Ghi chú |
|---|---|---|
| Appointments.Id (INTEGER) | appointments.id (UUID) | Không dùng UUID thay thế trực tiếp khóa số cũ trong UI. Cần cột ánh xạ cloud_id trong cache hoặc bảng mapping riêng. |
| PatientCode | patient_code | Mã BN |
| PatientName | patient_name | Tên BN |
| Department | department | Khoa/phòng |
| ExamCode | exam_code | Mã chỉ định/phiếu |
| ServiceName | service_name | Tên dịch vụ đầy đủ |
| InjectionStatus | injection_status | Có tiêm / Không tiêm / Chưa xác định |
| AppointmentDate | appointment_date | Kiểu ngày |
| Shift | shift | Sáng / Chiều |
| Status | status | Đã hẹn / Đã trả lịch |
| CreatedAt | created_at | Thời điểm tạo |
| ReturnedAt | returned_at | Thời điểm trả |

Các bảng SavedLogins, BrowserHistory và dữ liệu cấu hình trình duyệt tiếp tục chỉ nằm trên máy; không được đưa vào Supabase.

## Quy tắc nhận diện lịch trùng đã chốt
Một lịch chỉ được xem là trùng khi **đồng thời trùng chính xác Mã bệnh nhân (PatientCode) và Mã phiếu chỉ định (ExamCode)** trong cùng tổ chức.
- Cùng mã BN nhưng khác mã phiếu chỉ định: được phép tạo lịch mới.
- Chỉ xét lịch đang hoạt động (status = `Đã hẹn`, chưa xóa mềm). Lịch đã trả hoặc đã xóa mềm không chặn việc tạo lịch mới.
- Nếu thiếu một trong hai mã, máy chủ không thể xác định khóa trùng đáng tin cậy; client phải kiểm tra đủ hai mã trước khi cho tạo lịch Internet.
- Kiểm tra trùng nghiệp vụ ở giao diện vẫn chỉ chạy khi người dùng bấm **Quét danh sách**. Không tự động so trùng khi quét riêng từng bệnh nhân.
- RPC tạo lịch và unique partial index trên máy chủ là lớp bảo vệ cuối cùng, ngăn hai máy cùng tạo một cặp mã trùng đồng thời.
- Khi máy chủ trả `result = duplicate`, client phải hiển thị lịch hiện có và không được coi đó là tạo lịch thành công.

## Các điểm gọi dữ liệu cần thay thế
- Khởi tạo: Database.Initialize().
- Tra cứu trùng và tìm lịch: HasActiveAppointment, FindActiveAppointment, FindLatestAppointment.
- Tạo lịch: Add.
- Danh sách/lọc: GetAppointments.
- Đổi lịch: UpdateAppointmentSchedule.
- Trả hẹn: Return.
- Xóa: DeleteAppointment, DeleteAppointments, CountAppointments.

Những luồng backup/restore/merge hiện thao tác trực tiếp trên SQLite và Google Drive. Google Drive tiếp tục chỉ dùng backup/restore; không được dùng làm nguồn đồng bộ đồng thời.

## Các vấn đề phải xử lý trước khi kết nối dữ liệu thật
1. **Khóa định danh:** SQLite dùng INTEGER Id, Supabase dùng UUID. Cần ánh xạ ổn định, không dựa vào thứ tự dòng hoặc mã BN đơn lẻ.
2. **Phân quyền:** RPC đã tách quyền tạo/đổi (admin/scheduler), trả hẹn (admin/returner), xóa mềm/khôi phục (admin); viewer chỉ đọc. Cần kiểm thử RLS và quyền thực tế trên dự án Supabase thử nghiệm.
3. **Xóa:** không cho client xóa vật lý. Dùng soft-delete có quyền admin, ghi audit và kiểm tra row version.
4. **Audit:** thao tác dữ liệu và audit phải nằm trong cùng transaction phía máy chủ; không để client tự tạo lịch sử rời rạc.
5. **Chống ghi đè:** đổi/trả phải cập nhật có điều kiện theo row_version và trạng thái hiện tại. Một trong hai máy thao tác sau phải nhận xung đột rõ ràng.
6. **Chống gửi lặp:** các thao tác ghi cần idempotency key để tránh tạo hai lịch khi timeout/retry.
7. **Online-only:** khi không xác thực được phiên hoặc không kết nối được máy chủ, khóa toàn bộ thao tác ghi. Cache chỉ đọc và phải hiển thị rõ thời điểm đồng bộ cuối.
8. **Import ban đầu:** sao lưu SQLite, chạy dry-run, đối chiếu số lượng và xung đột; chỉ bật cloud sau khi người có trách nhiệm xác nhận kết quả.

## Trình tự kỹ thuật
1. Tạo model/API DTO và repository cloud tách khỏi UI; chưa đổi nguồn dữ liệu ở bước này.
2. Bổ sung Supabase Auth, quản lý phiên an toàn và kiểm tra kết nối.
3. Hoàn thiện migration/RLS/quyền/transaction/idempotency và kiểm tra trùng.
4. Thêm cache SQLite có ánh xạ UUID và đồng bộ một chiều từ máy chủ.
5. Chuyển từng thao tác đọc/ghi sang repository cloud, giữ nguyên quy tắc nghiệp vụ hiện tại.
6. Kiểm thử hai máy, sau đó mới thử tải và mở rộng 6–10 máy.

## Trạng thái
Đây là tài liệu phân tích và mapping. Migration SQL 001–006 đã được viết trong nhánh Internet nhưng chưa chạy trên Supabase. Chưa có kết nối Supabase trong WPF, chưa thay đổi dữ liệu thật, chưa chạy import và chưa xác nhận build bản Internet.
