from concurrent.futures import ThreadPoolExecutor
import base64
from contextlib import closing
from pathlib import Path
import json
import sqlite3
import tempfile
import threading
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import uuid

from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import padding

from adapters import anki_card_events, anki_events, current_anki_events, macro_events, todoist_events, aict_events
from adapters import study_viewing_events
from anki_foreground import ForegroundMeter, HOME_GRACE, Sample, SOURCE
from device_rewards import (DeviceRewards, MOBILE_ACCOUNT_CONTEXT, MOBILE_REQUEST_CONTEXT, POLICY_CONTEXT,
                            pack_bytes, read_bytes, read_pairing, reward_path)
from ledger import DAY, MINUTE, TICKS_PER_MINUTE, Event, Ledger, QuotaRedemption, Refusal, day_start, iso_ms, now_ms
from server import Host, ThreadingHTTPServer, handler
from windows_bridge import WindowsBridge


class RewardTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.TemporaryDirectory()
        self.addCleanup(self.root.cleanup)
        self.path = Path(self.root.name)
        self.now = iso_ms("2026-12-04T16:00:00+08:00")
        self.ledger = Ledger(self.path / "wallet.sqlite", clock=lambda: self.now)

    def log(self, name, minutes, *, day=0, source="macrodroid", end=None):
        return Event(source, name, "focus" if source == "macrodroid" else "review",
                     self.now - DAY * day if end is None else end, minutes * MINUTE)

    def test_quota_thresholds_and_overlap(self):
        events = [self.log("outside", 25), self.log("review", 14, source="anki")]
        self.assertEqual(self.ledger.ingest(events), {"inserted": 2, "earned": 15})
        self.assertEqual(self.ledger.ingest(events), {"inserted": 0, "earned": 0})
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], 25 * 60)
        self.assertEqual(self.ledger.ingest([self.log("other", 30, end=self.now - 25 * MINUTE)])["earned"], 10)

    def test_study_viewing_counts_toward_focus_without_double_credit(self):
        local, peer = uuid.uuid4().hex, uuid.uuid4().hex
        stop = self.now - MINUTE
        windows = [{"startMs": stop - 25 * MINUTE, "endMs": stop}]
        self.ledger.ingest([self.log("answer in recorded time", 3, source="anki", end=stop)])
        observation = list(study_viewing_events(windows, local))
        self.assertEqual(self.ledger.ingest(observation), {"inserted": 1, "earned": 15})
        self.assertEqual(self.ledger.ingest(observation), {"inserted": 0, "earned": 0})
        replica = Ledger(self.path / "peer.sqlite", clock=lambda: self.now)
        replica.ingest(study_viewing_events(windows, peer), award=False)
        old_records, _ = replica.export_evidence(study_viewing=False)
        records, _ = replica.export_evidence()
        self.assertEqual(old_records, [])
        self.assertEqual(self.ledger.ingest_synced(records), {"inserted": 1, "earned": 0})
        self.assertEqual(self.ledger.study_viewing_cursor(local), stop)
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], 25 * 60)

    def test_anki_foreground_study_and_editor_time_share_one_reward_threshold(self):
        meter = ForegroundMeter()
        start = self.now - 12 * MINUTE
        for elapsed in range(0, 10 * MINUTE + 1, 1_000):
            meter.observe(Sample(start + elapsed, elapsed, (13, 42), "study"))
        meter.flush(self.ledger.ingest)
        self.ledger.ingest([self.log("answer within foreground time", 1, source="anki", end=start + MINUTE)])
        account = self.ledger.snapshot()
        self.assertEqual(account["focus_seconds"], 600)
        self.assertEqual(account["earned_today"], 5)
        self.assertEqual(next(row["count"] for row in account["sources"] if row["source"] == SOURCE), 1)

    def test_anki_home_pauses_without_reset_on_alt_tab_and_resumes_in_deck(self):
        meter = ForegroundMeter()
        start = self.now - 10 * MINUTE

        def samples(first, duration, mode):
            for seconds in range(first, first + duration + 1):
                meter.observe(Sample(start + seconds * 1_000, seconds * 1_000, (13, 42), mode))

        samples(0, 180, "home")
        self.assertTrue(meter.home_paused)
        samples(181, 20, "background")
        samples(202, 20, "home")
        self.assertTrue(meter.home_paused)
        meter.flush(self.ledger.ingest)
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], HOME_GRACE // 1_000)
        samples(223, 30, "study")
        samples(254, 20, "home")
        meter.flush(self.ledger.ingest)
        self.assertFalse(meter.home_paused)
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], HOME_GRACE // 1_000 + 50)

    def test_anki_foreground_filters_background_sleep_and_wall_clock_jumps(self):
        meter = ForegroundMeter()
        start = self.now - 5 * MINUTE
        data = [(0, 0, "waiting"), (1, 1, "study"), (2, 2, "study"), (3, 3, "background"),
                (4, 4, "study"), (90, 90, "study"), (101, 91, "study"), (102, 92, "study")]
        for wall, tick, mode in data:
            meter.observe(Sample(start + wall * 1_000, tick * 1_000, (13, 42), mode))
        meter.flush(self.ledger.ingest)
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], 2)

    def test_expiry_and_fifo_allocations(self):
        self.ledger.ingest([self.log("older", 25, day=2), self.log("today", 25)])
        self.ledger.redeem("curbox", "android-request", 10)
        self.now += 6 * DAY
        self.assertEqual(self.ledger.snapshot()["balance"], 15)
        self.assertEqual(sum(row["minutes"] for row in self.ledger.snapshot()["audit"] if row["kind"] == "expired"), 5)

    def test_spending_custom_at_sixty_and_fixed_below(self):
        self.ledger.ingest([self.log("day1", 240), self.log("day2", 240, day=1)])
        self.assertEqual(self.ledger.snapshot()["balance"], 140)
        self.ledger.redeem("windows", "custom", 80)
        self.now += 80 * MINUTE
        self.assertEqual(self.ledger.snapshot()["balance"], 60)
        with self.assertRaises(Refusal): self.ledger.redeem("curbox", "android-custom", 15)
        self.ledger.redeem("windows", "custom-at-sixty", 1)
        self.now += MINUTE
        self.assertEqual(self.ledger.snapshot()["balance"], 59)
        with self.assertRaises(Refusal): self.ledger.redeem("windows", "minimum-balance", 5)
        self.ledger.redeem("windows", "fixed", 10)
        self.assertEqual(self.ledger.snapshot()["balance"], 49)

    def test_redeem_entire_sixty_minute_windows_quota_once(self):
        self.ledger.ingest([self.log("today", 240)])
        self.ledger.redeem("curbox", "fixed", 10)
        self.assertEqual(self.ledger.snapshot()["balance"], 60)
        quota = QuotaRedemption("b" * 64, 15 * TICKS_PER_MINUTE, self.now + 6 * 60 * MINUTE, None)
        def redeem(amount):
            return self.ledger.redeem("windows_quota", "all", amount, "desktop", quota)
        with self.assertRaises(Refusal): redeem(61)
        receipt = redeem(60)
        self.assertEqual(receipt["minutes"], 60)
        self.assertEqual(redeem(60)["id"], receipt["id"])
        self.assertEqual(self.ledger.snapshot()["balance"], 0)

    def test_daily_difficulty_and_bonus_follow_yesterdays_progress(self):
        yesterday = day_start(self.now)
        self.assertEqual(self.ledger.ingest([self.log("first-full-day", 150)])["earned"], 70)
        full = self.ledger.snapshot()
        self.assertEqual((full["regular_today"], full["bonus_today"], full["daily_rule"]["level"]), (60, 10, 0))
        self.assertEqual(self.ledger.ingest([self.log("first-full-day", 150)])["earned"], 0)

        self.now += DAY
        raised = self.ledger.snapshot()
        self.assertEqual((raised["daily_rule"]["level"], raised["daily_rule"]["focus_minutes"], raised["daily_rule"]["cards_per_minute"]), (2, 29, 2))
        self.assertEqual(raised["trends"][-2], {"day": yesterday, "reward_minutes": 70, "focus_seconds": 150 * 60})
        self.assertIsNone(raised["trends"][-1]["focus_seconds"])
        self.assertEqual(self.ledger.ingest([self.log("below-new-threshold", 28)])["earned"], 5)
        self.now += MINUTE
        self.assertEqual(self.ledger.ingest([self.log("finish-new-threshold", 1)])["earned"], 10)
        self.assertEqual(self.ledger.ingest([Event("anki_cards", "a", "card_created", self.now)])["earned"], 0)
        self.assertEqual(self.ledger.ingest([Event("anki_cards", "b", "card_created", self.now)])["earned"], 1)
        self.now += DAY
        self.assertEqual(self.ledger.snapshot()["daily_rule"]["level"], 1)
        self.now += DAY
        self.assertEqual(self.ledger.snapshot()["daily_rule"]["level"], 1)  # no observation
        self.ledger.ingest([self.log("return-to-baseline", 10)])
        self.now += DAY
        floor = self.ledger.snapshot()["daily_rule"]
        self.assertEqual((floor["level"], floor["focus_minutes"], floor["cards_per_minute"]), (0, 25, 1))

    def test_existing_ledger_gets_previous_day_bonus_once(self):
        day = day_start(self.now) - DAY
        at = day + 23 * 60 * MINUTE
        with self.ledger.transaction() as (db, _):
            db.execute("INSERT INTO credit VALUES(?,?,?,?,?,?)", ("old", day, 60, day + 8 * DAY, 35, "focus_25m"))
            self.ledger.audit(db, at, "earned", "old", 60, "focus_25m")
        self.assertEqual(self.ledger.snapshot(adapt=False)["balance"], 35)
        upgraded = self.ledger.snapshot()
        self.assertEqual(upgraded["daily_rule"]["level"], 1)
        self.assertEqual(upgraded["daily_rule"]["previous_full_at"], at)
        self.assertEqual(upgraded["balance"], 45)
        self.assertEqual(self.ledger.snapshot()["balance"], 45)

    def test_late_import_does_not_change_todays_frozen_difficulty(self):
        self.ledger.ingest([self.log("yesterday-short", 10)])
        self.now += DAY
        self.assertEqual(self.ledger.snapshot()["daily_rule"]["level"], 0)
        self.ledger.ingest([self.log("yesterday-late-full", 150, day=1)])
        state = self.ledger.snapshot()
        self.assertEqual(state["daily_rule"]["level"], 0)
        self.assertEqual(state["trends"][-2]["reward_minutes"], 70)

    def test_redemption_retry_and_concurrency(self):
        self.ledger.ingest([self.log("earned", 25)])

        def spend(target):
            try:
                return self.ledger.redeem(target, "r0", 10)
            except Refusal:
                return None

        with ThreadPoolExecutor(2) as worker:
            receipts = [row for row in worker.map(spend, ("curbox", "windows")) if row]
        self.assertEqual(len(receipts), 1)
        receipt = receipts[0]
        self.assertEqual(self.ledger.redeem(receipt["target"], "r0", 10)["id"], receipt["id"])
        self.assertEqual(self.ledger.snapshot()["balance"], 5)
        self.now += 11 * MINUTE
        with self.assertRaises(Refusal): self.ledger.redeem(receipt["target"], "r0", 10)

    def test_midnight_split(self):
        self.now = iso_ms("2026-12-04T00:10:00+08:00")
        self.assertEqual(self.ledger.ingest([self.log("midnight", 35)])["earned"], 20)
        snapshot = self.ledger.snapshot()
        self.assertEqual(snapshot["earned_today"], 5)
        self.assertEqual(snapshot["focus_seconds"], 600)

    def test_todoist_preplanned_and_manually_verified(self):
        self.ledger.plan_task("task-x", 12)
        event = Event("todoist", "a", "completed", self.now, task="task-x")
        self.assertEqual(self.ledger.ingest([event])["earned"], 0)
        event_id = self.ledger.snapshot()["tasks"][0]["event_id"]
        self.now += 1000
        self.ledger.ingest([Event("todoist", "b", "reopened", self.now, task="task-x")])
        with self.assertRaises(Refusal): self.ledger.verify_task(event_id)
        self.now += 1000
        self.ledger.ingest([Event("todoist", "c", "completed", self.now, task="task-x")])
        task = self.ledger.snapshot()["tasks"][0]
        self.assertEqual(self.ledger.verify_task(task["event_id"]), 12)
        self.assertEqual(self.ledger.verify_task(task["event_id"]), 0)

    def test_read_only_anki_and_windows_observation(self):
        collection = self.path / "collection.anki2"
        with closing(sqlite3.connect(collection)) as db:
            db.execute("CREATE TABLE revlog(id INTEGER PRIMARY KEY, time INTEGER, ease INTEGER, type INTEGER)")
            db.executemany("INSERT INTO revlog VALUES(?,?,?,?)", [(self.now - 61_000 * n, 60_000, 3, 1) for n in range(25)])
            db.execute("INSERT INTO revlog VALUES(?,?,?,?)", (self.now - 1, 20000, 0, 4))
            db.commit()
        before = collection.read_bytes()
        result = self.ledger.ingest(anki_events(collection, self.now))
        self.assertEqual(result, {"inserted": 25, "earned": 15})
        self.assertEqual(before, collection.read_bytes())
        usage = [{"kind": "app", "day": "2026-12-04", "zone": "Asia/Shanghai", "target": "private.exe", "knownTicks": 3600 * 10_000_000}]
        self.assertEqual(self.ledger.ingest(aict_events(usage))["earned"], 0)
        self.assertNotIn("private.exe", (self.path / "wallet.sqlite").read_bytes().decode(errors="ignore"))

    def test_live_anki_collects_paginated_answers_while_collection_is_locked(self):
        path = self.path / "Study" / "collection.anki2"
        path.parent.mkdir()
        with closing(sqlite3.connect(path)) as writer:
            writer.execute("CREATE TABLE revlog(id INTEGER PRIMARY KEY, time INTEGER, ease INTEGER, type INTEGER)")
            writer.execute("BEGIN EXCLUSIVE")

            def rpc(method, params=None):
                if method == "profiles.getActive":
                    return {"name": "Study"}
                self.assertTrue(params["includeManual"] is False)
                if params.get("cursor") is None:
                    return {"items": [{"id": str(self.now - 65_000), "elapsedMs": 70_000,
                                       "kind": "review", "rating": "good"}], "nextCursor": "page-two"}
                return {"items": [{"id": str(self.now), "elapsedMs": 15_000, "kind": "learning", "rating": "again"},
                                  {"id": str(self.now - 3_000), "elapsedMs": 10_000, "kind": "manual", "rating": None}],
                        "nextCursor": None}

            rows = current_anki_events(path, self.path, self.now, call=rpc)
            self.assertEqual([(row.at, row.duration) for row in rows], [(self.now - 65_000, 60_000), (self.now, 15_000)])
            self.assertEqual(self.ledger.ingest(rows)["inserted"], 2)
            self.assertEqual(self.ledger.ingest(rows)["inserted"], 0)

    def test_created_cards_use_only_ids_and_are_capped_and_deduplicated(self):
        path = self.path / "Study" / "collection.anki2"
        path.parent.mkdir()
        path.touch()

        def rpc(method, params=None):
            if method == "profiles.getActive":
                return {"name": "Study"}
            self.assertEqual(method, "cards.search")
            self.assertEqual(params["query"], "added:9")
            return {"ids": [str(self.now - n) for n in range(12)] + [str(self.now - 9 * DAY)], "nextCursor": None}

        rows = anki_card_events(path, self.path, self.now, call=rpc)
        rows.append(self.log("today review", 25))
        self.assertEqual(self.ledger.ingest(rows), {"inserted": 13, "earned": 25})
        self.assertEqual(self.ledger.ingest(rows), {"inserted": 0, "earned": 0})
        state = self.ledger.snapshot()
        self.assertEqual(state["focus_seconds"], 25 * 60)
        self.assertEqual(state["earned_today"], 25)
        self.assertEqual(sum(row["minutes"] for row in state["audit"] if row["detail"] == "anki_card_created"), 10)

    def test_native_worker_can_read_account_without_http(self):
        host = Host(self.ledger)
        self.assertEqual(host.desktop("macro.import", {"text": '{"type":"focus_completed","start":"2026-12-04T12:00:00+08:00","end":"2026-12-04T12:25:00+08:00"}'})["earned"], 15)
        self.assertEqual(host.desktop("account", {})["balance"], 15)

    def paired_devices(self, windows=False):
        folder = self.path / "paired"
        folder.mkdir()
        key = b"p" * 32
        primary_id, secondary_id = uuid.uuid4(), uuid.uuid4()
        tablet_ledger = Ledger(self.path / "tablet.sqlite", clock=lambda: self.now)
        devices = []
        for device, local, primary in [(primary_id, self.ledger, True), (secondary_id, tablet_ledger, False)]:
            root = self.path / device.hex
            root.mkdir()
            config = root / "pair.json"
            config.write_text(json.dumps({"folder": str(folder), "pairingKey": base64.b64encode(key).decode(),
                                          "publishRules": primary}), encoding="utf-8")
            settings = read_pairing(config)
            policy_frame = json.dumps({"deviceId": str(device), "websiteRules": [] if primary else None}).encode()
            (folder / f"{settings.prefix}{device.hex}.bin").write_bytes(pack_bytes(policy_frame, key, POLICY_CONTEXT))
            bridge = WindowsBridge(root, device.hex) if windows else None
            devices.append(DeviceRewards(local, root, config, device.hex, bridge))
        return devices

    def test_unreadable_pairing_does_not_show_a_fake_zero_balance(self):
        primary, secondary = self.paired_devices()
        self.ledger.ingest([self.log("focus", 25)])
        primary.settings_path.rename(primary.settings_path.with_suffix(".parked"))
        primary.read_settings()
        primary_host = Host(self.ledger, device_rewards=primary)
        snapshot = primary_host.account()
        self.assertGreater(snapshot["balance"], 0)
        self.assertEqual(snapshot["balance"], self.ledger.snapshot()["balance"])
        self.assertEqual(snapshot["windows"]["mode"], "unavailable")
        self.assertFalse(snapshot["windows"]["eligible"])
        with self.assertRaises(Refusal):
            primary.require_authority()
        secondary_host = Host(secondary.ledger, device_rewards=secondary)
        self.assertIsNone(secondary_host.account()["balance"])
        primary.settings_path.write_text('{"folder":"ignored","pairingKey":null}', encoding="utf-8")
        primary.read_settings()
        self.assertEqual(primary_host.account()["balance"], snapshot["balance"])
        primary.settings_path.with_suffix(".parked").replace(primary.settings_path)
        primary.read_settings()
        self.assertEqual(primary_host.account()["balance"], snapshot["balance"])
        self.assertTrue(primary.authoritative)

    def test_mobile_uses_primary_wallet_and_replays_receipt_after_restart(self):
        self.now = day_start(now_ms()) + 16 * 60 * MINUTE
        primary, tablet = self.paired_devices()
        self.ledger.ingest([self.log("focus", 25)])
        pairing = primary.pairing
        device = uuid.uuid4().hex
        with patch.dict("os.environ", {"OneDriveConsumer": str(self.path)}):
            code = Host(self.ledger, device_rewards=primary).desktop("mobile.pair", {})["code"]
            export = json.loads(base64.urlsafe_b64decode(code + "=" * (-len(code) % 4)))
            self.assertEqual(export["folder"], ["paired"])
            self.assertEqual(export["primary"], primary.device_id)
            self.assertEqual(base64.b64decode(export["key"]), pairing.mobile_key)
            self.assertNotEqual(pairing.mobile_key, pairing.key)
            with self.assertRaises(Refusal):
                tablet.mobile_pairing_code()
        account_path = pairing.folder / f"{pairing.prefix}mobile-account-{primary.device_id}.bin"
        order_path = pairing.folder / f"{pairing.prefix}mobile-request-{device}.bin"
        order = {"version": 1, "device": device, "primary": primary.device_id, "id": uuid.uuid4().hex,
                 "created": self.now, "used": ""}

        def send(order, key=pairing.mobile_key):
            order_path.write_bytes(pack_bytes(json.dumps(order).encode(), key, MOBILE_REQUEST_CONTEXT))

        def read_mobile():
            return json.loads(read_bytes(account_path, pairing.mobile_key, MOBILE_ACCOUNT_CONTEXT, 65_536))

        send(order, pairing.key)
        primary.cycle()
        self.assertEqual(read_mobile()["account"]["balance"], 15)
        self.assertEqual(read_mobile()["results"], {})
        send({**order, "primary": tablet.device_id})
        primary.cycle()
        self.assertEqual(read_mobile()["results"], {})
        send(order)
        tablet.cycle()
        self.assertEqual(tablet.shared_account()["balance"], 15)
        primary.cycle()
        tablet.cycle()
        frame = read_mobile()
        result = frame["results"][device]
        self.assertEqual(result["id"], order["id"])
        self.assertRegex(result["ticket"], "^[0-9a-f]{32}$")
        self.assertEqual(frame["account"]["balance"], 5)
        self.assertEqual(tablet.shared_account()["balance"], 5)
        self.assertEqual(set(frame["account"]["audit"][0]), {"kind", "at", "minutes"})
        primary = DeviceRewards(self.ledger, primary.root, primary.settings_path, primary.device_id)
        primary.cycle()
        replay = read_mobile()
        self.assertGreater(replay["at"], frame["at"])
        self.assertEqual(replay["results"][device], result)
        self.assertEqual(replay["account"]["balance"], 5)
        send({**order, "id": uuid.uuid4().hex})
        primary.cycle()
        self.assertIn("先在 Curbox 使用", read_mobile()["results"][device]["error"])
        self.now += 11 * MINUTE
        send({**order, "id": uuid.uuid4().hex, "used": result["ticket"]})
        primary.cycle()
        self.assertIn("余额不足", read_mobile()["results"][device]["error"])
        send({**order, "id": uuid.uuid4().hex, "created": self.now - DAY})
        primary.cycle()
        self.assertIn("申请已过期", read_mobile()["results"][device]["error"])

    def test_reward_sync_merges_evidence_and_shares_authoritative_balance(self):
        primary, secondary = self.paired_devices()
        host = Host(secondary.ledger, device_rewards=secondary)
        event = self.log("reading", 10, source="anki")
        self.ledger.ingest([event])
        host.ingest([event, Event("anki_cards", "new-on-tablet", "card_created", self.now)])
        self.assertEqual(secondary.ledger.snapshot()["balance"], 0)
        secondary.cycle()
        primary.cycle()
        secondary.cycle()
        self.assertEqual(self.ledger.snapshot()["balance"], 6)
        self.assertEqual(secondary.cached["data"]["balance"], 6)
        self.assertFalse(host.account()["windows"]["eligible"])
        self.assertEqual(host.account()["windows"]["mode"], "secondary")
        with self.assertRaises(Refusal): host.require_authority()
        primary.cycle()
        self.assertEqual(self.ledger.snapshot()["balance"], 6)
        self.assertEqual(primary.status, "平板已确认收到这次余额")
        encrypted = reward_path(primary.pairing, secondary.device_id).read_bytes()
        self.assertNotIn(b"new-on-tablet", encrypted)
        self.assertNotIn(b"card_created", encrypted)

    @patch("device_rewards.now_ms")
    def test_tablet_study_video_joins_existing_reward_account_once(self, sync_clock):
        sync_clock.return_value = self.now
        primary, tablet = self.paired_devices()
        host = Host(tablet.ledger, device_rewards=tablet)
        self.ledger.ingest([self.log("desktop focus", 10)])
        rows = [{"startMs": self.now - 25 * MINUTE, "endMs": self.now}]
        host.ingest(study_viewing_events(rows, tablet.device_id))
        self.assertEqual(tablet.ledger.snapshot(adapt=False)["balance"], 0)

        # A tablet keeps the video events until its primary advertises support.
        primary.publish(primary.pairing, self.ledger.snapshot())
        tablet.cycle()
        self.assertEqual(primary.read_peer(primary.pairing, tablet.device_id, False)["data"]["events"], [])
        primary.cycle()
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], 10 * 60)

        tablet.cycle()
        primary.cycle()
        tablet.cycle()
        primary.cycle()
        self.assertEqual(self.ledger.snapshot()["focus_seconds"], 25 * 60)
        self.assertEqual(self.ledger.snapshot()["balance"], 15)
        self.assertEqual(host.account()["balance"], 15)
        self.assertEqual(host.account()["focus_seconds"], 25 * 60)

    def test_tablet_request_survives_restart_and_grant_applies_only_on_tablet(self):
        primary, secondary = self.paired_devices(windows=True)
        group = uuid.uuid4().hex
        for device in (primary, secondary):
            config = json.loads(device.bridge.prepare(group).read_bytes())
            quota = {"canRedeem": True, "periodKey": "d" * 64, "ends": self.now + 60 * MINUTE,
                     "usedTicks": 20 * TICKS_PER_MINUTE, "receiptId": None}
            device.bridge.status = lambda config=config, quota=quota: {**config, "supported": True, "quota": quota}
        self.ledger.ingest([self.log("redeem-on-tablet", 50)])
        primary.cycle()
        secondary.cycle()
        host = Host(secondary.ledger, secondary.bridge, secondary)
        request = {"request": uuid.uuid4().hex, "minutes": 10}
        self.assertTrue(host.account()["windows"]["eligible"])
        self.assertTrue(host.desktop("windows.redeem", request)["pending"])
        self.assertEqual(self.ledger.snapshot()["balance"], 25)
        self.assertEqual(secondary.ledger.snapshot()["balance"], 0)
        self.assertTrue(host.desktop("windows.redeem", request)["pending"])
        with self.assertRaises(Refusal):
            host.desktop("windows.redeem", {**request, "request": uuid.uuid4().hex})
        secondary = DeviceRewards(secondary.ledger, secondary.root, secondary.settings_path, secondary.device_id, secondary.bridge)
        secondary.cycle()
        primary.cycle()
        primary.cycle()
        self.assertEqual(self.ledger.snapshot()["balance"], 15)
        with self.assertRaisesRegex(Refusal, "另一台设备"):
            primary.bridge.redeem(self.ledger, "desktop-retry", 10)
        primary.bridge.recover(self.ledger)
        self.assertFalse(primary.bridge.lease_path.exists())
        secondary.cycle()
        signed = json.loads(secondary.bridge.lease_path.read_bytes())
        self.assertEqual(signed["payload"].split("|")[1:3], [group, "d" * 64])
        self.assertTrue(secondary.outbox()["pending"])
        quota = secondary.bridge.status()["quota"]
        quota.update(receiptId=signed["payload"].split("|")[3], canRedeem=False)
        secondary.cycle()
        self.assertFalse(secondary.outbox()["pending"])
        self.assertEqual(secondary.ledger.snapshot()["balance"], 0)

    def test_concurrent_tablet_and_desktop_cannot_spend_the_same_balance(self):
        self.ledger.ingest([self.log("earned-for-race", 25)])
        device = uuid.uuid4().hex
        order = {"id": uuid.uuid4().hex, "group": uuid.uuid4().hex, "period": "a" * 64,
                 "minutes": 10, "ends": self.now + 60 * MINUTE,
                 "used": 20 * TICKS_PER_MINUTE, "accepted": None}
        race = threading.Barrier(2)

        def tablet():
            race.wait()
            return self.ledger.settle_windows_request(device, order)

        def desktop():
            race.wait()
            quota = QuotaRedemption("b" * 64, order["used"], order["ends"], None)
            try:
                return {"receipt": self.ledger.redeem("windows_quota", "desktop", 10, uuid.uuid4().hex, quota)}
            except Refusal as error:
                return {"error": str(error)}

        with ThreadPoolExecutor(max_workers=2) as pool:
            tablet_result, desktop_result = [future.result(timeout=5) for future in (pool.submit(tablet), pool.submit(desktop))]
        self.assertEqual(sum("receipt" in result for result in (tablet_result, desktop_result)), 1)
        self.assertEqual(self.ledger.snapshot()["balance"], 5)
        self.now = order["ends"] + MINUTE
        self.assertEqual(self.ledger.settle_windows_request(device, order), tablet_result)
        self.assertEqual(self.ledger.snapshot()["balance"], 5)

    def test_macro_strict_pattern_and_existing_exports(self):
        lines = ["other entry", "focus done 2026-12-04T12:00:00+08:00 2026-12-04T12:25:00+08:00"]
        self.assertEqual(self.ledger.ingest(macro_events(lines, r"focus done (?P<start>\S+) (?P<end>\S+)"))["earned"], 15)
        other = json.dumps({"type": "focus_completed", "start": "2026-12-04T12:00:00+08:00", "end": "2026-12-04T12:25:00+08:00"})
        self.assertEqual(self.ledger.ingest(macro_events([other]))["inserted"], 0)
        phases = ["start study 2026-12-04T12:00:00+08:00", "end study 2026-12-04T12:25:00+08:00"]
        pattern = r"(?P<phase>start|end) (?P<session>\w+) (?P<time>\S+)"
        self.assertEqual(self.ledger.ingest(macro_events(phases, pattern))["inserted"], 0)

    def test_todoist_cursor_own_completions_only(self):
        def fetch(path, token, params=None):
            if path == "sync": return {"user": {"id": "self"}}
            result = {"event_date": "2026-12-04T12:00:00+08:00", "object_type": "item", "object_id": "task", "event_type": "completed"}
            if not params.get("cursor"):
                return {"results": [dict(result, id="1", initiator_id="other")], "next_cursor": "next"}
            return {"results": [dict(result, id="2", initiator_id="self")], "next_cursor": None}

        self.assertEqual(self.ledger.ingest(todoist_events("token", self.now, fetch)), {"inserted": 1, "earned": 0})

    def test_windows_quota_grant_recovers_and_retries_without_double_debit(self):
        group = uuid.uuid4()
        bridge = WindowsBridge(self.path, uuid.uuid4().hex)
        config = json.loads(bridge.prepare(str(group)).read_bytes())
        quota = {"canRedeem": True, "periodKey": "a" * 64, "ends": self.now + 120 * MINUTE, "usedTicks": 12_000_000_000}
        bridge.status = lambda: {**config, "quota": quota}
        self.ledger.ingest([self.log("earned", 25)])
        receipt = bridge.redeem(self.ledger, "test", 10)
        signed = json.loads(bridge.lease_path.read_bytes())
        import base64
        bridge.key().public_key().verify(base64.b64decode(signed["signature"]), signed["payload"].encode(),
            padding.PSS(mgf=padding.MGF1(hashes.SHA256()), salt_length=32), hashes.SHA256())
        self.assertEqual(signed["payload"].split("|"),
                         ["v2", group.hex, quota["periodKey"], receipt["id"], str(quota["usedTicks"]), "10"])
        self.assertEqual(receipt["until"], quota["ends"])
        self.assertEqual(bridge.redeem(self.ledger, "test", 10)["id"], receipt["id"])
        with self.assertRaisesRegex(Refusal, "上次兑换正在应用"):
            bridge.redeem(self.ledger, "duplicate", 10)
        self.now += 60 * MINUTE
        self.assertEqual(self.ledger.active_windows_quota(quota["periodKey"])["id"], receipt["id"])
        bridge.lease_path.unlink()
        bridge.recover(self.ledger)
        self.assertTrue(bridge.lease_path.exists())
        self.assertEqual(self.ledger.snapshot()["balance"], 5)
        self.now = quota["ends"]
        self.assertIsNone(self.ledger.active_windows_quota(quota["periodKey"]))

    def test_http_android_scope_and_learning_to_reward(self):
        http = ThreadingHTTPServer(("127.0.0.1", 0), handler(Host(self.ledger), android_token="fixture"))
        worker = threading.Thread(target=http.serve_forever)
        worker.start()
        self.addCleanup(http.server_close)
        self.addCleanup(worker.join)
        self.addCleanup(http.shutdown)
        address = f"http://127.0.0.1:{http.server_port}"
        self.ledger.ingest([self.log("study", 25)])
        payload = json.dumps({"condition": "reward10.v1", "request": "curbox-id"}).encode()
        headers = {"Authorization": "Bearer fixture", "Content-Type": "application/json"}
        with self.assertRaises(HTTPError) as anonymous:
            urlopen(address + "/v1/account", timeout=3)
        self.assertEqual(anonymous.exception.code, 403)
        request = Request(address + "/v1/curbox/redeem", payload, headers)
        with urlopen(request, timeout=3) as result:
            receipt = json.load(result)
        self.assertEqual(receipt["minutes"], 10)
        self.assertEqual(self.ledger.snapshot()["balance"], 5)
        with self.assertRaises(HTTPError):
            urlopen(Request(address + "/v1/windows/redeem", payload, headers), timeout=3)


if __name__ == "__main__":
    unittest.main()
