"""Read the AICT pipe and publish a signed, short-lived reward lease."""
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

from ledger import Refusal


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


def pipe_call(run_id, command):
    import win32file
    import win32pipe

    pipe = rf"\\.\pipe\AICT-beta-{UUID(run_id).hex}"
    win32pipe.WaitNamedPipe(pipe, 1000)
    with closing(win32file.CreateFile(pipe, win32file.GENERIC_READ | win32file.GENERIC_WRITE, 0, None,
                                    win32file.OPEN_EXISTING, 0, None)) as handle:
        body = json.dumps({"command": command}).encode()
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
            raise Refusal("专注计划签名或租约路径与当前奖励账户不匹配")
        return group

    def redeem(self, ledger, request, minutes):
        state = self.status()
        if not state.get("eligible") or not self.private_path.exists():
            raise Refusal("专注计划还未启用此兑换，或所选规则当前没有可兑换的额度封锁")
        key = self.key()
        group = self.compatible_group(state, key)
        receipt = ledger.redeem("windows", request, minutes, scope=group)
        self.publish(receipt, group, key)
        return receipt

    def recover(self, ledger):
        receipt = ledger.active_windows()
        if not receipt or not self.private_path.exists():
            return
        state = self.status()
        if state.get("eligible") and not state.get("activeId"):
            key = self.key()
            group = self.compatible_group(state, key)
            if receipt["scope"] == group:
                self.publish(receipt, group, key)

    def publish(self, receipt, group, key):
        group = UUID(group).hex
        payload = f'v1|{group}|{receipt["id"]}|{receipt["issued"]}|{receipt["until"]}'
        signature = key.sign(payload.encode("ascii"), padding.PSS(mgf=padding.MGF1(hashes.SHA256()), salt_length=32), hashes.SHA256())
        atomic_write(self.lease_path, json.dumps({"payload": payload, "signature": base64.b64encode(signature).decode()}).encode())
