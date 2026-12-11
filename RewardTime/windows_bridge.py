"""Read the AICT quota period and publish a signed reward quota grant."""
import base64
from contextlib import closing
import json
import os
from pathlib import Path
import struct
import tempfile
from uuid import UUID

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding, rsa

from ledger import QuotaRedemption, Refusal


def atomic_write(path, contents):
    fd, name = tempfile.mkstemp(dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(contents)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(name, path)
    finally:
        Path(name).unlink(missing_ok=True)


def pipe_call(run_id, command, **fields):
    import win32file
    import win32pipe

    pipe = rf"\\.\pipe\AICT-beta-{UUID(run_id).hex}"
    win32pipe.WaitNamedPipe(pipe, 1000)
    with closing(win32file.CreateFile(pipe, win32file.GENERIC_READ | win32file.GENERIC_WRITE, 0, None,
                                    win32file.OPEN_EXISTING, 0, None)) as handle:
        body = json.dumps({"command": command, **fields}).encode()
        win32file.WriteFile(handle, struct.pack("<I", len(body)) + body)

        def read_exact(count):
            value = bytearray()
            while len(value) < count:
                _, block = win32file.ReadFile(handle, min(65536, count - len(value)))
                if not block:
                    raise OSError("AICT pipe closed")
                value.extend(block)
            return value

        size = struct.unpack("<I", read_exact(4))[0]
        if not 0 < size <= 8 * 1024 * 1024:
            raise OSError("AICT response length is invalid")
        return json.loads(read_exact(size))


class WindowsBridge:
    def __init__(self, root, run_id):
        self.root, self.run_id = root, UUID(run_id).hex
        self.private_path = root / "windows-signing.pem"
        self.lease_path = (root / "windows-lease.json").resolve()

    def prepare(self, group):
        group = str(UUID(group))
        if not self.private_path.exists():
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            atomic_write(self.private_path, key.private_bytes(serialization.Encoding.PEM,
                serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        public = self.key().public_key().public_bytes(serialization.Encoding.PEM,
                                                     serialization.PublicFormat.SubjectPublicKeyInfo).decode()
        path = self.root / "reward-bridge.proposed.json"
        atomic_write(path, json.dumps({"groupId": group, "leasePath": str(self.lease_path), "publicKeyPem": public}).encode())
        return path

    def key(self):
        return serialization.load_pem_private_key(self.private_path.read_bytes(), None)

    def status(self):
        from pywintypes import error as PipeError

        try:
            reply = pipe_call(self.run_id, "RewardStatus")
            return {"supported": True, **(reply.get("reward") or {})} if reply.get("ok") else {}
        except (OSError, PipeError):
            return {}

    def compatible_group(self, state, key):
        group = UUID(state["groupId"]).hex
        pem = key.public_key().public_bytes(serialization.Encoding.PEM,
                                            serialization.PublicFormat.SubjectPublicKeyInfo).decode()
        if state.get("publicKeyPem", "").strip() != pem.strip() or Path(state.get("leasePath", "")) != self.lease_path:
            raise Refusal("专注计划的签名或额度凭证路径与当前奖励账户不匹配")
        return group

    def redemption_quote(self):
        state = self.status()
        quota = state.get("quota") or {}
        if not quota.get("canRedeem") or not self.private_path.exists():
            raise Refusal("当前规则没有可兑换的额度封锁，或专注计划尚未支持按用量兑换")
        key = self.key()
        group = self.compatible_group(state, key)
        redemption = QuotaRedemption(quota["periodKey"], quota["usedTicks"], quota["ends"], quota.get("receiptId"))
        return group, redemption, key

    def redeem(self, ledger, request, minutes):
        group, redemption, key = self.redemption_quote()
        receipt = ledger.redeem("windows_quota", request, minutes, scope=group, quota=redemption)
        self.publish(receipt, group, key)
        return receipt

    def recover(self, ledger):
        if not self.private_path.exists():
            return
        state = self.status()
        quota = state.get("quota")
        if quota:
            group = UUID(state["groupId"]).hex
            receipt = ledger.active_windows_quota(quota["periodKey"], group)
            if receipt and quota.get("receiptId") != receipt["id"]:
                key = self.key()
                self.compatible_group(state, key)
                self.publish(receipt, group, key)

    def apply_remote(self, order, receipt):
        state = self.status()
        quota = state.get("quota")
        if not quota or quota.get("periodKey") != order["period"] or not self.private_path.exists():
            return False
        if quota.get("receiptId") == receipt["id"]:
            return True
        if quota.get("receiptId") not in (None, order["accepted"]):
            raise Refusal("本机已有更新的额度凭证，原兑换不会覆盖")
        key = self.key()
        group = self.compatible_group(state, key)
        if group != order["group"]:
            raise Refusal("本机绑定的额度规则已变化")
        self.publish(receipt, group, key)
        return False

    def publish(self, receipt, group, key):
        group = UUID(group).hex
        payload = f'v2|{group}|{receipt["period_key"]}|{receipt["id"]}|{receipt["baseline_ticks"]}|{receipt["minutes"]}'
        signature = key.sign(payload.encode("ascii"), padding.PSS(mgf=padding.MGF1(hashes.SHA256()), salt_length=32), hashes.SHA256())
        atomic_write(self.lease_path, json.dumps({"payload": payload, "signature": base64.b64encode(signature).decode()}).encode())
