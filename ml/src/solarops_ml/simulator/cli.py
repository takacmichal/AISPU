"""CLI: ``python -m solarops_ml.simulator --location alice_springs --start ... --end ...``.

``--lat``/``--lon`` replace ``--location`` for a plant that is not in the locations file, and
``--weather`` takes a dataset of ``python -m solarops_ml.weather fetch`` (hours labelled by
their end) instead of the synthetic clouds. Faults (ADR #187) are given one by one with
``--fault`` or drawn with ``--sample-faults``; ``--fault-events-out`` writes them as the
``fault_labels`` table.
"""

from __future__ import annotations

import argparse
import json
import sys
import uuid
from datetime import UTC, datetime
from pathlib import Path

from solarops_ml.prediction.features import from_open_meteo
from solarops_ml.simulator.faults import (
    FAULT_TYPES,
    FaultSpec,
    daily_rain,
    fault_events,
    sample_faults,
)
from solarops_ml.simulator.generator import SimulatorConfig, simulate
from solarops_ml.simulator.telemetry import to_payloads
from solarops_ml.weather.locations import load_locations
from solarops_ml.weather.store import read_dataset


def _utc(value: str) -> datetime:
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=UTC)


# Optional KEY=VALUE parts of --fault and the FaultSpec field they set.
_FAULT_OPTIONS = {
    "string": "string_index",
    "rate": "rate_per_day",
    "center": "window_center_h",
    "hours": "window_hours",
}


def _fault(value: str) -> FaultSpec:
    try:
        kind, start, end, severity, *extra = value.split(",")
        options: dict[str, float | int] = {}
        for item in extra:
            key, _, raw = item.partition("=")
            if key not in _FAULT_OPTIONS:
                raise ValueError(f"unknown option {key!r}, expected one of {list(_FAULT_OPTIONS)}")
            # string= is 1-based like the strings in the telemetry.
            options[_FAULT_OPTIONS[key]] = int(raw) - 1 if key == "string" else float(raw)
        return FaultSpec(kind, _utc(start), _utc(end), float(severity), **options)  # type: ignore[arg-type]
    except ValueError as exc:
        raise argparse.ArgumentTypeError(
            "expected TYPE,START,END,SEVERITY[,string=N][,rate=R][,center=H][,hours=H] "
            f"(e.g. power_drop,2024-06-20T08:00,2024-06-20T12:00,0.5): {exc}"
        ) from exc


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="solarops_ml.simulator", description=__doc__)
    p.add_argument("--location", default="alice_springs", help="name from config/locations.toml")
    p.add_argument("--lat", type=float, help="latitude instead of --location (requires --lon)")
    p.add_argument("--lon", type=float, help="longitude instead of --location")
    p.add_argument("--tilt", type=float, help="panel tilt in degrees (default from the location)")
    p.add_argument(
        "--azimuth", type=float, help="panel azimuth, 0 = south, -90 = east (default: equator)"
    )
    p.add_argument("--start", type=_utc, required=True, help="UTC, ISO 8601 (inclusive)")
    p.add_argument("--end", type=_utc, required=True, help="UTC, ISO 8601 (exclusive)")
    p.add_argument("--seed", type=int, default=0)
    p.add_argument("--device-id", help="UUID; default derived from location and seed")
    p.add_argument(
        "--installation-id", help="UUID of the installation; default derived from device"
    )
    p.add_argument("--capacity-kwp", type=float, default=10.0)
    p.add_argument("--dc-ac-ratio", type=float, default=1.2, help="DC kWp / inverter AC kW")
    p.add_argument("--cloudiness", type=float, default=0.3, help="mean cloud cover 0..1")
    p.add_argument("--strings", type=int, default=2, help="number of strings (1..24)")
    p.add_argument(
        "--weather",
        type=Path,
        help="hourly weather (.csv/.parquet from solarops_ml.weather fetch) instead of clouds",
    )
    p.add_argument("--utc-offset", type=float, help="local UTC offset in hours for dayWh reset")
    p.add_argument(
        "--fault",
        type=_fault,
        action="append",
        default=[],
        metavar="SPEC",
        help=(
            f"TYPE,START,END,SEVERITY[,string=N][,rate=R][,center=H][,hours=H]; TYPE is one of "
            f"{', '.join(FAULT_TYPES)}; string is 1-based, center/hours are local hours (shading)"
        ),
    )
    p.add_argument(
        "--sample-faults",
        type=float,
        metavar="EVENTS_PER_YEAR",
        help=(
            "draw faults of ADR #187 with --seed (rain from --weather ends soiling); "
            "they may overlap --fault ones"
        ),
    )
    p.add_argument(
        "--fault-events-out", type=Path, help="write the faults as fault_labels CSV (ADR #187)"
    )
    p.add_argument(
        "--out", type=Path, help="write payloads (JSON array of batches); default stdout"
    )
    p.add_argument("--labels-out", type=Path, help="write fault labels as CSV (not part of ingest)")
    return p


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if (args.lat is None) != (args.lon is None):
        print("--lat and --lon go together", file=sys.stderr)
        return 2
    if args.lat is not None:
        name, latitude, longitude = "custom", args.lat, args.lon
        tilt, azimuth = None, None
    else:
        locations = load_locations()
        if args.location not in locations:
            known = ", ".join(locations)
            print(f"unknown location {args.location!r}; known: {known}", file=sys.stderr)
            return 2
        loc = locations[args.location]
        name, latitude, longitude, tilt, azimuth = (
            args.location,
            loc.latitude,
            loc.longitude,
            loc.tilt,
            loc.azimuth,
        )
    tilt = args.tilt if args.tilt is not None else tilt
    azimuth = args.azimuth if args.azimuth is not None else azimuth
    device_id = args.device_id or str(
        uuid.uuid5(uuid.NAMESPACE_URL, f"solarops-sim/{name}/{args.seed}")
    )
    offset = args.utc_offset if args.utc_offset is not None else round(longitude / 15 * 2) / 2
    try:
        config = SimulatorConfig(
            device_id=device_id,
            latitude=latitude,
            longitude=longitude,
            tilt=tilt if tilt is not None else 20.0,
            azimuth=azimuth if azimuth is not None else (180.0 if latitude < 0 else 0.0),
            capacity_kwp=args.capacity_kwp,
            dc_ac_ratio=args.dc_ac_ratio,
            cloudiness=args.cloudiness,
            utc_offset_hours=offset,
            seed=args.seed,
            string_count=args.strings,
        )
        weather = from_open_meteo(read_dataset(args.weather)) if args.weather else None
        faults = list(args.fault)
        if args.sample_faults is not None:
            rain = None
            if weather is not None and "precipitation_mm" in weather.columns:
                rain = daily_rain(weather, utc_offset_hours=offset)
            faults += sample_faults(
                args.start, args.end, seed=args.seed, string_count=args.strings,
                events_per_year=args.sample_faults, utc_offset_hours=offset, daily_rain_mm=rain,
            )  # fmt: skip
        result = simulate(config, args.start, args.end, faults, weather=weather)
        payloads = to_payloads(result, installation_id=args.installation_id)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    text = json.dumps(payloads, indent=2)
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(text + "\n", encoding="utf-8")
    else:
        print(text)
    if args.labels_out:
        args.labels_out.parent.mkdir(parents=True, exist_ok=True)
        result.labels.to_csv(args.labels_out)
    if args.fault_events_out:
        args.fault_events_out.parent.mkdir(parents=True, exist_ok=True)
        fault_events(faults, device_id).to_csv(args.fault_events_out, index=False)
    return 0
