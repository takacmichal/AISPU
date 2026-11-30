"""Analysis of the fault prediction dataset (issue #466): tables and the data behind the charts.

Plotting stays in the notebook ``ml/notebooks/466-data-analysis.ipynb`` (matplotlib is in the
``experiment`` group); these functions are plain pandas so they are tested in CI.
"""

from __future__ import annotations

from collections.abc import Iterable

import pandas as pd

from solarops_ml.maintenance.dataset import (
    FEATURES,
    DatasetConfig,
    daily_loss,
    daily_ratio,
    iter_series,
)
from solarops_ml.maintenance.dkasc import UTC_OFFSET_HOURS, ArraySpec, CleaningStep, EtlResult

FAULT_ORDER = ["soiling", "shading", "string_outage", "derating", "inverter_fault"]
CLASS_ORDER = ["none", *FAULT_ORDER]


def cleaning_table(steps: Iterable[CleaningStep | dict]) -> pd.DataFrame:
    """The cleaning steps as a table (rows before and after, values affected)."""
    rows = [step if isinstance(step, dict) else step.__dict__ for step in steps]
    return pd.DataFrame(rows, columns=["step", "rows_before", "rows_after", "affected", "note"])


def class_table(dataset: pd.DataFrame) -> pd.DataFrame:
    """Rows and share per target class, in a fixed class order."""
    counts = dataset["target"].value_counts().reindex(CLASS_ORDER, fill_value=0)
    return pd.DataFrame({"rows": counts, "share": counts / counts.sum()}).rename_axis("target")


def feature_correlations(dataset: pd.DataFrame, method: str = "spearman") -> pd.DataFrame:
    """Rank correlation of the features (robust to skew and outliers)."""
    return dataset[FEATURES].corr(method=method)


def feature_summary(dataset: pd.DataFrame, features: list[str]) -> pd.DataFrame:
    """Median of selected features per target class."""
    return dataset.groupby("target")[features].median().reindex(CLASS_ORDER)


def fault_signatures(
    etl: EtlResult,
    arrays: dict[int, ArraySpec],
    config: DatasetConfig,
    *,
    days_before: int = 21,
    days_after: int = 60,
) -> pd.DataFrame:
    """Daily ``r`` around the start of every injected fault (``rel_day`` 0 = start day).

    Days that belong to another fault are left out, so each curve shows one fault only.
    Columns: ``type``, ``fault_no``, ``rel_day``, ``r_day``.
    """
    rows = []
    number = 0
    for series in iter_series(etl, arrays, config):
        ratio = daily_ratio(series.hours, series.spec.kwp * 1000)
        kind = daily_loss(series.hours)["kind"]
        for fault in series.faults:
            start = (
                (pd.Timestamp(fault.start) + pd.Timedelta(hours=UTC_OFFSET_HOURS))
                .tz_localize(None)
                .normalize()
            )
            window = ratio.loc[
                start - pd.Timedelta(days=days_before) : start + pd.Timedelta(days=days_after)
            ]
            own = kind.reindex(window.index).isin(["", fault.type])
            window = window[own].dropna()
            rows.append(
                pd.DataFrame(
                    {
                        "type": fault.type,
                        "fault_no": number,
                        "rel_day": (window.index - start).days,
                        "r_day": window.to_numpy(),
                    }
                )
            )
            number += 1
    return pd.concat(rows, ignore_index=True)


def signature_summary(signatures: pd.DataFrame) -> pd.DataFrame:
    """Median and quartiles of ``r`` per fault type and day relative to the fault start."""
    grouped = signatures.groupby(["type", "rel_day"])["r_day"]
    return pd.DataFrame(
        {
            "median": grouped.median(),
            "q25": grouped.quantile(0.25),
            "q75": grouped.quantile(0.75),
            "faults": grouped.size(),
        }
    ).reset_index()
