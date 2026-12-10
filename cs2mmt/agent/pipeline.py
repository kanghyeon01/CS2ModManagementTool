"""Moved: the Windows job pipeline is now the C# worker in winagent/worker.

This module stays only so that an older agent, which imports it while checking a tool update,
can still finish that update and hand over to the new programs (see runner.py).
"""

__all__ = []
