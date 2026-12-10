"""Moved: the Linux boot switch is now the C program in linuxswitch/ (bin/cs2mmt-linux-switch).

``python -m cs2mmt agent linux-switch`` (what an older systemd unit runs) hands over to it, and
this module stays importable so an older tool version can still check and finish an update.
"""

from pathlib import Path

__all__ = ["binary_path"]


def binary_path() -> Path:
    return Path(__file__).resolve().parents[2] / "linuxswitch" / "bin" / "cs2mmt-linux-switch"
