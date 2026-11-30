"""Fault risk models: Random Forest vs. HistGradientBoosting (issue #468, ADR #461, #193).

* Classification of ``target`` (the fault that causes a >= 5 % daily loss in 14 days) with a
  trivial baseline (the most frequent class). Class weights counter the imbalance.
* Regression of ``loss_next`` (mean daily loss over the horizon) with a mean baseline: the size
  of the risk that the prescriptive part (#472) turns into money.
* Splits (ADR #461): ``GroupKFold`` by array (replicas stay together) and, within every fold,
  training days up to ``train_end`` and test days from ``test_start`` (a gap = horizon).
* The selected model is also scored on the real DKASC episodes (binary: risk before a start).
"""

from __future__ import annotations

import time
from dataclasses import asdict, dataclass
from typing import Any

import numpy as np
import pandas as pd
from sklearn.base import clone
from sklearn.dummy import DummyClassifier, DummyRegressor
from sklearn.ensemble import (
    HistGradientBoostingClassifier,
    HistGradientBoostingRegressor,
    RandomForestClassifier,
    RandomForestRegressor,
)
from sklearn.metrics import (
    accuracy_score,
    average_precision_score,
    confusion_matrix,
    f1_score,
    mean_absolute_error,
    precision_recall_fscore_support,
    roc_auc_score,
)
from sklearn.model_selection import GroupKFold

from solarops_ml.maintenance.analysis import CLASS_ORDER
from solarops_ml.maintenance.dataset import FEATURES, NONE

BASELINE = "most_frequent"
CANDIDATES = ("random_forest", "hist_gradient_boosting")


@dataclass(frozen=True)
class ComparisonConfig:
    seed: int = 42
    n_splits: int = 5
    train_end: str = "2024-06-16"  # last training day, = calibration end (ADR #461)
    test_start: str = "2024-07-01"  # first test day, 14 days after (horizon)
    trees: int = 300  # Random Forest
    iterations: int = 300  # HistGradientBoosting


def make_classifiers(seed: int, trees: int = 300, iterations: int = 300) -> dict[str, Any]:
    return {
        BASELINE: DummyClassifier(strategy="most_frequent"),
        "random_forest": RandomForestClassifier(
            n_estimators=trees, min_samples_leaf=3, max_features="sqrt",
            class_weight="balanced_subsample", n_jobs=-1, random_state=seed,
        ),
        "hist_gradient_boosting": HistGradientBoostingClassifier(
            max_iter=iterations, learning_rate=0.05, max_leaf_nodes=31, l2_regularization=1.0,
            class_weight="balanced", early_stopping=False, random_state=seed,
        ),
    }  # fmt: skip


def make_regressors(seed: int, trees: int = 300, iterations: int = 300) -> dict[str, Any]:
    return {
        "mean": DummyRegressor(strategy="mean"),
        "random_forest": RandomForestRegressor(
            n_estimators=trees, min_samples_leaf=5, max_features=0.5, n_jobs=-1,
            random_state=seed,
        ),
        "hist_gradient_boosting": HistGradientBoostingRegressor(
            max_iter=iterations, learning_rate=0.05, max_leaf_nodes=31, l2_regularization=1.0,
            early_stopping=False, random_state=seed,
        ),
    }  # fmt: skip


def folds(dataset: pd.DataFrame, config: ComparisonConfig) -> list[tuple[np.ndarray, np.ndarray]]:
    """Train and test row positions per fold: different arrays and separated in time."""
    dates = pd.to_datetime(dataset["local_date"])
    early = (dates <= pd.Timestamp(config.train_end)).to_numpy()
    late = (dates >= pd.Timestamp(config.test_start)).to_numpy()
    splits = []
    for train_part, test_part in GroupKFold(n_splits=config.n_splits).split(
        dataset, groups=dataset["array_id"]
    ):
        train = np.zeros(len(dataset), dtype=bool)
        test = np.zeros(len(dataset), dtype=bool)
        train[train_part] = True
        test[test_part] = True
        splits.append((np.flatnonzero(train & early), np.flatnonzero(test & late)))
    return splits


def _risk(model: Any, x: pd.DataFrame) -> np.ndarray:
    """Risk = 1 - P(none); 0 if the model never saw a fault."""
    proba = model.predict_proba(x)
    classes = list(model.classes_)
    if NONE not in classes:
        return np.ones(len(x))
    return 1 - proba[:, classes.index(NONE)]


def classification_metrics(
    y_true: np.ndarray, y_pred: np.ndarray, risk: np.ndarray
) -> dict[str, Any]:
    """Accuracy, macro F1, per-class scores, confusion matrix and the binary risk scores."""
    labels = [c for c in CLASS_ORDER if c in set(y_true) | set(y_pred)]
    precision, recall, f1, support = precision_recall_fscore_support(
        y_true, y_pred, labels=CLASS_ORDER, zero_division=0
    )
    faulty = (np.asarray(y_true) != NONE).astype(int)
    both = faulty.min() != faulty.max()
    return {
        "accuracy": float(accuracy_score(y_true, y_pred)),
        "macro_f1": float(
            f1_score(y_true, y_pred, labels=labels, average="macro", zero_division=0)
        ),
        "per_class": {
            c: {
                "precision": float(p),
                "recall": float(r),
                "f1": float(f),
                "support": int(s),
            }  # fmt: skip
            for c, p, r, f, s in zip(CLASS_ORDER, precision, recall, f1, support, strict=True)
        },
        "confusion": confusion_matrix(y_true, y_pred, labels=CLASS_ORDER).tolist(),
        "risk_pr_auc": float(average_precision_score(faulty, risk)) if both else float("nan"),
        "risk_roc_auc": float(roc_auc_score(faulty, risk)) if both else float("nan"),
        "risk_prevalence": float(faulty.mean()),
    }


def best_threshold(faulty: np.ndarray, risk: np.ndarray) -> tuple[float, float]:
    """Risk threshold with the highest binary F1 (fault coming vs. not) and that F1.

    On a tie the higher threshold wins: the same F1 with fewer alerts.
    """
    best = (0.5, 0.0)
    for threshold in np.round(np.arange(0.05, 0.96, 0.05), 2):
        alert = risk >= threshold
        tp = int((alert & (faulty == 1)).sum())
        if tp == 0:
            continue
        precision = tp / int(alert.sum())
        recall = tp / int((faulty == 1).sum())
        f1 = 2 * precision * recall / (precision + recall)
        if f1 >= best[1]:
            best = (float(threshold), float(f1))
    return best


def _mean_std(values: list[float]) -> dict[str, float]:
    return {"mean": float(np.nanmean(values)), "std": float(np.nanstd(values))}


def compare(dataset: pd.DataFrame, config: ComparisonConfig | None = None) -> dict[str, Any]:
    """Cross-validated comparison of the classifiers and regressors on ``dataset``."""
    config = config or ComparisonConfig()
    x = dataset[FEATURES]
    y = dataset["target"].to_numpy()
    loss = dataset["loss_next"].to_numpy()
    splits = folds(dataset, config)

    per_fold: dict[str, list[dict[str, Any]]] = {name: [] for name in make_classifiers(0)}
    pooled: dict[str, dict[str, list[Any]]] = {
        name: {"y": [], "pred": [], "risk": []} for name in per_fold
    }
    reg_fold: dict[str, list[dict[str, float]]] = {name: [] for name in make_regressors(0)}
    fit_seconds: dict[str, list[float]] = {name: [] for name in [*per_fold, *reg_fold]}
    for fold, (train, test) in enumerate(splits):
        if len(train) == 0 or len(test) == 0:
            raise ValueError(f"fold {fold} has no training or test rows")
        for name, prototype in make_classifiers(
            config.seed, config.trees, config.iterations
        ).items():
            model = clone(prototype)
            started = time.perf_counter()
            model.fit(x.iloc[train], y[train])
            fit_seconds[name].append(time.perf_counter() - started)
            pred = model.predict(x.iloc[test])
            risk = _risk(model, x.iloc[test])
            per_fold[name].append(classification_metrics(y[test], pred, risk))
            pooled[name]["y"].extend(y[test])
            pooled[name]["pred"].extend(pred)
            pooled[name]["risk"].extend(risk)
        risky = y[test] != NONE
        for name, prototype in make_regressors(
            config.seed, config.trees, config.iterations
        ).items():
            model = clone(prototype)
            started = time.perf_counter()
            model.fit(x.iloc[train], loss[train])
            fit_seconds[f"reg:{name}"] = [
                *fit_seconds.get(f"reg:{name}", []),
                time.perf_counter() - started,
            ]
            predicted = np.clip(model.predict(x.iloc[test]), 0, 1)
            reg_fold[name].append(
                {
                    "mae_pp": 100 * float(mean_absolute_error(loss[test], predicted)),
                    "mae_pp_fault_ahead": 100
                    * float(mean_absolute_error(loss[test][risky], predicted[risky]))
                    if risky.any()
                    else float("nan"),
                }
            )

    classification: dict[str, Any] = {}
    for name, results in per_fold.items():
        pooled_metrics = classification_metrics(
            np.asarray(pooled[name]["y"]), np.asarray(pooled[name]["pred"]),
            np.asarray(pooled[name]["risk"]),
        )  # fmt: skip
        classification[name] = {
            "folds": {
                key: _mean_std([r[key] for r in results])
                for key in ("accuracy", "macro_f1", "risk_pr_auc", "risk_roc_auc")
            },
            "pooled": pooled_metrics,
            "fit_seconds": _mean_std(fit_seconds[name]),
        }
    regression = {
        name: {
            key: _mean_std([r[key] for r in results]) for key in ("mae_pp", "mae_pp_fault_ahead")
        }
        | {"fit_seconds": _mean_std(fit_seconds[f"reg:{name}"])}
        for name, results in reg_fold.items()
    }

    selected = max(CANDIDATES, key=lambda n: classification[n]["folds"]["macro_f1"]["mean"])
    other = next(n for n in CANDIDATES if n != selected)
    faulty = (np.asarray(pooled[selected]["y"]) != NONE).astype(int)
    threshold, threshold_f1 = best_threshold(faulty, np.asarray(pooled[selected]["risk"]))
    loss_model = min(CANDIDATES, key=lambda n: regression[n]["mae_pp"]["mean"])
    return {
        "config": asdict(config),
        "rows": len(dataset),
        "folds": [
            {
                "train_rows": len(train),
                "test_rows": len(test),
                "test_arrays": sorted(dataset["array_id"].iloc[test].unique().tolist()),
            }  # fmt: skip
            for train, test in splits
        ],
        "features": FEATURES,
        "classes": CLASS_ORDER,
        "classification": classification,
        "regression": regression,
        "selection": {
            "classifier": selected,
            "runner_up": other,
            "rule": "najvyššie priemerné macro F1 cez foldy, PR-AUC rizika ako kontrola",
            "risk_threshold": threshold,
            "risk_threshold_f1": threshold_f1,
            "loss_regressor": loss_model,
        },
    }


def fit_classifier(dataset: pd.DataFrame, name: str, config: ComparisonConfig) -> Any:
    """Classifier ``name`` fitted on all rows (real-episode check and the stored model)."""
    prototype = make_classifiers(config.seed, config.trees, config.iterations)[name]
    return clone(prototype).fit(dataset[FEATURES], dataset["target"])


def feature_importance(dataset: pd.DataFrame, config: ComparisonConfig) -> dict[str, float]:
    """Impurity importance of a Random Forest fitted on all rows (orientation, not causality)."""
    forest = make_classifiers(config.seed, config.trees, config.iterations)["random_forest"]
    model = clone(forest).fit(dataset[FEATURES], dataset["target"])
    ranked = sorted(zip(FEATURES, model.feature_importances_, strict=True), key=lambda p: -p[1])
    return {name: float(value) for name, value in ranked}


def evaluate_real(
    dataset: pd.DataFrame,
    real: pd.DataFrame,
    episodes: pd.DataFrame,
    *,
    model_name: str,
    threshold: float,
    config: ComparisonConfig,
    horizon_days: int = 14,
) -> dict[str, Any]:
    """Fit ``model_name`` on all synthetic rows and score its risk on the real arrays."""
    model = fit_classifier(dataset, model_name, config)
    risk = _risk(model, real[FEATURES])
    scored = real.assign(risk=risk)
    detected = []
    for episode in episodes.itertuples():
        before = scored[
            (scored["array_id"] == episode.array_id)
            & (scored["local_date"] < episode.start)
            & (scored["local_date"] >= episode.start - pd.Timedelta(days=horizon_days))
        ]
        alerts = before[before["risk"] >= threshold]
        lead = int((episode.start - alerts["local_date"].min()).days) if len(alerts) else None
        detected.append(
            {
                "array_id": episode.array_id,
                "start": str(episode.start.date()),
                "days": int(episode.days),
                "median_ratio": round(float(episode.median_ratio), 2),
                "days_observed_before": len(before),
                "max_risk_before": round(float(before["risk"].max()), 3) if len(before) else None,
                "alert_lead_days": lead,
            }
        )
    quiet = scored[scored["episode_ahead"] == 0]
    positive = scored["episode_ahead"].to_numpy()
    both = positive.min() != positive.max()
    return {
        "model": model_name,
        "threshold": threshold,
        "rows": len(scored),
        "episodes": detected,
        "episodes_alerted": sum(d["alert_lead_days"] is not None for d in detected),
        "episodes_observable": sum(d["days_observed_before"] > 0 for d in detected),
        "false_alert_share": float((quiet["risk"] >= threshold).mean()) if len(quiet) else 0.0,
        "risk_pr_auc": float(average_precision_score(positive, risk)) if both else float("nan"),
        "risk_prevalence": float(positive.mean()),
    }
