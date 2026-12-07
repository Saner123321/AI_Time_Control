"""Reward records over the existing AICT paired folder and device roles."""
import base64
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
from uuid import UUID
import zlib

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

from ledger import Refusal, day_start, now_ms
from windows_bridge import atomic_write


POLICY_CONTEXT = b"AICT device sync v1"
REWARD_CONTEXT = b"AICT reward sync v1"
DEVICE_ID = re.compile(r"[0-9a-f]{32}")
MAX_COMPRESSED = 8 * 1024 * 1024
MAX_EXPANDED = 32 * 1024 * 1024
REFRESH_EVERY = 12
PUBLISH_HEARTBEAT = 120_000


@dataclass(frozen=True)
class Pairing:
    folder: Path
    key: bytes
    primary: bool

    @property
    def prefix(self):
        return "aict-" + hashlib.sha256(self.key).hexdigest()[:24] + "-"

    @property
    def mode(self):
        return "primary" if self.primary else "secondary"


def read_pairing(path):
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    folder = Path(data["folder"])
    key = base64.b64decode(data["pairingKey"].strip(), validate=True)
    primary = data["publishRules"]
    if not folder.is_absolute() or len(key) != 32 or type(primary) is not bool:
        raise ValueError("现有专注计划配对设置无效")
    return Pairing(folder, key, primary)


def pack_bytes(plain, key, context):
    nonce = os.urandom(12)
    data = AESGCM(key).encrypt(nonce, plain, context)
    return nonce + data[-16:] + data[:-16]


def read_bytes(path, key, context, maximum):
    with path.open("rb") as handle:
        data = handle.read(maximum + 29)
    if not 28 < len(data) <= maximum + 28:
        raise ValueError("同步记录大小无效")
    return AESGCM(key).decrypt(data[:12], data[28:] + data[12:28], context)


def reward_path(pairing, device):
    return pairing.folder / f"{pairing.prefix}reward-{device}.bin"


def known_peers(pairing, own_id):
    peers = {}
    for path in pairing.folder.glob(pairing.prefix + "*.bin"):
        device = path.stem[len(pairing.prefix):]
        if device == own_id or not DEVICE_ID.fullmatch(device):
            continue
        data = json.loads(read_bytes(path, pairing.key, POLICY_CONTEXT, 240 * 1024))
        if UUID(data["deviceId"]).hex != device or "websiteRules" not in data:
            raise ValueError("现有同步设备记录与文件名不一致")
        peers[device] = data["websiteRules"] is not None
    if len(peers) > 8:
        raise ValueError("同步设备数超限")
    return peers


def read_rewards(path, pairing, device, expected_primary):
    encoded = read_bytes(path, pairing.key, REWARD_CONTEXT, MAX_COMPRESSED)
    decompressor = zlib.decompressobj()
    plain = decompressor.decompress(encoded, MAX_EXPANDED + 1)
    if len(plain) > MAX_EXPANDED or not decompressor.eof or decompressor.unused_data:
        raise ValueError("同步奖励数据超出上限或损坏")
    frame = json.loads(plain)
    if frame.get("version") != 1 or frame.get("device") != device or frame.get("primary") is not expected_primary:
        raise ValueError("奖励同步记录与现有设备角色不一致")
    if type(frame.get("at")) is not int or not 0 < frame["at"] <= now_ms() + 120_000:
        raise ValueError("奖励同步记录的时间无效")
    if not isinstance(frame.get("data"), dict):
        raise ValueError("奖励同步记录缺少数据")
    return frame


def check_account(data):
    scalars = ("balance", "earned_today", "cap", "focus_seconds", "day")
    if not all(type(data.get(key)) is int and data[key] >= 0 for key in scalars):
        raise ValueError("主设备奖励余额无效")
    collections = ("sources", "tasks", "active", "audit", "expiries")
    if not all(isinstance(data.get(key), list) for key in collections):
        raise ValueError("主设备奖励流水无效")
    if any(type(expires) is not int or type(minutes) is not int or expires <= 0 or minutes < 0
           for expires, minutes in data["expiries"]):
        raise ValueError("主设备奖励有效期无效")


class DeviceRewards:
    def __init__(self, ledger, data_root, settings_path, device_id):
        self.ledger, self.root, self.settings_path = ledger, data_root, settings_path
        self.device_id = UUID(device_id).hex
        self.pairing = None
        self.mode = "standalone"
        self.cached = None
        self.previous = None
        self.published = 0
        self.received = {}
        self.conflict = False
        self.status = "沿用本机账本"
        self.read_settings()

    def read_settings(self):
        try:
            configuration = read_pairing(self.settings_path)
        except FileNotFoundError:
            self.pairing = None
            if self.mode != "standalone":
                self.mode = "unavailable"
                self.status = "现有配对设置暂不可读"
            return
        except (OSError, ValueError, TypeError, KeyError):
            self.pairing = None
            self.mode = "unavailable"
            self.status = "请检查专注计划现有配对设置"
            return
        if configuration != self.pairing:
            self.pairing = configuration
            self.previous = None
            self.received.clear()
            self.conflict = False
            self.cached = self.read_cache(configuration) if not configuration.primary else None
        self.mode = "unavailable" if self.conflict else configuration.mode

    @property
    def authoritative(self):
        return self.mode in {"standalone", "primary"}

    def require_authority(self):
        if not self.authoritative:
            raise Refusal("配对后由主设备管理余额，请在主设备兑换或核验任务")

    def shared_account(self):
        cached = self.cached
        if cached is None:
            return None
        now = now_ms()
        state = cached["data"].copy()
        state["balance"] = sum(minutes for expires, minutes in state["expiries"] if expires > now)
        state["active"] = [receipt for receipt in state["active"] if receipt["until"] > now]
        if state["day"] != day_start(now):
            state.update(earned_today=0, focus_seconds=0, sources=[])
        return state

    def cache_path(self, pairing):
        return self.root / f"{pairing.prefix}reward-cache.json"

    def read_cache(self, pairing):
        try:
            data = json.loads(self.cache_path(pairing).read_bytes())
            if DEVICE_ID.fullmatch(data["device"]) and type(data["at"]) is int:
                check_account(data["data"])
                return data
        except (OSError, ValueError, TypeError, KeyError):
            pass
        return None

    def publish(self, pairing, data):
        path = reward_path(pairing, self.device_id)
        # Heartbeats distinguish stale cloud files without rewriting them on every poll.
        encoded = json.dumps(data, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode()
        fingerprint = hashlib.sha256(encoded).digest()
        now = max(now_ms(), self.published + 1)
        if self.previous == fingerprint and now - self.published < PUBLISH_HEARTBEAT and path.is_file():
            return
        frame = {"version": 1, "device": self.device_id, "primary": pairing.primary, "at": now, "data": data}
        plain = json.dumps(frame, ensure_ascii=False, separators=(",", ":")).encode()
        encoded = zlib.compress(plain)
        if len(plain) > MAX_EXPANDED or len(encoded) > MAX_COMPRESSED:
            raise ValueError("近七日奖励同步数据超出上限")
        atomic_write(path, pack_bytes(encoded, pairing.key, REWARD_CONTEXT))
        self.previous, self.published = fingerprint, now

    def read_peer(self, pairing, device, primary):
        path = reward_path(pairing, device)
        if not path.is_file():
            return None
        return read_rewards(path, pairing, device, primary)

    def collect_peer(self, pairing, device):
        frame = self.read_peer(pairing, device, False)
        if frame is None:
            return None
        data = frame["data"]
        if data.get("spent_before_pairing") is not False:
            raise ValueError("平板有独立兑换记录，需要核对旧账后并入奖励账户")
        if frame["at"] > self.received.get(device, 0):
            self.ledger.ingest_synced(data["events"])
            self.received[device] = frame["at"]
        ack = data.get("ack")
        return ack["at"] if isinstance(ack, dict) and ack.get("device") == self.device_id and type(ack.get("at")) is int else 0

    def accept_primary(self, pairing, device):
        frame = self.read_peer(pairing, device, True)
        if frame is None:
            return False
        if self.cached and self.cached["device"] != device:
            raise ValueError("奖励主设备已变化，请核对原有配对")
        if not self.cached or frame["at"] > self.cached["at"]:
            check_account(frame["data"])
            atomic_write(self.cache_path(pairing), json.dumps(frame, ensure_ascii=False).encode())
            self.cached = frame
        return now_ms() - self.cached["at"] <= 2 * PUBLISH_HEARTBEAT

    def cycle(self):
        self.read_settings()
        pairing = self.pairing
        if pairing is None:
            return
        peers = known_peers(pairing, self.device_id)
        primaries = [device for device, is_primary in peers.items() if is_primary]
        if pairing.primary:
            self.conflict = bool(primaries)
            if primaries:
                self.mode = "unavailable"
                raise ValueError("两台设备均设为主端，奖励扣款暂停")
            self.mode = "primary"
            acknowledgements = [self.collect_peer(pairing, device) for device in peers]
            self.publish(pairing, self.ledger.snapshot())
            seen = [ack for ack in acknowledgements if ack is not None]
            self.status = ("平板已确认收到这次余额" if any(ack >= self.published for ack in seen)
                           else "已合并平板记录，等待平板确认余额" if seen else "本机奖励已发布，等待平板接收")
        else:
            ready = len(primaries) == 1 and self.accept_primary(pairing, primaries[0])
            events, spent = self.ledger.export_evidence()
            ack = {key: self.cached[key] for key in ("device", "at")} if self.cached else None
            self.publish(pairing, {"events": events, "spent_before_pairing": spent, "ack": ack})
            self.status = "已同步主设备余额" if ready else "等候主设备，平板记录保存在本机"

    def run(self, stop):
        while not stop.is_set():
            try:
                self.cycle()
            except InvalidTag:
                self.status = "无法验证奖励同步文件，请核对原有配对密钥"
            except (OSError, ValueError, TypeError, KeyError, sqlite3.Error, zlib.error) as error:
                self.status = "同步暂未完成。" + str(error)
            stop.wait(REFRESH_EVERY)
