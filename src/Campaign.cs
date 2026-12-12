// Campaign.cs - Linear-campaign deployment, starting airborne flights, mission
// selection, save/load, and mission launch endpoints.
//
// C# 5 only (/langversion:5): no string interpolation, no null-propagation (?.),
// no nameof, no expression-bodied members, no out var, no pattern matching.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using SeaPower;
using SeapowerUI.ViewModels;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SeaPowerAgentBridge
{
    internal static class Campaign
    {
        private static readonly BindingFlags AnyInst =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly BindingFlags AnyStatic =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly char[] BadSaveChars =
            new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

        private static readonly Assembly GameAsm = typeof(LinearCampaignMapViewModel).Assembly;

        private static Type _linearCampaignType;
        private static Type _linearCampaignMissionType;
        private static Type _airTaskingContextType;
        private static Type _airTaskingRulesType;
        private static Type _airTaskingStoreType;
        private static Type _airTaskingAssignmentType;
        private static Type _saveManagerType;
        private static Type _modeRulesType;

        private static Type LinearCampaignType()
        {
            if (_linearCampaignType == null)
                _linearCampaignType = GameAsm.GetType("SeaPower.LinearCampaign");
            return _linearCampaignType;
        }

        private static Type LinearCampaignMissionType()
        {
            if (_linearCampaignMissionType == null)
                _linearCampaignMissionType = GameAsm.GetType("SeaPower.LinearCampaignMission");
            return _linearCampaignMissionType;
        }

        private static Type AirTaskingContextType()
        {
            if (_airTaskingContextType == null)
                _airTaskingContextType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceAirTaskingContext");
            return _airTaskingContextType;
        }

        private static Type AirTaskingRulesType()
        {
            if (_airTaskingRulesType == null)
                _airTaskingRulesType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceAirTaskingRules");
            return _airTaskingRulesType;
        }

        private static Type AirTaskingStoreType()
        {
            if (_airTaskingStoreType == null)
                _airTaskingStoreType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceAirTaskingStore");
            return _airTaskingStoreType;
        }

        private static Type AirTaskingAssignmentType()
        {
            if (_airTaskingAssignmentType == null)
                _airTaskingAssignmentType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceAirTaskingAssignment");
            return _airTaskingAssignmentType;
        }

        private static Type SaveManagerType()
        {
            if (_saveManagerType == null)
                _saveManagerType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceSaveManager");
            return _saveManagerType;
        }

        private static Type ModeRulesType()
        {
            if (_modeRulesType == null)
                _modeRulesType = GameAsm.GetType("SeapowerUI.ViewModels.LinearCampaignTaskForceModeRules");
            return _modeRulesType;
        }

        // OpenCampaignStateIni() creates a temp directory/INI file on disk when neither the
        // static cache nor Globals._campaignTempFilePath exists yet. Read-only GET routes check
        // this guard first so GET /campaign/deployment never creates disk artifacts as a side effect.
        private static bool HasExistingCampaignStateIni()
        {
            try
            {
                Type rulesType = ModeRulesType();
                if (rulesType != null)
                {
                    FieldInfo cacheFi = rulesType.GetField("_campaignStateIniCache", AnyStatic);
                    if (cacheFi != null && cacheFi.GetValue(null) != null)
                        return true;
                }
                FieldInfo pathFi = typeof(Globals).GetField("_campaignTempFilePath", AnyStatic);
                string tempPath = pathFi != null ? (pathFi.GetValue(null) as string) : null;
                if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
                    return true;
            }
            catch (Exception) { }
            return false;
        }

        private static bool PlansEqual(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            foreach (KeyValuePair<string, string> kv in a)
            {
                string bv;
                if (!b.TryGetValue(kv.Key, out bv)) return false;
                if (!string.Equals(kv.Value ?? "", bv ?? "", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        // =====================================================================
        // 1. GET /campaign/deployment
        // =====================================================================

        internal static JObject DeploymentState()
        {
            RequireMain("campaign/deployment");
            string scene = SceneManager.GetActiveScene().name;
            LinearCampaignMapViewModel vm = LinearCampaignMapViewModel.Instance;
            bool inCampaign = vm != null && string.Equals(scene, "linear-campaign", StringComparison.OrdinalIgnoreCase);

            JObject o = new JObject();
            o["scene"] = Tok(scene);
            o["inLinearCampaign"] = inCampaign;
            ReadCampaignPrompts(inCampaign ? vm : null, o);

            object lc = GetLinearCampaignInstance();
            o["campaignFilePath"] = Tok(ReadStringField(lc, "currentCampaignFilePath"));

            if (vm == null)
            {
                o["missions"] = new JArray();
                o["selectedMission"] = NullTok();
                o["zones"] = new JArray();
                o["shipPlan"] = new JObject();
                o["forceRequirements"] = new JArray();
                o["taskForces"] = new JArray();
                o["startingAirborne"] = new JObject();
                return o;
            }

            LinearCampaignEvent selectedEv = vm.SelectedMission;
            bool selectedIsMission = IsCampaignMission(selectedEv);

            // Missions list
            JArray missionsArr = new JArray();
            if (vm.Missions != null)
            {
                for (int i = 0; i < vm.Missions.Count; i++)
                {
                    LinearCampaignEvent ev = vm.Missions[i];
                    if (ev == null) continue;
                    bool isM = IsCampaignMission(ev);
                    int mIdx = isM ? GetMissionIndex(ev) : -1;
                    JObject mo = new JObject();
                    mo["eventName"] = Tok(ev.EventName);
                    mo["title"] = Tok(GetEventTitle(ev));
                    mo["isMission"] = isM;
                    mo["missionIndex"] = mIdx >= 0 ? (JToken)new JValue(mIdx) : NullTok();
                    mo["isUnlocked"] = ev.IsUnlocked;
                    mo["isComplete"] = ev.IsComplete;
                    mo["difficultyRating"] = ev.DifficultyRating;
                    if (isM) mo["fileName"] = Tok(ReadStringField(ev, "fileName"));
                    mo["selected"] = object.ReferenceEquals(ev, selectedEv);
                    missionsArr.Add(mo);
                }
            }
            o["missions"] = missionsArr;

            // Selected mission summary
            if (selectedEv != null)
            {
                JObject sel = new JObject();
                sel["eventName"] = Tok(selectedEv.EventName);
                sel["title"] = Tok(GetEventTitle(selectedEv));
                sel["isMission"] = selectedIsMission;
                int selIdx = selectedIsMission ? GetMissionIndex(selectedEv) : -1;
                sel["missionIndex"] = selIdx >= 0 ? (JToken)new JValue(selIdx) : NullTok();
                if (selectedIsMission) sel["fileName"] = Tok(ReadStringField(selectedEv, "fileName"));
                sel["isUnlocked"] = selectedEv.IsUnlocked;
                sel["isComplete"] = selectedEv.IsComplete;
                sel["difficultyRating"] = selectedEv.DifficultyRating;
                sel["canPlay"] = vm.CanPlaySelectedMission;
                sel["playBlockReason"] = Tok(NullIfEmpty(vm.SelectedMissionPlayBlockReason));
                sel["readiness"] = Tok(NullIfEmpty(vm.MissionDeploymentReadiness));
                sel["checklistSummary"] = Tok(NullIfEmpty(vm.MissionDeploymentChecklistSummary));
                sel["canEdit"] = vm.CanEditMissionDeployment;
                sel["usesShipPlan"] = vm.UsesMissionShipPlan;
                sel["deploymentFeedback"] = Tok(NullIfEmpty(vm.MissionDeploymentFeedback));
                o["selectedMission"] = sel;
            }
            else
            {
                o["selectedMission"] = NullTok();
            }

            // Current ship plan: instanceId -> zoneId (read only if campaign state INI already exists
            // so GET /campaign/deployment stays strictly side-effect-free).
            bool hasStateIni = HasExistingCampaignStateIni();
            o["stateIniPresent"] = hasStateIni;
            Dictionary<string, string> plan = hasStateIni
                ? ReadShipPlan(vm)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JObject planObj = new JObject();
            foreach (KeyValuePair<string, string> kv in plan)
            {
                planObj[kv.Key] = Tok(kv.Value);
            }
            o["shipPlan"] = planObj;

            // Map preview zone coordinates keyed by SectionName or Label
            Dictionary<string, LinearCampaignMapDeploymentZone> mapZonesBySection =
                new Dictionary<string, LinearCampaignMapDeploymentZone>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, LinearCampaignMapDeploymentZone> mapZonesByLabel =
                new Dictionary<string, LinearCampaignMapDeploymentZone>(StringComparer.OrdinalIgnoreCase);
            if (vm.SelectedMissionDeploymentZones != null)
            {
                for (int i = 0; i < vm.SelectedMissionDeploymentZones.Count; i++)
                {
                    LinearCampaignMapDeploymentZone mz = vm.SelectedMissionDeploymentZones[i];
                    if (mz == null) continue;
                    if (!string.IsNullOrEmpty(mz.SectionName) && !mapZonesBySection.ContainsKey(mz.SectionName))
                        mapZonesBySection[mz.SectionName] = mz;
                    if (!string.IsNullOrEmpty(mz.Label) && !mapZonesByLabel.ContainsKey(mz.Label))
                        mapZonesByLabel[mz.Label] = mz;
                }
            }

            // Use the same destination IDs as /campaign/deploy. Some missions
            // have map stations but no destination rows in the checklist.
            Dictionary<string, List<string>> availableZonesByShip =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (vm.MissionDeploymentChecklist != null)
            {
                foreach (LinearCampaignDeploymentChecklistRow row in vm.MissionDeploymentChecklist)
                    if (row != null && row.IsIndividual)
                        RecordShipZoneChoices(row, availableZonesByShip);
            }
            JArray zonesArr = new JArray();
            Dictionary<string, ShipInfo> roster = null;
            foreach (ZoneInfo zone in CollectZones(vm))
            {
                LinearCampaignDeploymentChecklistRow row = zone.Row;
                JObject zo = new JObject();
                zo["id"] = Tok(zone.Id);
                zo["label"] = Tok(zone.Label);
                zo["source"] = row == null ? "map" : "checklist";
                zo["countSummary"] = Tok(row != null ? NullIfEmpty(row.CountSummary) : null);
                zo["requirements"] = Tok(row != null ? NullIfEmpty(row.Requirements) : null);
                zo["rosterSummary"] = Tok(row != null ? NullIfEmpty(row.RosterSummary) : null);
                zo["hasWarning"] = row != null ? (JToken)new JValue(row.HasWarning) : NullTok();
                zo["canEdit"] = row != null ? (JToken)new JValue(row.CanEdit) : NullTok();
                LinearCampaignMapDeploymentZone mz;
                if (!mapZonesBySection.TryGetValue(zone.Id, out mz))
                    mapZonesByLabel.TryGetValue(zone.Label, out mz);
                if (mz != null)
                {
                    zo["lat"] = FiniteOrNull(mz.LabelLatitude);
                    zo["lon"] = FiniteOrNull(mz.LabelLongitude);
                    zo["dropGuidance"] = Tok(NullIfEmpty(mz.DropGuidance));
                    zo["isFixedStation"] = mz.IsFixedStation;
                    zo["isScreenStation"] = mz.IsScreenStation;
                }
                JArray zShips = new JArray();
                if (row != null && row.Ships != null)
                {
                    foreach (LinearCampaignDeploymentChecklistRow sr in row.Ships)
                    {
                        if (sr == null) continue;
                        zShips.Add(ZoneShip(sr.Id, sr.Name, sr.UnitType, sr.CanEdit));
                        RecordShipZoneChoices(sr, availableZonesByShip);
                    }
                }
                else if (row == null && plan.Count > 0)
                {
                    if (roster == null)
                    {
                        roster = new Dictionary<string, ShipInfo>(StringComparer.OrdinalIgnoreCase);
                        foreach (ShipInfo ship in CollectShips(vm)) roster[ship.InstanceId] = ship;
                    }
                    foreach (KeyValuePair<string, string> assignment in plan)
                    {
                        if (!string.Equals(assignment.Value, zone.Id, StringComparison.OrdinalIgnoreCase)) continue;
                        ShipInfo ship;
                        roster.TryGetValue(assignment.Key, out ship);
                        zShips.Add(ZoneShip(assignment.Key, ship != null ? ship.DisplayName : null,
                            ship != null ? ship.UnitType : null, null));
                    }
                }
                zo["ships"] = zShips;
                zonesArr.Add(zo);
            }
            o["zones"] = zonesArr;

            // Force requirements
            JArray reqsArr = new JArray();
            if (vm.SelectedMissionForceRequirements != null)
            {
                for (int i = 0; i < vm.SelectedMissionForceRequirements.Count; i++)
                {
                    LinearCampaignMissionForceRequirementEntry req = vm.SelectedMissionForceRequirements[i];
                    if (req == null) continue;
                    JObject ro = new JObject();
                    ro["label"] = Tok(req.Label);
                    ro["assigned"] = req.Assigned;
                    ro["required"] = req.Required;
                    ro["maximum"] = req.Maximum.HasValue ? (JToken)new JValue(req.Maximum.Value) : NullTok();
                    ro["isSatisfied"] = req.IsSatisfied;
                    reqsArr.Add(ro);
                }
            }
            o["forceRequirements"] = reqsArr;

            // Task forces & ships
            JArray tfArr = new JArray();
            if (vm.StandardTaskForces != null)
            {
                for (int i = 0; i < vm.StandardTaskForces.Count; i++)
                {
                    LinearCampaignStandardTaskForceEntry tf = vm.StandardTaskForces[i];
                    if (tf == null) continue;
                    JObject tfo = new JObject();
                    tfo["forceId"] = Tok(tf.ForceId);
                    tfo["name"] = Tok(tf.Name);
                    tfo["isSurfaceTaskForce"] = tf.IsSurfaceTaskForce;
                    tfo["isReserve"] = tf.IsReserve;
                    tfo["shipCount"] = tf.ShipCount;
                    tfo["airUnitCount"] = tf.AirUnitCount;

                    JArray unitsArr = new JArray();
                    if (tf.ManagerUnits != null)
                    {
                        for (int j = 0; j < tf.ManagerUnits.Count; j++)
                        {
                            LinearCampaignTaskForceStatusUnitRow uRow = tf.ManagerUnits[j];
                            if (uRow == null || uRow.Item == null) continue;
                            LinearCampaignTaskForceBuilderRosterItem item = uRow.Item;
                            string instId = item.InstanceId;
                            string assignedZone = null;
                            if (!string.IsNullOrEmpty(instId))
                                plan.TryGetValue(instId, out assignedZone);

                            JObject uo = new JObject();
                            string hullName = !string.IsNullOrEmpty(item.VariantDisplayName) ? item.VariantDisplayName : item.DisplayName;
                            uo["instanceId"] = Tok(instId);
                            uo["name"] = Tok(hullName);
                            uo["displayName"] = Tok(item.DisplayName);
                            uo["className"] = Tok(!string.IsNullOrEmpty(uRow.ClassName) ? uRow.ClassName : item.ClassName);
                            uo["unitType"] = Tok(item.UnitType);
                            uo["typeName"] = Tok(!string.IsNullOrEmpty(uRow.TypeName) ? uRow.TypeName : item.TypeName);
                            uo["isAirUnit"] = item.IsAirUnit;
                            uo["damage"] = Tok(NullIfEmpty(uRow.DamageSummaryDisplay));
                            uo["condition"] = Tok(NullIfEmpty(uRow.ManagerCondition));
                            uo["isUnderRepair"] = uRow.IsUnderRepair;
                            uo["isFlagship"] = uRow.IsFlagship;
                            uo["assignedZone"] = Tok(NullIfEmpty(assignedZone));
                            uo["assignedAircraftCount"] = uRow.AssignedAircraftCount;
                            uo["availableAircraftCount"] = uRow.AvailableAircraftCount;
                            uo["hangarCapacity"] = uRow.HangarCapacity;

                            List<string> az;
                            if (!string.IsNullOrEmpty(instId) && availableZonesByShip.TryGetValue(instId, out az))
                            {
                                JArray azArr = new JArray();
                                for (int k = 0; k < az.Count; k++) azArr.Add(az[k]);
                                uo["availableZones"] = azArr;
                            }
                            unitsArr.Add(uo);
                        }
                    }
                    tfo["units"] = unitsArr;
                    tfArr.Add(tfo);
                }
            }
            o["taskForces"] = tfArr;

            // Starting airborne flights + slots (only query air tasking store when state INI exists)
            o["startingAirborne"] = BuildStartingAirborneJson(vm, selectedEv, hasStateIni);

            return o;
        }

        // =====================================================================
        // 2. POST /campaign/deploy
        // =====================================================================

        internal static JObject Deploy(JObject req)
        {
            RequireMain("campaign/deploy");
            RejectUnknown(req, "campaign/deploy", new string[]
            {
                "mode", "assignments", "zone", "ships", "task_force",
                "unassign", "clear_first", "validate_only"
            });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            LinearCampaignMapViewModel vm = RequireCampaignVm();
            LinearCampaignEvent selectedEv = vm.SelectedMission;
            if (!IsCampaignMission(selectedEv))
                return Refusal("no campaign mission is currently selected");

            string mode = OptStr(req, "mode", null);
            bool clearFirst = OptBool(req, "clear_first", false);
            JObject assignmentsObj = req != null ? req["assignments"] as JObject : null;
            if (req != null && req["assignments"] != null && req["assignments"].Type != JTokenType.Null && assignmentsObj == null)
                throw new ApiException(400, "bad_type", "assignments must be a JSON object mapping ship -> zone", false);

            string zoneArg = OptStr(req, "zone", null);
            JArray shipsArr = req != null ? req["ships"] as JArray : null;
            if (req != null && req["ships"] != null && req["ships"].Type != JTokenType.Null && shipsArr == null)
                throw new ApiException(400, "bad_type", "ships must be an array of ship IDs or names", false);
            string tfArg = OptStr(req, "task_force", null);
            bool unassignFlag = OptBool(req, "unassign", false);

            if (!vm.CanEditMissionDeployment && !vm.UsesMissionShipPlan)
                return Refusal("selected mission deployment cannot be edited");

            // mode=reset
            if (string.Equals(mode, "reset", StringComparison.OrdinalIgnoreCase))
            {
                JObject ro = new JObject();
                ro["mode"] = "reset";
                if (validateOnly)
                {
                    ro["validated"] = true;
                    ro["executed"] = false;
                    return ro;
                }
                InvokeMethod(vm, "ResetMissionDeployment", new object[0]);
                TryRefreshAirborne(vm);
                AppendDeploymentPostState(ro, vm);
                ro["executed"] = true;
                return ro;
            }

            // mode=auto
            if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                if (validateOnly && !HasExistingCampaignStateIni())
                    return Refusal("campaign state INI is not initialized yet; cannot dry-run automatic ship plan without disk side effects");

                object autoObj = InvokeMethod(vm, "CreateAutomaticMissionShipPlan", new object[] { selectedEv, false });
                Dictionary<string, string> autoPlan = autoObj as Dictionary<string, string>;
                if (autoPlan == null)
                    return Refusal("CreateAutomaticMissionShipPlan produced no plan");

                JObject ao = new JObject();
                ao["mode"] = "auto";
                JObject planned = new JObject();
                foreach (KeyValuePair<string, string> kv in autoPlan) planned[kv.Key] = Tok(kv.Value);
                ao["planned"] = planned;

                if (validateOnly)
                {
                    ao["validated"] = true;
                    ao["executed"] = false;
                    return ao;
                }

                Dictionary<string, string> before = ReadShipPlan(vm);
                InvokeMethod(vm, "SaveMissionShipPlan", new object[] { selectedEv, before, autoPlan });
                TryRefreshAirborne(vm);
                AppendDeploymentPostState(ao, vm);
                ao["executed"] = true;
                return ao;
            }

            if (mode != null && !string.Equals(mode, "set", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "bad_value", "mode must be 'set', 'auto', or 'reset'", false);

            // Build lookup tables for ships and zones
            List<ShipInfo> allShips = CollectShips(vm);
            List<ZoneInfo> allZones = CollectZones(vm);

            // Desired shipInstanceId -> targetZoneId (null means unassign)
            Dictionary<string, string> desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (assignmentsObj != null)
            {
                foreach (JProperty prop in assignmentsObj.Properties())
                {
                    ShipInfo ship = ResolveShip(allShips, prop.Name);
                    string targetZone = null;
                    if (prop.Value != null && prop.Value.Type != JTokenType.Null)
                    {
                        if (prop.Value.Type != JTokenType.String)
                            throw new ApiException(400, "bad_type", "zone value for '" + prop.Name + "' must be a string or null", false);
                        string zRaw = ((string)prop.Value).Trim();
                        if (zRaw.Length > 0
                            && !string.Equals(zRaw, "none", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(zRaw, "unassign", StringComparison.OrdinalIgnoreCase))
                        {
                            targetZone = ResolveZone(allZones, zRaw).Id;
                        }
                    }
                    desired[ship.InstanceId] = targetZone;
                }
            }

            if (shipsArr != null || !string.IsNullOrEmpty(tfArg))
            {
                string resolvedZone = null;
                if (!unassignFlag)
                {
                    if (string.IsNullOrEmpty(zoneArg))
                        throw new ApiException(400, "missing_field", "zone is required with ships/task_force unless unassign=true", false);
                    resolvedZone = ResolveZone(allZones, zoneArg).Id;
                }

                if (shipsArr != null)
                {
                    for (int i = 0; i < shipsArr.Count; i++)
                    {
                        JToken st = shipsArr[i];
                        if (st == null || st.Type != JTokenType.String)
                            throw new ApiException(400, "bad_type", "every entry in ships must be a string", false);
                        ShipInfo ship = ResolveShip(allShips, (string)st);
                        desired[ship.InstanceId] = resolvedZone;
                    }
                }

                if (!string.IsNullOrEmpty(tfArg))
                {
                    LinearCampaignStandardTaskForceEntry tf = ResolveTaskForce(vm, tfArg);
                    if (tf.ManagerUnits != null)
                    {
                        for (int i = 0; i < tf.ManagerUnits.Count; i++)
                        {
                            LinearCampaignTaskForceStatusUnitRow ur = tf.ManagerUnits[i];
                            if (ur == null || ur.Item == null || ur.Item.IsAirUnit) continue;
                            if (!string.IsNullOrEmpty(ur.Item.InstanceId))
                                desired[ur.Item.InstanceId] = resolvedZone;
                        }
                    }
                }
            }

            if (desired.Count == 0)
                throw new ApiException(400, "missing_field",
                    "specify mode ('auto'/'reset'), assignments object, or zone + ships/task_force", false);

            JObject o = new JObject();
            o["mode"] = "set";
            o["clearFirst"] = clearFirst;
            JObject resolvedObj = new JObject();
            foreach (KeyValuePair<string, string> kv in desired) resolvedObj[kv.Key] = Tok(kv.Value);
            o["resolved"] = resolvedObj;

            // Group unassignments first, then assignments by destination zone.
            List<string> toUnassign = new List<string>();
            Dictionary<string, List<string>> byZone =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, string> kv in desired)
            {
                if (string.IsNullOrEmpty(kv.Value))
                {
                    toUnassign.Add(kv.Key);
                }
                else
                {
                    List<string> list;
                    if (!byZone.TryGetValue(kv.Value, out list))
                    {
                        list = new List<string>();
                        byZone[kv.Value] = list;
                    }
                    list.Add(kv.Key);
                }
            }

            bool replacement = byZone.ContainsKey(ReplacementScreen);
            Dictionary<string, string> beforePlan = null;
            Dictionary<string, string> staged = null;
            HashSet<string> screenStations = null;
            if (replacement)
            {
                if (selectedEv.IsComplete)
                    return Refusal("cannot change deployment for a completed mission");
                if (validateOnly && !HasExistingCampaignStateIni())
                    return Refusal("campaign state INI is not initialized yet; cannot dry-run the replacement plan");
                beforePlan = ReadShipPlan(vm, true);
                string error = StageReplacementPlan(vm, selectedEv, beforePlan, clearFirst, desired,
                    byZone[ReplacementScreen], out screenStations, out staged);
                if (error != null) return Refusal(error);
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            if (replacement)
            {
                InvokeMethod(vm, "SaveMissionShipPlan", new object[] { selectedEv, beforePlan, staged });
            }
            else
            {
                beforePlan = ReadShipPlan(vm, true);
                if (clearFirst)
                    InvokeMethod(vm, "ResetMissionDeployment", new object[0]);
                if (toUnassign.Count > 0)
                    InvokeMethod(vm, "ChangeMissionShipPlan", new object[] { toUnassign, (bool?)false, null });
                foreach (KeyValuePair<string, List<string>> kv in byZone)
                    InvokeMethod(vm, "ChangeMissionShipPlan", new object[] { kv.Value, (bool?)true, kv.Key });
            }

            TryRefreshAirborne(vm);

            // Verify every requested ship landed where requested; roll back to beforePlan on mismatch.
            Dictionary<string, string> after = ReadShipPlan(vm, true);
            JArray mismatches = new JArray();
            foreach (KeyValuePair<string, string> kv in desired)
            {
                string actual = null;
                after.TryGetValue(kv.Key, out actual);
                if (!MatchesDestination(kv.Value, actual, screenStations))
                {
                    JObject mm = new JObject();
                    mm["instanceId"] = kv.Key;
                    mm["requested"] = Tok(kv.Value);
                    mm["actual"] = Tok(NullIfEmpty(actual));
                    mismatches.Add(mm);
                }
            }
            if (mismatches.Count > 0)
            {
                string fb = NullIfEmpty(vm.MissionDeploymentFeedback);
                bool rolledBack = false;
                try
                {
                    InvokeMethod(vm, "SaveMissionShipPlan", new object[] { selectedEv, after, beforePlan });
                    TryRefreshAirborne(vm);
                    Dictionary<string, string> afterRollback = ReadShipPlan(vm, true);
                    rolledBack = PlansEqual(beforePlan, afterRollback);
                }
                catch (Exception)
                {
                    rolledBack = false;
                }
                AppendDeploymentPostState(o, vm);
                o["verified"] = false;
                o["mismatches"] = mismatches;
                o["rolledBack"] = rolledBack;
                o["partialWrite"] = !rolledBack;
                o["executed"] = false;
                o["ok"] = false;
                o["refused"] = true;
                o["error"] = fb != null
                    ? ("deployment mismatch: " + fb)
                    : "one or more ships could not be placed in the requested zone";
                return o;
            }

            AppendDeploymentPostState(o, vm);
            o["verified"] = true;
            o["executed"] = true;
            return o;
        }

        // =====================================================================
        // 3. POST /campaign/airborne
        // =====================================================================

        internal static JObject Airborne(JObject req)
        {
            RequireMain("campaign/airborne");
            RejectUnknown(req, "campaign/airborne", new string[] { "mode", "assignments", "validate_only" });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            LinearCampaignMapViewModel vm = RequireCampaignVm();
            LinearCampaignEvent selectedEv = vm.SelectedMission;
            if (!IsCampaignMission(selectedEv))
                return Refusal("no campaign mission is currently selected");

            int missionIndex = GetMissionIndex(selectedEv);
            if (missionIndex < 0)
                return Refusal("could not determine mission index for selected mission");

            if (validateOnly && !HasExistingCampaignStateIni())
                return Refusal("campaign state INI is not initialized yet; cannot dry-run airborne tasking without disk side effects");

            object ctx = LoadAirTaskingContext(vm, selectedEv);
            if (ctx == null || !ReadBoolProp(ctx, "Available", false))
                return Refusal("starting airborne air tasking is not available for the selected mission");

            IList slots = ReadProp(ctx, "Slots") as IList;
            if (slots == null || slots.Count == 0)
                return Refusal("selected mission has no starting airborne flight slots");

            LinearCampaignTaskForceSnapshot snapshot = ReadProp(ctx, "Snapshot") as LinearCampaignTaskForceSnapshot;

            string mode = OptStr(req, "mode", null);
            JArray assignArr = req != null ? req["assignments"] as JArray : null;
            if (req != null && req["assignments"] != null && req["assignments"].Type != JTokenType.Null && assignArr == null)
                throw new ApiException(400, "bad_type", "assignments must be an array", false);

            List<object> builtAssignments = new List<object>();

            if (string.Equals(mode, "clear", StringComparison.OrdinalIgnoreCase))
            {
                // Empty assignment list clears all starting airborne flights.
            }
            else if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                Dictionary<string, int> reserved = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < slots.Count; i++)
                {
                    object slot = slots[i];
                    object assignment = BuildAutoSlotAssignment(slot, snapshot, reserved);
                    if (assignment != null)
                        builtAssignments.Add(assignment);
                }
                if (builtAssignments.Count == 0)
                    return Refusal("no eligible aircraft/sources available to auto-fill starting airborne slots (ensure carriers/airbases are deployed first)");
            }
            else if (assignArr != null)
            {
                if (mode != null && !string.Equals(mode, "set", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "bad_value", "mode must be 'auto', 'clear', or 'set'", false);

                Dictionary<string, int> reserved = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < assignArr.Count; i++)
                {
                    JObject entry = assignArr[i] as JObject;
                    if (entry == null)
                        throw new ApiException(400, "bad_type", "every item in assignments must be a JSON object", false);
                    RejectUnknown(entry, "campaign/airborne assignment", new string[]
                    {
                        "role_id", "slot_index", "aircraft", "source", "loadout", "count"
                    });

                    object slot = ResolveAirTaskingSlot(slots, OptStr(entry, "role_id", null), OptNullableInt(entry, "slot_index"), i);
                    string aircraftArg = OptStr(entry, "aircraft", null);
                    if (string.IsNullOrEmpty(aircraftArg))
                        throw new ApiException(400, "missing_field", "each airborne assignment requires 'aircraft'", false);
                    string sourceArg = OptStr(entry, "source", null);
                    string loadoutArg = OptStr(entry, "loadout", null);
                    int? countArg = OptNullableInt(entry, "count");

                    object assignment = BuildExplicitSlotAssignment(ctx, slot, snapshot, reserved, aircraftArg, sourceArg, loadoutArg, countArg);
                    builtAssignments.Add(assignment);
                }
            }
            else
            {
                throw new ApiException(400, "missing_field", "specify mode ('auto' or 'clear') or an assignments array", false);
            }

            JObject o = new JObject();
            o["missionIndex"] = missionIndex;
            o["mode"] = string.IsNullOrEmpty(mode) ? "set" : mode.ToLowerInvariant();
            JArray plannedArr = new JArray();
            for (int i = 0; i < builtAssignments.Count; i++)
                plannedArr.Add(SerializeAirAssignment(builtAssignments[i]));
            o["planned"] = plannedArr;

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            WriteAirTaskingAssignments(missionIndex, builtAssignments);
            InvokeMethod(vm, "StartingAirborneFlightsSaved", new object[0]);
            TryRefreshAirborne(vm);

            o["executed"] = true;
            o["startingAirborne"] = BuildStartingAirborneJson(vm, selectedEv, true);
            o["canPlay"] = vm.CanPlaySelectedMission;
            o["playBlockReason"] = Tok(NullIfEmpty(vm.SelectedMissionPlayBlockReason));
            return o;
        }

        // =====================================================================
        // 4. POST /campaign/select
        // =====================================================================

        internal static JObject SelectMission(JObject req)
        {
            RequireMain("campaign/select");
            RejectUnknown(req, "campaign/select", new string[] { "mission", "index", "validate_only" });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            LinearCampaignMapViewModel vm = RequireCampaignVm();
            string missionArg = OptStr(req, "mission", null);
            int? indexArg = OptNullableInt(req, "index");

            if (string.IsNullOrEmpty(missionArg) && !indexArg.HasValue)
                throw new ApiException(400, "missing_field", "campaign/select requires 'mission' (name/eventName) or 'index'", false);

            LinearCampaignEvent matched = ResolveCampaignEvent(vm, missionArg, indexArg);
            bool isMission = IsCampaignMission(matched);
            JObject o = new JObject();
            o["eventName"] = Tok(matched.EventName);
            o["title"] = Tok(GetEventTitle(matched));
            o["isMission"] = isMission;
            int mIdx = isMission ? GetMissionIndex(matched) : -1;
            o["missionIndex"] = mIdx >= 0 ? (JToken)new JValue(mIdx) : NullTok();
            o["isUnlocked"] = matched.IsUnlocked;
            o["isComplete"] = matched.IsComplete;

            if (!matched.IsUnlocked)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target campaign event is locked";
                return o;
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            // SetSelectedMission skips the event callback on same-node selection.
            // Use the game's own view path, including its completion checks.
            if (!isMission && !matched.IsComplete && object.ReferenceEquals(vm.SelectedMission, matched))
                InvokeMethod(vm, "MarkEventAsViewed", new object[] { matched });
            InvokeMethod(vm, "SetSelectedMission", new object[] { matched, true });
            bool isSelected = object.ReferenceEquals(vm.SelectedMission, matched);
            o["selected"] = isSelected;
            o["isComplete"] = matched.IsComplete;
            o["canPlay"] = vm.CanPlaySelectedMission;
            o["playBlockReason"] = Tok(NullIfEmpty(vm.SelectedMissionPlayBlockReason));
            if (!isSelected)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "SetSelectedMission did not switch selection to requested campaign event";
                return o;
            }
            o["executed"] = true;
            return o;
        }

        // =====================================================================
        // 4b. POST /campaign/ack
        // =====================================================================

        private static LinearCampaignHistoricalReinforcementViewModel ReinforcementNotice(LinearCampaignMapViewModel vm)
        {
            return ReadField(vm, "_historicalReinforcementNotice") as LinearCampaignHistoricalReinforcementViewModel;
        }

        // The two game dialogs resume launch on opposite buttons. Match the
        // actual callback, owner, selected event and window, never localized text.
        private static JObject LaunchWarning(LinearCampaignMapViewModel vm, out ICommand command)
        {
            command = null;
            if (vm == null || !IsCampaignMission(vm.SelectedMission)
                || !Singleton<SeapowerUI.WindowHostManager>.InstanceExists(false)) return null;
            SeapowerUI.WindowHost host = Singleton<SeapowerUI.WindowHostManager>.Instance.CurrentHost;
            if (host == null || host.Windows == null || host.Windows.Count == 0) return null;
            object box = host.Windows[host.Windows.Count - 1];
            if (box == null || box.GetType().FullName != "SeapowerUI.ViewModels.MessageBoxViewModel") return null;
            foreach (string button in new string[] { "Acknowledge", "Cancel" })
            {
                ICommand candidate = ReadProp(box, button + "Command") as ICommand;
                Delegate handler = ReadField(candidate, "_execute") as Delegate;
                if (handler == null || !object.ReferenceEquals(ReadField(handler.Target, "messageBox"), box)
                    || !object.ReferenceEquals(ReadField(handler.Target, "<>4__this"), vm)
                    || !object.ReferenceEquals(ReadField(handler.Target, "mission"), vm.SelectedMission)) continue;
                string action;
                if (button == "Acknowledge" && handler.Method.Name == "<ShowTimelineAdvanceWarning>b__0")
                    action = "advance_timeline";
                else if (button == "Cancel" && handler.Method.Name == "<ShowUnassignedAircraftNoAirbaseWarning>b__1")
                    action = "launch_anyway";
                else continue;
                JObject warning = new JObject();
                warning["action"] = action;
                warning["eventName"] = Tok(vm.SelectedMission.EventName);
                warning["header"] = Tok(ReadStringProp(box, "Header"));
                warning["message"] = Tok(ReadStringProp(box, "Message"));
                if (ReadBoolProp(box, button + "Enabled", false) && candidate.CanExecute(null))
                    command = candidate;
                warning["enabled"] = command != null;
                return warning;
            }
            return null;
        }

        private static bool ReadCampaignPrompts(LinearCampaignMapViewModel vm, JObject o)
        {
            bool pending = vm != null && ReinforcementNotice(vm) != null;
            ICommand unused;
            JObject warning = LaunchWarning(vm, out unused);
            o["reinforcementsPending"] = pending;
            o["launchWarning"] = warning != null ? (JToken)warning : NullTok();
            return pending || warning != null;
        }

        private static void FinishLaunchRequest(LinearCampaignMapViewModel vm, JObject o)
        {
            // A synchronous confirmation prompt stops launch before any scene load.
            bool blocked = ReadCampaignPrompts(vm, o);
            if (blocked) Extensions.ClearSceneTransition();
            o["submitted"] = !blocked;
        }

        internal static JObject Acknowledge(JObject req)
        {
            RequireMain("campaign/ack");
            RejectUnknown(req, "campaign/ack", new string[] { "action", "eventName", "validate_only" });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);
            Extensions.RequireNoSceneTransitionInProgress("campaign/ack");
            LinearCampaignMapViewModel vm = RequireCampaignVm();
            string action = OptStr(req, "action", null);
            bool resumeLaunch = action != "reinforcements";
            ICommand command;
            if (!resumeLaunch)
            {
                if (OptStr(req, "eventName", null) != null)
                    throw new ApiException(400, "bad_value", "reinforcements have no eventName argument", false);
                LinearCampaignHistoricalReinforcementViewModel notice = ReinforcementNotice(vm);
                if (notice == null)
                    return Refusal("no campaign reinforcement notice is pending");
                command = notice.ContinueCommand;
            }
            else
            {
                if (action != "advance_timeline" && action != "launch_anyway")
                    throw new ApiException(400, "bad_value", "action must be reinforcements, advance_timeline or launch_anyway", false);
                JObject warning = LaunchWarning(vm, out command);
                if (warning == null || action != (string)warning["action"]
                    || OptStr(req, "eventName", null) != (string)warning["eventName"])
                    return Refusal("no active launch warning matches this action and eventName");
                if (ReinforcementNotice(vm) != null || !vm.SelectedMission.IsUnlocked || vm.SelectedMission.IsComplete)
                    return Refusal("selected mission cannot resume launch");
            }
            if (command == null || !command.CanExecute(null))
                return Refusal("campaign notice cannot be acknowledged yet");
            JObject o = new JObject();
            o["action"] = action;
            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                ReadCampaignPrompts(vm, o);
                return o;
            }
            if (resumeLaunch) Extensions.BeginSceneTransition("campaign/ack");
            try { command.Execute(null); }
            catch (Exception)
            {
                if (resumeLaunch) Extensions.ClearSceneTransition();
                throw;
            }
            o["executed"] = true;
            if (resumeLaunch) FinishLaunchRequest(vm, o);
            else ReadCampaignPrompts(vm, o);
            return o;
        }

        // =====================================================================
        // 5. POST /campaign/play
        // =====================================================================

        internal static JObject PlaySelectedMission(JObject req)
        {
            RequireMain("campaign/play");
            RejectUnknown(req, "campaign/play", new string[] { "validate_only" });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            Extensions.RequireNoSceneTransitionInProgress("campaign/play");

            LinearCampaignMapViewModel vm = RequireCampaignVm();
            if (ReinforcementNotice(vm) != null)
                return Refusal("acknowledge the pending reinforcement notice with /campaign/ack first");
            ICommand unused;
            if (LaunchWarning(vm, out unused) != null)
                return Refusal("a launch warning is already open, inspect /campaign/deployment");
            LinearCampaignEvent selectedEv = vm.SelectedMission;
            if (!IsCampaignMission(selectedEv))
                return Refusal("no campaign mission is currently selected");

            JObject o = new JObject();
            o["eventName"] = Tok(selectedEv.EventName);
            o["title"] = Tok(GetEventTitle(selectedEv));
            int mIdx = GetMissionIndex(selectedEv);
            o["missionIndex"] = mIdx >= 0 ? (JToken)new JValue(mIdx) : NullTok();
            o["isUnlocked"] = selectedEv.IsUnlocked;
            o["canPlay"] = vm.CanPlaySelectedMission;
            o["playBlockReason"] = Tok(NullIfEmpty(vm.SelectedMissionPlayBlockReason));

            if (!selectedEv.IsUnlocked)
                return Refusal("selected mission is locked");

            if (!vm.CanPlaySelectedMission)
            {
                string reason = NullIfEmpty(vm.SelectedMissionPlayBlockReason);
                return Refusal(reason != null ? reason : "selected mission cannot be played yet (deployment incomplete)");
            }

            if (selectedEv.PlayCommand != null && !selectedEv.PlayCommand.CanExecute(null))
                return Refusal("PlayCommand.CanExecute returned false");

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            Extensions.BeginSceneTransition("campaign/play");
            try
            {
                if (selectedEv.PlayCommand != null)
                {
                    selectedEv.PlayCommand.Execute(null);
                }
                else
                {
                    InvokeMethod(selectedEv, "LaunchMission", new object[0]);
                }
            }
            catch (Exception)
            {
                Extensions.ClearSceneTransition();
                throw;
            }

            o["executed"] = true;
            FinishLaunchRequest(vm, o);
            return o;
        }

        // =====================================================================
        // 6. POST /campaign/load & POST /campaign/save
        // =====================================================================

        internal static JObject LoadCampaign(JObject req)
        {
            RequireMain("campaign/load");
            RejectUnknown(req, "campaign/load", new string[] { "path", "validate_only" });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            string pathArg = OptStr(req, "path", null);
            if (string.IsNullOrEmpty(pathArg))
                throw new ApiException(400, "missing_field", "campaign/load requires 'path'", false);

            Extensions.RequireNoSceneTransitionInProgress("campaign/load");

            string scene = SceneManager.GetActiveScene().name;
            string fullPath = ResolveAllowedCampaignPath(pathArg);

            JObject o = new JObject();
            o["sceneBefore"] = Tok(scene);
            o["resolvedPath"] = fullPath;

            if (string.Equals(scene, "mission", StringComparison.OrdinalIgnoreCase))
            {
                return Refusal(
                    "cannot load a campaign save directly while inside an active mission scene (calling LoadLinearCampaign mid-mission corrupts scene transition); "
                    + "use POST /mission/load {\"reload\": true} to restart the current mission in place, or POST /mission/load {\"exit_to_menu\": true} first and wait until scene != \"mission\"");
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            Type lcType = LinearCampaignType();
            if (lcType == null)
                throw new ApiException(500, "type_not_found", "SeaPower.LinearCampaign type not found", false);
            MethodInfo mi = lcType.GetMethod("LoadLinearCampaign", AnyStatic, null, new Type[] { typeof(string) }, null);
            if (mi == null)
                throw new ApiException(500, "member_not_found", "LinearCampaign.LoadLinearCampaign(string) not found", false);

            Extensions.BeginSceneTransition("campaign/load");
            try
            {
                InvokeStatic(mi, new object[] { fullPath });
            }
            catch (Exception)
            {
                Extensions.ClearSceneTransition();
                throw;
            }
            o["executed"] = true;
            o["submitted"] = true;
            return o;
        }

        internal static JObject SaveCampaign(JObject req)
        {
            RequireMain("campaign/save");
            RejectUnknown(req, "campaign/save", new string[] { "name", "mark_as_last", "validate_only" });

            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            string name = OptStr(req, "name", null);
            if (string.IsNullOrEmpty(name))
                throw new ApiException(400, "missing_field", "campaign/save requires 'name'", false);
            name = name.Trim();
            if (name.Length == 0 || name.Length > 120 || name.IndexOfAny(BadSaveChars) >= 0 || name.Contains(".."))
                throw new ApiException(400, "bad_value",
                    "name must be 1..120 characters and contain no path separators or '..'", false);
            if (!name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
                name = name + ".sav";

            bool markAsLast = OptBool(req, "mark_as_last", true);
            object lc = GetLinearCampaignInstance();
            if (lc == null)
                return Refusal("no active linear campaign instance");

            string savesDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.persistentDataPath, "Saves"));
            string campaignsDir = System.IO.Path.Combine(savesDir, "campaigns");
            string fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(campaignsDir, name));

            JObject o = new JObject();
            o["name"] = name;
            o["filePath"] = fullPath;

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            if (!Directory.Exists(campaignsDir))
                Directory.CreateDirectory(campaignsDir);

            InvokeMethod(lc, "SaveCampaign", new object[] { fullPath, markAsLast });
            bool saved = File.Exists(fullPath);
            o["saved"] = saved;
            if (!saved)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "LinearCampaign.SaveCampaign completed without creating save file on disk";
                return o;
            }
            o["executed"] = true;
            return o;
        }

        // =====================================================================
        // Helpers: Air Tasking
        // =====================================================================

        private static JObject BuildStartingAirborneJson(LinearCampaignMapViewModel vm, LinearCampaignEvent selectedEv, bool allowStateIniReads)
        {
            JObject air = new JObject();
            air["hasFlights"] = vm.HasStartingAirborneFlights;

            JArray sumArr = new JArray();
            if (vm.StartingAirborneFlights != null)
            {
                for (int i = 0; i < vm.StartingAirborneFlights.Count; i++)
                {
                    LinearCampaignStartingAirborneFlightSummary s = vm.StartingAirborneFlights[i];
                    if (s == null) continue;
                    JObject so = new JObject();
                    so["role"] = Tok(s.Role);
                    so["count"] = Tok(s.Count);
                    so["aircraft"] = Tok(s.Aircraft);
                    so["source"] = Tok(s.Source);
                    so["summary"] = Tok(s.Summary);
                    so["details"] = Tok(NullIfEmpty(s.Details));
                    so["hasAircraft"] = s.HasAircraft;
                    sumArr.Add(so);
                }
            }
            air["summaries"] = sumArr;

            JArray slotsArr = new JArray();
            try
            {
                if (allowStateIniReads && IsCampaignMission(selectedEv))
                {
                    int mIdx = GetMissionIndex(selectedEv);
                    object ctx = LoadAirTaskingContext(vm, selectedEv);
                    if (ctx != null && ReadBoolProp(ctx, "Available", false))
                    {
                        IList slots = ReadProp(ctx, "Slots") as IList;
                        LinearCampaignTaskForceSnapshot snap = ReadProp(ctx, "Snapshot") as LinearCampaignTaskForceSnapshot;
                        IDictionary savedDict = mIdx >= 0 ? ReadAirTaskingSaved(mIdx) : null;

                        if (slots != null)
                        {
                            for (int i = 0; i < slots.Count; i++)
                            {
                                object slot = slots[i];
                                if (slot == null) continue;
                                string roleId = ReadStringProp(slot, "RoleId");
                                int slotIdx = ReadIntProp(slot, "SlotIndex", i);
                                string unitCat = ReadStringProp(slot, "UnitCategory");
                                int acCount = ReadIntProp(slot, "AircraftSlotCount", 0);
                                string authoredLo = ReadStringProp(slot, "AuthoredLoadoutReference");
                                object rule = ReadProp(slot, "Rule");

                                JObject slo = new JObject();
                                slo["roleId"] = Tok(roleId);
                                slo["slotIndex"] = slotIdx;
                                slo["unitCategory"] = Tok(unitCat);
                                slo["aircraftSlotCount"] = acCount;
                                slo["authoredLoadout"] = Tok(NullIfEmpty(authoredLo));

                                if (rule != null)
                                {
                                    slo["displayName"] = Tok(ReadStringProp(rule, "DisplayName"));
                                    slo["allowedLoadouts"] = StringListToJson(ReadProp(rule, "AllowedLoadouts") as IEnumerable);
                                    slo["allowedUnitTypes"] = StringListToJson(ReadProp(rule, "AllowedUnitTypes") as IEnumerable);
                                }

                                // Current saved assignment for this slot
                                object saved = null;
                                if (savedDict != null)
                                {
                                    string key = BuildAirAssignmentKey(roleId, slotIdx, unitCat);
                                    if (!string.IsNullOrEmpty(key) && savedDict.Contains(key))
                                        saved = savedDict[key];
                                }
                                slo["savedAssignment"] = saved != null ? (JToken)SerializeAirAssignment(saved) : NullTok();

                                // Eligible aircraft & sources
                                JArray eligArr = new JArray();
                                if (snap != null && snap.Items != null)
                                {
                                    for (int j = 0; j < snap.Items.Count; j++)
                                    {
                                        LinearCampaignTaskForceBuilderRosterItem item = snap.Items[j];
                                        if (item == null || !item.IsAirUnit) continue;
                                        if (!IsItemEligibleForSlot(item, slot)) continue;

                                        JArray srcArr = new JArray();
                                        IEnumerable sources = GetAircraftSources(item, snap);
                                        if (sources != null)
                                        {
                                            foreach (object srcObj in sources)
                                            {
                                                string srcId = srcObj as string;
                                                if (string.IsNullOrEmpty(srcId)) continue;
                                                int avail = GetAircraftSourceCount(item, srcId, snap);
                                                if (avail <= 0) continue;
                                                string srcName = FindSourceDisplayName(ctx, item, srcId);
                                                JObject sr = new JObject();
                                                sr["sourceInstanceId"] = srcId;
                                                sr["sourceName"] = Tok(srcName);
                                                sr["available"] = avail;
                                                srcArr.Add(sr);
                                            }
                                        }
                                        if (srcArr.Count == 0) continue;

                                        JObject eo = new JObject();
                                        eo["instanceId"] = Tok(item.InstanceId);
                                        eo["name"] = Tok(item.DisplayName);
                                        eo["unitType"] = Tok(item.UnitType);
                                        eo["sources"] = srcArr;

                                        JArray loArr = new JArray();
                                        IList filtered = FilterLoadouts(item, rule);
                                        if (filtered != null)
                                        {
                                            for (int k = 0; k < filtered.Count; k++)
                                            {
                                                LinearCampaignTaskForceLoadoutOption lo = filtered[k] as LinearCampaignTaskForceLoadoutOption;
                                                if (lo == null) continue;
                                                JObject loo = new JObject();
                                                loo["reference"] = Tok(lo.Reference);
                                                loo["displayName"] = Tok(lo.DisplayName);
                                                loArr.Add(loo);
                                            }
                                        }
                                        eo["loadouts"] = loArr;
                                        eligArr.Add(eo);
                                    }
                                }
                                slo["eligibleAircraft"] = eligArr;
                                slotsArr.Add(slo);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                air["slotsError"] = e.Message;
            }
            air["slots"] = slotsArr;
            return air;
        }

        private static object LoadAirTaskingContext(LinearCampaignMapViewModel vm, LinearCampaignEvent missionEv)
        {
            LinearCampaignTaskForceSnapshot baseSnap =
                InvokeMethod(vm, "GetSelectedMissionTaskForceSnapshot", new object[0]) as LinearCampaignTaskForceSnapshot;
            LinearCampaignTaskForceSnapshot taskingSnap = null;
            try
            {
                taskingSnap = InvokeMethod(vm, "GetFlightDeckTaskingSnapshot", new object[] { missionEv, baseSnap })
                    as LinearCampaignTaskForceSnapshot;
            }
            catch (Exception) { }
            if (taskingSnap == null) taskingSnap = baseSnap;
            if (taskingSnap == null) return null;

            Type ctxType = AirTaskingContextType();
            if (ctxType == null) return null;
            MethodInfo loadMi = ctxType.GetMethod("Load", AnyStatic);
            if (loadMi == null) return null;
            return InvokeStatic(loadMi, new object[] { missionEv, taskingSnap });
        }

        private static object BuildAutoSlotAssignment(
            object slot, LinearCampaignTaskForceSnapshot snap, Dictionary<string, int> reserved)
        {
            if (slot == null || snap == null || snap.Items == null) return null;
            string roleId = ReadStringProp(slot, "RoleId");
            int slotIdx = ReadIntProp(slot, "SlotIndex", 0);
            string unitCat = ReadStringProp(slot, "UnitCategory");
            int wantedCount = ReadIntProp(slot, "AircraftSlotCount", 1);
            if (wantedCount <= 0) wantedCount = 1;
            string authoredLo = ReadStringProp(slot, "AuthoredLoadoutReference");
            object rule = ReadProp(slot, "Rule");

            LinearCampaignTaskForceBuilderRosterItem bestItem = null;
            string bestSource = null;
            string bestLoadout = null;
            int bestFree = 0;

            for (int i = 0; i < snap.Items.Count; i++)
            {
                LinearCampaignTaskForceBuilderRosterItem item = snap.Items[i];
                if (item == null || !item.IsAirUnit) continue;
                if (!IsItemEligibleForSlot(item, slot)) continue;

                string chosenLo = PickLoadout(item, rule, authoredLo, null);
                if (string.IsNullOrEmpty(chosenLo)) continue;

                IEnumerable sources = GetAircraftSources(item, snap);
                if (sources == null) continue;
                foreach (object sObj in sources)
                {
                    string srcId = sObj as string;
                    if (string.IsNullOrEmpty(srcId)) continue;
                    int total = GetAircraftSourceCount(item, srcId, snap);
                    int used = GetReserved(reserved, item.InstanceId, srcId);
                    int free = total - used;
                    if (free <= 0) continue;

                    // Prefer a source that can fill the entire slot cleanly, otherwise maximize free count.
                    bool better = bestItem == null
                        || (free >= wantedCount && bestFree < wantedCount)
                        || ((free >= wantedCount) == (bestFree >= wantedCount) && free > bestFree);
                    if (better)
                    {
                        bestItem = item;
                        bestSource = srcId;
                        bestLoadout = chosenLo;
                        bestFree = free;
                    }
                }
            }

            if (bestItem == null || string.IsNullOrEmpty(bestSource)) return null;
            int count = Math.Min(wantedCount, bestFree);
            AddReserved(reserved, bestItem.InstanceId, bestSource, count);
            return CreateAirAssignment(roleId, slotIdx, unitCat, bestItem.InstanceId, bestSource, bestLoadout, count);
        }

        private static object BuildExplicitSlotAssignment(
            object ctx, object slot, LinearCampaignTaskForceSnapshot snap, Dictionary<string, int> reserved,
            string aircraftArg, string sourceArg, string loadoutArg, int? countArg)
        {
            string roleId = ReadStringProp(slot, "RoleId");
            int slotIdx = ReadIntProp(slot, "SlotIndex", 0);
            string unitCat = ReadStringProp(slot, "UnitCategory");
            int maxCount = ReadIntProp(slot, "AircraftSlotCount", 1);
            if (maxCount <= 0) maxCount = 1;
            string authoredLo = ReadStringProp(slot, "AuthoredLoadoutReference");
            object rule = ReadProp(slot, "Rule");

            int count = countArg.HasValue ? countArg.Value : maxCount;
            if (count < 1 || count > maxCount)
                throw new ApiException(400, "out_of_range",
                    "count must be between 1 and " + maxCount + " for slot " + roleId + "#" + slotIdx, false);

            // Resolve eligible aircraft item
            List<LinearCampaignTaskForceBuilderRosterItem> eligible = new List<LinearCampaignTaskForceBuilderRosterItem>();
            if (snap != null && snap.Items != null)
            {
                for (int i = 0; i < snap.Items.Count; i++)
                {
                    LinearCampaignTaskForceBuilderRosterItem it = snap.Items[i];
                    if (it != null && it.IsAirUnit && IsItemEligibleForSlot(it, slot))
                        eligible.Add(it);
                }
            }

            LinearCampaignTaskForceBuilderRosterItem matchedItem = ResolveAircraftItem(eligible, aircraftArg);

            // Resolve source ship/airbase
            string matchedSource = null;
            int matchedFree = 0;
            IEnumerable sources = GetAircraftSources(matchedItem, snap);
            List<string> srcList = new List<string>();
            if (sources != null)
            {
                foreach (object sObj in sources)
                {
                    string sid = sObj as string;
                    if (!string.IsNullOrEmpty(sid)) srcList.Add(sid);
                }
            }

            if (string.IsNullOrEmpty(sourceArg))
            {
                for (int i = 0; i < srcList.Count; i++)
                {
                    string sid = srcList[i];
                    int free = GetAircraftSourceCount(matchedItem, sid, snap) - GetReserved(reserved, matchedItem.InstanceId, sid);
                    if (free > matchedFree)
                    {
                        matchedFree = free;
                        matchedSource = sid;
                    }
                }
                if (string.IsNullOrEmpty(matchedSource) || matchedFree < count)
                    throw new ApiException(400, "insufficient_aircraft",
                        "not enough available '" + matchedItem.DisplayName + "' aircraft on any deployed host for count=" + count, false);
            }
            else
            {
                string q = sourceArg.Trim();
                List<string> exact = new List<string>();
                List<string> sub = new List<string>();
                for (int i = 0; i < srcList.Count; i++)
                {
                    string sid = srcList[i];
                    string sName = FindSourceDisplayName(ctx, matchedItem, sid) ?? "";
                    if (string.Equals(sid, q, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sName, q, StringComparison.OrdinalIgnoreCase))
                        exact.Add(sid);
                    else if (sName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        sub.Add(sid);
                }
                List<string> picked = exact.Count > 0 ? exact : sub;
                if (picked.Count == 0)
                    throw new ApiException(400, "bad_value",
                        "source '" + sourceArg + "' does not host '" + matchedItem.DisplayName + "'", false);
                if (picked.Count > 1)
                    throw new ApiException(400, "ambiguous",
                        "source '" + sourceArg + "' matched multiple hosts; pass full name or sourceInstanceId", false);
                matchedSource = picked[0];
                matchedFree = GetAircraftSourceCount(matchedItem, matchedSource, snap)
                    - GetReserved(reserved, matchedItem.InstanceId, matchedSource);
                if (matchedFree < count)
                    throw new ApiException(400, "insufficient_aircraft",
                        "host '" + (FindSourceDisplayName(ctx, matchedItem, matchedSource) ?? matchedSource)
                        + "' only has " + matchedFree + " available '" + matchedItem.DisplayName + "' (requested " + count + ")", false);
            }

            string loadoutRef = PickLoadout(matchedItem, rule, authoredLo, loadoutArg);
            if (string.IsNullOrEmpty(loadoutRef))
                throw new ApiException(400, "bad_value",
                    "no valid loadout matched '" + (loadoutArg ?? "") + "' for '" + matchedItem.DisplayName + "'", false);

            AddReserved(reserved, matchedItem.InstanceId, matchedSource, count);
            return CreateAirAssignment(roleId, slotIdx, unitCat, matchedItem.InstanceId, matchedSource, loadoutRef, count);
        }

        private static object ResolveAirTaskingSlot(IList slots, string roleId, int? slotIndex, int fallbackPos)
        {
            if (string.IsNullOrEmpty(roleId) && !slotIndex.HasValue)
            {
                if (fallbackPos < slots.Count) return slots[fallbackPos];
                throw new ApiException(400, "out_of_range", "assignment index exceeds available slots (" + slots.Count + ")", false);
            }

            List<object> matches = new List<object>();
            for (int i = 0; i < slots.Count; i++)
            {
                object s = slots[i];
                string r = ReadStringProp(s, "RoleId") ?? "";
                int si = ReadIntProp(s, "SlotIndex", i);
                bool roleOk = string.IsNullOrEmpty(roleId) || string.Equals(r, roleId, StringComparison.OrdinalIgnoreCase);
                bool idxOk = !slotIndex.HasValue || si == slotIndex.Value;
                if (roleOk && idxOk) matches.Add(s);
            }
            if (matches.Count == 0)
                throw new ApiException(400, "bad_value",
                    "no airborne slot matched role_id='" + (roleId ?? "*") + "', slot_index="
                    + (slotIndex.HasValue ? slotIndex.Value.ToString(CultureInfo.InvariantCulture) : "*"), false);
            return matches[0];
        }

        private static LinearCampaignTaskForceBuilderRosterItem ResolveAircraftItem(
            List<LinearCampaignTaskForceBuilderRosterItem> eligible, string query)
        {
            string q = query.Trim();
            List<LinearCampaignTaskForceBuilderRosterItem> exact = new List<LinearCampaignTaskForceBuilderRosterItem>();
            List<LinearCampaignTaskForceBuilderRosterItem> sub = new List<LinearCampaignTaskForceBuilderRosterItem>();

            for (int i = 0; i < eligible.Count; i++)
            {
                LinearCampaignTaskForceBuilderRosterItem it = eligible[i];
                if (string.Equals(it.InstanceId, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(it.UnitType, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(it.DisplayName, q, StringComparison.OrdinalIgnoreCase))
                    exact.Add(it);
                else if ((it.DisplayName != null && it.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (it.UnitType != null && it.UnitType.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                    sub.Add(it);
            }
            List<LinearCampaignTaskForceBuilderRosterItem> picked = exact.Count > 0 ? exact : sub;
            if (picked.Count == 0)
                throw new ApiException(400, "bad_value", "no eligible aircraft matched '" + query + "'", false);
            if (picked.Count > 1)
                throw new ApiException(400, "ambiguous",
                    "aircraft '" + query + "' matched multiple eligible items; pass instanceId", false);
            return picked[0];
        }

        private static string PickLoadout(
            LinearCampaignTaskForceBuilderRosterItem item, object rule, string authoredLoadout, string requested)
        {
            IList filtered = FilterLoadouts(item, rule);
            if (filtered == null || filtered.Count == 0)
                return !string.IsNullOrEmpty(requested) ? requested : authoredLoadout;

            if (!string.IsNullOrEmpty(requested))
            {
                string q = requested.Trim();
                for (int i = 0; i < filtered.Count; i++)
                {
                    LinearCampaignTaskForceLoadoutOption lo = filtered[i] as LinearCampaignTaskForceLoadoutOption;
                    if (lo == null) continue;
                    if (string.Equals(lo.Reference, q, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(lo.DisplayName, q, StringComparison.OrdinalIgnoreCase))
                        return lo.Reference;
                }
                for (int i = 0; i < filtered.Count; i++)
                {
                    LinearCampaignTaskForceLoadoutOption lo = filtered[i] as LinearCampaignTaskForceLoadoutOption;
                    if (lo == null) continue;
                    if ((lo.Reference != null && lo.Reference.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        || (lo.DisplayName != null && lo.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                        return lo.Reference;
                }
                return null;
            }

            if (!string.IsNullOrEmpty(authoredLoadout))
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    LinearCampaignTaskForceLoadoutOption lo = filtered[i] as LinearCampaignTaskForceLoadoutOption;
                    if (lo != null && string.Equals(lo.Reference, authoredLoadout, StringComparison.OrdinalIgnoreCase))
                        return lo.Reference;
                }
            }

            LinearCampaignTaskForceLoadoutOption first = filtered[0] as LinearCampaignTaskForceLoadoutOption;
            return first != null ? first.Reference : authoredLoadout;
        }

        private static bool IsItemEligibleForSlot(LinearCampaignTaskForceBuilderRosterItem item, object slot)
        {
            Type t = AirTaskingRulesType();
            if (t == null) return false;
            MethodInfo mi = t.GetMethod("IsEligibleForSlot", AnyStatic);
            if (mi == null) return false;
            object v = InvokeStatic(mi, new object[] { item, slot });
            return v is bool && (bool)v;
        }

        private static IEnumerable GetAircraftSources(
            LinearCampaignTaskForceBuilderRosterItem item, LinearCampaignTaskForceSnapshot snap)
        {
            Type t = AirTaskingRulesType();
            if (t == null) return null;
            MethodInfo mi = t.GetMethod("GetAircraftSources", AnyStatic);
            if (mi == null) return null;
            return InvokeStatic(mi, new object[] { item, snap }) as IEnumerable;
        }

        private static int GetAircraftSourceCount(
            LinearCampaignTaskForceBuilderRosterItem item, string sourceId, LinearCampaignTaskForceSnapshot snap)
        {
            Type t = AirTaskingRulesType();
            if (t == null) return 0;
            MethodInfo mi = t.GetMethod("GetAircraftSourceCount", AnyStatic);
            if (mi == null) return 0;
            object v = InvokeStatic(mi, new object[] { item, sourceId, snap });
            return v is int ? (int)v : 0;
        }

        private static IList FilterLoadouts(LinearCampaignTaskForceBuilderRosterItem item, object rule)
        {
            if (rule == null) return null;
            Type t = AirTaskingRulesType();
            if (t == null) return null;
            MethodInfo mi = t.GetMethod("FilterLoadouts", AnyStatic);
            if (mi == null) return null;
            return InvokeStatic(mi, new object[] { item, rule }) as IList;
        }

        private static string FindSourceDisplayName(
            object ctx, LinearCampaignTaskForceBuilderRosterItem item, string sourceId)
        {
            if (ctx == null) return sourceId;
            try
            {
                object v = InvokeMethod(ctx, "FindSourceDisplayName", new object[] { item, sourceId });
                string s = v as string;
                return !string.IsNullOrEmpty(s) ? s : sourceId;
            }
            catch (Exception) { return sourceId; }
        }

        private static IDictionary ReadAirTaskingSaved(int missionIndex)
        {
            Type t = AirTaskingStoreType();
            if (t == null) return null;
            MethodInfo mi = t.GetMethod("Read", AnyStatic, null, new Type[] { typeof(int) }, null);
            if (mi == null) return null;
            return InvokeStatic(mi, new object[] { missionIndex }) as IDictionary;
        }

        private static string BuildAirAssignmentKey(string roleId, int slotIndex, string unitCategory)
        {
            Type t = AirTaskingStoreType();
            if (t == null) return null;
            MethodInfo mi = t.GetMethod("BuildAssignmentKey", AnyStatic);
            if (mi == null) return null;
            return InvokeStatic(mi, new object[] { roleId, slotIndex, unitCategory }) as string;
        }

        private static string BuildReservationKey(string instanceId, string sourceId)
        {
            Type t = AirTaskingStoreType();
            if (t != null)
            {
                MethodInfo mi = t.GetMethod("BuildReservationKey", AnyStatic);
                if (mi != null)
                {
                    string k = InvokeStatic(mi, new object[] { instanceId, sourceId }) as string;
                    if (!string.IsNullOrEmpty(k)) return k;
                }
            }
            return (instanceId ?? "") + "|" + (sourceId ?? "");
        }

        private static int GetReserved(Dictionary<string, int> reserved, string instanceId, string sourceId)
        {
            int cur;
            return reserved.TryGetValue(BuildReservationKey(instanceId, sourceId), out cur) ? cur : 0;
        }

        private static void AddReserved(Dictionary<string, int> reserved, string instanceId, string sourceId, int delta)
        {
            string k = BuildReservationKey(instanceId, sourceId);
            int cur;
            reserved.TryGetValue(k, out cur);
            reserved[k] = cur + delta;
        }

        private static object CreateAirAssignment(
            string roleId, int slotIndex, string unitCategory,
            string instanceId, string sourceInstanceId, string loadoutRef, int count)
        {
            Type t = AirTaskingAssignmentType();
            if (t == null)
                throw new ApiException(500, "type_not_found", "LinearCampaignTaskForceAirTaskingAssignment type not found", false);
            ConstructorInfo ci = t.GetConstructor(
                AnyInst, null,
                new Type[]
                {
                    typeof(string), typeof(int), typeof(string),
                    typeof(string), typeof(string), typeof(string), typeof(int)
                },
                null);
            if (ci == null)
                throw new ApiException(500, "member_not_found", "AirTaskingAssignment constructor not found", false);
            return ci.Invoke(new object[] { roleId, slotIndex, unitCategory, instanceId, sourceInstanceId, loadoutRef, count });
        }

        private static void WriteAirTaskingAssignments(int missionIndex, List<object> assignments)
        {
            Type storeType = AirTaskingStoreType();
            Type itemType = AirTaskingAssignmentType();
            if (storeType == null || itemType == null)
                throw new ApiException(500, "type_not_found", "AirTaskingStore types not found", false);
            Array typed = Array.CreateInstance(itemType, assignments.Count);
            for (int i = 0; i < assignments.Count; i++)
                typed.SetValue(assignments[i], i);

            MethodInfo mi = storeType.GetMethod("Write", AnyStatic);
            if (mi == null)
                throw new ApiException(500, "member_not_found", "AirTaskingStore.Write not found", false);
            InvokeStatic(mi, new object[] { missionIndex, typed });
        }

        private static JObject SerializeAirAssignment(object a)
        {
            JObject jo = new JObject();
            jo["roleId"] = Tok(ReadStringProp(a, "RoleId"));
            jo["slotIndex"] = ReadIntProp(a, "SlotIndex", 0);
            jo["unitCategory"] = Tok(ReadStringProp(a, "UnitCategory"));
            jo["instanceId"] = Tok(ReadStringProp(a, "InstanceId"));
            jo["sourceInstanceId"] = Tok(ReadStringProp(a, "SourceInstanceId"));
            jo["loadout"] = Tok(ReadStringProp(a, "LoadoutReference"));
            jo["count"] = ReadIntProp(a, "AircraftCount", 0);
            return jo;
        }

        private static void TryRefreshAirborne(LinearCampaignMapViewModel vm)
        {
            try { InvokeMethod(vm, "RefreshStartingAirborneFlights", new object[0]); }
            catch (Exception) { }
        }

        // =====================================================================
        // Helpers: Ships, Zones, Missions & Path Resolution
        // =====================================================================

        private sealed class ShipInfo
        {
            public string InstanceId;
            public string DisplayName;
            public string ClassName;
            public string UnitType;
        }

        private sealed class ZoneInfo
        {
            public string Id;
            public string Label;
            public LinearCampaignDeploymentChecklistRow Row;
        }

        private static JObject ZoneShip(string id, string name, string unitType, bool? canEdit)
        {
            JObject ship = new JObject();
            ship["instanceId"] = Tok(id);
            ship["name"] = Tok(name);
            ship["unitType"] = Tok(unitType);
            ship["canEdit"] = canEdit.HasValue ? (JToken)new JValue(canEdit.Value) : NullTok();
            return ship;
        }

        private static List<ShipInfo> CollectShips(LinearCampaignMapViewModel vm)
        {
            List<ShipInfo> list = new List<ShipInfo>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (vm.StandardTaskForces != null)
            {
                for (int i = 0; i < vm.StandardTaskForces.Count; i++)
                {
                    LinearCampaignStandardTaskForceEntry tf = vm.StandardTaskForces[i];
                    if (tf == null || tf.ManagerUnits == null) continue;
                    for (int j = 0; j < tf.ManagerUnits.Count; j++)
                    {
                        LinearCampaignTaskForceStatusUnitRow ur = tf.ManagerUnits[j];
                        if (ur == null || ur.Item == null || ur.Item.IsAirUnit) continue;
                        string id = ur.Item.InstanceId;
                        if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                        ShipInfo si = new ShipInfo();
                        si.InstanceId = id;
                        si.DisplayName = !string.IsNullOrEmpty(ur.Item.VariantDisplayName)
                            ? ur.Item.VariantDisplayName
                            : (ur.Item.DisplayName ?? "");
                        si.ClassName = !string.IsNullOrEmpty(ur.ClassName) ? ur.ClassName : (ur.Item.ClassName ?? "");
                        si.UnitType = ur.Item.UnitType ?? "";
                        list.Add(si);
                    }
                }
            }

            if (vm.MissionDeploymentChecklist != null)
            {
                for (int i = 0; i < vm.MissionDeploymentChecklist.Count; i++)
                {
                    LinearCampaignDeploymentChecklistRow row = vm.MissionDeploymentChecklist[i];
                    if (row == null) continue;
                    if (row.IsIndividual && !string.IsNullOrEmpty(row.Id) && seen.Add(row.Id))
                    {
                        ShipInfo si = new ShipInfo();
                        si.InstanceId = row.Id;
                        si.DisplayName = row.Name ?? "";
                        si.ClassName = "";
                        si.UnitType = row.UnitType ?? "";
                        list.Add(si);
                    }
                    if (row.Ships != null)
                    {
                        for (int j = 0; j < row.Ships.Count; j++)
                        {
                            LinearCampaignDeploymentChecklistRow sr = row.Ships[j];
                            if (sr == null || string.IsNullOrEmpty(sr.Id) || !seen.Add(sr.Id)) continue;
                            ShipInfo si = new ShipInfo();
                            si.InstanceId = sr.Id;
                            si.DisplayName = sr.Name ?? "";
                            si.ClassName = "";
                            si.UnitType = sr.UnitType ?? "";
                            list.Add(si);
                        }
                    }
                }
            }
            return list;
        }

        private static List<ZoneInfo> CollectZones(LinearCampaignMapViewModel vm)
        {
            List<ZoneInfo> list = new List<ZoneInfo>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (vm.MissionDeploymentChecklist != null)
            {
                for (int i = 0; i < vm.MissionDeploymentChecklist.Count; i++)
                {
                    LinearCampaignDeploymentChecklistRow row = vm.MissionDeploymentChecklist[i];
                    if (row == null || !row.IsDestination || string.IsNullOrEmpty(row.Id)) continue;
                    if (!seen.Add(row.Id)) continue;
                    ZoneInfo zi = new ZoneInfo();
                    zi.Id = row.Id;
                    zi.Label = row.Name ?? row.Id;
                    zi.Row = row;
                    list.Add(zi);
                }
            }

            if (list.Count == 0 && vm.SelectedMissionDeploymentZones != null)
            {
                for (int i = 0; i < vm.SelectedMissionDeploymentZones.Count; i++)
                {
                    LinearCampaignMapDeploymentZone mz = vm.SelectedMissionDeploymentZones[i];
                    if (mz == null || string.IsNullOrEmpty(mz.SectionName)) continue;
                    if (!seen.Add(mz.SectionName)) continue;
                    ZoneInfo zi = new ZoneInfo();
                    zi.Id = mz.SectionName;
                    zi.Label = mz.Label ?? mz.SectionName;
                    list.Add(zi);
                }
            }
            return list;
        }

        private static ShipInfo ResolveShip(List<ShipInfo> ships, string query)
        {
            string q = (query ?? "").Trim();
            if (q.Length == 0)
                throw new ApiException(400, "bad_value", "ship identifier cannot be empty", false);

            List<ShipInfo> exact = new List<ShipInfo>();
            List<ShipInfo> sub = new List<ShipInfo>();

            for (int i = 0; i < ships.Count; i++)
            {
                ShipInfo s = ships[i];
                if (string.Equals(s.InstanceId, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.DisplayName, q, StringComparison.OrdinalIgnoreCase))
                    exact.Add(s);
                else if (s.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    sub.Add(s);
            }

            List<ShipInfo> picked = exact.Count > 0 ? exact : sub;
            if (picked.Count == 0)
                throw new ApiException(400, "bad_value", "unknown ship '" + query + "'", false);
            if (picked.Count > 1)
            {
                List<string> names = new List<string>();
                for (int i = 0; i < picked.Count; i++) names.Add(picked[i].DisplayName + " (" + picked[i].InstanceId + ")");
                throw new ApiException(400, "ambiguous",
                    "ship '" + query + "' matched multiple ships: " + string.Join(", ", names.ToArray()), false);
            }
            return picked[0];
        }

        private static ZoneInfo ResolveZone(List<ZoneInfo> zones, string query)
        {
            string q = (query ?? "").Trim();
            List<ZoneInfo> exact = new List<ZoneInfo>();
            List<ZoneInfo> sub = new List<ZoneInfo>();

            for (int i = 0; i < zones.Count; i++)
            {
                ZoneInfo z = zones[i];
                if (string.Equals(z.Id, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(z.Label, q, StringComparison.OrdinalIgnoreCase))
                    exact.Add(z);
                else if (z.Label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                    || z.Id.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    sub.Add(z);
            }

            List<ZoneInfo> picked = exact.Count > 0 ? exact : sub;
            if (picked.Count == 0)
            {
                List<string> avail = new List<string>();
                for (int i = 0; i < zones.Count; i++) avail.Add(zones[i].Id + " (" + zones[i].Label + ")");
                throw new ApiException(400, "bad_value",
                    "unknown deployment zone '" + query + "' (available: " + string.Join(", ", avail.ToArray()) + ")", false);
            }
            if (picked.Count > 1)
            {
                List<string> avail = new List<string>();
                for (int i = 0; i < picked.Count; i++) avail.Add(picked[i].Id + " (" + picked[i].Label + ")");
                throw new ApiException(400, "ambiguous",
                    "zone '" + query + "' matched multiple zones: " + string.Join(", ", avail.ToArray()), false);
            }
            return picked[0];
        }

        private static LinearCampaignStandardTaskForceEntry ResolveTaskForce(LinearCampaignMapViewModel vm, string query)
        {
            string q = query.Trim();
            List<LinearCampaignStandardTaskForceEntry> exact = new List<LinearCampaignStandardTaskForceEntry>();
            List<LinearCampaignStandardTaskForceEntry> sub = new List<LinearCampaignStandardTaskForceEntry>();

            if (vm.StandardTaskForces != null)
            {
                for (int i = 0; i < vm.StandardTaskForces.Count; i++)
                {
                    LinearCampaignStandardTaskForceEntry tf = vm.StandardTaskForces[i];
                    if (tf == null) continue;
                    if (string.Equals(tf.ForceId, q, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(tf.Name, q, StringComparison.OrdinalIgnoreCase))
                        exact.Add(tf);
                    else if ((tf.Name != null && tf.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        || (tf.ForceId != null && tf.ForceId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                        sub.Add(tf);
                }
            }
            List<LinearCampaignStandardTaskForceEntry> picked = exact.Count > 0 ? exact : sub;
            if (picked.Count == 0)
                throw new ApiException(400, "bad_value", "unknown task_force '" + query + "'", false);
            if (picked.Count > 1)
                throw new ApiException(400, "ambiguous", "task_force '" + query + "' matched multiple task forces", false);
            return picked[0];
        }

        private static LinearCampaignEvent ResolveCampaignEvent(
            LinearCampaignMapViewModel vm, string query, int? index)
        {
            if (vm.Missions == null || vm.Missions.Count == 0)
                throw new ApiException(404, "not_found", "campaign has no mission events", false);

            if (index.HasValue)
            {
                for (int i = 0; i < vm.Missions.Count; i++)
                {
                    LinearCampaignEvent ev = vm.Missions[i];
                    if (ev != null && IsCampaignMission(ev) && GetMissionIndex(ev) == index.Value)
                        return ev;
                }
                throw new ApiException(404, "not_found", "no campaign mission with index " + index.Value, false);
            }

            string q = query.Trim();
            List<LinearCampaignEvent> exact = new List<LinearCampaignEvent>();
            List<LinearCampaignEvent> sub = new List<LinearCampaignEvent>();

            for (int i = 0; i < vm.Missions.Count; i++)
            {
                LinearCampaignEvent ev = vm.Missions[i];
                if (ev == null) continue;
                string title = GetEventTitle(ev) ?? "";
                string fn = IsCampaignMission(ev) ? (ReadStringField(ev, "fileName") ?? "") : "";
                if (string.Equals(ev.EventName, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(title, q, StringComparison.OrdinalIgnoreCase))
                    exact.Add(ev);
                else if ((ev.EventName != null && ev.EventName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                    || fn.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    sub.Add(ev);
            }

            List<LinearCampaignEvent> picked = exact.Count > 0 ? exact : sub;
            if (picked.Count == 0)
                throw new ApiException(404, "not_found", "no campaign event matched '" + query + "'", false);
            if (picked.Count > 1)
                throw new ApiException(400, "ambiguous", "campaign event '" + query + "' matched multiple entries", false);
            return picked[0];
        }

        private static void AppendDeploymentPostState(JObject o, LinearCampaignMapViewModel vm)
        {
            Dictionary<string, string> plan = ReadShipPlan(vm);
            JObject planObj = new JObject();
            foreach (KeyValuePair<string, string> kv in plan) planObj[kv.Key] = Tok(kv.Value);
            o["shipPlan"] = planObj;
            o["canPlay"] = vm.CanPlaySelectedMission;
            o["playBlockReason"] = Tok(NullIfEmpty(vm.SelectedMissionPlayBlockReason));
            o["readiness"] = Tok(NullIfEmpty(vm.MissionDeploymentReadiness));
            o["checklistSummary"] = Tok(NullIfEmpty(vm.MissionDeploymentChecklistSummary));
            o["feedback"] = Tok(NullIfEmpty(vm.MissionDeploymentFeedback));
        }

        // The checklist groups several native placement sections under one destination.
        // A Taskforce*Vessel* name alone does not imply that a section is a screen station.
        private const string ReplacementScreen = "__replacement_screen";

        private static bool MatchesDestination(string requested, string actual, HashSet<string> screenStations)
        {
            if (string.IsNullOrEmpty(requested)) return string.IsNullOrEmpty(actual);
            if (string.Equals(requested, ReplacementScreen, StringComparison.OrdinalIgnoreCase))
                return !string.IsNullOrEmpty(actual) && screenStations != null && screenStations.Contains(actual);
            return string.Equals(requested, actual, StringComparison.OrdinalIgnoreCase);
        }

        // ChangeMissionShipPlan models a drag in the roster. A single ship can be detached
        // into a new standard task force, which a ship-plan rollback cannot undo. Build the
        // entire request in memory using the game's own slot allocator and limits instead.
        private static string StageReplacementPlan(LinearCampaignMapViewModel vm, LinearCampaignEvent mission,
            Dictionary<string, string> before, bool clearFirst, Dictionary<string, string> desired,
            List<string> screenShips, out HashSet<string> screenStations, out Dictionary<string, string> staged)
        {
            staged = null;
            screenStations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Type rulesType = GameAsm.GetType("SeapowerUI.ViewModels.TaskForceDeploymentZoneRules");
            Type modeType = ModeRulesType();
            MethodInfo open = modeType == null ? null : modeType.GetMethod("OpenCampaignIni", AnyStatic);
            MethodInfo read = rulesType == null ? null : rulesType.GetMethod("Read", AnyStatic);
            if (open == null || read == null) return "native deployment rules are unavailable";
            object ini = InvokeStatic(open, new object[0]);
            IEnumerable rules = InvokeStatic(read, new object[] { ini, mission, null }) as IEnumerable;
            if (rules == null) return "could not read the selected mission's deployment rules";
            foreach (object rule in rules)
            {
                if (!ReadBoolProp(rule, "IsScreenStation", false)) continue;
                string section = ReadStringProp(rule, "PlacementSection");
                if (!string.IsNullOrEmpty(section)) screenStations.Add(section);
            }
            if (screenStations.Count == 0) return "the selected mission has no replacement screen stations";

            // ResetMissionDeployment starts from the automatic plan. Use that same baseline
            // without resetting the live roster or clearing saved positions on a refusal.
            Dictionary<string, string> baseline = clearFirst
                ? InvokeMethod(vm, "CreateAutomaticMissionShipPlan", new object[] { mission, false }) as Dictionary<string, string>
                : before;
            if (baseline == null) return "could not create the initial deployment plan";
            Dictionary<string, string> unchanged = new Dictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase);
            foreach (string id in desired.Keys) unchanged.Remove(id);
            Dictionary<string, string> working = new Dictionary<string, string>(unchanged, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> kv in desired)
            {
                if (!string.IsNullOrEmpty(kv.Value) && !string.Equals(kv.Value, ReplacementScreen, StringComparison.OrdinalIgnoreCase))
                    working[kv.Key] = kv.Value;
            }

            // The final argument is an out Dictionary. Pass the whole group in one drop
            // so the native allocator reserves distinct, eligible stations for every hull.
            object[] drop = new object[] { working, screenShips, ReplacementScreen, rules, null };
            if (!(bool)InvokeMethod(vm, "TryBuildMissionDropPlan", drop))
                return "the requested ships do not fit the available replacement screen stations";
            staged = drop[4] as Dictionary<string, string>;
            if (staged == null) return "native replacement allocator returned no plan";
            foreach (KeyValuePair<string, string> kv in desired)
            {
                string actual;
                staged.TryGetValue(kv.Key, out actual);
                if (!MatchesDestination(kv.Value, actual, screenStations))
                    return "native deployment plan did not place ship " + kv.Key + " in the requested zone";
            }
            if (!(bool)InvokeMethod(vm, "CanApplyMissionShipPlan", new object[] { unchanged, staged, rules, null, null }))
                return "the requested deployment does not meet the selected mission's assignment limits or eligibility rules";
            return null;
        }

        private static Dictionary<string, string> ReadShipPlan(LinearCampaignMapViewModel vm, bool required = false)
        {
            Dictionary<string, string> res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Dictionary<string, string> raw = InvokeMethod(vm, "GetMissionShipPlan", new object[0]) as Dictionary<string, string>;
                if (raw == null && required)
                    throw new ApiException(500, "missing_ship_plan", "could not read the mission ship plan", false);
                if (raw != null)
                {
                    foreach (KeyValuePair<string, string> kv in raw)
                        res[kv.Key] = kv.Value;
                }
            }
            catch (Exception) { if (required) throw; }
            return res;
        }

        private static void RecordShipZoneChoices(
            LinearCampaignDeploymentChecklistRow row, Dictionary<string, List<string>> map)
        {
            if (row == null || string.IsNullOrEmpty(row.Id) || row.Zones == null) return;
            List<string> list = new List<string>();
            for (int i = 0; i < row.Zones.Count; i++)
            {
                LinearCampaignDeploymentZoneChoice ch = row.Zones[i];
                if (ch != null && !string.IsNullOrEmpty(ch.Id) && ch.IsEnabled)
                    list.Add(ch.Id);
            }
            map[row.Id] = list;
        }

        private static LinearCampaignMapViewModel RequireCampaignVm()
        {
            LinearCampaignMapViewModel vm = LinearCampaignMapViewModel.Instance;
            string scene = SceneManager.GetActiveScene().name;
            if (vm == null || !string.Equals(scene, "linear-campaign", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(409, "not_in_campaign",
                    "linear-campaign view is not active (current scene: " + (scene ?? "unknown") + ")", false);
            return vm;
        }

        private static object GetLinearCampaignInstance()
        {
            try
            {
                Type lcType = LinearCampaignType();
                if (lcType == null || lcType.BaseType == null) return null;
                MethodInfo existsMi = lcType.BaseType.GetMethod("InstanceExists", AnyStatic, null, new Type[] { typeof(bool) }, null);
                if (existsMi != null)
                {
                    object ex = existsMi.Invoke(null, new object[] { false });
                    if (!(ex is bool) || !(bool)ex) return null;
                }
                PropertyInfo instPi = lcType.BaseType.GetProperty("Instance", AnyStatic);
                return instPi != null ? instPi.GetValue(null, null) : null;
            }
            catch (Exception) { return null; }
        }

        private static bool IsCampaignMission(LinearCampaignEvent ev)
        {
            if (ev == null) return false;
            Type mt = LinearCampaignMissionType();
            return mt != null && mt.IsInstanceOfType(ev);
        }

        private static int GetMissionIndex(LinearCampaignEvent ev)
        {
            if (ev == null) return -1;
            Type smt = SaveManagerType();
            if (smt != null && !string.IsNullOrEmpty(ev.EventName))
            {
                try
                {
                    MethodInfo mi = smt.GetMethod("ParseMissionSectionIndex", AnyStatic, null, new Type[] { typeof(string) }, null);
                    if (mi != null)
                    {
                        object v = InvokeStatic(mi, new object[] { ev.EventName });
                        if (v is int && (int)v > 0) return (int)v;
                    }
                }
                catch (Exception) { }
            }
            object idxField = ReadField(ev, "_index");
            return idxField is int ? (int)idxField : -1;
        }

        private static string GetEventTitle(LinearCampaignEvent ev)
        {
            if (ev == null) return null;
            LinearCampaignLanguageData ld = ev.SelectedLanguage;
            if (ld != null)
            {
                if (!string.IsNullOrEmpty(ld.MissionName)) return ld.MissionName;
                if (!string.IsNullOrEmpty(ld.DisplayName)) return ld.DisplayName;
            }
            return ev.EventName;
        }

        private static string ResolveAllowedCampaignPath(string raw)
        {
            string streaming = System.IO.Path.GetFullPath(Application.streamingAssetsPath);
            string saves = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.persistentDataPath, "Saves"));
            string campaignSaves = System.IO.Path.GetFullPath(System.IO.Path.Combine(saves, "campaigns"));

            string candidate;
            if (System.IO.Path.IsPathRooted(raw))
            {
                candidate = System.IO.Path.GetFullPath(raw);
            }
            else
            {
                string inCampaignSaves = System.IO.Path.GetFullPath(System.IO.Path.Combine(campaignSaves, raw));
                string inSaves = System.IO.Path.GetFullPath(System.IO.Path.Combine(saves, raw));
                string inStreaming = System.IO.Path.GetFullPath(System.IO.Path.Combine(streaming, raw));
                if (File.Exists(inCampaignSaves)) candidate = inCampaignSaves;
                else if (File.Exists(inSaves)) candidate = inSaves;
                else if (File.Exists(inStreaming)) candidate = inStreaming;
                else candidate = inCampaignSaves;
            }

            string ext = System.IO.Path.GetExtension(candidate);
            if (!string.Equals(ext, ".sav", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".ini", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "bad_value", "campaign path must end with .sav or .ini", false);

            bool allowed = IsUnderDirectory(candidate, saves) || IsUnderDirectory(candidate, streaming);
            if (!allowed)
                throw new ApiException(403, "path_not_allowed",
                    "campaign path must reside under the Sea Power saves directory or StreamingAssets", false);

            if (!File.Exists(candidate))
                throw new ApiException(404, "campaign_not_found", "campaign file not found: " + candidate, false);

            return candidate;
        }

        private static bool IsUnderDirectory(string filePath, string dirPath)
        {
            string normDir = dirPath.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? dirPath
                : dirPath + System.IO.Path.DirectorySeparatorChar;
            return filePath.StartsWith(normDir, StringComparison.OrdinalIgnoreCase);
        }

        // =====================================================================
        // Helpers: Reflection & JSON
        // =====================================================================

        private static void RequireMain(string op)
        {
            if (!Core.IsMain)
                throw new ApiException(500, "off_main_thread", op + " must run on the Unity main thread", false);
        }

        private static JObject Refusal(string message)
        {
            JObject o = new JObject();
            o["ok"] = false;
            o["refused"] = true;
            o["executed"] = false;
            o["error"] = message;
            return o;
        }

        private static object InvokeMethod(object target, string methodName, object[] args)
        {
            if (target == null)
                throw new ApiException(500, "null_target", "cannot invoke " + methodName + " on null", false);
            Type t = target.GetType();
            while (t != null)
            {
                MethodInfo[] methods = t.GetMethods(AnyInst | BindingFlags.DeclaredOnly);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo mi = methods[i];
                    if (mi.Name != methodName) continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length != args.Length) continue;
                    bool match = true;
                    for (int j = 0; j < ps.Length; j++)
                    {
                        if (args[j] == null)
                        {
                            if (ps[j].ParameterType.IsValueType && Nullable.GetUnderlyingType(ps[j].ParameterType) == null)
                            { match = false; break; }
                        }
                        else if (!ps[j].ParameterType.IsAssignableFrom(args[j].GetType()))
                        {
                            Type under = Nullable.GetUnderlyingType(ps[j].ParameterType);
                            if (under == null || !under.IsAssignableFrom(args[j].GetType()))
                            { match = false; break; }
                        }
                    }
                    if (!match) continue;
                    try { return mi.Invoke(target, args); }
                    catch (TargetInvocationException tie)
                    {
                        Exception inner = tie.InnerException ?? tie;
                        throw new ApiException(500, "invoke_failed", methodName + ": " + inner.Message, false);
                    }
                }
                t = t.BaseType;
            }
            throw new ApiException(500, "member_not_found",
                "method not found on " + target.GetType().FullName + ": " + methodName, false);
        }

        private static object InvokeStatic(MethodInfo mi, object[] args)
        {
            try { return mi.Invoke(null, args); }
            catch (TargetInvocationException tie)
            {
                Exception inner = tie.InnerException ?? tie;
                throw new ApiException(500, "invoke_failed", mi.Name + ": " + inner.Message, false);
            }
        }

        private static object ReadField(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            while (t != null)
            {
                FieldInfo f = t.GetField(name, AnyInst | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(obj);
                t = t.BaseType;
            }
            return null;
        }

        private static string ReadStringField(object obj, string name)
        {
            object v = ReadField(obj, name);
            return v != null ? v.ToString() : null;
        }

        private static object ReadProp(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            while (t != null)
            {
                PropertyInfo p = t.GetProperty(name, AnyInst | BindingFlags.DeclaredOnly);
                if (p != null) return p.GetValue(obj, null);
                t = t.BaseType;
            }
            return null;
        }

        private static string ReadStringProp(object obj, string name)
        {
            object v = ReadProp(obj, name);
            return v != null ? v.ToString() : null;
        }

        private static bool ReadBoolProp(object obj, string name, bool fallback)
        {
            object v = ReadProp(obj, name);
            return v is bool ? (bool)v : fallback;
        }

        private static int ReadIntProp(object obj, string name, int fallback)
        {
            object v = ReadProp(obj, name);
            return v is int ? (int)v : fallback;
        }

        private static JArray StringListToJson(IEnumerable seq)
        {
            JArray arr = new JArray();
            if (seq == null) return arr;
            foreach (object item in seq)
            {
                if (item != null) arr.Add(item.ToString());
            }
            return arr;
        }

        private static string NullIfEmpty(string s)
        {
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static JToken Tok(string s)
        {
            return s == null ? (JToken)JValue.CreateNull() : (JToken)new JValue(s);
        }

        private static JToken NullTok()
        {
            return JValue.CreateNull();
        }

        private static JToken FiniteOrNull(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return JValue.CreateNull();
            return new JValue(d);
        }

        private static void RejectUnknown(JObject req, string op, string[] allowed)
        {
            if (req == null) return;
            foreach (JProperty p in req.Properties())
            {
                bool ok = false;
                for (int i = 0; i < allowed.Length; i++)
                {
                    if (allowed[i] == p.Name) { ok = true; break; }
                }
                if (!ok)
                    throw new ApiException(400, "unknown_field",
                        op + ": unknown field '" + p.Name + "' (accepted: " + string.Join(", ", allowed) + ")", false);
            }
        }

        private static string OptStr(JObject req, string field, string fallback)
        {
            if (req == null) return fallback;
            JToken t = req[field];
            if (t == null || t.Type == JTokenType.Null) return fallback;
            if (t.Type != JTokenType.String)
                throw new ApiException(400, "bad_type", field + " must be a string", false);
            return (string)t;
        }

        private static bool OptBool(JObject req, string field, bool fallback)
        {
            if (req == null) return fallback;
            JToken t = req[field];
            if (t == null || t.Type == JTokenType.Null) return fallback;
            if (t.Type != JTokenType.Boolean)
                throw new ApiException(400, "bad_type", field + " must be a boolean", false);
            return (bool)t;
        }

        private static int? OptNullableInt(JObject req, string field)
        {
            if (req == null) return null;
            JToken t = req[field];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type == JTokenType.Integer) return (int)t;
            throw new ApiException(400, "bad_type", field + " must be an integer", false);
        }
    }
}
