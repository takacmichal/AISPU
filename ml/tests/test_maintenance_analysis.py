"""Cleaning of outliers and the analysis tables behind the charts (issue #466)."""

from __future__ import annotations

from pathlib import Path

import numpy as np
import pandas as pd
import pytest
from test_maintenance_dataset import ARRAYS, WEATHER, write_yearly

from solarops_ml.maintenance.analysis import (
    CLASS_ORDER,
    class_table,
    cleaning_table,
    fault_signatures,
    feature_correlations,
    signature_summary,
)
from solarops_ml.maintenance.dataset import FEATURES, DatasetConfig, build_dataset
from solarops_ml.maintenance.dkasc import clean, read_yearly


@pytest.fixture
def files(tmp_path: Path) -> list[Path]:
    return [
        write_yearly(tmp_path / "Alice_Springs_2023.csv", "2023-10-01", 92, seed=1),
        write_yearly(tmp_path / "Alice_Springs_2024.csv", "2024-01-01", 120, seed=2),
    ]


def test_outliers_become_missing_and_unused_meters_are_counted(tmp_path: Path) -> None:
    path = write_yearly(tmp_path / "Alice_Springs_2024.csv", "2024-01-01", 5)
    frame = pd.read_csv(path)
    noon = frame.index[frame["timestamp"] == "2024-01-02 12:00:00"][0]
    frame.loc[noon, "61_DKA_M1_A_Phase_Active_Power"] = 40.0  # 7x the rated power
    frame.loc[noon + 1, WEATHER + "Global_Horizontal_Radiation"] = 3000.0
    frame.loc[noon + 2, WEATHER + "Weather_Temperature_Celsius"] = 99.0
    frame.to_csv(path, index=False)
    subset = {s: ARRAYS[s] for s in list(ARRAYS)[:5]}  # one meter in the file is not used

    etl = clean(read_yearly([path], subset), subset)

    steps = {s.step: s for s in etl.steps}
    assert steps["outliers"].affected == 3
    assert steps["arrays"].affected == 2  # 6 arrays + a site total in the file, 5 kept
    hour = pd.Timestamp("2024-01-02 02:00", tz="UTC")  # 11:30-12:25 local
    assert etl.power_w.loc[hour, "61"] < 6.0 * 1000  # the spike did not enter the mean
    table = cleaning_table(etl.steps)
    assert list(table["step"]) == [
        "load", "duplicates", "empty_rows", "arrays", "outliers", "negative_power", "hourly",
    ]  # fmt: skip


def test_class_table_and_correlations(files: list[Path]) -> None:
    etl = clean(read_yearly(files, ARRAYS), ARRAYS)
    config = DatasetConfig(seed=3, events_per_year=25, replicas=1, calibration_end="2024-01-31")
    data, _ = build_dataset(etl, ARRAYS, config)

    table = class_table(data)
    assert list(table.index) == CLASS_ORDER
    assert table["rows"].sum() == len(data)
    assert table["share"].sum() == pytest.approx(1.0)

    corr = feature_correlations(data)
    assert list(corr.columns) == FEATURES
    assert np.allclose(corr.to_numpy(), corr.to_numpy().T, equal_nan=True)
    assert corr.loc["r_day", "r_med_7"] > 0.5


def test_fault_signatures_align_each_fault_on_its_start(files: list[Path]) -> None:
    etl = clean(read_yearly(files, ARRAYS), ARRAYS)
    config = DatasetConfig(seed=3, events_per_year=25, replicas=1, calibration_end="2024-01-31")
    signatures = fault_signatures(etl, ARRAYS, config, days_before=10, days_after=30)
    assert set(signatures.columns) == {"type", "fault_no", "rel_day", "r_day"}
    assert signatures["rel_day"].between(-10, 30).all()
    summary = signature_summary(signatures)
    outage = summary[(summary["type"] == "string_outage") & (summary["rel_day"] == 2)]
    assert not outage.empty and outage["median"].iloc[0] < 0.7  # one of two strings is lost
    before = summary[(summary["rel_day"] < 0)]
    assert before["median"].between(0.9, 1.1).all()  # healthy before the fault
