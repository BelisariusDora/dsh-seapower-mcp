"""Offline unit tests for PR 1 read-only telemetry additions."""
import pathlib
import sys
import unittest
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import api_catalog
import mcp_server


class ReadOnlyTelemetryTests(unittest.TestCase):
    def test_towed_and_ecm_read_tools_dispatch_get_only(self):
        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_towed_sonar_state"]["handler"]({"unit_id": 42})
            m_call.assert_called_once_with("GET", "/units/42/towed", None)

        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_ecm_state"]["handler"]({"unit_id": 42})
            m_call.assert_called_once_with("GET", "/units/42/ecm", None)

    def test_towed_and_ecm_read_tools_marked_read_only_in_catalog(self):
        for name in ("sp_towed_sonar_state", "sp_ecm_state"):
            self.assertIn(name, mcp_server.TOOLS_BY_NAME)
            self.assertIn(name, api_catalog.READ_ONLY)
            self.assertTrue(api_catalog.is_read_only(name, {"unit_id": 1}))
            self.assertTrue(api_catalog.business(name))

    def test_towed_and_ecm_write_tools_registered_in_pr2(self):
        self.assertIn("sp_towed_sonar", mcp_server.TOOLS_BY_NAME)
        self.assertIn("sp_ecm", mcp_server.TOOLS_BY_NAME)
        self.assertFalse(api_catalog.is_read_only("sp_towed_sonar", {"unit_id": 1, "action": "deploy"}))
        self.assertFalse(api_catalog.is_read_only("sp_ecm", {"unit_id": 1, "action": "cease"}))

    def test_api_cs_towed_ecm_routes_and_table_from_compat(self):
        api_src = (ROOT / "src" / "Api.cs").read_text(encoding="utf-8")
        # towed and ecm support GET (read) and POST (command).
        self.assertIn('if (op == "towed")', api_src)
        self.assertIn('if (op == "ecm")', api_src)
        # tableFrom stays int or null; tableSource reports "player_taskforce" / "unit".
        self.assertIn('t["tableFrom"] = JValue.CreateNull();', api_src)
        self.assertIn('t["tableSource"] = "player_taskforce";', api_src)
        self.assertIn('t["tableSource"] = "unit";', api_src)
        # vertical readback includes Unity -> feet/meters conversions.
        self.assertIn('o["desiredAltitudeFeet"]', api_src)
        self.assertIn('SeaPower.Utils.unityHeightToFeet', api_src)

    def test_extensions_cs_active_fire_count_fix(self):
        ext_src = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        self.assertIn("fireCount = cf != null ? cfCount : fc;", ext_src)
        self.assertIn("BuildUnitDamageDetail", ext_src)
        self.assertIn("BuildUnitFuelDetail", ext_src)
        self.assertIn("AppendUnitHealthSummary", ext_src)

    def test_unit_docs_align_with_v2_intel_policy(self):
        # Under v2 IntelPolicy.Decide returns Full; sp_units/sp_unit descriptions must not
        # falsely promise that foreign hulls are always null/redacted in v2.
        unit_desc = mcp_server.TOOLS_BY_NAME["sp_unit"]["description"]
        units_desc = mcp_server.TOOLS_BY_NAME["sp_units"]["description"]
        self.assertIn("v2 full-telemetry IntelPolicy", unit_desc)
        self.assertIn("v2 full-telemetry IntelPolicy", units_desc)
        self.assertNotIn("foreign hulls return null", unit_desc.lower())


if __name__ == "__main__":
    unittest.main()
