"""Exercise the actual set-deployment path without Unity or campaign files."""
import os
import pathlib
import subprocess
import tempfile
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[1]
CSC = pathlib.Path(os.environ.get("WINDIR", "C:/Windows")) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
SOURCE = (ROOT / "src/Campaign.cs").read_text(encoding="utf-8")


def section(start, end):
    offset = SOURCE.index(start)
    return SOURCE[offset:SOURCE.index(end, offset)]


class CampaignReplacementTests(unittest.TestCase):
    def test_staging_uses_mission_rules_without_mutating_the_roster(self):
        stage = section("private static string StageReplacementPlan(", "private static Dictionary<string, string> ReadShipPlan(")
        for member in ("IsScreenStation", "PlacementSection", "TryBuildMissionDropPlan", "CanApplyMissionShipPlan"):
            self.assertIn('"' + member + '"', stage)
        for member in ("ChangeMissionShipPlan", "ResetMissionDeployment", "SaveMissionShipPlan"):
            self.assertNotIn('"' + member + '"', stage)

    @unittest.skipUnless(CSC.is_file(), "requires the bridge's .NET Framework compiler")
    def test_replacement_bucket_and_rollback(self):
        # No ChangeMissionShipPlan or ResetMissionDeployment on the stub. Either call
        # would change the live roster before validation and must fail this test.
        harness = """
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Plan = System.Collections.Generic.Dictionary<string,string>;
using JObject = System.Collections.Generic.Dictionary<string,object>;
using JArray = System.Collections.Generic.List<object>;
using SeapowerUI.ViewModels;
class ApiException : Exception {
    public ApiException(int code, string tag, string detail, bool retry) : base(detail) {}
}
class LinearCampaignEvent { public bool IsComplete { get; set; } }
namespace SeapowerUI.ViewModels {
    class TaskForceDeploymentZoneRules {
        public bool IsScreenStation { get; set; }
        public string PlacementSection { get; set; }
        static object OpenCampaignIni() { return new object(); }
        static TaskForceDeploymentZoneRules[] Read(object ini, LinearCampaignEvent mission, object data) {
            return new [] {
                new TaskForceDeploymentZoneRules { PlacementSection = "Taskforce1Vessel6" },
                new TaskForceDeploymentZoneRules { PlacementSection = "Taskforce1Vessel7", IsScreenStation = true },
                new TaskForceDeploymentZoneRules { PlacementSection = "AnotherSlot", IsScreenStation = true }
            };
        }
    }
}
class LinearCampaignMapViewModel {
    public Plan Live = new Plan { { "original", "Taskforce1Vessel6" } };
    public int Saves;
    public bool Reject, Drift, BadSlot;
    public string MissionDeploymentFeedback { get { return null; } }
    Plan GetMissionShipPlan() { return Live; }
    Plan CreateAutomaticMissionShipPlan(LinearCampaignEvent m, bool b) { return new Plan { { "auto", "Taskforce1Vessel6" } }; }
    bool TryBuildMissionDropPlan(IReadOnlyDictionary<string,string> before, IEnumerable<string> ids,
        string zone, IReadOnlyList<TaskForceDeploymentZoneRules> rules, out Plan plan) {
        if (zone != "__replacement_screen") throw new Exception("wrong bucket");
        plan = new Plan((Plan)before);
        int slot = BadSlot ? 0 : 1;
        foreach (string id in ids) {
            if (slot >= rules.Count) return false;
            plan[id] = rules[slot++].PlacementSection;
        }
        return true;
    }
    bool CanApplyMissionShipPlan(Plan oldPlan, Plan next, object rules, object source, int? limits) { return !Reject; }
    void SaveMissionShipPlan(LinearCampaignEvent m, Plan oldPlan, Plan next) {
        Live = new Plan(next);
        Saves++;
        if (Drift && Saves == 1) Live["a"] = "Taskforce1Vessel6";
    }
}
class Test {
    static Type ModeRulesType() { return typeof(TaskForceDeploymentZoneRules); }
    static Assembly GameAsm = typeof(Test).Assembly;
    static bool HasExistingCampaignStateIni() { return true; }
    static void TryRefreshAirborne(LinearCampaignMapViewModel vm) {}
    static void AppendDeploymentPostState(JObject o, LinearCampaignMapViewModel vm) {}
    static string NullIfEmpty(string s) { return string.IsNullOrEmpty(s) ? null : s; }
    static string Tok(string s) { return s; }
    """ + section("private static readonly BindingFlags AnyInst", "private static readonly char[] BadSaveChars") + """
    """ + section("private static bool PlansEqual(", "        // ===") + """
    """ + section("private static JObject Refusal(", "private static int ReadIntProp(") + """
    """ + section("private const string ReplacementScreen", "private static void RecordShipZoneChoices(") + """
    static JObject Deploy(LinearCampaignMapViewModel vm, Plan desired, bool validateOnly, bool clearFirst) {
        LinearCampaignEvent selectedEv = new LinearCampaignEvent();
        JObject o = new JObject();
        """ + section("// Group unassignments first", "        // ===") + """
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
    static void Main() {
        var vm = new LinearCampaignMapViewModel();
        var req = new Plan { { "a", ReplacementScreen } };
        Check((bool)Deploy(vm, req, true, true)["validated"] && vm.Saves == 0, "dry run");
        Check((bool)Deploy(vm, req, false, false)["verified"] && vm.Saves == 1, "single ship");
        Check(vm.Live["a"] == "Taskforce1Vessel7" && vm.Live.ContainsKey("original"), "native station");
        req["b"] = ReplacementScreen;
        req["auto"] = null;
        req["other"] = "Taskforce1Vessel6";
        Check((bool)Deploy(vm, req, false, true)["verified"] && vm.Saves == 2, "mixed group");
        Check(vm.Live.Count == 3 && vm.Live["a"] != vm.Live["b"] && vm.Live.ContainsKey("other"), "distinct slots");
        var old = new Plan(vm.Live);
        req["c"] = ReplacementScreen;
        Check((bool)Deploy(vm, req, false, true)["refused"] && vm.Saves == 2, "capacity");
        req.Remove("c");
        vm.Reject = true;
        Check((bool)Deploy(vm, req, false, false)["refused"] && vm.Saves == 2, "eligibility");
        vm.Reject = false;
        vm.BadSlot = true;
        Check((bool)Deploy(vm, req, false, false)["refused"] && vm.Saves == 2, "non-screen vessel");
        vm.BadSlot = false;
        vm.Drift = true;
        vm.Saves = 0;
        var failure = Deploy(vm, req, false, false);
        Check((bool)failure["rolledBack"] && !(bool)failure["partialWrite"], "rollback flags");
        Check(vm.Saves == 2 && PlansEqual(old, vm.Live), "rollback restored prior plan");
        var stations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AnotherSlot" };
        Check(MatchesDestination(ReplacementScreen, "anotherslot", stations), "case");
        Check(!MatchesDestination(ReplacementScreen, "Taskforce1Vessel7", stations), "stale slot");
        Check(!MatchesDestination(ReplacementScreen, null, stations), "missing assignment");
        Check(!MatchesDestination("A", "AnotherSlot", stations), "ordinary zone");
        Check(MatchesDestination(null, "", stations), "unassign");
    }
}
"""
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / "replacement.cs"
            path.write_text(harness, encoding="utf-8")
            subprocess.run([CSC, "/nologo", "/langversion:5", path], cwd=directory, check=True)
            subprocess.run([path.with_suffix(".exe")], cwd=directory, check=True)


if __name__ == "__main__":
    unittest.main()
