"""AICT RewardTime Anki window-state bridge."""
import json
import os
from pathlib import Path

import aqt
from aqt import gui_hooks


def publish(*_):
    window = aqt.mw
    if window is None or window.col is None:
        return
    target = Path(os.environ["LOCALAPPDATA"]) / "RewardTime" / "anki-window-state.json"
    temporary = target.with_name(f"anki-window-{os.getpid()}.tmp")
    state = {"pid": os.getpid(), "main": int(window.winId()), "home": window.state == "deckBrowser"}
    try:
        target.parent.mkdir(parents=True, exist_ok=True)
        temporary.write_text(json.dumps(state), encoding="utf-8")
        temporary.replace(target)
    except OSError:
        # The optional reward collector must never interrupt Anki navigation.
        pass


def clear(*_):
    try:
        target = Path(os.environ["LOCALAPPDATA"]) / "RewardTime" / "anki-window-state.json"
        if json.loads(target.read_text(encoding="utf-8")).get("pid") == os.getpid():
            target.unlink(missing_ok=True)
    except (OSError, ValueError):
        pass


if os.name == "nt" and "LOCALAPPDATA" in os.environ:
    gui_hooks.profile_did_open.append(publish)
    gui_hooks.state_did_change.append(publish)
    gui_hooks.profile_will_close.append(clear)
