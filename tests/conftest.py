"""pytest wiring: register the `covers` marker and collect which builtin kinds
each test claims to cover (read by the coverage guard)."""

import os
import tempfile

import pytest


@pytest.fixture(autouse=True)
def _clear_kept_arrays():
    """The server keeps the last run's arrays for array_view; no test sees another's."""
    from nota import server

    server._ARRAYS.clear()


def pytest_configure(config):
    config.addinivalue_line("markers", "covers(kind): behavioral test for a builtin node kind")
    # Hermetic: tests never read ~/.nota/nodes, ~/.nota/figure_presets or ~/.nota/settings.json
    os.environ.setdefault("NOTA_USER_NODES", tempfile.mkdtemp(prefix="nota_test_"))
    os.environ.setdefault("NOTA_FIGURE_PRESETS", tempfile.mkdtemp(prefix="nota_presets_"))
    os.environ.setdefault("NOTA_SETTINGS", os.path.join(tempfile.mkdtemp(prefix="nota_settings_"), "settings.json"))


def pytest_collection_modifyitems(config, items):
    covered = set()
    for item in items:
        for mark in item.iter_markers("covers"):
            covered |= set(mark.args)
    config._covered_kinds = covered
