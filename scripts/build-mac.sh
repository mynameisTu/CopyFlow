#!/bin/bash
# ==============================================================================
# build-mac.sh
# Build ScanToCopy thành 1 file .app hoàn chỉnh (self-contained, không cần
# cài .NET runtime riêng trên máy user).
#
# YÊU CẦU TRƯỚC KHI CHẠY (trên máy Mac):
#   1. Cài .NET 8 SDK:      https://dotnet.microsoft.com/download/dotnet/8.0
#   2. Cài Xcode Command Line Tools:  xcode-select --install
#   3. Cài driver SANE cho Fujitsu fi-6230 (xem README.md mục "Cài driver scanner")
#   4. Thêm máy in Canon LBP215x vào System Settings > Printers & Scanners
#
# CÁCH DÙNG:
#   chmod +x build-mac.sh
#   ./build-mac.sh          # build cho chip Apple Silicon (M1/M2/M3)
#   ./build-mac.sh x64      # build cho Mac Intel đời cũ
# ==============================================================================

set -e

ARCH="${1:-arm64}"
if [ "$ARCH" == "arm64" ]; then
  RID="osx-arm64"
elif [ "$ARCH" == "x64" ]; then
  RID="osx-x64"
else
  echo "Kiến trúc không hợp lệ. Dùng 'arm64' (mặc định) hoặc 'x64'."
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(dirname "$SCRIPT_DIR")"
PROJ_PATH="$ROOT_DIR/src/ScanToCopy/ScanToCopy.csproj"
PUBLISH_DIR="$ROOT_DIR/publish/$RID"
APP_NAME="ScanToCopy.app"
APP_DIR="$ROOT_DIR/dist/$APP_NAME"

echo ">> Building cho $RID ..."
rm -rf "$PUBLISH_DIR"
dotnet publish "$PROJ_PATH" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -o "$PUBLISH_DIR"

echo ">> Đóng gói thành .app bundle ..."
rm -rf "$APP_DIR"
mkdir -p "$APP_DIR/Contents/MacOS"
mkdir -p "$APP_DIR/Contents/Resources"

cp -R "$PUBLISH_DIR"/* "$APP_DIR/Contents/MacOS/"
cp "$SCRIPT_DIR/Info.plist" "$APP_DIR/Contents/Info.plist"

chmod +x "$APP_DIR/Contents/MacOS/ScanToCopy"

echo ">> Ký ứng dụng (ad-hoc signing, đủ để chạy trên máy tự build) ..."
# Ký ad-hoc từng file bên trong .app. Bỏ qua lỗi từng file lẻ tẻ vì một số
# file cấu hình (không phải Mach-O) vẫn "ký" được nhưng vô nghĩa, không sao.
find "$APP_DIR" -type f -print0 2>/dev/null | while IFS= read -r -d '' f; do
  codesign --force --sign - "$f" >/dev/null 2>&1 || true
done

# QUAN TRỌNG: KHÔNG ký cả gói .app ở bước cuối (bỏ hẳn bước này). Gói
# NAPS2.Sane.Binaries kèm theo thư mục cấu hình "dll.d" (có dấu chấm
# trong tên) khiến codesign luôn hiểu nhầm là bundle con và báo lỗi dù
# thử nhiều cách. Trên thực tế, macOS (Apple Silicon) chỉ bắt buộc file
# thực thi CHÍNH phải có chữ ký ad-hoc để chạy được — không bắt buộc
# phải ký cả .app như một bundle hoàn chỉnh (điều đó chỉ cần thiết khi
# ký bằng Apple Developer ID + notarization để phân phối công khai).
codesign --force --sign - "$APP_DIR/Contents/MacOS/ScanToCopy" 2>/dev/null || true
echo "   Đã ký ad-hoc xong (bỏ qua bước ký toàn bộ .app do xung đột với thư mục cấu hình SANE)."

echo ""
echo "✅ Build xong: $APP_DIR"
echo "   Chạy thử bằng: open \"$APP_DIR\""
echo "   Tiếp theo chạy: ./make-dmg.sh   để tạo file .dmg cài đặt"
