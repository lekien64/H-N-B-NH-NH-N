# Sổ hẹn CT: kế hoạch đồng bộ hai máy bằng Supabase Free

## Mục tiêu

- Máy 1 chuyên tạo/đổi lịch.
- Máy 2 chuyên trả hẹn.
- Hai máy cùng đọc/ghi một nguồn dữ liệu trung tâm.
- Không dùng Google Drive để đồng bộ đồng thời; Google Drive chỉ giữ vai trò sao lưu/khôi phục.
- Giữ SQLite cục bộ trong giai đoạn chuyển đổi và có bản sao lưu trước khi nhập dữ liệu.

## Trạng thái triển khai

Đây là nhánh chuẩn bị nền tảng: có migration PostgreSQL, mô hình tổ chức/thành viên, phân quyền theo tổ chức, nhật ký thao tác, phiên bản bản ghi và soft-delete. Chưa có kết nối từ ứng dụng WPF tới Supabase và chưa có dữ liệu bệnh nhân nào được tải lên.

## Vì sao chưa thể bật đồng bộ ngay

Ứng dụng hiện dùng SQLite tại `%LOCALAPPDATA%\\PatientAppointmentManager\\appointments.db`. Bảng Appointments hiện có các trường: PatientCode, PatientName, Department, ExamCode, ServiceName, InjectionStatus, AppointmentDate, Shift, Status, CreatedAt, ReturnedAt. Các thao tác thêm, đổi lịch, trả lịch và xóa đang chạy trực tiếp trên SQLite.

Để đồng bộ an toàn cần triển khai tiếp:
1. Đăng nhập Supabase Auth riêng cho từng máy/người dùng.
2. Lớp repository/API thay thế các thao tác SQLite cho dữ liệu lịch hẹn.
3. Import SQLite lên trung tâm theo giao dịch, kiểm tra số lượng và đối chiếu trước khi bật.
4. Realtime subscription và tải bù khi mất mạng.
5. Optimistic concurrency dựa trên row_version; không ghi đè thay đổi mới hơn.
6. Xóa mềm để đồng bộ việc xóa giữa các máy.
7. Kiểm thử hai máy cùng sửa/trả một lịch, mất mạng, khởi động lại và sao lưu/khôi phục.

## Quyền và bảo mật

- Không bao giờ nhúng Supabase service_role key vào ứng dụng desktop.
- Ứng dụng chỉ được dùng publishable/anon key cùng phiên đăng nhập Supabase Auth.
- RLS giới hạn dữ liệu theo organization membership.
- Tài khoản máy hẹn có role scheduler; máy trả hẹn có role returner; quản trị viên có role admin.
- Không ghi mật khẩu, access token hay dữ liệu bệnh nhân vào log.

## Cảnh báo dữ liệu y tế

Tên bệnh nhân, mã bệnh nhân và lịch khám là dữ liệu cá nhân nhạy cảm. Migration này chỉ tạo cấu trúc, không tải dữ liệu thật. Trước khi đưa dữ liệu bệnh viện lên dịch vụ đám mây bên ngoài, cần được đơn vị quản lý/hạ tầng và bộ phận phụ trách bảo mật, pháp chế hoặc bảo vệ dữ liệu của bệnh viện chấp thuận. Gói miễn phí không đồng nghĩa với bảo đảm tuân thủ quy định dữ liệu y tế, SLA hay sao lưu.

## Thiết lập Supabase cần người dùng thực hiện

1. Tạo project Supabase Free và chọn khu vực gần Việt Nam nhất nếu có.
2. Chưa nhập dữ liệu bệnh nhân.
3. Mở SQL Editor, chạy toàn bộ file `supabase/migrations/001_initial_schema.sql`.
4. Tạo hai tài khoản Auth riêng, không dùng chung tài khoản.
5. Tạo organization và gán hai user vào organization_members. Chỉ thực hiện sau khi đã thống nhất chính sách bảo mật.
6. Không gửi service_role key qua chat, GitHub hoặc nhúng vào file cấu hình ứng dụng.

## Kiểm thử trước khi dùng thật

- Máy A tạo lịch, máy B thấy lịch.
- Máy B trả hẹn, máy A thấy trạng thái.
- Hai máy cùng trả một lịch: chỉ một thao tác thành công.
- Hai máy cùng đổi lịch: máy ghi sau phải nhận xung đột, không âm thầm ghi đè.
- Mất Internet: ứng dụng báo rõ không thể ghi dữ liệu trung tâm; không tự tạo bản dữ liệu độc lập.
- Kết nối lại: tải thay đổi bị lỡ và đối chiếu số lượng.
- Khôi phục: phải có bản sao lưu kiểm tra được trước khi thay đổi dữ liệu trung tâm.

## Hạn mức miễn phí

Supabase Free có giới hạn và có thể thay đổi theo thời điểm. Không coi gói miễn phí là dịch vụ vận hành bệnh viện có cam kết sẵn sàng. Cần kiểm tra hạn mức, chính sách tạm dừng project, vị trí lưu trữ và điều khoản hiện hành trước khi đưa vào sử dụng.
