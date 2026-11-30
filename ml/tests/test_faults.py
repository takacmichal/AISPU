"""Fault injection of ADR #187 (issue #464): five fault types, labels and seeded sampling."""

from __future__ import annotations

from collections import Counter
from datetime import UTC, datetime, timedelta
from pathlib import Path

import numpy as np
import pandas as pd
import pytest

from solarops_ml.simulator import FaultSpec, SimulatorConfig, simulate
from solarops_ml.simulator.cli import main as cli_main
from solarops_ml.simulator.faults import (
    FAULT_MIX,
    daily_rain,
    fault_events,
    inject_faults,
    sample_faults,
)
from solarops_ml.simulator.solar import clear_sky, solar_position

DEVICE = "7f3c2d9e-1b4a-4c55-9a1e-2d6f0b8e1a10"


def dt(y: int, m: int, d: int, h: int = 0, mi: int = 0) -> datetime:
    return datetime(y, m, d, h, mi, tzinfo=UTC)


def alice(seed: int = 1, **kw) -> SimulatorConfig:
    return SimulatorConfig(
        device_id=DEVICE, latitude=-23.76, longitude=133.87, tilt=20, azimuth=180,
        utc_offset_hours=9.5, cloudiness=0.0, seed=seed, **kw,
    )  # fmt: skip


def daily_energy(readings: pd.DataFrame, offset_h: float = 9.5) -> pd.Series:
    local = readings.index + timedelta(hours=offset_h)
    return readings["ac_power_w"].groupby(local.normalize()).sum() * 300 / 3600


def pair(config: SimulatorConfig, start: datetime, end: datetime, fault: FaultSpec):
    return simulate(config, start, end), simulate(config, start, end, faults=[fault])


# --- the five types of ADR #187 in the simulator


def test_soiling_loss_grows_by_rate_up_to_cap_and_resets_at_the_end() -> None:
    start, end = dt(2024, 6, 1), dt(2024, 7, 21)
    fault = FaultSpec("soiling", dt(2024, 6, 1), dt(2024, 7, 11), severity=0.06, rate_per_day=0.003)
    base, faulty = pair(alice(), start, end, fault)
    ratio = daily_energy(faulty.readings) / daily_energy(base.readings)
    # Local days (UTC+9:30): day k of the episode loses about 0.3 % * k, capped at 6 % (day 20).
    assert ratio.iloc[5] == pytest.approx(1 - 0.003 * 5.1, abs=0.002)
    assert ratio.iloc[10] < ratio.iloc[5]
    assert ratio.iloc[25:39].between(0.935, 0.945).all()
    # Cleaning or rain ends the episode: back to the fault-free output.
    assert (ratio.iloc[41:] == 1).all()
    assert (faulty.labels.loc[: dt(2024, 7, 10), "fault_type"] == "soiling").all()
    assert not faulty.labels.loc[dt(2024, 7, 11) :, "fault_active"].any()


def test_shading_hits_one_string_only_inside_the_daily_window() -> None:
    config = alice(string_count=4)
    # Local 15:00 +- 1.5 h = 04:00 to 07:00 UTC.
    fault = FaultSpec(
        "shading", dt(2024, 6, 1), dt(2024, 6, 3), severity=0.6,
        string_index=2, window_center_h=15.0, window_hours=3.0,
    )  # fmt: skip
    base, faulty = pair(config, dt(2024, 6, 1), dt(2024, 6, 3), fault)
    b, f = base.readings, faulty.readings
    hour = b.index.hour + b.index.minute / 60
    shaded = (hour >= 4.0) & (hour < 7.0) & (b["ac_power_w"] > 0).to_numpy()
    # One string of four loses 60 %, the plant 15 %.
    assert (f.loc[shaded, "ac_power_w"] / b.loc[shaded, "ac_power_w"]).between(0.84, 0.86).all()
    assert b.loc[~shaded, "ac_power_w"].equals(f.loc[~shaded, "ac_power_w"])
    loss = 1 - f.loc[shaded, "string_3_current_a"].sum() / b.loc[shaded, "string_3_current_a"].sum()
    assert loss == pytest.approx(0.6, abs=0.02)
    assert f.loc[shaded, "string_1_current_a"].equals(b.loc[shaded, "string_1_current_a"])
    # The cause is active for the whole episode, not only while the shadow is there.
    assert faulty.labels["fault_active"].all()
    assert (faulty.labels["fault_type"] == "shading").all()


def test_string_outage_zeroes_one_string_and_one_nth_of_power() -> None:
    config = alice(string_count=4)
    w0, w1 = dt(2024, 6, 1, 0), dt(2024, 6, 1, 6)
    base, faulty = pair(
        config,
        dt(2024, 6, 1),
        dt(2024, 6, 2),
        FaultSpec("string_outage", w0, w1, 1, string_index=0),
    )
    b, f = base.readings, faulty.readings
    inside = (b.index >= w0) & (b.index < w1) & (b["ac_power_w"] > 0).to_numpy()
    assert (f.loc[inside, "string_1_current_a"] == 0).all()
    assert (f.loc[inside, "string_2_current_a"] > 0).all()
    assert f.loc[inside, "ac_power_w"].sum() == pytest.approx(
        0.75 * b.loc[inside, "ac_power_w"].sum(), rel=0.01
    )
    assert (f.loc[inside, "status"] != "FAULT").all()


def hot_clear_weather(start: datetime, hours: int, plant: SimulatorConfig) -> pd.DataFrame:
    """Clear sky and 40 C air (an Alice Springs summer day), hour-start labels."""
    index = pd.date_range(start, periods=hours, freq="h", tz="UTC", name="hour_start_utc")
    middle = index + pd.Timedelta(minutes=30)
    zen = solar_position(middle, plant.latitude, plant.longitude)["zenith_deg"].to_numpy()
    ghi, dni, dhi = clear_sky(zen, np.asarray(middle.dayofyear))
    return pd.DataFrame(
        {"ghi_wm2": ghi, "dni_wm2": dni, "dhi_wm2": dhi, "temp_air_c": 40.0}, index=index
    )


def test_derating_caps_ac_power_only_when_modules_are_hot() -> None:
    # Noon at 40 C air: the module is well above 65 C; mornings and evenings stay below.
    config = alice(capacity_kwp=10, dc_ac_ratio=1.0)
    rated_ac = 10_000
    start, end = dt(2024, 1, 10), dt(2024, 1, 11)
    weather = hot_clear_weather(start, 24, config)
    fault = FaultSpec("derating", start, end, severity=0.3)
    base = simulate(config, start, end, weather=weather)
    faulty = simulate(config, start, end, faults=[fault], weather=weather)
    b, f = base.readings, faulty.readings
    capped = f["status"] == "THROTTLED"
    assert capped.any()
    assert (f.loc[capped, "ac_power_w"] <= 0.7 * rated_ac + 0.1).all()
    assert (f.loc[capped, "ac_power_w"] < b.loc[capped, "ac_power_w"]).all()
    assert (f.loc[capped, "dc_power_w"] >= f.loc[capped, "ac_power_w"]).all()
    # Below the cap (morning, evening) the plant is unaffected.
    low = b["ac_power_w"] < 0.5 * rated_ac
    assert b.loc[low, "ac_power_w"].equals(f.loc[low, "ac_power_w"])


def test_derating_has_no_effect_on_a_cold_day() -> None:
    config = SimulatorConfig(
        device_id=DEVICE, latitude=48.72, longitude=21.26, tilt=35, azimuth=0,
        utc_offset_hours=1, cloudiness=0.0, seed=1,
    )  # fmt: skip
    start, end = dt(2024, 1, 10), dt(2024, 1, 11)
    base, faulty = pair(config, start, end, FaultSpec("derating", start, end, severity=0.4))
    assert base.readings["ac_power_w"].equals(faulty.readings["ac_power_w"])
    assert faulty.labels["fault_active"].all()  # the cause exists, it just does not show


def test_fault_parameters_are_validated() -> None:
    with pytest.raises(ValueError):
        FaultSpec("soiling", dt(2024, 6, 1), dt(2024, 6, 2), 0.2, rate_per_day=0)
    with pytest.raises(ValueError):
        FaultSpec("shading", dt(2024, 6, 1), dt(2024, 6, 2), 0.5, window_hours=0)
    with pytest.raises(ValueError):
        FaultSpec("string_outage", dt(2024, 6, 1), dt(2024, 6, 2), 1, string_index=-1)
    with pytest.raises(ValueError, match="string"):
        simulate(
            alice(string_count=2), dt(2024, 6, 1), dt(2024, 6, 2),
            faults=[FaultSpec("string_outage", dt(2024, 6, 1), dt(2024, 6, 2), 1, string_index=2)],
        )  # fmt: skip


# --- labels outside the ingest contract


def test_fault_events_table_has_one_row_per_fault_with_stable_ids() -> None:
    faults = [
        FaultSpec("soiling", dt(2024, 6, 1), dt(2024, 7, 1), 0.25),
        FaultSpec("inverter_fault", dt(2024, 7, 5), dt(2024, 7, 5, 6), 1),
    ]
    events = fault_events(faults, DEVICE)
    assert list(events.columns) == [
        "fault_id",
        "device_id",
        "type",
        "start",
        "end",
        "severity",
        "source",
    ]
    assert events["type"].tolist() == ["soiling", "inverter_fault"]
    assert (events["source"] == "synthetic").all()
    assert events["fault_id"].is_unique
    assert events["fault_id"].tolist() == fault_events(faults, DEVICE)["fault_id"].tolist()


# --- real (e.g. DKASC) production series


def test_inject_faults_transforms_a_measured_hourly_series() -> None:
    index = pd.date_range(dt(2024, 6, 1), periods=24 * 10, freq="h", tz="UTC")
    hour = np.asarray(index.hour)
    power = pd.Series(np.where((hour >= 0) & (hour < 9), 4000.0, 0.0), index=index)
    power.iloc[30] = np.nan  # a gap in the measurement stays a gap
    cell = pd.Series(70.0, index=index)
    faults = [
        FaultSpec("string_outage", dt(2024, 6, 2), dt(2024, 6, 4), 1, string_index=1),
        FaultSpec("inverter_fault", dt(2024, 6, 5), dt(2024, 6, 5, 6), 1),
        FaultSpec("derating", dt(2024, 6, 7), dt(2024, 6, 8), 0.4),
    ]
    out = inject_faults(
        power, faults, rated_ac_w=5000, string_count=2, utc_offset_hours=9.5, cell_temp_c=cell
    )
    assert list(out.columns) == ["power_w", "expected_power_w", "fault_active", "fault_type"]
    assert out["expected_power_w"].equals(power)
    assert np.isnan(out["power_w"].iloc[30])
    assert out.loc[dt(2024, 6, 2, 3), "power_w"] == pytest.approx(2000)
    assert out.loc[dt(2024, 6, 5, 3), "power_w"] == 0
    assert out.loc[dt(2024, 6, 7, 3), "power_w"] == pytest.approx(3000)  # 60 % of 5 kW
    assert out.loc[dt(2024, 6, 9, 3), "power_w"] == 4000
    assert out["fault_type"].value_counts()["string_outage"] == 48
    with pytest.raises(ValueError, match="cell_temp_c"):
        inject_faults(power, faults, rated_ac_w=5000, string_count=2, utc_offset_hours=9.5)


# --- seeded sampling (Poisson process, type mix, rain reset)


def test_sampled_faults_are_reproducible_non_overlapping_and_within_adr_ranges() -> None:
    kw = dict(seed=7, string_count=4, events_per_year=6.0)
    a = sample_faults(dt(2023, 1, 1), dt(2025, 1, 1), **kw)
    assert a == sample_faults(dt(2023, 1, 1), dt(2025, 1, 1), **kw)
    assert a != sample_faults(dt(2023, 1, 1), dt(2025, 1, 1), **{**kw, "seed": 8})
    assert len(a) >= 5
    for prev, nxt in zip(a, a[1:], strict=False):
        assert prev.end <= nxt.start
    days = {
        "soiling": (20, 90), "shading": (14, 60), "string_outage": (1, 14),
        "derating": (3, 21), "inverter_fault": (1 / 24, 2),
    }  # fmt: skip
    for f in a:
        lo, hi = days[f.type]
        length = (f.end - f.start) / timedelta(days=1)
        assert f.end == dt(2025, 1, 1) or lo <= length <= hi, (f.type, length)
        assert 0 <= f.string_index < 4


def test_type_mix_follows_adr_187() -> None:
    counts: Counter[str] = Counter()
    for seed in range(60):
        counts.update(
            f.type
            for f in sample_faults(
                dt(2023, 1, 1), dt(2025, 1, 1), seed=seed, string_count=4, events_per_year=4.0
            )
        )
    total = sum(counts.values())
    assert total > 300
    for kind, share in FAULT_MIX.items():
        assert counts[kind] / total == pytest.approx(share, abs=0.06), kind


def test_rain_ends_soiling_and_short_episodes_are_dropped() -> None:
    days = pd.date_range("2024-01-01", "2024-12-31", freq="D")
    rain = pd.Series(0.0, index=days)
    rain[days.day % 10 == 0] = 12.0  # rain every ~10 days: no soiling can reach 20 days
    faults = [
        f for seed in range(40)
        for f in sample_faults(dt(2024, 1, 1), dt(2025, 1, 1), seed=seed, string_count=2,
                               events_per_year=6.0, daily_rain_mm=rain)
    ]  # fmt: skip
    assert faults
    assert not [f for f in faults if f.type == "soiling"]
    dry = pd.Series(0.0, index=days)
    dry["2024-06-25"] = 6.0
    soiling = [
        f for seed in range(40)
        for f in sample_faults(dt(2024, 5, 1), dt(2024, 6, 30), seed=seed, string_count=2,
                               events_per_year=12.0, daily_rain_mm=dry)
        if f.type == "soiling"
    ]  # fmt: skip
    assert soiling
    assert all(f.end <= dt(2024, 6, 25) for f in soiling if f.start < dt(2024, 6, 25))


def test_daily_rain_sums_hourly_precipitation_per_local_day() -> None:
    index = pd.date_range(dt(2024, 6, 1), periods=48, freq="h", tz="UTC", name="hour_start_utc")
    weather = pd.DataFrame({"precipitation_mm": 1.0}, index=index)
    rain = daily_rain(weather, utc_offset_hours=2)
    # Local days: June 1 from 02:00 local (22 h), June 2 (24 h), June 3 until 02:00 (2 h).
    assert rain.tolist() == [22.0, 24.0, 2.0]


def test_simulator_with_sampled_faults_keeps_labels_consistent() -> None:
    config = alice(string_count=3)
    faults = sample_faults(
        dt(2024, 1, 1), dt(2024, 4, 1), seed=3, string_count=3, events_per_year=12.0
    )
    result = simulate(config, dt(2024, 1, 1), dt(2024, 4, 1), faults=faults)
    assert result.labels["fault_active"].any()
    assert set(result.labels.loc[result.labels["fault_active"], "fault_type"]) <= set(FAULT_MIX)


def test_cli_writes_fault_events_for_new_fault_types(tmp_path: Path) -> None:
    events_out = tmp_path / "events.csv"
    code = cli_main([
        "--location", "alice_springs", "--start", "2024-06-01T00:00Z", "--end", "2024-06-03T00:00Z",
        "--device-id", DEVICE, "--strings", "3", "--out", str(tmp_path / "b.json"),
        "--fault", "string_outage,2024-06-01T00:00,2024-06-02T00:00,1,string=2",
        "--fault", "shading,2024-06-02T00:00,2024-06-03T00:00,0.4,center=10,hours=2",
        "--fault-events-out", str(events_out),
    ])  # fmt: skip
    assert code == 0
    events = pd.read_csv(events_out)
    assert events["type"].tolist() == ["string_outage", "shading"]
    with pytest.raises(SystemExit):
        cli_main([
            "--location", "alice_springs",
            "--start", "2024-06-01T00:00Z", "--end", "2024-06-03T00:00Z",
            "--fault", "soiling,2024-06-01T00:00,2024-06-02T00:00,0.2,bogus=1",
        ])  # fmt: skip
