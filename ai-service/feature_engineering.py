"""Causal, grouped XAUUSD market features for training and live inference.

All prices are interpreted as UTC candle opens. Higher-timeframe values become
available only at the end of their UTC bucket and are joined backwards to the
signal time, so an unfinished H4/D1 candle can never enter a feature row.
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from functools import lru_cache
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError

import numpy as np
import pandas as pd

FEATURE_GROUPS: dict[str, tuple[str, ...]] = {
    "volatility": (
        "atr_1h",
        "atr_4h",
        "atr_d1",
        "atr_d1_percentile_60d",
        "range_vs_mean_20",
        "realized_volatility_24h",
        "volatility_ratio_6h_24h",
        "distance_to_day_high_atr",
        "distance_to_day_low_atr",
        "distance_to_week_high_atr",
        "distance_to_week_low_atr",
    ),
    "trend_and_structure": (
        "ema20_slope_atr",
        "distance_to_ema20_atr",
        "distance_to_ema50_atr",
        "distance_to_ema200_atr",
        "adx_1h",
        "adx_4h",
        "adx_d1",
        "swing_structure",
        "swing_breakout",
        "swing_rejection",
        "trend_alignment",
        "distance_to_last_swing_atr",
        "distance_to_swing_high_atr",
        "distance_to_swing_low_atr",
    ),
    "momentum": (
        "return_1h",
        "return_4h",
        "return_12h",
        "return_24h",
        "return_48h",
        "rsi_slope_3h",
        "macd_histogram_atr",
        "macd_histogram_change_atr",
        "bull_bear_streak_8",
    ),
    "candles_and_price_action": (
        "body_range_ratio",
        "upper_wick_ratio",
        "lower_wick_ratio",
        "gap_atr",
        "displacement_atr",
        "engulfing_direction",
        "rejection_wick_direction",
        "close_position",
        "range_expansion_after_consolidation",
    ),
    "time_context": (
        "hour_sin",
        "hour_cos",
        "weekday_sin",
        "weekday_cos",
        "session_asia",
        "session_london",
        "session_new_york",
        "session_overlap",
        "london_open_hour",
        "london_close_hour",
        "new_york_open_hour",
        "new_york_close_hour",
        "low_liquidity_period",
    ),
}

FEATURE_COLUMNS = tuple(column for group in FEATURE_GROUPS.values() for column in group)

_DIRECTIONAL = {
    "ema20_slope_atr",
    "distance_to_ema20_atr",
    "distance_to_ema50_atr",
    "distance_to_ema200_atr",
    "swing_structure",
    "swing_breakout",
    "swing_rejection",
    "trend_alignment",
    "distance_to_last_swing_atr",
    "return_1h",
    "return_4h",
    "return_12h",
    "return_24h",
    "return_48h",
    "rsi_slope_3h",
    "macd_histogram_atr",
    "macd_histogram_change_atr",
    "bull_bear_streak_8",
    "gap_atr",
    "displacement_atr",
    "engulfing_direction",
    "rejection_wick_direction",
}


def directional_feature_values(row: pd.Series, direction: int) -> dict[str, float]:
    """Orient price-action features to a candidate while keeping volatility/time raw."""
    values = {name: float(row[f"_market_{name}"]) for name in FEATURE_COLUMNS}
    sign = 1 if direction >= 0 else -1
    for name in _DIRECTIONAL:
        values[name] *= sign
    if sign < 0:
        values["distance_to_day_high_atr"], values["distance_to_day_low_atr"] = (
            -values["distance_to_day_low_atr"],
            -values["distance_to_day_high_atr"],
        )
        values["distance_to_week_high_atr"], values["distance_to_week_low_atr"] = (
            -values["distance_to_week_low_atr"],
            -values["distance_to_week_high_atr"],
        )
        values["distance_to_swing_high_atr"], values["distance_to_swing_low_atr"] = (
            -values["distance_to_swing_low_atr"],
            -values["distance_to_swing_high_atr"],
        )
        values["upper_wick_ratio"], values["lower_wick_ratio"] = (
            values["lower_wick_ratio"],
            values["upper_wick_ratio"],
        )
        values["close_position"] = 1.0 - values["close_position"]
    return values


def add_grouped_features(candles: pd.DataFrame, interval: pd.Timedelta) -> pd.DataFrame:
    """Add finite-or-NaN raw features; callers must drop rows until the set is ready."""
    if interval > pd.Timedelta(hours=1) or pd.Timedelta(hours=1) % interval != pd.Timedelta(0):
        raise ValueError("Grouped XAUUSD features require candles at H1 resolution or finer.")
    result = candles.copy().sort_values("timestamp_utc").reset_index(drop=True)
    result["bar_close_utc"] = result["timestamp_utc"] + interval
    result = _add_candle_features(result, interval)

    hourly = _hourly_bars(candles, interval)
    hourly = _add_indicators(hourly)
    hourly["available_at_utc"] = hourly["timestamp_utc"] + pd.Timedelta(hours=1)

    four_hour = _add_indicators(_resample(hourly, "4h"))
    four_hour["available_at_utc"] = four_hour["timestamp_utc"] + pd.Timedelta(hours=4)
    daily = _add_indicators(_resample(hourly, "1D"))
    daily["available_at_utc"] = daily["timestamp_utc"] + pd.Timedelta(days=1)
    daily["atr_percentile"] = daily["atr"].rolling(61, min_periods=21).apply(
        _last_value_percentile, raw=True
    )

    hourly_source = hourly.copy()
    hourly_source["available_at_utc"] = hourly_source["timestamp_utc"] + pd.Timedelta(hours=1)
    _merge_available_features(result, hourly_source, "hourly", {
        "atr": "atr",
        "adx": "adx",
        "ema20": "ema20",
        "ema50": "ema50",
        "ema200": "ema200",
        "ema20_slope": "ema20_slope",
        "rsi": "rsi",
        "rsi_slope_3h": "rsi_slope_3h",
        "macd_histogram": "macd_histogram",
        "macd_histogram_change": "macd_histogram_change",
        "trend": "trend",
        **{f"return_{hours}h": f"return_{hours}h" for hours in (1, 4, 12, 24, 48)},
        "realized_volatility_24h": "realized_volatility_24h",
        "volatility_ratio_6h_24h": "volatility_ratio_6h_24h",
        "bull_bear_streak_8": "bull_bear_streak_8",
        "swing_structure": "swing_structure",
        "swing_breakout": "swing_breakout",
        "swing_rejection": "swing_rejection",
        "distance_to_last_swing_atr": "distance_to_last_swing_atr",
        "distance_to_swing_high_atr": "distance_to_swing_high_atr",
        "distance_to_swing_low_atr": "distance_to_swing_low_atr",
    })
    _merge_available_features(result, four_hour, "4h", {"atr": "atr", "adx": "adx", "trend": "trend"})
    _merge_available_features(result, daily, "daily", {
        "atr": "atr",
        "adx": "adx",
        "trend": "trend",
        "atr_percentile": "atr_percentile",
    })

    result["_market_ema20_slope_atr"] = result["_hourly_ema20_slope"]
    for period in (20, 50, 200):
        result[f"_market_distance_to_ema{period}_atr"] = (
            result["close"] - result[f"_hourly_ema{period}"]
        ) / result["_hourly_atr"].replace(0, np.nan)
    result["_market_adx_1h"] = result["_hourly_adx"]
    for name, source in (("adx_4h", "_4h_adx"), ("adx_d1", "_daily_adx")):
        result[f"_market_{name}"] = result[source]
    trends = result[["_hourly_trend", "_4h_trend", "_daily_trend"]]
    result["_market_trend_alignment"] = trends.mean(axis=1).where(trends.notna().all(axis=1))

    result["_market_atr_1h"] = result["_hourly_atr"]
    result["_market_atr_4h"] = result["_4h_atr"]
    result["_market_atr_d1"] = result["_daily_atr"]
    result["_market_atr_d1_percentile_60d"] = result["_daily_atr_percentile"]
    result["_market_realized_volatility_24h"] = result["_hourly_realized_volatility_24h"]
    result["_market_volatility_ratio_6h_24h"] = result["_hourly_volatility_ratio_6h_24h"]
    for name in (
        "return_1h",
        "return_4h",
        "return_12h",
        "return_24h",
        "return_48h",
        "rsi_slope_3h",
        "bull_bear_streak_8",
        "swing_structure",
        "swing_breakout",
        "swing_rejection",
        "distance_to_last_swing_atr",
        "distance_to_swing_high_atr",
        "distance_to_swing_low_atr",
    ):
        result[f"_market_{name}"] = result[f"_hourly_{name}"]
    _add_period_extremes(result)
    _add_time_features(result)
    result["_market_macd_histogram_atr"] = result["_hourly_macd_histogram"] / result["_hourly_atr"].replace(0, np.nan)
    result["_market_macd_histogram_change_atr"] = result["_hourly_macd_histogram_change"] / result["_hourly_atr"].replace(0, np.nan)

    missing = [f"_market_{name}" for name in FEATURE_COLUMNS if f"_market_{name}" not in result]
    if missing:
        raise RuntimeError(f"Grouped feature calculation did not produce: {', '.join(missing)}")
    return result


def _hourly_bars(candles: pd.DataFrame, interval: pd.Timedelta) -> pd.DataFrame:
    if interval == pd.Timedelta(hours=1):
        return candles[["timestamp_utc", "open", "high", "low", "close"]].copy().reset_index(drop=True)
    return _resample(candles, "1h")


def _resample(candles: pd.DataFrame, rule: str) -> pd.DataFrame:
    indexed = candles.set_index("timestamp_utc")
    bars = indexed.resample(rule, origin="start_day", label="left", closed="left").agg(
        {"open": "first", "high": "max", "low": "min", "close": "last"}
    )
    return bars.dropna(subset=["open", "high", "low", "close"]).reset_index()


def _add_indicators(bars: pd.DataFrame) -> pd.DataFrame:
    result = bars.copy()
    close, high, low = result["close"], result["high"], result["low"]
    previous_close = close.shift(1)
    true_range = pd.concat(
        [(high - low), (high - previous_close).abs(), (low - previous_close).abs()], axis=1
    ).max(axis=1)
    result["atr"] = true_range.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()

    up = high.diff()
    down = -low.diff()
    plus_dm = up.where((up > down) & (up > 0), 0.0)
    minus_dm = down.where((down > up) & (down > 0), 0.0)
    plus_di = 100 * plus_dm.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean() / result["atr"]
    minus_di = 100 * minus_dm.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean() / result["atr"]
    di_sum = (plus_di + minus_di).replace(0, np.nan)
    dx = 100 * (plus_di - minus_di).abs() / di_sum
    result["adx"] = dx.ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()

    for period in (20, 50, 200):
        result[f"ema{period}"] = close.ewm(span=period, adjust=False, min_periods=period).mean()
    result["ema20_slope"] = (
        (result["ema20"] - result["ema20"].shift(6)) / 6 / result["atr"].replace(0, np.nan)
    )
    result["trend"] = np.sign(result["ema20"] - result["ema50"])

    change = close.diff()
    average_gain = change.clip(lower=0).ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()
    average_loss = (-change.clip(upper=0)).ewm(alpha=1 / 14, adjust=False, min_periods=14).mean()
    relative_strength = average_gain / average_loss.replace(0, np.nan)
    result["rsi"] = 100 - 100 / (1 + relative_strength)
    result.loc[(average_loss == 0) & (average_gain > 0), "rsi"] = 100
    result.loc[(average_loss == 0) & (average_gain == 0), "rsi"] = 50
    result["rsi_slope_3h"] = (result["rsi"] - result["rsi"].shift(3)) / 3

    macd = close.ewm(span=12, adjust=False, min_periods=12).mean() - close.ewm(
        span=26, adjust=False, min_periods=26
    ).mean()
    signal = macd.ewm(span=9, adjust=False, min_periods=9).mean()
    result["macd_histogram"] = macd - signal
    result["macd_histogram_change"] = result["macd_histogram"] - result["macd_histogram"].shift(3)

    log_return = np.log(close / previous_close)
    result["realized_volatility_24h"] = log_return.rolling(24, min_periods=18).std(ddof=0)
    short_vol = log_return.rolling(6, min_periods=5).std(ddof=0)
    long_vol = log_return.rolling(24, min_periods=18).std(ddof=0).replace(0, np.nan)
    result["volatility_ratio_6h_24h"] = short_vol / long_vol
    for hours in (1, 4, 12, 24, 48):
        result[f"return_{hours}h"] = close / close.shift(hours) - 1

    candle_sign = np.sign(close - result["open"])
    streak: list[float] = []
    current_sign, run_length = 0.0, 0
    for value in candle_sign.fillna(0).to_numpy(dtype=float):
        if value == 0:
            current_sign, run_length = 0.0, 0
        elif value == current_sign:
            run_length = min(8, run_length + 1)
        else:
            current_sign, run_length = value, 1
        streak.append(current_sign * run_length)
    result["bull_bear_streak_8"] = streak

    _add_swing_features(result)
    return result


def _add_swing_features(bars: pd.DataFrame) -> None:
    highs = bars["high"].to_numpy(dtype=float)
    lows = bars["low"].to_numpy(dtype=float)
    closes = bars["close"].to_numpy(dtype=float)
    previous_closes = bars["close"].shift(1).to_numpy(dtype=float)
    atr = bars["atr"].to_numpy(dtype=float)
    count = len(bars)
    names = (
        "swing_structure",
        "swing_breakout",
        "swing_rejection",
        "distance_to_last_swing_atr",
        "distance_to_swing_high_atr",
        "distance_to_swing_low_atr",
    )
    values = {name: np.full(count, np.nan, dtype=float) for name in names}
    confirmed_highs: list[tuple[int, float]] = []
    confirmed_lows: list[tuple[int, float]] = []
    last_swings: list[tuple[int, float]] = []
    left = right = 2

    for index in range(count):
        prior_high = confirmed_highs[-1][1] if confirmed_highs else None
        prior_low = confirmed_lows[-1][1] if confirmed_lows else None
        values["swing_breakout"][index] = 0.0
        values["swing_rejection"][index] = 0.0
        if prior_high is not None and np.isfinite(previous_closes[index]):
            if closes[index] > prior_high and previous_closes[index] <= prior_high:
                values["swing_breakout"][index] = 1.0
            elif highs[index] > prior_high and closes[index] < prior_high:
                values["swing_rejection"][index] = -1.0
        if prior_low is not None and np.isfinite(previous_closes[index]):
            if closes[index] < prior_low and previous_closes[index] >= prior_low:
                values["swing_breakout"][index] = -1.0
            elif lows[index] < prior_low and closes[index] > prior_low:
                values["swing_rejection"][index] = 1.0

        pivot_index = index - right
        if pivot_index >= left:
            before_high = highs[pivot_index - left : pivot_index]
            after_high = highs[pivot_index + 1 : index + 1]
            before_low = lows[pivot_index - left : pivot_index]
            after_low = lows[pivot_index + 1 : index + 1]
            if highs[pivot_index] >= before_high.max() and highs[pivot_index] > after_high.max():
                confirmed_highs.append((index, highs[pivot_index]))
                last_swings.append((index, highs[pivot_index]))
            if lows[pivot_index] <= before_low.min() and lows[pivot_index] < after_low.min():
                confirmed_lows.append((index, lows[pivot_index]))
                last_swings.append((index, lows[pivot_index]))

        if len(confirmed_highs) >= 2 and len(confirmed_lows) >= 2:
            higher_high = confirmed_highs[-1][1] > confirmed_highs[-2][1]
            higher_low = confirmed_lows[-1][1] > confirmed_lows[-2][1]
            lower_high = confirmed_highs[-1][1] < confirmed_highs[-2][1]
            lower_low = confirmed_lows[-1][1] < confirmed_lows[-2][1]
            values["swing_structure"][index] = 1.0 if higher_high and higher_low else (
                -1.0 if lower_high and lower_low else 0.0
            )
        else:
            values["swing_structure"][index] = 0.0
        scale = atr[index]
        if np.isfinite(scale) and scale > 0:
            if confirmed_highs:
                values["distance_to_swing_high_atr"][index] = (closes[index] - confirmed_highs[-1][1]) / scale
            if confirmed_lows:
                values["distance_to_swing_low_atr"][index] = (closes[index] - confirmed_lows[-1][1]) / scale
            if last_swings:
                values["distance_to_last_swing_atr"][index] = (closes[index] - last_swings[-1][1]) / scale

    for name, feature_values in values.items():
        bars[name] = feature_values


def _add_candle_features(result: pd.DataFrame, interval: pd.Timedelta) -> pd.DataFrame:
    high, low, open_price, close = result["high"], result["low"], result["open"], result["close"]
    candle_range = (high - low).replace(0, np.nan)
    previous_close = close.shift(1)
    # Price action ratios are computed on the supplied bar; the candidate feed uses H1.
    hourly_atr = _add_indicators(_hourly_bars(result, interval))["atr"]
    hourly_index = _hourly_bars(result, interval)[["timestamp_utc"]].copy()
    hourly_index["available_at_utc"] = hourly_index["timestamp_utc"] + pd.Timedelta(hours=1)
    atr_source = hourly_index.assign(atr=hourly_atr.to_numpy())
    _merge_available_features(result, atr_source, "candle_atr", {"atr": "atr"})
    atr = result["_candle_atr_atr"].replace(0, np.nan)

    body_high = pd.concat([open_price, close], axis=1).max(axis=1)
    body_low = pd.concat([open_price, close], axis=1).min(axis=1)
    upper_wick = high - body_high
    lower_wick = body_low - low
    result["_market_body_range_ratio"] = (close - open_price).abs() / candle_range
    result["_market_upper_wick_ratio"] = upper_wick / candle_range
    result["_market_lower_wick_ratio"] = lower_wick / candle_range
    result["_market_gap_atr"] = (open_price - previous_close) / atr
    result["_market_displacement_atr"] = (close - open_price) / atr
    previous_open = open_price.shift(1)
    previous_body_high = pd.concat([previous_open, previous_close], axis=1).max(axis=1)
    previous_body_low = pd.concat([previous_open, previous_close], axis=1).min(axis=1)
    bullish_engulfing = (close > open_price) & (previous_close < previous_open) & (body_high >= previous_body_high) & (body_low <= previous_body_low)
    bearish_engulfing = (close < open_price) & (previous_close > previous_open) & (body_high >= previous_body_high) & (body_low <= previous_body_low)
    result["_market_engulfing_direction"] = np.select([bullish_engulfing, bearish_engulfing], [1.0, -1.0], default=0.0)
    result["_market_rejection_wick_direction"] = (lower_wick - upper_wick) / candle_range
    result["_market_close_position"] = (close - low) / candle_range
    previous_mean = (high - low).rolling(20, min_periods=16).mean().shift(1)
    prior_short = (high - low).rolling(8, min_periods=6).mean().shift(1)
    prior_long = (high - low).rolling(32, min_periods=24).mean().shift(1)
    consolidation = prior_short <= prior_long * 0.7
    expansion = (high - low) / previous_mean.replace(0, np.nan)
    result["_market_range_expansion_after_consolidation"] = expansion.where(consolidation, 0.0)
    result["_market_range_vs_mean_20"] = expansion
    return result


def _add_period_extremes(result: pd.DataFrame) -> None:
    day_key = result["timestamp_utc"].dt.floor("D")
    week_key = day_key - pd.to_timedelta(result["timestamp_utc"].dt.weekday, unit="D")
    for label, key in (("day", day_key), ("week", week_key)):
        period_high = result["high"].groupby(key).cummax()
        period_low = result["low"].groupby(key).cummin()
        result[f"_market_distance_to_{label}_high_atr"] = (
            result["close"] - period_high
        ) / result["_hourly_atr"].replace(0, np.nan)
        result[f"_market_distance_to_{label}_low_atr"] = (
            result["close"] - period_low
        ) / result["_hourly_atr"].replace(0, np.nan)


def _add_time_features(result: pd.DataFrame) -> None:
    close_times = result["bar_close_utc"]
    hours = close_times.dt.hour + close_times.dt.minute / 60 + close_times.dt.second / 3600
    weekdays = close_times.dt.weekday
    result["_market_hour_sin"] = np.sin(2 * np.pi * hours / 24)
    result["_market_hour_cos"] = np.cos(2 * np.pi * hours / 24)
    result["_market_weekday_sin"] = np.sin(2 * np.pi * weekdays / 7)
    result["_market_weekday_cos"] = np.cos(2 * np.pi * weekdays / 7)

    # Session membership and boundaries describe the H1 bar that has just closed.
    london = [_local_clock(value, "Europe/London") for value in result["timestamp_utc"]]
    new_york = [_local_clock(value, "America/New_York") for value in result["timestamp_utc"]]
    london_active = np.asarray([8 <= value.hour < 17 and value.weekday() < 5 for value in london])
    new_york_active = np.asarray([8 <= value.hour < 17 and value.weekday() < 5 for value in new_york])
    overlap = london_active & new_york_active
    result["_market_session_overlap"] = overlap.astype(float)
    result["_market_session_london"] = (london_active & ~new_york_active).astype(float)
    result["_market_session_new_york"] = (new_york_active & ~london_active).astype(float)
    result["_market_session_asia"] = (~london_active & ~new_york_active).astype(float)
    result["_market_london_open_hour"] = np.asarray([value.hour == 8 and value.weekday() < 5 for value in london], dtype=float)
    result["_market_london_close_hour"] = np.asarray([value.hour == 16 and value.weekday() < 5 for value in london], dtype=float)
    result["_market_new_york_open_hour"] = np.asarray([value.hour == 8 and value.weekday() < 5 for value in new_york], dtype=float)
    result["_market_new_york_close_hour"] = np.asarray([value.hour == 16 and value.weekday() < 5 for value in new_york], dtype=float)
    result["_market_low_liquidity_period"] = (
        ((close_times.dt.hour >= 21) | (close_times.dt.weekday >= 5))
    ).astype(float)


def _local_clock(value: pd.Timestamp, zone_name: str) -> datetime:
    instant = value.to_pydatetime()
    zone = _iana_zone(zone_name)
    if zone is not None:
        return instant.astimezone(zone)
    # Windows Python installs without IANA tzdata still get modern DST-aware
    # London/New York session boundaries from their statutory transition rules.
    utc_instant = instant.astimezone(timezone.utc)
    start, end = _dst_bounds(zone_name, instant.year)
    if zone_name == "Europe/London":
        offset = 1 if start <= utc_instant < end else 0
    else:
        offset = -4 if start <= utc_instant < end else -5
    return utc_instant.replace(tzinfo=None) + timedelta(hours=offset)


@lru_cache(maxsize=2)
def _iana_zone(zone_name: str) -> ZoneInfo | None:
    try:
        return ZoneInfo(zone_name)
    except ZoneInfoNotFoundError:
        return None


@lru_cache(maxsize=32)
def _dst_bounds(zone_name: str, year: int) -> tuple[datetime, datetime]:
    if zone_name == "Europe/London":
        return (
            _last_weekday(year, 3, 6).replace(hour=1, tzinfo=timezone.utc),
            _last_weekday(year, 10, 6).replace(hour=1, tzinfo=timezone.utc),
        )
    return (
        _nth_weekday(year, 3, 6, 2).replace(hour=7, tzinfo=timezone.utc),
        _nth_weekday(year, 11, 6, 1).replace(hour=6, tzinfo=timezone.utc),
    )


def _last_weekday(year: int, month: int, weekday: int) -> datetime:
    last_day = pd.Timestamp(year=year, month=month, day=1, tz="UTC") + pd.offsets.MonthEnd(0)
    return last_day.to_pydatetime() - timedelta(days=(last_day.weekday() - weekday) % 7)


def _nth_weekday(year: int, month: int, weekday: int, occurrence: int) -> datetime:
    first = pd.Timestamp(year=year, month=month, day=1, tz="UTC").to_pydatetime()
    return first + timedelta(days=(weekday - first.weekday()) % 7 + 7 * (occurrence - 1))


def _merge_available_features(
    target: pd.DataFrame,
    source: pd.DataFrame,
    source_prefix: str,
    mapping: dict[str, str],
) -> None:
    columns = ["available_at_utc", *mapping]
    right = source.loc[:, columns].sort_values("available_at_utc").copy()
    right = right.rename(columns={key: f"_{source_prefix}_{value}" for key, value in mapping.items()})
    merged = pd.merge_asof(
        target[["bar_close_utc"]].sort_values("bar_close_utc"),
        right,
        left_on="bar_close_utc",
        right_on="available_at_utc",
        direction="backward",
        allow_exact_matches=True,
    )
    for value in mapping.values():
        column = f"_{source_prefix}_{value}"
        target[column] = merged[column].to_numpy()


def _last_value_percentile(values: np.ndarray) -> float:
    if len(values) < 2 or not np.isfinite(values).all():
        return np.nan
    return float(np.mean(values[-1] >= values[:-1]))
