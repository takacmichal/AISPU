"""Versioned fault risk model and ``POST /v1/maintenance/risk`` (issue #469)."""

from __future__ import annotations

import json
from collections.abc import Iterator
from datetime import UTC, datetime
from pathlib import Path
from typing import get_args

import httpx
import numpy as np
import pandas as pd
import pytest
from fastapi.testclient import TestClient

from solarops_ml.api import app
from solarops_ml.maintenance import api as risk_api
from solarops_ml.maintenance import blob
from solarops_ml.maintenance.analysis import CLASS_ORDER
from solarops_ml.maintenance.api import DailyFeatures, RiskClass, get_risk_model
from solarops_ml.maintenance.blob import load_served_model
from solarops_ml.maintenance.cli import main as cli_main
from solarops_ml.maintenance.dataset import FEATURES, season
from solarops_ml.maintenance.model import ComparisonConfig, compare, fit_classifier
from solarops_ml.maintenance.registry import (
    RiskModel,
    list_versions,
    load_current,
    load_risk_model,
    save_risk_model,
    set_current,
)
from solarops_ml.prediction.registry import ModelLoadError, data_hash

NOW = datetime(2026, 11, 30, 9, 0, tzinfo=UTC)
SMALL = ComparisonConfig(
    seed=1, n_splits=2, train_end="2024-03-31", test_start="2024-04-15", trees=10, iterations=5
)
URL = "/v1/maintenance/risk"
INSTALLATION = "7f3c2d9e-1b4a-4c55-9a1e-2d6f0b8e1a10"
HEALTHY = {
    "rDay": 1.0, "rMed7": 1.0, "rMin7": 0.98, "rMed30": 1.0, "rSlope14": 0.0, "rSlope30": 0.0,
    "under95Share": 0.0, "under85Share": 0.0, "rHourMin": 0.97, "rHourMinLocalH": 8,
    "worstWindowRatio": 0.99, "zeroHours": 0, "hotRatio": 1.0, "hotHours": 0,
    "cellTempMaxC": 45.0, "daysSinceRain": 3, "rain7DMm": 6.0, "ghiKwhM2": 5.0,
    "validHours": 10, "kwp": 5.5, "ageYears": 8,
}  # fmt: skip
SOILED = HEALTHY | {
    "rDay": 0.9, "rMed7": 0.9, "rMin7": 0.9, "rMed30": 0.9, "rSlope14": -0.005,
    "rSlope30": -0.005, "daysSinceRain": 60, "rain7DMm": 0.0,
}  # fmt: skip


def make_dataset() -> pd.DataFrame:
    """Four arrays x 150 days; every second 15-day block drifts down (soiling ahead)."""
    rng = np.random.default_rng(7)
    frames = []
    for array in range(4):
        days = pd.date_range("2024-01-01", periods=150, freq="D")
        soiled = (np.arange(150) // 15 + array) % 2 == 1
        r = np.where(soiled, 0.9, 1.0) + rng.normal(0, 0.005, 150)
        slope = np.where(soiled, -0.005, 0.0)
        sin, cos = season(days.dayofyear.to_numpy())
        frames.append(pd.DataFrame({
            "array_id": str(array), "replica": 0, "local_date": days,
            "r_day": r, "r_med_7": r, "r_min_7": r - 0.01, "r_med_30": r, "r_slope_14": slope,
            "r_slope_30": slope, "under_95_share": 0.0, "under_85_share": 0.0,
            "r_hour_min": 0.97, "r_hour_min_local_h": 8.0, "worst_window_ratio": 0.99,
            "zero_hours": 0, "hot_ratio": 1.0, "hot_hours": 0, "cell_temp_max_c": 45.0,
            "days_since_rain": np.where(soiled, 60.0, 3.0),
            "rain_7d_mm": np.where(soiled, 0.0, 6.0), "ghi_kwh_m2": 5.0, "valid_hours": 10,
            "kwp": 5.5, "age_years": 8.0, "doy_sin": sin, "doy_cos": cos,
            "target": np.where(soiled, "soiling", "none"),
            "loss_next": np.where(soiled, 0.1, 0.0),
        }))  # fmt: skip
    return pd.concat(frames, ignore_index=True)


@pytest.fixture(scope="module")
def dataset() -> pd.DataFrame:
    return make_dataset()


@pytest.fixture(scope="module")
def result(dataset: pd.DataFrame) -> dict:
    compared = compare(dataset, SMALL)
    compared["selection"] |= {"classifier": "random_forest", "risk_threshold": 0.45}
    return compared


@pytest.fixture(scope="module")
def store(
    dataset: pd.DataFrame, result: dict, tmp_path_factory: pytest.TempPathFactory
) -> tuple[Path, Path]:
    root = tmp_path_factory.mktemp("models") / "maintenance"
    model = fit_classifier(dataset, "random_forest", SMALL)
    return root, save_risk_model(model, dataset, result, root, now=NOW)


@pytest.fixture
def copied(store: tuple[Path, Path], tmp_path: Path) -> Path:
    """A private copy of the stored version that a test may damage."""
    target = tmp_path / store[1].name
    target.mkdir()
    for file in store[1].iterdir():
        (target / file.name).write_bytes(file.read_bytes())
    return target


@pytest.fixture
def client(store: tuple[Path, Path]) -> Iterator[TestClient]:
    model = load_current(store[0])
    app.dependency_overrides[get_risk_model] = lambda: model
    yield TestClient(app)
    app.dependency_overrides.clear()


def body(features: dict | None = None, **overrides: object) -> dict:
    return {
        "installationId": INSTALLATION,
        "localDate": "2024-03-01",
        "features": (features or HEALTHY) | overrides,
    }


@pytest.fixture(autouse=True)
def local_mode(monkeypatch: pytest.MonkeyPatch) -> None:
    """Models come from the local directory unless a test configures Blob Storage."""
    monkeypatch.delenv("SOLAROPS_MODEL_STORE_URL", raising=False)


# --- registry -------------------------------------------------------------------------------


def test_metadata_describes_data_code_model_and_metrics(
    store: tuple[Path, Path], dataset: pd.DataFrame, result: dict
) -> None:
    root, path = store
    metadata = json.loads((path / "metadata.json").read_text("utf-8"))

    digest = data_hash(dataset)
    assert path.name == f"20261130-random_forest-{digest[:8]}"
    assert metadata["version"] == path.name
    assert metadata["data"]["sha256"] == digest
    assert metadata["data"]["rows"] == len(dataset)
    assert metadata["training"]["seed"] == SMALL.seed
    assert metadata["training"]["params"]["n_estimators"] == SMALL.trees
    assert metadata["model"]["features"] == FEATURES
    assert metadata["model"]["risk_threshold"] == 0.45
    assert len(metadata["model"]["artifact_sha256"]) == 64
    assert metadata["metrics"]["classification"] == result["classification"]
    assert {"git_commit", "git_dirty"} <= set(metadata["code"])
    assert {"python", "scikit-learn", "joblib", "uv_lock_sha256"} <= set(metadata["environment"])
    assert metadata["lineage"]["previous_version"] is None
    assert json.loads((root / "current.json").read_text())["version"] == path.name


def test_loaded_model_predicts_like_the_trained_one(
    store: tuple[Path, Path], dataset: pd.DataFrame
) -> None:
    trained = fit_classifier(dataset, "random_forest", SMALL)  # same seed -> same model
    loaded = load_current(store[0])

    rows = dataset[FEATURES].iloc[::37]
    np.testing.assert_allclose(loaded.model.predict_proba(rows), trained.predict_proba(rows))
    assert loaded.model.n_jobs == 1


def test_versions_are_immutable_and_can_be_rolled_back(
    dataset: pd.DataFrame, result: dict, tmp_path: Path
) -> None:
    model = fit_classifier(dataset, "random_forest", SMALL)
    first = save_risk_model(model, dataset, result, tmp_path, now=NOW)
    with pytest.raises(ValueError, match="already exists"):
        save_risk_model(model, dataset, result, tmp_path, now=NOW)

    later = datetime(2026, 12, 1, tzinfo=UTC)
    second = save_risk_model(model, dataset, result, tmp_path, now=later)
    metadata = json.loads((second / "metadata.json").read_text("utf-8"))
    assert metadata["lineage"]["previous_version"] == first.name
    assert list_versions(tmp_path) == [first.name, second.name]
    assert load_current(tmp_path).version == second.name

    set_current(tmp_path, first.name)
    assert load_current(tmp_path).version == first.name
    with pytest.raises(ModelLoadError, match="unknown"):
        set_current(tmp_path, "nope")


def test_missing_model_is_an_error(tmp_path: Path) -> None:
    with pytest.raises(ModelLoadError, match="no maintenance risk model"):
        load_current(tmp_path)


def test_changed_artifact_is_not_unpickled(copied: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    with (copied / "model.joblib").open("ab") as handle:
        handle.write(b"x")
    monkeypatch.setattr("joblib.load", lambda *_: pytest.fail("unpickled a changed artifact"))

    with pytest.raises(ModelLoadError, match="SHA-256"):
        load_risk_model(copied)


@pytest.mark.parametrize(
    ("section", "key", "value", "message"),
    [
        ("environment", "scikit-learn", "0.0.1", "scikit-learn"),
        ("model", "features", ["r_day"], "features"),
    ],
)
def test_incompatible_model_is_rejected(
    copied: Path, section: str, key: str, value: object, message: str
) -> None:
    file = copied / "metadata.json"
    metadata = json.loads(file.read_text("utf-8"))
    metadata[section][key] = value
    file.write_text(json.dumps(metadata), encoding="utf-8")

    with pytest.raises(ModelLoadError, match=message):
        load_risk_model(copied)


@pytest.mark.parametrize("content", ["{", "{}", "[]"])
def test_broken_metadata_is_a_load_error(copied: Path, content: str) -> None:
    (copied / "metadata.json").write_text(content, encoding="utf-8")

    with pytest.raises(ModelLoadError):
        load_risk_model(copied)


# --- endpoint -------------------------------------------------------------------------------


def test_contract_covers_the_model_features_and_classes() -> None:
    derived = {"doy_sin", "doy_cos"}  # computed from localDate
    assert set(DailyFeatures.model_fields) | derived == set(FEATURES)
    assert list(get_args(RiskClass)) == CLASS_ORDER


def test_healthy_plant_has_low_risk_and_no_cause(
    client: TestClient, store: tuple[Path, Path]
) -> None:
    response = client.post(URL, json=body())

    assert response.status_code == 200
    data = response.json()
    assert data["installationId"] == INSTALLATION
    assert data["localDate"] == "2024-03-01"
    assert data["modelVersion"] == store[1].name
    assert list(data["probabilities"]) == CLASS_ORDER
    assert sum(data["probabilities"].values()) == pytest.approx(1, abs=1e-3)
    assert data["probabilities"]["derating"] == 0  # class the model never saw
    assert data["risk"] == pytest.approx(1 - data["probabilities"]["none"], abs=1e-3)
    assert data["risk"] < data["riskThreshold"] == 0.45
    assert data["likelyCause"] is None


def test_drifting_plant_has_high_risk_with_its_cause(client: TestClient) -> None:
    data = client.post(URL, json=body(SOILED)).json()

    assert data["risk"] >= data["riskThreshold"]
    assert data["likelyCause"] == "soiling"


def test_cause_is_the_most_likely_fault_even_when_none_leads() -> None:
    class Fixed:
        classes_ = np.array(["none", "shading", "soiling"])

        def predict_proba(self, x: pd.DataFrame) -> np.ndarray:
            assert list(x.columns) == FEATURES
            assert x["doy_sin"].iloc[0] == pytest.approx(season(61)[0])  # 2024-03-01
            return np.array([[0.5, 0.2, 0.3]])

    app.dependency_overrides[get_risk_model] = lambda: RiskModel("v", Fixed(), 0.45)
    try:
        data = TestClient(app).post(URL, json=body()).json()
    finally:
        app.dependency_overrides.clear()

    assert data["risk"] == 0.5
    assert data["likelyCause"] == "soiling"


def test_missing_history_is_allowed_only_for_rolling_features(client: TestClient) -> None:
    rolling = dict.fromkeys(["rMed7", "rMin7", "rMed30", "rSlope14", "rSlope30"])

    assert client.post(URL, json=body(**rolling)).status_code == 200
    assert client.post(URL, json=body(rDay=None)).status_code == 422


@pytest.mark.parametrize(
    "overrides",
    [
        {"rDay": -0.1},
        {"rDay": 1e300},  # does not fit the float32 of the trees
        {"rSlope14": "NaN"},
        {"under95Share": 1.5},
        {"rHourMinLocalH": 24},
        {"validHours": 3},  # fewer valid hours than any training day
        {"daysSinceRain": 366},
        {"kwp": 0},
        {"arrayId": "61"},  # unknown field
    ],
)
def test_invalid_features_are_a_422_problem(client: TestClient, overrides: dict) -> None:
    response = client.post(URL, json=body(**overrides))

    assert response.status_code == 422
    assert response.headers["content-type"] == "application/problem+json"
    problem = response.json()
    assert problem["traceId"]
    assert next(iter(overrides)) in problem["errors"][0]["loc"]


def test_missing_feature_and_bad_date_are_rejected(client: TestClient) -> None:
    incomplete = body()
    del incomplete["features"]["kwp"]

    assert client.post(URL, json=incomplete).status_code == 422
    assert client.post(URL, json=body() | {"localDate": "1.3.2024"}).status_code == 422


def test_without_a_model_only_the_risk_endpoint_is_unavailable(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("SOLAROPS_MODEL_DIR", str(tmp_path))
    risk_api._default_model.cache_clear()
    client = TestClient(app)

    response = client.post(URL, json=body())

    assert response.status_code == 503
    assert response.headers["content-type"] == "application/problem+json"
    assert "no maintenance risk model" in response.json()["detail"]
    assert client.get("/health").status_code == 200


def test_endpoint_serves_the_current_version_from_the_model_dir(
    store: tuple[Path, Path], monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("SOLAROPS_MODEL_DIR", str(store[0].parent))
    risk_api._default_model.cache_clear()
    try:
        response = TestClient(app).post(URL, json=body())
    finally:
        risk_api._default_model.cache_clear()

    assert response.status_code == 200
    assert response.json()["modelVersion"] == store[1].name


def test_openapi_documents_the_endpoint() -> None:
    schema = TestClient(app).get("/openapi.json").json()
    operation = schema["paths"][URL]["post"]

    assert {"200", "422", "503"} <= set(operation["responses"])
    features = schema["components"]["schemas"]["DailyFeatures"]
    assert set(features["properties"]) == set(HEALTHY)
    assert all("description" in p for p in features["properties"].values())


# --- Blob Storage ---------------------------------------------------------------------------

STORE_URL = "https://store.example/models"
IDENTITY_URL = "http://identity.local/msi/token"


class FakeAzure:
    """Managed identity endpoint and a private Blob container with one stored version."""

    def __init__(self, path: Path) -> None:
        self.blobs = {f"/models/maintenance-risk/{path.name}/{f.name}": f for f in path.iterdir()}
        self.requests: list[httpx.Request] = []
        self.identity_status = 200

    def __call__(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        if request.url.host == "identity.local":
            assert request.headers["X-IDENTITY-HEADER"] == "header-secret"
            assert dict(request.url.params) == {
                "resource": "https://storage.azure.com/",
                "api-version": "2019-08-01",
                "client_id": "client-1",
            }
            return httpx.Response(self.identity_status, json={"access_token": "token-1"})
        assert request.headers["Authorization"] == "Bearer token-1"
        assert request.headers["x-ms-version"]
        file = self.blobs.get(request.url.path)
        return httpx.Response(200, content=file.read_bytes()) if file else httpx.Response(404)


@pytest.fixture
def azure(
    store: tuple[Path, Path], tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> Iterator[FakeAzure]:
    fake = FakeAzure(store[1])
    monkeypatch.setattr(blob, "_client", lambda: httpx.Client(transport=httpx.MockTransport(fake)))
    monkeypatch.setenv("SOLAROPS_MODEL_DIR", str(tmp_path))  # no local model
    monkeypatch.setenv("SOLAROPS_MODEL_STORE_URL", STORE_URL + "/")
    monkeypatch.setenv("SOLAROPS_MAINTENANCE_MODEL_VERSION", store[1].name)
    monkeypatch.setenv("IDENTITY_ENDPOINT", IDENTITY_URL)
    monkeypatch.setenv("IDENTITY_HEADER", "header-secret")
    monkeypatch.setenv("AZURE_CLIENT_ID", "client-1")
    risk_api._default_model.cache_clear()
    yield fake
    risk_api._default_model.cache_clear()


def test_configured_version_is_loaded_from_blob_storage(
    azure: FakeAzure, store: tuple[Path, Path], dataset: pd.DataFrame
) -> None:
    loaded = load_served_model()

    assert loaded.version == store[1].name
    rows = dataset[FEATURES].iloc[::50]
    np.testing.assert_allclose(
        loaded.model.predict_proba(rows), load_current(store[0]).model.predict_proba(rows)
    )


def test_startup_downloads_the_model_once(azure: FakeAzure, store: tuple[Path, Path]) -> None:
    with TestClient(app) as client:
        downloaded = len(azure.requests)
        assert downloaded == 3  # token, metadata.json, model.joblib
        response = client.post(URL, json=body())

    assert response.json()["modelVersion"] == store[1].name
    assert len(azure.requests) == downloaded


def test_failed_startup_download_keeps_the_service_up_and_is_retried(azure: FakeAzure) -> None:
    azure.identity_status = 500
    with TestClient(app) as client:
        assert client.get("/health").status_code == 200
        failed = client.post(URL, json=body())
        azure.identity_status = 200
        recovered = client.post(URL, json=body())

    assert failed.status_code == 503
    assert "header-secret" not in failed.text
    assert recovered.status_code == 200


def test_unknown_version_in_blob_storage_is_a_load_error(
    azure: FakeAzure, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setenv("SOLAROPS_MAINTENANCE_MODEL_VERSION", "20200101-random_forest-00000000")

    with pytest.raises(ModelLoadError, match="404"):
        load_served_model()


def test_damaged_blob_is_rejected(azure: FakeAzure, tmp_path: Path) -> None:
    damaged = tmp_path / "damaged"
    damaged.write_bytes(b"x")
    artifact = next(name for name in azure.blobs if name.endswith("model.joblib"))
    azure.blobs[artifact] = damaged

    with pytest.raises(ModelLoadError, match="SHA-256"):
        load_served_model()


@pytest.mark.parametrize("version", ["", "../other", ".."])
def test_store_needs_a_valid_version(
    azure: FakeAzure, monkeypatch: pytest.MonkeyPatch, version: str
) -> None:
    monkeypatch.setenv("SOLAROPS_MAINTENANCE_MODEL_VERSION", version)

    with pytest.raises(ModelLoadError, match="SOLAROPS_MAINTENANCE_MODEL_VERSION"):
        load_served_model()
    assert azure.requests == []


def test_store_needs_a_managed_identity(azure: FakeAzure, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("IDENTITY_ENDPOINT")

    with pytest.raises(ModelLoadError, match="managed identity"):
        load_served_model()


def test_network_error_is_a_load_error(azure: FakeAzure, monkeypatch: pytest.MonkeyPatch) -> None:
    def refuse(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectTimeout("timed out", request=request)

    transport = httpx.MockTransport(refuse)
    monkeypatch.setattr(blob, "_client", lambda: httpx.Client(transport=transport))

    with pytest.raises(ModelLoadError, match="ConnectTimeout"):
        load_served_model()


# --- CLI ------------------------------------------------------------------------------------


def test_cli_trains_lists_and_rolls_back(
    dataset: pd.DataFrame, tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    table = tmp_path / "dataset.parquet"
    dataset.to_parquet(table, index=False)
    (tmp_path / "dataset-report.json").write_text(
        json.dumps({"config": {"seed": 9}, "inputs": [{"file": "a.csv", "sha256": "ab"}]})
    )
    models = tmp_path / "models"

    assert cli_main([
        "train", "--dataset", str(table), "--data-dir", str(tmp_path / "none"),
        "--model-dir", str(models), "--seed", "1", "--n-splits", "2",
        "--train-end", SMALL.train_end, "--test-start", SMALL.test_start,
        "--trees", "10", "--iterations", "5",
    ]) == 0  # fmt: skip

    stored = load_current(models / "maintenance")
    assert stored.metadata["data"]["dataset_config"] == {"seed": 9}
    assert stored.metadata["data"]["inputs"] == [{"file": "a.csv", "sha256": "ab"}]
    capsys.readouterr()
    assert cli_main(["list", "--model-dir", str(models)]) == 0
    assert capsys.readouterr().out == f"* {stored.version}\n"
    assert cli_main(["use", stored.version, "--model-dir", str(models)]) == 0
    assert cli_main(["use", "nope", "--model-dir", str(models)]) == 2


def test_cli_train_without_a_dataset_fails(tmp_path: Path) -> None:
    missing = tmp_path / "none.parquet"
    assert cli_main(["train", "--dataset", str(missing), "--model-dir", str(tmp_path)]) == 2
    assert not (tmp_path / "maintenance").exists()
