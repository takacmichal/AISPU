"""ETL of the DKA Solar Centre Alice Springs yearly files (ADR #178 and #461, issue #465).

The yearly export ``Alice_Springs_<year>.csv`` has one row per 5 minutes in local time
(Australia/Darwin, UTC+09:30, no daylight saving) and columns ``<source id>_<meter>_<quantity>``;
``Active_Power`` is in kW. ``clean`` turns it into hourly AC power in W per array (hour labelled
by its start in UTC, ADR #189; an hour needs >= 9 of 12 samples, ADR #183), hourly weather of
the site station and the daily rain per local day, and records how many rows each step changed.
"""

from __future__ import annotations

from collections.abc import Iterable, Mapping
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np
import pandas as pd

UTC_OFFSET_HOURS = 9.5
SAMPLES_PER_HOUR = 12
MIN_SAMPLES_PER_HOUR = 9
# Physically possible ranges; values outside are measurement errors (ADR #183). Cloud edges can
# lift a 5-minute value somewhat above the rated power and GHI up to ~1 500 W/m2.
MAX_POWER_PER_KWP = 1.25
IRRADIANCE_RANGE_WM2 = (0.0, 1600.0)
TEMPERATURE_RANGE_C = (-15.0, 55.0)
POWER_SUFFIX = "_Active_Power"
WEATHER_PREFIX = "101_DKA_WeatherStation_"
WEATHER_COLUMNS = {
    "Global_Horizontal_Radiation": "ghi_wm2",
    "Radiation_Global_Tilted": "gti_wm2",
    "Weather_Temperature_Celsius": "temp_air_c",
    "Weather_Daily_Rainfall": "rain_day_mm",
}


@dataclass(frozen=True)
class ArraySpec:
    """A DKASC array: its number on the site map, DC capacity and year of installation."""

    array: str
    kwp: float
    installed: int


# Fixed-mount arrays without a fault episode in 2023-2024 (ADR #461), keyed by source id.
HEALTHY_ARRAYS: dict[int, ArraySpec] = {
    61: ArraySpec("23", 5.4, 2010), 213: ArraySpec("24", 6.1, 2016),
    52: ArraySpec("33", 5.5, 2012), 63: ArraySpec("34", 5.3, 2012),
    58: ArraySpec("36", 5.2, 2016), 214: ArraySpec("32", 5.3, 2016),
    74: ArraySpec("31", 5.0, 2013), 73: ArraySpec("35", 5.5, 2014),
    71: ArraySpec("18", 5.2, 2011), 56: ArraySpec("30", 5.6, 2013),
    55: ArraySpec("29", 6.0, 2013), 93: ArraySpec("8", 6.0, 2008),
    69: ArraySpec("17", 6.3, 2010), 218: ArraySpec("9A", 5.2, 2017),
    70: ArraySpec("3", 5.0, 2008), 84: ArraySpec("12", 5.1, 2008),
    92: ArraySpec("13", 5.3, 2009), 85: ArraySpec("10", 5.8, 2009),
    98: ArraySpec("19", 5.0, 2010),
}  # fmt: skip
# Fixed-mount arrays with real episodes (validation only, never training; ADR #461).
REAL_EPISODE_ARRAYS: dict[int, ArraySpec] = {
    212: ArraySpec("25", 5.8, 2016), 59: ArraySpec("38", 5.9, 2017),
    64: ArraySpec("37", 5.5, 2016), 67: ArraySpec("21", 4.9, 2010),
    72: ArraySpec("26", 5.5, 2013), 90: ArraySpec("14", 5.4, 2008),
    106: ArraySpec("11", 5.0, 2008), 79: ArraySpec("7", 7.0, 2008),
    68: ArraySpec("20", 5.0, 2010),
}  # fmt: skip


@dataclass(frozen=True)
class CleaningStep:
    """One cleaning step: rows before and after, and how many values it changed."""

    step: str
    rows_before: int
    rows_after: int
    affected: int = 0
    note: str = ""


@dataclass(frozen=True)
class EtlResult:
    power_w: pd.DataFrame  # hourly mean AC power in W, columns = source ids (str)
    weather: pd.DataFrame  # hourly ghi_wm2, gti_wm2, temp_air_c (station)
    rain_mm: pd.Series  # rain per local day (index ``local_date``, naive dates)
    steps: list[CleaningStep] = field(default_factory=list)


def _source(column: str) -> int | None:
    head = column.split("_", 1)[0]
    return int(head) if head.isdigit() else None


def read_yearly(paths: Iterable[Path], arrays: Mapping[int, ArraySpec]) -> pd.DataFrame:
    """Read the power columns of ``arrays`` and the station weather from yearly files.

    Returns a frame indexed by the local timestamp (naive, as in the file) with one column per
    array (``str`` source id, kW) and the weather columns renamed (see ``WEATHER_COLUMNS``).
    """
    wanted = set(arrays)

    def use(column: str) -> bool:
        if column == "timestamp":
            return True
        if column.startswith(WEATHER_PREFIX):
            return column.removeprefix(WEATHER_PREFIX) in WEATHER_COLUMNS
        return column.endswith(POWER_SUFFIX) and _source(column) in wanted

    frames = []
    meters: set[int] = set()  # all power meters in the files, kept or not
    for path in paths:
        for column in pd.read_csv(path, nrows=0).columns:
            if column.endswith(POWER_SUFFIX) and (source := _source(column)) is not None:
                meters.add(source)
        frame = pd.read_csv(path, usecols=use, parse_dates=["timestamp"], index_col="timestamp")
        renamed = {}
        for column in frame.columns:
            if column.startswith(WEATHER_PREFIX):
                renamed[column] = WEATHER_COLUMNS[column.removeprefix(WEATHER_PREFIX)]
            else:
                renamed[column] = str(_source(column))
        frames.append(frame.rename(columns=renamed))
    raw = pd.concat(frames)
    missing = [str(s) for s in arrays if str(s) not in raw.columns]
    if missing:
        raise ValueError(f"arrays missing in the files: {missing}")
    raw = raw[[str(s) for s in arrays] + [c for c in WEATHER_COLUMNS.values() if c in raw]]
    raw.attrs["power_meters_in_files"] = len(meters)
    return raw


def clean(raw: pd.DataFrame, arrays: Mapping[int, ArraySpec]) -> EtlResult:
    """Clean 5-minute local data into hourly UTC power, weather and daily rain."""
    steps: list[CleaningStep] = []
    power_cols = [str(s) for s in arrays]
    n = len(raw)
    steps.append(CleaningStep("load", n, n, note="5-minute rows of the yearly files"))

    data = raw[~raw.index.duplicated(keep="first")].sort_index()
    steps.append(CleaningStep("duplicates", n, len(data), n - len(data), "duplicate timestamps"))

    empty = data.isna().all(axis=1)
    before = len(data)
    data = data[~empty]
    steps.append(
        CleaningStep("empty_rows", before, len(data), int(empty.sum()), "rows without any value")
    )

    available = int(raw.attrs.get("power_meters_in_files", len(power_cols)))
    steps.append(
        CleaningStep(
            "arrays", len(data), len(data), max(available - len(power_cols), 0),
            f"{len(power_cols)} of {available} power meters kept (fixed-mount arrays of ADR #461; "
            "trackers, CPV, discontinued arrays and site totals left out)",
        )
    )  # fmt: skip

    kwp = pd.Series({str(s): a.kwp for s, a in arrays.items()})
    data = data.copy()
    too_high = data[power_cols] > kwp * MAX_POWER_PER_KWP
    weather_bad = pd.DataFrame(False, index=data.index, columns=[])
    for column in ("ghi_wm2", "gti_wm2"):
        if column in data:
            weather_bad[column] = (
                ~data[column].between(*IRRADIANCE_RANGE_WM2) & data[column].notna()
            )
    if "temp_air_c" in data:
        weather_bad["temp_air_c"] = (
            ~data["temp_air_c"].between(*TEMPERATURE_RANGE_C) & data["temp_air_c"].notna()
        )
    data[power_cols] = data[power_cols].mask(too_high)
    for column in weather_bad.columns:
        data[column] = data[column].mask(weather_bad[column])
    steps.append(
        CleaningStep(
            "outliers", len(data), len(data),
            int(too_high.sum().sum()) + int(weather_bad.sum().sum()),
            f"power > {MAX_POWER_PER_KWP} x kWp, irradiance outside {IRRADIANCE_RANGE_WM2} W/m2 "
            f"and air temperature outside {TEMPERATURE_RANGE_C} C set to missing",
        )
    )  # fmt: skip

    power = data[power_cols]
    negative = power < 0
    power = power.clip(lower=0) * 1000  # kW -> W; negatives are the meters' own consumption
    steps.append(
        CleaningStep(
            "negative_power", len(data), len(data), int(negative.sum().sum()),
            "negative power values (night self-consumption) set to 0",
        )
    )  # fmt: skip

    # Local rain is a cumulative daily value; the maximum of the local day is the day's total.
    rain = (
        data["rain_day_mm"].groupby(data.index.normalize()).max() if "rain_day_mm" in data else None
    )

    utc = pd.DatetimeIndex(data.index - pd.Timedelta(hours=UTC_OFFSET_HOURS)).tz_localize("UTC")
    hour = utc.floor("h")
    power.index = hour
    counts = power.notna().groupby(level=0).sum()
    hourly = power.groupby(level=0).mean().where(counts >= MIN_SAMPLES_PER_HOUR)
    full = pd.date_range(hourly.index.min(), hourly.index.max(), freq="h", name="hour_start_utc")
    hourly = hourly.reindex(full)
    invalid = int(hourly.isna().sum().sum())
    steps.append(
        CleaningStep(
            "hourly", len(data), len(hourly), invalid,
            f"local time -> UTC, 5 min -> hour; array-hours with < {MIN_SAMPLES_PER_HOUR} of "
            f"{SAMPLES_PER_HOUR} samples or missing are empty",
        )
    )  # fmt: skip

    weather_cols = [c for c in ("ghi_wm2", "gti_wm2", "temp_air_c") if c in data]
    weather = data[weather_cols].copy()
    weather.index = hour
    w_counts = weather.notna().groupby(level=0).sum()
    weather = weather.groupby(level=0).mean().where(w_counts >= MIN_SAMPLES_PER_HOUR).reindex(full)

    if rain is None:
        rain = pd.Series(np.nan, index=pd.DatetimeIndex([]))
    rain.index = pd.DatetimeIndex(rain.index, name="local_date")
    return EtlResult(hourly, weather, rain.rename("rain_mm"), steps)


def hourly_production(power_w: pd.DataFrame) -> pd.DataFrame:
    """Long format ``hour_start_utc, array_id, power_w`` of ``ml/README.md`` (training input)."""
    long = (
        power_w.rename_axis("hour_start_utc")
        .reset_index()
        .melt(id_vars="hour_start_utc", var_name="array_id", value_name="power_w")
    )
    return long.sort_values(["array_id", "hour_start_utc"], kind="stable").reset_index(drop=True)
