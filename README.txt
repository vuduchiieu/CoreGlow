COREGLOW - nhiệt độ + usage CPU/GPU, RAM/VRAM
==============================================

Viết bằng C# (WPF, .NET Framework 4.8 - có sẵn trong Windows 10/11).
Không cần cài Python hay thư viện gì.

Chạy
----
- Bấm đúp dist\CoreGlow.exe. App tự xin quyền Admin (UAC) để đọc nhiệt độ CPU.
- Cả thư mục dist\ là app hoàn chỉnh: có thể chép sang máy khác (giữ nguyên lib\ và redist\ bên trong).
- Đọc nhiệt độ CPU cần driver PawnIO. Máy nào chưa có, app sẽ hỏi một lần và tự cài
  (bộ cài chính chủ trong redist\). Để sau thì: chuột phải → Cài PawnIO.

Sử dụng
-------
- Vòng tròn: nhiệt độ (0-100°C). Số to = nhiệt độ, số nhỏ = % usage.
- Thanh ngang: RAM (cột CPU) và VRAM (cột GPU).
- Màu chung cho vòng, thanh và %: xanh dương <50, xanh lá 50-64, vàng 65-74, cam 75-84, đỏ từ 85.
- Kéo bằng chuột trái để di chuyển; lăn chuột để phóng to/thu nhỏ.
- Chuột phải: Khoá vị trí, Hiện nền, Cỡ, Khởi động cùng Windows, Thoát.
  Tắt "Hiện nền" để chỉ còn vòng + số (hợp để đặt trên game chạy Borderless/Windowed).
- Tự đổi sáng/tối theo Windows. Luôn nằm trên cùng.
- "Khởi động cùng Windows" tạo task CoreGlow trong Task Scheduler (quyền cao nhất,
  lúc đăng nhập) nên không hiện UAC mỗi lần.

Dòng cảnh báo vàng ở đáy
------------------------
- "Chạy không có quyền Admin..."  : bấm Yes ở hộp thoại UAC.
- "Chưa cài PawnIO..."            : chuột phải → Cài PawnIO.
- "Không nạp được LibreHardwareMonitor": thiếu DLL trong dist\lib\; chi tiết trong log.

Dòng lệnh
---------
  CoreGlow.exe --demo       dữ liệu giả, thử giao diện, không cần Admin
  CoreGlow.exe --sensors    in toàn bộ cảm biến (để sửa tên sensor trong src\Sensors.cs)
  CoreGlow.exe --selftest   chạy bộ kiểm tra logic

Build lại từ mã nguồn
---------------------
- Chạy build.bat (dùng trình biên dịch C# có sẵn trong Windows, không cần cài gì).
- Mã nguồn: src\*.cs. Ngưỡng màu: Theme.ColorLevels (src\Theme.cs).
  Tên sensor: Picker (src\Sensors.cs). Kích thước/bố cục: hằng số đầu src\WidgetWindow.cs.
- lib\ chứa DLL của LibreHardwareMonitor 0.9.6 (bản .NET Framework), được chép vào dist\lib\.

Dữ liệu: %APPDATA%\CoreGlow\config.json và coreglow.log (bản trước tên PCWidget: tự chuyển sang).
Ghi công thư viện: xem NOTICE.txt
