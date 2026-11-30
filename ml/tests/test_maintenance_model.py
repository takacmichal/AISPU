"""Fault risk models, real episodes and the comparison report (issue #468)."""

from __future__ import annotations

import json
from pathlib import Path

import numpy as np
import pandas as pd
import pytest
from test_maintenance_dataset import ARRAYS, write_yearly

from solarops_ml.maintenance.cli import main as cli_main
from solarops_ml.maintenance.dataset import DatasetConfig, build_dataset
from solarops_ml.maintenance.dkasc import ArraySpec, clean, read_yearly
from solarops_ml.maintenance.episodes import find_episodes, real_rows
from solarops_ml.maintenance.model import (
    CANDIDATES,
    ComparisonConfig,
    best_threshold,
    classification_metrics,
    compare,
    evaluate_real,
    folds,
)
from solarops_ml.maintenance.report import render

REAL = {212: ArraySpec("25", 5.8, 2016)}
OUTAGE = ("2024-02-20", "2024-03-05")  # local dates of a real outage of array 212
DATASET = DatasetConfig(seed=3, events_per_year=25, replicas=2, calibration_end="2024-01-31")
SMALL = ComparisonConfig(
    seed=1, n_splits=3, train_end="2024-02-10", test_start="2024-02-25", trees=20, iterations=30
)


def with_real_array(path: Path) -> Path:
    """Add array 212: like array 61 scaled to 5.8 kWp, with an outage in ``OUTAGE``."""
    frame = pd.read_csv(path)
    power = frame["61_DKA_M1_A_Phase_Active_Power"] * 5.8 / 5.4
    when = pd.to_datetime(frame["timestamp"])
    power[(when >= OUTAGE[0]) & (when < pd.Timestamp(OUTAGE[1]) + pd.Timedelta(days=1))] = 0.0
    frame["212_DKA_M15_C_Phase_II_Active_Power"] = power
    frame.to_csv(path, index=False)
    return path


@pytest.fixture(scope="module")
def files(tmp_path_factory: pytest.TempPathFactory) -> list[Path]:
    root = tmp_path_factory.mktemp("dkasc")
    return [
        with_real_array(write_yearly(root / "Alice_Springs_2023.csv", "2023-10-01", 92, seed=1)),
        with_real_array(write_yearly(root / "Alice_Springs_2024.csv", "2024-01-01", 120, seed=2)),
    ]


@pytest.fixture(scope="module")
def dataset(files: list[Path]) -> pd.DataFrame:
    etl = clean(read_yearly(files, ARRAYS), ARRAYS)
    data, _ = build_dataset(etl, ARRAYS, DATASET)
    return data


def test_folds_separate_arrays_and_time(dataset: pd.DataFrame) -> None:
    splits = folds(dataset, SMALL)
    assert len(splits) == 3
    dates = pd.to_datetime(dataset["local_date"])
    tested = set()
    for train, test in splits:
        assert len(train) and len(test)
        assert not set(dataset["array_id"].iloc[train]) & set(dataset["array_id"].iloc[test])
        assert dates.iloc[train].max() <= pd.Timestamp(SMALL.train_end)
        assert dates.iloc[test].min() >= pd.Timestamp(SMALL.test_start)
        tested |= set(dataset["array_id"].iloc[test])
    assert tested == {str(s) for s in ARRAYS}


def test_metrics_and_threshold_on_known_values() -> None:
    y = np.array(["none", "none", "soiling", "shading"])
    pred = np.array(["none", "soiling", "soiling", "none"])
    risk = np.array([0.1, 0.6, 0.9, 0.4])
    m = classification_metrics(y, pred, risk)
    assert m["accuracy"] == 0.5
    assert m["per_class"]["soiling"]["f1"] == pytest.approx(2 / 3)
    assert m["confusion"][0][:2] == [1, 1]  # none -> none, none -> soiling
    assert m["risk_pr_auc"] == pytest.approx((1 / 1 + 2 / 3) / 2)
    threshold, f1 = best_threshold((y != "none").astype(int), risk)
    assert threshold == 0.4 and f1 == pytest.approx(0.8)


def test_compare_is_reproducible_and_beats_the_baseline(dataset: pd.DataFrame) -> None:
    result = compare(dataset, SMALL)
    again = compare(dataset, SMALL)
    for name in ("most_frequent", *CANDIDATES):
        assert result["classification"][name]["folds"]["macro_f1"] == pytest.approx(
            again["classification"][name]["folds"]["macro_f1"]
        )
    c = result["classification"]
    assert result["selection"]["classifier"] in CANDIDATES
    best = result["selection"]["classifier"]
    assert c[best]["folds"]["macro_f1"]["mean"] > c["most_frequent"]["folds"]["macro_f1"]["mean"]
    assert c[best]["folds"]["risk_pr_auc"]["mean"] > c[best]["pooled"]["risk_prevalence"]
    tested = sum(f["test_rows"] for f in result["folds"])
    assert np.asarray(c[best]["pooled"]["confusion"]).sum() == tested
    assert set(result["regression"]) == {"mean", *CANDIDATES}
    assert 0 < result["selection"]["risk_threshold"] < 1


def test_short_gaps_do_not_split_an_episode() -> None:
    index = pd.date_range("2024-01-01 00:00", "2024-03-31 23:00", freq="h", tz="UTC")
    sun = np.clip(np.sin(np.pi * ((np.asarray(index.hour) + 9.5) % 24 - 6) / 12), 0, None)
    power = pd.DataFrame({str(i): 1000 * sun for i in range(5)}, index=index)
    local = (index + pd.Timedelta(hours=9.5)).tz_localize(None).normalize()
    down = ((local >= "2024-02-01") & (local <= "2024-02-10")) | (
        (local >= "2024-02-14") & (local <= "2024-02-20")
    )
    power.loc[down, "0"] = 0.0
    power.loc[(local >= "2024-02-11") & (local <= "2024-02-13"), "0"] = np.nan  # no data
    # Single bad days later in March are noise, not an episode and not merged into one.
    power.loc[local.isin(pd.to_datetime(["2024-03-05", "2024-03-09", "2024-03-13"])), "0"] = 0.0
    kwp = pd.Series(1.0, index=power.columns)
    episodes = find_episodes(power, kwp, arrays=["0"], peers=["1", "2", "3", "4"])
    assert len(episodes) == 1
    assert episodes["start"].iloc[0] == pd.Timestamp("2024-02-01")
    assert episodes["end"].iloc[0] == pd.Timestamp("2024-02-20")


def test_real_episode_is_found_and_scored(files: list[Path], dataset: pd.DataFrame) -> None:
    arrays = {**ARRAYS, **REAL}
    etl = clean(read_yearly(files, arrays), arrays)
    kwp = pd.Series({str(s): a.kwp for s, a in arrays.items()})
    episodes = find_episodes(etl.power_w, kwp, arrays=["212"], peers=[str(s) for s in ARRAYS])
    assert len(episodes) == 1
    assert episodes["start"].iloc[0] == pd.Timestamp(OUTAGE[0])
    assert episodes["median_ratio"].iloc[0] < 0.1

    rows, found = real_rows(etl, ARRAYS, REAL, DATASET)
    dates = pd.to_datetime(rows["local_date"])
    assert not dates.between(*OUTAGE).any()  # days inside the episode are left out
    ahead = rows.loc[rows["episode_ahead"] == 1, "local_date"]
    assert pd.to_datetime(ahead).max() == pd.Timestamp(OUTAGE[0]) - pd.Timedelta(days=1)
    assert len(ahead) == 14

    scored = evaluate_real(
        dataset, rows, found, model_name="random_forest", threshold=0.5, config=SMALL
    )
    assert scored["episodes_observable"] == 1
    assert len(scored["episodes"]) == 1
    assert 0 <= scored["false_alert_share"] <= 1


def test_cli_compare_writes_json_and_markdown(tmp_path: Path, files: list[Path]) -> None:
    data_dir = tmp_path / "dkasc"
    data_dir.mkdir()
    for f in files:
        (data_dir / f.name).write_bytes(f.read_bytes())
    out = tmp_path / "maintenance"
    assert cli_main([
        "dataset", "--data-dir", str(data_dir), "--out", str(out / "dataset.parquet"),
        "--seed", "3", "--events-per-year", "25", "--replicas", "2",
        "--calibration-end", "2024-01-31", "--arrays", ",".join(str(s) for s in ARRAYS),
    ]) == 0  # fmt: skip
    report = tmp_path / "report.json"
    # Without the real arrays in HEALTHY_ARRAYS the real check needs the full DKASC set, so it
    # runs only against a directory without files here.
    code = cli_main([
        "compare", "--dataset", str(out / "dataset.parquet"), "--data-dir", str(tmp_path / "none"),
        "--out", str(report), "--seed", "1", "--n-splits", "3",
        "--train-end", "2024-02-10", "--test-start", "2024-02-25", "--trees", "20",
        "--iterations", "30",
    ])  # fmt: skip
    assert code == 0
    result = json.loads(report.read_text())
    assert result["selection"]["classifier"] in CANDIDATES
    markdown = report.with_suffix(".md").read_text()
    assert "Macro F1" in markdown and "Desert Knowledge Australia" in markdown
    assert render(result) == markdown
