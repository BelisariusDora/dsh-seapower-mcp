// Extensions.cs - Read-only telemetry helpers (PR 1: towed sonar, ECM state, unit damage/fires/flooding/fuel).
//
// C#5 only (/langversion:5): no string interpolation, no null-propagation, no expression-bodied members, no out var.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SeaPower;

namespace SeaPowerAgentBridge
{
    internal static class Extensions
    {
        private const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static readonly Regex RichTagRe = new Regex("<[^>]+>", RegexOptions.Compiled);

        // =====================================================================
        // 1. Towed-Array Sonar & ECM Read-Only State
        // =====================================================================

        internal static JObject TowedSonarRead(ObjectBase u)
        {
            RequireMain("towed");
            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["unitType"] = u.GetType().Name;
            o["hasTowedSonar"] = u.HasTowedSonar();
            o["currentWaypointDeploysTowedSonar"] = u.CurrentWaypointDeploysTowedSonar();

            JArray list = new JArray();
            IList systems = ReadTowedSonarSystems(u);
            if (systems != null)
            {
                for (int i = 0; i < systems.Count; i++)
                {
                    SensorSystemSonar s = systems[i] as SensorSystemSonar;
                    if (s == null) continue;
                    JObject row = new JObject();
                    row["index"] = i;
                    row["name"] = Tok(ReadStringField(s, "_systemName") ?? s.ToString());
                    row["isOn"] = s.IsOn != null && s.IsOn.Value;
                    row["inoperable"] = s.Inoperable != null && s.Inoperable.Value;
                    row["isActiveSensor"] = s.IsActiveSensor;
                    row["searchBelowLayer"] = s.SearchBelowLayer != null && s.SearchBelowLayer.Value;
                    Sonar sonarObj = ReadField(s, "_sonar") as Sonar;
                    if (sonarObj != null && sonarObj.IsActive != null)
                        row["sonarActive"] = sonarObj.IsActive.Value;
                    TowedSystem parent = ReadField(s, "_parentTowedSystem") as TowedSystem;
                    if (parent != null)
                    {
                        row["towedState"] = parent.TowedSystemState.ToString();
                        row["isClipOnArray"] = parent._isClipOnArray;
                        row["needToRetractBeforeMove"] = parent._needToRetractBeforeMove;
                    }
                    list.Add(row);
                }
            }
            o["systems"] = list;
            return o;
        }

        internal static JObject EcmRead(ObjectBase u)
        {
            RequireMain("ecm");
            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["unitType"] = u.GetType().Name;
            o["offensiveAvailable"] = u.isOffensiveEcmSystemAvailable();
            o["isOffensivelyJamming"] = u.IsOffensivelyJamming != null && u.IsOffensivelyJamming.Value;
            o["freeJamChannels"] = u.NumberOfFreeJamChannels != null ? u.NumberOfFreeJamChannels.Value : 0;
            o["hasSelfScreeningJammer"] = u.HasSelfScreeningJammer;

            JArray mounts = new JArray();
            IList ecmList = ReadEcmSystems(u);
            if (ecmList != null)
            {
                for (int i = 0; i < ecmList.Count; i++)
                {
                    SensorSystemECM ecm = ecmList[i] as SensorSystemECM;
                    if (ecm == null) continue;
                    JObject row = new JObject();
                    row["index"] = i;
                    row["name"] = Tok(ReadStringField(ecm, "_systemName") ?? ecm.ToString());
                    row["isOn"] = ecm.IsOn != null && ecm.IsOn.Value;
                    row["inoperable"] = ecm.Inoperable != null && ecm.Inoperable.Value;
                    row["jams"] = ecm.Jams != null && ecm.Jams.Value;
                    row["activeMode"] = ecm.ActiveMode != null && ecm.ActiveMode.Value;
                    row["headingOfJam"] = ecm.HeadingOfJam != null ? FiniteOrNull(ecm.HeadingOfJam.Value) : NullTok();
                    ObjectBase assocTarget = ReadField(ecm, "_associatedTarget") as ObjectBase;
                    row["associatedTargetId"] = assocTarget != null ? (JToken)new JValue(assocTarget.UniqueID) : NullTok();
                    mounts.Add(row);
                }
            }
            o["mounts"] = mounts;
            return o;
        }

        // =====================================================================
        // 2. Unit Damage / Fires / Flooding / Fuel Readback
        // =====================================================================

        internal static void AppendUnitHealthSummary(ObjectBase u, JObject o, bool allowed)
        {
            if (o == null) return;
            if (!allowed || u == null)
            {
                o["integrityPercent"] = NullTok();
                o["damagePercent"] = NullTok();
                o["floodingPercent"] = NullTok();
                o["fireCount"] = NullTok();
                o["isSinking"] = NullTok();
                o["immobile"] = NullTok();
                o["fuelPercent"] = NullTok();
                return;
            }

            double integrityPct;
            double damagePct;
            double? floodingPct;
            int fireCount;
            bool isSinking;
            bool immobile;
            ReadUnitDamageNumbers(u, out integrityPct, out damagePct, out floodingPct, out fireCount, out isSinking, out immobile);

            o["integrityPercent"] = Math.Round(integrityPct, 1);
            o["damagePercent"] = Math.Round(damagePct, 1);
            o["floodingPercent"] = floodingPct.HasValue ? (JToken)new JValue(Math.Round(floodingPct.Value, 1)) : NullTok();
            o["fireCount"] = fireCount;
            o["isSinking"] = isSinking;
            o["immobile"] = immobile;

            double? fuelPct = ReadUnitFuelPercent(u);
            o["fuelPercent"] = fuelPct.HasValue ? (JToken)new JValue(Math.Round(fuelPct.Value, 1)) : NullTok();
        }

        internal static JObject BuildUnitDamageDetail(ObjectBase u)
        {
            JObject d = new JObject();
            if (u == null) return d;

            double integrityPct;
            double damagePct;
            double? floodingPct;
            int fireCount;
            bool isSinking;
            bool immobile;
            ReadUnitDamageNumbers(u, out integrityPct, out damagePct, out floodingPct, out fireCount, out isSinking, out immobile);

            d["integrityPercent"] = Math.Round(integrityPct, 1);
            d["damagePercent"] = Math.Round(damagePct, 1);
            d["floodingPercent"] = floodingPct.HasValue ? (JToken)new JValue(Math.Round(floodingPct.Value, 1)) : NullTok();
            d["fireCount"] = fireCount;
            d["isSinking"] = isSinking;
            d["immobile"] = immobile;

            Compartments comp = null;
            try { comp = u.Compartments; } catch (Exception) { comp = null; }

            d["capsized"] = comp != null && ReadBoolField(comp, "_capSized", false);
            d["lastInflictedDamage"] = comp != null ? Tok(CleanText(ReadStringField(comp, "_lastInflictedDamage"))) : NullTok();

            JArray firesArr = new JArray();
            if (comp != null)
            {
                Array cf = ReadField(comp, "_currentFires") as Array;
                if (cf != null)
                {
                    for (int i = 0; i < cf.Length; i++)
                    {
                        object fv = cf.GetValue(i);
                        if (fv == null) continue;
                        string s = fv.ToString();
                        if (!string.Equals(s, "No", StringComparison.OrdinalIgnoreCase) && s != "0")
                        {
                            JObject fo = new JObject();
                            fo["compartment"] = i;
                            fo["severity"] = s;
                            firesArr.Add(fo);
                        }
                    }
                }
            }
            d["fires"] = firesArr;

            int sysTotal = 0;
            int sysDamaged = 0;
            int sysDestroyed = 0;
            JArray inopArr = new JArray();
            object obp = ReadField(u, "_obp");
            IList systems = obp != null ? ReadField(obp, "_systems") as IList : null;
            if (systems != null)
            {
                for (int i = 0; i < systems.Count; i++)
                {
                    BaseSystem bs = systems[i] as BaseSystem;
                    if (bs == null) continue;
                    sysTotal++;
                    bool destroyed = false;
                    bool inop = false;
                    string dmgType = "No";
                    double sysInteg = 100.0;
                    try
                    {
                        destroyed = bs.IsDestroyed;
                        dmgType = bs.CurrentDamageType.ToString();
                        float ip = bs.CurrentIntegrityPercent;
                        sysInteg = ip <= 1.001f ? ip * 100.0 : ip;
                        if (bs.Inoperable != null) inop = bs.Inoperable.Value;
                    }
                    catch (Exception) { }

                    bool isDamaged = destroyed || inop || !string.Equals(dmgType, "No", StringComparison.OrdinalIgnoreCase) || sysInteg < 99.5;
                    if (destroyed) sysDestroyed++;
                    else if (isDamaged) sysDamaged++;

                    if (isDamaged && inopArr.Count < 16)
                    {
                        string sysName = null;
                        try { sysName = bs.DisplayName != null ? CleanText(bs.DisplayName.Value) : null; } catch (Exception) { }
                        if (string.IsNullOrEmpty(sysName)) sysName = bs.GetType().Name;
                        JObject so = new JObject();
                        so["name"] = sysName;
                        so["damageType"] = dmgType;
                        so["integrityPercent"] = Math.Round(Clamp(sysInteg, 0.0, 100.0), 1);
                        so["destroyed"] = destroyed;
                        so["inoperable"] = inop;
                        inopArr.Add(so);
                    }
                }
            }
            d["systemsTotal"] = sysTotal;
            d["systemsDamaged"] = sysDamaged;
            d["systemsDestroyed"] = sysDestroyed;
            d["damagedSystems"] = inopArr;
            return d;
        }

        internal static JObject BuildUnitFuelDetail(ObjectBase u)
        {
            JObject f = new JObject();
            if (u == null) return f;

            object obp = ReadField(u, "_obp");
            float curFuel = obp != null ? ReadFloatField(obp, "_currentFuelMass", -1f) : -1f;
            float maxFuel = obp != null ? ReadFloatField(obp, "_maxFuel", -1f) : -1f;
            float defMax = obp != null ? ReadFloatField(obp, "_defaultMaxFuel", -1f) : -1f;
            float loadoutFuel = obp != null ? ReadFloatField(obp, "_loadoutFuel", 0f) : 0f;
            float effMax = maxFuel > 0f ? maxFuel : (defMax > 0f ? defMax : 0f);
            bool unlimited = ReadBoolField(u, "_unlimitedFuel", false);

            double? fuelPct = ReadUnitFuelPercent(u);
            f["fuelPercent"] = fuelPct.HasValue ? (JToken)new JValue(Math.Round(fuelPct.Value, 1)) : NullTok();
            f["currentFuelKg"] = curFuel >= 0f ? FiniteOrNull(Math.Round(curFuel, 1)) : NullTok();
            f["maxFuelKg"] = effMax > 0f ? FiniteOrNull(Math.Round(effMax, 1)) : NullTok();
            f["loadoutFuelKg"] = loadoutFuel > 0f ? FiniteOrNull(Math.Round(loadoutFuel, 1)) : NullTok();
            f["unlimitedFuel"] = unlimited;

            Aircraft ac = u as Aircraft;
            if (ac != null)
            {
                try
                {
                    f["enduranceSeconds"] = ac.EnduranceInSec != null ? FiniteOrNull(Math.Round(ac.EnduranceInSec.Value, 1)) : NullTok();
                    f["rangeKm"] = ac.ActualRangeInKm != null ? FiniteOrNull(Math.Round(ac.ActualRangeInKm.Value, 1)) : NullTok();
                }
                catch (Exception)
                {
                    f["enduranceSeconds"] = NullTok();
                    f["rangeKm"] = NullTok();
                }
            }
            else
            {
                try
                {
                    f["enduranceSeconds"] = NullTok();
                    f["rangeKm"] = u.RangeInKm != null ? FiniteOrNull(Math.Round(u.RangeInKm.Value, 1)) : NullTok();
                }
                catch (Exception)
                {
                    f["enduranceSeconds"] = NullTok();
                    f["rangeKm"] = NullTok();
                }
            }
            return f;
        }

        private static void ReadUnitDamageNumbers(
            ObjectBase u,
            out double integrityPct,
            out double damagePct,
            out double? floodingPct,
            out int fireCount,
            out bool isSinking,
            out bool immobile)
        {
            integrityPct = 100.0;
            damagePct = 0.0;
            floodingPct = null;
            fireCount = 0;
            isSinking = false;
            immobile = false;

            bool destroyed = false;
            try { destroyed = u.IsDestroyed; } catch (Exception) { destroyed = false; }

            Compartments comp = null;
            try { comp = u.Compartments; } catch (Exception) { comp = null; }

            if (comp != null)
            {
                float tot = ReadFloatField(comp, "_totalIntegrity", -1f);
                float maxTot = ReadFloatField(comp, "_maxTotalIntegrity", -1f);
                if (maxTot > 0f && tot >= 0f)
                {
                    integrityPct = Clamp(100.0 * tot / maxTot, 0.0, 100.0);
                }
                else
                {
                    try
                    {
                        float ip = comp.IntegrityPercentage;
                        integrityPct = Clamp(ip, 0.0, 100.0);
                    }
                    catch (Exception) { }
                }

                try
                {
                    float fp = comp.FloodingPercentage;
                    if (!float.IsNaN(fp) && !float.IsInfinity(fp))
                        floodingPct = Clamp(fp, 0.0, 100.0);
                }
                catch (Exception) { }

                // _firesCount tracks allocated compartment fire slots (often 3 even on healthy hulls);
                // count active non-"No" entries in _currentFires when present.
                int fc = 0;
                object fcObj = ReadField(comp, "_firesCount");
                if (fcObj is int) fc = (int)fcObj;
                int cfCount = 0;
                Array cf = ReadField(comp, "_currentFires") as Array;
                if (cf != null)
                {
                    for (int i = 0; i < cf.Length; i++)
                    {
                        object fv = cf.GetValue(i);
                        if (fv == null) continue;
                        string s = fv.ToString();
                        if (!string.Equals(s, "No", StringComparison.OrdinalIgnoreCase) && s != "0")
                            cfCount++;
                    }
                }
                fireCount = cf != null ? cfCount : fc;
                isSinking = ReadBoolField(comp, "_isSinking", false);
                immobile = ReadBoolField(comp, "_immobile", false);
            }
            else if (u is LandUnit)
            {
                float luDmg = ReadFloatField(u, "_landUnitOverallDamage", 0f);
                float totPts = ReadFloatField(u, "_totalDamagePoints", 0f);
                if (totPts > 0f)
                {
                    damagePct = Clamp(100.0 * luDmg / totPts, 0.0, 100.0);
                    integrityPct = 100.0 - damagePct;
                }
                IList lf = ReadField(u, "_fires") as IList;
                if (lf != null) fireCount = lf.Count;
            }
            else
            {
                float ov = ReadFloatField(u, "_overallDamage", 0f);
                float totPts = ReadFloatField(u, "_totalDamagePoints", 0f);
                if (totPts > 0f && ov > 0f)
                {
                    damagePct = Clamp(100.0 * ov / totPts, 0.0, 100.0);
                    integrityPct = 100.0 - damagePct;
                }
            }

            if (destroyed)
            {
                integrityPct = 0.0;
                damagePct = 100.0;
            }
            else
            {
                damagePct = Clamp(100.0 - integrityPct, 0.0, 100.0);
            }
        }

        private static double? ReadUnitFuelPercent(ObjectBase u)
        {
            if (u == null) return null;
            if (ReadBoolField(u, "_unlimitedFuel", false)) return null;
            object obp = ReadField(u, "_obp");
            if (obp == null) return null;
            float cur = ReadFloatField(obp, "_currentFuelMass", -1f);
            float maxF = ReadFloatField(obp, "_maxFuel", -1f);
            if (maxF <= 0f) maxF = ReadFloatField(obp, "_defaultMaxFuel", -1f);
            if (cur < 0f || maxF <= 0f) return null;
            return Clamp(100.0 * cur / maxF, 0.0, 100.0);
        }

        // =====================================================================
        // 3. Shared Helpers
        // =====================================================================

        private static IList ReadTowedSonarSystems(ObjectBase u)
        {
            object obp = ReadField(u, "_obp");
            if (obp == null) return null;
            return ReadField(obp, "_towedSonarSystems") as IList;
        }

        private static IList ReadEcmSystems(ObjectBase u)
        {
            object obp = ReadField(u, "_obp");
            if (obp == null) return null;
            IList ecm = ReadField(obp, "_ecmSystems") as IList;
            if (ecm != null && ecm.Count > 0) return ecm;
            IList sensors = ReadField(obp, "_sensorSystems") as IList;
            if (sensors == null) return null;
            List<object> found = new List<object>();
            for (int i = 0; i < sensors.Count; i++)
            {
                if (sensors[i] is SensorSystemECM) found.Add(sensors[i]);
            }
            return found;
        }

        private static void RequireMain(string where)
        {
            if (!Core.IsMain)
                throw new ApiException(500, "off_main_thread", where + " must run on Unity main thread", false);
        }

        private static object ReadField(object target, string fieldName)
        {
            if (target == null) return null;
            Type t = target.GetType();
            while (t != null)
            {
                FieldInfo fi = t.GetField(fieldName, AnyInst | BindingFlags.DeclaredOnly);
                if (fi != null) return fi.GetValue(target);
                t = t.BaseType;
            }
            return null;
        }

        private static float ReadFloatField(object target, string fieldName, float fallback)
        {
            object v = ReadField(target, fieldName);
            if (v is float)
            {
                float f = (float)v;
                if (!float.IsNaN(f) && !float.IsInfinity(f)) return f;
            }
            if (v is double)
            {
                double d = (double)v;
                if (!double.IsNaN(d) && !double.IsInfinity(d)) return (float)d;
            }
            return fallback;
        }

        private static bool ReadBoolField(object target, string fieldName, bool fallback)
        {
            object v = ReadField(target, fieldName);
            if (v is bool) return (bool)v;
            return fallback;
        }

        private static string ReadStringField(object target, string fieldName)
        {
            object v = ReadField(target, fieldName);
            return v as string;
        }

        private static JToken Tok(string s)
        {
            return s == null ? (JToken)JValue.CreateNull() : (JToken)new JValue(s);
        }

        private static JToken NullTok()
        {
            return JValue.CreateNull();
        }

        private static JToken FiniteOrNull(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return JValue.CreateNull();
            return new JValue(v);
        }

        private static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string cleaned = RichTagRe.Replace(s, "");
            return cleaned.Trim();
        }

        private static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
