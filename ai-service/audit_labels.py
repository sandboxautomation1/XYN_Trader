"""Build and compare label-sensitivity datasets from the local learning snapshot.

This is an offline audit only. It writes datasets and a JSON report, but never
trains or promotes an active model artifact.
"""

from __future__ import annotations

import argparse
import json
import sqlite3
from pathlib import Path
from typing import Any

from runtime_config import configure_joblib_cpu_limit

configure_joblib_cpu_limit()

import joblib
import numpy as np
import pandas as pd
from sklearn.metrics import roc_auc_score

from app import FEATURE_COLUMNS
from prepare_dataset import prepare_dataset
from train import PURGE_EMBARGO_HOURS, _new_classifier


VARIANTS = {
    "ambiguous_negative_h1": (None, "negative"),
    "ambiguous_removed_h1": (None, "remove"),
    "lower_timeframe_m5": ("m5", "negative"),
}


def _read_m5(database_path: Path, csv_path: Path, output_path: Path) -> pd.DataFrame:
    frames: list[pd.DataFrame] = []
    if database_path.is_file():
        try:
            with sqlite3.connect(database_path) as connection:
                frames.append(pd.read_sql_query(
                    "SELECT timestamp_utc, open, high, low, close FROM outcome_candles "
                    "WHERE symbol = 'XAUUSD' ORDER BY timestamp_utc",
                    connection,
                ))
        except Exception as error:
            if "no such table" not in str(error).lower():
                raise
    if csv_path.is_file():
        frames.append(pd.read_csv(csv_path, usecols=["timestamp_utc", "open", "high", "low", "close"]))
    frames = [frame for frame in frames if not frame.empty]
    if not frames:
        raise ValueError(f"No XAUUSD M5 outcome candles found in {database_path} or {csv_path}.")
    candles = pd.concat(frames, ignore_index=True).drop_duplicates("timestamp_utc", keep="last")
    candles["timestamp_utc"] = pd.to_datetime(candles["timestamp_utc"], utc=True, errors="raise")
    candles = candles.sort_values("timestamp_utc").reset_index(drop=True)
    if candles.empty:
        raise ValueError(f"No XAUUSD M5 outcome candles found in {database_path}.")
    output_path.parent.mkdir(parents=True, exist_ok=True)
    candles.assign(timestamp_utc=candles["timestamp_utc"].map(lambda value: value.isoformat())).to_csv(
        output_path, index=False
    )
    return candles


def _matured_candidates(
    candidate_path: Path,
    output_path: Path,
    horizon: str,
    final_m5_close: pd.Timestamp,
) -> pd.DataFrame:
    horizon_hours = {"1h": 1, "24h": 24, "48h": 48}[horizon]
    candidates = pd.read_csv(candidate_path)
    candidates["timestamp_utc"] = pd.to_datetime(candidates["timestamp_utc"], utc=True, errors="raise")
    cutoff = final_m5_close - pd.Timedelta(hours=horizon_hours)
    candidates = candidates.loc[candidates["timestamp_utc"] <= cutoff].copy()
    candidates["timestamp_utc"] = candidates["timestamp_utc"].map(lambda value: value.isoformat())
    candidates.to_csv(output_path, index=False)
    return candidates


def _dataset_summary(path: Path, horizon: str) -> dict[str, Any]:
    frame = pd.read_csv(path)
    target = pd.to_numeric(frame[f"target_{horizon}"], errors="raise")
    return {
        "path": str(path),
        "rows": len(frame),
        "classes": {str(key): int(value) for key, value in target.value_counts().sort_index().items()},
        "ambiguous_rows": int(frame["ambiguous_same_bar"].astype(str).str.lower().isin({"true", "1"}).sum()),
        "ambiguous_rate": float(frame["ambiguous_same_bar"].astype(str).str.lower().isin({"true", "1"}).mean()) if len(frame) else 0.0,
        "outcome_interval": str(frame["outcome_candle_interval"].iloc[0]) if len(frame) else None,
    }


def _auc_interval(labels: np.ndarray, probabilities: np.ndarray, seed: int) -> list[float] | None:
    positive = np.flatnonzero(labels == 1)
    negative = np.flatnonzero(labels == 0)
    if not len(positive) or not len(negative):
        return None
    generator = np.random.default_rng(seed)
    values = np.empty(1000, dtype=float)
    for index in range(len(values)):
        sample = np.concatenate(
            [
                generator.choice(positive, size=len(positive), replace=True),
                generator.choice(negative, size=len(negative), replace=True),
            ]
        )
        values[index] = roc_auc_score(labels[sample], probabilities[sample])
    low, high = np.quantile(values, [0.025, 0.975])
    return [float(low), float(high)]


def _delta_auc_interval(
    base_labels: np.ndarray,
    base_probabilities: np.ndarray,
    other_labels: np.ndarray,
    other_probabilities: np.ndarray,
    seed: int,
) -> list[float] | None:
    base_positive = np.flatnonzero(base_labels == 1)
    base_negative = np.flatnonzero(base_labels == 0)
    other_positive = np.flatnonzero(other_labels == 1)
    other_negative = np.flatnonzero(other_labels == 0)
    if not all(map(len, (base_positive, base_negative, other_positive, other_negative))):
        return None
    generator = np.random.default_rng(seed)
    values = np.empty(1000, dtype=float)
    for index in range(len(values)):
        base_sample = np.concatenate(
            [
                generator.choice(base_positive, size=len(base_positive), replace=True),
                generator.choice(base_negative, size=len(base_negative), replace=True),
            ]
        )
        other_sample = np.concatenate(
            [
                generator.choice(other_positive, size=len(other_positive), replace=True),
                generator.choice(other_negative, size=len(other_negative), replace=True),
            ]
        )
        values[index] = roc_auc_score(other_labels[other_sample], other_probabilities[other_sample]) - roc_auc_score(
            base_labels[base_sample], base_probabilities[base_sample]
        )
    low, high = np.quantile(values, [0.025, 0.975])
    return [float(low), float(high)]


def _evaluate_binary(path: Path, horizon: str, holdout_start: pd.Timestamp) -> dict[str, Any]:
    target_column = f"target_{horizon}"
    frame = pd.read_csv(path)
    frame["timestamp_utc"] = pd.to_datetime(frame["timestamp_utc"], utc=True, errors="raise")
    frame["label_end_utc"] = pd.to_datetime(frame["label_end_utc"], utc=True, errors="raise")
    frame[target_column] = pd.to_numeric(frame[target_column], errors="raise").astype(int)
    ordered = frame.sort_values("timestamp_utc").reset_index(drop=True)
    holdout = ordered.loc[ordered["timestamp_utc"] >= holdout_start]
    embargo_start = holdout_start - pd.Timedelta(hours=PURGE_EMBARGO_HOURS[horizon])
    training = ordered.loc[
        (ordered["timestamp_utc"] < embargo_start)
        & (ordered["label_end_utc"] < holdout_start)
    ]
    result: dict[str, Any] = {
        "holdout_start_utc": holdout_start.isoformat(),
        "training_rows_after_purge": len(training),
        "holdout_rows": len(holdout),
        "holdout_classes": {
            str(key): int(value)
            for key, value in holdout[target_column].value_counts().sort_index().items()
        },
        "holdout_auc": None,
        "status": "not_trainable",
    }
    if len(training) < 4 or training[target_column].nunique() != 2:
        result["reason"] = "Purged training rows do not contain both binary classes."
        return result
    if len(holdout) < 2 or holdout[target_column].nunique() != 2:
        result["reason"] = "The fixed chronological holdout does not contain both binary classes."
        return result

    model = _new_classifier()
    model.set_params(n_jobs=1)
    model.fit(training.loc[:, FEATURE_COLUMNS], training[target_column])
    probabilities = model.predict_proba(holdout.loc[:, FEATURE_COLUMNS])[:, 1]
    labels = holdout[target_column].to_numpy(dtype=int)
    result["holdout_auc"] = float(roc_auc_score(labels, probabilities))
    result["holdout_auc_ci95_bootstrap"] = _auc_interval(labels, probabilities, seed=42)
    result["_holdout_labels"] = labels.tolist()
    result["_holdout_probabilities"] = probabilities.tolist()
    result["status"] = "evaluated"
    return result


def _active_model_reference(model_directory: Path, horizon: str) -> dict[str, Any]:
    model_path = model_directory / f"lightgbm_{horizon}.joblib"
    if not model_path.is_file():
        return {"available": False}
    artifact = joblib.load(model_path)
    return {
        "available": True,
        "model_version": artifact.get("model_version"),
        "holdout_auc": artifact.get("holdout_auc"),
        "training_dataset_sha256": artifact.get("dataset_sha256"),
        "policy_sha256": artifact.get("policy_sha256"),
        "outcome_candle_interval": artifact.get("outcome_candle_interval"),
        "training_dataset_available_in_snapshot": False,
    }


def audit_labels(
    data_directory: Path,
    output_directory: Path,
    database_path: Path,
    model_directory: Path,
) -> dict[str, Any]:
    candle_path = data_directory / "candles.csv"
    candidate_path = data_directory / "candidates.csv"
    if not candle_path.is_file() or not candidate_path.is_file():
        raise FileNotFoundError("Expected candles.csv and candidates.csv in the selected data directory.")

    output_directory.mkdir(parents=True, exist_ok=True)
    m5_path = output_directory / "outcome_candles_m5.csv"
    m5 = _read_m5(database_path, data_directory / "xauusd_m5.csv", m5_path)
    final_m5_close = m5["timestamp_utc"].max() + pd.Timedelta(minutes=5)
    report: dict[str, Any] = {
        "data_sources": {
            "candles_h1": str(candle_path),
            "candidates": str(candidate_path),
            "candles_m5": str(database_path),
            "candles_m5_fallback": str(data_directory / "xauusd_m5.csv"),
            "m5_rows": len(m5),
            "m5_start_utc": m5["timestamp_utc"].min().isoformat(),
            "m5_end_utc": final_m5_close.isoformat(),
        },
        "binary_comparison": {},
        "triple_barrier": {},
        "interpretation": (
            "AUC is computed on a common chronological holdout start per horizon. "
            "The same LightGBM parameters and horizon embargo as train.py are used. "
            "Bootstrap intervals are descriptive and resample each variant independently. "
            "The active model's recorded training dataset is outside this repository snapshot, "
            "so these comparisons are a local-snapshot sensitivity analysis, not an exact replay."
        ),
    }

    for horizon in ("24h", "48h"):
        summaries: dict[str, Any] = {}
        paths: dict[str, Path] = {}
        mature_candidate_path = output_directory / f"candidates_matured_{horizon}.csv"
        _matured_candidates(candidate_path, mature_candidate_path, horizon, final_m5_close)
        for variant, (resolution, ambiguous_policy) in VARIANTS.items():
            dataset_path = output_directory / f"{horizon}_{variant}.csv"
            outcome_path = m5_path if resolution == "m5" else None
            outcome_interval = "5min" if resolution == "m5" else None
            prepared = prepare_dataset(
                candle_path,
                mature_candidate_path,
                dataset_path,
                horizon,
                "1h",
                outcome_path,
                outcome_interval,
                ambiguous_policy,
                "binary",
            )
            paths[variant] = dataset_path
            summaries[variant] = {
                **_dataset_summary(dataset_path, horizon),
                "skipped_ambiguous": int(prepared["skipped_ambiguous"]),
                "skipped_unmatured": int(prepared["skipped_unmatured"]),
                "skipped_untriggered": int(prepared["skipped_untriggered"]),
            }

        baseline = pd.read_csv(paths["ambiguous_negative_h1"])
        baseline = baseline.sort_values("timestamp_utc").reset_index(drop=True)
        holdout_index = int(len(baseline) * 0.8)
        if holdout_index >= len(baseline):
            raise ValueError(f"Not enough baseline rows to define a holdout for {horizon}.")
        holdout_start = pd.to_datetime(baseline.iloc[holdout_index]["timestamp_utc"], utc=True)
        aucs: dict[str, Any] = {}
        baseline_auc: float | None = None
        for variant, dataset_path in paths.items():
            evaluated = _evaluate_binary(dataset_path, horizon, holdout_start)
            aucs[variant] = evaluated
            if variant == "ambiguous_negative_h1":
                baseline_auc = evaluated["holdout_auc"]
        for variant, evaluated in aucs.items():
            auc = evaluated["holdout_auc"]
            evaluated["delta_auc_vs_ambiguous_negative_h1"] = (
                float(auc - baseline_auc)
                if auc is not None and baseline_auc is not None
                else None
            )
            if variant != "ambiguous_negative_h1" and evaluated["status"] == "evaluated":
                baseline_result = aucs["ambiguous_negative_h1"]
                evaluated["delta_auc_ci95_bootstrap"] = _delta_auc_interval(
                    np.asarray(baseline_result["_holdout_labels"], dtype=int),
                    np.asarray(baseline_result["_holdout_probabilities"], dtype=float),
                    np.asarray(evaluated["_holdout_labels"], dtype=int),
                    np.asarray(evaluated["_holdout_probabilities"], dtype=float),
                    seed=43,
                )

        for evaluated in aucs.values():
            evaluated.pop("_holdout_labels", None)
            evaluated.pop("_holdout_probabilities", None)

        report["binary_comparison"][horizon] = {
            "holdout_start_utc": holdout_start.isoformat(),
            "active_model_reference": _active_model_reference(model_directory, horizon),
            "datasets": summaries,
            "metrics": aucs,
        }

    for horizon in ("1h", "24h", "48h"):
        dataset_path = output_directory / f"{horizon}_triple_barrier_m5.csv"
        mature_candidate_path = output_directory / f"candidates_matured_{horizon}.csv"
        if not mature_candidate_path.is_file():
            _matured_candidates(candidate_path, mature_candidate_path, horizon, final_m5_close)
        prepared = prepare_dataset(
            candle_path,
            mature_candidate_path,
            dataset_path,
            horizon,
            "1h",
            m5_path,
            "5min",
            "negative",
            "triple-barrier",
        )
        report["triple_barrier"][horizon] = {
            **_dataset_summary(dataset_path, horizon),
            "target_meaning": {"1": "TP1 first", "-1": "stop first or ambiguous same-bar collision", "0": "entered; horizon expired without a barrier"},
            "return_r_column": "return_r records realized barrier R or direction-adjusted horizon-close R for timeouts.",
            "skipped_unmatured": int(prepared["skipped_unmatured"]),
            "skipped_untriggered": int(prepared["skipped_untriggered"]),
        }

    report_path = output_directory / "label_audit_report.json"
    report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    report["report_path"] = str(report_path)
    return report


def main() -> None:
    parser = argparse.ArgumentParser(description="Compare ambiguous-bar labels and build triple-barrier datasets.")
    parser.add_argument("--data-dir", type=Path, default=Path("data"))
    parser.add_argument("--output-dir", type=Path, default=Path("data/datasets/label_audit"))
    parser.add_argument("--database", type=Path, default=Path("data/learning.sqlite3"))
    parser.add_argument("--models-dir", type=Path, default=Path("models"))
    args = parser.parse_args()
    report = audit_labels(args.data_dir, args.output_dir, args.database, args.models_dir)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
