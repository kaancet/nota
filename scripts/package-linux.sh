#!/bin/bash
# Build a self-contained Nota for Linux x64: dist/Nota/ folder + dist/Nota-linux-x64.tar.gz.
# PyInstaller can't cross-compile, so this only works on Linux. The result needs a glibc at least as
# new as the build machine's (CI builds on Ubuntu 24.04). tar.gz, not zip: keeps the executable bits.
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
PY=.venv/bin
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
dotnet publish frontend -c Release -r linux-x64 --self-contained -o build/frontend -v quiet

echo "==> 3/4 assemble $OUT  (Nota, backend/, examples/ side by side: Backend.cs looks next to the exe)"
rm -rf "$OUT"
cp -R build/frontend "$OUT"
cp -R build/backend/nota-server "$OUT/backend"
cp -R examples "$OUT/examples"

echo "==> 4/4 smoke test: packaged backend runs the packaged examples"
(cd "$OUT" && ../../$PY/python ../../packaging/smoke.py backend/nota-server)

tar -czf dist/Nota-linux-x64.tar.gz -C dist Nota
echo "built $OUT and dist/Nota-linux-x64.tar.gz ($(du -sh dist/Nota-linux-x64.tar.gz | cut -f1))"
