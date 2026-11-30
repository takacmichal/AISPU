"""Spike #461: profile of the DKASC Alice Springs data and the class mix of the 14-day target.

Reads the yearly files ``Alice_Springs_2023.csv`` and ``Alice_Springs_2024.csv`` (5-minute
data of all arrays, downloaded by hand into ``ml/data/dkasc/``, not in git, ADR #178) and
prints the facts behind ADR #461: units, night values, gaps, healthy arrays, real fault
episodes, the weather station, and a rough estimate of the classes for several fault rates.

The class estimate approximates the daily loss of each fault type (no physical model), so it
only sizes the dataset; the exact labels come from the dataset builder (#465).

Run: ``uv run python experiments/spike_461_dkasc_dataset.py [--data-dir data/dkasc]``
"""

from __future__ import annotations

import argparse
import json
from datetime import UTC, datetime
from pathlib import Path

import numpy as np
import pandas as pd

from solarops_ml.simulator.faults import sample_faults

# Fixed-mount arrays in operation 2023-2024: DKASC source id -> (array number, kWp, year).
# Source ids are the column prefixes of the yearly files and the values of the download form.
FIXED_ARRAYS: dict[int, tuple[str, float, int]] = {
    61: ("23", 5.4, 2010), 72: ("26", 5.5, 2013), 212: ("25", 5.8, 2016),
    213: ("24", 6.1, 2016), 52: ("33", 5.5, 2012), 63: ("34", 5.3, 2012),
    64: ("37", 5.5, 2016), 58: ("36", 5.2, 2016), 214: ("32", 5.3, 2016),
    74: ("31", 5.0, 2013), 73: ("35", 5.5, 2014), 59: ("38", 5.9, 2017),
    71: ("18", 5.2, 2011), 56: ("30", 5.6, 2013), 55: ("29", 6.0, 2013),
    90: ("14", 5.4, 2008), 93: ("8", 6.0, 2008), 69: ("17", 6.3, 2010),
    218: ("9A", 5.2, 2017), 70: ("3", 5.0, 2008), 84: ("12", 5.1, 2008),
    106: ("11", 5.0, 2008), 79: ("7", 7.0, 2008), 92: ("13", 5.3, 2009),
    85: ("10", 5.8, 2009), 67: ("21", 4.9, 2010), 98: ("19", 5.0, 2010),
    68: ("20", 5.0, 2010),
}  # fmt: skip
WEATHER = "101_DKA_WeatherStation_"
RAIN = WEATHER + "Weather_Daily_Rainfall"
TEMP = WEATHER + "Weather_Temperature_Celsius"
EPISODE_RATIO = 0.85  # daily ratio to the own median that marks a real episode
EPISODE_DAYS = 7
HORIZON_DAYS = 14
LOSS_LABEL = 0.05  # daily energy loss that counts as an undesired state (target)
LOSS_DETECTOR = 0.15  # loss the ADR #194 detector already reacts to
HOT_DAY_C = 33.0  # daily max air temperature at which a module exceeds 65 C around noon
STRINGS = 2  # assumed strings of a ~5 kWp array (not in the DKASC metadata)


def load(data_dir: Path) -> pd.DataFrame:
    frames = [
        pd.read_csv(data_dir / f"Alice_Springs_{year}.csv", parse_dates=["timestamp"]).set_index(
            "timestamp"
        )
        for year in (2023, 2024)
    ]
    data = pd.concat(frames)
    data = data[~data.index.duplicated()]
    full = pd.date_range("2023-01-01", "2024-12-31 23:55", freq="5min", name="timestamp")
    return data.reindex(full)


def power(data: pd.DataFrame) -> pd.DataFrame:
    columns = {}
    for source in FIXED_ARRAYS:
        match = [
            c for c in data.columns if c.startswith(f"{source}_") and c.endswith("_Active_Power")
        ]
        columns[source] = data[match[0]]
    return pd.DataFrame(columns)


def episodes(ratio: pd.Series) -> list[dict[str, object]]:
    low = ratio < EPISODE_RATIO
    groups = (low != low.shift()).cumsum()
    found = []
    for _, days in low.groupby(groups):
        if days.iloc[0] and len(days) >= EPISODE_DAYS:
            found.append(
                {
                    "start": str(days.index[0].date()),
                    "end": str(days.index[-1].date()),
                    "days": len(days),
                    "median_ratio": round(float(ratio[days.index].median()), 2),
                }
            )
    return found


def class_mix(
    rain: pd.Series, tmax: pd.Series, arrays: int, rate: float, replicas: int
) -> dict[str, int]:
    """Approximate labels per array-day for ``rate`` faults per array and year."""
    days = pd.date_range("2023-01-01", "2024-12-31", freq="D")
    counts: dict[str, int] = {}
    for array in range(arrays * replicas):
        faults = sample_faults(
            datetime(2023, 1, 1, tzinfo=UTC), datetime(2025, 1, 1, tzinfo=UTC),
            seed=1000 + array, string_count=STRINGS, events_per_year=rate,
            utc_offset_hours=9.5, daily_rain_mm=rain,
        )  # fmt: skip
        loss = np.zeros(len(days))
        kind = np.full(len(days), "none", dtype=object)
        detected = np.zeros(len(days), dtype=bool)
        for fault in faults:
            start = pd.Timestamp(fault.start).tz_localize(None).normalize()
            end = pd.Timestamp(fault.end).tz_localize(None).normalize()
            inside = np.asarray((days >= start) & (days <= end))
            n = int(inside.sum())
            if fault.type == "soiling":
                elapsed = np.asarray((days[inside] - start).days, dtype=float)
                day_loss = np.minimum(fault.severity, fault.rate_per_day * elapsed)
                hourly_15 = day_loss >= LOSS_DETECTOR
            elif fault.type == "shading":
                # String loss / strings, only in a window of a ~10 h production day.
                day_loss = np.full(n, fault.severity / STRINGS * fault.window_hours / 10)
                hourly_15 = np.full(n, fault.severity / STRINGS >= LOSS_DETECTOR)
            elif fault.type == "derating":
                hot = (tmax.reindex(days[inside]) >= HOT_DAY_C).to_numpy()
                day_loss = np.where(hot, (fault.severity - 0.1) * 0.4, 0.0)
                hourly_15 = hot & (fault.severity >= 0.25)
            elif fault.type == "string_outage":
                day_loss = np.full(n, 1 / STRINGS)
                hourly_15 = np.full(n, True)
            else:
                day_loss = np.full(n, 1.0)
                hourly_15 = np.full(n, True)
            loss[inside] = np.maximum(loss[inside], day_loss)
            kind[inside] = np.where(day_loss >= LOSS_LABEL, fault.type, kind[inside])
            detected[inside] |= hourly_15
        bad = loss >= LOSS_LABEL
        for i in range(len(days)):
            if detected[i]:
                continue  # the underproduction detector already handles this day
            future = np.flatnonzero(bad[i + 1 : i + 1 + HORIZON_DAYS])
            label = str(kind[i + 1 + future[0]]) if len(future) else "none"
            counts[label] = counts.get(label, 0) + 1
    return counts


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data-dir", type=Path, default=Path("data/dkasc"))
    parser.add_argument("--out", type=Path, default=Path("reports/spike-461-dkasc.json"))
    args = parser.parse_args()

    data = load(args.data_dir)
    p = power(data)
    kwp = pd.Series({s: v[1] for s, v in FIXED_ARRAYS.items()})
    present = data.notna().any(axis=1)
    specific = p.clip(lower=0).resample("D").sum() * 5 / 60 / kwp  # kWh/kWp, power in kW
    ratio = specific.div(specific.median(axis=1), axis=0)
    own = ratio.div(ratio.median())
    real = {str(s): e for s in FIXED_ARRAYS if (e := episodes(own[s]))}
    healthy = [s for s in FIXED_ARRAYS if str(s) not in real]
    weather = data[[c for c in data.columns if c.startswith(WEATHER)]]
    rain = data[RAIN].resample("D").max().fillna(0)
    tmax = data[TEMP].resample("D").max()
    dry = (rain < 5).astype(int).groupby((rain >= 5).cumsum()).sum()

    result = {
        "rows_5min": {str(y): int(present[str(y)].sum()) for y in (2023, 2024)},
        "expected_rows_5min": {"2023": 105120, "2024": 105408},
        "max_power_per_kwp": (p.max() / kwp).describe()[["min", "50%", "max"]].round(2).to_dict(),
        "night_negative_share": round(float((p[p.index.hour < 4] < 0).mean().mean()), 3),
        "min_power_kw": round(float(p.min().min()), 3),
        "missing_share_median": round(float(p.isna().mean().median()), 3),
        "real_episodes": real,
        "healthy_arrays": [f"{s} (pole {FIXED_ARRAYS[s][0]})" for s in healthy],
        "healthy_array_days": len(healthy) * len(specific),
        "weather_missing_share": {
            c.removeprefix(WEATHER): round(float(v), 3) for c, v in weather.isna().mean().items()
        },
        "rain_days_ge_5mm": int((rain >= 5).sum()),
        "longest_dry_spell_days": int(dry.max()),
        "class_mix": {
            f"{rate}/yr x{replicas}": class_mix(rain, tmax, len(healthy), rate, replicas)
            for rate, replicas in ((4, 1), (6, 1), (8, 1), (6, 3))
        },
    }
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(result, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
