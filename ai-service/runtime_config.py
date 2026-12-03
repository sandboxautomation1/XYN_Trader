"""Runtime configuration that must be applied before importing ML libraries."""

import os


def configure_joblib_cpu_limit() -> None:
    """Avoid joblib's deprecated WMIC probe on Windows while keeping parallelism."""
    if os.name != "nt" or "LOKY_MAX_CPU_COUNT" in os.environ:
        return

    logical_cores = os.cpu_count() or 1
    # A limit below the logical core count tells loky not to query physical
    # cores through WMIC, which is absent on current Windows installations.
    os.environ["LOKY_MAX_CPU_COUNT"] = str(max(1, logical_cores - 1))
