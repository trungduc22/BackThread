<p align="center"><img src="images/icon.svg" width="72" alt="BackThread icon"></p>

<h1 align="center">BackThread</h1>

<p align="center">
  <a href="../README.md">English</a> ·
  <b>Tiếng Việt</b>
</p>

<p align="center"><b>Biến chiếc iPhone cũ trong ngăn kéo thành loa phụ và màn hình điều khiển cho máy tính Windows.</b><br>
Phát âm thanh PC sang iPhone, điều khiển nhạc, xem thông báo và bấm phím tắt qua cáp USB hoặc Wi-Fi.<br>
Hỗ trợ Windows 10/11 và iOS 12–18. Không cần tài khoản, không cloud, không cần cài thêm .NET.</p>

<p align="center">
  <a href="https://github.com/trungduc22/BackThread/releases"><b>Tải về</b></a> ·
  <a href="#bắt-đầu-trong-3-bước"><b>Bắt đầu nhanh</b></a> ·
  <a href="#bạn-làm-được-gì"><b>Tính năng</b></a>
</p>

<p align="center"><img src="images/hero-v2-dark-vi.png" width="860" alt="Giao diện BackThread Calm Mica nền tối"><br>
<sub>Ảnh xem trước giao diện với dữ liệu mẫu (nền tối Calm Mica &amp; nền sáng bên dưới).</sub></p>

| Giao diện sáng | Mô-đun &amp; Cài đặt |
| :---: | :---: |
| ![BackThread nền sáng](images/hero-v2-light-vi.png) | ![BackThread mô-đun](images/modules-v2-dark-vi.png) |

**BackThread** kết nối máy tính Windows với một chiếc iPhone đặt ngay trên bàn. Bạn có thể nghe âm thanh PC qua loa/tai nghe iPhone, điều khiển nhạc từ xa, chuyển video sang màn hình phụ hoặc bấm nhanh các nút công việc — mọi dữ liệu chạy thẳng trong mạng nội bộ của riêng bạn.

---

## Bạn làm được gì

| Dùng để làm gì | Trải nghiệm thực tế |
|---|---|
| **Phát âm thanh PC sang iPhone** | Chọn **Chỉ PC**, **Chỉ iPhone**, hoặc **Cả hai** — hỗ trợ trộn âm từ nhiều máy tính cùng lúc |
| **Điều khiển nhạc &amp; video** | Giao diện Now Playing dịu mắt, chuyển bài, tăng giảm âm lượng và chuyển video |
| **Thông báo từ máy tính** | Đẩy thông báo lên thanh gọn trên iPhone và chia sẻ xem trước sang **OmniInbox** |
| **Bảng phím tắt cảm ứng** | Tạo các ô bấm nhanh mở ứng dụng, chạy kịch bản hoặc thao tác thường ngày |
| **Hỗ trợ nhiều PC** | Kết nối tối đa 3 máy Windows sạch sẽ với kênh âm thanh tách biệt |
| **Riêng tư, không cloud** | Chạy trực tiếp qua cáp USB Apple hoặc Wi-Fi nội bộ quét mã QR, không cần đăng nhập |

---

## Bắt đầu trong 3 bước

Bạn chỉ cần một máy **Windows 10/11** và một chiếc **iPhone chạy iOS 12–18** (như iPhone 6 cũ). Bản đóng gói sẵn không cần cài thêm `.NET`.

### 1. Mở BackThread trên Windows

*(Bản V2 hiện chưa phát hành tag riêng vì đang gom đủ sửa lỗi và module mới thành một đợt.)* Khi phát hành trên [**Releases**](https://github.com/trungduc22/BackThread/releases) sẽ có đúng 2 lựa chọn:

- **Bản cài đặt:** tải và chạy **`BackThread-Setup-x64.exe`**
- **Bản chạy ngay (Portable):** giải nén **`BackThread-Portable-win-x64.zip`** và mở **`BackThread.App.exe`**

Tiến trình nền gọn nhẹ (`BackThread.Daemon.exe`) giữ kết nối ở khay hệ thống và giải phóng giao diện khi bạn đóng cửa sổ.

### 2. Kết nối iPhone

| Cáp USB (cắm là chạy) | Wi-Fi (không dây bằng mã QR) |
|---|---|
| Cài file `.ipa`, `.tipa` hoặc `.deb` tương ứng từ [**Releases**](https://github.com/trungduc22/BackThread/releases) lên iPhone. | Cài app lên iPhone và đảm bảo điện thoại dùng chung mạng Wi-Fi với máy tính. |
| Cắm cáp USB, bấm **Tin cậy máy tính này** trên iPhone để tự động ghép nối. | Vào mục **Devices** trên BackThread Windows, chọn ghép Wi-Fi rồi quét mã QR trên iPhone. |

### 3. Chọn chế độ âm thanh &amp; sử dụng

Mở BackThread, chọn **Phone Only** hoặc **Both** ở mục âm thanh và bật nhạc/video trên PC — âm thanh sẽ phát ngay sang iPhone.

---

<details>
<summary><b>Dành cho lập trình viên (build từ mã nguồn &amp; tài liệu kỹ thuật)</b></summary>

BackThread V2 chạy trên **.NET 10 Native AOT**, **WinUI 3 (Windows App SDK 2.7.0)**, **NativeShellKit 1.1.1** và client iOS viết bằng **Objective-C / C11** (`69/69` test headless đều pass).

```powershell
dotnet build BackThread.Desktop.sln -c Release -p:Platform=x64
dotnet run --no-build --project tests/BackThread.Tests/BackThread.Tests.csproj -c Release
.\BackThread.App.exe --self-test --require-native-aot
```

- [BUILD_WINDOWS.md](BUILD_WINDOWS.md) &amp; [BUILD_IOS.md](BUILD_IOS.md)
- [ARCHITECTURE.md](ARCHITECTURE.md) · [SECURITY.md](SECURITY.md) · [CHANGELOG.md](../CHANGELOG.md)

</details>

---

## Thuộc bộ ứng dụng Lopitan Native Suite

| Ứng dụng | Công dụng chính |
|---|---|
| **BackThread** | Biến iPhone cũ thành loa phụ, màn hình nhạc &amp; bảng phím tắt Windows *(repo này)* |
| [**OmniInbox**](https://github.com/trungduc22/OmniInbox) | Hộp thư &amp; thông báo hợp nhất gọn gàng (IMAP, Windows alerts, BackThread) |
| [**DailyOps**](https://github.com/trungduc22/DailyOps) | Lịch cá nhân, nhắc gia hạn gói dùng thử &amp; tự động hóa không ngốn RAM |
| [**HiberDesk**](https://github.com/trungduc22/HiberDesk) | Lưu/khôi phục tab trình duyệt, dọn thư mục an toàn &amp; đồng bộ 2 máy |
| [**GhostCode**](https://github.com/trungduc22/GhostCode) | Tự động lưu bản sao code C/C++/Python kèm so sánh diff và chạy test mẫu |
| [**NativeShellKit**](https://github.com/trungduc22/NativeShellKit) &amp; [**LopitanCore**](https://github.com/trungduc22/LopitanCore) | SDK giao diện Calm Mica WinUI 3 &amp; lõi điều phối IPC cho cả hệ sinh thái |

Phát hành theo [Giấy phép MIT](../LICENSE).
