"""Compile the deployment reader and destination resolver against offline map and checklist fixtures."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


CSC = Path(os.environ.get("WINDIR", "C:/Windows")) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
SOURCE = (Path(__file__).resolve().parents[1] / "src/Campaign.cs").read_text(encoding="utf-8")


def section(start, end):
    offset = SOURCE.index(start)
    return SOURCE[offset:SOURCE.index(end, offset)]


class CampaignZoneTests(unittest.TestCase):
    @unittest.skipUnless(CSC.is_file(), "requires the bridge's .NET Framework compiler")
    def test_read_and_write_destinations_agree_for_fixed_slots_and_checklist_groups(self):
        harness = """
using System;
using System.Collections.Generic;
using JObject = System.Collections.Generic.Dictionary<string,object>;
using JToken = System.Object;
using JArray = System.Collections.Generic.List<object>;
class JValue { public bool Value; public JValue(bool b) { Value = b; } }
class ApiException : Exception {
    public ApiException(int code, string tag, string message, bool retry) : base(tag) {}
}
class LinearCampaignDeploymentZoneChoice {
    public string Id;
    public bool IsEnabled;
}
class LinearCampaignDeploymentChecklistRow {
    public string Id, Name, UnitType, CountSummary, Requirements, RosterSummary;
    public bool IsDestination, IsIndividual, HasWarning, CanEdit;
    public List<LinearCampaignDeploymentChecklistRow> Ships = new List<LinearCampaignDeploymentChecklistRow>();
    public List<LinearCampaignDeploymentZoneChoice> Zones = new List<LinearCampaignDeploymentZoneChoice>();
}
class LinearCampaignMapDeploymentZone {
    public string SectionName, Label, DropGuidance;
    public bool IsFixedStation, IsScreenStation;
    public double LabelLatitude, LabelLongitude;
}
class LinearCampaignMapViewModel {
    public List<LinearCampaignMapDeploymentZone> SelectedMissionDeploymentZones = new List<LinearCampaignMapDeploymentZone>();
    public List<LinearCampaignDeploymentChecklistRow> MissionDeploymentChecklist = new List<LinearCampaignDeploymentChecklistRow>();
}
static class Campaign {
    static object NullTok() { return null; }
    static string Tok(string s) { return s; }
    static object FiniteOrNull(double n) { return n; }
    static string NullIfEmpty(string s) { return String.IsNullOrEmpty(s) ? null : s; }
    """ + section("private sealed class ShipInfo", "private static List<ShipInfo> CollectShips(") + """
    """ + section("private static List<ZoneInfo> CollectZones(", "private static ShipInfo ResolveShip(") + """
    """ + section("private static ZoneInfo ResolveZone(", "private static LinearCampaignStandardTaskForceEntry ResolveTaskForce(") + """
    """ + section("private static void RecordShipZoneChoices(", "private static LinearCampaignMapViewModel RequireCampaignVm(") + """
    static List<ShipInfo> CollectShips(LinearCampaignMapViewModel vm) {
        return new List<ShipInfo> { new ShipInfo { InstanceId = "unit-a", DisplayName = "Alpha", UnitType = "Ship" } };
    }
    static JArray Read(LinearCampaignMapViewModel vm, Dictionary<string,string> plan) {
        JObject o = new JObject();
        """ + section("// Map preview zone coordinates", "// Force requirements") + """
        foreach (JObject zone in zonesArr) {
            string id = (string)zone["id"];
            Check(ResolveZone(CollectZones(vm), id).Id == id, "read ID not accepted");
        }
        return zonesArr;
    }
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
    static void Main() {
        var vm = new LinearCampaignMapViewModel();
        const string slot = "Taskforce1Vessel1";
        var plan = new Dictionary<string,string> { { "unit-a", slot.ToLowerInvariant() }, { "unit-b", "Map2" } };
        var unit = new LinearCampaignDeploymentChecklistRow { IsIndividual = true, Id = "unit-a", Name = "Alpha" };
        unit.Zones.Add(new LinearCampaignDeploymentZoneChoice { Id = slot, IsEnabled = true });
        vm.MissionDeploymentChecklist.Add(unit);
        Check(Read(vm, plan).Count == 0, "no destinations");
        vm.SelectedMissionDeploymentZones.Add(new LinearCampaignMapDeploymentZone {
            SectionName = slot, Label = "Fixed position", IsFixedStation = true, LabelLatitude = -50.0,
            LabelLongitude = 1.0, DropGuidance = "Fixed" });
        vm.SelectedMissionDeploymentZones.Add(new LinearCampaignMapDeploymentZone { SectionName = slot.ToUpperInvariant() });
        vm.SelectedMissionDeploymentZones.Add(new LinearCampaignMapDeploymentZone { SectionName = "Map2", IsScreenStation = true });
        var zones = Read(vm, plan);
        Check(zones.Count == 2, "one per map ID");
        var zone = (JObject)zones[0];
        Check((string)zone["id"] == slot && (string)zone["source"] == "map" && (bool)zone["isFixedStation"], "fixed");
        Check((double)zone["lat"] == -50.0 && (string)zone["dropGuidance"] == "Fixed", "coordinates");
        Check(zone["hasWarning"] == null && zone["canEdit"] == null, "unknown flags");
        var ships = (JArray)zone["ships"];
        Check(ships.Count == 1 && (string)((JObject)ships[0])["name"] == "Alpha", "ship plan");
        var second = (JObject)zones[1];
        Check((bool)second["isScreenStation"] && (string)second["label"] == "Map2", "other map zone");
        Check((string)((JObject)((JArray)second["ships"])[0])["instanceId"] == "unit-b", "missing roster entry");
        var group = new LinearCampaignDeploymentChecklistRow {
            Id = "__replacement_screen", Name = "Screen", IsDestination = true, CanEdit = true };
        group.Ships.Add(unit);
        vm.MissionDeploymentChecklist.Add(group);
        zones = Read(vm, plan);
        zone = (JObject)zones[0];
        Check(zones.Count == 1 && (string)zone["id"] == group.Id && (string)zone["source"] == "checklist", "group priority");
        Check(((JValue)zone["canEdit"]).Value && ((JArray)zone["ships"]).Count == 1, "checklist metadata");
    }
}
"""
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "zones.cs"
            path.write_text(harness, encoding="utf-8")
            subprocess.run([CSC, "/nologo", "/langversion:5", "/nowarn:0649", path], cwd=directory, check=True)
            subprocess.run([path.with_suffix(".exe")], cwd=directory, check=True)


if __name__ == "__main__":
    unittest.main()
