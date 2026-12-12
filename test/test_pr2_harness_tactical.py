"""Offline tests for PR 2: Harness boundary alignment (P0/P1/P2) and tactical write commands."""
import pathlib
import sys
import unittest
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import api_catalog
import mcp_server
import ticket_api
from ticket_presentation import evidence


def _fake_bridge(world_key="g1:1", hold=False, ticket_id="t1"):
    def _call(method, path, body=None):
        if path == "/comms/state":
            return {"ok": True, "data": {"worldKey": world_key, "hold": hold}}
        if path == "/tickets":
            return {"ok": True, "data": {"tickets": [{"id": ticket_id, "status": "running"}]}}
        raise AssertionError(f"Unexpected bridge call: {method} {path}")
    return _call


def _ticket(resources, tools=None):
    return {
        "id": "t1",
        "worldKey": "g1:1",
        "status": "running",
        "task": "test",
        "completion": "recorded",
        "detail": "",
        "command": {
            "kind": "mcp_task",
            "tools": tools or ["*"],
            "resources": resources,
            "max_calls": 10,
        },
        "predicate": {"kind": "execution_recorded"},
    }


class HarnessScopeTests(unittest.TestCase):
    """P0 #1: multi-unit/formation/global writes cannot slip past single-unit ticket scopes."""

    def test_formation_true_requires_world_scope(self):
        t_unit = _ticket(["unit:101"])
        t_world = _ticket(["world"])
        bridge = _fake_bridge()

        cases = [
            ("sp_engage", {"unit_id": 101, "track_id": 7001, "formation": True}),
            ("sp_identify", {"unit_id": 101, "track_id": 7001, "formation": True}),
            ("sp_towed_sonar", {"unit_id": 101, "action": "deploy", "formation": True}),
            ("sp_altitude", {"unit_id": 101, "feet": 10000, "formation": True}),
            ("sp_weapon_status", {"unit_id": 101, "status": "free", "formation": True}),
        ]
        for name, args in cases:
            with self.assertRaisesRegex(ValueError, "outside the declared resource scope", msg=name):
                ticket_api.guard(t_unit, name, args, bridge)
            # Allowed when ticket holds world scope.
            ticket_api.guard(t_world, name, args, bridge)

    def test_single_unit_writes_without_formation_allowed_on_unit_scope(self):
        t_unit = _ticket(["unit:101"])
        bridge = _fake_bridge()
        for name, args in [
            ("sp_engage", {"unit_id": 101, "track_id": 7001}),
            ("sp_identify", {"unit_id": 101, "track_id": 7001}),
            ("sp_towed_sonar", {"unit_id": 101, "action": "deploy"}),
            ("sp_altitude", {"unit_id": 101, "feet": 10000}),
            ("sp_cut_wires", {"unit_id": 101}),
            ("sp_cavitation", {"unit_id": 101, "forbid": False}),
            ("sp_sub_masts", {"unit_id": 101, "retract_all": True}),
            ("sp_dip_sonar", {"unit_id": 101, "lat": -48.0, "lon": -65.0}),
            ("sp_ecm", {"unit_id": 101, "action": "cease"}),
        ]:
            ticket_api.guard(t_unit, name, args, bridge)

    def test_formation_edit_and_camera_write_require_world_even_with_unit_id(self):
        t_unit = _ticket(["unit:101"])
        t_world = _ticket(["world"])
        bridge = _fake_bridge()

        for name, args in [
            ("sp_formation_edit", {"action": "swap_leader", "unit_id": 101}),
            ("sp_formation_edit", {"action": "set_spacing", "unit_id": 101, "spacing": 2.0}),
            ("sp_camera", {"unit_id": 101, "mode": "follow"}),
            ("sp_camera", {"unit_id": 101, "optical": "periscope"}),
        ]:
            with self.assertRaisesRegex(ValueError, "outside the declared resource scope", msg=name):
                ticket_api.guard(t_unit, name, args, bridge)
            ticket_api.guard(t_world, name, args, bridge)

        # Read-only sp_camera({}) passes on a unit-only ticket.
        ticket_api.guard(t_unit, "sp_camera", {}, bridge)

    def test_sp_group_forbids_formation_true(self):
        with mock.patch.object(mcp_server, "call") as m_call:
            res = mcp_server.TOOLS_BY_NAME["sp_group"]["handler"]({
                "op": "engage", "ids": [101, 102], "track_id": 7001, "formation": True
            })
            self.assertFalse(res["ok"])
            self.assertEqual(res["error"]["code"], "bad_value")
            m_call.assert_not_called()


class ValidateOnlyAndCatalogTests(unittest.TestCase):
    """P1 #5: validate_only is never reported as confirmed write; camera read_only matches dispatch."""

    def test_camera_read_only_matches_dispatch_for_validate_only(self):
        self.assertTrue(api_catalog.is_read_only("sp_camera", {}))
        self.assertFalse(api_catalog.is_read_only("sp_camera", {"validate_only": True}))
        self.assertFalse(api_catalog.is_read_only("sp_camera", {"unit_id": 5}))

        with mock.patch.object(mcp_server, "call", return_value={"ok": True}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_camera"]["handler"]({})
            m_call.assert_called_once_with("GET", "/camera")

        with mock.patch.object(mcp_server, "call", return_value={"ok": True}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_camera"]["handler"]({"validate_only": True})
            m_call.assert_called_once_with("POST", "/camera", {"validate_only": True})

    def test_ticket_presentation_treats_any_validate_only_as_read(self):
        t = _ticket(["world"])
        for tool_name in ("sp_engage", "sp_camera", "sp_ecm", "sp_towed_sonar",
                          "sp_formation_edit", "sp_cut_wires", "sp_cavitation"):
            row = {
                "call_id": "c1",
                "name": tool_name,
                "arguments": {"unit_id": 101, "validate_only": True},
                "status": "succeeded",
                "readOnly": False,
                "at": 1,
                "receipt": {"ok": True, "data": {"validated": True, "executed": False}},
            }
            ev = evidence(t, [row])
            self.assertEqual([], ev["confirmedCommands"], msg=tool_name)
            self.assertEqual([], ev["unconfirmedWrites"], msg=tool_name)
            self.assertEqual(1, ev["readCount"], msg=tool_name)

    def test_tactical_tool_dispatches(self):
        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_engage"]["handler"]({"unit_id": 10, "track_id": 7001, "allow_unknown": True})
            m_call.assert_called_once_with("POST", "/units/10/engage", {"track_id": 7001, "allow_unknown": True})

        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_cut_wires"]["handler"]({"unit_id": 61})
            m_call.assert_called_once_with("POST", "/units/61/cut_wires", {})

        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_cavitation"]["handler"]({"unit_id": 61, "forbid": False})
            m_call.assert_called_once_with("POST", "/units/61/cavitation", {"forbid": False})

        with mock.patch.object(mcp_server, "call", return_value={"ok": True, "data": {}}) as m_call:
            mcp_server.TOOLS_BY_NAME["sp_altitude"]["handler"]({"unit_id": 70, "feet": 35000, "formation": True})
            m_call.assert_called_once_with("POST", "/units/70/altitude", {"feet": 35000.0, "formation": True})


class BridgeSourceInvariantTests(unittest.TestCase):
    """Static verification of P1 #4, P1 #5, P1 #6, and P2 C# fixes."""

    def test_environment_preserves_rng_and_layer_cache(self):
        ext = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        self.assertIn("UnityEngine.Random.State savedRng = UnityEngine.Random.state;", ext)
        self.assertIn("UnityEngine.Random.state = savedRng;", ext)
        self.assertIn("layerDict.Remove(tile);", ext)

    def test_validate_only_checks_precede_mutations_and_return_executed_false(self):
        ext = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        # SubmarineCavitation checks null BEFORE validateOnly.
        cav_idx = ext.index("internal static JObject SubmarineCavitation")
        cav_end = ext.index("internal static int SafeWiresInUse")
        cav_body = ext[cav_idx:cav_end]
        self.assertLess(cav_body.index("sub.CavitationForbidden == null"), cav_body.index("if (validateOnly)"))

        # CameraCommand checks no_selected_unit BEFORE validateOnly and BEFORE switchToObject.
        cam_idx = ext.index("internal static JObject CameraCommand")
        cam_end = ext.index("internal static bool IsValidAmmoTypeName")
        cam_body = ext[cam_idx:cam_end]
        self.assertLess(cam_body.index("no_selected_unit"), cam_body.index("if (validateOnly)"))
        self.assertLess(cam_body.index("no_selected_unit"), cam_body.index("switchToObject"))

        # Every `o["validated"] = true;` in Extensions.cs is accompanied by `o["executed"] = false;`.
        lines = ext.splitlines()
        for i, line in enumerate(lines):
            if 'o["validated"] = true;' in line:
                window = "\n".join(lines[max(0, i - 1):min(len(lines), i + 3)])
                self.assertIn('o["executed"] = false;', window, msg=f"Missing executed=false near line {i+1}")

    def test_ecm_idempotency_and_unit_type_gate_registration(self):
        ext = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        self.assertIn("IsAlreadyJammingTarget(u, targetObj)", ext)
        self.assertIn('o["alreadyJamming"] = true;', ext)

        gate = (ROOT / "src" / "UnitTypeGate.cs").read_text(encoding="utf-8")
        for op in ("altitude", "engage", "towed", "dip_sonar", "ecm", "masts", "cut_wires", "cavitation"):
            self.assertIn(f'"{op}"', gate, msg=f"UnitTypeGate missing {op}")


if __name__ == "__main__":
    unittest.main()
