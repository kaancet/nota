"""App settings the backend needs: `~/.nota/settings.json`, written by the frontend Settings window.

`NOTA_SETTINGS` overrides the path (tests point it at a temp file). Read on every call, so a change in the
app applies at the next run without restarting the backend. Missing file, bad JSON or a wrong type -> default.
"""

from __future__ import annotations

import json
import os
from pathlib import Path


def _read() -> dict:
    path = os.environ.get("NOTA_SETTINGS") or Path.home() / ".nota" / "settings.json"
    try:
        s = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return s if isinstance(s, dict) else {}


def setting_int(key: str, default: int, lo: int, hi: int) -> int:
    v = _read().get(key)
    return min(max(v, lo), hi) if isinstance(v, int) and not isinstance(v, bool) else default


def setting_bool(key: str, default: bool) -> bool:
    v = _read().get(key)
    return v if isinstance(v, bool) else default
