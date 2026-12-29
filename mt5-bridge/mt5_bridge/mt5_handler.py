import sys
import logging
import math
from threading import Lock

# Configure logging
logging.basicConfig(level=logging.INFO)
logger = logging.getLogger(__name__)

# Conditional import for MetaTrader5
if sys.platform == 'win32':
    try:
        import MetaTrader5 as mt5
    except ImportError:
        mt5 = None
        logger.warning("MetaTrader5 package not found")
else:
    mt5 = None

import pandas as pd
from datetime import datetime, timezone, timedelta
import logging
from typing import Any, Optional, Dict, List, Union



class MT5Handler:
    _MAX_MT5_COMMENT_UNITS = 29

    @classmethod
    def _normalize_order_comment(cls, value: str) -> str:
        """Keep comments within the Python MT5 binding's effective length limit."""
        comment: list[str] = []
        units = 0
        for character in value or "":
            character_units = 2 if ord(character) > 0xFFFF else 1
            if units + character_units > cls._MAX_MT5_COMMENT_UNITS:
                break
            comment.append(character)
            units += character_units
        return "".join(comment)

    # サーバータイムゾーンオフセットとして現実的に取りうる範囲 (秒)。
    # 実在するブローカーのサーバー時間は概ね UTC-12 ～ UTC+14 に収まる。
    _MIN_OFFSET_SEC = -12 * 3600
    _MAX_OFFSET_SEC = 14 * 3600
    # 再推定時に許容するオフセットの変動幅 (秒)。
    # サーバーのタイムゾーンが変わるのは夏時間切り替え時のみで、その幅は最大1時間。
    _MAX_OFFSET_DRIFT_SEC = 3600

    def __init__(
        self,
        program_path: Optional[str] = None,
        login: Optional[int] = None,
        password: Optional[str] = None,
        server: Optional[str] = None,
        use_utc: bool = True,
        offset_ttl_hours: float = 6.0
    ):
        self.connected = False
        self.program_path = program_path
        self.login = login
        self.password = password
        self.server = server
        self.use_utc = use_utc
        self._server_offset_sec: Optional[int] = None
        # offsetキャッシュのTTL管理(長期間起動で古いoffsetが使われ続け、
        # 夏時間切り替えやMT5端末再接続後のサーバー時刻変動に追従できなくなる問題の対策)
        self._offset_updated_at: Optional[datetime] = None
        self._offset_ttl_sec: float = offset_ttl_hours * 3600.0
        self._pending_order_lock = Lock()

    def initialize(self) -> bool:
        """
        Initialize connection to MetaTrader 5 terminal.
        """
        # If path is specified, use it
        init_args = {}
        if self.program_path:
            init_args["path"] = self.program_path
            
        if mt5 is None:
            logger.error("MetaTrader5 is not available on this platform (Windows only).")
            self.connected = False
            return False

        if not mt5.initialize(**init_args):
            logger.error("initialize() failed, error code = %s", mt5.last_error())
            self.connected = False
            return False
            
        # If login credentials are provided, try to login
        if self.login and self.password and self.server:
            authorized = mt5.login(
                login=self.login,
                password=self.password,
                server=self.server
            )
            if not authorized:
                logger.error("failed to connect at account #%d, error code: %s", self.login, mt5.last_error())
                self.connected = False
                return False
            logger.info("MT5 login successful")

        logger.info("MT5 initialized successfully")
        self.connected = True
        return True

    def check_connection(self) -> bool:
        """
        Check if connection is still alive using terminal_info.
        Attempt to reconnect if lost.
        """
        if not mt5.terminal_info():
            self.connected = False
            logger.warning("Connection lost. Attempting to reconnect...")
            return self.initialize()
        
        self.connected = True
        return True

    def shutdown(self):
        """
        Shutdown connection to MetaTrader 5.
        """
        mt5.shutdown()
        self.connected = False
        logger.info("MT5 connection shutdown")

    def _is_plausible_offset(self, offset_sec: int) -> bool:
        """
        推定されたサーバータイムゾーンオフセットが妥当かどうかを判定する。

        市場クローズ中は symbol_info_tick() が直前の営業終了時のティックを返し続けるため、
        オフセットが「真の値 - 市場停止からの経過時間」として大幅に誤推定される。
        以下の2条件で明らかに不正な推定値を弾く。

        1. 実在するタイムゾーンの範囲 (UTC-12 ～ UTC+14) に収まっていること
        2. 既にオフセットが確定している場合、その変動幅が1時間以内であること

        Args:
            offset_sec: 推定されたオフセット (秒)

        Returns:
            妥当と判断できる場合 True
        """
        if not (self._MIN_OFFSET_SEC <= offset_sec <= self._MAX_OFFSET_SEC):
            return False
        if self._server_offset_sec is not None:
            if abs(offset_sec - self._server_offset_sec) > self._MAX_OFFSET_DRIFT_SEC:
                return False
        return True

    def _update_server_offset(self, symbol: str):
        """
        Estimate server timezone offset relative to UTC using the given symbol's tick time.
        Offset = ServerTime - UTC.
        """
        if self._server_offset_sec is not None and self._offset_updated_at is not None:
            # TTL内ならキャッシュ使用。TTL超過で再計算(古いoffsetの永続キャッシュ問題を回避)。
            if datetime.now(timezone.utc) - self._offset_updated_at < timedelta(seconds=self._offset_ttl_sec):
                return
            logger.info("Server timezone offset cache expired (TTL=%ds), recalculating...", int(self._offset_ttl_sec))

        # Ensure symbol is selected to get fresh tick
        if not mt5.symbol_select(symbol, True):
            logger.warning(f"Failed to select symbol {symbol} for offset calculation")

        tick = mt5.symbol_info_tick(symbol)
        server_ts = 0
        
        if tick is not None:
            server_ts = int(tick.time)
        else:
            logger.warning(f"Tick not available for {symbol}, trying last rate for offset")
            # Try to fetch just 1 bar of M1 to guess time
            rates = mt5.copy_rates_from_pos(symbol, mt5.TIMEFRAME_M1, 0, 1)
            if rates is not None and len(rates) > 0:
                server_ts = int(rates[0]['time'])
            else:
                logger.error(f"Could not determine server time for {symbol} (no tick, no rates)")
                return

        # Use simple utc timestamp
        utc_ts = datetime.now(timezone.utc).timestamp()
        
        diff = server_ts - utc_ts
        # Round to nearest 15 minutes (900s) to handle latency and candle close lag
        rounded_diff = int(round(diff / 900) * 900)

        # 市場クローズ中の誤推定を採用しないよう妥当性を検証する。
        # 棄却時は _offset_updated_at を更新しないため、次回呼び出しで再試行され、
        # 市場再開後は速やかに正しいオフセットへ復帰する。
        if not self._is_plausible_offset(rounded_diff):
            if self._server_offset_sec is None:
                logger.error(
                    f"Implausible server timezone offset {rounded_diff}s discarded "
                    f"(using {symbol}, raw_diff={diff:.1f}s); market may be closed. "
                    f"Time correction is disabled until a valid offset is obtained."
                )
            else:
                logger.warning(
                    f"Implausible server timezone offset {rounded_diff}s discarded "
                    f"(using {symbol}, raw_diff={diff:.1f}s); "
                    f"keeping previous offset {self._server_offset_sec}s."
                )
            return

        self._server_offset_sec = rounded_diff
        self._offset_updated_at = datetime.now(timezone.utc)
        logger.info(f"Server timezone offset estimated: {self._server_offset_sec}s (using {symbol}, raw_diff={diff:.1f}s)")

    def _apply_time_correction(self, ts: int) -> int:
        """Convert server timestamp to UTC if use_utc is True."""
        if not self.use_utc:
            return ts
        # If offset not yet calculated, we can't correct yet (or assume 0)
        # We rely on _update_server_offset being called before or during.
        return int(ts - (self._server_offset_sec or 0))

    def _apply_time_correction_msc(self, ts_msc: int) -> int:
        """
        ミリ秒精度のサーバータイムスタンプをUTCへ変換する。

        MT5が返す time_msc は time と同じくサーバー時間基準であるため、
        秒精度側と同一のオフセットをミリ秒スケールで適用しないと、
        time と time_msc の間にサーバーのタイムゾーン分のズレが生じてしまう。

        Args:
            ts_msc: サーバー時間基準のミリ秒タイムスタンプ

        Returns:
            UTC基準のミリ秒タイムスタンプ。use_utc=False の場合は入力をそのまま返す。
        """
        if not self.use_utc:
            return ts_msc
        # time_msc が未設定(0)のレコードは補正すると負値になるため対象外とする
        if ts_msc == 0:
            return 0
        return int(ts_msc - (self._server_offset_sec or 0) * 1000)

    def get_rates(self, symbol: str, timeframe_str: str, num_bars: int) -> Optional[List[Dict]]:
        """
        Get historical rates for a symbol.
        
        Args:
            symbol: Symbol name (e.g., "XAUUSD")
            timeframe_str: Timeframe string (e.g., "M1", "H1")
            num_bars: Number of bars to fetch
            
        Returns:
            List of dictionaries containing rate data, or None if failed.
        """
        if not self.connected:
            if not self.initialize():
                return None

        # Map timeframe string to MT5 constant
        tf_map = {
            "M1": mt5.TIMEFRAME_M1,
            "M5": mt5.TIMEFRAME_M5,
            "M15": mt5.TIMEFRAME_M15,
            "M30": mt5.TIMEFRAME_M30,
            "H1": mt5.TIMEFRAME_H1,
            "H4": mt5.TIMEFRAME_H4,
            "D1": mt5.TIMEFRAME_D1,
            "W1": getattr(mt5, "TIMEFRAME_W1", None),
            "MN1": getattr(mt5, "TIMEFRAME_MN1", None),
        }
        
        mt5_tf = tf_map.get(timeframe_str)
        if mt5_tf is None:
            logger.error(f"Invalid timeframe: {timeframe_str}")
            return None

        # Copy rates from current time backwards
        rates = mt5.copy_rates_from_pos(symbol, mt5_tf, 0, num_bars)
        
        if self.use_utc and self._server_offset_sec is None:
            self._update_server_offset(symbol)
        
        if rates is None:
            logger.error(f"Failed to get rates for {symbol}")
            return None
            
        # Convert to list of dicts (handling numpy types)
        # rates is a numpy record array
        result = []
        for rate in rates:
            result.append({
                "time": self._apply_time_correction(int(rate['time'])),
                "open": float(rate['open']),
                "high": float(rate['high']),
                "low": float(rate['low']),
                "close": float(rate['close']),
                "tick_volume": int(rate['tick_volume']),
                "spread": int(rate['spread']),
                "real_volume": int(rate['real_volume'])
            })
            
        return result

    def get_rates_range(self, symbol: str, timeframe_str: str, date_from: datetime, date_to: datetime) -> Optional[List[Dict]]:
        """
        Get historical rates for a symbol within a date range.
        
        Args:
            symbol: Symbol name
            timeframe_str: Timeframe string
            date_from: Start date (datetime)
            date_to: End date (datetime)
            
        Returns:
            List of dictionaries containing rate data.
        """
        if not self.connected:
            if not self.initialize():
                return None

        # Map timeframe string to MT5 constant
        tf_map = {
            "M1": mt5.TIMEFRAME_M1,
            "M5": mt5.TIMEFRAME_M5,
            "M15": mt5.TIMEFRAME_M15,
            "M30": mt5.TIMEFRAME_M30,
            "H1": mt5.TIMEFRAME_H1,
            "H4": mt5.TIMEFRAME_H4,
            "D1": mt5.TIMEFRAME_D1,
            "W1": getattr(mt5, "TIMEFRAME_W1", None),
            "MN1": getattr(mt5, "TIMEFRAME_MN1", None),
        }
        
        mt5_tf = tf_map.get(timeframe_str)
        if mt5_tf is None:
            logger.error(f"Invalid timeframe: {timeframe_str}")
            return None

        # copy_rates_range はサーバー時間を受け取ることを期待するため、
        # UTC -> ServerTime の逆変換を適用する
        if self.use_utc and self._server_offset_sec is None:
            self._update_server_offset(symbol)
        
        offset = self._server_offset_sec or 0
        server_from = datetime.fromtimestamp(date_from.timestamp() + offset)
        server_to = datetime.fromtimestamp(date_to.timestamp() + offset)

        rates = mt5.copy_rates_range(symbol, mt5_tf, server_from, server_to)
        
        if rates is None:
            logger.error(f"Failed to get rates range for {symbol} ({mt5.last_error()})")
            return None
            
        result = []
        for rate in rates:
            result.append({
                "time": self._apply_time_correction(int(rate['time'])),
                "open": float(rate['open']),
                "high": float(rate['high']),
                "low": float(rate['low']),
                "close": float(rate['close']),
                "tick_volume": int(rate['tick_volume']),
                "spread": int(rate['spread']),
                "real_volume": int(rate['real_volume'])
            })
            
        return result

    def get_tick(self, symbol: str) -> Optional[Dict]:
        """
        Get latest tick data.
        """
        if not self.connected:
            if not self.initialize():
                return None
                
        tick = mt5.symbol_info_tick(symbol)
        if tick is None:
            logger.error(f"Failed to get tick for {symbol}")
            return None

        symbol_info = mt5.symbol_info(symbol)
        tick_size = float(
            getattr(symbol_info, "trade_tick_size", 0.0) or
            getattr(symbol_info, "point", 0.0) or
            0.0
        ) if symbol_info is not None else 0.0
            
        if self.use_utc and self._server_offset_sec is None:
            self._update_server_offset(symbol)

        return {
            "time": self._apply_time_correction(int(tick.time)),
            "time_msc": self._apply_time_correction_msc(int(tick.time_msc)),
            "bid": float(tick.bid),
            "ask": float(tick.ask),
            "last": float(tick.last),
            "volume": int(tick.volume),
            "tick_size": tick_size,
        }

    def get_ticks_from(
        self,
        symbol: str,
        date_from: datetime,
        count: int,
        flags: str = "ALL"
    ) -> Optional[List[Dict]]:
        """
        指定日時から指定件数の過去ティックデータを取得する。
        
        Args:
            symbol: シンボル名 (例: "XAUUSD")
            date_from: 開始日時 (datetime, UTC推奨)
            count: 取得するティック数
            flags: ティックの種類 ("ALL", "INFO", "TRADE")
                   - ALL: すべてのティック
                   - INFO: Bid/Ask変更のティック
                   - TRADE: Last/Volume変更のティック
            
        Returns:
            ティックデータの辞書リスト、またはエラー時None
        """
        if not self.connected:
            if not self.initialize():
                return None
        
        # フラグのマッピング
        flag_map = {
            "ALL": mt5.COPY_TICKS_ALL,
            "INFO": mt5.COPY_TICKS_INFO,
            "TRADE": mt5.COPY_TICKS_TRADE,
        }
        mt5_flags = flag_map.get(flags.upper(), mt5.COPY_TICKS_ALL)
        
        # UTC -> ServerTime の逆変換を適用
        if self.use_utc and self._server_offset_sec is None:
            self._update_server_offset(symbol)
        
        offset = self._server_offset_sec or 0
        server_from = datetime.fromtimestamp(date_from.timestamp() + offset)
        
        ticks = mt5.copy_ticks_from(symbol, server_from, count, mt5_flags)
        
        if ticks is None:
            logger.error(f"Failed to get ticks from {symbol}: {mt5.last_error()}")
            return None
        
        if len(ticks) == 0:
            logger.warning(f"No ticks returned for {symbol} from {date_from}")
            return []
        
        # numpy配列を辞書リストに変換
        result = []
        for tick in ticks:
            result.append({
                "time": self._apply_time_correction(int(tick['time'])),
                "time_msc": self._apply_time_correction_msc(int(tick['time_msc'])),  # ミリ秒精度のタイムスタンプ (UTC)
                "bid": float(tick['bid']),
                "ask": float(tick['ask']),
                "last": float(tick['last']),
                "volume": int(tick['volume']),
                "flags": int(tick['flags']),  # ティック変更フラグ
            })
        
        return result

    def get_ticks_range(
        self,
        symbol: str,
        date_from: datetime,
        date_to: datetime,
        flags: str = "ALL"
    ) -> Optional[List[Dict]]:
        """
        指定日時範囲の過去ティックデータを取得する。
        
        Args:
            symbol: シンボル名 (例: "XAUUSD")
            date_from: 開始日時 (datetime, UTC推奨)
            date_to: 終了日時 (datetime, UTC推奨)
            flags: ティックの種類 ("ALL", "INFO", "TRADE")
            
        Returns:
            ティックデータの辞書リスト、またはエラー時None
        """
        if not self.connected:
            if not self.initialize():
                return None
        
        # フラグのマッピング
        flag_map = {
            "ALL": mt5.COPY_TICKS_ALL,
            "INFO": mt5.COPY_TICKS_INFO,
            "TRADE": mt5.COPY_TICKS_TRADE,
        }
        mt5_flags = flag_map.get(flags.upper(), mt5.COPY_TICKS_ALL)
        
        # UTC -> ServerTime の逆変換を適用
        if self.use_utc and self._server_offset_sec is None:
            self._update_server_offset(symbol)
        
        offset = self._server_offset_sec or 0
        server_from = datetime.fromtimestamp(date_from.timestamp() + offset)
        server_to = datetime.fromtimestamp(date_to.timestamp() + offset)
        
        ticks = mt5.copy_ticks_range(symbol, server_from, server_to, mt5_flags)
        
        if ticks is None:
            logger.error(f"Failed to get ticks range for {symbol}: {mt5.last_error()}")
            return None
        
        if len(ticks) == 0:
            logger.warning(f"No ticks returned for {symbol} in range {date_from} to {date_to}")
            return []
        
        # numpy配列を辞書リストに変換
        result = []
        for tick in ticks:
            result.append({
                "time": self._apply_time_correction(int(tick['time'])),
                "time_msc": self._apply_time_correction_msc(int(tick['time_msc'])),  # ミリ秒精度のタイムスタンプ (UTC)
                "bid": float(tick['bid']),
                "ask": float(tick['ask']),
                "last": float(tick['last']),
                "volume": int(tick['volume']),
                "flags": int(tick['flags']),  # ティック変更フラグ
            })
        
        return result

    def get_account_info(self) -> Optional[Dict]:
        """
        Get account information (balance, equity, etc.).
        """
        if not self.connected:
            if not self.initialize():
                return None
                
        account_info = mt5.account_info()
        if account_info is None:
            logger.error(f"Failed to get account info: {mt5.last_error()}")
            return None
            
        return {
            "login": int(account_info.login),
            "balance": float(account_info.balance),
            "equity": float(account_info.equity),
            "margin": float(account_info.margin),
            "margin_free": float(account_info.margin_free),
            "margin_level": float(account_info.margin_level),
            "leverage": int(account_info.leverage),
            "currency": str(account_info.currency),
            "hedging_enabled": (
                account_info.margin_mode == mt5.ACCOUNT_MARGIN_MODE_RETAIL_HEDGING
                if hasattr(account_info, "margin_mode") and hasattr(mt5, "ACCOUNT_MARGIN_MODE_RETAIL_HEDGING")
                else None
            ),
            "server": str(account_info.server)
        }

    def get_symbol_volume_constraints(self, symbol: str) -> Optional[Dict[str, float]]:
        """Return MT5 volume limits for a symbol after selecting it in Market Watch."""
        if not self.connected:
            if not self.initialize():
                return None
        if mt5 is None:
            return None
        if not mt5.symbol_select(symbol, True):
            logger.error("Failed to select %s for risk calculation: %s", symbol, mt5.last_error())
            return None

        info = mt5.symbol_info(symbol)
        if info is None:
            logger.error("Failed to get symbol info for %s: %s", symbol, mt5.last_error())
            return None

        return {
            "volume_min": float(info.volume_min),
            "volume_max": float(info.volume_max),
            "volume_step": float(info.volume_step),
        }

    def calculate_order_profit(
        self,
        symbol: str,
        side: str,
        volume: float,
        price_open: float,
        price_close: float,
    ) -> Optional[float]:
        """Estimate a trade's P/L in account currency using MetaTrader's contract rules."""
        if not self.connected:
            if not self.initialize():
                return None
        if mt5 is None:
            return None

        normalized_side = side.strip().upper()
        if normalized_side not in {"BUY", "SELL"}:
            return None
        if not mt5.symbol_select(symbol, True):
            logger.error("Failed to select %s for P/L calculation: %s", symbol, mt5.last_error())
            return None

        order_type = mt5.ORDER_TYPE_BUY if normalized_side == "BUY" else mt5.ORDER_TYPE_SELL
        profit = mt5.order_calc_profit(order_type, symbol, volume, price_open, price_close)
        if profit is None:
            logger.error("Failed to calculate %s P/L for %s: %s", normalized_side, symbol, mt5.last_error())
            return None
        return float(profit)

    def get_positions(
        self,
        symbols: Optional[List[str]] = None,
        magic: Optional[int] = None,
    ) -> Optional[List[Dict]]:
        """
        Get current open positions with optional filtering.
        
        Args:
            symbols: If provided, only return positions for these symbols.
            magic: If provided, only return positions with this magic number.
        
        Returns:
            List of position dictionaries, or None if failed.
        """
        if not self.connected:
            if not self.initialize():
                return None
                
        positions = mt5.positions_get()
        if positions is None:
            return []
            
        result = []
        for pos in positions:
            # magic number フィルタ
            pos_magic = int(getattr(pos, "magic", 0))
            if magic is not None and pos_magic != magic:
                continue
            
            # symbol フィルタ
            pos_symbol = pos.symbol
            if symbols is not None and pos_symbol not in symbols:
                continue

            symbol_info = mt5.symbol_info(pos_symbol)
            
            result.append({
                "ticket": int(pos.ticket),
                "symbol": pos_symbol,
                "type": "BUY" if pos.type == mt5.ORDER_TYPE_BUY else "SELL",
                "volume": float(pos.volume),
                "price_open": float(pos.price_open),
                # deep-trader 側で「自分のポジだけ」を安全に識別するために必要
                "comment": str(getattr(pos, "comment", "")),
                "magic": pos_magic,
                "sl": float(pos.sl),
                "tp": float(pos.tp),
                "price_current": float(pos.price_current),
                "profit": float(pos.profit),
                "time": self._apply_time_correction(int(pos.time)),
                "time_msc": self._apply_time_correction_msc(int(getattr(pos, "time_msc", 0))),
                "digits": int(getattr(symbol_info, "digits", 2)) if symbol_info is not None else 2,
                "point": float(getattr(symbol_info, "point", 0.0)) if symbol_info is not None else 0.0,
                "stops_level": int(getattr(symbol_info, "trade_stops_level", 0)) if symbol_info is not None else 0,
            })
            
        return result

    def get_history_deals(
        self,
        position: Optional[int] = None,
        ticket: Optional[int] = None,
        date_from: Optional[datetime] = None,
        date_to: Optional[datetime] = None,
    ) -> Optional[List[Dict]]:
        """
        Get historical deals (completed transactions) with filters.
        """
        if not self.connected:
            if not self.initialize():
                return None

        # Determine timezone offset
        if self.use_utc and self._server_offset_sec is None:
            symbols = mt5.symbols_get()
            if symbols and len(symbols) > 0:
                self._update_server_offset(symbols[0].name)
            else:
                self._update_server_offset("XAUUSDz")

        if position is not None:
            deals = mt5.history_deals_get(position=position)
        elif ticket is not None:
            deals = mt5.history_deals_get(ticket=ticket)
        elif date_from is not None and date_to is not None:
            offset = self._server_offset_sec or 0
            server_from = datetime.fromtimestamp(date_from.timestamp() + offset, tz=timezone.utc)
            server_to = datetime.fromtimestamp(date_to.timestamp() + offset, tz=timezone.utc)
            deals = mt5.history_deals_get(server_from, server_to)
        else:
            # Default to last 24 hours
            import datetime as dt
            offset = self._server_offset_sec or 0
            now_ts = datetime.now(timezone.utc).timestamp()
            server_from = datetime.fromtimestamp(now_ts - 86400 + offset, tz=timezone.utc)
            server_to = datetime.fromtimestamp(now_ts + offset, tz=timezone.utc)
            deals = mt5.history_deals_get(server_from, server_to)

        if deals is None:
            logger.error(f"Failed to get history deals: {mt5.last_error()}")
            return None

        result = []
        for deal in deals:
            result.append({
                "ticket": int(deal.ticket),
                "order": int(deal.order),
                "time": self._apply_time_correction(int(deal.time)),
                "time_msc": self._apply_time_correction_msc(int(deal.time_msc)),
                "type": "BUY" if deal.type == 0 else "SELL" if deal.type == 1 else str(deal.type),
                "entry": "IN" if deal.entry == 0 else "OUT" if deal.entry == 1 else "INOUT" if deal.entry == 2 else str(deal.entry),
                "position_id": int(deal.position_id),
                "volume": float(deal.volume),
                "price": float(deal.price),
                "commission": float(deal.commission),
                "swap": float(deal.swap),
                "profit": float(deal.profit),
                "comment": str(getattr(deal, "comment", "")),
                "magic": int(deal.magic),
                "symbol": str(deal.symbol)
            })

        return result

    def send_pending_order(
        self,
        symbol: str,
        order_type: str,
        volume: float,
        entry_price: float,
        sl: float,
        tp: float,
        signal_id: str,
        expires_at: Optional[datetime],
        magic: int = 123456,
    ) -> tuple[Optional[Dict[str, Any]], Optional[str]]:
        """Place a pending order at its exact entry price, optionally with an expiry."""
        if order_type not in ("BUY LIMIT", "SELL LIMIT", "BUY STOP", "SELL STOP"):
            return None, "INVALID: Unsupported pending order type."
        if not symbol.strip() or not signal_id.strip() or volume <= 0 or entry_price <= 0:
            return None, "INVALID: Symbol, signal id, volume and entry price are required."
        if expires_at is not None and (expires_at.tzinfo is None or expires_at.utcoffset() is None):
            return None, "INVALID: Expiry must include a timezone."
        expiry_utc = expires_at.astimezone(timezone.utc) if expires_at is not None else None
        if expiry_utc is not None and expiry_utc <= datetime.now(timezone.utc):
            return None, "INVALID: The signal has already expired."

        if not self.connected and not self.initialize():
            return None, "UNAVAILABLE: Could not connect to MetaTrader 5."
        if mt5 is None:
            return None, "UNAVAILABLE: MetaTrader 5 is not installed."

        with self._pending_order_lock:
            if not mt5.symbol_select(symbol, True):
                return None, f"UNAVAILABLE: Could not select symbol {symbol}."

            info = mt5.symbol_info(symbol)
            if info is None:
                return None, f"UNAVAILABLE: Symbol specifications for {symbol} are unavailable."

            def is_on_step(value: float, step: float) -> bool:
                if step <= 0:
                    return False
                units = round(value / step)
                return math.isclose(value, units * step, rel_tol=0.0, abs_tol=max(step * 1e-8, 1e-10))

            point = float(getattr(info, "point", 0) or 0)
            tick_size = float(getattr(info, "trade_tick_size", 0) or point)
            volume_step = float(getattr(info, "volume_step", 0) or 0)
            minimum_distance = float(getattr(info, "trade_stops_level", 0) or 0) * point
            if tick_size <= 0:
                return None, f"UNAVAILABLE: MetaTrader 5 did not return a valid tick size for {symbol}."

            type_map = {
                "BUY LIMIT": mt5.ORDER_TYPE_BUY_LIMIT,
                "SELL LIMIT": mt5.ORDER_TYPE_SELL_LIMIT,
                "BUY STOP": mt5.ORDER_TYPE_BUY_STOP,
                "SELL STOP": mt5.ORDER_TYPE_SELL_STOP,
            }
            comment = self._normalize_order_comment(signal_id)
            orders = mt5.orders_get(symbol=symbol)
            if orders is None:
                return None, f"UNAVAILABLE: Could not check active pending orders for {symbol}: {mt5.last_error()}."
            for existing in orders:
                if int(getattr(existing, "magic", -1)) != magic or str(getattr(existing, "comment", "")) != comment:
                    continue
                same_order = (
                    int(existing.type) == int(type_map[order_type])
                    and math.isclose(float(existing.volume_initial), volume, rel_tol=0.0, abs_tol=1e-8)
                    and math.isclose(float(existing.price_open), entry_price, rel_tol=0.0, abs_tol=max(tick_size * 1e-8, 1e-10))
                    and math.isclose(float(existing.sl), sl, rel_tol=0.0, abs_tol=max(tick_size * 1e-8, 1e-10))
                    and math.isclose(float(existing.tp), tp, rel_tol=0.0, abs_tol=max(tick_size * 1e-8, 1e-10))
                )
                if not same_order:
                    return None, "INVALID: An active order already exists for this signal with different parameters."
                return {
                    "ticket": int(existing.ticket),
                    "state": "pending",
                    "order_type": order_type,
                    "price": float(existing.price_open),
                    "expires_at": expiry_utc.isoformat().replace("+00:00", "Z") if expiry_utc is not None else None,
                    "existing": True,
                }, None

            tick = mt5.symbol_info_tick(symbol)
            if tick is None:
                return None, f"UNAVAILABLE: A live tick for {symbol} is unavailable."
            if float(tick.bid) <= 0 or float(tick.ask) <= 0:
                return None, f"UNAVAILABLE: A valid bid/ask quote for {symbol} is unavailable."

            if not is_on_step(entry_price, tick_size):
                lower_price = math.floor(entry_price / tick_size) * tick_size
                upper_price = math.ceil(entry_price / tick_size) * tick_size
                digits = int(getattr(info, "digits", 2) or 2)
                return None, (
                    f"INVALID: Entry price {entry_price} is not aligned to the {symbol} tick size "
                    f"{tick_size:g}. Nearest valid prices are {lower_price:.{digits}f} and {upper_price:.{digits}f}."
                )
            if (sl > 0 and not is_on_step(sl, tick_size)) or (tp > 0 and not is_on_step(tp, tick_size)):
                return None, f"INVALID: Stop Loss and Take Profit must align to the {symbol} tick size {tick_size:g}."
            if volume < float(getattr(info, "volume_min", 0) or 0) or volume > float(getattr(info, "volume_max", float("inf"))):
                return None, f"INVALID: Volume is outside the broker limits for {symbol}."
            if volume_step > 0 and not is_on_step(volume, volume_step):
                return None, f"INVALID: Volume must use the broker step of {volume_step} for {symbol}."

            entry_sides = {
                "BUY LIMIT": (entry_price < float(tick.ask), float(tick.ask) - entry_price),
                "SELL LIMIT": (entry_price > float(tick.bid), entry_price - float(tick.bid)),
                "BUY STOP": (entry_price > float(tick.ask), entry_price - float(tick.ask)),
                "SELL STOP": (entry_price < float(tick.bid), float(tick.bid) - entry_price),
            }
            side_is_valid, entry_distance = entry_sides[order_type]
            if not side_is_valid:
                return None, f"INVALID: Current price no longer permits a {order_type} at the signal entry; no market order was sent."
            if entry_distance + 1e-12 < minimum_distance:
                return None, f"INVALID: Entry is inside the broker's minimum pending-order distance ({minimum_distance:g})."

            is_buy = order_type.startswith("BUY")
            if is_buy and ((sl > 0 and sl >= entry_price) or (tp > 0 and tp <= entry_price)):
                return None, "INVALID: Stop Loss and Take Profit must be on the correct sides of the entry."
            if not is_buy and ((sl > 0 and sl <= entry_price) or (tp > 0 and tp >= entry_price)):
                return None, "INVALID: Stop Loss and Take Profit must be on the correct sides of the entry."
            if ((sl > 0 and abs(entry_price - sl) + 1e-12 < minimum_distance) or
                    (tp > 0 and abs(tp - entry_price) + 1e-12 < minimum_distance)):
                return None, f"INVALID: Stop Loss or Take Profit is inside the broker's minimum distance ({minimum_distance:g})."

            request = {
                "action": mt5.TRADE_ACTION_PENDING,
                "symbol": symbol,
                "volume": volume,
                "type": type_map[order_type],
                "price": entry_price,
                "sl": sl,
                "tp": tp,
                "deviation": 20,
                "magic": magic,
                "comment": comment,
                "type_time": mt5.ORDER_TIME_SPECIFIED if expiry_utc is not None else mt5.ORDER_TIME_GTC,
                "expiration": int(expiry_utc.timestamp()) if expiry_utc is not None else 0,
                "type_filling": mt5.ORDER_FILLING_RETURN,
            }
            result = mt5.order_send(request)
            if result is None:
                return None, f"UNAVAILABLE: order_send returned no result: {mt5.last_error()}."

            placed_code = int(getattr(mt5, "TRADE_RETCODE_PLACED", 10008))
            done_code = int(getattr(mt5, "TRADE_RETCODE_DONE", 10009))
            if int(result.retcode) not in (placed_code, done_code):
                invalid_codes = {
                    int(getattr(mt5, "TRADE_RETCODE_INVALID", 10013)),
                    int(getattr(mt5, "TRADE_RETCODE_INVALID_VOLUME", 10014)),
                    int(getattr(mt5, "TRADE_RETCODE_INVALID_PRICE", 10015)),
                    int(getattr(mt5, "TRADE_RETCODE_INVALID_STOPS", 10016)),
                    int(getattr(mt5, "TRADE_RETCODE_INVALID_EXPIRATION", 10022)),
                }
                prefix = "INVALID" if int(result.retcode) in invalid_codes else "MT5"
                return None, f"{prefix}: MT5 rejected the pending order ({result.retcode}): {result.comment}"

            ticket = int(result.order or 0)
            if ticket <= 0:
                return None, f"UNAVAILABLE: MT5 accepted the request without returning an order ticket ({result.retcode})."
            state = "pending" if int(result.retcode) == placed_code else "executed"
            logger.info("Pending signal order %s for %s: ticket=%s price=%s", state, symbol, ticket, entry_price)
            return {
                "ticket": ticket,
                "state": state,
                "order_type": order_type,
                "price": entry_price,
                "expires_at": expiry_utc.isoformat().replace("+00:00", "Z") if expiry_utc is not None else None,
                "existing": False,
            }, None

    def send_order(
        self,
        symbol: str,
        order_type: str,
        volume: float,
        sl: float = 0.0,
        tp: float = 0.0,
        comment: str = "",
        magic: int = 123456,
        expected_price: Optional[float] = None,
        max_slippage_points: Optional[float] = None,
        min_free_margin_percent: Optional[float] = None,
    ) -> tuple[Optional[int], Optional[str]]:
        """
        Send a market order.
        
        Args:
            symbol: Symbol to trade.
            order_type: "BUY" or "SELL".
            volume: Lot size.
            sl: Stop Loss price.
            tp: Take Profit price.
            comment: Order comment.
            
        Returns:
            Order ticket if successful, None otherwise.
        """
        if not self.connected:
            if not self.initialize():
                message = "MT5 に接続できませんでした"
                return None, message
                
        # Get current price for filling request
        tick = self.get_tick(symbol)
        if tick is None:
            message = f"{symbol} のティック情報を取得できません"
            logger.error(message)
            return None, message
            
        action = mt5.TRADE_ACTION_DEAL
        mt5_type = mt5.ORDER_TYPE_BUY if order_type == "BUY" else mt5.ORDER_TYPE_SELL
        price = tick['ask'] if order_type == "BUY" else tick['bid']

        symbol_info = mt5.symbol_info(symbol)
        point = float(getattr(symbol_info, "point", 0) or 0) if symbol_info is not None else 0.0
        if expected_price is not None and max_slippage_points is not None:
            if not math.isfinite(expected_price) or expected_price <= 0 or point <= 0:
                return None, f"EXECUTION_PROTECTION: Could not verify slippage for {symbol}."
            slippage_points = abs(float(price) - expected_price) / point
            if slippage_points > max_slippage_points:
                return None, (
                    f"EXECUTION_PROTECTION: Slippage is {slippage_points:.1f} points, above the "
                    f"configured limit of {max_slippage_points:.1f} points."
                )

        if min_free_margin_percent is not None:
            if not math.isfinite(min_free_margin_percent) or not 0 <= min_free_margin_percent <= 100:
                return None, "MARGIN_PROTECTION: The free-margin limit is invalid."
            account_info = mt5.account_info()
            if account_info is None:
                return None, "MARGIN_PROTECTION: MT5 account margin data is unavailable."
            required_margin = mt5.order_calc_margin(mt5_type, symbol, volume, price)
            if required_margin is None or not math.isfinite(float(required_margin)) or float(required_margin) < 0:
                return None, f"MARGIN_PROTECTION: MT5 could not estimate margin for {symbol}."
            equity = float(getattr(account_info, "equity", 0) or 0)
            margin_free = float(getattr(account_info, "margin_free", 0) or 0)
            if not math.isfinite(equity) or equity <= 0 or not math.isfinite(margin_free):
                return None, "MARGIN_PROTECTION: MT5 returned invalid equity or free-margin values."
            projected_free_margin = margin_free - float(required_margin)
            minimum_free_margin = equity * min_free_margin_percent / 100.0
            if projected_free_margin < minimum_free_margin:
                return None, (
                    "MARGIN_PROTECTION: The order would leave "
                    f"{projected_free_margin:.2f} {account_info.currency} free margin, below the "
                    f"configured {minimum_free_margin_percent:.2f}% of equity."
                )
        
        base_request = {
            "action": action,
            "symbol": symbol,
            "volume": volume,
            "type": mt5_type,
            "price": price,
            "sl": sl,
            "tp": tp,
            "deviation": max(0, int(math.ceil(max_slippage_points))) if max_slippage_points is not None else 20,
            "magic": magic,   # Magic number
            "comment": self._normalize_order_comment(comment),
            "type_time": mt5.ORDER_TIME_GTC,
        }

        # filling の切り替えは「filling 起因の失敗」のときだけ行う。
        # 例: Invalid stops(10016) は filling を変えても解決しないので、総当たりしない。
        invalid_fill_retcode = getattr(mt5, "TRADE_RETCODE_INVALID_FILL", 10030)

        # まずはデフォルト（type_filling未指定）を試し、
        # 「Unsupported filling mode / Invalid filling」等の場合のみ filling を変えて再試行する。
        fillings = [
            None,
            mt5.ORDER_FILLING_IOC,
            mt5.ORDER_FILLING_FOK,
            mt5.ORDER_FILLING_RETURN,
        ]
        last_error: Optional[str] = None
        for filling in fillings:
            request = dict(base_request)
            if filling is not None:
                request["type_filling"] = filling
            filling_label = "default" if filling is None else str(filling)
            check = mt5.order_check(request)
            if check is None:
                last_error = f"order_check returned no result: {mt5.last_error()}"
                logger.error(last_error)
                break
            check_retcode = int(getattr(check, "retcode", -1))
            check_comment = str(getattr(check, "comment", ""))
            if check_retcode != 0:
                last_error = f"MT5_REJECTED: MT5 order_check failed ({check_retcode}): {check_comment}"
                if check_retcode == int(invalid_fill_retcode) or "filling" in check_comment.lower():
                    last_error = (
                        f"MT5_REJECTED: order_check rejected filling={filling_label} "
                        f"({check_retcode}): {check_comment}"
                    )
                    logger.warning("Order check rejected filling mode: %s", last_error)
                    continue
                if check_retcode == int(getattr(mt5, "TRADE_RETCODE_NO_MONEY", 10019)):
                    return None, f"NO_MONEY: MT5 order_check failed ({check_retcode}): {check_comment}"
                logger.warning(last_error)
                break
            result = mt5.order_send(request)
            if result is None:
                # result=None は通信/端末側の問題の可能性が高く、filling を変えても改善しないことが多い
                error_code = mt5.last_error()
                last_error = f"order_send returned None with filling={filling_label} (error={error_code}). Request: {request}"
                logger.error(last_error)
                break
            if result.retcode == mt5.TRADE_RETCODE_DONE:
                logger.info(f"Order sent successfully: {result.order} (filling={filling_label})")
                return result.order, None
            if int(result.retcode) == int(getattr(mt5, "TRADE_RETCODE_NO_MONEY", 10019)):
                return None, f"NO_MONEY: MT5 rejected the order ({result.retcode}): {result.comment}"
            last_error = f"filling={filling_label} {result.retcode} で失敗: {result.comment}"
            logger.warning("Order send failed: %s", last_error)

            # filling 起因の失敗（Unsupported/Invalid filling）のときだけ次の filling を試す。
            # それ以外（例: Invalid stops）は即座に中断して返す。
            if int(result.retcode) == int(invalid_fill_retcode) or "filling" in str(result.comment).lower():
                continue
            break
        message = last_error or "すべての filling モードで発注に失敗しました"
        return None, message

    def close_position(self, ticket: int) -> tuple[bool, str]:
        """
        Close an existing position.
        Returns: (success, message)
        """
        if not self.connected:
            if not self.initialize():
                return False, "Failed to connect to MT5"
                
        # Get position details to know volume and symbol
        positions = mt5.positions_get(ticket=ticket)
        if positions is None or len(positions) == 0:
            logger.error(f"Position {ticket} not found")
            return False, f"Position {ticket} not found"
            
        pos = positions[0]
        symbol = pos.symbol
        volume = pos.volume
        
        # Determine opposite type
        order_type = mt5.ORDER_TYPE_SELL if pos.type == mt5.ORDER_TYPE_BUY else mt5.ORDER_TYPE_BUY
        
        # Get current price
        tick = self.get_tick(symbol)
        if tick is None:
            return False, f"Failed to get tick for {symbol}"
            
        price = tick['bid'] if order_type == mt5.ORDER_TYPE_SELL else tick['ask']
        
        base_request = {
            "action": mt5.TRADE_ACTION_DEAL,
            "symbol": symbol,
            "volume": volume,
            "type": order_type,
            "position": ticket,
            "price": price,
            "deviation": 20,
            "magic": 123456,
            "comment": "Close position",
            "type_time": mt5.ORDER_TIME_GTC,
        }

        # filling の切り替えは「filling 起因の失敗」のときだけ行う。
        invalid_fill_retcode = getattr(mt5, "TRADE_RETCODE_INVALID_FILL", 10030)

        fillings = [
            None,
            mt5.ORDER_FILLING_IOC,
            mt5.ORDER_FILLING_FOK,
            mt5.ORDER_FILLING_RETURN,
        ]
        last_error: Optional[str] = None
        for filling in fillings:
            request = dict(base_request)
            if filling is not None:
                request["type_filling"] = filling
            filling_label = "default" if filling is None else str(filling)
            result = mt5.order_send(request)
            if result is None:
                error_code = mt5.last_error()
                last_error = f"order_send returned None with filling={filling_label} (error={error_code})"
                logger.error(last_error)
                continue
            if result.retcode == mt5.TRADE_RETCODE_DONE:
                logger.info("Position %s closed successfully (filling=%s)", ticket, filling_label)
                return True, "Success"
            last_error = f"filling={filling_label} {result.retcode} で失敗: {result.comment}"
            logger.warning("Close position failed: %s", last_error)

            # filling 起因の失敗（Unsupported/Invalid filling）のときだけ次の filling を試す。
            # それ以外（例: Invalid stops）は即座に中断して返す。
            if int(result.retcode) == int(invalid_fill_retcode) or "filling" in str(result.comment).lower():
                continue
            break

        message = last_error or "Close position failed"
        return False, message

    def modify_position_by_profit(
        self,
        ticket: int,
        stop_loss_amount: Optional[float],
        take_profit_amount: Optional[float],
        update_sl: bool = True,
        update_tp: bool = True,
    ) -> tuple[bool, str, Optional[dict]]:
        """Convert account-currency targets to price levels and apply them in MT5."""
        if not update_sl and not update_tp:
            return False, "Nothing to update", None
        if (stop_loss_amount is not None and stop_loss_amount <= 0) or (
            take_profit_amount is not None and take_profit_amount <= 0
        ):
            return False, "Profit targets must be positive amounts", None

        if not self.connected and not self.initialize():
            return False, "Failed to connect to MT5", None

        positions = mt5.positions_get(ticket=ticket)
        if positions is None or len(positions) == 0:
            return False, f"Position {ticket} not found", None

        pos = positions[0]
        info = mt5.symbol_info(pos.symbol)
        if info is None:
            return False, f"Could not get symbol information for {pos.symbol}", None

        sl_price = float(pos.sl or 0.0)
        tp_price = float(pos.tp or 0.0)
        if update_sl:
            if stop_loss_amount is None:
                sl_price = 0.0
            else:
                sl_price, error = self._price_for_position_profit(pos, -stop_loss_amount, info)
                if sl_price is None:
                    return False, error or "Could not calculate Stop Loss price", None
        if update_tp:
            if take_profit_amount is None:
                tp_price = 0.0
            else:
                tp_price, error = self._price_for_position_profit(pos, take_profit_amount, info)
                if tp_price is None:
                    return False, error or "Could not calculate Take Profit price", None

        tick = mt5.symbol_info_tick(pos.symbol)
        if tick is None:
            return False, f"Could not get a current quote for {pos.symbol}", None

        is_buy = pos.type == mt5.POSITION_TYPE_BUY
        executable_price = float(tick.bid if is_buy else tick.ask)
        point = float(getattr(info, "point", 0.0) or 0.0)
        minimum_distance = point * int(getattr(info, "trade_stops_level", 0) or 0)
        if update_sl and sl_price > 0:
            valid_sl = (
                sl_price < executable_price and executable_price - sl_price >= minimum_distance
                if is_buy
                else sl_price > executable_price and sl_price - executable_price >= minimum_distance
            )
            if not valid_sl:
                return False, "The calculated Stop Loss is on the wrong side of the current price or inside the broker's minimum stop distance", None
        if update_tp and tp_price > 0:
            valid_tp = (
                tp_price > executable_price and tp_price - executable_price >= minimum_distance
                if is_buy
                else tp_price < executable_price and executable_price - tp_price >= minimum_distance
            )
            if not valid_tp:
                return False, "The calculated Take Profit is on the wrong side of the current price or inside the broker's minimum stop distance", None

        success, message = self.modify_position(
            ticket,
            sl_price if update_sl else None,
            tp_price if update_tp else None,
            update_sl,
            update_tp,
        )
        if not success:
            return False, message, None

        return True, "Success", {"sl_price": sl_price, "tp_price": tp_price}

    def _price_for_position_profit(self, pos, target_profit: float, info) -> tuple[Optional[float], Optional[str]]:
        """Find the closest valid symbol tick whose MT5-calculated P/L reaches the target."""
        if target_profit == 0:
            return None, "Target amount must be greater than zero"

        entry_price = float(pos.price_open)
        if entry_price <= 0:
            return None, "Position has an invalid open price"

        digits = int(getattr(info, "digits", 2) or 0)
        tick_size = float(
            getattr(info, "trade_tick_size", 0.0)
            or getattr(info, "point", 0.0)
            or 10 ** -digits
        )
        if tick_size <= 0:
            return None, "Symbol has an invalid trade tick size"

        is_buy = pos.type == mt5.POSITION_TYPE_BUY
        price_direction = (1 if is_buy else -1) * (1 if target_profit > 0 else -1)
        target_sign = 1 if target_profit > 0 else -1

        def estimated_profit(close_price: float) -> tuple[Optional[float], Optional[str]]:
            value = mt5.order_calc_profit(
                int(pos.type),
                pos.symbol,
                float(pos.volume),
                entry_price,
                close_price,
            )
            if value is None or not math.isfinite(float(value)):
                return None, f"MT5 could not calculate profit for {pos.symbol}: {mt5.last_error()}"
            return float(value), None

        def reaches_target(profit: float) -> bool:
            return (profit - target_profit) * target_sign >= 0

        low_distance = 0.0
        high_distance = tick_size
        bracketed = False
        for _ in range(80):
            candidate_price = entry_price + price_direction * high_distance
            if candidate_price <= 0:
                candidate_price = max(tick_size, 10 ** -digits)
            profit, error = estimated_profit(candidate_price)
            if profit is None:
                return None, error
            if reaches_target(profit):
                bracketed = True
                break
            if candidate_price == max(tick_size, 10 ** -digits):
                return None, "The requested Stop Loss amount cannot be represented by a positive price"
            low_distance = high_distance
            high_distance *= 2

        if not bracketed:
            return None, "Could not find a price for the requested profit amount"

        for _ in range(80):
            middle_distance = (low_distance + high_distance) / 2
            candidate_price = entry_price + price_direction * middle_distance
            profit, error = estimated_profit(candidate_price)
            if profit is None:
                return None, error
            if reaches_target(profit):
                high_distance = middle_distance
            else:
                low_distance = middle_distance

        distance_in_ticks = high_distance / tick_size
        tick_count = max(
            1,
            math.floor(distance_in_ticks + 1e-10)
            if target_profit < 0
            else math.ceil(distance_in_ticks - 1e-10),
        )
        price = round(entry_price + price_direction * tick_count * tick_size, digits)
        if price <= 0:
            return None, "The calculated price is outside the symbol's valid range"
        rounded_profit, error = estimated_profit(price)
        if rounded_profit is None:
            return None, error
        if target_profit < 0 and rounded_profit < target_profit:
            return None, "The requested Stop Loss amount is smaller than the loss for the nearest valid price tick"
        return price, None

    def modify_position(self, ticket: int, sl: Optional[float], tp: Optional[float], update_sl: bool, update_tp: bool) -> tuple[bool, str]:
        """Adjust stop loss / take profit for an existing position."""

        if not update_sl and not update_tp:
            return False, "Nothing to update"

        if not self.connected:
            if not self.initialize():
                return False, "Failed to connect to MT5"

        positions = mt5.positions_get(ticket=ticket)
        if positions is None or len(positions) == 0:
            logger.error(f"Position {ticket} not found")
            return False, f"Position {ticket} not found"

        pos = positions[0]
        symbol = pos.symbol
        action = getattr(mt5, "TRADE_ACTION_SLTP", None)
        if action is None:
            logger.error("MT5 does not support TRADE_ACTION_SLTP")
            return False, "TRADE_ACTION_SLTP not available"

        sl_value = float(pos.sl or 0.0)
        tp_value = float(pos.tp or 0.0)

        if update_sl:
            sl_value = 0.0 if sl is None else float(sl)

        if update_tp:
            tp_value = 0.0 if tp is None else float(tp)

        request = {
            "action": action,
            "position": ticket,
            "symbol": symbol,
            "sl": sl_value,
            "tp": tp_value,
        }

        result = mt5.order_send(request)
        if result is None:
            logger.error("Modify position failed: result is None")
            return False, "order_send returned None"

        if result.retcode != mt5.TRADE_RETCODE_DONE:
            error_msg = f"{result.comment} ({result.retcode})"
            logger.error(f"Modify position failed: {error_msg}")
            return False, error_msg

        logger.info(f"Protection updated for ticket {ticket}")
        return True, "Success"

    def get_market_book(self, symbol: str) -> Optional[List[Dict]]:
        """
        Get market depth (Level 2) data for a symbol.
        Automatically handles subscription.
        """
        if not self.connected:
            if not self.initialize():
                return None

        # Ensure symbol is selected
        if not mt5.symbol_select(symbol, True):
            logger.error(f"Failed to select symbol {symbol}")
            return None

        # Subscribe to market book (must be done to use MarketBookGet)
        if not mt5.market_book_add(symbol):
            logger.error(f"Failed to subscribe to market book for {symbol}: {mt5.last_error()}")
            return None

        # Retrieve the book
        items = mt5.market_book_get(symbol)
        if items is None:
            # Note: Sometimes it returns None if the book is not yet populated
            return []

        result = []
        for item in items:
            result.append({
                "type": "BUY" if item.type == mt5.BOOK_TYPE_BUY else 
                        "SELL" if item.type == mt5.BOOK_TYPE_SELL else 
                        "BUY_LIMIT" if item.type == mt5.BOOK_TYPE_BUY_LIMIT else
                        "SELL_LIMIT" if item.type == mt5.BOOK_TYPE_SELL_LIMIT else "OTHER",
                "price": float(item.price),
                "volume": float(item.volume),
                #"volume_real": float(item.volume_real)
                "volume_dbl": float(item.volume_dbl)
            })
        
        return result

    def get_symbols(self) -> List[str]:
        """Get list of all available symbols in the terminal."""
        if not self.connected:
            self.initialize()
        
        symbols = mt5.symbols_get()
        if symbols is None:
            return []
        return [s.name for s in symbols]
