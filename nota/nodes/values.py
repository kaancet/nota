"""Value nodes -- one constant each, wired into params of other nodes (one place to change a threshold
used by several nodes). One node per type, as in Blender: no guessing whether "5" is a whole number.

No `from __future__ import annotations` here: the return annotation must stay a real type so the
output port is `scalar`.
"""

from nota.core.registry import node


@node("value.float", "Basics")
def number(value: float = 0.0) -> float:
    """A number, to wire into a param of other nodes (e.g. one threshold for two filters)."""
    return value


@node("value.int", "Basics")
def integer(value: int = 0) -> int:
    """A whole number, to wire into a param of other nodes (e.g. a row count)."""
    return value


@node("value.text", "Basics")
def text(value: str = "") -> str:
    """A piece of text, to wire into a param of other nodes (e.g. a column name or a dropdown choice)."""
    return value


@node("value.bool", "Basics")
def boolean(value: bool = False) -> bool:
    """True or false, to wire into a checkbox param of other nodes."""
    return value
