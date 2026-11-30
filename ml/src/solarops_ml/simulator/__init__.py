"""PV inverter telemetry simulator and fault injection (issues #94, #464; ADR #185/#187)."""

from solarops_ml.simulator.faults import (
    FAULT_MIX,
    FAULT_TYPES,
    FaultSpec,
    fault_events,
    inject_faults,
    sample_faults,
)
from solarops_ml.simulator.generator import (
    INTERVAL_S,
    SimulationResult,
    SimulatorConfig,
    simulate,
)
from solarops_ml.simulator.telemetry import (
    MAX_READINGS_PER_BATCH,
    SCHEMA_VERSION,
    to_payloads,
)

__all__ = [
    "FAULT_MIX",
    "FAULT_TYPES",
    "INTERVAL_S",
    "MAX_READINGS_PER_BATCH",
    "SCHEMA_VERSION",
    "FaultSpec",
    "SimulationResult",
    "SimulatorConfig",
    "fault_events",
    "inject_faults",
    "sample_faults",
    "simulate",
    "to_payloads",
]
