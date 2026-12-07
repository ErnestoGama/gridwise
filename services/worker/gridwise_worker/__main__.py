"""Command line entry point: ``python -m gridwise_worker baselines|anomalies [...]``."""

from __future__ import annotations

import argparse
import json
import logging
import sys
import uuid
from datetime import date, datetime, timedelta, timezone

from .anomalies import MAX_DAYS
from .baselines import DEFAULT_WINDOW_DAYS, MAX_WINDOW_DAYS, MIN_WINDOW_DAYS, BaselineInputError, window_for


def _as_of(value: str) -> datetime:
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"not an ISO 8601 timestamp: {value}") from exc
    if parsed.tzinfo is None:
        raise argparse.ArgumentTypeError("as-of needs a UTC offset, e.g. 2026-12-01T00:00:00Z")
    return parsed


def _organization(value: str) -> str:
    try:
        return str(uuid.UUID(value))
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"not a UUID: {value}") from exc


def _date(value: str) -> date:
    try:
        return date.fromisoformat(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"not a date (YYYY-MM-DD): {value}") from exc


def _days(value: str) -> int:
    try:
        days = int(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"not a number: {value}") from exc
    if not 1 <= days <= MAX_DAYS:
        raise argparse.ArgumentTypeError(f"days must be between 1 and {MAX_DAYS}")
    return days


def _current_hour() -> datetime:
    return datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="gridwise_worker", description="GridWise analytics worker")
    sub = parser.add_subparsers(dest="command", required=True)
    baselines = sub.add_parser("baselines", help="compute meter baselines from stored readings")
    baselines.add_argument(
        "--as-of", type=_as_of, default=None,
        help="exclusive UTC end of the window, on a whole hour (default: the current hour)",
    )
    baselines.add_argument(
        "--window-days", type=int, default=DEFAULT_WINDOW_DAYS,
        help=f"window length in days, {MIN_WINDOW_DAYS}-{MAX_WINDOW_DAYS} (default {DEFAULT_WINDOW_DAYS})",
    )
    baselines.add_argument("--organization", type=_organization, default=None, help="only this organization's meters")
    anomalies = sub.add_parser("anomalies", help="compare local days of each meter with its latest earlier baseline")
    anomalies.add_argument(
        "--date", type=_date, default=None,
        help="first local date to evaluate, on each building's wall clock (default: yesterday, UTC date)",
    )
    anomalies.add_argument(
        "--days", type=_days, default=1, help=f"number of dates from --date, 1-{MAX_DAYS} (default 1)"
    )
    anomalies.add_argument("--organization", type=_organization, default=None, help="only this organization's meters")
    return parser


def _yesterday() -> date:
    return datetime.now(timezone.utc).date() - timedelta(days=1)


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    logging.basicConfig(level=logging.INFO, stream=sys.stderr, format="%(asctime)s %(levelname)s %(name)s %(message)s")
    if args.command == "anomalies":
        return _run(lambda conn: _anomalies(conn, args))
    as_of = args.as_of or _current_hour()
    try:
        window_for(as_of, args.window_days)  # validate before touching the database
    except BaselineInputError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    return _run(lambda conn: _baselines(conn, args, as_of))


def _baselines(conn, args, as_of: datetime):
    from .jobs import run_baselines

    return run_baselines(conn, as_of=as_of, window_days=args.window_days, organization_id=args.organization)


def _anomalies(conn, args):
    from .jobs import run_anomalies

    return run_anomalies(conn, first_date=args.date or _yesterday(), days=args.days, organization_id=args.organization)


def _run(job) -> int:
    from . import repository

    try:
        conn = repository.connect()
    except RuntimeError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    with conn:
        result = job(conn)
    print(json.dumps(result.as_dict()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
