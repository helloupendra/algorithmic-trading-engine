#!/usr/bin/env python3
"""
Copies each finished trading day of market data (and the live runs' minute-by-
minute P&L) to Google Drive, proves the copy, and only then (when asked) frees
the server's disk.

Why: the owner wants every tick kept for analysis, and the server's 40 GB disk
took about 6 GB a day once Dhan's full feed and chain were recorded
(2026-09-15). Drive is cheap cold storage; the database keeps the recent days
that live screens and backtests read.

For every (table, day) not yet archived:
  1. count the day's rows in the database;
  2. stream them as CSV through gzip straight to Drive (`rclone rcat`), with
     no copy on the server's disk, hashing the bytes on the way;
  3. prove the upload: Drive's MD5 must equal ours, and reading the file back
     must give the same number of rows;
  4. record the result in a manifest (on the server and on Drive).

Nothing is deleted unless `--drop-older-than N` is given, and then only days
whose every table is in the manifest as verified, and only the tables in
ARCHIVE_DROP_TABLES (the raw ticks, by default).

A day is the UTC date, which is also the IST trading date: NSE (03:45-10:00
UTC) and MCX (03:30-18:25 UTC) both sit inside one UTC day. A day is archived
only once it is over in UTC (05:30 IST the next morning), so nothing still
being written is ever copied.

The daily database backup (scripts/backup-db-to-drive.sh) leans on this: from
2 Dec 2026 it carries the option chain only from the first day this archive does
not hold, proved (--first-unarchived: verified here, the database's rows for the
day still equal the archived ones, and the file is on Drive at its size),
instead of all of it every day. On
2 Dec that was 2.3 GB of a 4.9 GB backup, copied whole every morning although
every closed day of it was already here. A restore loads the days before that
from here (--restore-before).

Usage (on the server, from the repository root):
  scripts/archive_to_drive.py                         # archive every closed day
  scripts/archive_to_drive.py --day 2026-09-15        # one day
  scripts/archive_to_drive.py --dry-run               # what would be done
  scripts/archive_to_drive.py --drop-older-than 14    # also free disk: days older than 14 days
  scripts/archive_to_drive.py --restore live_ticks 2026-09-15
  scripts/archive_to_drive.py --first-unarchived option_chain_snapshots   # "CapturedUtc 2026-12-02"
  scripts/archive_to_drive.py --restore-before option_chain_snapshots 2026-12-02
"""

from __future__ import annotations

import argparse
import csv
import gzip
import hashlib
import io
import json
import os
import subprocess
import sys
import time
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from typing import Dict, Iterable, List, Optional

REPO = Path(__file__).resolve().parent.parent
STATE = Path(os.environ.get("DESK_STATE_DIR", Path.home() / ".local" / "state" / "algotrading"))
MANIFEST = STATE / "archive-manifest.jsonl"

DB_CONTAINER = os.environ.get("ARCHIVE_DB_CONTAINER", "algotrading_db")
DB_USER = os.environ.get("ARCHIVE_DB_USER", "postgres")
DB_NAME = os.environ.get("ARCHIVE_DB_NAME", "algotrading")

#: rclone remote and folder. A remote made with scope drive.file can see only
#: the files it created, never the rest of the owner's Drive.
REMOTE = os.environ.get("ARCHIVE_REMOTE", "openfno-drive:openfno-archive")

#: Gentle with Drive's API. Without our own OAuth client, rclone shares Google's
#: per-minute query quota with every rclone user, and on 2026-09-15 uploads hit
#: "Quota exceeded ... Requests per minute" (403). Few requests a second, and
#: many low-level retries, turn that from a failed file into a slow one.
RCLONE_FLAGS = ["--tpslimit", "2", "--retries", "5", "--low-level-retries", "30"]

#: Whole-file attempts before a (table, day) is reported failed; the next run tries again.
ATTEMPTS = int(os.environ.get("ARCHIVE_ATTEMPTS", "3"))
RETRY_WAIT_SECONDS = int(os.environ.get("ARCHIVE_RETRY_WAIT_SECONDS", "90"))

#: What is archived, and the column that places a row in a day.
#: market_ticks is not here: it is a second copy of every live tick (same rows,
#: same columns, written by MarketTickBatchWriterService), and one copy on
#: Drive is enough.
#: run_pnl_minutes is each live run's P&L at every minute (from 2026-09-28).
#: It is not market data, but it is the only record of what each run card
#: showed minute by minute, and the owner keeps every datum.
#: dhan_depth200_updates is the NIFTY future's 200-level order book (from
#: Dec 2026), recorded nowhere else.
#: option_contract_bars is the F&O stock-option contracts' minute bars with OI,
#: pulled from Dhan after each close (from Dec 2026): about 3.7 million rows a
#: trading day, the biggest table after the ticks.
#: dhan_global_bars is the US listings' minute bars from Dhan's global feed (from
#: Dec 2026), recorded at night and nowhere else; a US session falls inside one
#: UTC day.
#: dhan_trade_packets is every trade-bearing packet of the NIFTY future for the
#: footprint chart (from Dec 2026), recorded nowhere else: the live feed's ticks
#: are conflated and cannot rebuild it.
TABLES: Dict[str, str] = {
    "live_ticks": "ReceivedUtc",
    "option_chain_snapshots": "CapturedUtc",
    "live_bars": "BarStartUtc",
    "run_pnl_minutes": "AtUtc",
    "dhan_depth200_updates": "ReceivedUtc",
    "option_contract_bars": "BarStartUtc",
    "dhan_global_bars": "BarStartUtc",
    "dhan_trade_packets": "ReceivedUtc",
}

#: Tables that are TimescaleDB hypertables with one-day chunks, found by their
#: chunks and freed with drop_chunks; the rest with a DELETE of the day.
#: option_chain_snapshots became one on 31 Oct 2026 (scripts/compress_option_chain.py),
#: dhan_depth200_updates was created as one (migration DhanDepth200Updates), and so
#: were option_contract_bars (migration OptionContractBars), dhan_global_bars
#: (migration DhanGlobalStocks) and dhan_trade_packets (migration DhanTradePackets).
HYPERTABLES = {"live_ticks", "market_ticks", "option_chain_snapshots", "dhan_depth200_updates", "option_contract_bars",
               "dhan_global_bars", "dhan_trade_packets"}

#: What --drop-older-than frees, once a day is verified on Drive: the raw ticks
#: only, by default. The chain, the bars and the runs' P&L minutes stay on the
#: server, because the console reads them for any past day (the chain's As of,
#: straddle and IV history, a run's equity curve); compressed they are small.
DROP_TABLES = [t.strip() for t in os.environ.get("ARCHIVE_DROP_TABLES", "live_ticks,market_ticks").split(",") if t.strip()]

#: Tables whose older days can still fill in after the newest is archived: the
#: Dhan stock backfill (from 7 Dec 2026) writes five years of expired stock
#: options into option_contract_bars, oldest first, while the evening pull keeps
#: writing each new day. For these, every closed day with rows is counted each
#: run: a day not archived yet is archived, and a day that has gained rows since
#: its archive is archived again. The database backup leaves a day to this
#: archive only while its rows equal the archived ones, so without this one late
#: day would keep it, and every day after it, in each morning's backup.
RECOUNT_TABLES = [t.strip() for t in os.environ.get("ARCHIVE_RECOUNT_TABLES", "option_contract_bars").split(",") if t.strip()]


# ------------------------------------------------------------------- pure --

def closed_days(first: date, now_utc: datetime) -> List[date]:
    """Every day from `first` whose UTC day has ended."""
    last = now_utc.astimezone(timezone.utc).date() - timedelta(days=1)
    days, d = [], first
    while d <= last:
        days.append(d)
        d += timedelta(days=1)
    return days


def remote_path(remote: str, table: str, day: date) -> str:
    """openfno-archive/2026/09/15/live_ticks.csv.gz: a folder per year, month and day, one file per table."""
    return f"{remote.rstrip('/')}/{day:%Y}/{day:%m}/{day:%d}/{table}.csv.gz"


def verified_days(entries: Iterable[dict]) -> Dict[str, set]:
    """table -> the days the manifest records as verified."""
    result: Dict[str, set] = {}
    for e in entries:
        if e.get("verified") is True:
            result.setdefault(e["table"], set()).add(e["day"])
    return result


def droppable_days(candidates: Iterable[date], verified: Dict[str, set], tables: Iterable[str]) -> List[date]:
    """Days every archived table has verified on Drive; anything else is kept."""
    tables = list(tables)
    return [d for d in candidates if all(d.isoformat() in verified.get(t, set()) for t in tables)]


def verified_entries(entries: Iterable[dict], table: str) -> Dict[str, dict]:
    """day -> the manifest's latest verified entry for `table` on that day."""
    latest: Dict[str, dict] = {}
    for e in entries:
        if e.get("table") == table and e.get("verified") is True:
            latest[e["day"]] = e
    return latest


def drive_sizes(listing: Iterable[dict]) -> Dict[str, int]:
    """
    day -> file size, from `rclone lsjson -R` of the archive: paths like
    2026/09/15/option_chain_snapshots.csv.gz. Anything not under a year/month/day folder
    (recovery/, research/) is not a day.
    """
    sizes: Dict[str, int] = {}
    for f in listing:
        parts = str(f.get("Path", "")).split("/")
        if len(parts) != 4:
            continue
        try:
            day = date(int(parts[0]), int(parts[1]), int(parts[2]))
        except ValueError:
            continue
        sizes[day.isoformat()] = int(f.get("Size", -1))
    return sizes


def archived_days(entries: Iterable[dict], table: str, on_drive: Dict[str, int], in_db: Dict[str, int]) -> set:
    """
    The days of `table` a database dump may leave to this archive, each proved three ways:
      - verified in the manifest (MD5 matched, every row read back);
      - the database holds exactly as many rows for it as were archived, so nothing came
        in for that day afterwards that only the dump would have carried;
      - unless it had no rows, found under the archive's present remote at the size the
        manifest recorded. The remote has moved before: 49 of the chain's days were
        archived to openfno-drive and copied to openfno-new later, and the manifest
        still names the old one.
    """
    days = set()
    for day, e in verified_entries(entries, table).items():
        rows = int(e.get("rows") or 0)
        if in_db.get(day, 0) != rows:
            continue
        if rows == 0 or on_drive.get(day) == int(e.get("bytes") or 0):
            days.add(day)
    return days


def days_to_archive(in_db: Dict[str, int], entries: Iterable[dict], table: str) -> List[date]:
    """
    For a table in RECOUNT_TABLES: the closed days with rows that are not archived,
    or that hold more rows than their archive, oldest first. A day with fewer rows
    than its archive is left alone: Drive keeps the fuller copy.
    """
    latest = verified_entries(entries, table)
    out = []
    for day, rows in sorted(in_db.items()):
        entry = latest.get(day)
        if rows > 0 and (entry is None or rows > int(entry.get("rows") or 0)):
            out.append(date.fromisoformat(day))
    return out


def first_unarchived(days: Iterable[date], archived: set, today: date) -> date:
    """
    The first day a database dump must still carry for a table this archive holds: the
    earliest closed day with rows that is not archived (archived_days), else today, whose UTC
    day is still being written. Every day before it is on Drive, proved; a day that failed
    keeps it, and everything after it, in the dump.
    """
    for d in sorted(days):
        if d >= today:
            break
        if d.isoformat() not in archived:
            return d
    return today


def days_to_restore(entries: Iterable[dict], table: str, before: date) -> Dict[date, int]:
    """The days of `table` verified on Drive with rows, before `before`: day -> rows, oldest first."""
    days = {date.fromisoformat(d): int(e.get("rows") or 0) for d, e in verified_entries(entries, table).items()}
    return {d: rows for d, rows in sorted(days.items()) if rows > 0 and d < before}


def copy_columns(header: str) -> str:
    """
    An archived CSV's header as a quoted column list for COPY: the file's columns go into
    the columns of those names, and one added to the table since the day was archived takes
    its default, instead of a load that fails on the count or puts values in the wrong place.
    """
    names = next(csv.reader([header.rstrip("\r\n")]))
    return ", ".join('"' + name.replace('"', '""') + '"' for name in names)


def count_csv_rows(stream: io.BufferedIOBase) -> int:
    """Data rows in a gzipped CSV with a header, reading quoted newlines correctly."""
    with gzip.open(stream, mode="rt", newline="", encoding="utf-8") as text:
        reader = csv.reader(text)
        next(reader, None)
        return sum(1 for _ in reader)


# --------------------------------------------------------------- side effects --

def psql(sql: str) -> str:
    out = subprocess.run(
        ["docker", "exec", DB_CONTAINER, "psql", "-U", DB_USER, "-d", DB_NAME, "-At", "-c", sql],
        capture_output=True, text=True,
    )
    if out.returncode != 0:
        raise RuntimeError(f"psql failed: {out.stderr.strip()}")
    return out.stdout.strip()


def day_bounds(day: date) -> tuple:
    start = datetime(day.year, day.month, day.day, tzinfo=timezone.utc)
    return start.isoformat(), (start + timedelta(days=1)).isoformat()


def read_manifest() -> List[dict]:
    if not MANIFEST.exists():
        return []
    return [json.loads(line) for line in MANIFEST.read_text().splitlines() if line.strip()]


def append_manifest(entry: dict) -> None:
    STATE.mkdir(parents=True, exist_ok=True)
    with MANIFEST.open("a") as f:
        f.write(json.dumps(entry, sort_keys=True) + "\n")


def rclone(*args: str, stdin=None, capture=True) -> subprocess.CompletedProcess:
    return subprocess.run(["rclone", *RCLONE_FLAGS, *args], input=stdin, capture_output=capture, text=True)


def say(message: str) -> None:
    print(f"{datetime.now():%H:%M:%S}  {message}", flush=True)


def days_with_rows(table: str, column: str, done: set, since: Optional[str], now_utc: datetime) -> List[date]:
    """
    The closed days on which `table` has rows.

    Asked of each table, not derived from one: the option chain recording began
    days before the oldest tick on the server, and a stray bar stamped
    1980-01-01 in live_bars must not turn the job into forty-six years of
    empty days. After the first run only the days since the newest verified
    one (less three, for safety) are looked at, so the nightly scan stays small.
    """
    if since:
        lower = since
    elif done:
        lower = (max(date.fromisoformat(d) for d in done) - timedelta(days=3)).isoformat()
    else:
        lower = None
    if table in HYPERTABLES:
        where = f"and range_start >= '{lower}'::timestamptz - interval '1 day'" if lower else ""
        sql = (f"select distinct (range_start at time zone 'UTC')::date from timescaledb_information.chunks "
               f"where hypertable_name = '{table}' {where} order by 1")
    else:
        where = f"""where "{column}" >= '{lower}'""" if lower else ""
        sql = f"""select distinct ("{column}" at time zone 'UTC')::date from {table} {where} order by 1"""
    today = now_utc.astimezone(timezone.utc).date()
    return [d for d in (date.fromisoformat(x) for x in psql(sql).split()) if d < today]


def archive_one(table: str, column: str, day: date, dry_run: bool) -> Optional[dict]:
    lo, hi = day_bounds(day)
    where = f'"{column}" >= \'{lo}\' and "{column}" < \'{hi}\''
    rows = int(psql(f'select count(*) from {table} where {where}') or 0)
    target = remote_path(REMOTE, table, day)
    if rows == 0:
        say(f"{table} {day}: no rows, nothing to archive")
        entry = {"table": table, "day": day.isoformat(), "rows": 0, "bytes": 0, "md5": None,
                 "remote": None, "verified": True, "archived_utc": datetime.now(timezone.utc).isoformat()}
        if not dry_run:
            append_manifest(entry)
        return entry
    if dry_run:
        say(f"{table} {day}: would archive {rows:,} rows to {target}")
        return None

    say(f"{table} {day}: archiving {rows:,} rows to {target}")
    copy = subprocess.Popen(
        ["docker", "exec", DB_CONTAINER, "psql", "-U", DB_USER, "-d", DB_NAME, "-c",
         f'COPY (select * from {table} where {where} order by "{column}") TO STDOUT WITH (FORMAT csv, HEADER)'],
        stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )
    upload = subprocess.Popen(
        ["rclone", *RCLONE_FLAGS, "rcat", "--drive-chunk-size", "64M", target],
        stdin=subprocess.PIPE, stderr=subprocess.PIPE,
    )

    md5 = hashlib.md5()
    size = 0

    class Tee(io.RawIOBase):
        def writable(self):
            return True

        def write(self, b):
            nonlocal size
            md5.update(b)
            size += len(b)
            upload.stdin.write(b)
            return len(b)

    buffered = io.BufferedWriter(Tee(), buffer_size=1 << 20)
    # GzipFile does not close or flush the file it writes to: without the
    # explicit flush the gzip trailer would sit in the buffer and never upload.
    with gzip.GzipFile(fileobj=buffered, mode="wb", compresslevel=6) as gz:
        for block in iter(lambda: copy.stdout.read(1 << 20), b""):
            gz.write(block)
    buffered.flush()
    upload.stdin.close()
    copy_err = copy.stderr.read().decode(errors="replace")
    if copy.wait() != 0:
        upload.wait()
        raise RuntimeError(f"{table} {day}: export failed: {copy_err.strip()}")
    up_err = upload.stderr.read().decode(errors="replace")
    if upload.wait() != 0:
        raise RuntimeError(f"{table} {day}: upload failed: {up_err.strip()}")

    # Proof 1: the bytes Drive holds are the bytes we sent.
    remote_md5 = (rclone("md5sum", target).stdout.split() or [""])[0]
    # Proof 2: the file reads back as a CSV with every row.
    reader = subprocess.Popen(["rclone", *RCLONE_FLAGS, "cat", target], stdout=subprocess.PIPE)
    read_back = count_csv_rows(reader.stdout)
    reader.wait()

    verified = remote_md5 == md5.hexdigest() and read_back == rows
    entry = {"table": table, "day": day.isoformat(), "rows": rows, "rows_read_back": read_back, "bytes": size,
             "md5": md5.hexdigest(), "remote_md5": remote_md5, "remote": target, "verified": verified,
             "archived_utc": datetime.now(timezone.utc).isoformat()}
    append_manifest(entry)
    say(f"{table} {day}: {size / 1e6:,.1f} MB, md5 {'matches' if remote_md5 == md5.hexdigest() else 'DIFFERS'}, "
        f"{read_back:,}/{rows:,} rows read back -> {'VERIFIED' if verified else 'NOT VERIFIED'}")
    return entry


def retire_market_ticks(live_ticks_verified: set) -> None:
    """
    Drops what is left of the legacy market_ticks copy, one closed day at a time.

    The API stopped writing it on 2026-09-15: it was a second copy of every
    live tick, and compared row by row every one of its rows for 09-09 to 09-14
    was in live_ticks (which also keeps the vendor key and the rows the copy's
    writer dropped). A day is dropped only once live_ticks for it is verified on
    Drive and holds at least as many rows, so nothing is lost if the copy ever
    had something the live table did not.
    """
    days = psql("select distinct (range_start at time zone 'UTC')::date from timescaledb_information.chunks "
                "where hypertable_name = 'market_ticks' order by 1").split()
    for text in days:
        if text not in live_ticks_verified:
            continue
        lo, hi = day_bounds(date.fromisoformat(text))
        market = int(psql(f'select count(*) from market_ticks where "ReceivedUtc" >= \'{lo}\' and "ReceivedUtc" < \'{hi}\'') or 0)
        live = int(psql(f'select count(*) from live_ticks where "ReceivedUtc" >= \'{lo}\' and "ReceivedUtc" < \'{hi}\'') or 0)
        if market > live:
            say(f"market_ticks {text}: keeping it, it has {market:,} rows and live_ticks {live:,}")
            continue
        psql(f"select count(*) from drop_chunks('market_ticks', older_than => '{hi}'::timestamptz, newer_than => '{lo}'::timestamptz)")
        say(f"market_ticks {text}: dropped the legacy copy ({market:,} rows; live_ticks holds {live:,}, verified on Drive)")


def drop_local(days: List[date], dry_run: bool, tables: Iterable[str] = ()) -> None:
    tables = list(tables) or DROP_TABLES
    for day in days:
        lo, hi = day_bounds(day)
        for table in tables:
            column = TABLES.get(table, "ReceivedUtc")
            if table in HYPERTABLES:
                # A chunk is one UTC day, so dropping the chunks that end by the
                # day's end removes exactly the days up to it, never a later one.
                sql = f"select count(*) from drop_chunks('{table}', older_than => '{hi}'::timestamptz, newer_than => '{lo}'::timestamptz)"
            else:
                sql = f'delete from {table} where "{column}" >= \'{lo}\' and "{column}" < \'{hi}\''
            if dry_run:
                say(f"would free {table} {day}")
            else:
                psql(sql)
                say(f"freed {table} {day}")


def restore(table: str, day: date, expected: Optional[int] = None, skip_present: bool = False) -> bool:
    """
    Loads one archived day into its table. A day the table already holds rows for is
    refused (or, with skip_present, left as it is: False). With `expected`, the load must
    take exactly that many rows.
    """
    column = TABLES[table]
    lo, hi = day_bounds(day)
    present = int(psql(f'select count(*) from {table} where "{column}" >= \'{lo}\' and "{column}" < \'{hi}\'') or 0)
    if present:
        if skip_present:
            say(f"{table} {day}: already holds {present:,} rows; left as it is")
            return False
        raise SystemExit(f"{table} already holds {present:,} rows for {day}; refusing to load a second copy.")
    target = remote_path(REMOTE, table, day)
    say(f"restoring {target} into {table}")
    cat = subprocess.Popen(["rclone", *RCLONE_FLAGS, "cat", target], stdout=subprocess.PIPE)
    with gzip.open(cat.stdout, mode="rb") as gz:
        header = gz.readline()
        if not header.strip():
            cat.kill()
            cat.wait()
            raise SystemExit(f"nothing could be read from {target}")
        load = subprocess.Popen(
            ["docker", "exec", "-i", DB_CONTAINER, "psql", "-U", DB_USER, "-d", DB_NAME, "-v", "ON_ERROR_STOP=1", "-c",
             f"COPY {table} ({copy_columns(header.decode('utf-8'))}) FROM STDIN WITH (FORMAT csv, HEADER)"],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        )
        try:
            load.stdin.write(header)
            for block in iter(lambda: gz.read(1 << 20), b""):
                load.stdin.write(block)
        except BrokenPipeError:  # psql stopped (its error is on stderr): the checks below report it
            cat.kill()
    try:
        load.stdin.close()
    except BrokenPipeError:
        pass
    answer = load.stdout.read().decode(errors="replace").strip()
    if load.wait() != 0 or cat.wait() != 0:
        raise SystemExit(f"restore of {table} {day} failed")
    took = int(answer.split()[-1]) if answer.startswith("COPY ") else None
    if expected is not None and took != expected:
        # The day held no rows before this load (checked above), so what is there now came
        # from it: taken back, a second run loads the day again instead of passing it as present.
        psql(f'delete from {table} where "{column}" >= \'{lo}\' and "{column}" < \'{hi}\'')
        raise SystemExit(f"{table} {day}: the load took {took} row(s) of the archive's {expected:,}; "
                         "they were taken back out")
    say(f"restored {table} {day}" + (f": {took:,} rows" if took is not None else ""))
    return True


def read_remote_manifest() -> List[dict]:
    """The manifest's copy on Drive (a new server has none of its own); [] when it cannot be read."""
    out = rclone("cat", f"{REMOTE.rstrip('/')}/manifest.jsonl")
    if out.returncode != 0:
        say(f"cannot read the manifest on {REMOTE}: {out.stderr.strip()[:200]}")
        return []
    return [json.loads(line) for line in out.stdout.splitlines() if line.strip()]


def rows_by_day(table: str, column: str, before: date) -> Dict[str, int]:
    """day -> rows of `table` on each UTC day before `before` (27 s for the chain's 53 days, 2 Dec 2026)."""
    out = psql(f"""select ("{column}" at time zone 'UTC')::date, count(*) from {table} """
               f"""where "{column}" < '{before.isoformat()} 00:00:00+00' group by 1 order by 1""")
    counts: Dict[str, int] = {}
    for line in out.splitlines():
        day, _, n = line.partition("|")
        if day.strip():
            counts[day.strip()] = int(n)
    return counts


def list_drive(table: str) -> Dict[str, int]:
    """day -> size of every archived file of `table` under the present remote, in one listing."""
    out = rclone("lsjson", "-R", "--files-only", "--fast-list", "--include", f"/*/*/*/{table}.csv.gz", REMOTE)
    if out.returncode != 0:
        raise RuntimeError(f"cannot list {REMOTE}: {out.stderr.strip()[:200]}")
    return drive_sizes(json.loads(out.stdout or "[]"))


def reset_identity(table: str) -> None:
    """
    After rows came in with their own ids, the next id the table gives is past them.
    A table without an "Id" column (dhan_depth200_updates is keyed by instrument,
    time, side and sequence, dhan_trade_packets by instrument, time and sequence)
    has no sequence to move.
    """
    sequence = psql(f"select pg_get_serial_sequence('{table}', 'Id') from information_schema.columns "
                    f"where table_schema = 'public' and table_name = '{table}' and column_name = 'Id'")
    if sequence:
        psql(f"select setval('{sequence}', (select coalesce(max(\"Id\"), 0) from {table}) + 1, false)")


def restore_before(table: str, before: date) -> int:
    """
    Every day of `table` the archive holds verified before `before`, loaded: what a database
    backup made with migrate-db.sh dump --leave-archived leaves to this archive. Days the
    table already holds are left as they are, so a second run after a failure carries on.
    Returns the number of days that failed.
    """
    # Both copies: this server's (it may be newer than the last upload) and Drive's
    # (all there is on a new server); a day's latest verified entry wins.
    entries = read_remote_manifest() + read_manifest()
    if not entries:
        raise SystemExit(f"no archive manifest here or on {REMOTE}: nothing says which days are archived")
    days = days_to_restore(entries, table, before)
    say(f"{table}: {len(days)} archived day(s) before {before} to load from {REMOTE}")
    failures = 0
    for day, rows in days.items():
        try:
            restore(table, day, expected=rows, skip_present=True)
        except (Exception, SystemExit) as ex:  # one failed day must not stop the rest
            failures += 1
            say(f"FAILED {table} {day}: {str(ex)[:300]}")
    reset_identity(table)
    say(f"{table}: {len(days) - failures} of {len(days)} archived day(s) in place, {failures} failed")
    return failures


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--day", help="archive only this UTC/IST date (YYYY-MM-DD)")
    parser.add_argument("--since", help="first day to consider (default: the oldest tick in the database)")
    parser.add_argument("--drop-older-than", type=int, metavar="DAYS",
                        help="after archiving, free days older than DAYS that are verified on Drive")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--restore", nargs=2, metavar=("TABLE", "DAY"))
    parser.add_argument("--first-unarchived", metavar="TABLE",
                        help='print "COLUMN DAY": every closed day of TABLE before DAY is verified on Drive')
    parser.add_argument("--restore-before", nargs=2, metavar=("TABLE", "DAY"),
                        help="load every archived day of TABLE before DAY (after a restore of a backup that left them out)")
    args = parser.parse_args(argv)

    if args.restore:
        restore(args.restore[0], date.fromisoformat(args.restore[1]))
        return 0

    if args.first_unarchived:
        table = args.first_unarchived
        if table not in TABLES:
            parser.error(f"{table} is not archived here (archived: {', '.join(TABLES)})")
        today = datetime.now(timezone.utc).date()
        try:
            in_db = rows_by_day(table, TABLES[table], today)
            days = [date.fromisoformat(d) for d in in_db]
            archived = archived_days(read_manifest(), table, list_drive(table), in_db)
        except (RuntimeError, ValueError) as ex:  # the caller then keeps the whole table
            print(f"cannot tell which days of {table} are archived: {ex}", file=sys.stderr)
            return 2
        print(f"{TABLES[table]} {first_unarchived(days, archived, today).isoformat()}")
        return 0

    if args.restore_before:
        table = args.restore_before[0]
        if table not in TABLES:
            parser.error(f"{table} is not archived here (archived: {', '.join(TABLES)})")
        return 1 if restore_before(table, date.fromisoformat(args.restore_before[1])) else 0

    reach = rclone("mkdir", REMOTE)
    if reach.returncode != 0:
        say(f"rclone cannot reach {REMOTE}: {reach.stderr.strip()[:200]} (set up the rclone remote first)")
        return 2

    now = datetime.now(timezone.utc)
    if args.day:
        days = [date.fromisoformat(args.day)]
        if days[0] >= now.date():
            say(f"{days[0]} is not over yet in UTC; it can be archived after 05:30 IST tomorrow")
            return 2
    else:
        days = None

    entries = read_manifest()
    done = verified_days(entries)
    work = []  # (day, table, column), oldest day first
    for table, column in TABLES.items():
        if days is None and args.since is None and table in RECOUNT_TABLES:
            work += [(day, table, column) for day in days_to_archive(rows_by_day(table, column, now.date()), entries, table)]
            continue
        table_days = days if days is not None else days_with_rows(table, column, done.get(table, set()), args.since, now)
        work += [(day, table, column) for day in table_days if day.isoformat() not in done.get(table, set())]
    work.sort()

    failures = 0
    for day, table, column in work:
        for attempt in range(1, ATTEMPTS + 1):
            try:
                entry = archive_one(table, column, day, args.dry_run)
                if entry is None or entry["verified"]:
                    break
                problem = "not verified"
            except Exception as ex:  # one failed day must not stop the rest
                problem = str(ex)
            if attempt == ATTEMPTS:
                failures += 1
                say(f"FAILED {table} {day} after {ATTEMPTS} attempt(s): {problem[:300]}")
            else:
                say(f"retrying {table} {day} in {RETRY_WAIT_SECONDS}s (attempt {attempt} of {ATTEMPTS}): {problem[:200]}")
                time.sleep(RETRY_WAIT_SECONDS)

    if not args.dry_run and MANIFEST.exists():
        rclone("copyto", str(MANIFEST), f"{REMOTE.rstrip('/')}/manifest.jsonl")

    if not args.dry_run:
        retire_market_ticks(verified_days(read_manifest()).get("live_ticks", set()))

    if args.drop_older_than is not None:
        cutoff = now.date() - timedelta(days=args.drop_older_than)
        candidates = sorted({d for t, c in list(TABLES.items()) + [("market_ticks", "ReceivedUtc")]
                             for d in days_with_rows(t, c, set(), None, now) if d < cutoff})
        verified = verified_days(read_manifest())
        # A table with no rows on a day has nothing to lose there: count it as done.
        for d in candidates:
            lo, hi = day_bounds(d)
            for t, c in TABLES.items():
                if d.isoformat() not in verified.get(t, set()) and \
                        int(psql(f'select count(*) from {t} where "{c}" >= \'{lo}\' and "{c}" < \'{hi}\'') or 0) == 0:
                    verified.setdefault(t, set()).add(d.isoformat())
        keep = droppable_days(candidates, verified, TABLES)
        skipped = sorted(set(candidates) - set(keep))
        if skipped:
            say(f"keeping {len(skipped)} day(s) not verified on Drive: {', '.join(map(str, skipped))}")
        drop_local(keep, args.dry_run)

    say(f"done: {failures} failure(s)")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
