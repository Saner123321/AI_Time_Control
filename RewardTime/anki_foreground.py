"""Count observed Anki foreground intervals while keeping the deck-list grace bounded."""
from dataclasses import dataclass
import json
from pathlib import Path
import sqlite3
import sys
import time

from ledger import Event, MINUTE, now_ms
from windows_bridge import atomic_write


HOME_GRACE = 2 * MINUTE
WRITE_INTERVAL = 10_000
SOURCE = "anki_foreground"
ADDON_FILE = "anki_activity_addon.py"
ADDON_MARKER = b'"""AICT RewardTime Anki window-state bridge."""'


@dataclass(frozen=True)
class Sample:
    at: int
    tick: int
    window: tuple[int, int] | None
    mode: str


class ForegroundMeter:
    def __init__(self):
        self.previous = None
        self.window = None
        self.home_ms = 0
        self.intervals = []

    def observe(self, sample):
        previous = self.previous
        self.previous = sample
        if sample.window is not None and (sample.window != self.window or sample.mode == "study"):
            self.window = sample.window
            self.home_ms = 0
        if (previous is None or sample.mode not in {"study", "home"} or sample.mode != previous.mode
                or sample.window != previous.window):
            return
        elapsed = sample.at - previous.at
        monotonic = sample.tick - previous.tick
        if not (0 < elapsed <= 2500 and 0 < monotonic <= 2500 and abs(elapsed - monotonic) <= 300):
            return
        if sample.mode == "home":
            elapsed = min(elapsed, HOME_GRACE - self.home_ms)
            self.home_ms += elapsed
        if elapsed <= 0:
            return
        stop = previous.at + elapsed
        if self.intervals and self.intervals[-1][1] == previous.at:
            self.intervals[-1] = self.intervals[-1][0], stop
        else:
            self.intervals.append((previous.at, stop))

    @property
    def home_paused(self):
        return self.home_ms >= HOME_GRACE

    def flush(self, ingest):
        if self.intervals:
            ingest(Event(SOURCE, f"{start}:{end}", "focus", end, end - start)
                   for start, end in self.intervals)
            self.intervals.clear()


def install_anki_addon(anki_root):
    base = Path(sys.executable).parent if getattr(sys, "frozen", False) else Path(__file__).parent
    template = (base / ADDON_FILE).read_bytes()
    directory = anki_root / "addons21" / "aict_reward_foreground"
    directory.mkdir(parents=True, exist_ok=True)
    target = directory / "__init__.py"
    if target.exists():
        current = target.read_bytes()
        if current == template:
            return
        if not current.startswith(ADDON_MARKER):
            raise OSError("Anki 前台计时组件目录已被其他内容占用")
    atomic_write(target, template)


def observe_windows(state_path):
    import win32gui
    import win32process
    import win32service
    from pywintypes import error as WindowsError

    try:
        state = json.loads(state_path.read_bytes())
        pid, main = state["pid"], state["main"]
        if type(pid) is not int or type(main) is not int or min(pid, main) <= 0 or type(state["home"]) is not bool:
            return None, "waiting"
        if not win32gui.IsWindow(main) or win32process.GetWindowThreadProcessId(main)[1] != pid:
            return None, "waiting"
    except (OSError, ValueError, TypeError, KeyError, WindowsError):
        return None, "waiting"

    window = (pid, main)
    try:
        current = win32gui.GetForegroundWindow()
        if not current or win32process.GetWindowThreadProcessId(current)[1] != pid:
            return window, "background"
        # The foreground window belongs to another input desktop while Windows is locked.
        desktop = win32service.OpenInputDesktop(0, False, 1)
        try:
            if win32service.GetUserObjectInformation(desktop, 2) != "Default":
                return window, "background"
        finally:
            desktop.CloseDesktop()
    except WindowsError:
        return window, "background"
    return window, "home" if current == main and state["home"] else "study"


def collect_foreground(host, anki_root, state_path):
    meter = ForegroundMeter()
    last_write = 0
    setup_needed = True
    messages = {"background": "Anki 未在前台", "waiting": "正在等待 Anki 加载计时组件",
                "study": "正在统计前台时间（复习、浏览或编辑）", "home": "正在统计牌组首页的短暂停留"}
    while not host.stop.is_set():
        try:
            if setup_needed and anki_root.is_dir():
                install_anki_addon(anki_root)
                setup_needed = False
            window, mode = observe_windows(state_path)
            current = Sample(now_ms(), time.monotonic_ns() // 1_000_000, window, mode)
            meter.observe(current)
            paused = mode == "home" and meter.home_paused
            if current.tick - last_write >= WRITE_INTERVAL or mode not in {"study", "home"} or paused:
                meter.flush(host.ingest)
                last_write = current.tick
            host.sync["Anki 前台"] = "牌组首页已暂停计时，进入牌组或编辑窗口后恢复" if paused else messages[mode]
        except (ImportError, OSError, sqlite3.Error) as error:
            host.sync["Anki 前台"] = f"计时暂不可用（{type(error).__name__}）"
        host.stop.wait(1)
    meter.flush(host.ingest)
