import os
import sys
from pathlib import Path

# PyInstaller's matplotlib hook points MPLCONFIGDIR at a fresh temp dir each run -> font cache rebuilt every launch (~10 s).
os.environ["MPLCONFIGDIR"] = str(Path.home() / ".nota" / "mpl")
os.environ["MPLBACKEND"] = "Agg"

if sys.argv[1:2] == ["run"]:   # `nota-server run file.nota …` = `nota run` (ROADMAP 6.6: re-run without the checkout)
    from nota.cli import main as cli

    sys.exit(cli(sys.argv[1:]))

from nota.server import main

main()
