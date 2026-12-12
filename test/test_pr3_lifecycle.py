"""Offline tests for PR 3: Mission & Campaign Lifecycle isolation, scene safety, and C# invariants."""
import pathlib
import re
import sys
import tempfile
import time
import unittest
import uuid
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import api_catalog
import mcp_server
import ticket_api
import ticket_predicates
from ticket_store import TicketStore


LIFECYCLE_WRITES = (
    "sp_mission_load",
    "sp_campaign_select",
    "sp_campaign_ack",
    "sp_campaign_deploy",
    "sp_campaign_airborne",
    "sp_campaign_save",
    "sp_campaign_load",
    "sp_campaign_play",
)

LIFECYCLE_READS = (
    "sp_mission",
    "sp_mission_events",
    "sp_popups",
    "sp_campaign_deployment",
)


def _fake_bridge(world_key="g1:1", hold=False, ticket_id="t1"):
    def _call(method, path, body=None):
        if path == "/comms/state":
            return {"ok": True, "data": {"worldKey": world_key, "hold": hold}}
        if path == "/tickets":
            return {"ok": True, "data": {"tickets": [{"id": ticket_id, "status": "running"}]}}
        raise AssertionError(f"Unexpected bridge call: {method} {path}")
    return _call


def _ticket(resources, tools=None, ticket_id="t1"):
    return {
        "id": ticket_id,
        "worldKey": "g1:1",
        "status": "running",
        "hidden": False,
        "reportToken": "tok-secret",
        "deadlineAt": int(time.time() * 1000) + 60_000,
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


class LifecycleIsolationTests(unittest.TestCase):
    """P0 #1 / #2: cross-world mission/campaign lifecycle writes stay outside tactical worker tickets."""

    def test_catalog_flags_lifecycle_and_readonly_tools(self):
        for name in LIFECYCLE_WRITES:
            self.assertIn(name, api_catalog.LIFECYCLE)
            self.assertFalse(api_catalog.tactical_wildcard(name), name)
            self.assertFalse(api_catalog.is_read_only(name, {}), name)
        for name in LIFECYCLE_READS:
            self.assertNotIn(name, api_catalog.LIFECYCLE)
            self.assertTrue(api_catalog.tactical_wildcard(name), name)
            self.assertTrue(api_catalog.is_read_only(name, {}), name)
        # In-mission popup/save helpers remain available to tactical workflows.
        self.assertTrue(api_catalog.tactical_wildcard("sp_popup_ack"))
        self.assertTrue(api_catalog.tactical_wildcard("sp_mission_save"))
        self.assertFalse(api_catalog.is_read_only("sp_popup_ack", {}))
        self.assertFalse(api_catalog.is_read_only("sp_mission_save", {"name": "x"}))

    def test_task_contract_rejects_explicit_lifecycle_tools(self):
        for name in LIFECYCLE_WRITES:
            with self.assertRaisesRegex(ValueError, "lifecycle", msg=name):
                ticket_predicates.task_contract(
                    {"kind": "mcp_task", "tools": [name], "resources": ["world"], "max_calls": 5},
                    {"kind": "execution_recorded"},
                )

    def test_worker_wildcard_ticket_cannot_invoke_lifecycle_tools(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            store = TicketStore(root / "journal.jsonl")
            created = store.apply(
                {
                    "op": "create",
                    "requestId": str(uuid.uuid4()),
                    "worldKey": "g1:1",
                    "title": "wild",
                    "task": "test wildcard isolation",
                    "completion": "recorded",
                    "command": {"kind": "mcp_task", "tools": ["*"], "resources": ["world"]},
                },
                "g1:1",
            )
            tid = created["id"]
            store.change(store.get(tid), status="running")
            live = store.get(tid)
            for name in LIFECYCLE_WRITES:
                with self.assertRaisesRegex(ValueError, "API outside ticket tool scope", msg=name):
                    ticket_api.invoke(
                        {
                            "ticket_id": tid,
                            "report_token": live["reportToken"],
                            "call_id": "c-" + name,
                            "name": name,
                            "arguments": {},
                        },
                        root=root,
                        bridge=_fake_bridge(ticket_id=tid),
                    )

    def test_sp_raw_cannot_bypass_lifecycle_boundary(self):
        t_world = _ticket(["world"])
        bridge = _fake_bridge()
        for path in ("/mission/load", "/campaign/play", "/campaign/ack", "/campaign/load", "/campaign/deploy"):
            with self.assertRaisesRegex(ValueError, "lifecycle boundary", msg=path):
                ticket_api.guard(t_world, "sp_raw", {"method": "POST", "path": path, "body": {}}, bridge)
        # Read-only GET on /mission and /campaign/deployment remains allowed.
        ticket_api.guard(t_world, "sp_raw", {"method": "GET", "path": "/mission"}, bridge)
        ticket_api.guard(t_world, "sp_raw", {"method": "GET", "path": "/campaign/deployment"}, bridge)

    def test_catalog_describe_reports_worker_allowed_and_lifecycle(self):
        desc = api_catalog.describe({"names": ["sp_mission_load", "sp_campaign_play", "sp_mission"]})
        by_name = {item["name"]: item for item in desc["tools"]}
        self.assertFalse(by_name["sp_mission_load"]["workerAllowed"])
        self.assertTrue(by_name["sp_mission_load"]["lifecycle"])
        self.assertFalse(by_name["sp_campaign_play"]["workerAllowed"])
        self.assertTrue(by_name["sp_campaign_play"]["lifecycle"])
        self.assertTrue(by_name["sp_mission"]["workerAllowed"])
        self.assertFalse(by_name["sp_mission"]["lifecycle"])


class McpLifecycleDispatchTests(unittest.TestCase):
    """Verify PR 3 MCP tool schemas, timeouts, and HTTP dispatch."""

    def test_campaign_load_has_no_dead_force_parameter(self):
        spec = mcp_server.TOOLS_BY_NAME["sp_campaign_load"]
        props = spec["inputSchema"]["properties"]
        self.assertIn("path", props)
        self.assertIn("validate_only", props)
        self.assertNotIn("force", props)
        with mock.patch.object(mcp_server, "call", return_value={"ok": True}) as m_call:
            spec["handler"]({"path": "uk03.sav", "force": True, "validate_only": True})
            m_call.assert_called_once_with("POST", "/campaign/load", {"path": "uk03.sav", "validate_only": True})

    def test_timeout_for_lifecycle_routes(self):
        for path in ("/mission/load", "/mission/save", "/campaign/load", "/campaign/save", "/campaign/play", "/campaign/ack"):
            self.assertGreaterEqual(mcp_server.timeout_for(path), 30.0, path)

    def test_mission_and_campaign_tool_dispatch(self):
        cases = [
            ("sp_mission", {}, "GET", "/mission", None),
            ("sp_mission_events", {"limit": 20}, "GET", "/mission/events?limit=20", None),
            ("sp_popups", {}, "GET", "/mission/popups", None),
            ("sp_popup_ack", {"action": "primary", "validate_only": True},
             "POST", "/mission/popups/ack", {"action": "primary", "validate_only": True}),
            ("sp_mission_save", {"name": "snap1", "validate_only": True},
             "POST", "/mission/save", {"name": "snap1", "validate_only": True}),
            ("sp_mission_load", {"reload": True, "validate_only": True},
             "POST", "/mission/load", {"reload": True, "validate_only": True}),
            ("sp_campaign_deployment", {}, "GET", "/campaign/deployment", None),
            ("sp_campaign_deploy", {"mode": "auto", "validate_only": True},
             "POST", "/campaign/deploy", {"mode": "auto", "validate_only": True}),
            ("sp_campaign_airborne", {"mode": "clear", "validate_only": True},
             "POST", "/campaign/airborne", {"mode": "clear", "validate_only": True}),
            ("sp_campaign_select", {"index": 3, "validate_only": True},
             "POST", "/campaign/select", {"index": 3, "validate_only": True}),
            ("sp_campaign_ack", {"action": "reinforcements"},
             "POST", "/campaign/ack", {"action": "reinforcements"}),
            ("sp_campaign_ack", {"action": "advance_timeline", "eventName": "Mission12", "validate_only": True},
             "POST", "/campaign/ack", {"action": "advance_timeline", "eventName": "Mission12", "validate_only": True}),
            ("sp_campaign_play", {"validate_only": True},
             "POST", "/campaign/play", {"validate_only": True}),
            ("sp_campaign_save", {"name": "c1", "mark_as_last": False, "validate_only": True},
             "POST", "/campaign/save", {"name": "c1", "mark_as_last": False, "validate_only": True}),
        ]
        for tool_name, args, exp_method, exp_path, exp_body in cases:
            with mock.patch.object(mcp_server, "call", return_value={"ok": True}) as m_call:
                mcp_server.TOOLS_BY_NAME[tool_name]["handler"](args)
                if exp_body is None:
                    m_call.assert_called_once_with(exp_method, exp_path)
                else:
                    m_call.assert_called_once_with(exp_method, exp_path, exp_body)


class CSharpLifecycleInvariantsTests(unittest.TestCase):
    """Static checks ensuring PR 3 P0/P1/P2 fixes stay intact in src/*.cs."""

    def test_session_clock_and_debrief_are_separate_from_legacy_fields(self):
        src = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        mission = src[src.index("internal static JObject MissionState()"):src.index("internal static JObject MissionEvents(")]
        self.assertIn('o["elapsedSeconds"] = inMission ? GameTime.missionElapsedTime : 0.0;', mission)
        self.assertIn('o["missionSeconds"] = inMission ? GameTime.missionSessionTime : 0.0;', mission)
        self.assertIn('o["worldGeneration"] = SessionRegistry.WorldGeneration;', mission)
        self.assertIn('o["missionEnded"] = mm.MissionEnded;', mission)
        self.assertIn('o["debriefOpen"] = inMission && GetActiveDebriefViewModel() != null;', mission)
        popups = src[src.index("internal static JObject PopupsState()"):]
        self.assertIn('o["debriefOpen"] = GetActiveDebriefViewModel() != null;', popups)

    def test_api_routes_mission_and_campaign_after_require_stable(self):
        src = (ROOT / "src" / "Api.cs").read_text(encoding="utf-8")
        req_pos = src.index('if (!isGet) SessionRegistry.RequireStable(method + " " + path);')
        mission_pos = src.index('if (head == "mission")')
        campaign_pos = src.index('if (head == "campaign")')
        self.assertGreater(mission_pos, req_pos)
        self.assertGreater(campaign_pos, req_pos)

    def test_extensions_mission_lifecycle_invariants(self):
        src = (ROOT / "src" / "Extensions.cs").read_text(encoding="utf-8")
        # Reentrancy guard + sceneLoaded/sceneUnloaded hooks + LoadScreen/SaveLoad checks
        self.assertIn("RequireNoSceneTransitionInProgress(", src)
        self.assertIn("SceneManager.sceneLoaded += OnSceneLoadedClearTransition;", src)
        self.assertIn("SceneManager.sceneUnloaded += OnSceneUnloadedClearTransition;", src)
        self.assertIn("IsSceneTransitionFlagActive()", src)
        self.assertIn('o["sceneTransitionInProgress"] = IsSceneTransitionFlagActive() || IsLoadScreenActive() || IsSaveLoadInProgress();', src)
        self.assertIn("ClearSceneTransition();", src)
        self.assertIn("IsSaveLoadInProgress()", src)
        # Native mid-mission load uses UnloadMissionAndReload, and exit uses ButtonExit_Click
        self.assertIn("Singleton<MissionManager>.Instance.UnloadMissionAndReload();", src)
        self.assertIn('InvokeRequired(debriefVm, "ButtonExit_Click", new object[0]);', src)
        self.assertIn("if (mm.MissionEnded && existingDebrief == null)", src)
        # MissionSave appends .sav and refuses empty savedPath
        self.assertIn('if (!name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))', src)
        self.assertIn("if (string.IsNullOrEmpty(savedPath))", src)
        # MissionEvents emits monotonic seq
        self.assertIn('row["seq"] = count - 1 - i;', src)
        # Every validated=true dry-run sets executed=false
        for match in re.finditer(r'\[["\']validated["\']\]\s*=\s*true;', src):
            window = src[match.start():match.start() + 120]
            self.assertIn('["executed"] = false;', window)

    def test_campaign_lifecycle_invariants(self):
        src = (ROOT / "src" / "Campaign.cs").read_text(encoding="utf-8")
        # GET /campaign/deployment guards against disk creation
        self.assertIn("bool hasStateIni = HasExistingCampaignStateIni();", src)
        self.assertIn("_campaignStateIniCache", src)
        self.assertIn("_campaignTempFilePath", src)
        self.assertIn("BuildStartingAirborneJson(vm, selectedEv, hasStateIni);", src)
        # POST /campaign/deploy snapshots beforePlan and rolls back via SaveMissionShipPlan
        self.assertIn("Dictionary<string, string> beforePlan =", src)
        self.assertIn('InvokeMethod(vm, "SaveMissionShipPlan", new object[] { selectedEv, after, beforePlan });', src)
        self.assertIn('o["rolledBack"] = rolledBack;', src)
        self.assertIn('o["partialWrite"] = !rolledBack;', src)
        # PlayCommand.CanExecute and scene transition guard run BEFORE validateOnly
        play_fn = src[src.index("internal static JObject PlaySelectedMission"):src.index("internal static JObject LoadCampaign")]
        self.assertLess(play_fn.index("RequireNoSceneTransitionInProgress"), play_fn.index("if (validateOnly)"))
        self.assertLess(play_fn.index("PlayCommand.CanExecute(null)"), play_fn.index("if (validateOnly)"))
        # LoadCampaign has no dead "force" field and checks transition guard before validateOnly
        load_fn = src[src.index("internal static JObject LoadCampaign"):src.index("internal static JObject SaveCampaign")]
        self.assertIn('new string[] { "path", "validate_only" }', load_fn)
        self.assertNotIn('"force"', load_fn)
        self.assertLess(load_fn.index("RequireNoSceneTransitionInProgress"), load_fn.index("if (validateOnly)"))
        # SaveCampaign & SelectMission turn silent false into refusal
        self.assertIn("if (!saved)", src)
        self.assertIn("if (!isSelected)", src)
        # Every validated=true dry-run sets executed=false
        for match in re.finditer(r'\["validated"\]\s*=\s*true;', src):
            window = src[match.start():match.start() + 120]
            self.assertIn('["executed"] = false;', window)


if __name__ == "__main__":
    unittest.main()
