"""Model version from Azure Blob Storage (issue #469, ADR #198 and #201).

With ``$SOLAROPS_MODEL_STORE_URL`` (URL of the container, e.g.
``https://<account>.blob.core.windows.net/models``) the service downloads
``maintenance-risk/$SOLAROPS_MAINTENANCE_MODEL_VERSION/`` with the managed identity of its
Container App (``$AZURE_CLIENT_ID`` selects a user-assigned one). There are no keys. Without
the URL it uses the local model directory. Plain httpx keeps the Azure SDK out of the image.
"""

from __future__ import annotations

import os
import tempfile
from pathlib import Path

import httpx

from solarops_ml.maintenance.registry import (
    ARTIFACT,
    MODEL_NAME,
    RiskModel,
    load_current,
    load_risk_model,
    risk_model_dir,
)
from solarops_ml.prediction.registry import ModelLoadError

IDENTITY_API_VERSION = "2019-08-01"
STORAGE_API_VERSION = "2023-11-03"


def _client() -> httpx.Client:
    return httpx.Client(timeout=httpx.Timeout(10, read=30))


def _access_token(client: httpx.Client) -> str:
    endpoint, header = os.environ.get("IDENTITY_ENDPOINT"), os.environ.get("IDENTITY_HEADER")
    if not endpoint or not header:
        raise ModelLoadError("no managed identity to read the model store (IDENTITY_ENDPOINT)")
    params = {"resource": "https://storage.azure.com/", "api-version": IDENTITY_API_VERSION}
    if client_id := os.environ.get("AZURE_CLIENT_ID"):
        params["client_id"] = client_id
    response = client.get(endpoint, params=params, headers={"X-IDENTITY-HEADER": header})
    response.raise_for_status()
    return response.json()["access_token"]


def _download(store_url: str, version: str, target: Path) -> None:
    with _client() as client:
        headers = {
            "Authorization": f"Bearer {_access_token(client)}",
            "x-ms-version": STORAGE_API_VERSION,
        }
        for name in ("metadata.json", ARTIFACT):
            url = f"{store_url.rstrip('/')}/{MODEL_NAME}/{version}/{name}"
            with client.stream("GET", url, headers=headers) as response:
                response.raise_for_status()
                with (target / name).open("wb") as handle:
                    for chunk in response.iter_bytes():
                        handle.write(chunk)


def load_served_model() -> RiskModel:
    """The model the service should use: from Blob Storage when configured, else local."""
    store_url = os.environ.get("SOLAROPS_MODEL_STORE_URL")
    if not store_url:
        return load_current(risk_model_dir())
    version = os.environ.get("SOLAROPS_MAINTENANCE_MODEL_VERSION", "")
    if version in ("", "..") or Path(version).name != version:
        raise ModelLoadError("SOLAROPS_MAINTENANCE_MODEL_VERSION must name a model version")
    # The model stays in memory, so the files are needed only while it loads.
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / version
        path.mkdir()
        try:
            _download(store_url, version, path)
        except httpx.HTTPStatusError as exc:
            status = exc.response.status_code
            raise ModelLoadError(f"cannot download model {version}: HTTP {status}") from exc
        except (httpx.HTTPError, OSError, ValueError, KeyError) as exc:
            raise ModelLoadError(f"cannot download model {version}: {type(exc).__name__}") from exc
        return load_risk_model(path)
