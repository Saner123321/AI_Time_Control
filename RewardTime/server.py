"""Rewards worker for the native desktop and optional Curbox HTTPS connection."""
import argparse
from contextlib import closing
from datetime import datetime, timedelta, timezone
import hmac
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import os
from pathlib import Path
import secrets
import ssl
import sys
import threading
import time
import uuid

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID

from adapters import aict_events, anki_card_events, current_anki_events, latest_anki_profile, macro_events, todoist_events
from adapters import study_viewing_events
from anki_foreground import collect_foreground
from device_rewards import DeviceRewards
from ledger import Ledger, Refusal
from windows_bridge import WindowsBridge, atomic_write, pipe_call


ANDROID_PORT = 18443


def paired_endpoint(root, address, port):
    cert, key, token = (root / name for name in ("tls-cert.pem", "tls-key.pem", "android-token"))
    if not cert.exists():
        signing_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "RewardTime local host")])
        now = datetime.now(timezone.utc)
        certificate = (x509.CertificateBuilder().subject_name(subject).issuer_name(subject)
                       .public_key(signing_key.public_key()).serial_number(x509.random_serial_number())
                       .not_valid_before(now - timedelta(minutes=5)).not_valid_after(now + timedelta(days=730))
                       .sign(signing_key, hashes.SHA256()))
        atomic_write(key, signing_key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                                   serialization.NoEncryption()))
        atomic_write(cert, certificate.public_bytes(serialization.Encoding.PEM))
    if not token.exists():
        atomic_write(token, secrets.token_hex(32).encode("ascii"))
    fingerprint = x509.load_pem_x509_certificate(cert.read_bytes()).fingerprint(hashes.SHA256()).hex()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(cert, key)
    return context, f"https://{address}:{port}", token.read_text(), fingerprint


class Host:
    def __init__(self, ledger, bridge=None, device_rewards=None):
        self.ledger, self.bridge = ledger, bridge
        self.device_rewards = device_rewards
        self.sync = {}
        self.stop = threading.Event()
        self.publish_lock = threading.Lock()

    def ingest(self, events):
        return self.ledger.ingest(events, award=not self.device_rewards or self.device_rewards.authoritative)

    def require_authority(self):
        if self.device_rewards:
            self.device_rewards.require_authority()

    def study_viewing(self):
        device = self.bridge.run_id
        response = pipe_call(device, "GetStudyViewing", studyViewingSince=self.ledger.study_viewing_cursor(device))
        if not response.get("ok"):
            raise OSError("专注计划未提供浏览器学习时段")
        return study_viewing_events(response["studyViewing"], device)

    def pump(self, anki, anki_root, auto_anki, token, macro, macro_pattern, interval=60):
        last_todoist = None
        while not self.stop.is_set():
            sources = {}
            profile = latest_anki_profile(anki_root) if auto_anki and anki_root else anki
            if profile:
                sources["Anki"] = lambda: current_anki_events(profile, anki_root)
                sources["Anki 制卡"] = lambda: anki_card_events(profile, anki_root)
            elif auto_anki:
                self.sync["Anki"] = "尚未找到可读取的配置"
            if macro:
                sources["MacroDroid"] = lambda: macro_events(macro.read_text(encoding="utf-8-sig").splitlines(), macro_pattern)
            if self.bridge:
                sources["专注计划"] = lambda: aict_events(pipe_call(self.bridge.run_id, "GetActivities")["activities"])
                sources["学习视频与资料"] = self.study_viewing
            now = time.monotonic()
            if token and (last_todoist is None or now - last_todoist >= 300):
                sources["Todoist"] = lambda: todoist_events(token)
                last_todoist = now
            for name, fetch in sources.items():
                try:
                    result = self.ingest(list(fetch()))
                    self.sync[name] = f'已同步（新增 {result["inserted"]} 条）'
                except Exception as error:
                    self.sync[name] = f"同步失败（{type(error).__name__}）"
            if self.bridge and (not self.device_rewards or self.device_rewards.authoritative):
                try:
                    with self.publish_lock:
                        self.bridge.recover(self.ledger)
                except (OSError, ValueError):
                    self.sync["Windows 兑换"] = "待确认，下一次同步重试"
            self.stop.wait(interval)

    def account(self):
        device = self.device_rewards
        authoritative = not device or device.authoritative
        if device and not device.display_local_account:
            snapshot = device.shared_account()
            if snapshot is None:
                snapshot = {"balance": None, "earned_today": None, "focus_seconds": None, "daily_rule": None,
                            "bonus_today": None, "regular_today": None, "trends": [], "tasks": [], "active": [], "audit": []}
        else:
            snapshot = self.ledger.snapshot(adapt=authoritative)
        state = self.bridge.status() if self.bridge else {}
        snapshot["sync"] = self.sync.copy()
        mode = device.mode if device else "standalone"
        if device and mode != "standalone":
            snapshot["sync"]["奖励同步"] = device.status
        quota = state.get("quota") or {}
        group = uuid.UUID(state["groupId"]).hex if quota else None
        pending = self.ledger.active_windows_quota(quota["periodKey"], group) if quota and authoritative else None
        remote = device.outbox() if mode == "secondary" else {}
        remote_ready = mode == "secondary" and device.can_request()
        snapshot["windows"] = {"supported": bool(state.get("supported")), "group_id": state.get("groupId"), "mode": mode,
                               "eligible": bool(quota.get("canRedeem")) and (authoritative or remote_ready),
                               "pending": bool(remote.get("pending") or (pending and pending["id"] != quota.get("receiptId"))),
                               "remote_ready": remote_ready, "remote_message": remote.get("message"),
                               "reward_remaining_ticks": quota.get("remainingTicks", 0) if quota.get("receiptId") else 0,
                               "ends": quota.get("ends")}
        return snapshot

    def desktop(self, command, data):
        if command == "account":
            return self.account()
        if command == "mobile.pair" and self.device_rewards:
            return {"code": self.device_rewards.mobile_pairing_code()}
        if command == "windows.prepare" and self.bridge:
            device = self.device_rewards
            if device:
                device.read_settings()
                if device.mode == "unavailable" or device.outbox().get("pending"):
                    raise Refusal("先处理奖励同步或等待当前兑换确认，再绑定额度规则")
            with self.publish_lock:
                config = self.bridge.prepare(data["group"])
                return {"public_key": json.loads(config.read_text())["publicKeyPem"]}
        if command == "windows.redeem" and self.bridge:
            device = self.device_rewards
            if device:
                device.read_settings()
                if device.mode == "secondary":
                    return device.request_windows(data["request"], data["minutes"])
            self.require_authority()
            with self.publish_lock:
                return self.bridge.redeem(self.ledger, data["request"], data["minutes"])
        if command == "tasks.plan":
            self.require_authority()
            self.ledger.plan_task(data["task"], data["minutes"])
            return {"ok": True}
        if command == "tasks.verify":
            self.require_authority()
            return {"earned": self.ledger.verify_task(data["event"])}
        if command == "macro.import":
            return self.ingest(list(macro_events(data["text"].splitlines(), data.get("pattern") or None)))
        raise Refusal("该操作尚未配置")


def serve_desktop(host):
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    for line in sys.stdin:
        try:
            request = json.loads(line)
            reply = {"result": host.desktop(request["command"], request.get("data") or {})}
        except Refusal as error:
            reply = {"error": str(error)}
        except Exception as error:
            reply = {"error": f"操作未确认（{type(error).__name__}），请核对奖励流水"}
        print(json.dumps(reply, ensure_ascii=False), flush=True)


def handler(host, *, android_token):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def send(self, payload, status=HTTPStatus.OK, content_type="application/json; charset=utf-8"):
            if not isinstance(payload, bytes):
                payload = json.dumps(payload, ensure_ascii=False).encode()
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(payload)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()
            self.wfile.write(payload)

        def allowed(self):
            supplied = self.headers.get("Authorization", "")
            return supplied.isascii() and hmac.compare_digest(supplied, f"Bearer {android_token}")

        def do_GET(self):
            if not self.allowed():
                self.send({"error": "连接未授权"}, HTTPStatus.FORBIDDEN)
                return
            if self.path == "/v1/account":
                snapshot = host.account()
                if snapshot["balance"] is None:
                    self.send({"error": "奖励余额暂不可用，请检查专注计划同步状态"}, HTTPStatus.SERVICE_UNAVAILABLE)
                    return
                self.send({"balance": snapshot["balance"], "cap": snapshot["cap"], "focus_seconds": snapshot["focus_seconds"],
                           "earned_today": snapshot.get("regular_today", snapshot["earned_today"])})
                return
            self.send({"error": "接口不存在"}, HTTPStatus.NOT_FOUND)

        def do_POST(self):
            if not self.allowed():
                self.send({"error": "连接未授权"}, HTTPStatus.FORBIDDEN)
                return
            try:
                self.connection.settimeout(6)
                size = int(self.headers.get("Content-Length", "0"))
                if not 0 < size <= 1_000_000 or self.headers.get_content_type() != "application/json":
                    raise Refusal("请求大小或格式不正确")
                data = json.loads(self.rfile.read(size))
                if self.path != "/v1/curbox/redeem" or data.get("condition") != "reward10.v1":
                    raise Refusal("Curbox 兑换条件无效")
                host.require_authority()
                result = host.ledger.redeem("curbox", data["request"], 10)
                self.send(result)
            except (Refusal, KeyError, TypeError, ValueError) as error:
                self.send({"error": str(error) if isinstance(error, Refusal) else "请求格式不正确"}, HTTPStatus.BAD_REQUEST)
            except Exception as error:
                self.send({"error": f"操作未确认（{type(error).__name__}），请查看余额和流水"}, HTTPStatus.SERVICE_UNAVAILABLE)

    return Handler


def find_run_id():
    import win32service

    with closing(win32service.OpenSCManager(None, None, win32service.SC_MANAGER_ENUMERATE_SERVICE)) as manager:
        services = win32service.EnumServicesStatus(manager, win32service.SERVICE_WIN32, win32service.SERVICE_ACTIVE)
    detected = [name.removeprefix("AICT-Beta-") for name, _, status in services
                if status[1] == win32service.SERVICE_RUNNING and name.startswith("AICT-Beta-")]
    return uuid.UUID(detected[0]).hex if len(detected) == 1 else None


def main():
    parser = argparse.ArgumentParser()
    local = Path(os.environ["LOCALAPPDATA"]) if "LOCALAPPDATA" in os.environ else Path.home() / ".local" / "share"
    parser.add_argument("--data", type=Path, default=local / "RewardTime")
    anki_group = parser.add_mutually_exclusive_group()
    anki_group.add_argument("--anki", type=Path)
    anki_group.add_argument("--anki-auto", action="store_true")
    parser.add_argument("--macro-log", type=Path)
    parser.add_argument("--macro-pattern")
    parser.add_argument("--run-id")
    parser.add_argument("--cap", type=int, default=60)
    parser.add_argument("--desktop", action="store_true")
    parser.add_argument("--android-bind", help="Windows 在私有网络上的 IPv4 地址")
    parser.add_argument("--android-port", type=int, default=ANDROID_PORT)
    parser.add_argument("--prepare-windows", metavar="GROUP_UUID")
    parser.add_argument("--list-windows", action="store_true")
    args = parser.parse_args()
    root = args.data.resolve()
    root.mkdir(parents=True, exist_ok=True)
    run_id = args.run_id or (find_run_id() if os.name == "nt" else None)
    bridge = WindowsBridge(root, run_id) if run_id else None
    if args.list_windows:
        if not bridge:
            parser.error("未找到运行中的专注计划，请通过 --run-id 指定安装 ID")
        reply = pipe_call(run_id, "ExportJson")
        print(f"专注计划安装 ID {run_id}")
        for group in json.loads(reply["exportText"])["policy"]["groups"]:
            quota = group.get("dailyQuota") or group.get("quotaSlots")
            if group["enabled"] and quota and "AllowSelected" not in (group["applicationMode"], group["websiteMode"]):
                print(group["id"], group["name"])
        return
    if args.prepare_windows:
        if not bridge:
            parser.error("请通过 --run-id 指定专注计划的安装 ID")
        print(bridge.prepare(args.prepare_windows))
        return
    if not args.desktop and not args.android_bind:
        parser.error("在专注计划窗口打开奖励时间，或使用 --android-bind 为 Curbox 启动配套主机")
    ledger = Ledger(root / "account.sqlite", args.cap)
    native_data = root == (local / "RewardTime").resolve()
    device_rewards = DeviceRewards(ledger, root, local / "AICT" / f"device-sync-{run_id}.json", run_id, bridge) if bridge and native_data else None
    host = Host(ledger, bridge, device_rewards)
    anki_root = (Path(os.environ["APPDATA"]) / "Anki2").resolve() if "APPDATA" in os.environ else None
    anki = args.anki.resolve() if args.anki else None
    remote_http = None
    foreground = None
    try:
        if args.android_bind:
            address = ipaddress.IPv4Address(args.android_bind)
            if not (address.is_private and not address.is_unspecified and not address.is_link_local):
                parser.error("请选择一条明确的私有 IPv4 地址")
            tls, url, token, fingerprint = paired_endpoint(root, str(address), args.android_port)
            remote_http = ThreadingHTTPServer((str(address), args.android_port), handler(host, android_token=token))
            remote_http.socket = tls.wrap_socket(remote_http.socket, server_side=True, do_handshake_on_connect=False)
            threading.Thread(target=remote_http.serve_forever, daemon=True).start()
            print(f"Android 配对\n地址 {url}\n令牌 {token}\n证书 SHA-256 {fingerprint}", file=sys.stderr, flush=True)
        sources = (anki, anki_root, args.anki_auto, os.environ.get("REWARDTIME_TODOIST_TOKEN"), args.macro_log, args.macro_pattern)
        threading.Thread(target=host.pump, args=sources, daemon=True).start()
        if args.desktop and device_rewards:
            threading.Thread(target=device_rewards.run, args=(host.stop,), daemon=True).start()
        if os.name == "nt" and args.desktop and args.anki_auto and anki_root and native_data:
            foreground = threading.Thread(target=collect_foreground, args=(host, anki_root, root / "anki-window-state.json"), daemon=True)
            foreground.start()
        if args.desktop:
            serve_desktop(host)
        else:
            host.stop.wait()
    except KeyboardInterrupt:
        pass
    finally:
        host.stop.set()
        if foreground:
            foreground.join(timeout=2)
        if remote_http:
            remote_http.shutdown()
            remote_http.server_close()


if __name__ == "__main__":
    main()
