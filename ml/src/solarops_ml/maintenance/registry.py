"""Versioned store of the fault risk model (issue #469, ADR #198).

Layout under ``$SOLAROPS_MODEL_DIR/maintenance`` (default ``ml/data/models/maintenance``,
gitignored), next to the production forecast models with their own ``current.json``::

    <version>/model.joblib     fitted scikit-learn classifier
    <version>/metadata.json    artifact and data SHA-256, code, seed, metrics, library versions
    current.json               {"version": "..."} pointer used by the service

Version name: ``YYYYMMDD-<algorithm>-<first 8 chars of the data sha256>``. Versions are never
overwritten. joblib is a pickle, so only load models from a trusted directory: the checksum
finds a damaged or mismatched file, not an attacker who can also rewrite the metadata.
"""

from __future__ import annotations

import hashlib
import json
import platform
import subprocess
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd

from solarops_ml import __version__
from solarops_ml.maintenance.analysis import CLASS_ORDER
from solarops_ml.maintenance.dataset import FEATURES
from solarops_ml.prediction.registry import (
    CURRENT_FILE,
    ModelLoadError,
    _write_json,
    data_hash,
    default_model_dir,
    resolve_current,
)

SCHEMA = "solarops-maintenance-model-1"
MODEL_NAME = "maintenance-risk"
ARTIFACT = "model.joblib"
ML_ROOT = Path(__file__).resolve().parents[3]


@dataclass(frozen=True)
class RiskModel:
    version: str
    model: Any
    threshold: float
    metadata: dict[str, Any] = field(default_factory=dict)

    def probabilities(self, features: dict[str, float | None]) -> dict[str, float]:
        """Probability of every class for one day; 0 for a class the model never saw."""
        x = pd.DataFrame([features])[FEATURES].astype(float)
        row = self.model.predict_proba(x)[0]
        known = dict(zip(self.model.classes_, row, strict=True))
        return {name: float(known.get(name, 0.0)) for name in CLASS_ORDER}


def risk_model_dir(base: Path | None = None) -> Path:
    return (base or default_model_dir()) / "maintenance"


def file_sha256(path: Path) -> str:
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def _git(*args: str) -> str | None:
    try:
        done = subprocess.run(
            ["git", *args], cwd=ML_ROOT, capture_output=True, text=True, check=True
        )
    except (OSError, subprocess.CalledProcessError):
        return None  # not a git checkout
    return done.stdout.strip()


def code_state() -> dict[str, Any]:
    status = _git("status", "--porcelain")
    return {
        "git_commit": _git("rev-parse", "HEAD"),
        "git_dirty": None if status is None else bool(status),
    }


def save_risk_model(
    model: Any,
    dataset: pd.DataFrame,
    result: dict[str, Any],
    model_dir: Path,
    *,
    dataset_report: dict[str, Any] | None = None,
    now: datetime | None = None,
) -> Path:
    """Write ``model`` (fitted on ``dataset``) as a new version and make it current.

    ``result`` is the output of ``compare`` on the same dataset, optionally with ``real``.
    """
    import joblib
    import sklearn

    now = (now or datetime.now(UTC)).astimezone(UTC)
    report = dataset_report or {}
    selection = result["selection"]
    config = result["config"]
    digest = data_hash(dataset)
    version = f"{now:%Y%m%d}-{selection['classifier']}-{digest[:8]}"
    path = model_dir / version
    if path.exists():
        raise ValueError(f"model version {version} already exists in {model_dir}")
    previous = resolve_current(model_dir)
    code = code_state()
    path.mkdir(parents=True)
    joblib.dump(model, path / ARTIFACT, compress=3)
    dates = pd.to_datetime(dataset["local_date"])
    lock = ML_ROOT / "uv.lock"
    metadata = {
        "schema": SCHEMA,
        "version": version,
        "created_at": now.isoformat(),
        "model": {
            "name": MODEL_NAME,
            "algorithm": f"{type(model).__module__}.{type(model).__name__}",
            "artifact_file": ARTIFACT,
            "artifact_sha256": file_sha256(path / ARTIFACT),
            "features": FEATURES,
            "classes": [str(c) for c in model.classes_],
            "risk_threshold": selection["risk_threshold"],
        },
        "code": code,
        "data": {
            "sha256": digest,
            "rows": len(dataset),
            "start": str(dates.min().date()),
            "end": str(dates.max().date()),
            "arrays": sorted(dataset["array_id"].unique().tolist()),
            "classes": {str(k): int(v) for k, v in dataset["target"].value_counts().items()},
            "dataset_config": report.get("config"),
            "inputs": report.get("inputs", []),
        },
        "training": {"seed": config["seed"], "params": model.get_params()},
        "evaluation": {"config": config, "folds": result["folds"]},
        "metrics": {"classification": result["classification"], "real": result.get("real")},
        "selection": selection,
        "environment": {
            "solarops_ml": __version__,
            "python": platform.python_version(),
            "numpy": np.__version__,
            "pandas": pd.__version__,
            "scikit-learn": sklearn.__version__,
            "joblib": joblib.__version__,
            "uv_lock_sha256": file_sha256(lock) if lock.is_file() else None,
        },
        "lineage": {"previous_version": previous.name if previous else None},
    }
    _write_json(path / "metadata.json", metadata)
    set_current(model_dir, version)
    return path


def list_versions(model_dir: Path) -> list[str]:
    if not model_dir.is_dir():
        return []
    return sorted(p.name for p in model_dir.iterdir() if (p / "metadata.json").is_file())


def set_current(model_dir: Path, version: str) -> None:
    if version not in list_versions(model_dir):
        raise ModelLoadError(f"unknown model version {version!r} in {model_dir}")
    _write_json(model_dir / CURRENT_FILE, {"version": version})


def load_risk_model(path: Path) -> RiskModel:
    """Load a version; a damaged file or another scikit-learn or feature list is an error."""
    import joblib
    import sklearn

    try:
        metadata = json.loads((path / "metadata.json").read_text("utf-8"))
        info = metadata["model"]
        expected_sha, features = info["artifact_sha256"], info["features"]
        threshold = float(info["risk_threshold"])
        trained_with = metadata["environment"]["scikit-learn"]
        actual_sha = file_sha256(path / ARTIFACT)
    except (OSError, ValueError, KeyError, TypeError) as exc:
        raise ModelLoadError(f"cannot load model from {path}: {exc!r}") from exc
    if actual_sha != expected_sha:
        raise ModelLoadError(f"SHA-256 of {path / ARTIFACT} does not match its metadata")
    if trained_with != sklearn.__version__:
        raise ModelLoadError(
            f"model {path.name} needs scikit-learn {trained_with}, not {sklearn.__version__}"
        )
    if features != FEATURES:
        raise ModelLoadError(f"model {path.name} was trained on different features")
    model = joblib.load(path / ARTIFACT)
    if hasattr(model, "n_jobs"):
        model.n_jobs = 1  # one row per request, a thread pool would only slow it down
    return RiskModel(path.name, model, threshold, metadata)


def load_current(model_dir: Path) -> RiskModel:
    current = resolve_current(model_dir)
    if current is None:
        raise ModelLoadError(
            f"no maintenance risk model in {model_dir} (python -m solarops_ml.maintenance train)"
        )
    return load_risk_model(current)
