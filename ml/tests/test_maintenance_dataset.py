"""Dataset for fault prediction from DKASC data (issue #465, ADR #461)."""

from __future__ import annotations

import json
from pathlib import Path

import numpy as np
import pandas as pd
import pytest

from solarops_ml.maintenance.cli import main as cli_main
from solarops_ml.maintenance.dataset import (
    FEATURES,
    DatasetConfig,
    build_dataset,
    daily_features,
    daily_targets,
    future_loss,
)
from solarops_ml.maintenance.dkasc import ArraySpec, clean, read_yearly
from solarops_ml.maintenance.expected import peer_expected

ARRAYS = {
    61: ArraySpec("23", 5.4, 2010),
    213: ArraySpec("24", 6.1, 2016),
    52: ArraySpec("33", 5.5, 2012),
    63: ArraySpec("34", 5.3, 2012),
    58: ArraySpec("36", 5.2, 2016),
    214: ArraySpec("32", 5.3, 2016),
}
WEATHER = "101_DKA_WeatherStation_"


def write_yearly(path: Path, start: str, days: int, seed: int = 0) -> Path:
    """A small file in the layout of the DKASC yearly export (local time, kW)."""
    rng = np.random.default_rng(seed)
    index = pd.date_range(start, periods=days * 288, freq="5min")
    hour = np.asarray(index.hour + index.minute / 60)
    sun = np.clip(np.sin(np.pi * (hour - 6) / 12), 0, None)
    data: dict[str, np.ndarray] = {}
    for source, spec in ARRAYS.items():
        p = spec.kwp * 0.9 * sun * (1 + 0.01 * rng.standard_normal(len(index)))
        night = sun == 0
        p[night] = -0.05 * rng.random(int(night.sum()))  # meter self-consumption
        data[f"{source}_DKA_M1_A_Phase_Active_Energy_Delivered_Received"] = np.zeros(len(index))
        data[f"{source}_DKA_M1_A_Phase_Active_Power"] = p
    data["240_DKA_Totals_Site_Demand_Active_Power"] = np.ones(len(index))
    data[WEATHER + "Global_Horizontal_Radiation"] = 1000 * sun
    data[WEATHER + "Radiation_Global_Tilted"] = 1050 * sun
    data[WEATHER + "Weather_Temperature_Celsius"] = 25 + 15 * sun
    day = np.asarray(index.dayofyear)
    # Cumulative daily rain: 8 mm every 45th day, long dry spells in between (soiling).
    data[WEATHER + "Weather_Daily_Rainfall"] = np.where(day % 45 == 0, 8.0 * (hour / 24), 0.0)
    data[WEATHER + "Wind_Speed"] = np.full(len(index), np.nan)
    frame = pd.DataFrame(
        data, index=pd.Index(index.strftime("%Y-%m-%d %H:%M:%S"), name="timestamp")
    )
    frame = pd.concat([frame, frame.iloc[[100]]])  # a duplicated timestamp
    frame.iloc[12 * 12 + 1 : 12 * 12 + 5, 1] = np.nan  # 12:05-12:20 of array 61: 8 of 12 samples
    frame.to_csv(path)
    return path


@pytest.fixture
def yearly(tmp_path: Path) -> Path:
    return write_yearly(tmp_path / "Alice_Springs_2024.csv", "2024-01-01", 70)


def test_clean_converts_local_time_kw_and_reports_each_step(yearly: Path) -> None:
    raw = read_yearly([yearly], ARRAYS)
    etl = clean(raw, ARRAYS)
    p = etl.power_w
    assert list(p.columns) == [str(s) for s in ARRAYS]
    assert str(p.index.tz) == "UTC" and p.index.name == "hour_start_utc"
    # Local noon (12:00-12:55 +09:30) is 02:30-03:25 UTC, so the hour 02:00 UTC holds 11:30-12:25.
    local_noon = pd.Timestamp("2024-01-05 02:00", tz="UTC")
    assert p.loc[local_noon, "213"] == pytest.approx(6.1 * 0.9 * 1000 * 0.997, rel=0.01)
    assert (p.min() >= 0).all()  # negative night values clipped
    steps = {s.step: s for s in etl.steps}
    assert steps["duplicates"].rows_before - steps["duplicates"].rows_after == 1
    assert steps["negative_power"].affected > 0
    assert steps["hourly"].rows_after == len(p)
    assert etl.rain_mm.index.name == "local_date"
    assert set(etl.weather.columns) >= {"ghi_wm2", "gti_wm2", "temp_air_c"}


def test_hour_with_fewer_than_nine_samples_is_missing(yearly: Path) -> None:
    etl = clean(read_yearly([yearly], ARRAYS), ARRAYS)
    # Hour 02:00 UTC = 11:30-12:25 local; 4 samples of array 61 (12:05-12:20) are missing.
    lost_hour = pd.Timestamp("2024-01-01 02:00", tz="UTC")
    assert np.isnan(etl.power_w.loc[lost_hour, "61"])
    assert not np.isnan(etl.power_w.loc[lost_hour, "213"])


def test_peer_expected_ignores_own_power_and_calibrates_only_on_training_period(
    yearly: Path,
) -> None:
    etl = clean(read_yearly([yearly], ARRAYS), ARRAYS)
    kwp = pd.Series({str(s): a.kwp for s, a in ARRAYS.items()})
    base = peer_expected(etl.power_w, kwp, calibration_end=None)
    doubled = etl.power_w.copy()
    doubled["61"] *= 2
    assert peer_expected(doubled, kwp, calibration_end=None)["61"].equals(base["61"])
    # Calibration: the array's own scale is learnt, but only from hours up to the end date.
    end = pd.Timestamp("2024-02-01", tz="UTC")
    calibrated = peer_expected(doubled, kwp, calibration_end=end)
    day = (calibrated.index > pd.Timestamp("2024-01-10", tz="UTC")) & (doubled["61"] > 1000)
    ratio = doubled.loc[day, "61"] / calibrated.loc[day, "61"]
    assert ratio.median() == pytest.approx(1.0, abs=0.03)
    later = doubled.copy()
    later.loc[later.index > end, "61"] *= 3
    assert (
        peer_expected(later, kwp, calibration_end=end)["61"]
        .loc[:end]
        .equals(calibrated["61"].loc[:end])
    )


def test_calibration_follows_the_month(yearly: Path) -> None:
    # An array that behaves differently in January (e.g. seasonal shading) than in February.
    etl = clean(read_yearly([yearly], ARRAYS), ARRAYS)
    kwp = pd.Series({str(s): a.kwp for s, a in ARRAYS.items()})
    seasonal = etl.power_w.copy()
    january = seasonal.index < pd.Timestamp("2024-01-31 14:30", tz="UTC")
    seasonal.loc[january, "61"] *= 0.7
    expected = peer_expected(seasonal, kwp, calibration_end=pd.Timestamp("2024-03-01", tz="UTC"))
    daylight = seasonal["61"] > 1000
    for month in (1, 2):
        rows = daylight & (seasonal.index.month == month)
        ratio = seasonal.loc[rows, "61"] / expected.loc[rows, "61"]
        assert ratio.median() == pytest.approx(1.0, abs=0.03), month


def hours_frame(days: int, loss_by_day: dict[int, float], kind: str = "soiling") -> pd.DataFrame:
    """Hourly frame of one array from local 2024-03-01 00:30 (+09:30), sun 06-18 local."""
    index = pd.date_range(
        "2024-02-29 15:00", periods=days * 24, freq="h", tz="UTC", name="hour_start_utc"
    )
    local = index + pd.Timedelta(hours=9.5)
    middle = local + pd.Timedelta(minutes=30)
    sun = np.clip(np.sin(np.pi * (np.asarray(middle.hour + middle.minute / 60) - 6) / 12), 0, None)
    clean_w = 5000 * sun
    day_no = np.asarray((local.normalize() - local.normalize()[0]).days)
    loss = np.array([loss_by_day.get(int(d), 0.0) for d in day_no])
    return pd.DataFrame(
        {
            "clean_power_w": clean_w,
            "actual_power_w": clean_w * (1 - loss),
            "expected_power_w": clean_w,
            "ghi_wm2": 1000 * sun,
            "cell_temp_c": 30 + 30 * sun,
            "fault_type": np.where(loss > 0, kind, ""),
        },
        index=index,
    )


def test_target_is_first_fault_with_five_percent_loss_within_the_horizon() -> None:
    hours = hours_frame(40, {10: 0.03, 20: 0.08, 21: 0.08, 30: 0.5}, kind="soiling")
    target = daily_targets(hours, horizon_days=14, loss_threshold=0.05, utc_offset_hours=9.5)
    dates = target.index
    first = dates[0]

    def at(n: int) -> str:
        return str(target.loc[first + pd.Timedelta(days=n)])

    assert at(5) == "none"  # day 20 is 15 days ahead
    assert at(6) == "soiling"  # day 20 is exactly 14 days ahead
    assert at(19) == "soiling"
    assert at(10) == "soiling"  # the 3 % loss on day 10 itself does not count
    assert at(22) == "soiling"  # day 30 (50 %) is in the horizon
    # The last 14 days have an incomplete horizon and no label.
    assert len(target) == 40 - 14
    upcoming = future_loss(hours, horizon_days=14)
    assert upcoming.index.equals(target.index)
    # Day 6 looks at days 7..20: only day 20 (8 %) and day 10 (3 %) lose energy.
    assert upcoming.iloc[6] == pytest.approx((0.08 + 0.03) / 14, abs=1e-3)
    assert upcoming.iloc[25] == pytest.approx(0.5 / 14, abs=1e-3)  # days 26..39: day 30 only


def test_features_of_a_day_do_not_depend_on_later_days() -> None:
    hours = hours_frame(40, {12: 0.1, 13: 0.1})
    rain = pd.Series(
        0.0, index=pd.Index(pd.date_range("2024-03-01", periods=41), name="local_date")
    )
    rain.iloc[3] = 12.0
    base = daily_features(hours, rain, rated_w=5000, installed=2012, utc_offset_hours=9.5)
    changed = hours.copy()
    cut = changed.index[24 * 25]
    changed.loc[changed.index >= cut, "actual_power_w"] *= 0.3
    changed.loc[changed.index >= cut, "cell_temp_c"] += 30
    rain2 = rain.copy()
    rain2.iloc[30:] = 50.0
    after = daily_features(changed, rain2, rated_w=5000, installed=2012, utc_offset_hours=9.5)
    last_clean = (cut + pd.Timedelta(hours=9.5)).normalize().tz_localize(None) - pd.Timedelta(
        days=1
    )
    pd.testing.assert_frame_equal(base.loc[:last_clean], after.loc[:last_clean])
    assert list(base.columns) == FEATURES
    assert base.loc[pd.Timestamp("2024-03-13"), "r_day"] == pytest.approx(0.9, abs=0.01)
    assert base.loc[pd.Timestamp("2024-03-05"), "days_since_rain"] == 1


def test_build_dataset_is_reproducible_and_labels_all_fault_types(tmp_path: Path) -> None:
    files = [
        write_yearly(tmp_path / "Alice_Springs_2023.csv", "2023-10-01", 92, seed=1),
        write_yearly(tmp_path / "Alice_Springs_2024.csv", "2024-01-01", 120, seed=2),
    ]
    etl = clean(read_yearly(files, ARRAYS), ARRAYS)
    config = DatasetConfig(seed=3, events_per_year=25, replicas=2, calibration_end="2024-01-31")
    data, report = build_dataset(etl, ARRAYS, config)
    again, _ = build_dataset(etl, ARRAYS, config)
    other, _ = build_dataset(etl, ARRAYS, DatasetConfig(**{**config.__dict__, "seed": 4}))
    pd.testing.assert_frame_equal(data, again)
    assert not data["target"].equals(other["target"])
    assert set(data.columns) >= {"array_id", "replica", "local_date", "target", *FEATURES}
    assert data["replica"].nunique() == 2 and data["array_id"].nunique() == len(ARRAYS)
    assert {"none", "soiling"} <= set(data["target"])
    assert report["rows"] == len(data)
    assert report["excluded_detector_days"] > 0  # outages are left to the ADR #194 detector
    assert sum(report["classes"].values()) == len(data)
    assert not data[FEATURES].isna().all().any()


def test_cli_builds_dataset_and_report(tmp_path: Path) -> None:
    data_dir = tmp_path / "dkasc"
    data_dir.mkdir()
    write_yearly(data_dir / "Alice_Springs_2024.csv", "2024-01-01", 80, seed=5)
    out = tmp_path / "out" / "dataset.parquet"
    hourly = tmp_path / "out" / "hourly.csv"
    code = cli_main([
        "dataset", "--data-dir", str(data_dir), "--out", str(out), "--hourly-out", str(hourly),
        "--seed", "1", "--events-per-year", "20", "--replicas", "1",
        "--calibration-end", "2024-02-01", "--arrays", ",".join(str(s) for s in ARRAYS),
    ])  # fmt: skip
    assert code == 0
    data = pd.read_parquet(out)
    report = json.loads(out.with_name("dataset-report.json").read_text())
    assert report["rows"] == len(data) > 0
    assert report["config"]["seed"] == 1
    production = pd.read_csv(hourly)
    assert list(production.columns) == ["hour_start_utc", "array_id", "power_w"]
