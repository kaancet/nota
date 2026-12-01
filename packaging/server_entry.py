import os
from pathlib import Path

# PyInstaller's matplotlib hook points MPLCONFIGDIR at a fresh temp dir each run -> font cache rebuilt every launch (~10 s).
os.environ["MPLCONFIGDIR"] = str(Path.home() / ".nota" / "mpl")

from nota.server import main

main()
