"""Expected power of an array from its peers on the same site (ADR #461).

All DKASC arrays share the weather, so the median power per kWp of the *other* arrays at the
same hour, times the array's kWp, is its expected power. A calibration factor per month and
local hour of day absorbs the array's own orientation, rating, technology and seasonal shading
(falling back to the hour of day, then to one factor); it is learnt only from hours up to
``calibration_end`` (the training period), so test hours never shape their own expectation.
"""

from __future__ import annotations

import numpy as np
import pandas as pd

from solarops_ml.maintenance.dkasc import UTC_OFFSET_HOURS

MIN_PEERS = 3
MIN_CALIBRATION_HOURS = 10  # per month and hour of day, else the hour-of-day factor
MIN_EXPECTED_FRACTION = 0.05  # calibration uses daylight hours only (ADR #194)
CALIBRATION_RANGE = (0.25, 4.0)


def peer_expected(
    power_w: pd.DataFrame,
    kwp: pd.Series,
    *,
    calibration_end: pd.Timestamp | None,
    min_peers: int = MIN_PEERS,
    peers: list[str] | None = None,
    calibration_mask: pd.DataFrame | None = None,
) -> pd.DataFrame:
    """Expected hourly power in W for every column of ``power_w`` (UTC hour-start index).

    ``kwp`` maps the columns to their DC capacity. Hours with fewer than ``min_peers`` peers
    with data are NaN. Without ``calibration_end`` the calibration factor is 1. ``peers``
    limits the reference arrays (default: all other columns); ``calibration_mask`` (same shape,
    ``False`` = skip) keeps known fault episodes out of the calibration.
    """
    specific = power_w / (kwp * 1000)
    local = power_w.index + pd.Timedelta(hours=UTC_OFFSET_HOURS)
    local_hour = np.asarray(local.hour)
    slot = np.asarray(local.month) * 100 + local_hour
    expected = {}
    for column in power_w.columns:
        others = specific[[c for c in (peers or specific.columns) if c != column]]
        median = others.median(axis=1, skipna=True).where(others.notna().sum(axis=1) >= min_peers)
        base = median * kwp[column] * 1000
        factor = pd.Series(1.0, index=power_w.index)
        if calibration_end is not None:
            rated = kwp[column] * 1000
            use = (
                (power_w.index <= calibration_end)
                & (base >= MIN_EXPECTED_FRACTION * rated).to_numpy()
                & power_w[column].notna().to_numpy()
            )
            if calibration_mask is not None and column in calibration_mask:
                use &= calibration_mask[column].reindex(power_w.index).fillna(True).to_numpy(bool)
            ratio = (power_w[column] / base)[use]
            by_slot = ratio.groupby(slot[use]).agg(["median", "size"])
            by_slot = by_slot.loc[by_slot["size"] >= MIN_CALIBRATION_HOURS, "median"]
            by_hour = ratio.groupby(local_hour[use]).median()
            fallback = float(ratio.median()) if len(ratio) else 1.0
            factor = (
                pd.Series(slot, index=power_w.index)
                .map(by_slot)
                .fillna(pd.Series(local_hour, index=power_w.index).map(by_hour))
                .fillna(fallback)
                .clip(*CALIBRATION_RANGE)
            )
        expected[column] = base * factor
    return pd.DataFrame(expected, index=power_w.index)
