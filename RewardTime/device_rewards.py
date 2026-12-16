"""Reward records over the existing AICT paired folder and device roles."""
import base64
from dataclasses import dataclass
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import sqlite3
from threading import Lock
from uuid import UUID
import zlib

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

from ledger import DAY, HASHED_ID, MAX_WINDOWS_GRANT, MINUTE, Refusal, day_start, now_ms
from windows_bridge import atomic_write


POLICY_CONTEXT = b"AICT device sync v1"
REWARD_CONTEXT = b"AICT reward sync v1"
MOBILE_ACCOUNT_CONTEXT = b"AICT mobile account v1"
MOBILE_REQUEST_CONTEXT = b"AICT mobile request v1"
MOBILE_FIELDS = ("balance", "earned_today", "cap", "focus_seconds", "day", "daily_rule", "regular_today", "expiries", "audit")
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

    @property
    def mobile_key(self):
        return hmac.digest(self.key, b"AICT mobile pairing v1", "sha256")


def read_pairing(path):
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(data, dict) or not isinstance(data.get("folder"), str) or not isinstance(data.get("pairingKey"), str):
        raise ValueError("现有专注计划配对设置无效")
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


def check_order(order, now):
    if not isinstance(order, dict):
        raise ValueError("兑换请求格式无效")
    for key, pattern in {"id": DEVICE_ID, "primary": DEVICE_ID, "group": DEVICE_ID, "period": HASHED_ID}.items():
        if not isinstance(order.get(key), str) or not pattern.fullmatch(order[key]):
            raise ValueError("兑换请求标识无效")
    accepted = order.get("accepted")
    if accepted is not None and (not isinstance(accepted, str) or not DEVICE_ID.fullmatch(accepted)):
        raise ValueError("上一笔兑换的编号无效")
    for key, lower, upper in (("minutes", 1, MAX_WINDOWS_GRANT), ("used", 0, 32 * DAY * 10_000), ("ends", 1, now + 26 * 60 * MINUTE)):
        if type(order.get(key)) is not int or not lower <= order[key] <= upper:
            raise ValueError("兑换请求的时段或分钟数无效")
    if "accepted" not in order:
        raise ValueError("兑换请求缺少已应用的兑换编号")


class DeviceRewards:
    def __init__(self, ledger, data_root, settings_path, device_id, bridge=None):
        self.ledger, self.root, self.settings_path = ledger, data_root, settings_path
        self.device_id = UUID(device_id).hex
        self.bridge = bridge
        self.request_lock = Lock()
        self.pairing = None
        self.mode = "standalone"
        self.last_configured_mode = None
        self.cached = None
        self.previous = None
        self.published = 0
        self.mobile_publication = None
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
            self.mobile_publication = None
            self.received.clear()
            self.conflict = False
            self.cached = self.read_cache(configuration) if not configuration.primary else None
        self.last_configured_mode = configuration.mode
        self.mode = "unavailable" if self.conflict else configuration.mode

    @property
    def authoritative(self):
        return self.mode in {"standalone", "primary"}

    @property
    def display_local_account(self):
        return self.authoritative or (self.mode == "unavailable"
            and self.last_configured_mode == "primary" and not self.conflict)

    def require_authority(self):
        self.read_settings()
        if self.mode == "primary" and any(known_peers(self.pairing, self.device_id).values()):
            self.conflict = True
            self.mode = "unavailable"
        if not self.authoritative:
            raise Refusal("当前设备不是可用的主设备，请检查配对或在主设备核验任务")

    def can_request(self):
        return self.mode == "secondary" and self.bridge is not None and self.cached is not None and self.cached["data"].get("windows_redeem") is True

    def mobile_pairing_code(self):
        self.require_authority()
        if self.mode != "primary":
            raise Refusal("请先在主电脑开启 OneDrive 跨设备同步")
        for name in ("OneDriveConsumer", "OneDriveCommercial", "OneDrive"):
            root = os.environ.get(name)
            if root and self.pairing.folder.is_relative_to(Path(root)):
                folder = self.pairing.folder.relative_to(root).parts
                data = {"version": 1, "folder": folder, "primary": self.device_id,
                        "prefix": self.pairing.prefix, "key": base64.b64encode(self.pairing.mobile_key).decode()}
                return base64.urlsafe_b64encode(json.dumps(data).encode()).decode().rstrip("=")
        raise Refusal("当前跨设备同步目录不在 Windows 的 OneDrive 文件夹内")

    def collect_mobile(self, pairing):
        results = {}
        prefix = f"{pairing.prefix}mobile-request-"
        for path in pairing.folder.glob(prefix + "*.bin"):
            device = path.stem[len(prefix):]
            if not DEVICE_ID.fullmatch(device):
                continue
            try:
                order = json.loads(read_bytes(path, pairing.mobile_key, MOBILE_REQUEST_CONTEXT, 2048))
                if (order.get("version") != 1 or order.get("device") != device or order.get("primary") != self.device_id
                        or not DEVICE_ID.fullmatch(order.get("id", "")) or type(order.get("created")) is not int
                        or not isinstance(order.get("used"), str)
                        or (order["used"] and not DEVICE_ID.fullmatch(order["used"]))):
                    continue
            except (OSError, InvalidTag, ValueError, TypeError, AttributeError):
                continue
            results[device] = self.ledger.settle_mobile_request(device, order)
            if len(results) >= 16:
                break
        return results

    def publish_mobile(self, pairing, account, results):
        path = pairing.folder / f"{pairing.prefix}mobile-account-{self.device_id}.bin"
        state = {field: account[field] for field in MOBILE_FIELDS}
        state["audit"] = [{key: row[key] for key in ("kind", "at", "minutes")} for row in account["audit"]]
        data = {"account": state, "results": results}
        fingerprint = hashlib.sha256(json.dumps(data, sort_keys=True).encode()).digest()
        last_at, last_fingerprint = self.mobile_publication or (0, None)
        # Keep the timestamp monotonic across a host restart and a stale OneDrive read.
        if last_at == 0 and path.is_file():
            try:
                last_at = json.loads(read_bytes(path, pairing.mobile_key, MOBILE_ACCOUNT_CONTEXT, 64 * 1024))["at"]
            except (OSError, InvalidTag, ValueError, TypeError, KeyError):
                pass
        now = max(now_ms(), last_at + 1)
        if fingerprint == last_fingerprint and now - last_at < PUBLISH_HEARTBEAT and path.is_file():
            return
        frame = dict(version=1, primary=self.device_id, at=now, **data)
        encoded = json.dumps(frame, separators=(",", ":"), ensure_ascii=False).encode()
        atomic_write(path, pack_bytes(encoded, pairing.mobile_key, MOBILE_ACCOUNT_CONTEXT))
        self.mobile_publication = (now, fingerprint)

    def outbox_path(self, pairing):
        return self.root / f"{pairing.prefix}reward-request.json"

    def outbox(self, pairing=None):
        pairing = pairing or self.pairing
        if pairing is None or pairing.primary:
            return {}
        try:
            return json.loads(self.outbox_path(pairing).read_bytes())
        except FileNotFoundError:
            return {}

    def write_outbox(self, pairing, record):
        atomic_write(self.outbox_path(pairing), json.dumps(record, ensure_ascii=False).encode())

    def request_windows(self, request, minutes):
        self.read_settings()
        if not self.can_request():
            raise Refusal("等候主设备同步支持平板兑换的版本")
        if not isinstance(request, str) or not DEVICE_ID.fullmatch(request):
            raise Refusal("兑换编号无效")
        with self.request_lock:
            pairing = self.pairing
            previous = self.outbox(pairing)
            if previous and previous["order"]["id"] == request and previous["order"]["minutes"] == minutes:
                return {"pending": previous["pending"]}
            if previous.get("pending"):
                raise Refusal("上一笔兑换仍在等待确认")
            group, quota, _ = self.bridge.redemption_quote()
            now = self.ledger.clock()
            order = {"id": request, "primary": self.cached["device"], "group": group,
                     "period": quota.period_key, "used": quota.used_ticks, "accepted": quota.accepted_receipt,
                     "minutes": minutes, "ends": quota.ends}
            check_order(order, now)
            if order["ends"] <= now:
                raise Refusal("当前额度时段已结束，请刷新后再试")
            self.write_outbox(pairing, {"order": order, "pending": True})
            return {"pending": True}

    def apply_windows_result(self, pairing, primary):
        with self.request_lock:
            record = self.outbox(pairing)
            if not record.get("pending") or self.bridge is None:
                return None
            order = record["order"]
            if order["primary"] != primary["device"]:
                return order
            results = primary["data"].get("windows_results", {})
            result = results.get(self.device_id)
            if not result or result.get("id") != order["id"]:
                return order
            if "error" in result:
                message = result["error"]
            else:
                receipt = result["receipt"]
                if (receipt.get("scope") != f'{self.device_id}:{order["group"]}' or receipt.get("period_key") != order["period"]
                        or receipt.get("minutes") != order["minutes"] or receipt.get("until") != order["ends"]
                        or receipt.get("baseline_ticks") != order["used"] or not DEVICE_ID.fullmatch(receipt.get("id", ""))):
                    raise ValueError("主设备返回的兑换凭证与请求不一致")
                if order["ends"] <= self.ledger.clock():
                    message = "主设备已记录兑换，适用的额度时段已结束"
                else:
                    try:
                        if not self.bridge.apply_remote(order, receipt):
                            return order
                        message = "兑换已确认，额度已加到本机"
                    except Refusal as error:
                        message = str(error)
            self.write_outbox(pairing, {"order": order, "pending": False, "message": message})
            return None

    def shared_account(self):
        cached = self.cached
        if cached is None:
            return None
        now = now_ms()
        state = cached["data"].copy()
        state["balance"] = sum(minutes for expires, minutes in state["expiries"] if expires > now)
        state["active"] = [receipt for receipt in state["active"] if receipt["until"] > now]
        if state["day"] != day_start(now):
            state.update(earned_today=None, focus_seconds=None, regular_today=None, bonus_today=None,
                         daily_rule=None, sources=[])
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

    def collect_peer(self, pairing, device, results):
        frame = self.read_peer(pairing, device, False)
        if frame is None:
            return None
        data = frame["data"]
        if data.get("spent_before_pairing") is not False:
            raise ValueError("平板有独立兑换记录，需要核对旧账后并入奖励账户")
        if frame["at"] > self.received.get(device, 0):
            self.ledger.ingest_synced(data["events"])
            self.received[device] = frame["at"]
        if self.bridge is not None and (order := data.get("windows_request")) is not None:
            check_order(order, self.ledger.clock())
            if order["primary"] == self.device_id:
                results[device] = self.ledger.settle_windows_request(device, order)
        ack = data.get("ack")
        return ack["at"] if isinstance(ack, dict) and ack.get("device") == self.device_id and type(ack.get("at")) is int else 0

    def accept_primary(self, pairing, device):
        frame = self.read_peer(pairing, device, True)
        if frame is None:
            return None
        if self.cached and self.cached["device"] != device:
            raise ValueError("奖励主设备已变化，请核对原有配对")
        if not self.cached or frame["at"] > self.cached["at"]:
            check_account(frame["data"])
            atomic_write(self.cache_path(pairing), json.dumps(frame, ensure_ascii=False).encode())
            self.cached = frame
        return frame if now_ms() - frame["at"] <= 2 * PUBLISH_HEARTBEAT else None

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
            results = {}
            acknowledgements = [self.collect_peer(pairing, device, results) for device in peers]
            mobile_results = self.collect_mobile(pairing)
            account = self.ledger.snapshot()
            account["study_viewing_sync"] = True
            if self.bridge is not None:
                account.update(windows_redeem=True, windows_results=results)
            self.publish(pairing, account)
            self.publish_mobile(pairing, account, mobile_results)
            seen = [ack for ack in acknowledgements if ack is not None]
            self.status = ("平板已确认收到这次余额" if any(ack >= self.published for ack in seen)
                           else "已合并平板记录，等待平板确认余额" if seen else "本机奖励已发布，等待平板接收")
        else:
            primary = self.accept_primary(pairing, primaries[0]) if len(primaries) == 1 else None
            supports_study = self.cached and self.cached["data"].get("study_viewing_sync") is True
            events, spent = self.ledger.export_evidence(study_viewing=bool(supports_study))
            ack = {key: self.cached[key] for key in ("device", "at")} if self.cached else None
            frame = {"events": events, "spent_before_pairing": spent, "ack": ack}
            record = self.outbox(pairing)
            if record.get("pending"):
                order = self.apply_windows_result(pairing, primary) if primary else record["order"]
                if order is not None:
                    frame["windows_request"] = order
            self.publish(pairing, frame)
            self.status = "已同步主设备余额" if primary else "等候主设备，平板记录保存在本机"

    def run(self, stop):
        while not stop.is_set():
            try:
                self.cycle()
            except InvalidTag:
                self.status = "无法验证奖励同步文件，请核对原有配对密钥"
            except (OSError, ValueError, TypeError, KeyError, sqlite3.Error, zlib.error) as error:
                self.status = "同步暂未完成。" + str(error)
            stop.wait(REFRESH_EVERY)
