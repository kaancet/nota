#!/bin/bash
# Build a self-contained Nota for Windows x64: dist/Nota/ folder + dist/Nota-windows-x64.zip.
# Run in Git Bash (the GitHub Windows runner's default bash). PyInstaller can't cross-compile,
# so this only works on Windows. Same recipe as package.sh, minus the macOS app-bundle parts.
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
PY=.venv/Scripts
OUT=dist/Nota

mkdir -p build dist
echo "==> 1/4 freeze backend (PyInstaller)"
$PY/pyinstaller --noconfirm --name nota-server --onedir \
  --paths . --collect-submodules nota \
  --collect-all polars --collect-all pyarrow --collect-all pingouin \
  --collect-all behaviz --collect-all fastexcel \
  --collect-all xarray --collect-all h5netcdf --collect-all h5py \
  --specpath build --workpath build/pyi --distpath build/backend \
  packaging/server_entry.py >build/pyinstaller.log 2>&1 || { tail -20 build/pyinstaller.log; exit 1; }

echo "==> 2/4 publish frontend (dotnet)"
dotnet publish frontend -c Release -r win-x64 --self-contained -o build/frontend -v quiet

echo "==> 3/4 assemble $OUT  (Nota.exe, backend/, examples/ side by side: Backend.cs looks next to the exe)"
rm -rf "$OUT"
cp -R build/frontend "$OUT"
cp -R build/backend/nota-server "$OUT/backend"
cp -R examples "$OUT/examples"

echo "==> 4/4 smoke test: packaged backend runs the packaged examples"
(cd "$OUT" && ../../$PY/python ../../packaging/smoke.py backend/nota-server.exe)

rm -f dist/Nota-windows-x64.zip
(cd dist && 7z a -tzip -bso0 Nota-windows-x64.zip Nota)
echo "built $OUT and dist/Nota-windows-x64.zip ($(du -sh dist/Nota-windows-x64.zip | cut -f1))"
