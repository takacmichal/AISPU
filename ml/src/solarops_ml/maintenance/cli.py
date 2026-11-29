"""CLI of the predictive maintenance module (ADR #461).

``python -m solarops_ml.maintenance dataset`` reads the DKASC yearly files
``Alice_Springs_<year>.csv`` (downloaded by hand), cleans them, injects faults and writes the
daily dataset (parquet) with a JSON report of the cleaning steps, class counts and inputs.
``--hourly-out`` also writes the cleaned hourly production in the
``hour_start_utc, array_id, power_w`` format of ``ml/README.md`` (#465).

``python -m solarops_ml.maintenance compare`` compares Random Forest and HistGradientBoosting
on that dataset and, when the DKASC files are there, scores the selected model on the real
fault episodes; it writes a JSON and a Markdown report (#468).
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

import pandas as pd

from solarops_ml.maintenance.dataset import DatasetConfig, build_dataset
from solarops_ml.maintenance.dkasc import (
    HEALTHY_ARRAYS,
    REAL_EPISODE_ARRAYS,
    clean,
    hourly_production,
    read_yearly,
)
from solarops_ml.maintenance.episodes import real_rows
from solarops_ml.maintenance.model import (
    ComparisonConfig,
    compare,
    evaluate_real,
    feature_importance,
)
from solarops_ml.maintenance.report import render

DEFAULTS = DatasetConfig()
COMPARISON = ComparisonConfig()


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="solarops_ml.maintenance", description=__doc__)
    sub = p.add_subparsers(dest="command", required=True)

    d = sub.add_parser("dataset", help="build the daily fault prediction dataset (#465)")
    d.add_argument("--data-dir", type=Path, default=Path("data/dkasc"))
    d.add_argument("--out", type=Path, default=Path("data/maintenance/dataset.parquet"))
    d.add_argument("--hourly-out", type=Path, help="cleaned hourly production (.csv/.parquet)")
    d.add_argument("--seed", type=int, default=DEFAULTS.seed)
    d.add_argument("--events-per-year", type=float, default=DEFAULTS.events_per_year)
    d.add_argument("--replicas", type=int, default=DEFAULTS.replicas)
    d.add_argument("--calibration-end", default=DEFAULTS.calibration_end, help="last training day")
    d.add_argument(
        "--arrays", help="comma-separated DKASC source ids (default: all healthy arrays)"
    )

    c = sub.add_parser("compare", help="compare Random Forest and HistGradientBoosting (#468)")
    c.add_argument("--dataset", type=Path, default=Path("data/maintenance/dataset.parquet"))
    c.add_argument(
        "--data-dir", type=Path, default=Path("data/dkasc"),
        help="DKASC yearly files for the real-episode check (skipped when missing)",
    )  # fmt: skip
    c.add_argument("--out", type=Path, default=Path("reports/maintenance-model-comparison.json"))
    c.add_argument("--seed", type=int, default=COMPARISON.seed)
    c.add_argument("--n-splits", type=int, default=COMPARISON.n_splits)
    c.add_argument("--train-end", default=COMPARISON.train_end)
    c.add_argument("--test-start", default=COMPARISON.test_start)
    c.add_argument("--trees", type=int, default=COMPARISON.trees, help="Random Forest trees")
    c.add_argument(
        "--iterations", type=int, default=COMPARISON.iterations, help="boosting iterations"
    )
    return p


def _dataset(args: argparse.Namespace) -> int:
    files = sorted(args.data_dir.glob("Alice_Springs_*.csv"))
    if not files:
        print(f"no Alice_Springs_<year>.csv in {args.data_dir} (see ADR #461)", file=sys.stderr)
        return 2
    if args.arrays:
        ids = [int(part) for part in args.arrays.split(",")]
        unknown = [i for i in ids if i not in HEALTHY_ARRAYS]
        if unknown:
            print(f"not healthy DKASC arrays: {unknown}", file=sys.stderr)
            return 2
        arrays = {i: HEALTHY_ARRAYS[i] for i in ids}
    else:
        arrays = dict(HEALTHY_ARRAYS)
    try:
        config = DatasetConfig(
            seed=args.seed,
            events_per_year=args.events_per_year,
            replicas=args.replicas,
            calibration_end=args.calibration_end,
        )
        etl = clean(read_yearly(files, arrays), arrays)
        data, report = build_dataset(etl, arrays, config)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    report["inputs"] = [{"file": f.name, "sha256": _sha256(f)} for f in files]
    args.out.parent.mkdir(parents=True, exist_ok=True)
    data.to_parquet(args.out, index=False)
    report_path = args.out.with_name("dataset-report.json")
    report_path.write_text(
        json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    if args.hourly_out:
        args.hourly_out.parent.mkdir(parents=True, exist_ok=True)
        production = hourly_production(etl.power_w)
        if args.hourly_out.suffix == ".parquet":
            production.to_parquet(args.hourly_out, index=False)
        else:
            production.to_csv(args.hourly_out, index=False)
    print(f"{report['rows']} rows -> {args.out}; classes {report['classes']}")
    return 0


def _dataset_config(dataset_path: Path) -> DatasetConfig:
    """The configuration the dataset was built with (its report), else the defaults."""
    report = dataset_path.with_name("dataset-report.json")
    if report.exists():
        return DatasetConfig(**json.loads(report.read_text(encoding="utf-8"))["config"])
    return DatasetConfig()


def _compare(args: argparse.Namespace) -> int:
    if not args.dataset.exists():
        print(f"no dataset {args.dataset}; run the 'dataset' command first", file=sys.stderr)
        return 2
    data = pd.read_parquet(args.dataset)
    config = ComparisonConfig(
        seed=args.seed, n_splits=args.n_splits, train_end=args.train_end,
        test_start=args.test_start, trees=args.trees, iterations=args.iterations,
    )  # fmt: skip
    try:
        result = compare(data, config)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    result["feature_importance"] = feature_importance(data, config)
    files = sorted(args.data_dir.glob("Alice_Springs_*.csv"))
    if files:
        arrays = {**HEALTHY_ARRAYS, **REAL_EPISODE_ARRAYS}
        etl = clean(read_yearly(files, arrays), arrays)
        real, episodes = real_rows(
            etl, HEALTHY_ARRAYS, REAL_EPISODE_ARRAYS, _dataset_config(args.dataset)
        )
        result["real"] = evaluate_real(
            data, real, episodes, model_name=result["selection"]["classifier"],
            threshold=result["selection"]["risk_threshold"], config=config,
        )  # fmt: skip
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    args.out.with_suffix(".md").write_text(render(result), encoding="utf-8")
    selection = result["selection"]
    print(
        f"selected {selection['classifier']} (threshold {selection['risk_threshold']}) -> "
        f"{args.out} and {args.out.with_suffix('.md')}"
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.command == "dataset":
        return _dataset(args)
    return _compare(args)
