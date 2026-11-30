"""Spike #462: can the fault probabilities be multiplied by money?

The expected loss of the prescriptive part is ``P(fault) x loss``, so ``P`` has to be a real
probability. Two things distort it: the dataset has about ten times more faults than reality
(6 per array and year against 0.6, ADR #187 and #461) and the Random Forest is trained with
balanced class weights, i.e. as if every class had the same share.

The classes are exchangeable (label shift), so a prior correction is
``p'_k ~ p_k x target_share_k / model_share_k`` with ``model_share_k = 1 / classes``.

* ``dataset``: target shares = training shares. Checked on the out-of-fold test rows (arrays
  and days the model never saw, the folds of #468).
* ``realistic``: fault shares divided by ten. Checked on the same rows with fault rows weighted
  by 0.1 (a consistency check, not independent evidence) and on the real DKASC episodes.

Because neither the raw nor the corrected risk is a probability, the decision uses the observed
share of fault days below and above the alert threshold (``bands``). The script also reports how
often the likely cause is right, the mean daily loss over the next 14 days per class (typical
loss of a fault), the worked example of the ADR and the break-even daily energy of the actions.
Only summary numbers are written (DKASC terms, ADR #178). Needs the code of #468.

Run: ``uv run python experiments/spike_462_risk_calibration.py [--data-dir data/dkasc]``
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd

from solarops_ml.maintenance.analysis import CLASS_ORDER
from solarops_ml.maintenance.dataset import FEATURES, NONE, DatasetConfig
from solarops_ml.maintenance.dkasc import HEALTHY_ARRAYS, REAL_EPISODE_ARRAYS, clean, read_yearly
from solarops_ml.maintenance.episodes import real_rows
from solarops_ml.maintenance.model import ComparisonConfig, folds, make_classifiers

AUGMENTATION = 10.0  # 6 faults per array and year in the dataset, about 0.6 in reality
BINS = [0.0, 0.1, 0.2, 0.3, 0.45, 0.6, 0.8, 1.0001]
NONE_INDEX = CLASS_ORDER.index(NONE)
THRESHOLD = 0.45  # alert threshold of the selected model (#468)

# Defaults of the ADR. Costs incl. VAT: price list of Energetika Slovensko (Fotovolt) valid from
# 2026-11-19; a quarter of an hour of the 50 EUR hourly rate for the checks, the trimming, the
# days (middle of the ADR #187 durations) and the effectiveness are assumptions.
ALERT_PROBABILITY = 0.14
ENERGY_VALUE_EUR = 0.13
DAYS = {
    "soiling": 55,
    "shading": 37,
    "string_outage": 7.5,
    "derating": 12,
    "inverter_fault": 1,
}
ACTIONS: dict[str, tuple[float, dict[str, float]]] = {
    "remote_diagnostics": (
        12.5,
        {"string_outage": 0.3, "derating": 0.3, "inverter_fault": 0.5},
    ),
    "customer_check": (4.2, {"soiling": 0.2, "shading": 0.4}),
    "preventive_inspection": (12.5, dict.fromkeys(DAYS, 0.5)),
    "panel_cleaning": (540.0, {"soiling": 0.9}),
    "technician_visit": (
        205.0,
        {"string_outage": 0.9, "derating": 0.5, "inverter_fault": 0.5},
    ),
    "vegetation_trimming": (310.0, {"shading": 0.7}),
}
EXAMPLE = {  # answer of the service in ml/README.md (#469), a 9.9 kWp plant at 45 kWh per day
    "daily_kwh": 45.0,
    "probabilities": {
        "soiling": 0.7442,
        "shading": 0.0475,
        "string_outage": 0.0,
        "derating": 0.0152,
        "inverter_fault": 0.0,
    },
}


def shares(target: pd.Series) -> np.ndarray:
    return target.value_counts(normalize=True).reindex(CLASS_ORDER, fill_value=0).to_numpy()


def realistic(dataset_shares: np.ndarray) -> np.ndarray:
    result = dataset_shares / AUGMENTATION
    result[NONE_INDEX] = 1 - (result.sum() - result[NONE_INDEX])
    return result


def correct(probabilities: np.ndarray, target_shares: np.ndarray) -> np.ndarray:
    weighted = probabilities * target_shares * len(CLASS_ORDER)
    return weighted / weighted.sum(axis=1, keepdims=True)


def predict(model: Any, x: pd.DataFrame) -> np.ndarray:
    frame = pd.DataFrame(model.predict_proba(x), columns=model.classes_)
    return frame.reindex(columns=CLASS_ORDER, fill_value=0.0).to_numpy()


def calibration(
    risk: np.ndarray, faulty: np.ndarray, weight: np.ndarray | None = None
) -> dict[str, Any]:
    """Mean risk against the observed share, expected calibration error, Brier score, bins."""
    w = np.ones(len(risk)) if weight is None else weight
    w = w / w.sum()
    rows, ece = [], 0.0
    for low, high in zip(BINS, BINS[1:], strict=False):
        mask = (risk >= low) & (risk < high)
        if not mask.any():
            continue
        share = w[mask].sum()
        mean = float((risk[mask] * w[mask]).sum() / share)
        observed = float((faulty[mask] * w[mask]).sum() / share)
        ece += share * abs(mean - observed)
        rows.append(
            {
                "from": low,
                "to": min(high, 1.0),
                "rows": int(mask.sum()),
                "mean_risk": round(mean, 4),
                "observed": round(observed, 4),
            }
        )
    return {
        "mean_risk": round(float((risk * w).sum()), 4),
        "observed": round(float((faulty * w).sum()), 4),
        "ece": round(float(ece), 4),
        "brier": round(float((w * (risk - faulty) ** 2).sum()), 4),
        "bins": rows,
    }


def bands(risk: np.ndarray, faulty: np.ndarray, weight: np.ndarray | None = None) -> dict[str, Any]:
    """Observed share of days with a fault ahead below and from the alert threshold."""
    w = np.ones(len(risk)) if weight is None else weight
    result = {}
    for name, mask in (("below", risk < THRESHOLD), ("alert", risk >= THRESHOLD)):
        observed = float((faulty[mask] * w[mask]).sum() / w[mask].sum())
        result[name] = {"rows": int(mask.sum()), "observed": round(observed, 4)}
    return result


def unit_benefits(
    cause_shares: dict[str, float], losses: dict[str, float], probability: float
) -> dict[str, float]:
    """Expected benefit in EUR of every action per 1 kWh of expected daily energy."""
    return {
        action: probability
        * ENERGY_VALUE_EUR
        * sum(
            cause_shares.get(cause, 0.0) * losses[cause] * DAYS[cause] * effect
            for cause, effect in effects.items()
        )
        for action, (_, effects) in ACTIONS.items()
    }


def economics(losses: dict[str, float]) -> dict[str, Any]:
    faults = EXAMPLE["probabilities"]
    total = sum(faults.values())
    cause_shares = {cause: p / total for cause, p in faults.items()}
    energy = EXAMPLE["daily_kwh"]
    example = {}
    for action, unit in unit_benefits(cause_shares, losses, ALERT_PROBABILITY).items():
        cost, benefit = ACTIONS[action][0], unit * energy
        example[action] = {
            "benefit_eur": round(benefit, 2),
            "cost_eur": cost,
            "net_eur": round(benefit - cost, 2),
        }
    expected_kwh = (
        ALERT_PROBABILITY * energy * 14 * sum(cause_shares[c] * losses[c] for c in cause_shares)
    )
    break_even: dict[str, dict[str, Any]] = {}
    for action, (cost, effects) in ACTIONS.items():
        for cause in effects:
            # The cause is certain; the fault comes with P = 14 %, or it is already confirmed.
            alert, confirmed = (
                unit_benefits({cause: 1.0}, losses, p)[action] for p in (ALERT_PROBABILITY, 1.0)
            )
            break_even.setdefault(action, {})[cause] = {
                "alert_kwh_per_day": round(cost / alert),
                "confirmed_kwh_per_day": round(cost / confirmed),
            }
    return {
        "example": {
            "cause_shares": {c: round(v, 3) for c, v in cause_shares.items()},
            "expected_loss_14_days_kwh": round(expected_kwh, 2),
            "actions": example,
        },
        "break_even_daily_kwh": break_even,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=Path("data/maintenance/dataset.parquet"))
    parser.add_argument("--data-dir", type=Path, default=Path("data/dkasc"))
    parser.add_argument("--out", type=Path, default=Path("reports/spike-462-calibration.json"))
    args = parser.parse_args()

    data = pd.read_parquet(args.dataset)
    config = ComparisonConfig()
    forest = make_classifiers(config.seed, config.trees)["random_forest"]

    raw, by_dataset, by_reality, truth = [], [], [], []
    for train, test in folds(data, config):
        rows = data.iloc[train]
        forest.fit(rows[FEATURES], rows["target"])
        p = predict(forest, data.iloc[test][FEATURES])
        train_shares = shares(rows["target"])
        raw.append(p)
        by_dataset.append(correct(p, train_shares))
        by_reality.append(correct(p, realistic(train_shares)))
        truth.append(data.iloc[test]["target"].to_numpy())
    target = np.concatenate(truth)
    faulty = (target != NONE).astype(float)
    fault_names = [name for name in CLASS_ORDER if name != NONE]
    fault_columns = [CLASS_ORDER.index(name) for name in fault_names]
    likely = np.array(fault_names)[np.concatenate(raw)[:, fault_columns].argmax(axis=1)]
    weight = np.where(faulty == 1, 1 / AUGMENTATION, 1.0)

    def risk(parts: list[np.ndarray]) -> np.ndarray:
        return 1 - np.concatenate(parts)[:, NONE_INDEX]

    report: dict[str, Any] = {
        "config": {"seed": config.seed, "trees": config.trees, "augmentation": AUGMENTATION},
        "class_shares_dataset": dict(
            zip(CLASS_ORDER, shares(data["target"]).round(4).tolist(), strict=True)
        ),
        "class_shares_realistic": dict(
            zip(CLASS_ORDER, realistic(shares(data["target"])).round(5).tolist(), strict=True)
        ),
        "test_rows": len(target),
        "test_dataset_shares": {
            "raw": calibration(risk(raw), faulty),
            "corrected": calibration(risk(by_dataset), faulty),
        },
        "bands": {
            "test_dataset_shares": bands(risk(raw), faulty),
            "test_realistic_shares": bands(risk(raw), faulty, weight),
        },
        "test_realistic_shares": {
            "raw": calibration(risk(raw), faulty, weight),
            "corrected": calibration(risk(by_reality), faulty, weight),
        },
        "loss_next_14_days": {
            name: {
                "mean": round(float(group["loss_next"].mean()), 4),
                "median": round(float(group["loss_next"].median()), 4),
                "p90": round(float(group["loss_next"].quantile(0.9)), 4),
            }
            for name, group in data.groupby("target")
        },
    }

    alerted = (risk(raw) >= THRESHOLD) & (faulty == 1)
    report["cause_of_alerted_faults"] = {
        "rows": int(alerted.sum()),
        "correct": round(float((likely[alerted] == target[alerted]).mean()), 4),
        "by_cause": {
            name: {
                "fault_rows": int((target == name).sum()),
                "alerted": int((alerted & (target == name)).sum()),
                "cause_correct": int((alerted & (target == name) & (likely == name)).sum()),
            }
            for name in fault_names
        },
    }
    report["economics"] = economics(
        {name: report["loss_next_14_days"][name]["mean"] for name in fault_names}
    )

    files = sorted(args.data_dir.glob("Alice_Springs_*.csv"))
    if files:
        arrays = {**HEALTHY_ARRAYS, **REAL_EPISODE_ARRAYS}
        etl = clean(read_yearly(files, arrays), arrays)
        real, _ = real_rows(etl, HEALTHY_ARRAYS, REAL_EPISODE_ARRAYS, DatasetConfig())
        forest.fit(data[FEATURES], data["target"])
        p = predict(forest, real[FEATURES])
        ahead = real["episode_ahead"].to_numpy(dtype=float)
        corrected = correct(p, realistic(shares(data["target"])))
        report["bands"]["real_episodes"] = bands(1 - p[:, NONE_INDEX], ahead)
        report["real_episodes"] = {
            "rows": len(real),
            "raw": calibration(1 - p[:, NONE_INDEX], ahead),
            "corrected": calibration(1 - corrected[:, NONE_INDEX], ahead),
        }

    args.out.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(report, indent=1, ensure_ascii=False))


if __name__ == "__main__":
    main()
