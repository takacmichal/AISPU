"""Real fault episodes of DKASC arrays and the rows to evaluate the model on them (ADR #461).

An episode is a run of at least ``EPISODE_DAYS`` local days on which the array's daily energy per
kWp, against the median of the healthy arrays and normalised by its own median ratio, stays below
``EPISODE_RATIO`` (the rule of the spike #461 profile). A few days without data do not break a
run, and episodes closer than ``MERGE_GAP_DAYS`` are merged, so a long outage with a short
restart stays one episode. The cause is unknown, so the
evaluation is binary: does the model raise the risk before an episode starts?
"""

from __future__ import annotations

import numpy as np
import pandas as pd

from solarops_ml.maintenance.dataset import (
    FEATURES,
    DatasetConfig,
    array_hours,
    daily_features,
)
from solarops_ml.maintenance.dkasc import UTC_OFFSET_HOURS, ArraySpec, EtlResult
from solarops_ml.maintenance.expected import peer_expected

EPISODE_RATIO = 0.85
EPISODE_DAYS = 7
MAX_MISSING_DAYS = 3  # days without data inside a run
# Episodes separated by at most this many days (a short restart) are one episode.
MERGE_GAP_DAYS = 7


def _local_days(index: pd.DatetimeIndex) -> pd.DatetimeIndex:
    local = index + pd.Timedelta(hours=UTC_OFFSET_HOURS)
    return pd.DatetimeIndex(local.tz_localize(None).normalize(), name="local_date")


def find_episodes(
    power_w: pd.DataFrame, kwp: pd.Series, *, arrays: list[str], peers: list[str]
) -> pd.DataFrame:
    """Episodes of ``arrays`` against ``peers``: ``array_id, start, end, days, median_ratio``."""
    days = _local_days(pd.DatetimeIndex(power_w.index))
    specific = power_w.groupby(days).sum(min_count=1) / kwp  # Wh per kWp and local day
    reference = specific[peers].median(axis=1)
    rows = []
    for array in arrays:
        ratio = specific[array] / reference
        ratio = ratio / ratio.median()
        # Days without data do not break a run (up to MAX_MISSING_DAYS in a row).
        low = (
            (ratio < EPISODE_RATIO)
            .astype(object)
            .where(ratio.notna())
            .ffill(limit=MAX_MISSING_DAYS)
            .fillna(False)
            .astype(bool)
        )
        runs = (low != low.shift()).cumsum()
        spans: list[list[pd.Timestamp]] = []  # episodes of >= EPISODE_DAYS, close ones merged
        for _, run in low.groupby(runs):
            if not run.iloc[0] or len(run) < EPISODE_DAYS:
                continue
            start, end = run.index[0], run.index[-1]
            if spans and (start - spans[-1][1]).days - 1 <= MERGE_GAP_DAYS:
                spans[-1][1] = end
            else:
                spans.append([start, end])
        for start, end in spans:
            rows.append(
                {
                    "array_id": array,
                    "start": start,
                    "end": end,
                    "days": (end - start).days + 1,
                    "median_ratio": float(ratio.loc[start:end].median()),
                }
            )
    return pd.DataFrame(rows, columns=["array_id", "start", "end", "days", "median_ratio"])


def real_rows(
    etl: EtlResult,
    healthy: dict[int, ArraySpec],
    real: dict[int, ArraySpec],
    config: DatasetConfig,
) -> tuple[pd.DataFrame, pd.DataFrame]:
    """Daily features of the ``real`` arrays (no injected faults) and their episodes.

    ``etl`` holds both groups; the expectation uses only the ``healthy`` arrays as peers and its
    calibration skips the episode days. ``episode_ahead`` is 1 when an episode starts on one of
    the days ``d + 1 .. d + horizon_days``; days inside an episode are left out (the
    underproduction detection handles them).
    """
    peers = [str(s) for s in healthy]
    arrays = [str(s) for s in real]
    kwp = pd.Series({str(s): a.kwp for s, a in {**healthy, **real}.items()})
    episodes = find_episodes(etl.power_w, kwp, arrays=arrays, peers=peers)

    hour_days = _local_days(pd.DatetimeIndex(etl.power_w.index))
    calibrate = pd.DataFrame(True, index=etl.power_w.index, columns=arrays)
    for episode in episodes.itertuples():
        inside = (hour_days >= episode.start) & (hour_days <= episode.end)
        calibrate.loc[inside, episode.array_id] = False
    calibration_end = pd.Timestamp(config.calibration_end, tz="UTC") + pd.Timedelta(hours=23)
    expected = peer_expected(
        etl.power_w[peers + arrays], kwp, calibration_end=calibration_end,
        peers=peers, calibration_mask=calibrate,
    )  # fmt: skip

    frames = []
    for source, spec in real.items():
        column = str(source)
        rated = spec.kwp * 1000
        hours = array_hours(
            etl, expected[column], column, [], rated_w=rated, strings=config.strings
        )
        features = daily_features(hours, etl.rain_mm, rated_w=rated, installed=spec.installed)
        own = episodes[episodes["array_id"] == column]
        day = features.index
        ahead = np.zeros(len(day), dtype=int)
        inside = np.zeros(len(day), dtype=bool)
        for start, end in zip(own["start"], own["end"], strict=True):
            ahead |= (
                (day < start) & (day >= start - pd.Timedelta(days=config.horizon_days))
            ).astype(int)
            inside |= (day >= start) & (day <= end)
        data = features.assign(episode_ahead=ahead)[~inside]
        data = data[data["valid_hours"] >= config.min_valid_hours]
        data = data[data.index <= day.max() - pd.Timedelta(days=config.horizon_days)]
        data.insert(0, "array_id", column)
        frames.append(data.rename_axis("local_date").reset_index())
    rows = pd.concat(frames, ignore_index=True)
    return rows[["array_id", "local_date", *FEATURES, "episode_ahead"]], episodes
