"""``POST /v1/maintenance/risk``: fault risk of one installation for the next 14 days (#469).

The backend (#471) sends the features of one local day, defined as in ``dataset.py`` (the same
``daily_features`` the model was trained on). The season is derived here from ``localDate``.
There is no fallback model: without a valid artifact the endpoint answers 503.
"""

from __future__ import annotations

import logging
import os
from datetime import date
from functools import lru_cache
from threading import Lock
from typing import Annotated, Literal
from uuid import UUID

from fastapi import APIRouter, Depends
from pydantic import BaseModel, ConfigDict, Field
from pydantic.alias_generators import to_camel

from solarops_ml.maintenance.analysis import FAULT_ORDER
from solarops_ml.maintenance.blob import load_served_model
from solarops_ml.maintenance.dataset import NONE, DatasetConfig, season
from solarops_ml.maintenance.registry import RiskModel
from solarops_ml.prediction.registry import ModelLoadError

logger = logging.getLogger(__name__)

FaultClass = Literal["soiling", "shading", "string_outage", "derating", "inverter_fault"]
RiskClass = Literal[
    "none", "soiling", "shading", "string_outage", "derating", "inverter_fault"
]  # fmt: skip

# Upper bounds only keep the values finite in the float32 of the trees.
Ratio = Annotated[float, Field(ge=0, le=100)]
Slope = Annotated[float, Field(ge=-100, le=100)]
Share = Annotated[float, Field(ge=0, le=1)]
Hours = Annotated[int, Field(ge=0, le=24)]

router = APIRouter(prefix="/v1/maintenance", tags=["maintenance"])


class _Camel(BaseModel):
    model_config = ConfigDict(
        alias_generator=to_camel, populate_by_name=True, extra="forbid", allow_inf_nan=False
    )


class DailyFeatures(_Camel):
    """Features of one local day ``d`` from data up to its end; ``r`` = actual / expected power.

    A valid hour has GHI > 50 W/m2, expected power >= 5 % of the rated power and known actual
    power. The rolling features may be null when there is not enough history.
    """

    r_day: Ratio = Field(description="Actual / expected energy of the valid hours of the day")
    r_med_7: Ratio | None = Field(description="Median rDay of 7 days (null: under 3 days)")
    r_min_7: Ratio | None = Field(description="Minimum rDay of 7 days (null: under 3 days)")
    r_med_30: Ratio | None = Field(description="Median rDay of 30 days (null: under 7 days)")
    r_slope_14: Slope | None = Field(
        description="Linear slope of rDay per day over 14 days (null: under 5 days)"
    )
    r_slope_30: Slope | None = Field(
        description="Linear slope of rDay per day over 30 days (null: under 5 days)"
    )
    under_95_share: Share = Field(description="Share of valid hours with r < 0.95")
    under_85_share: Share = Field(description="Share of valid hours with r < 0.85")
    r_hour_min: Ratio = Field(description="Lowest hourly r of the day")
    r_hour_min_local_h: int = Field(ge=0, le=23, description="Its local hour (first on ties)")
    worst_window_ratio: Ratio = Field(
        description="Lowest r of 3 consecutive valid hours / rDay (1 without such a window)"
    )
    zero_hours: Hours = Field(description="Hours with GHI > 50 W/m2 and power < 1 % of rated")
    hot_ratio: Ratio = Field(
        description="r of valid hours with a cell above 65 C / r of the others (1 if undefined)"
    )
    hot_hours: Hours = Field(description="Valid hours with a cell above 65 C")
    cell_temp_max_c: float = Field(
        ge=-90, le=150, description="Highest cell temperature, NOCT: air + plane irradiance / 32"
    )
    days_since_rain: int = Field(
        ge=0, le=365, description="Days since >= 5 mm of rain; 365 = longer ago or unknown"
    )
    rain_7d_mm: float = Field(ge=0, le=5000, description="Rain of the last 7 days, mm")
    ghi_kwh_m2: float = Field(ge=0, le=20, description="Daily GHI, kWh/m2")
    valid_hours: int = Field(
        ge=DatasetConfig.min_valid_hours,
        le=24,
        description="Valid hours; days with fewer are not in the training data",
    )
    kwp: float = Field(gt=0, le=100_000, description="Rated power, kWp")
    age_years: int = Field(ge=0, le=100, description="Year of the day - installation year")


class RiskRequest(_Camel):
    installation_id: UUID
    local_date: date = Field(description="Local day d of the features")
    features: DailyFeatures


class RiskResponse(_Camel):
    installation_id: UUID
    local_date: date
    model_version: str
    probabilities: dict[RiskClass, float] = Field(
        description="Class = the fault behind the first daily energy loss >= 5 % in the days "
        "d + 1 to d + 14, or none. Overestimated (faults are oversampled, ADR #461)"
    )
    risk: float = Field(description="1 - P(none)")
    risk_threshold: float = Field(description="Alert threshold of this model version")
    likely_cause: FaultClass | None = Field(
        description="Most probable fault; null when the risk is below the threshold"
    )


@lru_cache(maxsize=1)
def _default_model() -> RiskModel:
    return load_served_model()  # an error is not cached, the next request retries


_load_lock = Lock()


def get_risk_model() -> RiskModel:
    with _load_lock:  # concurrent first requests load the model once
        return _default_model()


def preload_model() -> None:
    """Download the model at startup (ADR #201); the production forecast works without it."""
    if not os.environ.get("SOLAROPS_MODEL_STORE_URL"):
        return
    try:
        logger.info("maintenance risk model %s loaded", get_risk_model().version)
    except ModelLoadError as exc:
        logger.warning("maintenance risk model not available: %s", exc)


RiskModelDep = Annotated[RiskModel, Depends(get_risk_model)]


@router.post(
    "/risk",
    response_model=RiskResponse,
    response_model_by_alias=True,
    summary="Fault risk of one installation for the next 14 days",
    responses={
        422: {"description": "Invalid input (application/problem+json)"},
        503: {"description": "Model artifact could not be loaded (application/problem+json)"},
    },
)
def risk(request: RiskRequest, model: RiskModelDep) -> RiskResponse:
    """Class probabilities, risk and likely cause from the features of one local day.

    Skip days with an open underproduction alarm (ADR #194): the model is not trained on them.
    """
    doy_sin, doy_cos = season(request.local_date.timetuple().tm_yday)
    features = request.features.model_dump() | {"doy_sin": doy_sin, "doy_cos": doy_cos}
    probabilities = model.probabilities(features)
    value = 1 - probabilities[NONE]
    cause = max(FAULT_ORDER, key=lambda name: probabilities[name])
    return RiskResponse(
        installation_id=request.installation_id,
        local_date=request.local_date,
        model_version=model.version,
        probabilities={name: round(p, 4) for name, p in probabilities.items()},
        risk=round(value, 4),
        risk_threshold=model.threshold,
        likely_cause=cause if value >= model.threshold else None,
    )
