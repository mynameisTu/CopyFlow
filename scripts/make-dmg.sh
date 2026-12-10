#!/bin/bash
# ==============================================================================
# make-dmg.sh
# Đóng gói ScanToCopy.app (đã tạo bởi build-mac.sh) thành file .dmg để
# cài đặt, có shortcut kéo-thả vào thư mục Applications.
#
# CÁCH DÙNG:
#   chmod +x make-dmg.sh
#   ./make-dmg.sh
# ==============================================================================

set -e

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(dirname "$SCRIPT_DIR")"
DIST_DIR="$ROOT_DIR/dist"
APP_PATH="$DIST_DIR/ScanToCopy.app"
DMG_NAME="ScanToCopy-1.0.0.dmg"
DMG_PATH="$DIST_DIR/$DMG_NAME"
STAGING_DIR="$DIST_DIR/dmg-staging"

if [ ! -d "$APP_PATH" ]; then
  echo "❌ Không tìm thấy $APP_PATH. Chạy ./build-mac.sh trước."
  exit 1
fi

echo ">> Chuẩn bị thư mục staging cho .dmg ..."
rm -rf "$STAGING_DIR" "$DMG_PATH"
mkdir -p "$STAGING_DIR"
cp -R "$APP_PATH" "$STAGING_DIR/"
ln -s /Applications "$STAGING_DIR/Applications"

echo ">> Tạo file .dmg ..."
hdiutil create -volname "Scan To Copy" \
  -srcfolder "$STAGING_DIR" \
  -ov -format UDZO \
  "$DMG_PATH"

rm -rf "$STAGING_DIR"

echo ""
echo "✅ Đã tạo: $DMG_PATH"
echo "   Gửi file này cho người dùng để cài đặt (mở .dmg, kéo app vào Applications)."
echo ""
echo "⚠️  Vì app KHÔNG được ký bằng Apple Developer ID (notarization), lần đầu mở"
echo "   macOS sẽ cảnh báo 'không xác định được nhà phát triển'. Người dùng cần:"
echo "   System Settings > Privacy & Security > cuộn xuống > bấm 'Open Anyway'."
