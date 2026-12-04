"""Alerts raised from anomalies (pure rules, no I/O).

Every current anomaly gets one alert, written in the transaction that stores
the anomaly. When a later evaluation of the same day supersedes an anomaly,
its open or acknowledged alert is resolved as ``superseded``; an alert raised in the same
transaction for an anomaly that overlaps the old one in time records it as
``replaces_alert_id``, so the inbox can say "this replaces an earlier alert"
instead of showing two unrelated ones.
"""

from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime
from typing import Sequence

OPEN = "open"
ACKNOWLEDGED = "acknowledged"
RESOLVED = "resolved"
SUPERSEDED = "superseded"

# Statuses the worker resolves when their anomaly is superseded. Operators
# acknowledge and resolve alerts through the API (ADR 0008).
UNRESOLVED = (OPEN, ACKNOWLEDGED)


@dataclass(frozen=True)
class Period:
    """Something with a UTC ``[starts_at, ends_at)`` period and an ID."""

    id: object
    starts_at: datetime
    ends_at: datetime


def overlaps(a: Period, b: Period) -> bool:
    return a.starts_at < b.ends_at and b.starts_at < a.ends_at


def match_replacements(resolved: Sequence[Period], fresh: Sequence[Period]) -> dict[object, object]:
    """Pair new anomalies with alerts resolved in the same save.

    ``resolved`` are the alerts just resolved (with their anomaly's period),
    ``fresh`` the newly inserted anomalies. Returns ``{fresh id: resolved
    alert id}``. Both sides are walked in time order (ties by ID); each
    resolved alert is replaced at most once and each new anomaly replaces at
    most one alert, the earliest overlapping one still free. Anomalies that
    overlap nothing raise an alert with no predecessor.
    """
    order = lambda p: (p.starts_at, p.ends_at, str(p.id))  # noqa: E731
    free = sorted(resolved, key=order)
    pairs: dict[object, object] = {}
    for anomaly in sorted(fresh, key=order):
        for candidate in free:
            if overlaps(candidate, anomaly):
                pairs[anomaly.id] = candidate.id
                free.remove(candidate)
                break
    return pairs
