import argparse
import hashlib
import json
import os
from datetime import datetime, timezone
from pathlib import Path

from runtime_config import configure_joblib_cpu_limit

configure_joblib_cpu_limit()

import joblib
import lightgbm as lgb
import numpy as np
import pandas as pd
from sklearn.isotonic import IsotonicRegression
from sklearn.linear_model import LogisticRegression
from sklearn.metrics import brier_score_loss, mean_absolute_error, mean_squared_error, r2_score, roc_auc_score
from sklearn.model_selection import TimeSeriesSplit

from app import FEATURE_COLUMNS, MODEL_SCHEMA_VERSION

REQUIRED_COLUMNS = {"symbol", "signal_id", "timestamp_utc", "outcome_matured"}
MINIMUM_ROWS = 1000
MINIMUM_CALIBRATION_ROWS = 20
ISOTONIC_MINIMUM_ROWS = 1000
PURGE_EMBARGO_HOURS = {"1h": 1, "24h": 24, "48h": 48}
PROBABILITY_THRESHOLDS = (0.20, 0.25, 0.30, 0.35, 0.40, 0.45, 0.50, 0.55, 0.60)


def _calibration_error(labels: np.ndarray, probabilities: np.ndarray, bins: int = 10) -> float | None:
    """Weighted expected calibration error over equal-width probability bins."""
    if len(labels) == 0:
        return None
    edges = np.linspace(0.0, 1.0, bins + 1)
    total = 0.0
    for index in range(bins):
        mask = (probabilities >= edges[index]) & (
            probabilities <= edges[index + 1] if index == bins - 1 else probabilities < edges[index + 1]
        )
        if mask.any():
            total += float(mask.mean()) * abs(float(probabilities[mask].mean()) - float(labels[mask].mean()))
    return total


def _reliability_bins(
    labels: np.ndarray, probabilities: np.ndarray, bins: int = 10
) -> list[dict[str, float | int | None]]:
    """Return equal-width holdout bins for a reliability diagram."""
    edges = np.linspace(0.0, 1.0, bins + 1)
    bin_indices = np.minimum((probabilities * bins).astype(int), bins - 1)
    result: list[dict[str, float | int | None]] = []
    for index in range(bins):
        mask = bin_indices == index
        count = int(mask.sum())
        result.append(
            {
                "bin_index": index,
                "lower_bound": float(edges[index]),
                "upper_bound": float(edges[index + 1]),
                "sample_count": count,
                "mean_predicted_probability": float(probabilities[mask].mean()) if count else None,
                "observed_positive_rate": float(labels[mask].mean()) if count else None,
            }
        )
    return result


def _reliability_diagram(
    labels: np.ndarray,
    raw_probabilities: np.ndarray,
    calibrated_probabilities: np.ndarray,
    bins: int = 10,
) -> dict[str, object]:
    return {
        "binning": "equal_width",
        "bin_count": bins,
        "raw": _reliability_bins(labels, raw_probabilities, bins),
        "calibrated": _reliability_bins(labels, calibrated_probabilities, bins),
    }


def _logit(probabilities: np.ndarray) -> np.ndarray:
    clipped = np.clip(probabilities, 1e-6, 1 - 1e-6)
    return np.log(clipped / (1 - clipped)).reshape(-1, 1)


def _fit_calibrator(labels: np.ndarray, probabilities: np.ndarray) -> tuple[object | None, str]:
    if len(labels) < MINIMUM_CALIBRATION_ROWS or np.unique(labels).size != 2:
        return None, "none"
    if len(labels) >= ISOTONIC_MINIMUM_ROWS:
        calibrator = IsotonicRegression(y_min=0.0, y_max=1.0, out_of_bounds="clip")
        calibrator.fit(probabilities, labels)
        return calibrator, "isotonic"
    calibrator = LogisticRegression(C=1.0, solver="lbfgs", random_state=42)
    calibrator.fit(_logit(probabilities), labels)
    return calibrator, "platt_sigmoid"


def _apply_calibrator(calibrator: object | None, method: str, probabilities: np.ndarray) -> np.ndarray:
    if calibrator is None or method == "none":
        return probabilities
    if method == "isotonic":
        return np.asarray(calibrator.predict(probabilities), dtype=float)
    return np.asarray(calibrator.predict_proba(_logit(probabilities))[:, 1], dtype=float)


def _new_classifier() -> lgb.LGBMClassifier:
    return lgb.LGBMClassifier(
        objective="binary",
        n_estimators=100,
        learning_rate=0.05,
        max_depth=3,
        num_leaves=7,
        min_child_samples=5,
        verbosity=-1,
        random_state=42,
    )


def _new_return_regressor() -> lgb.LGBMRegressor:
    return lgb.LGBMRegressor(
        objective="regression",
        n_estimators=100,
        learning_rate=0.05,
        max_depth=3,
        num_leaves=7,
        min_child_samples=5,
        verbosity=-1,
        random_state=42,
    )


def _select_expected_value_method(
    training: pd.DataFrame, target_column: str, horizon: str
) -> dict[str, object]:
    """Select an EV estimator on a purged tail of training, leaving the final holdout untouched."""
    if "return_r" not in training or len(training) < 20:
        return {"method": None, "rows": 0}

    split_index = int(len(training) * 0.8)
    validation = training.iloc[split_index:]
    if validation.empty:
        return {"method": None, "rows": 0}
    validation_start = validation.iloc[0]["timestamp_utc"]
    embargo_start = validation_start - pd.Timedelta(hours=PURGE_EMBARGO_HOURS[horizon])
    fit_rows = training.iloc[:split_index]
    fit_rows = fit_rows.loc[
        (fit_rows["timestamp_utc"] < embargo_start)
        & (fit_rows["label_end_utc"] < validation_start)
    ]
    if len(fit_rows) < 20:
        return {"method": None, "rows": len(validation)}

    actual = validation["return_r"].to_numpy(dtype=float)
    baseline_return = float(fit_rows["return_r"].mean())
    baseline_rmse = float(
        np.sqrt(mean_squared_error(actual, np.full(len(validation), baseline_return)))
    )
    result: dict[str, object] = {
        "method": None,
        "rows": len(validation),
        "start_utc": validation_start.isoformat(),
        "baseline_rmse_r": baseline_rmse,
        "regression_rmse_r": None,
        "formula_rmse_r": None,
    }

    if fit_rows["return_r"].nunique() > 1:
        regressor = _new_return_regressor()
        regressor.fit(fit_rows.loc[:, FEATURE_COLUMNS], fit_rows["return_r"])
        predicted = np.asarray(regressor.predict(validation.loc[:, FEATURE_COLUMNS]), dtype=float)
        regression_rmse = float(np.sqrt(mean_squared_error(actual, predicted)))
        result["regression_rmse_r"] = regression_rmse
        if regression_rmse < baseline_rmse:
            result["method"] = "return_r_regression"

    fit_labels = fit_rows[target_column].astype(int)
    if fit_labels.nunique() == 2:
        class_means = fit_rows.groupby(target_column)["return_r"].mean()
        positive_mean = float(class_means.loc[1])
        negative_mean = float(class_means.loc[0])
        classifier = _new_classifier()
        classifier.fit(fit_rows.loc[:, FEATURE_COLUMNS], fit_labels)
        probabilities = classifier.predict_proba(validation.loc[:, FEATURE_COLUMNS])[:, 1]
        formula_predictions = probabilities * positive_mean + (1 - probabilities) * negative_mean
        formula_rmse = float(np.sqrt(mean_squared_error(actual, formula_predictions)))
        result["formula_rmse_r"] = formula_rmse
        if result["method"] is None and formula_rmse < baseline_rmse:
            result["method"] = "probability_class_means"

    return result


def _out_of_fold_probabilities(
    development: pd.DataFrame, target_column: str, horizon: str
) -> tuple[np.ndarray, np.ndarray]:
    labels: list[int] = []
    probabilities: list[float] = []
    splits = min(4, max(2, len(development) // 10))
    for train_indices, calibration_indices in TimeSeriesSplit(n_splits=splits).split(development):
        fold_validation = development.iloc[calibration_indices]
        validation_start = fold_validation.iloc[0]["timestamp_utc"]
        fold_training = development.iloc[train_indices]
        embargo_start = validation_start - pd.Timedelta(hours=PURGE_EMBARGO_HOURS[horizon])
        fold_training = fold_training.loc[
            (fold_training["timestamp_utc"] < embargo_start)
            & (fold_training["label_end_utc"] < validation_start)
        ]
        if len(fold_training) < 2 or fold_training[target_column].nunique() != 2:
            continue
        fold_model = _new_classifier()
        fold_model.fit(fold_training.loc[:, FEATURE_COLUMNS], fold_training[target_column].astype(int))
        fold_probabilities = fold_model.predict_proba(fold_validation.loc[:, FEATURE_COLUMNS])[:, 1]
        labels.extend(fold_validation[target_column].astype(int).tolist())
        probabilities.extend(fold_probabilities.astype(float).tolist())
    return np.asarray(labels, dtype=int), np.asarray(probabilities, dtype=float)


def _walk_forward_threshold_evaluation(
    development: pd.DataFrame, target_column: str, horizon: str
) -> dict[str, object]:
    """Measure selective signal quality on later, purged folds, never on the final holdout."""
    required = {"timestamp_utc", "label_end_utc", "return_r", "risk_price", target_column}
    if not required.issubset(development.columns):
        return {"status": "unavailable", "period_count": 0, "thresholds": []}

    minimum_rows = max(40, len(development) // 10)
    split_count = min(5, max(2, len(development) // minimum_rows))
    if split_count < 4 or len(development) < 40:
        return {"status": "insufficient_data", "period_count": 0, "thresholds": []}

    previous_predictions: list[dict[str, object]] = []
    period_rows: list[dict[str, object]] = []
    threshold_periods: dict[float, list[dict[str, object]]] = {
        threshold: [] for threshold in PROBABILITY_THRESHOLDS
    }
    total_candidates = 0
    total_positive = 0
    threshold_splitter = TimeSeriesSplit(n_splits=split_count)

    for fold_number, (train_indices, validation_indices) in enumerate(threshold_splitter.split(development)):
        validation = development.iloc[validation_indices].copy()
        validation_start = validation.iloc[0]["timestamp_utc"]
        fit_rows = development.iloc[train_indices]
        embargo_start = validation_start - pd.Timedelta(hours=PURGE_EMBARGO_HOURS[horizon])
        fit_rows = fit_rows.loc[
            (fit_rows["timestamp_utc"] < embargo_start)
            & (fit_rows["label_end_utc"] < validation_start)
        ]
        if len(fit_rows) < 2 or fit_rows[target_column].nunique() != 2:
            continue

        model = _new_classifier()
        model.fit(fit_rows.loc[:, FEATURE_COLUMNS], fit_rows[target_column].astype(int))
        raw_probabilities = np.asarray(
            model.predict_proba(validation.loc[:, FEATURE_COLUMNS])[:, 1], dtype=float
        )

        if fold_number == 0:
            previous_predictions.extend(
                {
                    "label": int(label),
                    "probability": float(probability),
                    "label_end_utc": label_end,
                }
                for label, probability, label_end in zip(
                    validation[target_column].astype(int),
                    raw_probabilities,
                    validation["label_end_utc"],
                )
            )
            continue

        prior = pd.DataFrame(
            previous_predictions,
            columns=("label", "probability", "label_end_utc"),
        )
        if not prior.empty:
            prior = prior.loc[prior["label_end_utc"] < validation_start]
        calibration_labels = prior["label"].to_numpy(dtype=int) if not prior.empty else np.array([], dtype=int)
        calibration_probabilities = (
            prior["probability"].to_numpy(dtype=float) if not prior.empty else np.array([], dtype=float)
        )
        calibrator, calibration_method = _fit_calibrator(calibration_labels, calibration_probabilities)
        probabilities = _apply_calibrator(calibrator, calibration_method, raw_probabilities)

        fold = validation.loc[:, ["timestamp_utc", "label_end_utc", target_column, "return_r", "risk_price"]].copy()
        fold["probability"] = probabilities
        fold["return_r"] = pd.to_numeric(fold["return_r"], errors="coerce")
        fold["risk_price"] = pd.to_numeric(fold["risk_price"], errors="coerce")
        fold = fold.loc[
            np.isfinite(fold["probability"])
            & np.isfinite(fold["return_r"])
            & np.isfinite(fold["risk_price"])
            & (fold["risk_price"] > 0)
        ].sort_values("timestamp_utc")
        if fold.empty:
            continue

        total_candidates += len(fold)
        total_positive += int(fold[target_column].sum())
        period_rows.append(
            {
                "period": len(period_rows) + 1,
                "start_utc": fold["timestamp_utc"].min().isoformat(),
                "end_utc": fold["timestamp_utc"].max().isoformat(),
                "candidate_count": int(len(fold)),
                "positive_count": int(fold[target_column].sum()),
                "calibration_method": calibration_method,
            }
        )

        for threshold in PROBABILITY_THRESHOLDS:
            selected_indices: list[int] = []
            next_available: pd.Timestamp | None = None
            for index, row in fold.iterrows():
                if float(row["probability"]) < threshold:
                    continue
                if next_available is not None and row["timestamp_utc"] < next_available:
                    continue
                selected_indices.append(index)
                next_available = row["label_end_utc"]

            selected = fold.loc[selected_indices]
            threshold_periods[threshold].append(
                {
                    "period": len(period_rows),
                    "candidate_count": int(len(fold)),
                    "selected_signals": int(len(selected)),
                    "positive_signals": int(selected[target_column].sum()) if not selected.empty else 0,
                    "gross_return_sum_r": float(selected["return_r"].sum()) if not selected.empty else 0.0,
                    "inverse_risk_sum": float((1.0 / selected["risk_price"]).sum()) if not selected.empty else 0.0,
                }
            )

        previous_predictions.extend(
            {
                "label": int(label),
                "probability": float(probability),
                "label_end_utc": label_end,
            }
            for label, probability, label_end in zip(
                validation[target_column].astype(int), raw_probabilities, validation["label_end_utc"]
            )
        )

    if total_candidates == 0:
        return {"status": "insufficient_data", "period_count": 0, "thresholds": []}

    return {
        "status": "ready",
        "method": "purged_expanding_walk_forward",
        "probability_scale": "fold-calibrated when prior matured observations permit",
        "non_overlapping_positions": True,
        "period_count": len(period_rows),
        "evaluated_candidate_count": total_candidates,
        "baseline_positive_count": total_positive,
        "baseline_precision": total_positive / total_candidates,
        "periods": period_rows,
        "thresholds": [
            {"probability_threshold": threshold, "periods": threshold_periods[threshold]}
            for threshold in PROBABILITY_THRESHOLDS
        ],
    }


def train(input_path: Path, output_path: Path, horizon: str) -> dict[str, object]:
    frame = pd.read_csv(input_path)
    target_column = f"target_{horizon}"
    required = REQUIRED_COLUMNS | set(FEATURE_COLUMNS) | {target_column}
    missing = sorted(required - set(frame.columns))
    if missing:
        raise ValueError(f"Dataset is missing required columns: {', '.join(missing)}")
    if len(frame) < MINIMUM_ROWS:
        raise ValueError(f"At least {MINIMUM_ROWS} labeled, matured signal outcomes are required.")
    if not frame["symbol"].eq("XAUUSD").all():
        raise ValueError("The MVP training dataset must contain XAUUSD rows only.")
    if frame["signal_id"].isna().any() or frame["timestamp_utc"].isna().any():
        raise ValueError("Every training row must have a signal ID and UTC timestamp.")
    if frame["signal_id"].duplicated().any():
        raise ValueError("Each matured signal outcome must have exactly one training row per horizon.")
    if not frame["outcome_matured"].map(
        lambda value: value is True or str(value).strip().lower() in {"true", "1"}
    ).all():
        raise ValueError("Training rows must be explicitly marked as matured outcomes.")

    policy_version = "legacy-unspecified"
    policy_sha256 = None
    if "policy_version" in frame:
        if frame["policy_version"].isna().any() or frame["policy_version"].nunique() != 1:
            raise ValueError("A model must be trained on exactly one non-empty signal policy version.")
        policy_version = str(frame["policy_version"].iloc[0])
    if "policy_sha256" in frame:
        if frame["policy_sha256"].isna().any() or frame["policy_sha256"].nunique() != 1:
            raise ValueError("A model must be trained on exactly one signal policy checksum.")
        policy_sha256 = str(frame["policy_sha256"].iloc[0])
    outcome_candle_interval = None
    if "outcome_candle_interval" in frame:
        if frame["outcome_candle_interval"].isna().any() or frame["outcome_candle_interval"].nunique() != 1:
            raise ValueError("A model must be trained on exactly one outcome candle interval.")
        outcome_candle_interval = str(frame["outcome_candle_interval"].iloc[0])
        if horizon == "1h" and outcome_candle_interval != "5min":
            raise ValueError(
                "A 1h model must use M5 outcome candles; prepare the dataset with "
                "--outcome-candles and --outcome-interval 5min."
            )

    frame["timestamp_utc"] = pd.to_datetime(frame["timestamp_utc"], utc=True, errors="raise")
    if "label_end_utc" in frame:
        frame["label_end_utc"] = pd.to_datetime(frame["label_end_utc"], utc=True, errors="raise")
    else:
        # Older prepared files can still be evaluated conservatively by assuming
        # every outcome may consume its full prediction horizon.
        frame["label_end_utc"] = frame["timestamp_utc"] + pd.Timedelta(
            hours={"1h": 1, "24h": 24, "48h": 48}[horizon]
        )
    features = frame.loc[:, FEATURE_COLUMNS].apply(pd.to_numeric, errors="raise")
    if not np.isfinite(features.to_numpy(dtype=float)).all():
        raise ValueError("Feature values must be finite.")

    labels = pd.to_numeric(frame[target_column], errors="raise")
    if not labels.isin([0, 1]).all():
        raise ValueError(f"{target_column} must contain only matured binary outcomes (0 or 1).")
    if "return_r" in frame:
        frame["return_r"] = pd.to_numeric(frame["return_r"], errors="raise")
        if not np.isfinite(frame["return_r"].to_numpy(dtype=float)).all():
            raise ValueError("return_r values must be finite for expected-value training.")
    if "risk_price" in frame:
        frame["risk_price"] = pd.to_numeric(frame["risk_price"], errors="raise")
        risk_prices = frame["risk_price"].to_numpy(dtype=float)
        if not np.isfinite(risk_prices).all() or (risk_prices <= 0).any():
            raise ValueError("risk_price values must be finite and positive for after-cost threshold evaluation.")
    dataset_class_counts = labels.value_counts().reindex([0, 1], fill_value=0)
    if (dataset_class_counts == 0).any():
        raise ValueError(
            f"{target_column} contains only one outcome class "
            f"(class 0: {int(dataset_class_counts[0])}, class 1: {int(dataset_class_counts[1])}); "
            "binary training requires positive and negative outcomes."
        )

    ordered = frame.assign(**{target_column: labels}).sort_values("timestamp_utc")
    split_index = int(len(ordered) * 0.8)
    holdout = ordered.iloc[split_index:]
    if holdout.empty:
        raise ValueError("A chronological holdout period is required.")
    holdout_start = holdout.iloc[0]["timestamp_utc"]
    embargo_hours = PURGE_EMBARGO_HOURS[horizon]
    embargo_start = holdout_start - pd.Timedelta(hours=embargo_hours)
    development = ordered.iloc[:split_index].loc[
        (ordered.iloc[:split_index]["timestamp_utc"] < embargo_start)
        & (ordered.iloc[:split_index]["label_end_utc"] < holdout_start)
    ]
    if len(development) < 4:
        raise ValueError("Too few development rows remain after purging outcomes overlapping the holdout.")
    training = development
    training_class_counts = training[target_column].value_counts().reindex([0, 1], fill_value=0)
    if (training_class_counts == 0).any():
        raise ValueError(
            "The purged chronological training period must contain both outcome classes "
            f"(class 0: {int(training_class_counts[0])}, class 1: {int(training_class_counts[1])}; "
            f"full dataset class 0: {int(dataset_class_counts[0])}, "
            f"class 1: {int(dataset_class_counts[1])}). Add earlier examples of the missing class "
            "or train with a horizon that has both classes."
        )

    classifier = _new_classifier()
    classifier.fit(training.loc[:, FEATURE_COLUMNS], training[target_column].astype(int))
    holdout_features = holdout.loc[:, FEATURE_COLUMNS]
    holdout_labels = holdout[target_column].astype(int)
    raw_holdout_probabilities = classifier.predict_proba(holdout_features)[:, 1]
    calibration_labels, raw_calibration_probabilities = _out_of_fold_probabilities(
        development, target_column, horizon
    )
    threshold_evaluation = _walk_forward_threshold_evaluation(development, target_column, horizon)
    calibrator, calibration_method = _fit_calibrator(
        calibration_labels, raw_calibration_probabilities
    )
    holdout_probabilities = _apply_calibrator(calibrator, calibration_method, raw_holdout_probabilities)
    training_labels = training[target_column].astype(int)
    raw_holdout_brier = float(brier_score_loss(holdout_labels, raw_holdout_probabilities))
    holdout_brier = float(brier_score_loss(holdout_labels, holdout_probabilities))
    raw_holdout_ece = _calibration_error(holdout_labels.to_numpy(), raw_holdout_probabilities)
    holdout_ece = _calibration_error(holdout_labels.to_numpy(), holdout_probabilities)
    reliability_diagram = _reliability_diagram(
        holdout_labels.to_numpy(), raw_holdout_probabilities, holdout_probabilities
    )
    baseline_probability = float(training_labels.mean())
    baseline_probabilities = np.full(len(holdout_labels), baseline_probability)
    baseline_brier = float(brier_score_loss(holdout_labels, baseline_probabilities))
    auc = (
        float(roc_auc_score(holdout_labels, holdout_probabilities))
        if holdout_labels.nunique() == 2
        else None
    )

    return_regressor = None
    holdout_return_mae_r = None
    holdout_return_rmse_r = None
    holdout_return_r2 = None
    holdout_formula_ev_mae_r = None
    holdout_formula_ev_rmse_r = None
    holdout_formula_ev_r2 = None
    holdout_return_baseline_rmse_r = None
    ev_method_selection: dict[str, object] = {"method": None, "rows": 0}
    expected_value_method = None
    outcome_statistics: dict[str, object] = {}
    if "return_r" in frame:
        ev_method_selection = _select_expected_value_method(training, target_column, horizon)
        expected_value_method = ev_method_selection.get("method")
        timestamp_durations = (
            (training["label_end_utc"] - training["timestamp_utc"]).dt.total_seconds() / 3600
        )
        training_labels_for_stats = training[target_column].astype(int)
        for label_value, label_name in ((1, "tp1_first"), (0, "non_tp1")):
            mask = training_labels_for_stats.eq(label_value)
            if mask.any():
                outcome_statistics[label_name] = {
                    "rows": int(mask.sum()),
                    "mean_return_r": float(training.loc[mask, "return_r"].mean()),
                    "mean_duration_hours": float(timestamp_durations.loc[mask].mean()),
                }

        actual_holdout_returns = holdout["return_r"].to_numpy(dtype=float)
        baseline_return = float(training["return_r"].mean())
        holdout_return_baseline_rmse_r = float(
            np.sqrt(mean_squared_error(actual_holdout_returns, np.full(len(holdout), baseline_return)))
        )
        if training["return_r"].nunique() > 1:
            candidate_regressor = _new_return_regressor()
            candidate_regressor.fit(training.loc[:, FEATURE_COLUMNS], training["return_r"])
            predicted_holdout_returns = np.asarray(candidate_regressor.predict(holdout.loc[:, FEATURE_COLUMNS]), dtype=float)
            holdout_return_mae_r = float(mean_absolute_error(actual_holdout_returns, predicted_holdout_returns))
            holdout_return_rmse_r = float(np.sqrt(mean_squared_error(actual_holdout_returns, predicted_holdout_returns)))
            holdout_return_r2 = float(r2_score(actual_holdout_returns, predicted_holdout_returns))
            if expected_value_method == "return_r_regression":
                return_regressor = candidate_regressor

        positive_statistics = outcome_statistics.get("tp1_first")
        non_tp1_statistics = outcome_statistics.get("non_tp1")
        if positive_statistics and non_tp1_statistics:
            mean_positive_return_r = float(positive_statistics["mean_return_r"])
            mean_non_tp1_return_r = float(non_tp1_statistics["mean_return_r"])
            holdout_probabilities_array = np.asarray(holdout_probabilities, dtype=float)
            formula_holdout_returns = (
                holdout_probabilities_array * mean_positive_return_r
                + (1 - holdout_probabilities_array) * mean_non_tp1_return_r
            )
            holdout_formula_ev_mae_r = float(mean_absolute_error(actual_holdout_returns, formula_holdout_returns))
            holdout_formula_ev_rmse_r = float(np.sqrt(mean_squared_error(actual_holdout_returns, formula_holdout_returns)))
            holdout_formula_ev_r2 = float(r2_score(actual_holdout_returns, formula_holdout_returns))

    training_atr = pd.to_numeric(training["atr_14"], errors="raise")
    volatility_low_cutoff = float(training_atr.quantile(0.25))
    volatility_high_cutoff = float(training_atr.quantile(0.75))
    volatility = pd.to_numeric(ordered["atr_14"], errors="raise")
    volatility_regimes = pd.Series("normal", index=ordered.index, dtype="object")
    volatility_regimes.loc[volatility <= volatility_low_cutoff] = "low"
    volatility_regimes.loc[volatility >= volatility_high_cutoff] = "high"
    hours = ordered["timestamp_utc"].dt.hour
    sessions = pd.Series("rollover", index=ordered.index, dtype="object")
    sessions.loc[hours < 8] = "asian"
    sessions.loc[(hours >= 8) & (hours < 13)] = "london"
    sessions.loc[(hours >= 13) & (hours < 21)] = "new_york"
    directions = ordered["signal_id"].astype(str).str.rsplit("-", n=1).str[-1].str.upper()
    directions = directions.map({"BUY": "bullish", "SELL": "bearish"}).fillna("unknown")
    trend = pd.to_numeric(ordered["regime_trending"], errors="raise")
    targets = ordered[target_column].astype(int)
    coverage = {
        "time_range_utc": {
            "start": ordered["timestamp_utc"].min().isoformat(),
            "end": ordered["timestamp_utc"].max().isoformat(),
        },
        "years": {
            str(year): int(count)
            for year, count in ordered.groupby(ordered["timestamp_utc"].dt.year, sort=True).size().items()
        },
        "months": {
            str(month): int(count)
            for month, count in ordered.groupby(ordered["timestamp_utc"].dt.strftime("%Y-%m"), sort=True)
            .size()
            .items()
        },
        "sessions_utc_approx": {
            str(session): int(count)
            for session, count in sessions.value_counts().sort_index().items()
        },
        "direction": {
            str(direction): int(count)
            for direction, count in directions.value_counts().sort_index().items()
        },
        "volatility_regime_by_training_atr_quartiles": {
            "low_cutoff": volatility_low_cutoff,
            "high_cutoff": volatility_high_cutoff,
            "counts": {
                str(regime): int(count)
                for regime, count in volatility_regimes.value_counts().sort_index().items()
            },
        },
        "trend_regime": {
            "trending": int((trend >= 0.5).sum()),
            "ranging": int((trend < 0.5).sum()),
        },
        "outcomes": {
            "positive": int(targets.sum()),
            "negative": int(len(targets) - targets.sum()),
        },
        "outcomes_by_direction": {
            str(direction): {
                "positive": int(targets.loc[directions.eq(direction)].sum()),
                "negative": int(
                    directions.eq(direction).sum() - targets.loc[directions.eq(direction)].sum()
                ),
            }
            for direction in ("bullish", "bearish", "unknown")
            if directions.eq(direction).any()
        },
    }

    dataset_digest = hashlib.sha256(input_path.read_bytes()).hexdigest()
    digest = dataset_digest[:12]
    trained_at = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    artifact = {
        "schema_version": MODEL_SCHEMA_VERSION,
        "feature_columns": list(FEATURE_COLUMNS),
        "horizon": horizon,
        "policy_version": policy_version,
        "policy_sha256": policy_sha256,
        "outcome_candle_interval": outcome_candle_interval,
        "model_version": f"lgbm-{horizon}-{trained_at}-{digest}",
        "trained_at_utc": datetime.now(timezone.utc).isoformat(),
        "training_rows": len(training),
        "dataset_positive_rows": int(dataset_class_counts[1]),
        "dataset_negative_rows": int(dataset_class_counts[0]),
        "purge_embargo_hours": embargo_hours,
        "holdout_start_utc": holdout_start.isoformat(),
        "calibration_rows": len(calibration_labels),
        "holdout_rows": len(holdout),
        "training_positive_rate": baseline_probability,
        "holdout_positive_rate": float(holdout_labels.mean()),
        "holdout_auc": auc,
        "calibration_method": calibration_method,
        "is_calibrated": calibrator is not None,
        "raw_holdout_brier_score": raw_holdout_brier,
        "holdout_brier_score": holdout_brier,
        "raw_holdout_expected_calibration_error": raw_holdout_ece,
        "holdout_expected_calibration_error": holdout_ece,
        "baseline_brier_score": baseline_brier,
        "dataset_sha256": dataset_digest,
        "dataset_path": str(input_path),
        "positive_outcome": (
            "TP1 reached before stop loss within the horizon; same-bar entry/exit or TP/SL collisions "
            "and horizon expiry are negative"
        ),
        "classifier": classifier,
        "return_regressor": return_regressor,
        "expected_value_target": (
            "Direction-adjusted realized R to TP1/SL or horizon close; gross of spread, fees and slippage."
            if expected_value_method is not None
            else None
        ),
        "expected_value_method": expected_value_method,
        "expected_value_selection": ev_method_selection,
        "expected_value_holdout_rmse_r": (
            holdout_return_rmse_r if expected_value_method == "return_r_regression"
            else holdout_formula_ev_rmse_r if expected_value_method == "probability_class_means"
            else None
        ),
        "holdout_return_baseline_rmse_r": holdout_return_baseline_rmse_r,
        "outcome_statistics": outcome_statistics,
        "calibrator": calibrator,
        "threshold_evaluation": threshold_evaluation,
    }

    report = {
        "model_version": artifact["model_version"],
        "schema_version": MODEL_SCHEMA_VERSION,
        "horizon": horizon,
        "policy_version": policy_version,
        "policy_sha256": policy_sha256,
        "outcome_candle_interval": outcome_candle_interval,
        "dataset_sha256": dataset_digest,
        "dataset_rows": len(ordered),
        "dataset_positive_rows": int(dataset_class_counts[1]),
        "dataset_negative_rows": int(dataset_class_counts[0]),
        "training_rows_after_purge": len(training),
        "calibration_rows": len(calibration_labels),
        "holdout_rows": len(holdout),
        "purge_embargo_hours": embargo_hours,
        "holdout_start_utc": holdout_start.isoformat(),
        "last_training_timestamp_utc": training["timestamp_utc"].max().isoformat(),
        "training_to_holdout_start_gap_hours": (
            holdout_start - training["timestamp_utc"].max()
        ).total_seconds() / 3600,
        "dataset_coverage": coverage,
        "training_positive_rate": baseline_probability,
        "holdout_positive_rate": float(holdout_labels.mean()),
        "holdout_auc": auc,
        "expected_value_target": artifact["expected_value_target"],
        "expected_value_method": expected_value_method,
        "expected_value_selection": ev_method_selection,
        "outcome_statistics": outcome_statistics,
        "holdout_return_mae_r": holdout_return_mae_r,
        "holdout_return_rmse_r": holdout_return_rmse_r,
        "holdout_return_r2": holdout_return_r2,
        "holdout_return_baseline_rmse_r": holdout_return_baseline_rmse_r,
        "holdout_formula_ev_mae_r": holdout_formula_ev_mae_r,
        "holdout_formula_ev_rmse_r": holdout_formula_ev_rmse_r,
        "holdout_formula_ev_r2": holdout_formula_ev_r2,
        "expected_value_holdout_mae_r": (
            holdout_return_mae_r if expected_value_method == "return_r_regression"
            else holdout_formula_ev_mae_r if expected_value_method == "probability_class_means"
            else None
        ),
        "expected_value_holdout_rmse_r": (
            holdout_return_rmse_r if expected_value_method == "return_r_regression"
            else holdout_formula_ev_rmse_r if expected_value_method == "probability_class_means"
            else None
        ),
        "expected_value_holdout_r2": (
            holdout_return_r2 if expected_value_method == "return_r_regression"
            else holdout_formula_ev_r2 if expected_value_method == "probability_class_means"
            else None
        ),
        "calibration_method": calibration_method,
        "is_calibrated": calibrator is not None,
        "raw_holdout_brier_score": raw_holdout_brier,
        "holdout_brier_score": holdout_brier,
        "raw_holdout_expected_calibration_error": raw_holdout_ece,
        "holdout_expected_calibration_error": holdout_ece,
        "baseline_brier_score": baseline_brier,
        "beats_prevalence_baseline_brier": holdout_brier < baseline_brier,
        "reliability_diagram": reliability_diagram,
        "threshold_evaluation": threshold_evaluation,
        "positive_outcome": artifact["positive_outcome"],
        "approval_status": "candidate_requires_review",
        "artifact": str(output_path),
    }

    output_path.parent.mkdir(parents=True, exist_ok=True)
    temporary_path = output_path.with_suffix(output_path.suffix + ".tmp")
    joblib.dump(artifact, temporary_path)
    os.replace(temporary_path, output_path)
    report_path = output_path.with_suffix(output_path.suffix + ".report.json")
    temporary_report = report_path.with_suffix(report_path.suffix + ".tmp")
    temporary_report.write_text(json.dumps(report, indent=2), encoding="utf-8")
    os.replace(temporary_report, report_path)

    return {
        "model_version": artifact["model_version"],
        "training_rows": len(training),
        "calibration_rows": len(calibration_labels),
        "holdout_rows": len(holdout),
        "holdout_auc": auc,
        "holdout_return_mae_r": holdout_return_mae_r,
        "holdout_return_rmse_r": holdout_return_rmse_r,
        "holdout_return_r2": holdout_return_r2,
        "holdout_return_baseline_rmse_r": holdout_return_baseline_rmse_r,
        "holdout_formula_ev_mae_r": holdout_formula_ev_mae_r,
        "holdout_formula_ev_rmse_r": holdout_formula_ev_rmse_r,
        "holdout_formula_ev_r2": holdout_formula_ev_r2,
        "expected_value_holdout_mae_r": report["expected_value_holdout_mae_r"],
        "expected_value_holdout_rmse_r": report["expected_value_holdout_rmse_r"],
        "expected_value_holdout_r2": report["expected_value_holdout_r2"],
        "expected_value_method": expected_value_method,
        "calibration_method": calibration_method,
        "is_calibrated": calibrator is not None,
        "raw_holdout_brier_score": raw_holdout_brier,
        "holdout_brier_score": holdout_brier,
        "raw_holdout_expected_calibration_error": raw_holdout_ece,
        "holdout_expected_calibration_error": holdout_ece,
        "baseline_brier_score": baseline_brier,
        "beats_prevalence_baseline_brier": report["beats_prevalence_baseline_brier"],
        "threshold_evaluation": threshold_evaluation,
        "artifact": str(output_path),
        "report": str(report_path),
    }


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Train the XAUUSD LightGBM baseline from matured, outcome-labeled signals."
    )
    parser.add_argument("--input", type=Path, required=True, help="Prepared CSV dataset.")
    parser.add_argument("--output", type=Path, required=True, help="Output joblib artifact path.")
    parser.add_argument("--horizon", choices=("1h", "24h", "48h"), required=True)
    args = parser.parse_args()

    result = train(args.input, args.output, args.horizon)
    for key, value in result.items():
        print(f"{key}: {value}")


if __name__ == "__main__":
    main()
