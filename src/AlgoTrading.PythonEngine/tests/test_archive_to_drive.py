"""
The rules that decide what is copied to Drive and what may be freed.

A day is copied only once it is over, and freed only when every archived table
is verified on Drive; the gzipped CSV is read back with quoted newlines intact.
The streaming, Drive and database sides were exercised on a real day on
2026-09-15 (168,327 ticks archived, MD5 matched, restored into a scratch
database with an identical content hash).
"""

import gzip
import io
import os
import sys
import unittest
from datetime import date, datetime, timezone
from unittest import mock

import _bootstrap  # noqa: F401

SCRIPTS_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", "..", "scripts"))
if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import archive_to_drive as ad  # noqa: E402


class ArchiveRuleTests(unittest.TestCase):
    def test_only_days_over_in_utc_are_closed(self):
        # 04:00 IST on the 16th is still the 15th in UTC: the 15th is not closed.
        early = datetime(2026, 9, 15, 22, 30, tzinfo=timezone.utc)
        self.assertEqual([date(2026, 9, 13), date(2026, 9, 14)], ad.closed_days(date(2026, 9, 13), early))
        after = datetime(2026, 9, 16, 0, 30, tzinfo=timezone.utc)  # 06:00 IST
        self.assertEqual(date(2026, 9, 15), ad.closed_days(date(2026, 9, 13), after)[-1])

    def test_a_day_is_freed_only_when_every_table_is_verified(self):
        entries = [
            {"table": "live_ticks", "day": "2026-09-10", "verified": True},
            {"table": "option_chain_snapshots", "day": "2026-09-10", "verified": True},
            {"table": "live_bars", "day": "2026-09-10", "verified": True},
            {"table": "run_pnl_minutes", "day": "2026-09-10", "verified": True},
            {"table": "dhan_depth200_updates", "day": "2026-09-10", "verified": True},
            {"table": "option_contract_bars", "day": "2026-09-10", "verified": True},
            {"table": "dhan_global_bars", "day": "2026-09-10", "verified": True},
            {"table": "dhan_trade_packets", "day": "2026-09-10", "verified": True},
            {"table": "live_ticks", "day": "2026-09-11", "verified": True},
            {"table": "option_chain_snapshots", "day": "2026-09-11", "verified": False},
            {"table": "live_bars", "day": "2026-09-11", "verified": True},
            {"table": "run_pnl_minutes", "day": "2026-09-11", "verified": True},
            {"table": "dhan_depth200_updates", "day": "2026-09-11", "verified": True},
            {"table": "option_contract_bars", "day": "2026-09-11", "verified": True},
            {"table": "dhan_global_bars", "day": "2026-09-11", "verified": True},
            {"table": "dhan_trade_packets", "day": "2026-09-11", "verified": True},
        ]
        verified = ad.verified_days(entries)
        self.assertEqual([date(2026, 9, 10)],
                         ad.droppable_days([date(2026, 9, 10), date(2026, 9, 11), date(2026, 9, 12)], verified, ad.TABLES))

    def test_the_live_runs_pnl_minutes_are_archived_by_their_minute(self):
        # Every datum is kept (owner's rule): the run P&L minutes go to Drive
        # with the market data, placed in a day by the minute they record.
        self.assertEqual("AtUtc", ad.TABLES["run_pnl_minutes"])
        # A plain table: a verified day is freed with a DELETE of that day.
        self.assertNotIn("run_pnl_minutes", ad.HYPERTABLES)

    def test_the_stock_option_contract_bars_are_archived_a_day_at_a_time_and_kept_on_the_server(self):
        # A hypertable in one-day chunks, placed in a day by the bar's start.
        self.assertEqual("BarStartUtc", ad.TABLES["option_contract_bars"])
        self.assertIn("option_contract_bars", ad.HYPERTABLES)
        # Kept after archiving, like the chain: research reads past days.
        self.assertNotIn("option_contract_bars", ad.DROP_TABLES)
        sql = []
        now = datetime(2026, 12, 8, 0, 30, tzinfo=timezone.utc)
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or "2026-12-07\n2026-12-08"):
            days = ad.days_with_rows("option_contract_bars", "BarStartUtc", set(), None, now)
        self.assertEqual([date(2026, 12, 7)], days)  # the 8th is not over yet in UTC
        self.assertIn("timescaledb_information.chunks", sql[0])
        self.assertIn("hypertable_name = 'option_contract_bars'", sql[0])

    def test_a_day_whose_pnl_minutes_are_not_on_drive_is_kept(self):
        entries = [{"table": t, "day": "2026-09-29", "verified": True}
                   for t in ad.TABLES if t != "run_pnl_minutes"]
        verified = ad.verified_days(entries)
        self.assertEqual([], ad.droppable_days([date(2026, 9, 29)], verified, ad.TABLES))

    def test_freeing_a_day_of_pnl_minutes_deletes_that_utc_day_only(self):
        # Kept by default since 31 Oct 2026; freed only when ARCHIVE_DROP_TABLES names it.
        sql = []
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or "0"), \
                mock.patch.object(ad, "say"):
            ad.drop_local([date(2026, 9, 29)], dry_run=False, tables=["run_pnl_minutes"])
        statement = [q for q in sql if "run_pnl_minutes" in q]
        self.assertEqual(
            ['delete from run_pnl_minutes where "AtUtc" >= \'2026-09-29T00:00:00+00:00\' '
             'and "AtUtc" < \'2026-09-30T00:00:00+00:00\''],
            statement)

    def test_the_pnl_minutes_days_are_read_from_their_minute_column(self):
        sql = []
        now = datetime(2026, 9, 30, 0, 30, tzinfo=timezone.utc)  # 06:00 IST on the 30th
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or "2026-09-28\n2026-09-29\n2026-09-30"):
            days = ad.days_with_rows("run_pnl_minutes", "AtUtc", set(), None, now)
        self.assertEqual([date(2026, 9, 28), date(2026, 9, 29)], days)  # the 30th is not over yet
        self.assertEqual(['select distinct ("AtUtc" at time zone \'UTC\')::date from run_pnl_minutes  order by 1'], sql)

    def test_remote_path_is_a_folder_per_year_month_and_day(self):
        self.assertEqual("gd:openfno-archive/2026/09/15/live_ticks.csv.gz",
                         ad.remote_path("gd:openfno-archive/", "live_ticks", date(2026, 9, 15)))

    def test_rows_are_counted_with_quoted_newlines(self):
        raw = b'Id,RawPayload\n1,"{""a"":\n1}"\n2,plain\n'
        self.assertEqual(2, ad.count_csv_rows(io.BytesIO(gzip.compress(raw))))

    def test_the_200_level_depth_is_archived_a_day_at_a_time_and_kept_on_the_server(self):
        # Recorded nowhere else: every day goes to Drive, found by its one-day chunks,
        # and nothing frees it unless ARCHIVE_DROP_TABLES names it.
        self.assertEqual("ReceivedUtc", ad.TABLES["dhan_depth200_updates"])
        self.assertIn("dhan_depth200_updates", ad.HYPERTABLES)
        self.assertNotIn("dhan_depth200_updates", ad.DROP_TABLES)
        with mock.patch.object(ad, "psql", return_value="2026-12-07\n2026-12-08") as psql:
            days = ad.days_with_rows("dhan_depth200_updates", "ReceivedUtc", set(), None,
                                     datetime(2026, 12, 9, 1, 0, tzinfo=timezone.utc))
        self.assertEqual([date(2026, 12, 7), date(2026, 12, 8)], days)
        self.assertIn("hypertable_name = 'dhan_depth200_updates'", psql.call_args[0][0])

    def test_the_us_minute_bars_are_archived_a_day_at_a_time_and_kept_on_the_server(self):
        # Recorded at night and nowhere else: a US session falls inside one UTC day,
        # found by its one-day chunk, and nothing frees it unless ARCHIVE_DROP_TABLES names it.
        self.assertEqual("BarStartUtc", ad.TABLES["dhan_global_bars"])
        self.assertIn("dhan_global_bars", ad.HYPERTABLES)
        self.assertNotIn("dhan_global_bars", ad.DROP_TABLES)
        with mock.patch.object(ad, "psql", return_value="2026-12-03\n2026-12-04") as psql:
            days = ad.days_with_rows("dhan_global_bars", "BarStartUtc", set(), None,
                                     datetime(2026, 12, 5, 1, 0, tzinfo=timezone.utc))
        self.assertEqual([date(2026, 12, 3), date(2026, 12, 4)], days)
        self.assertIn("hypertable_name = 'dhan_global_bars'", psql.call_args[0][0])

    def test_the_future_trades_are_archived_a_day_at_a_time_and_kept_on_the_server(self):
        # The footprint's packets are recorded nowhere else (the live feed's ticks are
        # conflated): every day goes to Drive, found by its one-day chunks, and nothing
        # frees it unless ARCHIVE_DROP_TABLES names it.
        self.assertEqual("ReceivedUtc", ad.TABLES["dhan_trade_packets"])
        self.assertIn("dhan_trade_packets", ad.HYPERTABLES)
        self.assertNotIn("dhan_trade_packets", ad.DROP_TABLES)
        with mock.patch.object(ad, "psql", return_value="2026-12-08\n2026-12-09") as psql:
            days = ad.days_with_rows("dhan_trade_packets", "ReceivedUtc", set(), None,
                                     datetime(2026, 12, 10, 1, 0, tzinfo=timezone.utc))
        self.assertEqual([date(2026, 12, 8), date(2026, 12, 9)], days)
        self.assertIn("hypertable_name = 'dhan_trade_packets'", psql.call_args[0][0])

    def test_a_table_without_an_id_column_has_no_identity_to_reset(self):
        sql = []
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or ""):
            ad.reset_identity("dhan_depth200_updates")
        self.assertEqual(1, len(sql))                       # asked, found no sequence, moved nothing
        self.assertIn("column_name = 'Id'", sql[0])

    def test_market_ticks_is_freed_but_never_archived(self):
        # It is a second copy of live_ticks; one copy on Drive is enough.
        self.assertNotIn("market_ticks", ad.TABLES)
        self.assertIn("market_ticks", ad.HYPERTABLES)

    def test_freeing_a_day_drops_only_the_raw_ticks_by_default(self):
        # The console reads the chain, the bars and the runs' minutes for any past day: they stay.
        sql = []
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or "1"):
            ad.drop_local([date(2026, 9, 15)], dry_run=False)
        self.assertEqual(["live_ticks", "market_ticks"], ad.DROP_TABLES)
        self.assertEqual(2, len(sql))
        self.assertTrue(all("drop_chunks" in q for q in sql))
        self.assertFalse(any("option_chain_snapshots" in q or "live_bars" in q or "run_pnl_minutes" in q for q in sql))

    def test_tables_named_for_freeing_are_the_only_ones_freed(self):
        sql = []
        with mock.patch.object(ad, "psql", side_effect=lambda q: sql.append(q) or "1"):
            ad.drop_local([date(2026, 9, 15)], dry_run=False, tables=["option_chain_snapshots", "live_bars"])
        self.assertIn("drop_chunks('option_chain_snapshots'", sql[0])  # a hypertable since 31 Oct 2026
        self.assertIn('delete from live_bars where "BarStartUtc"', sql[1])


CHAIN = "option_chain_snapshots"


def entry(day, rows=100, size=5000, verified=True, table=CHAIN):
    return {"table": table, "day": day, "rows": rows, "bytes": size, "verified": verified}


class DumpLeavesArchivedDaysTests(unittest.TestCase):
    """
    The daily database dump (migrate-db.sh dump --leave-archived) leaves out the chain's
    days this archive holds, from 2 Dec 2026. A day may be left out only when it is proved
    on Drive; a restore loads them back.
    """

    def test_drive_listing_gives_the_size_of_each_days_file(self):
        listing = [
            {"Path": "2026/09/15/option_chain_snapshots.csv.gz", "Size": 47040839},
            {"Path": "2026/11/30/option_chain_snapshots.csv.gz", "Size": 3639991},
            {"Path": "recovery/x/option_chain_snapshots.csv.gz", "Size": 1},
            {"Path": "research/2026/09/15/option_chain_snapshots.csv.gz", "Size": 2},
        ]
        self.assertEqual({"2026-09-15": 47040839, "2026-11-30": 3639991}, ad.drive_sizes(listing))

    def test_a_day_counts_as_archived_only_when_verified_and_on_drive_at_its_size(self):
        entries = [
            entry("2026-11-24"),                                # verified, on Drive at its size
            entry("2026-11-25"),                                # verified, but Drive has another size
            entry("2026-11-26"),                                # verified, but not on this remote
            entry("2026-11-27", verified=False),                # failed
            entry("2026-11-28", rows=0, size=0),                # no rows: nothing to lose
            entry("2026-11-24", table="live_ticks"),            # another table
        ]
        on_drive = {"2026-11-24": 5000, "2026-11-25": 4999, "2026-11-27": 5000}
        in_db = {"2026-11-24": 100, "2026-11-25": 100, "2026-11-26": 100, "2026-11-27": 100}
        self.assertEqual({"2026-11-24", "2026-11-28"}, ad.archived_days(entries, CHAIN, on_drive, in_db))

    def test_a_day_whose_rows_changed_since_it_was_archived_stays_in_the_dump(self):
        entries = [entry("2026-11-24"), entry("2026-11-25"), entry("2026-11-28", rows=0, size=0)]
        on_drive = {"2026-11-24": 5000, "2026-11-25": 5000}
        # 25 Nov gained a row after the archive; 28 Nov had none then and has some now.
        in_db = {"2026-11-24": 100, "2026-11-25": 101, "2026-11-28": 7}
        self.assertEqual({"2026-11-24"}, ad.archived_days(entries, CHAIN, on_drive, in_db))

    def test_a_day_that_failed_and_was_archived_later_counts(self):
        entries = [entry("2026-11-27", verified=False), entry("2026-11-27", size=6000)]
        self.assertEqual({"2026-11-27"}, ad.archived_days(entries, CHAIN, {"2026-11-27": 6000}, {"2026-11-27": 100}))

    def test_the_dump_starts_today_when_every_closed_day_is_archived(self):
        days = [date(2026, 11, 27), date(2026, 11, 30), date(2026, 12, 2)]
        archived = {"2026-11-27", "2026-11-30"}
        self.assertEqual(date(2026, 12, 2), ad.first_unarchived(days, archived, date(2026, 12, 2)))

    def test_the_dump_starts_at_the_first_day_not_archived_and_keeps_all_after_it(self):
        # 28 Nov failed: it and everything after it stay in the dump, archived or not.
        days = [date(2026, 11, 30), date(2026, 11, 27), date(2026, 11, 28)]
        archived = {"2026-11-27", "2026-11-30"}
        self.assertEqual(date(2026, 11, 28), ad.first_unarchived(days, archived, date(2026, 12, 2)))

    def test_with_nothing_archived_the_whole_table_travels(self):
        days = [date(2026, 9, 6), date(2026, 9, 7)]
        self.assertEqual(date(2026, 9, 6), ad.first_unarchived(days, set(), date(2026, 12, 2)))

    def test_the_days_to_load_back_are_the_verified_ones_with_rows_before_the_dumps_first(self):
        entries = [
            entry("2026-11-30", rows=82000),
            entry("2026-09-15", rows=1581668),
            entry("2026-11-28", rows=0, size=0),
            entry("2026-11-29", verified=False),
            entry("2026-12-02", rows=5),                         # in the dump itself
            entry("2026-09-15", table="live_ticks"),
        ]
        self.assertEqual({date(2026, 9, 15): 1581668, date(2026, 11, 30): 82000},
                         ad.days_to_restore(entries, CHAIN, date(2026, 12, 2)))
        self.assertEqual([date(2026, 9, 15), date(2026, 11, 30)],
                         list(ad.days_to_restore(entries, CHAIN, date(2026, 12, 2))))

    def test_an_archived_header_becomes_a_quoted_column_list(self):
        self.assertEqual('"Id", "CapturedUtc", "Underlying"', ad.copy_columns("Id,CapturedUtc,Underlying\r\n"))
        self.assertEqual('"a""b", "c,d"', ad.copy_columns('"a""b","c,d"\n'))

    def test_first_unarchived_prints_the_column_and_day(self):
        in_db = {"2026-11-27": 100, "2026-11-30": 100}
        with mock.patch.object(ad, "rows_by_day", return_value=in_db) as rows, \
                mock.patch.object(ad, "read_manifest", return_value=[entry("2026-11-27"), entry("2026-11-30")]), \
                mock.patch.object(ad, "list_drive", return_value={"2026-11-27": 5000}), \
                mock.patch("sys.stdout", new_callable=io.StringIO) as out:
            self.assertEqual(0, ad.main(["--first-unarchived", CHAIN]))
        self.assertEqual("CapturedUtc 2026-11-30\n", out.getvalue())
        self.assertEqual((CHAIN, "CapturedUtc"), rows.call_args[0][:2])

    def test_rows_are_counted_per_utc_day_before_today(self):
        with mock.patch.object(ad, "psql", return_value="2026-11-27|1200\n2026-11-30|82000") as psql:
            self.assertEqual({"2026-11-27": 1200, "2026-11-30": 82000},
                             ad.rows_by_day(CHAIN, "CapturedUtc", date(2026, 12, 2)))
        sql = psql.call_args[0][0]
        self.assertIn("""("CapturedUtc" at time zone 'UTC')::date""", sql)
        self.assertIn(""""CapturedUtc" < '2026-12-02 00:00:00+00'""", sql)

    def test_first_unarchived_answers_nothing_when_drive_cannot_be_listed(self):
        with mock.patch.object(ad, "rows_by_day", return_value={"2026-11-27": 100}), \
                mock.patch.object(ad, "read_manifest", return_value=[entry("2026-11-27")]), \
                mock.patch.object(ad, "list_drive", side_effect=RuntimeError("token expired")), \
                mock.patch("sys.stdout", new_callable=io.StringIO) as out, \
                mock.patch("sys.stderr", new_callable=io.StringIO):
            self.assertEqual(2, ad.main(["--first-unarchived", CHAIN]))
        self.assertEqual("", out.getvalue())

    def test_old_and_grown_days_of_the_stock_option_bars_are_archived_and_a_shrunk_one_is_left(self):
        # The stock backfill fills 2021 after Dec 2026 is archived, and stops a window
        # part-way at times: the archive takes the old day, takes the grown day again,
        # and keeps Drive's fuller copy of a day that lost rows.
        bars = "option_contract_bars"
        self.assertIn(bars, ad.RECOUNT_TABLES)
        in_db = {"2021-12-09": 900_000, "2021-12-10": 1_100_000, "2021-12-13": 500, "2026-12-07": 3_700_000, "2026-12-08": 0}
        entries = [entry("2021-12-10", rows=600_000, table=bars), entry("2021-12-13", rows=900, table=bars),
                   entry("2026-12-07", rows=3_700_000, table=bars)]
        self.assertEqual([date(2021, 12, 9), date(2021, 12, 10)], ad.days_to_archive(in_db, entries, bars))

    def test_a_run_archives_the_recounted_days_of_the_stock_option_bars(self):
        archived = []
        now_rows = {"2021-12-09": 900_000, "2026-12-07": 3_700_000}
        entries = [entry("2026-12-07", rows=3_700_000, table="option_contract_bars")]
        with mock.patch.object(ad, "rclone", return_value=mock.Mock(returncode=0, stderr="", stdout="")), \
                mock.patch.object(ad, "read_manifest", return_value=entries), \
                mock.patch.object(ad, "rows_by_day", side_effect=lambda t, c, before: now_rows if t == "option_contract_bars" else {}), \
                mock.patch.object(ad, "days_with_rows", return_value=[]), \
                mock.patch.object(ad, "archive_one", side_effect=lambda t, c, d, dry: archived.append((t, d)) or None), \
                mock.patch.object(ad, "retire_market_ticks"), \
                mock.patch.object(ad, "MANIFEST", mock.Mock(exists=lambda: False)), \
                mock.patch.object(ad, "say"):
            self.assertEqual(0, ad.main([]))
        self.assertEqual([("option_contract_bars", date(2021, 12, 9))], archived)

    def test_a_table_the_archive_does_not_hold_is_refused(self):
        with mock.patch("sys.stderr", new_callable=io.StringIO), self.assertRaises(SystemExit):
            ad.main(["--first-unarchived", "option_history_bars"])

    def test_restore_before_loads_each_day_carries_on_past_a_failure_and_resets_the_ids(self):
        remote = [entry("2026-09-15", rows=10), entry("2026-11-30", rows=30)]
        local = [entry("2026-11-29", rows=20)]
        loaded = []

        def restore(table, day, expected=None, skip_present=False):
            loaded.append((table, day.isoformat(), expected, skip_present))
            if day == date(2026, 11, 29):
                raise SystemExit("the load took 19 row(s) of the archive's 20")
            return True

        with mock.patch.object(ad, "read_remote_manifest", return_value=remote), \
                mock.patch.object(ad, "read_manifest", return_value=local), \
                mock.patch.object(ad, "restore", side_effect=restore), \
                mock.patch.object(ad, "reset_identity") as reset, \
                mock.patch.object(ad, "say"):
            failures = ad.restore_before(CHAIN, date(2026, 12, 2))
        self.assertEqual(1, failures)
        self.assertEqual([(CHAIN, "2026-09-15", 10, True), (CHAIN, "2026-11-29", 20, True),
                          (CHAIN, "2026-11-30", 30, True)], loaded)
        reset.assert_called_once_with(CHAIN)

    def test_restore_before_with_no_manifest_anywhere_refuses(self):
        with mock.patch.object(ad, "read_remote_manifest", return_value=[]), \
                mock.patch.object(ad, "read_manifest", return_value=[]), \
                mock.patch.object(ad, "restore") as restore, \
                self.assertRaises(SystemExit):
            ad.restore_before(CHAIN, date(2026, 12, 2))
        restore.assert_not_called()


class _Cat:
    def __init__(self, data: bytes):
        self.stdout = io.BytesIO(data)

    def wait(self):
        return 0

    def kill(self):
        pass


class _Sink(io.BytesIO):
    def close(self):
        self.data = self.getvalue()
        super().close()


class _Load:
    def __init__(self, args, answer=b"COPY 2\n"):
        self.args = args
        self.stdin = _Sink()
        self.stdout = io.BytesIO(answer)

    def wait(self):
        return 0


class RestoreOneDayTests(unittest.TestCase):
    CSV = b'Id,CapturedUtc,Note\n1,2026-09-15 04:00:00+00,"two\nlines"\n2,2026-09-15 04:01:00+00,x\n'

    def run_restore(self, data, answer=b"COPY 2\n", present="0", **kwargs):
        loads = []

        def popen(args, **_):
            if args[0] == "rclone":
                return _Cat(data)
            loads.append(_Load(args, answer))
            return loads[-1]

        with mock.patch.object(ad.subprocess, "Popen", side_effect=popen), \
                mock.patch.object(ad, "psql", return_value=present) as psql, \
                mock.patch.object(ad, "say"):
            self.sql = psql.call_args_list
            result = ad.restore(CHAIN, date(2026, 9, 15), **kwargs)
        return result, loads

    def test_a_day_loads_into_the_columns_its_header_names_and_is_counted(self):
        result, loads = self.run_restore(gzip.compress(self.CSV), expected=2)
        self.assertTrue(result)
        self.assertEqual(
            'COPY option_chain_snapshots ("Id", "CapturedUtc", "Note") FROM STDIN WITH (FORMAT csv, HEADER)',
            loads[0].args[-1])
        self.assertEqual(self.CSV, loads[0].stdin.data)

    def test_a_load_that_took_fewer_rows_than_the_archive_fails_and_is_taken_back(self):
        with self.assertRaises(SystemExit) as caught:
            self.run_restore(gzip.compress(self.CSV), answer=b"COPY 1\n", expected=2)
        self.assertIn("took 1 row(s) of the archive's 2", str(caught.exception))
        self.assertEqual(
            """delete from option_chain_snapshots where "CapturedUtc" >= '2026-09-15T00:00:00+00:00' """
            """and "CapturedUtc" < '2026-09-16T00:00:00+00:00'""",
            self.sql[-1][0][0])

    def test_a_load_that_took_every_row_deletes_nothing(self):
        self.run_restore(gzip.compress(self.CSV), expected=2)
        self.assertFalse(any("delete" in c[0][0] for c in self.sql))

    def test_a_file_that_reads_empty_loads_nothing(self):
        with self.assertRaises(SystemExit) as caught:
            self.run_restore(b"")
        self.assertIn("nothing could be read", str(caught.exception))

    def test_a_day_already_present_is_left_as_it_is_or_refused(self):
        result, loads = self.run_restore(gzip.compress(self.CSV), present="5", skip_present=True)
        self.assertFalse(result)
        self.assertEqual([], loads)
        with self.assertRaises(SystemExit):
            self.run_restore(gzip.compress(self.CSV), present="5")


if __name__ == "__main__":
    unittest.main()
