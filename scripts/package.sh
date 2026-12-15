#!/bin/bash
# Build a self-contained Nota.app (macOS Apple Silicon): frozen backend + published frontend + examples.
# Output: dist/Nota.app and dist/Nota-macos-arm64.zip. Run from anywhere inside the repo.
# Unlike make_app.sh (thin dev launcher), this app runs on a Mac with no Python/.NET/repo.
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
PY=.venv/bin
APP=dist/Nota.app
MAC=$APP/Contents/MacOS
RES=$APP/Contents/Resources   # macOS rule: code in MacOS, data in Resources (codesign rejects loose data in MacOS)

mkdir -p build
echo "==> 1/5 freeze backend (PyInstaller)"
$PY/pyinstaller --noconfirm --name nota-server --onedir \
  --paths . --collect-submodules nota \
  --collect-all polars --collect-all pyarrow --collect-all pingouin \
  --collect-all behaviz --collect-all fastexcel \
  --collect-all xarray --collect-all h5netcdf --collect-all h5py \
  --specpath build --workpath build/pyi --distpath build/backend \
  packaging/server_entry.py >build/pyinstaller.log 2>&1 || { tail -20 build/pyinstaller.log; exit 1; }

echo "==> 2/5 publish frontend (dotnet)"
dotnet publish frontend -c Release -r osx-arm64 --self-contained -o build/frontend -v quiet

echo "==> 3/5 assemble $APP"
rm -rf "$APP"
mkdir -p "$MAC" "$APP/Contents/Resources"
cp -R build/frontend/. "$MAC/"
cp -R build/backend/nota-server "$RES/backend"
mkdir "$RES/examples"
rsync -a --exclude '*.parquet' examples/ "$RES/examples/"

# icon: logo.png -> Nota.icns (same recipe as make_app.sh)
ICONSET="$(mktemp -d)/Nota.iconset"
mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
  sips -z $s $s "frontend/Assets/logo-mac.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  sips -z $((s*2)) $((s*2)) "frontend/Assets/logo-mac.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/Nota.icns"

cat > "$APP/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>            <string>Nota</string>
  <key>CFBundleDisplayName</key>     <string>Nota</string>
  <key>CFBundleExecutable</key>      <string>Nota</string>
  <key>CFBundleIconFile</key>        <string>Nota.icns</string>
  <key>CFBundleIdentifier</key>      <string>com.kaan.nota</string>
  <key>CFBundlePackageType</key>     <string>APPL</string>
  <key>CFBundleShortVersionString</key> <string>0.1.0</string>
  <key>LSMinimumSystemVersion</key>  <string>14.0</string>
  <key>NSHighResolutionCapable</key> <true/>
</dict>
</plist>
PLIST

echo "==> 4/5 ad-hoc sign (arm64 refuses unsigned code; this is not a Developer ID signature)"
codesign --force --deep --sign - "$APP"
codesign --verify --deep "$APP"

echo "==> 5/5 smoke test: packaged backend runs the packaged examples"
(cd "$RES" && "$OLDPWD/$PY/python" "$OLDPWD/packaging/smoke.py" backend/nota-server)

rm -f dist/Nota-macos-arm64.zip
ditto -c -k --keepParent "$APP" dist/Nota-macos-arm64.zip   # ditto keeps the attributes a plain zip loses
echo "built $APP ($(du -sh "$APP" | cut -f1)) and dist/Nota-macos-arm64.zip ($(du -sh dist/Nota-macos-arm64.zip | cut -f1))"
