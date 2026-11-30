"""Demo plants (issue #480): how often does the real risk model alert, depending on the date?

``scripts/demo/reset-demo.py`` simulates 30 days of production from the real weather before the
reset, so the result depends on the day of the demo. This script repeats the calculation of the
application for 52 weekly dates: hourly production from the energy counter (at least 9 of 12
samples, whole Wh), the physical prediction, ``daily_features`` and the stored model. Days with an
underproduction alarm or too few valid hours do not count, the application skips them as well.

The plants and faults are those of the demo and stay within ADR #187:

* ``healthy``: no fault,
* ``soiling``: 0.3 % per day since the last local day with >= 5 mm of rain, which cleans the
  panels (so there is little of it after rain),
* ``shading``: one of two strings loses 20 % for 4 hours around noon.

The dates are not chosen by the result. Weather: Open-Meteo archive (CC BY 4.0).

Run: ``uv run python -m solarops_ml.weather fetch --lat 48.31 --lon 18.08 --start 2025-08-01
--end 2026-11-30 --source archive --format csv --out data/weather/demo-480.csv`` and then
``uv run python experiments/demo_480_plants.py``. It needs the stored model (``maintenance train``).
"""

from __future__ import annotations

import argparse
import json
from collections import Counter
from datetime import UTC, date, datetime, timedelta
from pathlib import Path
from typing import Any
from zoneinfo import ZoneInfo

import numpy as np
import pandas as pd

from solarops_ml.maintenance.dataset import NOCT_RISE, daily_features, detector_days
from solarops_ml.maintenance.registry import RiskModel, load_current, risk_model_dir
from solarops_ml.prediction.features import PlantSpec, build_features, from_open_meteo
from solarops_ml.prediction.model import PhysicalModel
from solarops_ml.simulator import SimulatorConfig, simulate
from solarops_ml.simulator.faults import SOILING_RAIN_RESET_MM, FaultSpec
from solarops_ml.weather import read_dataset

LATITUDE, LONGITUDE, TILT, AZIMUTH, AC_KW = 48.31, 18.08, 35, 0, 10.0
ZONE = ZoneInfo("Europe/Bratislava")
DAYS = 30
MAX_SOILING_DAYS = 90
PLANT_ID = "00000000-0000-0000-0000-000000000480"
# scenario: (kWp of the demo plant, seed of its simulation), the same as in reset-demo.py
PLANTS = {"healthy": (10.8, 483), "soiling": (9.9, 481), "shading": (9.0, 482)}


def faults(scenario: str, end: datetime, daily_rain: pd.Series) -> list[FaultSpec]:
    """Faults of the demo reset on the day that starts at ``end`` (00:00 UTC)."""
    if scenario == "soiling":
        day = end.date() - timedelta(days=1)
        earliest = day - timedelta(days=MAX_SOILING_DAYS)
        wet = [d for d, mm in daily_rain.items() if d <= day and mm >= SOILING_RAIN_RESET_MM]
        first = max(earliest, max(wet) + timedelta(days=1)) if wet else earliest
        start = datetime(first.year, first.month, first.day, tzinfo=UTC)
        return [FaultSpec("soiling", start, end, 0.25, rate_per_day=0.003)] if start < end else []
    if scenario == "shading":
        start = end - timedelta(days=DAYS)
        return [FaultSpec("shading", start, end, 0.2, window_center_h=12, window_hours=4)]
    return []


def evaluate(
    scenario: str, end: datetime, weather: pd.DataFrame, daily_rain: pd.Series, model: RiskModel
) -> dict[str, Any]:
    kwp, seed = PLANTS[scenario]
    start, day = end - timedelta(days=DAYS), end.date() - timedelta(days=1)
    offset = end.astimezone(ZONE).utcoffset() / timedelta(hours=1)
    index = pd.date_range(start, end, freq="h", inclusive="left")
    window = weather.reindex(index)
    plant = PlantSpec(
        latitude=LATITUDE, longitude=LONGITUDE, capacity_kwp=kwp, tilt=TILT, azimuth=AZIMUTH,
        dc_ac_ratio=kwp / AC_KW,
    )  # fmt: skip
    # The backend sends GHI, DNI and DHI, not the plane irradiance.
    inputs = build_features(window.drop(columns=["gti_wm2"]), plant, poa_source="auto")
    config = SimulatorConfig(
        device_id=PLANT_ID, latitude=LATITUDE, longitude=LONGITUDE, tilt=TILT, azimuth=AZIMUTH,
        capacity_kwp=kwp, dc_ac_ratio=kwp / AC_KW, seed=seed,
        utc_offset_hours=round(LONGITUDE / 15 * 2) / 2,  # default of the simulator CLI
    )  # fmt: skip
    injected = faults(scenario, end, daily_rain)
    total = simulate(config, start, end, injected, weather=weather).readings["total_wh"]
    # Like ProductionService: a reading covers the 5 minutes before its timestamp and its energy
    # is the growth of the counter.
    energy = pd.Series(
        total.diff().clip(lower=0).fillna(0).to_numpy(), index=total.index - pd.Timedelta(minutes=5)
    )
    hourly = energy.groupby(energy.index.floor("h")).agg(["sum", "size"])
    whole_wh = np.floor(hourly["sum"].round(6) + 0.5)
    hours = pd.DataFrame(
        {
            # Like ProductionService (whole Wh, halves up) and the ML service (0.1 W).
            "actual_power_w": whole_wh.where(hourly["size"] >= 9).reindex(index),
            "expected_power_w": PhysicalModel().predict_power_w(inputs).round(1),
            "ghi_wm2": window["ghi_wm2"],
            "cell_temp_c": window["temp_air_c"] + window["ghi_wm2"] * NOCT_RISE,
        },
        index=index,
    )
    hours = hours[hours.index.tz_convert(ZONE).date <= day]
    local_day = (index + pd.Timedelta(hours=offset)).tz_localize(None).normalize()
    rain = window["precipitation_mm"].groupby(local_day).sum()
    rated = kwp * 1000
    features = daily_features(
        hours, rain, rated_w=rated, installed=day.year, utc_offset_hours=offset
    ).loc[pd.Timestamp(day)]

    result: dict[str, Any] = {"day": str(day), "r_day": round(float(features["r_day"]), 4)}
    if features["valid_hours"] < 4:
        return result | {"status": "too_few_hours"}
    alarms = detector_days(hours, rated_w=rated, installation_id=PLANT_ID, utc_offset_hours=offset)
    if pd.Timestamp(day) in alarms:
        return result | {"status": "alarm"}
    probabilities = model.probabilities(features.to_dict())
    risk = 1 - probabilities.pop("none")
    return result | {
        "status": "alert" if risk >= model.threshold else "below",
        "risk": round(risk, 4),
        "cause": max(probabilities, key=lambda name: probabilities[name]),
    }


def summarize(rows: list[dict[str, Any]]) -> dict[str, Any]:
    alerts = [row for row in rows if row["status"] == "alert"]
    risks = [row["risk"] for row in rows if "risk" in row]
    return {
        "dates": len(rows),
        "status": dict(Counter(row["status"] for row in rows)),
        "causes_of_alerts": dict(Counter(row["cause"] for row in alerts)),
        "median_risk": round(float(np.median(risks)), 4),
        "max_risk": round(max(risks), 4),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--weather", type=Path, default=Path("data/weather/demo-480.csv"))
    parser.add_argument("--last", type=date.fromisoformat, default=date(2026, 11, 30))
    parser.add_argument("--dates", type=int, default=52, help="number of weekly demo dates")
    parser.add_argument("--out", type=Path, default=Path("reports/demo-480-plants.json"))
    args = parser.parse_args()

    weather = from_open_meteo(read_dataset(args.weather))
    daily_rain = weather["precipitation_mm"].groupby(weather.index.tz_convert(ZONE).date).sum()
    model = load_current(risk_model_dir())
    last = datetime(args.last.year, args.last.month, args.last.day, tzinfo=UTC)
    report: dict[str, Any] = {
        "model_version": model.version,
        "threshold": model.threshold,
        "last_demo_date": str(args.last),
        "plants": {},
    }
    for scenario, (kwp, seed) in PLANTS.items():
        rows = [
            evaluate(scenario, last - timedelta(weeks=week), weather, daily_rain, model)
            for week in range(args.dates)
        ]
        winter = [row for row in rows if row["day"][5:7] in ("11", "12", "01", "02")]
        report["plants"][scenario] = {
            "kwp": kwp,
            "seed": seed,
            "all_dates": summarize(rows),
            "november_to_february": summarize(winter),
            "last_date": rows[0],
            "not_alerting": [row["day"] for row in rows if row["status"] != "alert"],
        }
    args.out.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    for scenario, plant in report["plants"].items():
        print(scenario, plant["kwp"], "kWp")
        for key in ("all_dates", "november_to_february", "last_date"):
            print("  ", key, plant[key])


if __name__ == "__main__":
    main()
