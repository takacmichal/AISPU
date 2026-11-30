"""CLI of the predictive maintenance module (ADR #461).

``python -m solarops_ml.maintenance dataset`` reads the DKASC yearly files
``Alice_Springs_<year>.csv`` (downloaded by hand), cleans them, injects faults and writes the
daily dataset (parquet) with a JSON report of the cleaning steps, class counts and inputs.
``--hourly-out`` also writes the cleaned hourly production in the
``hour_start_utc, array_id, power_w`` format of ``ml/README.md`` (#465).

``python -m solarops_ml.maintenance compare`` compares Random Forest and HistGradientBoosting
on that dataset and, when the DKASC files are there, scores the selected model on the real
fault episodes; it writes a JSON and a Markdown report (#468).

``python -m solarops_ml.maintenance train`` runs the same comparison, fits the selected model
on all rows and stores it as a new version with metadata (ADR #198, #469). ``list`` shows the
stored versions and ``use <version>`` switches the current one (rollback).
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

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
    fit_classifier,
)
from solarops_ml.maintenance.registry import (
    file_sha256,
    list_versions,
    risk_model_dir,
    save_risk_model,
    set_current,
)
from solarops_ml.maintenance.report import render
from solarops_ml.prediction.registry import ModelLoadError, resolve_current

DEFAULTS = DatasetConfig()
COMPARISON = ComparisonConfig()


def _comparison_arguments(c: argparse.ArgumentParser) -> None:
    c.add_argument("--dataset", type=Path, default=Path("data/maintenance/dataset.parquet"))
    c.add_argument(
        "--data-dir", type=Path, default=Path("data/dkasc"),
        help="DKASC yearly files for the real-episode check (skipped when missing)",
    )  # fmt: skip
    c.add_argument("--seed", type=int, default=COMPARISON.seed)
    c.add_argument("--n-splits", type=int, default=COMPARISON.n_splits)
    c.add_argument("--train-end", default=COMPARISON.train_end)
    c.add_argument("--test-start", default=COMPARISON.test_start)
    c.add_argument("--trees", type=int, default=COMPARISON.trees, help="Random Forest trees")
    c.add_argument(
        "--iterations", type=int, default=COMPARISON.iterations, help="boosting iterations"
    )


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
    _comparison_arguments(c)
    c.add_argument("--out", type=Path, default=Path("reports/maintenance-model-comparison.json"))

    t = sub.add_parser("train", help="compare, then store the selected model (#469)")
    _comparison_arguments(t)
    versions = sub.add_parser("list", help="list stored model versions")
    use = sub.add_parser("use", help="make a stored version current (rollback)")
    use.add_argument("version")
    for command in (t, versions, use):
        command.add_argument("--model-dir", type=Path, help="default: $SOLAROPS_MODEL_DIR")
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
    report["inputs"] = [{"file": f.name, "sha256": file_sha256(f)} for f in files]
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


def _dataset_report(dataset_path: Path) -> dict[str, Any]:
    """The report written next to the dataset; empty when it is missing."""
    report = dataset_path.with_name("dataset-report.json")
    return json.loads(report.read_text(encoding="utf-8")) if report.exists() else {}


def _run_comparison(
    args: argparse.Namespace,
) -> tuple[pd.DataFrame, ComparisonConfig, dict[str, Any]]:
    """Compare the models and, with the DKASC files, score the selected one on real episodes."""
    if not args.dataset.exists():
        raise ValueError(f"no dataset {args.dataset}; run the 'dataset' command first")
    data = pd.read_parquet(args.dataset)
    config = ComparisonConfig(
        seed=args.seed, n_splits=args.n_splits, train_end=args.train_end,
        test_start=args.test_start, trees=args.trees, iterations=args.iterations,
    )  # fmt: skip
    result = compare(data, config)
    files = sorted(args.data_dir.glob("Alice_Springs_*.csv"))
    if files:
        arrays = {**HEALTHY_ARRAYS, **REAL_EPISODE_ARRAYS}
        etl = clean(read_yearly(files, arrays), arrays)
        built_with = DatasetConfig(**_dataset_report(args.dataset).get("config", {}))
        real, episodes = real_rows(etl, HEALTHY_ARRAYS, REAL_EPISODE_ARRAYS, built_with)
        result["real"] = evaluate_real(
            data, real, episodes, model_name=result["selection"]["classifier"],
            threshold=result["selection"]["risk_threshold"], config=config,
        )  # fmt: skip
    return data, config, result


def _compare(args: argparse.Namespace) -> int:
    data, config, result = _run_comparison(args)
    result["feature_importance"] = feature_importance(data, config)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    args.out.with_suffix(".md").write_text(render(result), encoding="utf-8")
    selection = result["selection"]
    print(
        f"selected {selection['classifier']} (threshold {selection['risk_threshold']}) -> "
        f"{args.out} and {args.out.with_suffix('.md')}"
    )
    return 0


def _train(args: argparse.Namespace) -> int:
    data, config, result = _run_comparison(args)
    name = result["selection"]["classifier"]
    path = save_risk_model(
        fit_classifier(data, name, config), data, result, risk_model_dir(args.model_dir),
        dataset_report=_dataset_report(args.dataset),
    )  # fmt: skip
    metadata = json.loads((path / "metadata.json").read_text(encoding="utf-8"))
    if metadata["code"]["git_dirty"] is not False:
        print("warning: git_dirty is not false, do not deploy this version (ADR #198)")
    folds = result["classification"][name]["folds"]
    print(
        f"model {path.name} -> {path}\n"
        f"  macro F1 {folds['macro_f1']['mean']:.3f}, risk PR-AUC "
        f"{folds['risk_pr_auc']['mean']:.3f}, threshold {result['selection']['risk_threshold']}"
    )
    return 0


def _list(args: argparse.Namespace) -> int:
    model_dir = risk_model_dir(args.model_dir)
    current = resolve_current(model_dir)
    for version in list_versions(model_dir):
        print(f"{'*' if current and current.name == version else ' '} {version}")
    return 0


def _use(args: argparse.Namespace) -> int:
    set_current(risk_model_dir(args.model_dir), args.version)
    print(f"current model: {args.version}")
    return 0


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    commands = {
        "dataset": _dataset, "compare": _compare, "train": _train, "list": _list, "use": _use,
    }  # fmt: skip
    try:
        return commands[args.command](args)
    except (ValueError, ModelLoadError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
