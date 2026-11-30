"""CLI: ``python -m solarops_ml.maintenance --data-dir data/dkasc --out <dataset.parquet>``.

Reads the DKASC yearly files ``Alice_Springs_<year>.csv`` (downloaded by hand, ADR #461),
cleans them, injects faults and writes the daily dataset (parquet) with a JSON report of the
cleaning steps, class counts and inputs next to it. ``--hourly-out`` also writes the cleaned
hourly production in the ``hour_start_utc, array_id, power_w`` format of ``ml/README.md``.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

from solarops_ml.maintenance.dataset import DatasetConfig, build_dataset
from solarops_ml.maintenance.dkasc import HEALTHY_ARRAYS, clean, hourly_production, read_yearly

DEFAULTS = DatasetConfig()


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="solarops_ml.maintenance", description=__doc__)
    p.add_argument("--data-dir", type=Path, default=Path("data/dkasc"))
    p.add_argument("--out", type=Path, default=Path("data/maintenance/dataset.parquet"))
    p.add_argument("--hourly-out", type=Path, help="cleaned hourly production (.csv/.parquet)")
    p.add_argument("--seed", type=int, default=DEFAULTS.seed)
    p.add_argument("--events-per-year", type=float, default=DEFAULTS.events_per_year)
    p.add_argument("--replicas", type=int, default=DEFAULTS.replicas)
    p.add_argument("--calibration-end", default=DEFAULTS.calibration_end, help="last training day")
    p.add_argument(
        "--arrays", help="comma-separated DKASC source ids (default: all healthy arrays)"
    )
    return p


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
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
