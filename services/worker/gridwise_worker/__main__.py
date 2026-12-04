"""Command line entry point: ``python -m gridwise_worker baselines [...]``."""

from __future__ import annotations

import argparse
import json
import logging
import sys
import uuid
from datetime import datetime, timezone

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
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    logging.basicConfig(level=logging.INFO, stream=sys.stderr, format="%(asctime)s %(levelname)s %(name)s %(message)s")
    as_of = args.as_of or _current_hour()
    try:
        window_for(as_of, args.window_days)  # validate before touching the database
    except BaselineInputError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2

    from . import repository
    from .jobs import run_baselines

    try:
        conn = repository.connect()
    except RuntimeError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    with conn:
        result = run_baselines(conn, as_of=as_of, window_days=args.window_days, organization_id=args.organization)
    print(json.dumps(result.as_dict()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
