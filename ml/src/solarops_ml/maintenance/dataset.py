"""Daily dataset for fault prediction (ADR #461, issue #465).

One row = one array, one replica (a different seed of injected faults) and one local day ``d``.

* Features use only data up to the end of ``d``: the ratio ``r`` of actual to expected power
  (as the information system sees it: the faulty output against the peer expectation), its
  trends, the shape of the worst hours, outages, heat and rain.
* ``target`` is the type of the fault that causes a daily energy loss >= ``loss_threshold``
  on one of the days ``d + 1 .. d + horizon_days`` (the first such day), else ``none``. The loss
  is exact: faulty against the measured fault-free output.
* ``loss_next`` is the mean daily loss over the same horizon (regression target, the size of
  the risk for the prescriptive part, #472).
* Days on which the ADR #194 underproduction rule already fires are left out: the detection
  and its ticket handle them; the model is about warning earlier.
"""

from __future__ import annotations

import uuid
from collections.abc import Iterator
from dataclasses import asdict, dataclass
from datetime import UTC, datetime
from typing import Any

import numpy as np
import pandas as pd

from solarops_ml.detection.detector import detect_underproduction
from solarops_ml.maintenance.dkasc import UTC_OFFSET_HOURS, ArraySpec, EtlResult
from solarops_ml.maintenance.expected import peer_expected
from solarops_ml.simulator.faults import FaultSpec, inject_faults, sample_faults

NONE = "none"
MIN_GHI_WM2 = 50.0
MIN_EXPECTED_FRACTION = 0.05
HOT_CELL_C = 65.0
RAIN_RESET_MM = 5.0
NOCT_RISE = 25 / 800  # cell temperature rise per W/m2 (NOCT model, as the simulator)
UNKNOWN_DAYS_SINCE_RAIN = 365.0

FEATURES = [
    "r_day",
    "r_med_7",
    "r_min_7",
    "r_med_30",
    "r_slope_14",
    "r_slope_30",
    "under_95_share",
    "under_85_share",
    "r_hour_min",
    "r_hour_min_local_h",
    "worst_window_ratio",
    "zero_hours",
    "hot_ratio",
    "hot_hours",
    "cell_temp_max_c",
    "days_since_rain",
    "rain_7d_mm",
    "ghi_kwh_m2",
    "valid_hours",
    "kwp",
    "age_years",
    "doy_sin",
    "doy_cos",
]


@dataclass(frozen=True)
class DatasetConfig:
    seed: int = 42
    events_per_year: float = 6.0  # augmentation, ~10x the realistic rate of ADR #187
    replicas: int = 3
    horizon_days: int = 14
    loss_threshold: float = 0.05
    strings: int = 2  # assumed; DKASC does not publish string counts
    calibration_end: str = "2024-06-16"  # last training day (ADR #461)
    min_valid_hours: int = 4

    def __post_init__(self) -> None:
        if self.replicas < 1 or self.horizon_days < 1 or self.strings < 1:
            raise ValueError("replicas, horizon_days and strings must be >= 1")
        if not 0 < self.loss_threshold < 1:
            raise ValueError("loss_threshold must be within (0, 1)")


def _local_day(index: pd.DatetimeIndex, utc_offset_hours: float) -> pd.DatetimeIndex:
    local = index + pd.Timedelta(hours=utc_offset_hours)
    return pd.DatetimeIndex(local.tz_localize(None).normalize(), name="local_date")


def _all_days(day: pd.DatetimeIndex) -> pd.DatetimeIndex:
    return pd.date_range(day.min(), day.max(), freq="D", name="local_date")


def _slope(values: np.ndarray) -> float:
    ok = ~np.isnan(values)
    if ok.sum() < 5:
        return np.nan
    x = np.arange(len(values), dtype=float)[ok]
    return float(np.polyfit(x, values[ok], 1)[0])


def season(day_of_year: Any) -> tuple[Any, Any]:
    """``doy_sin`` and ``doy_cos`` (shared by the dataset and the service)."""
    angle = 2 * np.pi * day_of_year / 365.25
    return np.sin(angle), np.cos(angle)


def valid_hours_mask(hours: pd.DataFrame, rated_w: float) -> pd.Series:
    """Daylight hours with data in which ``r`` is meaningful (ADR #194 rules 1 to 3)."""
    actual = hours["actual_power_w"].astype(float)
    expected = hours["expected_power_w"].astype(float)
    return (
        (hours["ghi_wm2"].astype(float) > MIN_GHI_WM2)
        & (expected >= MIN_EXPECTED_FRACTION * rated_w)
        & actual.notna()
        & expected.notna()
    )


def daily_ratio(
    hours: pd.DataFrame, rated_w: float, *, utc_offset_hours: float = UTC_OFFSET_HOURS
) -> pd.Series:
    """Daily ``r``: actual over expected energy of the valid hours of each local day."""
    day = _local_day(pd.DatetimeIndex(hours.index), utc_offset_hours)
    valid = valid_hours_mask(hours, rated_w)
    actual = hours["actual_power_w"].where(valid, 0.0).groupby(day).sum()
    expected = hours["expected_power_w"].where(valid, 0.0).groupby(day).sum()
    count = valid.groupby(day).sum()
    return (actual / expected).where(count > 0).reindex(_all_days(day)).rename("r_day")


def daily_features(
    hours: pd.DataFrame,
    rain_mm: pd.Series,
    *,
    rated_w: float,
    installed: int,
    utc_offset_hours: float = UTC_OFFSET_HOURS,
) -> pd.DataFrame:
    """Features per local day from hourly ``actual_power_w``, ``expected_power_w``,
    ``ghi_wm2`` and ``cell_temp_c`` (UTC hour-start index) and the daily rain."""
    day = _local_day(pd.DatetimeIndex(hours.index), utc_offset_hours)
    days = _all_days(day)
    actual = hours["actual_power_w"].astype(float)
    expected = hours["expected_power_w"].astype(float)
    ghi = hours["ghi_wm2"].astype(float)
    cell = hours["cell_temp_c"].astype(float)
    valid = valid_hours_mask(hours, rated_w)
    a_valid = actual.where(valid, 0.0)
    e_valid = expected.where(valid, 0.0)
    r_hour = (actual / expected).where(valid)

    def per_day(series: pd.Series, how: str) -> pd.Series:
        return getattr(series.groupby(day), how)().reindex(days)

    valid_hours = per_day(valid.astype(int), "sum").fillna(0)
    e_day = per_day(e_valid, "sum")
    r_day = (per_day(a_valid, "sum") / e_day).where(valid_hours > 0)

    out = pd.DataFrame(index=days)
    out["r_day"] = r_day
    out["r_med_7"] = r_day.rolling(7, min_periods=3).median()
    out["r_min_7"] = r_day.rolling(7, min_periods=3).min()
    out["r_med_30"] = r_day.rolling(30, min_periods=7).median()
    out["r_slope_14"] = r_day.rolling(14, min_periods=5).apply(_slope, raw=True)
    out["r_slope_30"] = r_day.rolling(30, min_periods=5).apply(_slope, raw=True)
    share = valid_hours.where(valid_hours > 0)
    out["under_95_share"] = per_day(((r_hour < 0.95) & valid).astype(int), "sum") / share
    out["under_85_share"] = per_day(((r_hour < 0.85) & valid).astype(int), "sum") / share

    # Lowest hourly ratio of the day and its local hour (first one on ties).
    ranked = pd.DataFrame({"r": r_hour, "day": day, "hour": (hours.index + pd.Timedelta(
        hours=utc_offset_hours)).hour}).dropna(subset=["r"])  # fmt: skip
    lowest = ranked.sort_values(["day", "r"], kind="stable").groupby("day").first()
    out["r_hour_min"] = lowest["r"].reindex(days)
    out["r_hour_min_local_h"] = lowest["hour"].reindex(days).astype(float)

    # Worst run of 3 consecutive valid hours against the whole day (a shadow hits a window).
    a3 = a_valid.rolling(3).sum()
    e3 = e_valid.rolling(3).sum()
    full3 = valid.astype(int).rolling(3).sum() == 3
    worst = (a3 / e3).where(full3).groupby(day).min().reindex(days)
    out["worst_window_ratio"] = (worst / r_day).fillna(1.0).where(valid_hours > 0)

    zero = (ghi > MIN_GHI_WM2) & actual.notna() & (actual < 0.01 * rated_w)
    out["zero_hours"] = per_day(zero.astype(int), "sum").fillna(0)

    hot = valid & (cell > HOT_CELL_C)
    cool = valid & ~(cell > HOT_CELL_C)
    r_hot = per_day(actual.where(hot, 0.0), "sum") / per_day(expected.where(hot, 0.0), "sum")
    r_cool = per_day(actual.where(cool, 0.0), "sum") / per_day(expected.where(cool, 0.0), "sum")
    out["hot_ratio"] = (r_hot / r_cool).replace([np.inf, -np.inf], np.nan).fillna(1.0)
    out["hot_hours"] = per_day(hot.astype(int), "sum").fillna(0)
    out["cell_temp_max_c"] = per_day(cell, "max")

    rain = rain_mm.reindex(days).fillna(0.0)
    rainy_day = pd.Series(np.where(rain >= RAIN_RESET_MM, days, pd.NaT), index=days)
    last_rain = pd.to_datetime(rainy_day).ffill()
    since = (days.to_series() - last_rain).dt.days.astype(float)
    out["days_since_rain"] = since.fillna(UNKNOWN_DAYS_SINCE_RAIN).clip(
        upper=UNKNOWN_DAYS_SINCE_RAIN
    )
    out["rain_7d_mm"] = rain.rolling(7, min_periods=1).sum()
    out["ghi_kwh_m2"] = per_day(ghi.clip(lower=0), "sum") / 1000
    out["valid_hours"] = valid_hours
    out["kwp"] = rated_w / 1000
    out["age_years"] = (days.year - installed).astype(float)
    out["doy_sin"], out["doy_cos"] = season(days.dayofyear.to_numpy())
    return out[FEATURES]


def daily_loss(hours: pd.DataFrame, *, utc_offset_hours: float = UTC_OFFSET_HOURS) -> pd.DataFrame:
    """Exact daily energy loss of the faulty output (``actual_power_w``) against the
    fault-free one (``clean_power_w``) in daylight, and the fault type behind it."""
    day = _local_day(pd.DatetimeIndex(hours.index), utc_offset_hours)
    days = _all_days(day)
    clean = hours["clean_power_w"].astype(float)
    actual = hours["actual_power_w"].astype(float)
    use = (hours["ghi_wm2"] > MIN_GHI_WM2) & clean.notna() & actual.notna()
    e_clean = clean.where(use, 0.0).groupby(day).sum().reindex(days).fillna(0)
    e_actual = actual.where(use, 0.0).groupby(day).sum().reindex(days).fillna(0)
    loss = (1 - e_actual / e_clean.where(e_clean > 0)).fillna(0.0).clip(lower=0)
    kinds = hours["fault_type"].where(use & hours["fault_type"].ne(""))
    kind = kinds.groupby(day).agg(lambda s: s.mode().iloc[0] if s.notna().any() else "")
    return pd.DataFrame({"loss": loss, "kind": kind.reindex(days).fillna("")})


def daily_targets(
    hours: pd.DataFrame,
    *,
    horizon_days: int,
    loss_threshold: float,
    utc_offset_hours: float = UTC_OFFSET_HOURS,
) -> pd.Series:
    """The ``target`` of every day with a complete horizon (see the module docstring)."""
    losses = daily_loss(hours, utc_offset_hours=utc_offset_hours)
    bad = ((losses["loss"] >= loss_threshold) & losses["kind"].ne("")).to_numpy()
    kinds = losses["kind"].to_numpy()
    n = len(losses)
    next_bad = np.full(n, n)
    upcoming = n
    for i in range(n - 1, -1, -1):
        next_bad[i] = upcoming  # first bad day strictly after i
        if bad[i]:
            upcoming = i
    labels = [
        str(kinds[next_bad[i]]) if next_bad[i] - i <= horizon_days else NONE
        for i in range(n - horizon_days)
    ]
    return pd.Series(labels, index=losses.index[: n - horizon_days], name="target")


def future_loss(
    hours: pd.DataFrame, *, horizon_days: int, utc_offset_hours: float = UTC_OFFSET_HOURS
) -> pd.Series:
    """Mean daily energy loss over the days ``d + 1 .. d + horizon_days`` (regression target)."""
    loss = daily_loss(hours, utc_offset_hours=utc_offset_hours)["loss"]
    ahead = loss[::-1].rolling(horizon_days, min_periods=horizon_days).mean()[::-1].shift(-1)
    return ahead.iloc[: len(loss) - horizon_days].rename("loss_next")


def detector_days(
    hours: pd.DataFrame,
    *,
    rated_w: float,
    installation_id: str,
    utc_offset_hours: float = UTC_OFFSET_HOURS,
) -> set[pd.Timestamp]:
    """Local days on which the ADR #194 underproduction rule has an open alarm."""
    frame = pd.DataFrame(
        {
            "actual_power_w": hours["actual_power_w"].to_numpy(),
            "expected_power_w": hours["expected_power_w"].to_numpy(),
            "ghi_wm2": hours["ghi_wm2"].to_numpy(),
        },
        index=pd.DatetimeIndex(hours.index + pd.Timedelta(hours=1)),  # hour end (detector)
    )
    result = detect_underproduction(frame, installation_id, rated_w)
    days: set[pd.Timestamp] = set()
    for alarm in result.alarms:
        last = alarm.end or alarm.last_underproduction_at
        span = pd.date_range(
            pd.Timestamp(alarm.start) - pd.Timedelta(hours=1),
            pd.Timestamp(last) - pd.Timedelta(hours=1),
            freq="h",
        )
        days.update(_local_day(span, utc_offset_hours))
    return days


def array_hours(
    etl: EtlResult,
    expected_w: pd.Series,
    column: str,
    faults: list[FaultSpec],
    *,
    rated_w: float,
    strings: int,
) -> pd.DataFrame:
    """Hourly frame of one array with injected faults (shading windows at mid-hour)."""
    index = etl.power_w.index
    clean_w = etl.power_w[column]
    weather = etl.weather
    plane = (
        weather["gti_wm2"].fillna(weather["ghi_wm2"])
        if "gti_wm2" in weather
        else weather["ghi_wm2"]
    )
    cell = weather["temp_air_c"] + plane * NOCT_RISE
    middle = index + pd.Timedelta(minutes=30)
    injected = inject_faults(
        pd.Series(clean_w.to_numpy(), index=middle), faults,
        rated_ac_w=rated_w, string_count=strings, utc_offset_hours=UTC_OFFSET_HOURS,
        cell_temp_c=pd.Series(cell.to_numpy(), index=middle),
    )  # fmt: skip
    return pd.DataFrame(
        {
            "clean_power_w": clean_w.to_numpy(),
            "actual_power_w": injected["power_w"].to_numpy(),
            "expected_power_w": expected_w.to_numpy(),
            "ghi_wm2": weather["ghi_wm2"].to_numpy(),
            "cell_temp_c": cell.to_numpy(),
            "fault_type": injected["fault_type"].to_numpy(),
        },
        index=index,
    )


@dataclass(frozen=True)
class ArraySeries:
    """One array and replica with its injected faults and hourly frame (see ``array_hours``)."""

    source: int
    spec: ArraySpec
    replica: int
    faults: list[FaultSpec]
    hours: pd.DataFrame


def iter_series(
    etl: EtlResult, arrays: dict[int, ArraySpec], config: DatasetConfig
) -> Iterator[ArraySeries]:
    """Every array x replica with seeded faults, in a fixed order (dataset and analysis)."""
    kwp = pd.Series({str(s): a.kwp for s, a in arrays.items()})
    calibration_end = pd.Timestamp(config.calibration_end, tz="UTC") + pd.Timedelta(hours=23)
    expected = peer_expected(etl.power_w[kwp.index], kwp, calibration_end=calibration_end)
    start = etl.power_w.index[0].to_pydatetime().astimezone(UTC)
    end = (etl.power_w.index[-1] + pd.Timedelta(hours=1)).to_pydatetime().astimezone(UTC)
    for order, (source, spec) in enumerate(arrays.items()):
        for replica in range(config.replicas):
            faults = sample_faults(
                start, end,
                seed=config.seed * 100_000 + order * 100 + replica,
                string_count=config.strings, events_per_year=config.events_per_year,
                utc_offset_hours=UTC_OFFSET_HOURS, daily_rain_mm=etl.rain_mm,
            )  # fmt: skip
            hours = array_hours(
                etl, expected[str(source)], str(source), faults,
                rated_w=spec.kwp * 1000, strings=config.strings,
            )  # fmt: skip
            yield ArraySeries(source, spec, replica, faults, hours)


def build_dataset(
    etl: EtlResult, arrays: dict[int, ArraySpec], config: DatasetConfig | None = None
) -> tuple[pd.DataFrame, dict[str, Any]]:
    """Build the dataset of ADR #461 from cleaned DKASC data; returns rows and a report."""
    config = config or DatasetConfig()
    start = etl.power_w.index[0].to_pydatetime()
    end = (etl.power_w.index[-1] + pd.Timedelta(hours=1)).to_pydatetime()

    rows: list[pd.DataFrame] = []
    injected: dict[str, int] = {}
    labelled = low_valid = excluded = 0
    for series in iter_series(etl, arrays, config):
        for fault in series.faults:
            injected[fault.type] = injected.get(fault.type, 0) + 1
        hours, rated = series.hours, series.spec.kwp * 1000
        features = daily_features(
            hours, etl.rain_mm, rated_w=rated, installed=series.spec.installed
        )
        target = daily_targets(
            hours, horizon_days=config.horizon_days, loss_threshold=config.loss_threshold
        )
        today = daily_loss(hours)
        upcoming = future_loss(hours, horizon_days=config.horizon_days)
        data = features.join(target, how="inner")
        data["loss_today"] = today["loss"]
        data["fault_today"] = today["kind"].where(today["loss"] > 0, "")
        data["loss_next"] = upcoming
        labelled += len(data)
        few = data["valid_hours"] < config.min_valid_hours
        low_valid += int(few.sum())
        data = data[~few]
        installation = str(
            uuid.uuid5(uuid.NAMESPACE_URL, f"dkasc/{series.source}/{series.replica}")
        )
        fired = detector_days(hours, rated_w=rated, installation_id=installation)
        in_detector = data.index.isin(list(fired))
        excluded += int(in_detector.sum())
        data = data[~in_detector]
        data.insert(0, "replica", series.replica)
        data.insert(0, "array_id", str(series.source))
        rows.append(data.rename_axis("local_date").reset_index())

    dataset = pd.concat(rows, ignore_index=True)
    dataset = dataset[
        [
            "array_id",
            "replica",
            "local_date",
            *FEATURES,
            "target",
            "loss_next",
            "loss_today",
            "fault_today",
        ]
    ]
    report = {
        "config": asdict(config),
        "arrays": [str(s) for s in arrays],
        "period_utc": [start.isoformat(), end.isoformat()],
        "cleaning": [asdict(step) for step in etl.steps],
        "injected_faults": dict(sorted(injected.items())),
        "labelled_days": labelled,
        "dropped_low_valid_days": low_valid,
        "excluded_detector_days": excluded,
        "rows": len(dataset),
        "classes": dataset["target"].value_counts().to_dict(),
        "generated_at": datetime.now(UTC).isoformat(timespec="seconds"),
    }
    return dataset, report


__all__ = [
    "FEATURES",
    "NONE",
    "ArraySeries",
    "DatasetConfig",
    "array_hours",
    "build_dataset",
    "daily_features",
    "daily_loss",
    "daily_ratio",
    "daily_targets",
    "detector_days",
    "future_loss",
    "iter_series",
    "valid_hours_mask",
]
