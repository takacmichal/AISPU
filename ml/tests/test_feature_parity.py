"""Shared fixture of the daily features (issue #471).

The backend computes the features of ``POST /v1/maintenance/risk`` in C#, the model was trained
on ``daily_features``. Both are tested against one committed file, so a change of only one of
them fails. After a deliberate change of the features regenerate it and adapt the C# code::

    UPDATE_FEATURE_FIXTURE=1 uv run pytest tests/test_feature_parity.py
"""

from __future__ import annotations

import json
import os
from pathlib import Path

import numpy as np
import pandas as pd
import pytest

from solarops_ml.maintenance.api import DailyFeatures
from solarops_ml.maintenance.dataset import NOCT_RISE, daily_features

FIXTURE = (
    Path(__file__).resolve().parents[2]
    / "tests/SolarOps.Api.Tests/Unit/Maintenance/daily-features.json"
)
RATED_W = 5000.0
INSTALLED = 2020
UTC_OFFSET_HOURS = 2  # Europe/Bratislava, the whole period is summer time
FIRST_DAY = pd.Timestamp("2026-06-01")
DAYS = 45
NO_DATA_DAY = 15
# Short history (nulls), outage, around the day without data, shade, heat, soiling after rain.
CHECKED_DAYS = [1, 2, 5, 9, 14, 16, 20, 25, 30, 38, 44]


def make_hours() -> pd.DataFrame:
    rng = np.random.default_rng(471)
    start = (FIRST_DAY - pd.Timedelta(hours=UTC_OFFSET_HOURS)).tz_localize("UTC")
    index = pd.date_range(start, periods=24 * DAYS, freq="h")
    day = np.arange(len(index)) // 24
    hour = np.arange(len(index)) % 24
    sun = np.clip(np.sin(np.pi * (hour - 5) / 15), 0, None) * ((hour > 5) & (hour < 20))
    clouds = rng.uniform(0.4, 1.0, DAYS)[day] * rng.uniform(0.85, 1.0, len(index))
    ghi = np.round(950 * sun * clouds, 1)
    air = np.round(18 + 14 * sun + np.where((day >= 24) & (day <= 31), 8, 0), 1)
    expected = np.round(4600 * sun * clouds, 1)
    loss = np.where(day >= 33, 0.004 * (day - 33), 0.0)  # soiling
    loss = np.where((day >= 19) & (day <= 22) & (hour >= 14) & (hour <= 17), 0.4, loss)  # shade
    loss = np.where((day >= 24) & (air + ghi / 32 > 65), 0.2, loss)  # derating
    actual = np.round(expected * (1 - loss) * rng.normal(1, 0.02, len(index)), 1)
    actual = np.where((day == 9) & (hour >= 10) & (hour <= 12), 0.0, actual)  # outage
    frame = pd.DataFrame(
        {
            "actual_power_w": actual,
            "expected_power_w": expected,
            "ghi_wm2": ghi,
            "temp_air_c": air,
        },
        index=index,
    )
    gaps = (day == NO_DATA_DAY) | ((day % 7 == 2) & (hour == 11))
    frame.loc[gaps, "actual_power_w"] = np.nan
    return frame


def make_rain() -> pd.Series:
    rain = pd.Series(0.0, index=pd.date_range(FIRST_DAY, periods=DAYS, freq="D"))
    rain.iloc[[3, 12, 13, 33]] = [4.9, 5.0, 2.5, 12.3]
    return rain


def build() -> dict:
    hours, rain = make_hours(), make_rain()
    frame = hours.assign(cell_temp_c=hours["temp_air_c"] + hours["ghi_wm2"] * NOCT_RISE)
    features = daily_features(
        frame, rain, rated_w=RATED_W, installed=INSTALLED, utc_offset_hours=UTC_OFFSET_HOURS
    )
    cases = []
    for number in CHECKED_DAYS:
        day = FIRST_DAY + pd.Timedelta(days=number)
        row = features.loc[day].drop(["doy_sin", "doy_cos"])
        payload = {k: None if pd.isna(v) else float(v) for k, v in row.items()}
        checked = DailyFeatures.model_validate(payload)  # the real contract of the endpoint
        cases.append({"localDate": str(day.date()), "features": checked.model_dump(by_alias=True)})
    return {
        "timeZone": "Europe/Bratislava",
        "ratedPowerW": RATED_W,
        "installedYear": INSTALLED,
        "rain": {str(d.date()): float(mm) for d, mm in rain[rain > 0].items()},
        "hours": [
            {
                "hourStart": stamp.strftime("%Y-%m-%dT%H:%M:%SZ"),
                "actualPowerW": None if pd.isna(row.actual_power_w) else row.actual_power_w,
                "expectedPowerW": row.expected_power_w,
                "ghiWm2": row.ghi_wm2,
                "temperatureC": row.temp_air_c,
            }
            for stamp, row in zip(hours.index, hours.itertuples(), strict=True)
        ],
        "cases": cases,
    }


def test_backend_fixture_matches_daily_features() -> None:
    built = build()
    if os.environ.get("UPDATE_FEATURE_FIXTURE"):
        head = {k: v for k, v in built.items() if k != "hours"}
        text = json.dumps(head, indent=2)[:-2]
        rows = ",\n".join("    " + json.dumps(row) for row in built["hours"])
        FIXTURE.write_text(f'{text},\n  "hours": [\n{rows}\n  ]\n}}\n', encoding="utf-8")
    stored = json.loads(FIXTURE.read_text(encoding="utf-8"))

    for key in ("timeZone", "ratedPowerW", "installedYear", "rain", "hours"):
        assert stored[key] == built[key], key
    assert [c["localDate"] for c in stored["cases"]] == [c["localDate"] for c in built["cases"]]
    for old, new in zip(stored["cases"], built["cases"], strict=True):
        assert old["features"] == pytest.approx(new["features"], rel=1e-9, abs=1e-9)


def test_fixture_covers_the_special_cases() -> None:
    cases = [c["features"] for c in build()["cases"]]

    assert any(c["rMed7"] is None for c in cases)
    assert any(c["rMed30"] is None and c["rMed7"] is not None for c in cases)
    assert any(c["rSlope14"] is None for c in cases)
    assert any(c["zeroHours"] > 0 for c in cases)
    assert any(c["hotHours"] > 0 and c["hotRatio"] < 0.9 for c in cases)
    assert any(c["worstWindowRatio"] < 0.8 for c in cases)
    assert any(c["under85Share"] > 0 for c in cases)
    assert {0 < c["daysSinceRain"] < 365 for c in cases} == {True, False}
