import unittest
from types import SimpleNamespace
from unittest.mock import patch

import mt5_bridge.mt5_handler as handler_module
from mt5_bridge.mt5_handler import MT5Handler


class FillingModeBridge:
    TRADE_ACTION_DEAL = 1
    ORDER_TYPE_BUY = 0
    ORDER_TYPE_SELL = 1
    ORDER_FILLING_FOK = 0
    ORDER_FILLING_IOC = 1
    ORDER_FILLING_RETURN = 2
    ORDER_TIME_GTC = 0
    TRADE_RETCODE_DONE = 10009
    TRADE_RETCODE_INVALID_FILL = 10030
    TRADE_RETCODE_NO_MONEY = 10019

    def __init__(self) -> None:
        self.checked_fillings: list[int | None] = []
        self.sent_fillings: list[int | None] = []

    def symbol_info(self, symbol: str) -> SimpleNamespace:
        return SimpleNamespace(point=0.01)

    def order_check(self, request: dict) -> SimpleNamespace:
        filling = request.get("type_filling")
        self.checked_fillings.append(filling)
        if filling is None:
            return SimpleNamespace(retcode=10030, comment="Unsupported filling mode")
        return SimpleNamespace(retcode=0, comment="Done")

    def order_send(self, request: dict) -> SimpleNamespace:
        self.sent_fillings.append(request.get("type_filling"))
        return SimpleNamespace(retcode=10009, order=42, comment="Done")


class OrderFillingTests(unittest.TestCase):
    def test_send_order_retries_order_check_with_explicit_filling_mode(self) -> None:
        bridge = FillingModeBridge()
        handler = MT5Handler()
        handler.connected = True
        handler.get_tick = lambda symbol: {"bid": 2000.0, "ask": 2000.5}

        with patch.object(handler_module, "mt5", bridge):
            ticket, error = handler.send_order("XAUUSD", "BUY", 0.01)

        self.assertEqual(ticket, 42)
        self.assertIsNone(error)
        self.assertEqual(bridge.checked_fillings, [None, bridge.ORDER_FILLING_IOC])
        self.assertEqual(bridge.sent_fillings, [bridge.ORDER_FILLING_IOC])
