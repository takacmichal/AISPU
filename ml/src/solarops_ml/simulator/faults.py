"""Synthetic fault injection (ADR #187, issue #464).

A fault is a transformation of the fault-free (expected) output. ``fault_effects`` turns a
list of ``FaultSpec`` into per-sample multipliers; the simulator applies them per string
(``simulate``) and ``inject_faults`` applies them to any measured series, e.g. hourly DKASC
production. ``sample_faults`` draws a seeded Poisson process of faults with the type mix,
parameters and durations of ADR #187, and ``fault_events`` is the label table
``fault_labels`` (kept out of the ingest contract, ADR #185).

Types (``severity`` is always the size of the loss, 0..1):

``power_drop``
    Whole output times ``1 - severity`` (kept for the detection evaluation, #118).
``soiling``
    Loss grows by ``rate_per_day`` from the start up to ``severity`` (the cap); the end is
    cleaning or rain, after which the output is clean again.
``shading``
    One string (``string_index``) loses ``severity`` every day in a window of
    ``window_hours`` around the local hour ``window_center_h``; the plant loses
    ``severity / string_count`` there.
``string_outage``
    One string delivers nothing: the plant loses ``1 / string_count``.
``derating``
    The AC limit drops to ``(1 - severity)`` of the rated power while the module is hotter
    than ``DERATING_CELL_C``; the inverter reports ``THROTTLED`` when the cap binds.
``inverter_fault``
    Status ``FAULT``, output 0.
"""

from __future__ import annotations

import uuid
from dataclasses import dataclass
from datetime import datetime, timedelta

import numpy as np
import pandas as pd

FAULT_TYPES = ("power_drop", "soiling", "shading", "string_outage", "derating", "inverter_fault")
# Share of the injected events per type (ADR #187); power_drop is not sampled.
FAULT_MIX = {
    "soiling": 0.35,
    "shading": 0.20,
    "string_outage": 0.20,
    "derating": 0.15,
    "inverter_fault": 0.10,
}
# About 3 to 8 % of plants have an active fault in a given week at a mean duration of ~30
# days (ADR #187), i.e. roughly 0.6 new faults per plant and year.
DEFAULT_EVENTS_PER_YEAR = 0.6
DERATING_CELL_C = 65.0
SOILING_RAIN_RESET_MM = 5.0
MIN_SOILING_DAYS = 20
EVENT_COLUMNS = ["fault_id", "device_id", "type", "start", "end", "severity", "source"]
_DAY = timedelta(days=1)


@dataclass(frozen=True)
class FaultSpec:
    """A fault active in ``[start, end)``; see the module docstring for each ``type``."""

    type: str
    start: datetime
    end: datetime
    severity: float = 0.5
    string_index: int = 0  # 0-based; shading and string_outage
    rate_per_day: float = 0.002  # soiling
    window_center_h: float = 12.0  # shading, local time
    window_hours: float = 3.0  # shading

    def __post_init__(self) -> None:
        if self.type not in FAULT_TYPES:
            raise ValueError(f"unknown fault type {self.type!r}, expected one of {FAULT_TYPES}")
        if not 0 <= self.severity <= 1:
            raise ValueError("severity must be within 0..1")
        if self.start.tzinfo is None or self.end.tzinfo is None:
            raise ValueError("fault start/end must be timezone-aware")
        if self.end <= self.start:
            raise ValueError("fault end must be after start")
        if self.string_index < 0:
            raise ValueError("string_index must be >= 0")
        if not 0 < self.rate_per_day <= 0.05:
            raise ValueError("rate_per_day must be within (0, 0.05]")
        if not 0 <= self.window_center_h <= 24:
            raise ValueError("window_center_h must be within 0..24")
        if not 0 < self.window_hours <= 24:
            raise ValueError("window_hours must be within (0, 24]")


@dataclass(frozen=True)
class FaultEffects:
    """Per-sample effect of all faults; neutral values (1, 0, False) where nothing is active."""

    factor: np.ndarray  # (n,) multiplier of the whole plant: power_drop, soiling
    string_factor: np.ndarray  # (n, strings) multiplier of each string: shading, string_outage
    derate_loss: np.ndarray  # (n,) reduction of the AC limit when the module is hot
    inverter_fault: np.ndarray  # (n,) bool
    active: np.ndarray  # (n,) bool, the cause exists (even if it does not show, e.g. at night)
    fault_type: np.ndarray  # (n,) object, "" without a fault

    @property
    def plant_factor(self) -> np.ndarray:
        """Multiplier of the plant output without derating and inverter faults."""
        return self.factor * self.string_factor.mean(axis=1)


def fault_effects(
    index: pd.DatetimeIndex,
    faults: list[FaultSpec] | tuple[FaultSpec, ...],
    *,
    string_count: int,
    utc_offset_hours: float,
) -> FaultEffects:
    """Effects of ``faults`` at the timestamps of ``index`` (UTC, tz-aware)."""
    n = len(index)
    factor = np.ones(n)
    string_factor = np.ones((n, string_count))
    derate_loss = np.zeros(n)
    inverter_fault = np.zeros(n, dtype=bool)
    active = np.zeros(n, dtype=bool)
    fault_type = np.full(n, "", dtype=object)
    local = index + timedelta(hours=utc_offset_hours)
    local_hour = np.asarray(local.hour + local.minute / 60 + local.second / 3600)

    for fault in faults:
        if fault.type in ("shading", "string_outage") and fault.string_index >= string_count:
            raise ValueError(
                f"{fault.type} on string {fault.string_index} but the plant has "
                f"{string_count} strings"
            )
        window = np.asarray((index >= fault.start) & (index < fault.end))
        active |= window
        fault_type[window] = fault.type
        if fault.type == "power_drop":
            factor[window] *= 1 - fault.severity
        elif fault.type == "soiling":
            days = np.asarray((index - fault.start) / pd.Timedelta(days=1))
            loss = np.minimum(fault.severity, fault.rate_per_day * np.clip(days, 0, None))
            factor[window] *= 1 - loss[window]
        elif fault.type == "shading":
            # Daily window [center - hours/2, center + hours/2), may wrap around midnight.
            opens = fault.window_center_h - fault.window_hours / 2
            shaded = window & ((local_hour - opens) % 24 < fault.window_hours)
            string_factor[shaded, fault.string_index] *= 1 - fault.severity
        elif fault.type == "string_outage":
            string_factor[window, fault.string_index] = 0.0
        elif fault.type == "derating":
            derate_loss[window] = np.maximum(derate_loss[window], fault.severity)
        else:
            inverter_fault |= window
    return FaultEffects(factor, string_factor, derate_loss, inverter_fault, active, fault_type)


def inject_faults(
    power_w: pd.Series,
    faults: list[FaultSpec] | tuple[FaultSpec, ...],
    *,
    rated_ac_w: float,
    string_count: int,
    utc_offset_hours: float,
    cell_temp_c: pd.Series | None = None,
) -> pd.DataFrame:
    """Apply ``faults`` to a measured AC power series (UTC index), e.g. hourly DKASC data.

    The effects are evaluated at the index timestamps. Missing measurements stay missing.
    ``derating`` needs the module temperature ``cell_temp_c`` on the same index.
    Returns ``power_w`` (with faults), ``expected_power_w`` (the input), ``fault_active``
    and ``fault_type``.
    """
    index = pd.DatetimeIndex(power_w.index)
    effects = fault_effects(
        index, faults, string_count=string_count, utc_offset_hours=utc_offset_hours
    )
    expected = power_w.to_numpy(dtype=float)
    power = expected * effects.plant_factor
    if (effects.derate_loss > 0).any():
        if cell_temp_c is None:
            raise ValueError("derating needs cell_temp_c (module temperature) for every sample")
        hot = cell_temp_c.reindex(index).to_numpy(dtype=float) > DERATING_CELL_C
        limit = rated_ac_w * (1 - effects.derate_loss)
        power = np.where(hot & (effects.derate_loss > 0), np.minimum(power, limit), power)
    power = np.where(effects.inverter_fault & ~np.isnan(power), 0.0, power)
    return pd.DataFrame(
        {
            "power_w": power,
            "expected_power_w": power_w.to_numpy(dtype=float),
            "fault_active": effects.active,
            "fault_type": effects.fault_type,
        },
        index=power_w.index,
    )


def fault_events(
    faults: list[FaultSpec] | tuple[FaultSpec, ...], device_id: str, source: str = "synthetic"
) -> pd.DataFrame:
    """The ``fault_labels`` table of ADR #187: one row per fault, with a stable ``fault_id``."""
    rows = [
        {
            "fault_id": str(
                uuid.uuid5(
                    uuid.NAMESPACE_URL, f"solarops-fault/{device_id}/{f.type}/{f.start.isoformat()}"
                )
            ),
            "device_id": device_id,
            "type": f.type,
            "start": pd.Timestamp(f.start),
            "end": pd.Timestamp(f.end),
            "severity": f.severity,
            "source": source,
        }
        for f in faults
    ]
    return pd.DataFrame(rows, columns=EVENT_COLUMNS)


def daily_rain(weather: pd.DataFrame, *, utc_offset_hours: float) -> pd.Series:
    """Precipitation sum per local day from hourly weather (``precipitation_mm``, UTC index)."""
    if "precipitation_mm" not in weather.columns:
        raise ValueError("weather has no precipitation_mm column")
    local = pd.DatetimeIndex(weather.index + timedelta(hours=utc_offset_hours)).tz_localize(None)
    return (
        weather["precipitation_mm"]
        .groupby(local.normalize())
        .sum(min_count=1)
        .rename("precipitation_mm")
    )


def _first_rain(
    rain_days: pd.DatetimeIndex, start: datetime, utc_offset_hours: float
) -> datetime | None:
    """Start (UTC) of the first local day after ``start`` with rain >= the reset threshold."""
    start_day = (
        pd.Timestamp(start + timedelta(hours=utc_offset_hours)).tz_localize(None).normalize()
    )
    later = rain_days[rain_days > start_day]
    if later.empty:
        return None
    return (later[0] - timedelta(hours=utc_offset_hours)).tz_localize("UTC").to_pydatetime()


def _whole_hours(rng: np.random.Generator, low_h: float, high_h: float) -> timedelta:
    """A uniform duration rounded to whole hours, so faults start and end on the hour."""
    return timedelta(hours=round(float(rng.uniform(low_h, high_h))))


def sample_faults(
    start: datetime,
    end: datetime,
    *,
    seed: int,
    string_count: int,
    events_per_year: float = DEFAULT_EVENTS_PER_YEAR,
    utc_offset_hours: float = 0.0,
    daily_rain_mm: pd.Series | None = None,
    mix: dict[str, float] | None = None,
) -> list[FaultSpec]:
    """Seeded, non-overlapping faults in ``[start, end)`` with the parameters of ADR #187.

    Onsets form a Poisson process (``events_per_year``) that pauses while a fault is active.
    ``daily_rain_mm`` (local days, see ``daily_rain``) ends a soiling episode on the first day
    with >= 5 mm; episodes shorter than 20 days are then dropped. A fault running past
    ``end`` is cut at ``end``. Faults given separately (e.g. ``--fault``) are not avoided.
    """
    if start.tzinfo is None or end.tzinfo is None:
        raise ValueError("start and end must be timezone-aware")
    if events_per_year <= 0:
        raise ValueError("events_per_year must be positive")
    if string_count < 1:
        raise ValueError("string_count must be >= 1")
    mix = mix or FAULT_MIX
    kinds = list(mix)
    weights = np.array([mix[k] for k in kinds], dtype=float)
    weights /= weights.sum()
    rain_days = pd.DatetimeIndex([])
    if daily_rain_mm is not None:
        rain = daily_rain_mm[daily_rain_mm >= SOILING_RAIN_RESET_MM]
        rain_days = pd.DatetimeIndex(rain.index).tz_localize(None).normalize().sort_values()

    rng = np.random.default_rng(seed)
    faults: list[FaultSpec] = []
    t = start
    while True:
        t = t + timedelta(days=float(rng.exponential(365 / events_per_year)))
        t = pd.Timestamp(t).ceil("h").to_pydatetime()  # never before the previous end
        if t >= end:
            return faults
        kind = str(rng.choice(kinds, p=weights))
        string_index = int(rng.integers(0, string_count))
        params: dict[str, float] = {}
        if kind == "soiling":
            length = _whole_hours(rng, 20 * 24, 90 * 24)
            params = {"severity": 0.25, "rate_per_day": float(rng.uniform(0.001, 0.003))}
        elif kind == "shading":
            length = _whole_hours(rng, 14 * 24, 60 * 24)
            params = {
                "severity": float(rng.uniform(0.2, 0.6)),
                "window_center_h": float(rng.uniform(8, 16)),
                "window_hours": float(rng.uniform(2, 4)),
            }
        elif kind == "string_outage":
            length = _whole_hours(rng, 1 * 24, 14 * 24)
            params = {"severity": 1.0}
        elif kind == "derating":
            length = _whole_hours(rng, 3 * 24, 21 * 24)
            params = {"severity": float(rng.uniform(0.2, 0.4))}
        else:
            length = _whole_hours(rng, 1, 48)
            params = {"severity": 1.0}
        fault_end = t + length
        if kind == "soiling" and len(rain_days):
            rain_at = _first_rain(rain_days, t, utc_offset_hours)
            if rain_at is not None and rain_at < fault_end:
                fault_end = rain_at
                if fault_end - t < timedelta(days=MIN_SOILING_DAYS):
                    t = fault_end
                    continue
        fault_end = min(fault_end, end)
        faults.append(
            FaultSpec(kind, t, fault_end, string_index=string_index, **params)  # type: ignore[arg-type]
        )
        t = fault_end
