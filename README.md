# CopyFlow

CopyFlow là ứng dụng desktop macOS hỗ trợ scan-to-copy: quét tài liệu từ máy scan tương thích và gửi bản scan tới máy in. Ứng dụng được xây dựng bằng .NET 8 và Avalonia, sử dụng NAPS2 SDK cho chức năng quét.

## Yêu cầu

- .NET 8 SDK
- macOS và thiết bị scan/máy in đã được cấu hình
- SANE khi sử dụng máy scan cần SANE

## Build

Trong thư mục `scripts`, chạy:

```bash
./build-mac.sh
```

Mặc định script build cho Apple Silicon. Để build cho Mac Intel:

```bash
./build-mac.sh x64
```

Các thiết lập thiết bị và scan/in nằm trong `src/ScanToCopy/Services/AppConfig.cs`.
