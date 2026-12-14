"""Build matured, direction-conditioned training rows from real XAUUSD OHLC candles
and versioned signal candidates produced by the signal/risk engine.

This module deliberately does not invent signal candidates or load demo fixtures.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from pathlib import Path

import numpy as np
import pandas as pd

from app import FEATURE_COLUMNS
from feature_engineering import add_grouped_features, directional_feature_values

HORIZON_HOURS = {"1h": 1, "24h": 24, "48h": 48}
CANDLE_INTERVALS = {
    "1min": pd.Timedelta(minutes=1),
    "5min": pd.Timedelta(minutes=5),
    "15min": pd.Timedelta(minutes=15),
    "30min": pd.Timedelta(minutes=30),
    "1h": pd.Timedelta(hours=1),
    "4h": pd.Timedelta(hours=4),
    "1d": pd.Timedelta(days=1),
}
CANDLE_COLUMNS = {"timestamp_utc", "open", "high", "low", "close"}
CANDIDATE_COLUMNS = {
    "signal_id",
    "symbol",
    "timestamp_utc",
    "direction",
    "entry_low",
    "entry_high",
    "stop_loss",
    "tp1",
    "support_distance_atr",
    "resistance_distance_atr",
    "policy_version",
    "policy_sha256",
}


@dataclass(frozen=True)
class LabelResolution:
    target: int
    label_end: pd.Timestamp
    outcome_class: str
    ambiguous_same_bar: bool
    return_r: float


def _read_candles(path: Path) -> pd.DataFrame:
    frame = pd.read_csv(path)
    missing = sorted(CANDLE_COLUMNS - set(frame.columns))
    if missing:
        raise ValueError(f"Candle file is missing required columns: {', '.join(missing)}")
    if "symbol" in frame and not frame["symbol"].eq("XAUUSD").all():
        raise ValueError("The MVP candle file must contain XAUUSD rows only.")

    frame["timestamp_utc"] = pd.to_datetime(frame["timestamp_utc"], utc=True, errors="raise")
    for column in ("open", "high", "low", "close"):
        frame[column] = pd.to_numeric(frame[column], errors="raise")
    if not np.isfinite(frame[["open", "high", "low", "close"]].to_numpy(dtype=float)).all():
        raise ValueError("OHLC values must be finite.")
    if (frame["low"] > frame[["open", "close"]].min(axis=1)).any() or (
        frame["high"] < frame[["open", "close"]].max(axis=1)
    ).any() or (frame["low"] > frame["high"]).any():
        raise ValueError("Candle OHLC values are inconsistent.")
    if frame["timestamp_utc"].duplicated().any():
        raise ValueError("Candle timestamps must be unique.")

    return frame.sort_values("timestamp_utc").reset_index(drop=True)


def _add_features(
    candles: pd.DataFrame,
    interval: str = "1h",
    include_grouped_features: bool = True,
) -> pd.DataFrame:
    result = candles.copy()
    close = result["close"]
    high = result["high"]
    low = result["low"]

    ema20 = close.ewm(span=20, adjust=False, min_periods=20).mean()
    ema50 = close.ewm(span=50, adjust=False, min_periods=50).mean()
    ema12 = close.ewm(span=12, adjust=False, min_periods=12).mean()
    ema26 = close.ewm(span=26, adjust=False, min_periods=26).mean()

    change = close.diff()
    average_gain = change.clip(lower=0).ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()
    average_loss = (-change.clip(upper=0)).ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()
    relative_strength = average_gain / average_loss.replace(0, np.nan)
    rsi = 100 - (100 / (1 + relative_strength))
    rsi = rsi.mask((average_loss == 0) & (average_gain > 0), 100)
    rsi = rsi.mask((average_loss == 0) & (average_gain == 0), 50)

    previous_close = close.shift(1)
    true_range = pd.concat(
        [(high - low), (high - previous_close).abs(), (low - previous_close).abs()], axis=1
    ).max(axis=1)
    atr = true_range.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()

    upward_move = high.diff()
    downward_move = -low.diff()
    plus_dm = upward_move.where((upward_move > downward_move) & (upward_move > 0), 0.0)
    minus_dm = downward_move.where((downward_move > upward_move) & (downward_move > 0), 0.0)
    smoothed_tr = true_range.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()
    plus_di = 100 * plus_dm.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean() / smoothed_tr
    minus_di = 100 * minus_dm.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean() / smoothed_tr
    di_sum = (plus_di + minus_di).replace(0, np.nan)
    dx = 100 * (plus_di - minus_di).abs() / di_sum
    adx = dx.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()

    valid_atr = atr.replace(0, np.nan)
    result["_ema_spread_atr"] = (ema20 - ema50) / valid_atr
    result["_rsi"] = rsi
    result["_macd_atr"] = (ema12 - ema26) / valid_atr
    result["_atr"] = atr
    result["_adx"] = adx
    result["_regime_trending"] = (adx >= 25).astype(float)
    if not include_grouped_features:
        return result
    return add_grouped_features(result, CANDLE_INTERVALS[interval])


def _direction_code(value: object) -> int:
    normalized = str(value).strip().upper()
    if normalized in {"BUY", "BUY BELOW", "1", "+1"}:
        return 1
    if normalized in {"SELL", "SELL BELOW", "-1"}:
        return -1
    raise ValueError(f"Unsupported scenario direction: {value!r}")


def _features_for(candidate: pd.Series, candle: pd.Series, direction: int) -> dict[str, float]:
    support_distance = float(candidate["support_distance_atr"])
    resistance_distance = float(candidate["resistance_distance_atr"])
    if direction == -1:
        support_distance, resistance_distance = resistance_distance, support_distance
    return {
        "ema_20_50_spread": float(candle["_ema_spread_atr"]) * direction,
        "rsi_14": float(candle["_rsi"] if direction == 1 else 100 - candle["_rsi"]),
        "macd": float(candle["_macd_atr"]) * direction,
        "atr_14": float(candle["_atr"]),
        "adx_14": float(candle["_adx"]),
        "support_distance_atr": support_distance,
        "resistance_distance_atr": resistance_distance,
        "regime_trending": float(candle["_regime_trending"]),
        **directional_feature_values(candle, direction),
    }


def _validate_candidate(candidate: pd.Series, direction: int) -> None:
    entry_low = float(candidate["entry_low"])
    entry_high = float(candidate["entry_high"])
    stop = float(candidate["stop_loss"])
    target = float(candidate["tp1"])
    support_distance = float(candidate["support_distance_atr"])
    resistance_distance = float(candidate["resistance_distance_atr"])
    if not all(np.isfinite([entry_low, entry_high, stop, target, support_distance, resistance_distance])) or entry_low > entry_high:
        raise ValueError(f"Candidate {candidate['signal_id']} has invalid entry or price levels.")
    if support_distance < 0 or resistance_distance < 0:
        raise ValueError(f"Candidate {candidate['signal_id']} has invalid support/resistance distances.")
    if direction == 1 and not stop < entry_low <= entry_high < target:
        raise ValueError(f"BUY candidate {candidate['signal_id']} must have SL < entry zone < TP1.")
    if direction == -1 and not target < entry_low <= entry_high < stop:
        raise ValueError(f"SELL candidate {candidate['signal_id']} must have TP1 < entry zone < SL.")


def _label_candidate(
    candidate: pd.Series,
    future: pd.DataFrame,
    direction: int,
    horizon_end: pd.Timestamp,
    label_scheme: str = "binary",
) -> LabelResolution | None:
    """Resolve a matured entry as binary TP1 success or a signed triple-barrier outcome."""
    entry_low = float(candidate["entry_low"])
    entry_high = float(candidate["entry_high"])
    entry = (entry_low + entry_high) / 2
    stop = float(candidate["stop_loss"])
    target = float(candidate["tp1"])
    risk = abs(entry - stop)

    def result(
        outcome: str,
        label_end: pd.Timestamp,
        *,
        ambiguous: bool = False,
        return_r: float | None = None,
    ) -> LabelResolution:
        if label_scheme == "triple-barrier":
            target_value = {"tp1": 1, "stop_loss": -1, "timeout": 0, "ambiguous": -1}[outcome]
        else:
            target_value = int(outcome == "tp1")
        resolved_return_r = (
            (-1.0 if ambiguous else 0.0) if return_r is None else return_r
        )
        return LabelResolution(
            target=target_value,
            label_end=label_end,
            outcome_class=outcome,
            ambiguous_same_bar=ambiguous,
            return_r=float(resolved_return_r),
        )

    entered = False
    in_horizon = future.loc[future["timestamp_utc"] <= horizon_end]
    for candle in in_horizon.itertuples(index=False):
        if not entered:
            entered = candle.low <= entry_high and candle.high >= entry_low
            # The OHLC bar cannot show whether entry, target, or stop came first.
            if entered:
                hit_stop = candle.low <= stop if direction == 1 else candle.high >= stop
                hit_target = candle.high >= target if direction == 1 else candle.low <= target
                if hit_stop or hit_target:
                    return result("ambiguous", candle.bar_close_utc, ambiguous=True)
            continue

        hit_stop = candle.low <= stop if direction == 1 else candle.high >= stop
        hit_target = candle.high >= target if direction == 1 else candle.low <= target
        if hit_stop and hit_target:
            return result("ambiguous", candle.bar_close_utc, ambiguous=True)
        if hit_stop:
            return result("stop_loss", candle.bar_close_utc, return_r=-1.0)
        if hit_target:
            reward_r = direction * (target - entry) / risk
            return result("tp1", candle.bar_close_utc, return_r=reward_r)

    if not entered:
        return None
    if future.empty or future["bar_close_utc"].max() < horizon_end:
        return None
    last_close = float(in_horizon.iloc[-1]["close"])
    return result("timeout", horizon_end, return_r=direction * (last_close - entry) / risk)


def prepare_dataset(
    candles_path: Path,
    candidates_path: Path,
    output_path: Path,
    horizon: str,
    interval: str,
    outcome_candles_path: Path | None = None,
    outcome_interval: str | None = None,
    ambiguous_policy: str = "negative",
    label_scheme: str = "binary",
) -> dict[str, object]:
    if horizon not in HORIZON_HOURS:
        raise ValueError(f"Unsupported horizon: {horizon}")
    if interval not in CANDLE_INTERVALS:
        raise ValueError(f"Unsupported candle interval: {interval}")
    if ambiguous_policy not in {"negative", "remove"}:
        raise ValueError("ambiguous_policy must be 'negative' or 'remove'.")
    if label_scheme not in {"binary", "triple-barrier"}:
        raise ValueError("label_scheme must be 'binary' or 'triple-barrier'.")
    candles = _add_features(_read_candles(candles_path), interval)
    candles["bar_close_utc"] = candles["timestamp_utc"] + CANDLE_INTERVALS[interval]
    if (outcome_candles_path is None) != (outcome_interval is None):
        raise ValueError("--outcome-candles and --outcome-interval must be provided together.")
    resolved_outcome_interval = outcome_interval or interval
    if resolved_outcome_interval not in CANDLE_INTERVALS:
        raise ValueError(f"Unsupported outcome candle interval: {resolved_outcome_interval}")
    outcome_candles = candles if outcome_candles_path is None else _read_candles(outcome_candles_path)
    if outcome_candles is not candles:
        if outcome_candles.empty:
            raise ValueError("Outcome candle history must contain at least one OHLC row.")
        outcome_candles = outcome_candles.copy()
        outcome_candles["bar_close_utc"] = (
            outcome_candles["timestamp_utc"] + CANDLE_INTERVALS[resolved_outcome_interval]
        )
    candidates = pd.read_csv(candidates_path)
    missing = sorted(CANDIDATE_COLUMNS - set(candidates.columns))
    if missing:
        raise ValueError(f"Candidate file is missing required columns: {', '.join(missing)}")
    if candidates["signal_id"].isna().any() or candidates["signal_id"].duplicated().any():
        raise ValueError("Candidate signal_id values must be present and unique.")
    if not candidates["symbol"].eq("XAUUSD").all():
        raise ValueError("The MVP candidate file must contain XAUUSD rows only.")
    if candidates["policy_version"].isna().any() or candidates["policy_sha256"].isna().any():
        raise ValueError("Every candidate must record the signal policy version and checksum.")
    if candidates["policy_version"].nunique() != 1 or candidates["policy_sha256"].nunique() != 1:
        raise ValueError("A training dataset must use exactly one signal policy version and checksum.")
    policy_hash = str(candidates["policy_sha256"].iloc[0])
    if len(policy_hash) != 64 or any(character not in "0123456789abcdef" for character in policy_hash):
        raise ValueError("policy_sha256 must be a lowercase SHA-256 hex digest.")
    candidates["timestamp_utc"] = pd.to_datetime(candidates["timestamp_utc"], utc=True, errors="raise")
    for column in (
        "entry_low",
        "entry_high",
        "stop_loss",
        "tp1",
        "support_distance_atr",
        "resistance_distance_atr",
    ):
        candidates[column] = pd.to_numeric(candidates[column], errors="raise")
    candidates = candidates.sort_values("timestamp_utc").reset_index(drop=True)

    candle_close_times = candles["bar_close_utc"].to_numpy(dtype="datetime64[ns]")
    horizon_delta = pd.Timedelta(hours=HORIZON_HOURS[horizon])
    rows: list[dict[str, object]] = []
    skipped_no_features = 0
    skipped_unmatured = 0
    skipped_untriggered = 0
    skipped_ambiguous = 0

    for _, candidate in candidates.iterrows():
        direction = _direction_code(candidate["direction"])
        _validate_candidate(candidate, direction)
        timestamp = candidate["timestamp_utc"]
        if timestamp < outcome_candles["timestamp_utc"].iloc[0]:
            skipped_unmatured += 1
            continue
        candle_index = int(
            np.searchsorted(candle_close_times, timestamp.to_datetime64(), side="right") - 1
        )
        if candle_index < 0:
            skipped_no_features += 1
            continue
        feature_candle = candles.iloc[candle_index]
        feature_values = _features_for(candidate, feature_candle, direction)
        if not np.isfinite(np.asarray(list(feature_values.values()), dtype=float)).all():
            skipped_no_features += 1
            continue

        horizon_end = timestamp + horizon_delta
        future = outcome_candles.loc[
            (outcome_candles["timestamp_utc"] >= timestamp)
            & (outcome_candles["bar_close_utc"] <= horizon_end)
        ]
        labeled = _label_candidate(candidate, future, direction, horizon_end, label_scheme)
        if labeled is None:
            if future.empty or future["bar_close_utc"].max() < horizon_end:
                skipped_unmatured += 1
            else:
                skipped_untriggered += 1
            continue

        if labeled.ambiguous_same_bar and ambiguous_policy == "remove":
            skipped_ambiguous += 1
            continue

        row: dict[str, object] = {
            "symbol": "XAUUSD",
            "signal_id": str(candidate["signal_id"]),
            "timestamp_utc": timestamp.isoformat(),
            "label_end_utc": labeled.label_end.isoformat(),
            "outcome_matured": True,
            "label_scheme": label_scheme,
            "outcome_class": labeled.outcome_class,
            "ambiguous_same_bar": labeled.ambiguous_same_bar,
            "return_r": labeled.return_r,
            "risk_price": abs((float(candidate["entry_low"]) + float(candidate["entry_high"])) / 2 - float(candidate["stop_loss"])),
            "atr_14": float(feature_candle["_atr"]),
            "regime_trending": float(feature_candle["_regime_trending"]),
            "policy_version": str(candidate["policy_version"]),
            "policy_sha256": str(candidate["policy_sha256"]),
            "outcome_candle_interval": resolved_outcome_interval,
            **feature_values,
            f"target_{horizon}": labeled.target,
        }
        rows.append(row)

    columns = [
        "symbol",
        "signal_id",
        "timestamp_utc",
        "label_end_utc",
        "outcome_matured",
        "label_scheme",
        "outcome_class",
        "ambiguous_same_bar",
        "return_r",
        "risk_price",
        "atr_14",
        "regime_trending",
        "policy_version",
        "policy_sha256",
        "outcome_candle_interval",
        *FEATURE_COLUMNS,
        f"target_{horizon}",
    ]
    output = pd.DataFrame(rows, columns=columns)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output.to_csv(output_path, index=False)
    return {
        "horizon": horizon,
        "candle_interval": interval,
        "outcome_candle_interval": resolved_outcome_interval,
        "candidate_rows": len(candidates),
        "labeled_rows": len(output),
        "positive_rows": int(output[f"target_{horizon}"].eq(1).sum()) if not output.empty else 0,
        "negative_rows": int(output[f"target_{horizon}"].eq(0 if label_scheme == "binary" else -1).sum()) if not output.empty else 0,
        "neutral_rows": int(output[f"target_{horizon}"].eq(0).sum()) if not output.empty and label_scheme == "triple-barrier" else 0,
        "ambiguous_rows": int(output["ambiguous_same_bar"].sum()) if not output.empty else 0,
        "skipped_ambiguous": skipped_ambiguous,
        "label_scheme": label_scheme,
        "ambiguous_policy": ambiguous_policy,
        "skipped_no_features": skipped_no_features,
        "skipped_unmatured": skipped_unmatured,
        "skipped_untriggered": skipped_untriggered,
        "dataset": str(output_path),
    }


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Prepare matured TP1-before-SL labels from real XAUUSD candles and signal candidates."
    )
    parser.add_argument("--candles", type=Path, required=True, help="Real OHLC candle CSV.")
    parser.add_argument("--candidates", type=Path, required=True, help="Versioned signal candidate CSV.")
    parser.add_argument("--output", type=Path, required=True, help="Prepared dataset CSV.")
    parser.add_argument("--horizon", choices=tuple(HORIZON_HOURS), required=True)
    parser.add_argument("--interval", choices=tuple(CANDLE_INTERVALS), default="1h")
    parser.add_argument(
        "--outcome-candles",
        type=Path,
        help="Optional finer OHLC history used only to resolve entry, stop, and target order.",
    )
    parser.add_argument(
        "--outcome-interval",
        choices=tuple(CANDLE_INTERVALS),
        help="Candle interval for --outcome-candles (for example, 5min for a 1h horizon).",
    )
    parser.add_argument(
        "--ambiguous-policy",
        choices=("negative", "remove"),
        default="negative",
        help="Treat same-candle entry/exit or TP/SL collisions as a loss, or omit them.",
    )
    parser.add_argument(
        "--label-scheme",
        choices=("binary", "triple-barrier"),
        default="binary",
        help="Use target 0/1 or triple-barrier target -1/0/+1.",
    )
    args = parser.parse_args()
    for key, value in prepare_dataset(
        args.candles,
        args.candidates,
        args.output,
        args.horizon,
        args.interval,
        args.outcome_candles,
        args.outcome_interval,
        args.ambiguous_policy,
        args.label_scheme,
    ).items():
        print(f"{key}: {value}")


if __name__ == "__main__":
    main()
