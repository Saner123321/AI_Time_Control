"""Single-writer reward rules and transactional SQLite ledger (UTC milliseconds)."""
from contextlib import contextmanager
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import json
import re
import sqlite3
import time
import uuid


MINUTE = 60_000
TICKS_PER_MINUTE = 600_000_000
MAX_WINDOWS_GRANT = 8 * 1440
DAY = 24 * 60 * MINUTE
SHANGHAI = timezone(timedelta(hours=8))
LIFETIME = 7 * DAY
ANKI_CARD_DAILY_CAP = 10
FULL_DAY_BONUS = 10
EARLY_FINISH = 4 * 60 * MINUTE
MAX_REWARD_LEVEL = 10
TREND_DAYS = 14
SOURCES = {
    "anki": ("review", "review_log"),
    "anki_foreground": ("focus", "device_observed"),
    "anki_cards": ("card_created", "card_record"),
    "macrodroid": ("focus", "configured_timer"),
    "todoist": (None, "declared"),
    "aict": ("usage", "device_observed"),
    "aict_study": ("focus", "device_observed"),
}


class Refusal(ValueError):
    pass


def now_ms():
    return time.time_ns() // 1_000_000


def digest(value):
    return hashlib.sha256(value.encode()).hexdigest()


def day_start(ms):
    offset = 8 * 60 * MINUTE
    return (ms + offset) // DAY * DAY - offset


def iso_ms(value):
    parsed = datetime.fromisoformat(value)
    if parsed.tzinfo is None:
        raise ValueError("时间需要附上 UTC 偏移，例如 +08:00")
    return int(parsed.timestamp() * 1000)


@dataclass(frozen=True)
class Event:
    source: str
    external_id: str
    kind: str
    at: int
    duration: int = 0
    task: str = ""


@dataclass(frozen=True)
class QuotaRedemption:
    period_key: str
    used_ticks: int
    ends: int
    accepted_receipt: str | None


@dataclass(frozen=True)
class DailyRule:
    level: int = 0
    reason: str = "baseline"
    previous_full_at: int | None = None

    @property
    def focus_minutes(self):
        return 25 + 2 * self.level

    @property
    def cards_per_minute(self):
        return 1 + (self.level + 1) // 2

    def view(self):
        return {"level": self.level, "reason": self.reason, "previous_full_at": self.previous_full_at,
                "focus_minutes": self.focus_minutes, "cards_per_minute": self.cards_per_minute,
                "card_cap": ANKI_CARD_DAILY_CAP, "full_bonus": FULL_DAY_BONUS}


SYNC_SOURCES = frozenset(SOURCES) - {"aict"}
HASHED_ID = re.compile(r"[0-9a-f]{64}")


SCHEMA = """
CREATE TABLE IF NOT EXISTS event (
    id TEXT PRIMARY KEY, source TEXT NOT NULL, kind TEXT NOT NULL, trust TEXT NOT NULL,
    at INTEGER NOT NULL, received INTEGER NOT NULL, duration INTEGER NOT NULL, task TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS event_end ON event(at);
CREATE INDEX IF NOT EXISTS event_task ON event(task, at);
CREATE TABLE IF NOT EXISTS task_plan (
    id TEXT PRIMARY KEY, minutes INTEGER NOT NULL, planned INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS credit (
    id TEXT PRIMARY KEY, day INTEGER NOT NULL, minutes INTEGER NOT NULL,
    expires INTEGER NOT NULL, remaining INTEGER NOT NULL CHECK(remaining >= 0), reason TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS credit_day ON credit(day);
CREATE TABLE IF NOT EXISTS reward_rule (
    day INTEGER PRIMARY KEY, level INTEGER NOT NULL, reason TEXT NOT NULL, previous_full_at INTEGER
);
CREATE TABLE IF NOT EXISTS redemption (
    id TEXT PRIMARY KEY, target TEXT NOT NULL, request TEXT NOT NULL, minutes INTEGER NOT NULL,
    issued INTEGER NOT NULL, until INTEGER NOT NULL, scope TEXT NOT NULL, UNIQUE(target, request)
);
CREATE TABLE IF NOT EXISTS allocation (
    redemption TEXT NOT NULL REFERENCES redemption(id), credit TEXT NOT NULL REFERENCES credit(id),
    minutes INTEGER NOT NULL, PRIMARY KEY(redemption, credit)
);
CREATE TABLE IF NOT EXISTS windows_quota (
    redemption_id TEXT PRIMARY KEY REFERENCES redemption(id),
    period_key TEXT NOT NULL, baseline_ticks INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS windows_quota_period ON windows_quota(period_key);
CREATE TABLE IF NOT EXISTS windows_request (
    device TEXT NOT NULL, request TEXT NOT NULL, result TEXT NOT NULL,
    PRIMARY KEY(device, request)
);
CREATE TABLE IF NOT EXISTS mobile_request (
    device TEXT NOT NULL, request TEXT NOT NULL, result TEXT NOT NULL,
    PRIMARY KEY(device, request)
);
CREATE TABLE IF NOT EXISTS audit (
    sequence INTEGER PRIMARY KEY, at INTEGER NOT NULL, kind TEXT NOT NULL,
    ref TEXT NOT NULL, minutes INTEGER NOT NULL, detail TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS audit_ref_kind_at ON audit(ref,kind,at);
PRAGMA user_version=1;
"""


class Ledger:
    def __init__(self, path, daily_cap=60, clock=now_ms):
        if type(daily_cap) is not int or not 10 <= daily_cap <= 1440:
            raise ValueError("每日上限必须为 10–1440 分钟")
        self.path, self.daily_cap, self.clock = path, daily_cap, clock
        with self.transaction() as (db, _):
            if db.execute("PRAGMA user_version").fetchone()[0] not in (0, 1):
                raise ValueError("此主机版本无法读取该账户数据库")
            db.executescript(SCHEMA)

    @contextmanager
    def transaction(self):
        db = sqlite3.connect(self.path, timeout=10)
        db.row_factory = sqlite3.Row
        try:
            db.execute("PRAGMA foreign_keys=ON")
            db.execute("BEGIN IMMEDIATE")
            yield db, self.clock()
            db.commit()
        finally:
            db.close()

    @staticmethod
    def audit(db, now, kind, ref, minutes=0, detail=""):
        db.execute("INSERT INTO audit(at,kind,ref,minutes,detail) VALUES(?,?,?,?,?)",
                   (now, kind, ref, minutes, detail))

    def expire(self, db, now):
        rows = db.execute("SELECT id,remaining FROM credit WHERE expires<=? AND remaining>0", (now,))
        for row in rows.fetchall():
            db.execute("UPDATE credit SET remaining=0 WHERE id=?", (row['id'],))
            self.audit(db, now, "expired", row["id"], row["remaining"])

    @staticmethod
    def rule_for(db, day):
        row = db.execute("SELECT level,reason,previous_full_at FROM reward_rule WHERE day=?", (day,)).fetchone()
        return DailyRule(*row) if row else DailyRule()

    @staticmethod
    def regular_total(db, day):
        return db.execute("SELECT coalesce(sum(minutes),0) FROM credit WHERE day=? AND reason!='daily_full_bonus'",
                          (day,)).fetchone()[0]

    @staticmethod
    def has_card_activity(db, day, cutoff):
        return db.execute("SELECT 1 FROM event WHERE kind='card_created' AND at>=? AND at<? AND received<? LIMIT 1",
                          (day, day + DAY, cutoff)).fetchone() is not None

    def prepare_today(self, db, now):
        today = day_start(now)
        last = db.execute("SELECT day,level FROM reward_rule WHERE day<=? ORDER BY day DESC LIMIT 1", (today,)).fetchone()
        if last is None:
            day, level = today - DAY, 0
            db.execute("INSERT INTO reward_rule VALUES(?,?,?,NULL)", (day, level, "baseline"))
            # The preceding day keeps its original rules and can receive its first full-day bonus.
            self.grant_full_bonus(db, now, day, self.regular_total(db, day))
        else:
            day, level = last
        while day < today:
            cutoff = day + DAY
            regular, full_at = db.execute("""
                SELECT coalesce(sum(c.minutes),0),max(a.at) FROM credit c JOIN audit a ON a.ref=c.id
                WHERE c.day=? AND c.minutes>0 AND c.reason!='daily_full_bonus' AND a.kind='earned' AND a.at<?
                """, (day, cutoff)).fetchone()
            if regular >= self.daily_cap:
                early = cutoff - full_at >= EARLY_FINISH
                level = min(MAX_REWARD_LEVEL, level + (2 if early else 1))
                reason = "early_full" if early else "full"
            else:
                full_at = None
                observed = (regular > 0 or self.active_time(db, day, cutoff, received_before=cutoff) > 0
                            or self.has_card_activity(db, day, cutoff))
                if observed:
                    level = max(0, level - 1)
                reason = "under_cap" if observed else "no_observation"
            db.execute("INSERT INTO reward_rule VALUES(?,?,?,?)", (cutoff, level, reason, full_at))
            day = cutoff

    def grant_full_bonus(self, db, now, start, regular):
        if regular < self.daily_cap or now >= start + DAY + LIFETIME:
            return 0
        if not db.execute("SELECT 1 FROM reward_rule WHERE day=?", (start,)).fetchone():
            return 0
        identifier = f"daily_full_bonus:{start}"
        if not db.execute("INSERT OR IGNORE INTO credit VALUES(?,?,?,?,?,?)", (identifier, start, FULL_DAY_BONUS,
                start + DAY + LIFETIME, FULL_DAY_BONUS, "daily_full_bonus")).rowcount:
            return 0
        self.audit(db, now, "earned", identifier, FULL_DAY_BONUS, "daily_full_bonus")
        return FULL_DAY_BONUS

    def ingest(self, events, *, award=True):
        def normalized():
            for event in events:
                if not 0 < len(event.external_id) <= 250:
                    raise ValueError("事件编号超出范围")
                identifier = digest(f"{event.source}:{event.external_id}")
                task = digest(f"{event.source}:{event.task}") if event.task else ""
                yield identifier, event.source, event.kind, event.at, event.duration, task

        return self.ingest_rows(normalized(), award=award)

    def ingest_synced(self, records):
        def checked():
            for identifier, source, kind, at, duration, task in records:
                if source not in SYNC_SOURCES or not HASHED_ID.fullmatch(identifier) or task and not HASHED_ID.fullmatch(task):
                    raise ValueError("无效的同步奖励记录")
                yield identifier, source, kind, at, duration, task

        return self.ingest_rows(checked())

    def study_viewing_cursor(self, device):
        with self.transaction() as (db, _):
            return db.execute("SELECT coalesce(max(at),0) FROM event WHERE task=? AND source='aict_study'",
                              (digest(f"aict_study:{device}"),)).fetchone()[0]

    def export_evidence(self, *, study_viewing=True):
        with self.transaction() as (db, now):
            evidence = db.execute("""
                SELECT id,source,kind,at,duration,task FROM event
                WHERE source!='aict' AND (? OR source!='aict_study') AND at>=? AND at<=? ORDER BY at,id
                """, (study_viewing, day_start(now) - LIFETIME, now))
            return [tuple(row) for row in evidence], db.execute("SELECT EXISTS(SELECT 1 FROM redemption)").fetchone()[0] != 0

    def ingest_rows(self, records, *, award=True):
        with self.transaction() as (db, now):
            if award:
                self.prepare_today(db, now)
            self.expire(db, now)
            touched_days = set()
            card_days = set()
            inserted = 0
            for identifier, source, kind, at, duration, task in records:
                expected, trust = SOURCES[source]
                valid_kinds = {expected} if expected else {"completed", "reopened"}
                if kind not in valid_kinds:
                    raise ValueError("未知的事件类型")
                if type(at) is not int or type(duration) is not int:
                    raise ValueError("时间单位必须为整数毫秒")
                maximum = DAY if kind == "usage" else 4 * 60 * MINUTE
                if not 0 <= duration <= maximum or (kind in {"review", "focus"}) != (duration > 0) and kind != "usage":
                    raise ValueError("事件持续时间无效")
                if not day_start(now) - LIFETIME <= at <= now:
                    continue
                changed = db.execute("INSERT OR IGNORE INTO event VALUES(?,?,?,?,?,?,?,?)",
                                     (identifier, source, kind, trust, at, now, duration, task)).rowcount
                if not changed and kind == "usage":
                    db.execute("UPDATE event SET duration=?,received=? WHERE id=? AND duration<?",
                               (duration, now, identifier, duration))
                if changed and award and kind in {"review", "focus"}:
                    touched_days.add(day_start(at - duration))
                    touched_days.add(day_start(at - 1))
                if changed and award and kind == "card_created":
                    card_days.add(day_start(at))
                inserted += changed
            granted = sum(self.award_focus(db, now, start) for start in sorted(touched_days))
            granted += sum(self.award_cards(db, now, start) for start in sorted(card_days))
            return {"inserted": inserted, "earned": granted}

    @staticmethod
    def active_time(db, start, stop, received_before=None):
        intervals = db.execute("""
            SELECT max(at-duration, ?) AS begin,min(at, ?) AS end FROM event
            WHERE kind IN ('review','focus') AND at>? AND at<=? AND at-duration<? AND (? IS NULL OR received<?)
            ORDER BY begin,end
            """, (start, stop, start, stop + 4 * 60 * MINUTE, stop, received_before, received_before))
        active = 0
        covered = start
        for begin, end in intervals:
            active += max(0, end - max(begin, covered))
            covered = max(covered, end)
        return active

    def award_focus(self, db, now, start):
        expires = start + DAY + LIFETIME
        if expires <= now:
            return 0
        total = self.active_time(db, start, start + DAY)
        granted = self.grant(db, now, start, f"focus:{start}:first", 5, "first_10m") if total >= 10 * MINUTE else 0
        threshold = self.rule_for(db, start).focus_minutes
        for block in range(total // (threshold * MINUTE)):
            granted += self.grant(db, now, start, f"focus:{start}:{block}", 10,
                                  "focus_25m" if threshold == 25 else "focus_block")
        return granted

    def award_cards(self, db, now, start):
        if start + DAY + LIFETIME <= now:
            return 0
        count = db.execute("SELECT count(*) FROM event WHERE source='anki_cards' AND at>=? AND at<?",
                           (start, start + DAY)).fetchone()[0]
        cards_per_minute = self.rule_for(db, start).cards_per_minute
        return sum(self.grant(db, now, start, f"anki_cards:{start}:{index}", 1, "anki_card_created")
                   for index in range(min(count // cards_per_minute, ANKI_CARD_DAILY_CAP)))

    def grant(self, db, now, start, identifier, minutes, reason):
        if db.execute("SELECT 1 FROM credit WHERE id=?", (identifier,)).fetchone():
            return 0
        earned = self.regular_total(db, start)
        amount = max(0, min(minutes, self.daily_cap - earned))
        db.execute("INSERT INTO credit VALUES(?,?,?,?,?,?)", (identifier, start, amount, start + DAY + LIFETIME, amount, reason))
        self.audit(db, now, "earned" if amount else "daily_cap", identifier, amount, reason)
        return amount + self.grant_full_bonus(db, now, start, earned + amount)

    def plan_task(self, external_id, minutes):
        if not 0 < len(external_id.strip()) <= 120 or type(minutes) is not int or not 1 <= minutes <= self.daily_cap:
            raise Refusal("请输入 Todoist 任务 ID 和有效的预设奖励")
        identifier = digest(f"todoist:{external_id.strip()}")
        with self.transaction() as (db, now):
            if not db.execute("INSERT OR IGNORE INTO task_plan VALUES(?,?,?)", (identifier, minutes, now)).rowcount:
                raise Refusal("该任务已预设")
            self.audit(db, now, "task_planned", identifier, minutes)

    def verify_task(self, event_id):
        with self.transaction() as (db, now):
            self.prepare_today(db, now)
            event = db.execute("SELECT * FROM event WHERE id=? AND source='todoist' AND kind='completed'", (event_id,)).fetchone()
            plan = db.execute("SELECT * FROM task_plan WHERE id=?", (event["task"],)).fetchone() if event else None
            if not plan or event["at"] < plan["planned"] or event["at"] < day_start(now):
                raise Refusal("需要事先预设，且只能核验当天完成的任务")
            if db.execute("SELECT 1 FROM event WHERE task=? AND kind='reopened' AND at>=?",
                          (event['task'], event['at'])).fetchone():
                raise Refusal("该次完成已被重新打开")
            return self.grant(db, now, day_start(now), f"important:{event['task']}", plan["minutes"], "manually_verified")

    def redeem(self, target, request, minutes, scope="", quota=None):
        if target not in {"curbox", "windows", "windows_quota"} or not isinstance(request, str) or not 0 < len(request) <= 100:
            raise Refusal("兑换请求无效")
        if (quota is not None) != (target == "windows_quota"):
            raise Refusal("兑换缺少当前额度时段")
        with self.transaction() as (db, now):
            return self.redeem_in_transaction(db, now, target, request, minutes, scope, quota)

    def settle_windows_request(self, device, order):
        request = order["id"]
        with self.transaction() as (db, now):
            saved = db.execute("SELECT result FROM windows_request WHERE device=? AND request=?",
                               (device, request)).fetchone()
            if saved:
                return json.loads(saved["result"])
            try:
                quota = QuotaRedemption(order["period"], order["used"], order["ends"], order["accepted"])
                receipt = self.redeem_in_transaction(db, now, "windows_quota", f"{device}:{request}",
                                                     order["minutes"], f"{device}:{order['group']}", quota)
                result = {"id": request, "receipt": receipt}
            except Refusal as error:
                result = {"id": request, "error": str(error)}
            db.execute("INSERT INTO windows_request VALUES(?,?,?)", (device, request, json.dumps(result)))
            return result

    def settle_mobile_request(self, device, order):
        request = order["id"]
        with self.transaction() as (db, now):
            saved = db.execute("SELECT result FROM mobile_request WHERE device=? AND request=?",
                               (device, request)).fetchone()
            if saved:
                return json.loads(saved["result"])
            try:
                if not order["created"] <= now + 120_000 or now >= order["created"] + DAY:
                    raise Refusal("兑换申请已过期，请重新发起")
                prior = db.execute("""SELECT id,issued FROM redemption WHERE target='curbox_mobile' AND scope=?
                                      ORDER BY issued DESC, rowid DESC LIMIT 1""", (device,)).fetchone()
                if prior and prior["id"] != order["used"]:
                    raise Refusal("手机还有一份已兑换的额度，请先在 Curbox 使用")
                if prior and prior["issued"] + 10 * MINUTE > now:
                    raise Refusal("请等当前奖励时段结束后再兑换")
                receipt = self.redeem_in_transaction(db, now, "curbox_mobile", f"{device}:{request}", 10, device, None)
                result = {"id": request, "ticket": receipt["id"]}
            except Refusal as error:
                result = {"id": request, "error": str(error)}
            db.execute("INSERT INTO mobile_request VALUES(?,?,?)", (device, request, json.dumps(result)))
            return result

    def redeem_in_transaction(self, db, now, target, request, minutes, scope, quota):
        if type(minutes) is not int or minutes <= 0 or (target == "curbox" and minutes != 10):
            raise Refusal("此设备不支持该兑换时长")
        if quota is not None and minutes > MAX_WINDOWS_GRANT:
            raise Refusal(f"当前 Windows 后台单次最多可加 {MAX_WINDOWS_GRANT} 分钟额度")
        request = digest(f"{target}:{request}")
        self.expire(db, now)
        receipt = db.execute("SELECT * FROM redemption WHERE target=? AND request=?", (target, request)).fetchone()
        if receipt is not None:
            if minutes != receipt["minutes"] or scope != receipt["scope"] or now >= receipt["until"] or (target == "curbox" and now - receipt["issued"] > 15_000):
                raise Refusal("原兑换请求已结束，请重新发起")
            if quota is None:
                return dict(receipt)
            latest = self.find_windows_quota(db, now, quota.period_key)
            if not latest or latest["id"] != receipt["id"]:
                raise Refusal("原兑换请求不属于最新额度，请刷新后重试")
            return latest
        if quota is not None:
            if quota.ends <= now:
                raise Refusal("额度时段已结束，请刷新后重试")
            latest = self.find_windows_quota(db, now, quota.period_key)
            if latest:
                if latest["scope"] == scope and latest["id"] != quota.accepted_receipt:
                    raise Refusal("上次兑换正在应用，请刷新后重试")
                if latest["scope"] != scope and quota.used_ticks < latest["baseline_ticks"] + latest["minutes"] * TICKS_PER_MINUTE:
                    raise Refusal("另一台设备在这个时段已有一笔兑换，等共享用量同步并用完后再试")
        elif target != "curbox_mobile" and db.execute("SELECT 1 FROM redemption WHERE target=? AND until>?", (target, now)).fetchone():
            raise Refusal("此设备已有正在生效的兑换")
        credits = db.execute("SELECT id,remaining FROM credit WHERE remaining>0 ORDER BY expires,id").fetchall()
        balance = sum(row["remaining"] for row in credits)
        if minutes != 10 and balance < 60:
            raise Refusal("可用余额满 60 分钟后可在 Windows 自选时长或全部兑换")
        if minutes > balance:
            raise Refusal("奖励余额不足")
        identifier = uuid.uuid4().hex
        until = quota.ends if quota is not None else now + minutes * MINUTE
        db.execute("INSERT INTO redemption VALUES(?,?,?,?,?,?,?)", (identifier, target, request, minutes, now, until, scope))
        if quota is not None:
            db.execute("INSERT INTO windows_quota VALUES(?,?,?)", (identifier, quota.period_key, quota.used_ticks))
        owed = minutes
        for row in credits:
            debit = min(owed, row["remaining"])
            db.execute("UPDATE credit SET remaining=remaining-? WHERE id=?", (debit, row["id"]))
            db.execute("INSERT INTO allocation VALUES(?,?,?)", (identifier, row["id"], debit))
            owed -= debit
            if not owed:
                break
        self.audit(db, now, "redeemed", identifier, minutes, "windows" if quota is not None else target)
        receipt = dict(id=identifier, target=target, issued=now, until=until, minutes=minutes, scope=scope)
        if quota is not None:
            receipt.update(period_key=quota.period_key, baseline_ticks=quota.used_ticks)
        return receipt

    @staticmethod
    def find_windows_quota(db, now, period_key, scope=None):
        receipt = db.execute("""
            SELECT r.*,w.period_key,w.baseline_ticks FROM windows_quota w
            JOIN redemption r ON r.id=w.redemption_id
            WHERE w.period_key=? AND r.until>? AND (? IS NULL OR r.scope=?) ORDER BY r.rowid DESC LIMIT 1
            """, (period_key, now, scope, scope)).fetchone()
        return dict(receipt) if receipt else None

    def active_windows_quota(self, period_key, scope=None):
        with self.transaction() as (db, now):
            return self.find_windows_quota(db, now, period_key, scope)

    def trends(self, db, now, today):
        first = today - (TREND_DAYS - 1) * DAY
        earned = dict(db.execute("SELECT day,sum(minutes) FROM credit WHERE day BETWEEN ? AND ? GROUP BY day", (first, today)))
        series = []
        for day in range(first, today + DAY, DAY):
            active = self.active_time(db, day, min(day + DAY, now))
            recorded = day in earned or active > 0 or self.has_card_activity(db, day, now + 1)
            series.append({"day": day, "reward_minutes": earned.get(day, 0) if recorded else None,
                           "focus_seconds": active // 1000 if active else None})
        return series

    def snapshot(self, *, adapt=True):
        with self.transaction() as (db, now):
            if adapt:
                self.prepare_today(db, now)
            self.expire(db, now)
            start = day_start(now)
            credits = db.execute("SELECT coalesce(sum(remaining),0),coalesce(sum(CASE WHEN day=? THEN minutes ELSE 0 END),0) FROM credit", (start,)).fetchone()
            series = self.trends(db, now, start)
            regular = self.regular_total(db, start)
            sources = db.execute("SELECT source,trust,count(*) AS count,sum(duration)/1000 AS logged_seconds FROM event WHERE at>=? GROUP BY source,trust", (start,))
            tasks = db.execute("""
                SELECT p.id,p.minutes,e.id AS event_id,e.kind,e.at,
                    exists(SELECT 1 FROM credit c WHERE c.id='important:'||p.id) AS verified
                FROM task_plan p LEFT JOIN event e ON e.id=(SELECT id FROM event
                    WHERE task=p.id AND at>=p.planned ORDER BY at DESC,kind DESC,id LIMIT 1)
                ORDER BY p.planned DESC LIMIT 50
                """)
            return {"balance": credits[0], "earned_today": credits[1], "cap": self.daily_cap,
                    "day": start, "regular_today": regular, "bonus_today": credits[1] - regular,
                    "daily_rule": self.rule_for(db, start).view(), "trends": series,
                    "expiries": [tuple(row) for row in db.execute("SELECT expires,sum(remaining) FROM credit WHERE remaining>0 GROUP BY expires")],
                    "focus_seconds": series[-1]["focus_seconds"] or 0,
                    "sources": [dict(row) for row in sources], "tasks": [dict(row) for row in tasks],
                    "active": [dict(row) for row in db.execute("SELECT id,target,minutes,issued,until FROM redemption WHERE until>? AND target NOT IN ('windows_quota','curbox_mobile')", (now,))],
                    "audit": [dict(row) for row in db.execute("SELECT * FROM audit ORDER BY sequence DESC LIMIT 40")]}
