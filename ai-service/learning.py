"""Persistent MT5 candle intake and supervised retraining for reviewed candidates."""

from __future__ import annotations

import hashlib
import json
import math
import os
import sqlite3
import threading
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import pandas as pd

from generate_candidates import generate_candidates
from prepare_dataset import prepare_dataset
from storage_paths import learning_database_path

ROOT = Path(__file__).resolve().parent
DATABASE_PATH = learning_database_path(ROOT)
CANDIDATE_DIRECTORY = Path(
    os.environ.get("XYN_LEARNING_MODEL_DIR", str(ROOT / "models" / "candidates"))
)
MAXIMUM_CANDLES = max(1000, int(os.environ.get("XYN_LEARNING_MAX_CANDLES", "30000")))
MAXIMUM_OUTCOME_CANDLES = max(
    1000, int(os.environ.get("XYN_LEARNING_MAX_OUTCOME_CANDLES", "100000"))
)
HORIZONS = ("1h", "24h", "48h")
MINIMUM_LABELS = 1000
MINIMUM_THRESHOLD_SIGNALS = 60
MINIMUM_THRESHOLD_SIGNALS_PER_PERIOD = 10
MINIMUM_THRESHOLD_PERIODS = 3
MINIMUM_PROFITABLE_PERIOD_FRACTION = 2 / 3
_cycle_lock = threading.Lock()


def _utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def _connect() -> sqlite3.Connection:
    DATABASE_PATH.parent.mkdir(parents=True, exist_ok=True)
    connection = sqlite3.connect(DATABASE_PATH, timeout=30)
    connection.row_factory = sqlite3.Row
    connection.execute("PRAGMA journal_mode=WAL")
    connection.execute(
        """
        CREATE TABLE IF NOT EXISTS candles (
            symbol TEXT NOT NULL,
            timestamp_utc TEXT NOT NULL,
            open REAL NOT NULL,
            high REAL NOT NULL,
            low REAL NOT NULL,
            close REAL NOT NULL,
            PRIMARY KEY (symbol, timestamp_utc)
        )
        """
    )
    connection.execute(
        """
        CREATE TABLE IF NOT EXISTS outcome_candles (
            symbol TEXT NOT NULL,
            timestamp_utc TEXT NOT NULL,
            open REAL NOT NULL,
            high REAL NOT NULL,
            low REAL NOT NULL,
            close REAL NOT NULL,
            PRIMARY KEY (symbol, timestamp_utc)
        )
        """
    )
    connection.execute(
        "CREATE TABLE IF NOT EXISTS learning_state (key TEXT PRIMARY KEY, value TEXT NOT NULL)"
    )
    connection.commit()
    return connection


def load_outcome_candles(start_utc: pd.Timestamp, end_utc: pd.Timestamp) -> pd.DataFrame:
    """Read stored, closed M5 outcome candles without creating or changing the database."""
    columns = ["timestamp_utc", "open", "high", "low", "close", "bar_close_utc"]
    start = pd.Timestamp(start_utc)
    end = pd.Timestamp(end_utc)
    if start.tzinfo is None or end.tzinfo is None or end <= start or not DATABASE_PATH.exists():
        return pd.DataFrame(columns=columns)

    try:
        database_uri = f"{DATABASE_PATH.resolve().as_uri()}?mode=ro"
        with closing(sqlite3.connect(database_uri, uri=True, timeout=5)) as connection:
            table = connection.execute(
                "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'outcome_candles'"
            ).fetchone()
            if table is None:
                return pd.DataFrame(columns=columns)
            frame = pd.read_sql_query(
                "SELECT timestamp_utc, open, high, low, close FROM outcome_candles "
                "WHERE symbol = 'XAUUSD' AND timestamp_utc >= ? AND timestamp_utc < ? "
                "ORDER BY timestamp_utc",
                connection,
                params=(start.tz_convert("UTC").isoformat(), end.tz_convert("UTC").isoformat()),
            )
    except (OSError, sqlite3.Error, pd.errors.DatabaseError):
        return pd.DataFrame(columns=columns)

    if frame.empty:
        return pd.DataFrame(columns=columns)
    frame["timestamp_utc"] = pd.to_datetime(frame["timestamp_utc"], utc=True)
    frame["bar_close_utc"] = frame["timestamp_utc"] + pd.Timedelta(minutes=5)
    return frame.loc[frame["bar_close_utc"] <= end.tz_convert("UTC")].reset_index(drop=True)


def _load_state(connection: sqlite3.Connection) -> dict[str, Any]:
    row = connection.execute(
        "SELECT value FROM learning_state WHERE key = 'status'"
    ).fetchone()
    if row is None:
        return {
            "status": "waiting_for_data",
            "symbol": "XAUUSD",
            "candle_interval": "1h",
            "last_ingest_utc": None,
            "last_cycle_utc": None,
            "last_error": None,
            "historical_backfill_days": {},
            "active_models": [],
            "approval_required": True,
            "horizons": {horizon: _empty_horizon() for horizon in HORIZONS},
        }
    try:
        state = json.loads(row["value"])
    except (TypeError, json.JSONDecodeError):
        state = {}
    state.setdefault("horizons", {})
    state.setdefault("historical_backfill_days", {})
    for horizon in HORIZONS:
        state["horizons"][horizon] = {
            **_empty_horizon(),
            **state["horizons"].get(horizon, {}),
        }
    return state


def _empty_horizon() -> dict[str, Any]:
    return {
        "training_state": "waiting_for_data",
        "candidate_rows": 0,
        "matured_labels": 0,
        "positive_labels": 0,
        "minimum_labels": MINIMUM_LABELS,
        "dataset_sha256": None,
        "candidate_artifact": None,
        "model_version": None,
        "holdout_auc": None,
        "calibration_method": "none",
        "is_calibrated": False,
        "calibration_rows": 0,
        "raw_holdout_brier_score": None,
        "holdout_brier_score": None,
        "raw_holdout_expected_calibration_error": None,
        "holdout_expected_calibration_error": None,
        "baseline_brier_score": None,
        "beats_prevalence_baseline_brier": None,
        "expected_value_method": None,
        "expected_value_holdout_rmse_r": None,
        "holdout_return_baseline_rmse_r": None,
        "holdout_return_rmse_r": None,
        "holdout_formula_ev_rmse_r": None,
        "expected_value_holdout_r2": None,
        "activation_eligible": False,
        "activation_reason": "Кандидатът още не е оценен.",
        "active_model_version": None,
        "message": "Изчакват се реални MT5 данни.",
    }


def _save_state(connection: sqlite3.Connection, state: dict[str, Any]) -> None:
    connection.execute(
        "INSERT INTO learning_state(key, value) VALUES('status', ?) "
        "ON CONFLICT(key) DO UPDATE SET value = excluded.value",
        (json.dumps(state, ensure_ascii=False),),
    )
    connection.commit()


def ingest_candles(
    candles: list[dict[str, Any]],
    interval: str = "1h",
    completed_backfill_days: int | None = None,
) -> dict[str, Any]:
    """Upsert completed H1 feature bars or M5 outcome bars."""
    if interval not in {"1h", "5min"}:
        raise ValueError("Learning intake supports only 1h and 5min candles.")
    if completed_backfill_days is not None and not 30 <= completed_backfill_days <= 3650:
        raise ValueError("Completed historical backfill coverage must be between 30 and 3650 days.")
    table = "candles" if interval == "1h" else "outcome_candles"
    retention = MAXIMUM_CANDLES if interval == "1h" else MAXIMUM_OUTCOME_CANDLES
    duration = pd.Timedelta(hours=1) if interval == "1h" else pd.Timedelta(minutes=5)
    now = pd.Timestamp.now(tz="UTC")
    rows: list[tuple[str, str, float, float, float, float]] = []
    skipped_open = 0
    for candle in candles:
        timestamp = pd.Timestamp(candle["timestamp_utc"])
        if timestamp.tzinfo is None:
            raise ValueError("Candle timestamp must include a timezone.")
        timestamp = timestamp.tz_convert("UTC")
        if timestamp + duration > now:
            skipped_open += 1
            continue
        rows.append(
            (
                "XAUUSD",
                timestamp.isoformat(),
                float(candle["open"]),
                float(candle["high"]),
                float(candle["low"]),
                float(candle["close"]),
            )
        )

    connection = _connect()
    try:
        before = connection.total_changes
        connection.executemany(
            f"""
            INSERT INTO {table}(symbol, timestamp_utc, open, high, low, close)
            VALUES(?, ?, ?, ?, ?, ?)
            ON CONFLICT(symbol, timestamp_utc) DO UPDATE SET
                open=excluded.open, high=excluded.high, low=excluded.low, close=excluded.close
            WHERE {table}.open != excluded.open OR {table}.high != excluded.high
               OR {table}.low != excluded.low OR {table}.close != excluded.close
            """,
            rows,
        )
        changed = connection.total_changes - before
        connection.execute(
            f"DELETE FROM {table} WHERE symbol = 'XAUUSD' AND timestamp_utc < "
            f"(SELECT timestamp_utc FROM {table} WHERE symbol = 'XAUUSD' "
            "ORDER BY timestamp_utc DESC LIMIT 1 OFFSET ?)",
            (retention - 1,),
        )
        state = _load_state(connection)
        state["last_ingest_utc"] = _utc_now()
        state["last_ingested_candles"] = len(rows)
        state["last_changed_candles"] = changed
        state["last_skipped_open_candles"] = skipped_open
        if completed_backfill_days is not None:
            covered_days = state["historical_backfill_days"].get(interval, 0)
            state["historical_backfill_days"][interval] = max(covered_days, completed_backfill_days)
        state["status"] = "collecting" if changed else state.get("status", "collecting")
        _save_state(connection, state)
        total = connection.execute(
            f"SELECT COUNT(*) AS count FROM {table} WHERE symbol = 'XAUUSD'"
        ).fetchone()["count"]
        outcome_total = connection.execute(
            "SELECT COUNT(*) AS count FROM outcome_candles WHERE symbol = 'XAUUSD'"
        ).fetchone()["count"]
        return {
            "accepted_candles": len(rows),
            "changed_candles": changed,
            "skipped_open_candles": skipped_open,
            "stored_candles": total,
            "stored_outcome_candles": outcome_total,
            "training_scheduled": changed > 0,
        }
    finally:
        connection.close()


def get_status(cost_assumptions: dict[str, float | None] | None = None) -> dict[str, Any]:
    connection: sqlite3.Connection | None = None
    try:
        connection = _connect()
        state = _load_state(connection)
        state["stored_candles"] = connection.execute(
            "SELECT COUNT(*) AS count FROM candles WHERE symbol = 'XAUUSD'"
        ).fetchone()["count"]
        state["stored_outcome_candles"] = connection.execute(
            "SELECT COUNT(*) AS count FROM outcome_candles WHERE symbol = 'XAUUSD'"
        ).fetchone()["count"]
        state["maximum_stored_candles"] = MAXIMUM_CANDLES
        state["maximum_stored_outcome_candles"] = MAXIMUM_OUTCOME_CANDLES
        state["active_models"] = _active_model_horizons()
        return _attach_candidate_review(state, cost_assumptions)
    finally:
        if connection is not None:
            connection.close()


def _active_model_horizons() -> list[str]:
    model_directory = Path(
        os.environ.get("XYN_MODEL_PATH", os.environ.get("XYN_MODEL_DIR", str(ROOT / "models")))
    )
    if model_directory.is_file():
        return ["custom"]
    return [
        horizon
        for horizon in HORIZONS
        if (model_directory / f"lightgbm_{horizon}.joblib").is_file()
    ]


def _model_directory() -> Path:
    return Path(
        os.environ.get("XYN_MODEL_PATH", os.environ.get("XYN_MODEL_DIR", str(ROOT / "models")))
    ).expanduser().resolve()


def _active_model_versions(model_directory: Path) -> dict[str, str]:
    versions: dict[str, str] = {}
    for horizon in HORIZONS:
        artifact = model_directory / f"lightgbm_{horizon}.joblib"
        if not artifact.is_file():
            continue
        promotion_path = artifact.with_suffix(".promotion.json")
        try:
            promotion = json.loads(promotion_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue
        model_version = promotion.get("model_version")
        if isinstance(model_version, str) and model_version:
            versions[horizon] = model_version
    return versions


def _candidate_reliability_diagram(report: dict[str, Any]) -> dict[str, Any] | None:
    diagram = report.get("reliability_diagram")
    if not isinstance(diagram, dict) or diagram.get("binning") != "equal_width":
        return None
    if diagram.get("bin_count") != 10:
        return None

    validated: dict[str, list[dict[str, Any]]] = {}
    for series_name in ("raw", "calibrated"):
        bins = diagram.get(series_name)
        if not isinstance(bins, list) or len(bins) != 10:
            return None
        series: list[dict[str, Any]] = []
        for expected_index, item in enumerate(bins):
            if not isinstance(item, dict) or item.get("bin_index") != expected_index:
                return None
            try:
                count = int(item["sample_count"])
                lower = float(item["lower_bound"])
                upper = float(item["upper_bound"])
                mean_probability = item.get("mean_predicted_probability")
                positive_rate = item.get("observed_positive_rate")
                mean_probability = None if mean_probability is None else float(mean_probability)
                positive_rate = None if positive_rate is None else float(positive_rate)
            except (KeyError, TypeError, ValueError):
                return None
            values = [lower, upper]
            if mean_probability is not None:
                values.append(mean_probability)
            if positive_rate is not None:
                values.append(positive_rate)
            if count < 0 or not all(math.isfinite(value) and 0 <= value <= 1 for value in values):
                return None
            series.append(
                {
                    "bin_index": expected_index,
                    "lower_bound": lower,
                    "upper_bound": upper,
                    "sample_count": count,
                    "mean_predicted_probability": mean_probability,
                    "observed_positive_rate": positive_rate,
                }
            )
        validated[series_name] = series

    return {"binning": "equal_width", "bin_count": 10, **validated}


def _wilson_lower_bound(successes: int, observations: int) -> float | None:
    if observations <= 0:
        return None
    z = 1.96
    rate = successes / observations
    denominator = 1 + z * z / observations
    center = rate + z * z / (2 * observations)
    margin = z * math.sqrt(rate * (1 - rate) / observations + z * z / (4 * observations * observations))
    return (center - margin) / denominator


def _review_threshold_evaluation(
    evaluation: object,
    cost_assumptions: dict[str, float | None] | None,
    model_version: str | None,
) -> dict[str, Any]:
    base = {
        "status": "not_evaluated",
        "message": "Няма walk-forward оценка на вероятностните прагове за този модел.",
        "model_version": model_version,
        "validation_periods": 0,
        "baseline_precision": None,
        "cost_assumptions": None,
        "thresholds": [],
    }
    if not isinstance(evaluation, dict) or evaluation.get("status") != "ready":
        if isinstance(evaluation, dict) and evaluation.get("status") == "insufficient_data":
            base.update(status="insufficient_data", message="Няма достатъчно отделни хронологични периоди за оценка.")
        return base

    raw_costs = cost_assumptions or {}
    cost_keys = ("spread_price", "commission_r", "slippage_price_per_side")
    costs: dict[str, float] = {}
    for key in cost_keys:
        value = raw_costs.get(key)
        if value is None:
            base.update(
                status="costs_required",
                message="Задай spread, round-trip комисиона в R и slippage на страна, за да се оцени нетната доходност.",
            )
            return base
        try:
            number = float(value)
        except (TypeError, ValueError):
            base.update(status="costs_required", message="Разходните параметри трябва да са валидни числа.")
            return base
        if not math.isfinite(number) or number < 0:
            base.update(status="costs_required", message="Разходните параметри трябва да са крайни и неотрицателни.")
            return base
        costs[key] = number

    candidate_count = max(0, int(evaluation.get("evaluated_candidate_count", 0) or 0))
    period_count = max(0, int(evaluation.get("period_count", 0) or 0))
    baseline_rate = evaluation.get("baseline_precision")
    if period_count < MINIMUM_THRESHOLD_PERIODS or candidate_count < MINIMUM_THRESHOLD_SIGNALS or not isinstance(baseline_rate, (int, float)):
        base.update(
            status="insufficient_data",
            message=(
                f"Нужни са поне {MINIMUM_THRESHOLD_PERIODS} последователни периода и "
                f"{MINIMUM_THRESHOLD_SIGNALS} оценени сигнала."
            ),
            validation_periods=period_count,
            baseline_precision=baseline_rate,
            cost_assumptions=costs,
        )
        return base

    passing: list[dict[str, Any]] = []
    for threshold in evaluation.get("thresholds", []):
        periods = threshold.get("periods", []) if isinstance(threshold, dict) else []
        total_selected = 0
        total_positive = 0
        total_gross_return = 0.0
        total_inverse_risk = 0.0
        selected_periods = 0
        profitable_periods = 0
        for period in periods:
            selected = int(period.get("selected_signals", 0) or 0)
            if selected <= 0:
                continue
            gross_sum = float(period.get("gross_return_sum_r", 0) or 0)
            inverse_risk_sum = float(period.get("inverse_risk_sum", 0) or 0)
            positive = int(period.get("positive_signals", 0) or 0)
            total_selected += selected
            total_positive += positive
            total_gross_return += gross_sum
            total_inverse_risk += inverse_risk_sum
            if selected >= MINIMUM_THRESHOLD_SIGNALS_PER_PERIOD:
                selected_periods += 1
                period_net = (
                    gross_sum
                    - selected * costs["commission_r"]
                    - (costs["spread_price"] + 2 * costs["slippage_price_per_side"]) * inverse_risk_sum
                )
                if period_net > 0:
                    profitable_periods += 1

        if total_selected == 0:
            continue
        net_return = (
            total_gross_return
            - total_selected * costs["commission_r"]
            - (costs["spread_price"] + 2 * costs["slippage_price_per_side"]) * total_inverse_risk
        )
        net_expectancy = net_return / total_selected
        precision = total_positive / total_selected
        precision_lower = _wilson_lower_bound(total_positive, total_selected)
        profitable_period_minimum = math.ceil(selected_periods * MINIMUM_PROFITABLE_PERIOD_FRACTION)
        if (
            total_selected >= MINIMUM_THRESHOLD_SIGNALS
            and selected_periods >= MINIMUM_THRESHOLD_PERIODS
            and precision_lower is not None
            and precision_lower > float(baseline_rate)
            and net_expectancy > 0
            and profitable_periods >= profitable_period_minimum
        ):
            passing.append(
                {
                    "probability_threshold": float(threshold["probability_threshold"]),
                    "selected_signals": total_selected,
                    "coverage_percent": 100 * total_selected / candidate_count,
                    "precision": precision,
                    "precision_lower_95": precision_lower,
                    "net_expectancy_r": net_expectancy,
                    "profitable_periods": profitable_periods,
                    "validation_periods": selected_periods,
                }
            )

    base.update(
        status="validated" if passing else "no_validated_thresholds",
        message=(
            "Показани са само праговете с положителна нетна R, повишена точност и устойчив резултат по периоди."
            if passing
            else "Нито един праг не покрива едновременно изискванията за точност, брой сигнали и нетна доходност."
        ),
        validation_periods=period_count,
        baseline_precision=float(baseline_rate),
        cost_assumptions=costs,
        thresholds=passing,
    )
    return base


def _candidate_reviews(
    state: dict[str, Any], cost_assumptions: dict[str, float | None] | None = None
) -> tuple[list[dict[str, Any]], dict[str, str]]:
    """Rank all persisted candidate reports against the same gate used by promotion."""
    from app import MODEL_SCHEMA_VERSION, POLICY_PATH

    candidate_root = CANDIDATE_DIRECTORY.expanduser().resolve()
    model_directory = _model_directory()
    model_path_is_file = model_directory.is_file()
    active_versions = _active_model_versions(model_directory)
    reviews: list[dict[str, Any]] = []
    reasons: dict[str, str] = {}
    latest_versions = {
        horizon: state.get("horizons", {}).get(horizon, {}).get("model_version")
        for horizon in HORIZONS
    }
    seen_latest_versions: set[str] = set()
    try:
        active_policy = json.loads(POLICY_PATH.read_text(encoding="utf-8"))
        active_policy_version = str(active_policy["policy_version"])
        active_policy_sha256 = hashlib.sha256(POLICY_PATH.read_bytes()).hexdigest()
    except (KeyError, OSError, json.JSONDecodeError):
        return reviews, {horizon: "Активната версия на правилата не може да бъде прочетена." for horizon in HORIZONS}

    for horizon in HORIZONS:
        if model_path_is_file:
            reasons[horizon] = "Активният модел е конфигуриран като единичен файл; промотирането изисква директория."
    if model_path_is_file:
        return reviews, reasons

    if candidate_root.is_dir():
        report_paths = sorted(candidate_root.glob("*.joblib.report.json"))
    else:
        report_paths = []

    for report_path in report_paths:
        if not report_path.resolve().is_relative_to(candidate_root):
            continue
        artifact_path = report_path.with_name(report_path.name[: -len(".report.json")]).resolve()
        if not artifact_path.is_relative_to(candidate_root):
            continue
        if not artifact_path.is_file():
            continue

        try:
            report = json.loads(report_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue

        if not isinstance(report, dict):
            continue
        horizon = report.get("horizon")
        if horizon not in HORIZONS:
            continue
        model_version = report.get("model_version")
        if not isinstance(model_version, str) or not model_version.strip():
            continue
        if model_version == latest_versions.get(horizon):
            seen_latest_versions.add(model_version)
        if report.get("schema_version") != MODEL_SCHEMA_VERSION:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = "Кандидатът използва несъвместима схема на признаците."
            continue
        if (
            report.get("policy_version") != active_policy_version
            or report.get("policy_sha256") != active_policy_sha256
        ):
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = "Кандидатът е обучен с друга версия на правилата."
            continue

        try:
            dataset_rows = max(0, int(report.get("dataset_rows", 0) or 0))
        except (TypeError, ValueError):
            dataset_rows = 0
        if dataset_rows < MINIMUM_LABELS:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = (
                    f"Нужни са поне {MINIMUM_LABELS} валидни наблюдения; кандидатът има {dataset_rows}."
                )
            continue

        required_embargo_hours = {"1h": 1, "24h": 24, "48h": 48}[horizon]
        try:
            embargo_hours = int(report.get("purge_embargo_hours", 0) or 0)
        except (TypeError, ValueError):
            embargo_hours = 0
        if embargo_hours < required_embargo_hours:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = (
                    f"Кандидатът няма минималния purge/embargo от {required_embargo_hours} часа."
                )
            continue

        try:
            auc = float(report["holdout_auc"])
            brier = float(report["holdout_brier_score"])
            baseline = float(report["baseline_brier_score"])
        except (KeyError, TypeError, ValueError):
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = "Отчетът няма валидни holdout AUC и Brier метрики."
            continue
        if (
            not all(math.isfinite(value) for value in (auc, brier, baseline))
            or not 0 <= auc <= 1
            or not 0 <= brier <= 1
            or not 0 < baseline <= 1
        ):
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = "Метриките на кандидата са невалидни."
            continue

        if auc < 0.5:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = f"Holdout AUC {auc:.3f} е под минималните 0.500."
            continue
        if brier >= baseline:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = f"Brier {brier:.3f} не е по-добър от базовия {baseline:.3f}."
            continue

        expected_value_method = report.get("expected_value_method")
        try:
            return_rmse = float(report["expected_value_holdout_rmse_r"])
            return_baseline_rmse = float(report["holdout_return_baseline_rmse_r"])
            return_r2 = float(report["expected_value_holdout_r2"])
        except (KeyError, TypeError, ValueError):
            return_rmse = return_baseline_rmse = return_r2 = math.nan
        has_valid_return_metrics = (
            all(math.isfinite(value) for value in (return_rmse, return_baseline_rmse, return_r2))
            and return_rmse >= 0
            and return_baseline_rmse > 0
        )
        if (
            expected_value_method not in {"return_r_regression", "probability_class_means"}
            or not has_valid_return_metrics
            or return_rmse >= return_baseline_rmse
        ):
            if model_version == latest_versions.get(horizon):
                if has_valid_return_metrics:
                    reasons[horizon] = (
                        f"Прогнозът за R не превъзхожда базовата средна доходност "
                        f"(RMSE {return_rmse:.3f} R срещу {return_baseline_rmse:.3f} R)."
                    )
                else:
                    reasons[horizon] = (
                        "Липсва валидирана прогноза за реализиран R; TP1 вероятността сама по себе си "
                        "не измерва очаквана печалба."
                    )
            continue
        if active_versions.get(horizon) == model_version:
            if model_version == latest_versions.get(horizon):
                reasons[horizon] = "Този кандидат вече е активен."
            continue

        skill = 1.0 - brier / baseline
        horizon_state = state.get("horizons", {}).get(horizon, {})
        try:
            training_positive_rate = float(report.get("training_positive_rate", 0) or 0)
        except (TypeError, ValueError):
            training_positive_rate = 0.0
        if not math.isfinite(training_positive_rate):
            training_positive_rate = 0.0
        try:
            raw_holdout_brier = float(report["raw_holdout_brier_score"])
            if not math.isfinite(raw_holdout_brier) or not 0 <= raw_holdout_brier <= 1:
                raw_holdout_brier = None
        except (KeyError, TypeError, ValueError):
            raw_holdout_brier = None
        try:
            holdout_ece = float(report["holdout_expected_calibration_error"])
            if not math.isfinite(holdout_ece) or not 0 <= holdout_ece <= 1:
                holdout_ece = None
        except (KeyError, TypeError, ValueError):
            holdout_ece = None
        try:
            calibration_rows = max(0, int(report["calibration_rows"]))
        except (KeyError, TypeError, ValueError):
            calibration_rows = None
        reviews.append(
            {
                "horizon": horizon,
                "model_version": model_version,
                "candidate_path": str(artifact_path),
                "holdout_auc": auc,
                "holdout_brier_score": brier,
                "holdout_expected_calibration_error": holdout_ece,
                "raw_holdout_brier_score": raw_holdout_brier,
                "calibration_rows": calibration_rows,
                "reliability_diagram": _candidate_reliability_diagram(report),
                "threshold_validation": _review_threshold_evaluation(
                    report.get("threshold_evaluation"), cost_assumptions, model_version
                ),
                "expected_value_method": expected_value_method,
                "expected_value_holdout_rmse_r": return_rmse,
                "holdout_return_baseline_rmse_r": return_baseline_rmse,
                "expected_value_holdout_r2": return_r2,
                "baseline_brier_score": baseline,
                "brier_skill_score": skill,
                "calibration_method": str(report.get("calibration_method", "none")),
                "is_calibrated": bool(report.get("is_calibrated", False)),
                "matured_labels": int(
                    horizon_state.get("matured_labels", dataset_rows)
                    if model_version == latest_versions.get(horizon)
                    else dataset_rows
                ),
                "positive_labels": int(
                    horizon_state.get(
                        "positive_labels",
                        round(dataset_rows * training_positive_rate),
                    )
                    if model_version == latest_versions.get(horizon)
                    else round(dataset_rows * training_positive_rate)
                ),
            }
        )
        if model_version == latest_versions.get(horizon):
            reasons[horizon] = f"Покрива праговете; Brier Skill е {skill:.3f}."

    for horizon in HORIZONS:
        latest_version = latest_versions.get(horizon)
        if latest_version and latest_version not in seen_latest_versions:
            reasons[horizon] = "Отчетът или файлът на последния обучен кандидат липсва."
        elif not latest_version:
            reasons[horizon] = "Няма последен обучен кандидат за този хоризонт."

    reviews.sort(
        key=lambda item: (
            item["brier_skill_score"],
            item["holdout_auc"],
            item["matured_labels"],
        ),
        reverse=True,
    )
    return reviews, reasons


def _public_candidate(candidate: dict[str, Any]) -> dict[str, Any]:
    return {key: value for key, value in candidate.items() if key != "candidate_path"}


def _attach_candidate_review(
    state: dict[str, Any], cost_assumptions: dict[str, float | None] | None = None
) -> dict[str, Any]:
    eligible, reasons = _candidate_reviews(state, cost_assumptions)
    active_versions = _active_model_versions(_model_directory())
    eligible_latest = {
        item["horizon"]: item
        for item in eligible
        if item["model_version"] == state.get("horizons", {}).get(item["horizon"], {}).get("model_version")
    }
    model_directory = _model_directory()
    if model_directory.is_file():
        active_model_directory: Path | None = None
    else:
        active_model_directory = model_directory
    for horizon in HORIZONS:
        horizon_state = state["horizons"].setdefault(horizon, _empty_horizon())
        latest_version = horizon_state.get("model_version")
        horizon_state["activation_eligible"] = any(
            item["horizon"] == horizon and item["model_version"] == latest_version
            for item in eligible
        )
        horizon_state["activation_reason"] = reasons.get(horizon, "Няма наличен отчет за кандидата.")
        horizon_state["active_model_version"] = active_versions.get(horizon)
        candidate = eligible_latest.get(horizon)
        candidate_evaluation = horizon_state.get("threshold_evaluation")
        if candidate is not None:
            horizon_state["candidate_threshold_validation"] = candidate["threshold_validation"]
        elif isinstance(candidate_evaluation, dict):
            horizon_state["candidate_threshold_validation"] = {
                **_review_threshold_evaluation(candidate_evaluation, cost_assumptions, latest_version),
                "status": "model_not_eligible",
                "message": reasons.get(horizon, "Кандидатът не покрива общите прагове за активиране."),
                "thresholds": [],
            }
        else:
            horizon_state["candidate_threshold_validation"] = _review_threshold_evaluation(
                None, cost_assumptions, latest_version
            )

        active_validation = _review_active_threshold(active_model_directory, horizon, cost_assumptions)
        if active_validation is not None:
            horizon_state["active_threshold_validation"] = active_validation
        else:
            horizon_state["active_threshold_validation"] = _review_threshold_evaluation(
                None, cost_assumptions, active_versions.get(horizon)
            )
    state["recommended_candidates"] = [
        _public_candidate(candidate)
        for horizon in HORIZONS
        if (candidate := next((item for item in eligible if item["horizon"] == horizon), None)) is not None
    ]
    state["recommended_candidate"] = _public_candidate(eligible[0]) if eligible else None
    return state


def _review_active_threshold(
    model_directory: Path | None, horizon: str, cost_assumptions: dict[str, float | None] | None
) -> dict[str, Any] | None:
    if model_directory is None:
        return None
    model_path = model_directory / f"lightgbm_{horizon}.joblib"
    if not model_path.is_file():
        return None
    try:
        import joblib

        artifact = joblib.load(model_path)
    except Exception:
        return None
    if not isinstance(artifact, dict):
        return None
    return _review_threshold_evaluation(
        artifact.get("threshold_evaluation"), cost_assumptions, artifact.get("model_version")
    )


def activate_best_candidate(approved_by: str, horizon: str | None = None) -> dict[str, Any]:
    """Promote the best eligible candidate overall or for one selected horizon."""
    approver = approved_by.strip()
    if len(approver) < 2 or len(approver) > 120 or any(ord(character) < 32 for character in approver):
        raise ValueError("Въведи име или номер на преглед с дължина от 2 до 120 знака.")
    if horizon is not None and horizon not in HORIZONS:
        raise ValueError("Невалиден хоризонт за активиране на кандидат.")
    if not _cycle_lock.acquire(blocking=False):
        raise RuntimeError("Обучението се изпълнява в момента. Опитай отново след края на цикъла.")

    connection: sqlite3.Connection | None = None
    try:
        connection = _connect()
        state = _load_state(connection)
        candidates, _ = _candidate_reviews(state)
        if horizon is not None:
            candidates = [candidate for candidate in candidates if candidate["horizon"] == horizon]
        if not candidates:
            if horizon is None:
                raise ValueError("Няма кандидат, който да покрива праговете за активиране.")
            raise ValueError(f"Няма допустим кандидат за хоризонт {horizon}.")

        best = candidates[0]
        candidate_path = Path(best["candidate_path"])
        destination = _model_directory() / f"lightgbm_{best['horizon']}.joblib"
        from promote_model import promote

        promotion = promote(
            candidate_path=candidate_path,
            destination=destination,
            approved_by=approver,
            minimum_auc=0.5,
            maximum_brier=float(best["baseline_brier_score"]),
            replace_existing=destination.exists(),
        )
        state["last_activation_utc"] = promotion["promoted_at_utc"]
        state["last_activated_candidate"] = {
            "horizon": promotion["horizon"],
            "model_version": promotion["model_version"],
            "approved_by": promotion["approved_by"],
        }
        _save_state(connection, state)
        return promotion
    finally:
        if connection is not None:
            connection.close()
        _cycle_lock.release()


def run_cycle() -> dict[str, Any]:
    """Generate historical scenarios, label matured outcomes, and train candidates."""
    if not _cycle_lock.acquire(blocking=False):
        return {"status": "already_running"}

    try:
        connection = _connect()
        try:
            state = _load_state(connection)
            count = connection.execute(
                "SELECT COUNT(*) AS count FROM candles WHERE symbol = 'XAUUSD'"
            ).fetchone()["count"]
            state["last_cycle_utc"] = _utc_now()
            state["last_error"] = None
            if count < 100:
                state["status"] = "collecting"
                state["last_error"] = "Нужни са поне 100 затворени H1 свещи за изчисленията."
                _save_state(connection, state)
                return state

            data_directory = DATABASE_PATH.parent
            candle_path = data_directory / "candles.csv"
            candidates_path = data_directory / "candidates.csv"
            candles_frame = pd.read_sql_query(
                "SELECT timestamp_utc, open, high, low, close FROM candles "
                "WHERE symbol = 'XAUUSD' ORDER BY timestamp_utc",
                connection,
            )
            candles_frame.to_csv(candle_path, index=False)

            outcome_count = connection.execute(
                "SELECT COUNT(*) AS count FROM outcome_candles WHERE symbol = 'XAUUSD'"
            ).fetchone()["count"]
            if outcome_count < 100:
                for horizon in HORIZONS:
                    horizon_state = state["horizons"].get(horizon, _empty_horizon())
                    horizon_state["training_state"] = "collecting_outcome_candles"
                    horizon_state["message"] = (
                        "За правилно етикетиране с M5 свещи са нужни поне "
                        "100 затворени outcome свещи."
                    )
                    state["horizons"][horizon] = horizon_state

            try:
                generation = generate_candidates(
                    candle_path,
                    candidates_path,
                    Path(os.environ.get("XYN_SIGNAL_POLICY_PATH", str(ROOT / "signal_policy.json"))),
                    "1h",
                )
            except Exception as error:  # Keep intake alive and expose the cycle error in status.
                state["status"] = "cycle_error"
                state["last_error"] = f"Генерирането на исторически сценарии се провали ({type(error).__name__}): {error}"
                _save_state(connection, state)
                return state

            outcome_path: Path | None = None
            outcome_interval: str | None = None
            if outcome_count >= 100:
                try:
                    outcome_frame = pd.read_sql_query(
                        "SELECT timestamp_utc, open, high, low, close FROM outcome_candles "
                        "WHERE symbol = 'XAUUSD' ORDER BY timestamp_utc",
                        connection,
                    )
                    outcome_path = data_directory / "outcome_candles.csv"
                    outcome_frame.to_csv(outcome_path, index=False)
                    outcome_interval = "5min"
                except Exception as error:  # Preserve intake and surface a failed M5 outcome read.
                    state["status"] = "cycle_error"
                    state["last_error"] = f"M5 outcome candles could not be prepared ({type(error).__name__})."
                    _save_state(connection, state)
                    return state

            for horizon in HORIZONS:
                horizon_state = state["horizons"].get(horizon, _empty_horizon())
                dataset_path = data_directory / "datasets" / f"{horizon}.csv"
                try:
                    if outcome_path is None or outcome_interval is None:
                        state["horizons"][horizon] = horizon_state
                        continue
                    prepared = prepare_dataset(
                        candle_path,
                        candidates_path,
                        dataset_path,
                        horizon,
                        "1h",
                        outcome_path,
                        outcome_interval,
                        ambiguous_policy="remove",
                    )
                    horizon_state.update(
                        candidate_rows=prepared["candidate_rows"],
                        matured_labels=prepared["labeled_rows"],
                        positive_labels=prepared["positive_rows"],
                        minimum_labels=MINIMUM_LABELS,
                    )
                    if prepared["labeled_rows"] < MINIMUM_LABELS:
                        horizon_state["training_state"] = "collecting_labels"
                        horizon_state["message"] = (
                            f"Има {prepared['labeled_rows']} узрели резултата; нужни са поне {MINIMUM_LABELS}."
                        )
                        state["horizons"][horizon] = horizon_state
                        continue

                    positive_rows = int(prepared["positive_rows"])
                    negative_rows = int(prepared["labeled_rows"]) - positive_rows
                    if positive_rows == 0 or negative_rows == 0:
                        horizon_state["training_state"] = "not_trainable_yet"
                        class_guidance = (
                            "Активната стратегия е настроена за 48h; за обучение на 1h са нужни "
                            "по-фини свещи или коригирано етикетиране."
                            if horizon == "1h"
                            else "Добави наблюдавани резултати и от двата класа преди повторно обучение."
                        )
                        horizon_state["message"] = (
                            f"Наборът {horizon} има само един клас: {positive_rows} положителни и "
                            f"{negative_rows} отрицателни резултата. За бинарно обучение са нужни и двата класа; "
                            f"{class_guidance}"
                        )
                        state["horizons"][horizon] = horizon_state
                        continue

                    digest = hashlib.sha256(dataset_path.read_bytes()).hexdigest()
                    if digest == horizon_state.get("dataset_sha256") and horizon_state.get("candidate_artifact"):
                        horizon_state["training_state"] = "candidate_ready"
                        horizon_state["message"] = "Няма нови узрели резултати; последният кандидат е запазен за преглед."
                        state["horizons"][horizon] = horizon_state
                        continue

                    CANDIDATE_DIRECTORY.mkdir(parents=True, exist_ok=True)
                    artifact_path = CANDIDATE_DIRECTORY / f"lightgbm_{horizon}_{digest[:12]}.joblib"
                    from train import train

                    result = train(dataset_path, artifact_path, horizon)
                    report_path = Path(str(result["report"]))
                    report = json.loads(report_path.read_text(encoding="utf-8"))
                    horizon_state.update(
                        training_state="candidate_ready",
                        dataset_sha256=digest,
                        candidate_artifact=str(artifact_path.resolve()),
                        model_version=result["model_version"],
                        holdout_auc=result["holdout_auc"],
                        calibration_method=result["calibration_method"],
                        is_calibrated=result["is_calibrated"],
                        calibration_rows=result["calibration_rows"],
                        raw_holdout_brier_score=result["raw_holdout_brier_score"],
                        holdout_brier_score=result["holdout_brier_score"],
                        raw_holdout_expected_calibration_error=result["raw_holdout_expected_calibration_error"],
                        holdout_expected_calibration_error=result["holdout_expected_calibration_error"],
                        baseline_brier_score=result["baseline_brier_score"],
                        beats_prevalence_baseline_brier=report["beats_prevalence_baseline_brier"],
                        expected_value_method=report.get("expected_value_method"),
                        expected_value_holdout_rmse_r=report.get("expected_value_holdout_rmse_r"),
                        holdout_return_baseline_rmse_r=report.get("holdout_return_baseline_rmse_r"),
                        holdout_return_rmse_r=report.get("holdout_return_rmse_r"),
                        holdout_formula_ev_rmse_r=report.get("holdout_formula_ev_rmse_r"),
                        expected_value_holdout_r2=report.get("expected_value_holdout_r2"),
                        threshold_evaluation=report.get("threshold_evaluation"),
                        message="Кандидатът е обучен и чака човешки преглед; live моделът не е сменен.",
                    )
                except Exception as error:  # Training requirements can remain unmet while data accumulates.
                    horizon_state["training_state"] = "not_trainable_yet"
                    horizon_state["message"] = f"Обучението още не е възможно: {type(error).__name__}: {error}"
                state["horizons"][horizon] = horizon_state

            ready = [
                horizon
                for horizon in HORIZONS
                if state["horizons"][horizon]["training_state"] == "candidate_ready"
            ]
            state["status"] = "candidate_ready" if ready else "collecting"
            state["candidate_count"] = generation["candidate_count"]
            state["last_cycle_utc"] = _utc_now()
            _save_state(connection, state)
            return state
        finally:
            connection.close()
    finally:
        _cycle_lock.release()
