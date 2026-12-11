"""Normalize external sources. Identifiers enter the ledger hashed, and content is discarded."""
from contextlib import closing
from datetime import date, datetime
from http.client import HTTPConnection, HTTPException
import json
from pathlib import Path
import re
import sqlite3
from urllib.parse import urlencode
from urllib.request import Request

from ledger import DAY, LIFETIME, Event, day_start, iso_ms, now_ms


class AnkiConnectError(OSError):
    pass


def anki_rpc(method, params=None):
    request = {"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}}
    try:
        with closing(HTTPConnection("127.0.0.1", 8765, timeout=3)) as connection:
            connection.request("POST", "/api/v1", json.dumps(request), {"Content-Type": "application/json"})
            with connection.getresponse() as response:
                if response.status != 200:
                    raise AnkiConnectError("AnkiConnect 请求失败")
                reply = json.load(response)
        if reply.get("error") or "result" not in reply:
            raise AnkiConnectError("AnkiConnect 未提供所需的只读接口")
        return reply["result"]
    except (HTTPException, ValueError) as error:
        raise AnkiConnectError("AnkiConnect 响应异常") from error


def active_anki_profile(profile_root, call=anki_rpc):
    profile = call("profiles.getActive")
    name = profile.get("name") if profile else None
    if not name or name in {".", ".."} or any(char in name for char in "/\\:"):
        return None
    path = profile_root / name / "collection.anki2"
    return path if path.is_file() else None


def latest_anki_profile(profile_root):
    try:
        active = active_anki_profile(profile_root)
        if active:
            return active
    except OSError:
        pass
    latest, selected = 0, None
    for path in profile_root.glob("*/collection.anki2"):
        try:
            with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
                reviewed_at = db.execute("SELECT max(id) FROM revlog WHERE ease BETWEEN 1 AND 4").fetchone()[0]
            if reviewed_at and reviewed_at > latest:
                latest, selected = reviewed_at, path
        except sqlite3.Error:
            continue
    return selected


def anki_events(path: Path, until=None):
    until = now_ms() if until is None else until
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        rows = db.execute("""
            SELECT id,time FROM revlog WHERE id>? AND id<=? AND ease BETWEEN 1 AND 4
            AND type IN (0,1,2,3) AND time>0 ORDER BY id
            """, (day_start(until) - LIFETIME, until))
        for reviewed_at, elapsed in rows:
            # Anki measures answer time and may already cap it. Count at most 60s per answer.
            yield Event("anki", str(reviewed_at), "review", reviewed_at, min(elapsed, 60_000))


def live_anki_events(path, profile_root, until, call):
    earliest = day_start(until) - LIFETIME
    records = []
    for row in anki_pages(path, profile_root, call, "reviews.list", "items",
                          {"afterId": str(earliest), "includeManual": False, "limit": 200}):
        reviewed_at, elapsed = int(row["id"]), row["elapsedMs"]
        if (earliest < reviewed_at <= until and elapsed > 0 and row["rating"] is not None
                and row["kind"] in {"learning", "review", "relearning", "filtered"}):
            records.append(Event("anki", str(reviewed_at), "review", reviewed_at, min(elapsed, 60_000)))
    return records


def anki_pages(path, profile_root, call, method, field, params):
    if active_anki_profile(profile_root, call) != path:
        raise AnkiConnectError("当前 Anki 配置与奖励来源不同")
    entries, seen = [], set()
    while True:
        page = call(method, params)
        entries.extend(page[field])
        cursor = page["nextCursor"]
        if cursor is None:
            break
        if cursor in seen:
            raise AnkiConnectError("AnkiConnect 返回了重复游标")
        seen.add(cursor)
        params = {**params, "cursor": cursor}
    if active_anki_profile(profile_root, call) != path:
        raise AnkiConnectError("读取期间切换了 Anki 配置")
    return entries


def current_anki_events(path, profile_root, until=None, call=anki_rpc):
    until = now_ms() if until is None else until
    if profile_root and path.parent.parent == profile_root:
        try:
            return live_anki_events(path, profile_root, until, call)
        except OSError:
            pass
    return list(anki_events(path, until))


def anki_card_events(path, profile_root, until=None, call=anki_rpc):
    until = now_ms() if until is None else until
    earliest = day_start(until) - LIFETIME
    ids = None
    if profile_root and path.parent.parent == profile_root:
        try:
            # Anki's own day can start later than midnight. UTC bounds below apply our calendar.
            ids = anki_pages(path, profile_root, call, "cards.search", "ids", {"query": "added:9", "limit": 200})
        except OSError:
            pass
    if ids is None:
        with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
            ids = [row[0] for row in db.execute("SELECT id FROM cards WHERE id>=? AND id<=?", (earliest, until))]
    return [Event("anki_cards", str(at), "card_created", at) for at in map(int, ids) if earliest <= at <= until]


def macro_events(lines, pattern=None):
    """Recognize completed intervals or pair start/end events from an existing export."""
    parser = re.compile(pattern) if pattern else None
    groups = parser.groupindex.keys() if parser else set()
    paired = {"phase", "time"} <= groups
    if parser and not paired and not {"start", "end"} <= groups:
        raise ValueError("日志表达式需要 start/end 或 phase/time 命名分组")
    starts = {}
    for line in lines:
        if parser:
            match = parser.fullmatch(line.strip())
            if not match:
                continue
            row = match.groupdict()
            if paired:
                session = row.get("session") or ""
                timestamp = iso_ms(row["time"])
                if row["phase"] == "start":
                    starts[session] = timestamp
                    continue
                if row["phase"] != "end" or session not in starts:
                    continue
                start, end = starts.pop(session), timestamp
            else:
                start, end = (iso_ms(row[field]) for field in ("start", "end"))
        else:
            if not line.strip():
                continue
            row = json.loads(line)
            if row.get("type") != "focus_completed":
                continue
            start, end = (iso_ms(row[field]) for field in ("start", "end"))
        if end <= start:
            raise ValueError("专注结束时间必须晚于开始时间")
        yield Event("macrodroid", f"{start}:{end}", "focus", end, end - start)


def todoist_request(path, token, params=None):
    from urllib.request import HTTPRedirectHandler, build_opener

    class RefuseRedirect(HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    url = "https://api.todoist.com/api/v1/" + path
    data = None
    if path == "sync":
        data = urlencode(params).encode()
    elif params:
        url += "?" + urlencode(params)
    request = Request(url, data=data, headers={"Authorization": f"Bearer {token}"})
    with build_opener(RefuseRedirect).open(request, timeout=15) as response:
        return json.load(response)


def todoist_events(token, until=None, fetch=todoist_request):
    until = now_ms() if until is None else until
    identity = str(fetch("sync", token, {"sync_token": "*", "resource_types": '["user"]'})["user"]["id"])
    cursor = None
    seen = set()
    for _ in range(20):
        params = {"object_event_types": '["item:completed","item:uncompleted"]',
                  "initiator_id": identity, "limit": 100}
        if cursor:
            params["cursor"] = cursor
        page = fetch("activities", token, params)
        oldest = until
        for row in page["results"]:
            occurred = iso_ms(row["event_date"])
            oldest = min(oldest, occurred)
            if str(row.get("initiator_id")) != identity or row.get("object_type") != "item":
                continue
            kind = {"completed": "completed", "uncompleted": "reopened"}.get(row.get("event_type"))
            if kind and occurred >= day_start(until) - LIFETIME:
                yield Event("todoist", str(row["id"]), kind, occurred, task=str(row["object_id"]))
        cursor = page.get("next_cursor")
        if not cursor:
            return
        if cursor in seen:
            raise RuntimeError("Todoist 活动分页出现重复游标")
        seen.add(cursor)
        if oldest < day_start(until) - LIFETIME:
            return
    raise RuntimeError("Todoist 活动超过本次读取上限")


def aict_events(rows):
    for row in rows:
        if row["kind"] not in {"app", "site"} or row["knownTicks"] <= 0:
            continue
        zone = {"Asia/Shanghai": "+08:00", "China Standard Time": "+08:00", "UTC": "+00:00"}[row["zone"]]
        at = iso_ms(date.fromisoformat(row["day"]).isoformat() + "T00:00:00" + zone)
        identifier = f'{row["day"]}:{row["zone"]}:{row["kind"]}:{row["target"]}'
        yield Event("aict", identifier, "usage", at, min(DAY, row["knownTicks"] // 10_000))


def study_viewing_events(rows, device):
    for row in rows:
        start, end = row["startMs"], row["endMs"]
        if type(start) is not int or type(end) is not int or not 0 < start < end:
            raise ValueError("学习视频播放区间无效")
        yield Event("aict_study", f"{device}:{start}:{end}", "focus", end, end - start, device)
