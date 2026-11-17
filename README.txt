COREGLOW - nhiệt độ + usage CPU/GPU, RAM/VRAM
==============================================

Viết bằng C# (WPF, .NET Framework 4.8 - có sẵn trong Windows 10/11).
Không cần cài thêm runtime hay thư viện gì.

Cài đặt
-------
- Chạy dist\CoreGlowSetup.exe (cần quyền Admin). Bộ cài:
  - chép app vào C:\Program Files\CoreGlow, tạo shortcut Start Menu (và Desktop nếu chọn)
  - cài driver PawnIO (cần để đọc nhiệt độ CPU) nếu máy chưa có
  - tuỳ chọn: Khởi động cùng Windows, Mở CoreGlow sau khi cài
- Chạy lại dist\CoreGlowSetup.exe để cập nhật (thiết lập được giữ nguyên).
- Gỡ: Settings > Apps > CoreGlow > Uninstall (driver PawnIO được giữ lại).
- File chưa có chữ ký số nên lần đầu Windows SmartScreen có thể cảnh báo:
  bấm "More info" > "Run anyway".
- Nếu PawnIO bị gỡ sau này: khi mở, app hỏi cài lại. Yes: cài xong app mới chạy. No: app thoát.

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
- "Không nạp được LibreHardwareMonitor": thiếu DLL trong thư mục lib\ của app; chi tiết trong log.

Dòng lệnh
---------
  CoreGlow.exe --demo       dữ liệu giả, thử giao diện, không cần Admin
  CoreGlow.exe --sensors    in toàn bộ cảm biến (để sửa tên sensor trong src\Sensors.cs)
  CoreGlow.exe --selftest   chạy bộ kiểm tra logic
  CoreGlow.exe --uninstall  gỡ app (Settings > Apps dùng lệnh này)

Build từ mã nguồn
-----------------
- build.bat          -> dist\CoreGlowSetup.exe (bộ cài, chứa sẵn app + DLL + bộ cài PawnIO;
                        dist\ không đưa lên git)
- build.bat app      -> chỉ build app vào obj\app (để thử mà không cần cài)
- tools\make_icon.bat -> vẽ lại icon assets\CoreGlow.ico (mã vẽ: tools\MakeIcon.cs)
  Tất cả dùng trình biên dịch C# có sẵn trong Windows, không cần cài gì.
- Thư mục:
  src\     mã nguồn app. Ngưỡng màu: Theme.ColorLevels (src\Theme.cs); tên sensor: Picker
           (src\Sensors.cs); kích thước/bố cục: hằng số đầu src\WidgetWindow.cs
  setup\   mã nguồn bộ cài
  lib\     DLL của LibreHardwareMonitor 0.9.6 (bản .NET Framework)
  redist\  bộ cài PawnIO chính chủ
  assets\  icon

Dữ liệu: %APPDATA%\CoreGlow\config.json và coreglow.log.
Ghi công thư viện: xem NOTICE.txt
