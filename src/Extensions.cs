// Extensions.cs - Tactical bridge extensions (PR 1 telemetry + PR 2 tactical writes + PR 3 mission lifecycle).
//
// C#5 only (/langversion:5): no string interpolation, no null-propagation, no expression-bodied members, no out var.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Noesis;
using SeaPower;
using SeapowerUI;
using SeapowerUI.ViewModels;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SeaPowerAgentBridge
{
    internal static class Extensions
    {
        private const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private static readonly Regex MarkupRegex = new Regex("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly char[] BadSaveChars = new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

        // Bridge-level reentrancy guard for asynchronous scene loads / mission reloads / exits.
        private static bool _sceneTransitionActive;
        private static string _sceneTransitionAction;
        private static DateTime _sceneTransitionStartedUtc;
        private static bool _sceneHookInstalled;
        private const double SceneTransitionTimeoutSeconds = 60.0;

        private static void EnsureSceneHook()
        {
            if (_sceneHookInstalled) return;
            _sceneHookInstalled = true;
            SceneManager.sceneLoaded += OnSceneLoadedClearTransition;
            SceneManager.sceneUnloaded += OnSceneUnloadedClearTransition;
        }

        private static void OnSceneLoadedClearTransition(Scene scene, LoadSceneMode mode)
        {
            ClearSceneTransition();
        }

        private static void OnSceneUnloadedClearTransition(Scene scene)
        {
            // Exiting a mission back to the main menu unloads "mission" onto the already-loaded
            // persistent "background" scene without firing sceneLoaded.
            if (_sceneTransitionActive
                && string.Equals(_sceneTransitionAction, "mission/exit_to_menu", StringComparison.Ordinal)
                && string.Equals(scene.name, "mission", StringComparison.Ordinal))
            {
                ClearSceneTransition();
            }
        }

        internal static bool IsLoadScreenActive()
        {
            try
            {
                if (!Singleton<LoadScreen>.InstanceExists(false)) return false;
                LoadScreen ls = Singleton<LoadScreen>.Instance;
                if (ls == null) return false;
                // ExecuteLoadScreen toggles cameraObject.enabled (true on entry, false on exit)
                // while keeping loadScreenView.gameObject active in the DontDestroyOnLoad root.
                UnityEngine.Camera cam = ReadField(ls, "cameraObject") as UnityEngine.Camera;
                if (cam != null && cam.enabled)
                    return true;
                NoesisView view = ReadField(ls, "loadScreenView") as NoesisView;
                if (view != null && view.EnableMouse)
                    return true;
            }
            catch (Exception) { }
            return false;
        }

        internal static bool IsSaveLoadInProgress()
        {
            try
            {
                FieldInfo fi = typeof(SaveLoadManager).GetField("_saveLoadInProgress", AnyStatic);
                if (fi != null)
                {
                    object v = fi.GetValue(null);
                    if (v is bool && (bool)v) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        internal static bool IsSceneTransitionFlagActive()
        {
            if (!_sceneTransitionActive) return false;
            double elapsed = (DateTime.UtcNow - _sceneTransitionStartedUtc).TotalSeconds;
            if (elapsed >= SceneTransitionTimeoutSeconds)
            {
                ClearSceneTransition();
                return false;
            }
            // Fallback if sceneUnloaded raced or mission already finished unloading to background.
            if (string.Equals(_sceneTransitionAction, "mission/exit_to_menu", StringComparison.Ordinal)
                && string.Equals(SceneManager.GetActiveScene().name, "background", StringComparison.Ordinal)
                && !IsLoadScreenActive())
            {
                ClearSceneTransition();
                return false;
            }
            return true;
        }

        internal static void RequireNoSceneTransitionInProgress(string op)
        {
            if (IsSceneTransitionFlagActive())
            {
                double elapsed = (DateTime.UtcNow - _sceneTransitionStartedUtc).TotalSeconds;
                throw new ApiException(409, "scene_transition_in_progress",
                    op + " refused: scene transition '" + (_sceneTransitionAction ?? "unknown")
                    + "' is already in progress (" + Math.Round(elapsed, 1) + "s elapsed)", true);
            }
            if (IsLoadScreenActive())
            {
                throw new ApiException(409, "scene_transition_in_progress",
                    op + " refused: game LoadScreen is currently active", true);
            }
            if (IsSaveLoadInProgress())
            {
                throw new ApiException(409, "scene_transition_in_progress",
                    op + " refused: SaveLoadManager._saveLoadInProgress is true", true);
            }
        }

        internal static void BeginSceneTransition(string action)
        {
            EnsureSceneHook();
            _sceneTransitionActive = true;
            _sceneTransitionAction = action;
            _sceneTransitionStartedUtc = DateTime.UtcNow;
        }

        internal static void ClearSceneTransition()
        {
            _sceneTransitionActive = false;
            _sceneTransitionAction = null;
        }

        // =====================================================================
        // 0. Mission State, Events, Popups, Save & Load
        // =====================================================================

        internal static JObject MissionState()
        {
            RequireMain("mission");
            JObject o = new JObject();
            string scene = SceneManager.GetActiveScene().name;
            string missionPath = Globals.currentMissionFilePath;
            bool hasManager = Singleton<MissionManager>.InstanceExists(false);
            bool hasInput = Singleton<InputHandler>.InstanceExists(false);
            bool inMission = scene == "mission" && hasManager && Globals._playerTaskforce != null;

            o["scene"] = Tok(scene);
            o["inMission"] = inMission;
            o["missionPath"] = Tok(missionPath);
            o["missionName"] = string.IsNullOrEmpty(missionPath)
                ? NullTok()
                : (JToken)Tok(System.IO.Path.GetFileNameWithoutExtension(missionPath));
            o["paused"] = inMission && GameTime.IsPaused();
            o["timeCompression"] = inMission ? (JToken)GameTime.TimeCompression : (JToken)0;
            // Preserve the legacy clock. It can include earlier sorties after a reload.
            // Use the same session clock as the player's plotting table for this run.
            o["elapsedSeconds"] = inMission ? GameTime.missionElapsedTime : 0.0;
            o["missionSeconds"] = inMission ? GameTime.missionSessionTime : 0.0;
            o["worldGeneration"] = SessionRegistry.WorldGeneration;
            // The native MissionEnded latch can stay false on the victory debrief.
            o["debriefOpen"] = inMission && GetActiveDebriefViewModel() != null;
            o["messagePaused"] = hasInput && Singleton<InputHandler>.Instance.IsInMessagePauseMode;
            o["menuOpen"] = hasInput && Singleton<InputHandler>.Instance.menuOpen;
            o["savingAllowed"] = SaveLoadManager.IsSavingAllowed;
            o["sceneTransitionInProgress"] = IsSceneTransitionFlagActive() || IsLoadScreenActive() || IsSaveLoadInProgress();

            if (hasManager)
            {
                MissionManager mm = Singleton<MissionManager>.Instance;
                o["missionEnded"] = mm.MissionEnded;
                object statusVal = ReadField(mm, "_missionStatus");
                o["missionStatus"] = statusVal != null ? (JToken)Tok(statusVal.ToString()) : NullTok();

                JArray objs = new JArray();
                if (mm.Objectives != null)
                {
                    for (int i = 0; i < mm.Objectives.Count; i++)
                    {
                        MissionManager.MissionObjective ob = mm.Objectives[i];
                        if (ob == null || ob.IsHidden) continue;
                        JObject jo = new JObject();
                        jo["id"] = Tok(ReadStringField(ob, "_id"));
                        jo["text"] = Tok(CleanText(ob.Text));
                        jo["status"] = ob.Status;
                        jo["isMain"] = ReadBoolField(ob, "_isMain", false);
                        jo["isCompleted"] = ReadBoolField(ob, "_isCompleted", false);
                        jo["isFailed"] = ReadBoolField(ob, "_isFailed", false);
                        jo["isCanceled"] = ReadBoolField(ob, "_isCanceled", false);
                        jo["completedScore"] = ReadFloatField(ob, "_completedScore", 0f);
                        jo["failedScore"] = ReadFloatField(ob, "_failedScore", 0f);
                        objs.Add(jo);
                    }
                }
                o["objectives"] = objs;
            }
            else
            {
                o["missionEnded"] = false;
                o["missionStatus"] = NullTok();
                o["objectives"] = new JArray();
            }

            if (Singleton<SeaPower.EventLog>.InstanceExists(false))
            {
                SeaPower.EventLog el = Singleton<SeaPower.EventLog>.Instance;
                string brief = (el.MissionBriefing != null) ? el.MissionBriefing.Value : null;
                o["briefing"] = Tok(CleanText(brief));
                o["forecast"] = Tok(CleanText(el.Forecast));
            }
            else
            {
                o["briefing"] = NullTok();
                o["forecast"] = NullTok();
            }

            return o;
        }

        internal static JObject MissionEvents(JObject query)
        {
            RequireMain("mission/events");
            int limit = OptInt(query, "limit", 50);
            if (limit < 1) limit = 1;
            if (limit > 200) limit = 200;

            JObject o = new JObject();
            JArray items = new JArray();
            int total = 0;

            MainGameViewModel mg = Globals._mainGameViewModel;
            if (mg != null && mg.EventLog != null && mg.EventLog.Alerts != null)
            {
                int count = mg.EventLog.Alerts.Count;
                total = count;
                int take = count < limit ? count : limit;
                // Native EventLog stores newest alerts at index 0; return chronological (oldest->newest).
                for (int i = take - 1; i >= 0; i--)
                {
                    Alert alert = mg.EventLog.Alerts[i];
                    if (alert == null) continue;
                    string raw = ReadAlertText(alert);
                    string text = CleanText(raw);
                    if (string.IsNullOrEmpty(text)) continue;
                    JObject row = new JObject();
                    row["index"] = i;
                    row["seq"] = count - 1 - i;
                    row["priority"] = alert.Priority;
                    row["time"] = alert.Time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    row["text"] = text;
                    items.Add(row);
                }
            }

            o["total"] = total;
            o["returned"] = items.Count;
            o["events"] = items;
            return o;
        }

        internal static JObject PopupsState()
        {
            RequireMain("mission/popups");
            JObject o = new JObject();
            bool hasInput = Singleton<InputHandler>.InstanceExists(false);
            o["messagePaused"] = hasInput && Singleton<InputHandler>.Instance.IsInMessagePauseMode;
            o["menuOpen"] = hasInput && Singleton<InputHandler>.Instance.menuOpen;

            bool briefingOpen = false;
            bool briefingCanPlay = false;
            string briefingTitle = null;
            if (Singleton<MenuSystemViewModel>.InstanceExists(false))
            {
                MenuSystemViewModel menu = Singleton<MenuSystemViewModel>.Instance;
                MissionBriefView bv = menu.CurrentWindow as MissionBriefView;
                if (bv != null)
                {
                    briefingOpen = true;
                    MissionBriefViewModel bvm = bv.DataContext as MissionBriefViewModel;
                    if (bvm != null)
                    {
                        briefingTitle = bvm.Title;
                        briefingCanPlay = bvm.PlayCommand != null && bvm.PlayCommand.CanExecute(null);
                    }
                }
            }
            o["briefingOpen"] = briefingOpen;
            o["debriefOpen"] = GetActiveDebriefViewModel() != null;
            o["briefingCanPlay"] = briefingCanPlay;
            o["briefingTitle"] = Tok(CleanText(briefingTitle));

            JArray modals = new JArray();
            List<Modal> openModals = CollectOpenModals();
            for (int i = 0; i < openModals.Count; i++)
            {
                Modal m = openModals[i];
                JObject jm = new JObject();
                jm["index"] = i;
                jm["type"] = m.GetType().Name;
                jm["actionMessage"] = Tok(CleanText(m.ActionMessage != null ? m.ActionMessage.ToString() : null));
                jm["canExecutePrimary"] = m.ActionCommand != null && m.ActionCommand.CanExecute(null);

                RichMissionMessageModal rich = m as RichMissionMessageModal;
                if (rich != null)
                {
                    jm["hasSecondaryAction"] = rich.HasSecondaryAction;
                    jm["secondaryActionMessage"] = Tok(CleanText(
                        rich.SecondaryActionMessage != null ? rich.SecondaryActionMessage.ToString() : null));
                    jm["canExecuteSecondary"] = rich.SecondaryActionCommand != null
                        && rich.SecondaryActionCommand.CanExecute(null);
                    jm["navalFrom"] = Tok(CleanText(rich.NavalMessageFrom));
                    jm["navalTo"] = Tok(CleanText(rich.NavalMessageTo));
                    jm["navalInfo"] = Tok(CleanText(rich.NavalMessageInfo));
                    jm["navalSubject"] = Tok(CleanText(rich.NavalMessageSubject));
                    jm["dateTimeGroup"] = Tok(CleanText(rich.NavalMessageDateTimeGroup));
                    jm["argentinaHeading"] = Tok(CleanText(rich.ArgentinaMessageHeading));
                    jm["objectivesHeader"] = Tok(CleanText(rich.MissionObjectivesHeader));
                }
                else
                {
                    jm["hasSecondaryAction"] = false;
                }

                JArray lines = new JArray();
                List<string> textLines = new List<string>();
                CollectVisualText(m, textLines, 0, 80);
                for (int k = 0; k < textLines.Count; k++) lines.Add(textLines[k]);
                jm["lines"] = lines;
                modals.Add(jm);
            }

            o["modalCount"] = modals.Count;
            o["modals"] = modals;
            return o;
        }

        internal static JObject PopupAck(JObject req)
        {
            RequireMain("mission/popups/ack");
            RejectUnknown(req, "popups/ack", new string[] { "action", "allow_choice", "validate_only" });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            string rawAction = OptStr(req, "action", null);
            string action = string.IsNullOrEmpty(rawAction) ? "auto" : rawAction.ToLowerInvariant();
            if (action != "auto" && action != "primary" && action != "secondary"
                && action != "play_briefing" && action != "clear_flags")
                throw new ApiException(400, "bad_value",
                    "action must be one of auto, primary, secondary, play_briefing, clear_flags", false);
            bool allowChoice = OptBool(req, "allow_choice", false);

            JObject o = new JObject();
            o["requestedAction"] = action;

            // 1. Mission briefing screen Play button
            if (action == "play_briefing" || action == "auto")
            {
                if (Singleton<MenuSystemViewModel>.InstanceExists(false))
                {
                    MissionBriefView bv = Singleton<MenuSystemViewModel>.Instance.CurrentWindow as MissionBriefView;
                    MissionBriefViewModel bvm = bv != null ? (bv.DataContext as MissionBriefViewModel) : null;
                    if (bvm != null && bvm.PlayCommand != null && bvm.PlayCommand.CanExecute(null))
                    {
                        o["target"] = "mission_briefing";
                        if (validateOnly)
                        {
                            o["validated"] = true;
                            o["executed"] = false;
                            return o;
                        }
                        bvm.PlayCommand.Execute(null);
                        o["executed"] = true;
                        o["acknowledged"] = true;
                        o["reason"] = "briefing_play";
                        return o;
                    }
                }
                if (action == "play_briefing")
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "no playable mission briefing screen is currently open";
                    return o;
                }
            }

            // 2. Open Modal window
            List<Modal> modals = CollectOpenModals();
            Modal top = modals.Count > 0 ? modals[modals.Count - 1] : null;
            if (top != null && action != "clear_flags")
            {
                RichMissionMessageModal rich = top as RichMissionMessageModal;
                bool hasChoice = rich != null && rich.HasSecondaryAction;
                if (hasChoice && action == "auto" && !allowChoice)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "modal offers a secondary choice; pass action='primary' or action='secondary'";
                    o["primaryMessage"] = Tok(CleanText(top.ActionMessage != null ? top.ActionMessage.ToString() : null));
                    o["secondaryMessage"] = Tok(CleanText(rich.SecondaryActionMessage != null ? rich.SecondaryActionMessage.ToString() : null));
                    return o;
                }

                if (action == "secondary")
                {
                    if (rich == null || !rich.HasSecondaryAction || rich.SecondaryActionCommand == null
                        || !rich.SecondaryActionCommand.CanExecute(null))
                    {
                        o["ok"] = false;
                        o["refused"] = true;
                        o["executed"] = false;
                        o["error"] = "top modal has no executable secondary action";
                        return o;
                    }
                    o["target"] = top.GetType().Name;
                    if (validateOnly)
                    {
                        o["validated"] = true;
                        o["executed"] = false;
                        return o;
                    }
                    rich.SecondaryActionCommand.Execute(null);
                    o["executed"] = true;
                    o["acknowledged"] = true;
                    o["reason"] = "modal_secondary";
                    return o;
                }

                if (top.ActionCommand != null && top.ActionCommand.CanExecute(null))
                {
                    o["target"] = top.GetType().Name;
                    if (validateOnly)
                    {
                        o["validated"] = true;
                        o["executed"] = false;
                        return o;
                    }
                    top.ActionCommand.Execute(null);
                    o["executed"] = true;
                    o["acknowledged"] = true;
                    o["reason"] = "modal_primary";
                    return o;
                }
            }

            // 3. Fallback: clear message pause flags if requested
            if (action == "clear_flags")
            {
                if (!Singleton<InputHandler>.InstanceExists(false))
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "InputHandler is not available";
                    return o;
                }
                InputHandler ih = Singleton<InputHandler>.Instance;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    o["messagePaused"] = ih.IsInMessagePauseMode;
                    return o;
                }
                ih.IsInMessagePauseMode = false;
                if (ih.IsInPauseMode != null) ih.IsInPauseMode.Value = false;
                o["executed"] = true;
                o["acknowledged"] = true;
                o["reason"] = "message_flags_cleared";
                return o;
            }

            o["ok"] = false;
            o["refused"] = true;
            o["executed"] = false;
            o["error"] = "no active modal or briefing button to acknowledge";
            return o;
        }

        internal static JObject MissionSave(JObject req)
        {
            RequireMain("mission/save");
            RejectUnknown(req, "mission/save", new string[] { "name", "validate_only" });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            string name = ReqStrRequired(req, "mission/save", "name").Trim();
            if (name.Length == 0 || name.Length > 120 || name.IndexOfAny(BadSaveChars) >= 0 || name.Contains(".."))
                throw new ApiException(400, "bad_value",
                    "name must be 1..120 characters and contain no path separators or '..'", false);
            if (!name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
                name = name + ".sav";

            JObject o = new JObject();
            o["name"] = name;
            o["loadPath"] = name;
            o["savingAllowed"] = SaveLoadManager.IsSavingAllowed;

            if (!SaveLoadManager.IsSavingAllowed)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "SaveLoadManager.IsSavingAllowed is false right now";
                return o;
            }
            if (IsSaveLoadInProgress())
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "SaveLoadManager._saveLoadInProgress is true; wait for the current save/load to finish";
                return o;
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            string savedPath = SaveLoadManager.SaveGame(name, SaveLoadManager.SaveType.InGame, false, null);
            if (string.IsNullOrEmpty(savedPath))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["saved"] = false;
                o["filePath"] = NullTok();
                o["error"] = "SaveLoadManager.SaveGame returned empty path (save skipped or already in progress)";
                return o;
            }
            o["executed"] = true;
            o["saved"] = true;
            o["filePath"] = Tok(savedPath);
            return o;
        }

        internal static JObject MissionLoad(JObject req)
        {
            RequireMain("mission/load");
            RejectUnknown(req, "mission/load", new string[] { "path", "reload", "exit_to_menu", "force", "validate_only" });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            bool reload = OptBool(req, "reload", false);
            bool exitToMenu = OptBool(req, "exit_to_menu", false);
            bool force = OptBool(req, "force", false);
            string pathArg = OptStr(req, "path", null);

            int modes = (reload ? 1 : 0) + (exitToMenu ? 1 : 0) + (!string.IsNullOrEmpty(pathArg) ? 1 : 0);
            if (modes != 1)
                throw new ApiException(400, "bad_value",
                    "specify exactly one of path, reload=true, or exit_to_menu=true", false);

            RequireNoSceneTransitionInProgress("mission/load");

            JObject o = new JObject();
            bool hasManager = Singleton<MissionManager>.InstanceExists(false);
            string scene = SceneManager.GetActiveScene().name;
            o["sceneBefore"] = Tok(scene);

            if (exitToMenu)
            {
                o["action"] = "exit_to_menu";
                if (!hasManager || scene != "mission")
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "not currently in a mission";
                    return o;
                }
                if (!Singleton<MenuSystemViewModel>.InstanceExists(false))
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "MenuSystemViewModel is not active; cannot invoke debrief exit path";
                    return o;
                }
                MissionManager mm = Singleton<MissionManager>.Instance;
                MissionDebriefViewModel existingDebrief = GetActiveDebriefViewModel();
                if (mm.MissionEnded && existingDebrief == null)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "mission already ended and MissionDebriefView is not the active window (ExitToMainMenu would be suppressed)";
                    return o;
                }
                if (existingDebrief != null && ReadBoolField(existingDebrief, "_exitInProgress", false))
                {
                    throw new ApiException(409, "scene_transition_in_progress",
                        "mission/load exit_to_menu refused: debrief exit is already in progress", true);
                }

                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }

                // MissionManager.ExitToMainMenu() only opens MissionDebriefView; actual scene
                // unload and return to menu/campaign runs inside MissionDebriefViewModel.ButtonExit_Click().
                MissionDebriefViewModel debriefVm = existingDebrief;
                if (debriefVm == null)
                {
                    mm.ExitToMainMenu();
                    debriefVm = GetActiveDebriefViewModel();
                }
                if (debriefVm == null)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["partialWrite"] = true;
                    o["error"] = "ExitToMainMenu did not produce an active MissionDebriefViewModel to unload the mission";
                    return o;
                }
                SetField(debriefVm, "_restartMission", false);
                BeginSceneTransition("mission/exit_to_menu");
                try
                {
                    InvokeRequired(debriefVm, "ButtonExit_Click", new object[0]);
                }
                catch (Exception)
                {
                    ClearSceneTransition();
                    throw;
                }
                o["executed"] = true;
                o["submitted"] = true;
                return o;
            }

            if (reload)
            {
                o["action"] = "reload";
                if (!hasManager || scene != "mission")
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "cannot reload: no active mission loaded";
                    return o;
                }
                if (string.IsNullOrEmpty(Globals.currentMissionFilePath))
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "cannot reload: Globals.currentMissionFilePath is empty";
                    return o;
                }
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                BeginSceneTransition("mission/reload");
                try
                {
                    Singleton<MissionManager>.Instance.UnloadMissionAndReload();
                }
                catch (Exception)
                {
                    ClearSceneTransition();
                    throw;
                }
                o["executed"] = true;
                o["submitted"] = true;
                return o;
            }

            // Load a scenario INI or save file
            string fullPath = ResolveAllowedMissionPath(pathArg);
            o["action"] = "load";
            o["resolvedPath"] = fullPath;

            if (scene == "mission" && !force)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "a mission is currently running; call with exit_to_menu=true first or pass force=true";
                return o;
            }
            if (scene == "mission" && !hasManager)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "MissionManager is unavailable while in mission scene; cannot safely unload current mission";
                return o;
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            BeginSceneTransition("mission/load");
            try
            {
                Globals.OpenMission(fullPath);
                if (scene == "mission")
                {
                    // Native mid-mission load path (InputHandler.OnUpdate): UnloadMissionAndReload()
                    // attaches MissionManager.DoUnload(false) as preloadActions before calling DoLoad.
                    Singleton<MissionManager>.Instance.UnloadMissionAndReload();
                }
                else
                {
                    MissionManager.DoLoad(null);
                }
            }
            catch (Exception)
            {
                ClearSceneTransition();
                throw;
            }
            o["executed"] = true;
            o["submitted"] = true;
            return o;
        }

        private static MissionDebriefViewModel GetActiveDebriefViewModel()
        {
            if (!Singleton<MenuSystemViewModel>.InstanceExists(false)) return null;
            MissionDebriefView dv = Singleton<MenuSystemViewModel>.Instance.CurrentWindow as MissionDebriefView;
            return dv != null ? (dv.DataContext as MissionDebriefViewModel) : null;
        }

        private static List<Modal> CollectOpenModals()
        {
            List<Modal> result = new List<Modal>();
            if (!Singleton<WindowHostManager>.InstanceExists(false)) return result;
            WindowHost host = Singleton<WindowHostManager>.Instance.CurrentHost;
            if (host == null || host.Windows == null) return result;
            for (int i = 0; i < host.Windows.Count; i++)
            {
                Modal m = host.Windows[i] as Modal;
                if (m != null) result.Add(m);
            }
            return result;
        }

        private static void CollectVisualText(DependencyObject node, List<string> output, int depth, int maxLines)
        {
            if (node == null || depth > 20 || output.Count >= maxLines) return;
            TextBlock tb = node as TextBlock;
            if (tb != null)
            {
                string t = CleanText(tb.Text);
                if (!string.IsNullOrEmpty(t) && (output.Count == 0 || output[output.Count - 1] != t))
                    output.Add(t);
            }
            int children = 0;
            try { children = VisualTreeHelper.GetChildrenCount(node); }
            catch (Exception) { return; }
            for (int i = 0; i < children && output.Count < maxLines; i++)
            {
                DependencyObject ch = null;
                try { ch = VisualTreeHelper.GetChild(node, i); }
                catch (Exception) { ch = null; }
                CollectVisualText(ch, output, depth + 1, maxLines);
            }
        }

        private static string ReadAlertText(Alert alert)
        {
            try
            {
                MethodInfo mi = alert.GetType().GetMethod("GetAlertText", AnyInst, null, new Type[0], null);
                if (mi != null)
                {
                    object v = mi.Invoke(alert, null);
                    if (v != null) return v.ToString();
                }
            }
            catch (Exception) { }
            return ReadStringField(alert, "_alertText");
        }

        private static string ResolveAllowedMissionPath(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                throw new ApiException(400, "missing_field", "path is required", false);

            string streaming = System.IO.Path.GetFullPath(Application.streamingAssetsPath);
            string saves = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.persistentDataPath, "Saves"));

            string candidate;
            if (System.IO.Path.IsPathRooted(raw))
            {
                candidate = System.IO.Path.GetFullPath(raw);
            }
            else
            {
                string inStreaming = System.IO.Path.GetFullPath(System.IO.Path.Combine(streaming, raw));
                string inSaves = System.IO.Path.GetFullPath(System.IO.Path.Combine(saves, raw));
                candidate = File.Exists(inStreaming) ? inStreaming : (File.Exists(inSaves) ? inSaves : inStreaming);
            }

            string ext = System.IO.Path.GetExtension(candidate);
            if (!string.Equals(ext, ".ini", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".sav", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "bad_value", "path must end with .ini or .sav", false);

            bool allowed = IsUnderDirectory(candidate, streaming) || IsUnderDirectory(candidate, saves);
            if (!allowed)
                throw new ApiException(403, "path_not_allowed",
                    "mission path must reside under StreamingAssets or the Sea Power saves directory", false);

            if (!File.Exists(candidate))
                throw new ApiException(404, "mission_not_found", "mission file not found: " + candidate, false);

            return candidate;
        }

        private static bool IsUnderDirectory(string filePath, string dirPath)
        {
            string normDir = dirPath.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? dirPath
                : dirPath + System.IO.Path.DirectorySeparatorChar;
            return filePath.StartsWith(normDir, StringComparison.OrdinalIgnoreCase);
        }

        private static void SetField(object obj, string name, object value)
        {
            if (obj == null) return;
            Type t = obj.GetType();
            while (t != null)
            {
                FieldInfo f = t.GetField(name, AnyInst | BindingFlags.DeclaredOnly);
                if (f != null) { f.SetValue(obj, value); return; }
                t = t.BaseType;
            }
        }

        // =====================================================================
        // 1. Environment / Weather / Thermal Layer (Read-Only, Zero Side Effects)
        // =====================================================================

        internal static JObject EnvironmentState(JObject query)
        {
            RequireMain("environment");
            if (!Singleton<SeaPower.Environment>.InstanceExists(false))
                throw new ApiException(409, "environment_unavailable", "SeaPower.Environment is not active", true);

            SeaPower.Environment env = Singleton<SeaPower.Environment>.Instance;
            JObject o = new JObject();
            o["dateTime"] = env.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            o["startTime"] = env.StartTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            o["startTimeLocal"] = env.StartTimeLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            o["season"] = env.Season.ToString();
            o["dayTimeSetting"] = env.DayTimeSetting.ToString();
            o["seaState"] = env.SeaState;
            o["cloudsCoverage"] = Tok(env.CloudsCoverage);
            o["isRaining"] = env.IsRaining;
            o["isSnowing"] = env.IsSnowing;
            o["isLightning"] = env.IsLightning;
            o["isFog"] = env.IsFog;
            o["currentOceanNoise"] = FiniteOrNull(env.CurrentOceanNoise);
            o["currentLayerDepth"] = FiniteOrNull(env.CurrentLayerDepth);
            o["currentLayerDepthText"] = Tok(CleanText(env.CurrentLayerDepthText));

            // SeaPower.Environment.getXLayerAttenuation() calls UnityEngine.Random.InitState().
            // Preserve and restore the global Unity RNG state so this read-only route has zero side effects.
            float xLayerAtten;
            UnityEngine.Random.State savedRng = UnityEngine.Random.state;
            try
            {
                xLayerAtten = env.getXLayerAttenuation();
            }
            finally
            {
                UnityEngine.Random.state = savedRng;
            }
            o["crossLayerAttenuation"] = FiniteOrNull(xLayerAtten);

            if (query != null && query["lat"] != null && query["lon"] != null)
            {
                double lat = ReqQueryDouble(query, "lat", -90.0, 90.0);
                double lon = ReqQueryDouble(query, "lon", -180.0, 180.0);
                GeoPosition gp = new GeoPosition(lat, lon, 0.0);
                JObject sample = new JObject();
                sample["lat"] = lat;
                sample["lon"] = lon;
                sample["oceanNoise"] = FiniteOrNull(env.getOceanNoise(gp));
                sample["layerHeight"] = FiniteOrNull(ReadLayerHeightSideEffectFree(env, gp));
                sample["surfaceDuct"] = FiniteOrNull(env.getSurfaceDuct(gp));
                sample["floeIce"] = FiniteOrNull(env.getFloeIce(gp));
                o["sample"] = sample;
            }

            return o;
        }

        private static float ReadLayerHeightSideEffectFree(SeaPower.Environment env, GeoPosition gp)
        {
            // Environment.getLayerHeight(gp) calls Random.InitState() and inserts into _layerDepths
            // on cache miss. Read directly from _layerDepths if cached; otherwise restore RNG state
            // and remove the newly cached tile entry in finally.
            Dictionary<Vector2Int, float> layerDict = ReadField(env, "_layerDepths") as Dictionary<Vector2Int, float>;
            Vector2Int tile = SeaPower.Utils.longLatToTile(gp);
            float cached;
            if (layerDict != null && layerDict.TryGetValue(tile, out cached))
                return cached;

            bool hadKey = layerDict != null && layerDict.ContainsKey(tile);
            UnityEngine.Random.State savedRng = UnityEngine.Random.state;
            try
            {
                return env.getLayerHeight(gp);
            }
            finally
            {
                UnityEngine.Random.state = savedRng;
                if (layerDict != null && !hadKey)
                    layerDict.Remove(tile);
            }
        }

        // =====================================================================
        // 2. Submarine Masts, Wire Cut & Cavitation
        // =====================================================================

        internal static JObject SubmarineMasts(ObjectBase u, JObject req)
        {
            RequireMain("masts");
            Submarine sub = u as Submarine;
            if (sub == null)
                throw new ApiException(409, "wrong_unit_type", "masts is only valid for submarines", false);

            bool validateOnly = OptBool(req, "validate_only", false);
            bool retractAll = OptBool(req, "retract_all", false);
            bool? periscope = OptNullableBool(req, "periscope");
            bool? radar = OptNullableBool(req, "radar");
            bool? esm = OptNullableBool(req, "esm");
            bool? snorkel = OptNullableBool(req, "snorkel");

            if (!retractAll && !periscope.HasValue && !radar.HasValue && !esm.HasValue && !snorkel.HasValue)
                throw new ApiException(400, "missing_field",
                    "masts requires at least one of: retract_all, periscope, radar, esm, snorkel", false);

            JObject before = ReadMastSnapshot(sub);
            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "masts";
            o["before"] = before;

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            if (retractAll)
            {
                if (!TryInvoke(sub, "retractMasts", new object[0]))
                {
                    sub.setPeriscopeMastOutState(false);
                    sub.setRadarMastOutState(false);
                    sub.setESMMastOutState(false);
                    sub.setSnorkelMastOutState(false);
                }
            }
            else
            {
                if (periscope.HasValue) sub.setPeriscopeMastOutState(periscope.Value);
                if (radar.HasValue) sub.setRadarMastOutState(radar.Value);
                if (esm.HasValue) sub.setESMMastOutState(esm.Value);
                if (snorkel.HasValue) sub.setSnorkelMastOutState(snorkel.Value);
            }

            o["executed"] = true;
            o["after"] = ReadMastSnapshot(sub);
            return o;
        }

        private static JObject ReadMastSnapshot(Submarine sub)
        {
            JObject s = new JObject();
            s["periscope"] = sub.isPeriscopeMastOut();
            s["radar"] = sub.isRadarMastOut();
            s["esm"] = sub.isESMMastOut();
            s["snorkel"] = sub.isSnorkelMastOut();
            s["raisedCount"] = sub.getRaisedMastsCount();
            s["isBelowPeriscopeDepth"] = sub.isBelowPeriscopeDepth();
            return s;
        }

        internal static JObject SubmarineCutWires(ObjectBase u, JObject req)
        {
            RequireMain("cut_wires");
            Submarine sub = u as Submarine;
            if (sub == null)
                throw new ApiException(409, "wrong_unit_type", "cut_wires is only valid for submarines", false);

            bool validateOnly = OptBool(req, "validate_only", false);
            int wiresBefore = SafeWiresInUse(sub);
            double? limitBefore = SafeWireSpeedLimitKnots(sub);

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "cut_wires";
            o["wiresBefore"] = wiresBefore;
            o["wireSpeedLimitKnotsBefore"] = limitBefore.HasValue ? (JToken)new JValue(Math.Round(limitBefore.Value, 1)) : NullTok();
            o["hasFreeWireBefore"] = SafeHasFreeWire(sub);

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            sub.CutAllTorpedoWires();

            int wiresAfter = SafeWiresInUse(sub);
            double? limitAfter = SafeWireSpeedLimitKnots(sub);
            o["executed"] = true;
            o["wiresAfter"] = wiresAfter;
            o["wiresCut"] = wiresBefore > wiresAfter ? (wiresBefore - wiresAfter) : 0;
            o["wireSpeedLimitKnotsAfter"] = limitAfter.HasValue ? (JToken)new JValue(Math.Round(limitAfter.Value, 1)) : NullTok();
            o["hasFreeWireAfter"] = SafeHasFreeWire(sub);
            o["orderText"] = Tok(SafeOrderText(u));
            return o;
        }

        internal static JObject SubmarineCavitation(ObjectBase u, JObject req)
        {
            RequireMain("cavitation");
            Submarine sub = u as Submarine;
            if (sub == null)
                throw new ApiException(409, "wrong_unit_type", "cavitation is only valid for submarines", false);

            bool? forbid = OptNullableBool(req, "forbid");
            if (!forbid.HasValue)
                throw new ApiException(400, "missing_field",
                    "cavitation requires boolean 'forbid' (true to avoid cavitation, false to allow full Flank speed)", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            // Validate member availability BEFORE validate_only so dry-run matches live execution.
            if (sub.CavitationForbidden == null)
                throw new ApiException(500, "member_not_found", "Submarine.CavitationForbidden property is null", false);

            bool before = sub.CavitationForbidden.Value;

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "cavitation";
            o["cavitationForbiddenBefore"] = before;
            o["requestedForbid"] = forbid.Value;
            o["cavitationOnsetKts"] = FiniteOrNull(Math.Round((double)sub.CavitationOnsetKts(), 2));
            o["isCavitating"] = ReadBoolField(sub, "_isCavitating", false);

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            sub.CavitationForbidden.Value = forbid.Value;

            o["executed"] = true;
            o["cavitationForbiddenAfter"] = sub.CavitationForbidden.Value;
            o["isCavitatingAfter"] = ReadBoolField(sub, "_isCavitating", false);
            o["speedKts"] = u.Velocity != null ? FiniteOrNull(Math.Round((double)u.Velocity.Value, 2)) : NullTok();
            o["maxForwardSubmergedKnots"] = FiniteOrNull(Math.Round((double)sub.MaxForwardSpeedSubmergedInKnots, 1));
            return o;
        }

        internal static int SafeWiresInUse(Submarine sub)
        {
            if (sub == null) return 0;
            try { return sub.WiresInUse(); } catch (Exception) { return 0; }
        }

        internal static bool SafeHasFreeWire(Submarine sub)
        {
            if (sub == null) return false;
            try { return sub.HasFreeWire(); } catch (Exception) { return false; }
        }

        internal static double? SafeWireSpeedLimitKnots(Submarine sub)
        {
            if (sub == null) return null;
            try
            {
                float spd;
                float clr;
                if (sub.TryGetWireLimits(out spd, out clr) && !float.IsNaN(spd) && !float.IsInfinity(spd))
                    return (double)spd;
            }
            catch (Exception) { }
            return null;
        }

        // =====================================================================
        // 3. Towed-Array Sonar & Helicopter Dipping Sonar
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

        internal static JObject TowedSonarCommand(ObjectBase u, JObject req)
        {
            RequireMain("towed");
            if (!u.HasTowedSonar())
                throw new ApiException(409, "wrong_unit_type", "this unit has no operable towed sonar", false);

            string action = OptStr(req, "action", null);
            if (action != null) action = action.ToLowerInvariant();
            if (action != null && action != "deploy" && action != "retract")
                throw new ApiException(400, "bad_value", "action must be 'deploy' or 'retract'", false);

            bool? active = OptNullableBool(req, "active");
            bool? belowLayer = OptNullableBool(req, "below_layer");
            bool formation = OptBool(req, "formation", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            if (action == null && !active.HasValue && !belowLayer.HasValue)
                throw new ApiException(400, "missing_field",
                    "towed requires at least one of: action ('deploy'|'retract'), active, below_layer", false);

            List<ObjectBase> recipients = CollectTowedFormationRecipients(u, formation);

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "towed";
            o["formation"] = formation;
            o["unitsMatched"] = recipients.Count;
            o["before"] = TowedSonarRead(u);

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            if (action == "deploy")
                u.DeployTowedSonars(false, active.HasValue ? active.Value : false, formation);
            else if (action == "retract")
                u.RetractTowedSonars(formation);

            // TowedSonarsSetActive / TowedSonarsSetSearchDepth only affect 'this' natively;
            // apply across the same formation followers when formation=true so deploy/retract
            // and active/below_layer have consistent scope.
            if (action != "retract")
            {
                for (int i = 0; i < recipients.Count; i++)
                {
                    ObjectBase r = recipients[i];
                    if (active.HasValue) r.TowedSonarsSetActive(active.Value);
                    if (belowLayer.HasValue) r.TowedSonarsSetSearchDepth(belowLayer.Value);
                }
            }

            o["executed"] = true;
            o["unitsUpdated"] = recipients.Count;
            o["after"] = TowedSonarRead(u);
            return o;
        }

        private static List<ObjectBase> CollectTowedFormationRecipients(ObjectBase u, bool formation)
        {
            List<ObjectBase> list = new List<ObjectBase>();
            list.Add(u);
            if (!formation || !u.FollowingFormation || u.Formation == null || u.Formation.Stations == null)
                return list;
            for (int i = 0; i < u.Formation.Stations.Count; i++)
            {
                Station st = u.Formation.Stations[i];
                if (st == null || st.UnitObject == null) continue;
                ObjectBase mate = st.UnitObject;
                if (mate == u || Api.SafeFlag(mate, "destroyed")) continue;
                if (!mate.FollowingFormation) continue;
                try
                {
                    if (!mate.HasTowedSonar()) continue;
                }
                catch (Exception) { continue; }
                list.Add(mate);
            }
            return list;
        }

        internal static JObject DipSonarCommand(ObjectBase u, JObject req)
        {
            RequireMain("dip_sonar");
            Helicopter helo = u as Helicopter;
            if (helo == null)
                throw new ApiException(409, "wrong_unit_type", "dip_sonar is only valid for helicopters", false);
            if (!u.HasTowedSonar())
                throw new ApiException(409, "wrong_unit_type", "this helicopter has no operable dipping sonar", false);

            double lat = ReqDoubleIn(req, "dip_sonar", "lat", -90.0, 90.0);
            double lon = ReqDoubleIn(req, "dip_sonar", "lon", -180.0, 180.0);
            bool clearExisting = OptBool(req, "clear_existing", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            // Validate flight & controllability BEFORE validate_only and BEFORE clearing waypoints.
            if (!ReadBoolField(helo, "_isInFlight", true))
            {
                JObject refused = new JObject();
                refused["id"] = u.UniqueID;
                refused["op"] = "dip_sonar";
                refused["ok"] = false;
                refused["refused"] = true;
                refused["executed"] = false;
                refused["error"] = "helicopter is not airborne (_isInFlight is false)";
                return refused;
            }
            if (!IsUnitControllable(u))
            {
                JObject refused = new JObject();
                refused["id"] = u.UniqueID;
                refused["op"] = "dip_sonar";
                refused["ok"] = false;
                refused["refused"] = true;
                refused["executed"] = false;
                refused["error"] = "helicopter is not currently controllable";
                return refused;
            }

            int wpBefore = u.GetNumberOfWaypoints();
            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "dip_sonar";
            o["lat"] = lat;
            o["lon"] = lon;
            o["clearExisting"] = clearExisting;
            o["waypointsBefore"] = wpBefore;

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            if (clearExisting)
                u.RemoveWaypoints();

            GoToWaypointTask task = u.SetDipSonarAtWaypointTask(new GeoPosition(lat, lon, 0.0), null);
            o["waypointsAfter"] = u.GetNumberOfWaypoints();
            if (task == null)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["submitted"] = false;
                if (clearExisting && wpBefore > 0) o["partialWrite"] = true;
                o["error"] = "game did not create a dipping sonar waypoint task";
                return o;
            }
            o["executed"] = true;
            o["submitted"] = true;
            return o;
        }

        // =====================================================================
        // 4. Active Offensive ECM / Jamming
        // =====================================================================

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

        private static bool IsAlreadyJammingTarget(ObjectBase u, ObjectBase targetObj)
        {
            if (u == null || targetObj == null) return false;
            IList ecmList = ReadEcmSystems(u);
            if (ecmList == null) return false;
            for (int i = 0; i < ecmList.Count; i++)
            {
                SensorSystemECM ecm = ecmList[i] as SensorSystemECM;
                if (ecm == null) continue;
                ObjectBase assoc = ReadField(ecm, "_associatedTarget") as ObjectBase;
                if (!ReferenceEquals(assoc, targetObj)) continue;
                bool active = (ecm.Jams != null && ecm.Jams.Value)
                    || (ecm.IsOn != null && ecm.IsOn.Value);
                if (active) return true;
            }
            return false;
        }

        internal static JObject EcmCommand(ObjectBase u, JObject req)
        {
            RequireMain("ecm");
            string action = ReqStrRequired(req, "ecm", "action").ToLowerInvariant();
            if (action != "jam" && action != "cease")
                throw new ApiException(400, "bad_value", "action must be 'jam' or 'cease'", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["op"] = "ecm";
            o["action"] = action;
            o["before"] = EcmRead(u);

            if (action == "cease")
            {
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                InvokeRequired(u, "CeaseOffensiveJamming", new object[0]);
                o["executed"] = true;
                o["after"] = EcmRead(u);
                return o;
            }

            // action == "jam"
            if (!u.isOffensiveEcmSystemAvailable())
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "no operable offensive ECM system available on this unit";
                return o;
            }

            ObjectBase targetObj = null;
            GeoPosition geoPos = default(GeoPosition);
            bool hasTarget = req != null && req["target"] != null && req["target"].Type != JTokenType.Null;
            bool hasCoords = req != null && req["lat"] != null && req["lon"] != null
                && req["lat"].Type != JTokenType.Null && req["lon"].Type != JTokenType.Null;

            if (!hasTarget && !hasCoords)
                throw new ApiException(400, "missing_field",
                    "ecm action='jam' requires either target (unit/contact id) or lat + lon", false);

            if (hasTarget)
            {
                int targetId = ReqInt(req, "ecm", "target");
                targetObj = Api.FindKnownUnit(targetId);
                geoPos = targetObj._geoPosition;
                o["targetId"] = targetId;
            }
            else
            {
                double lat = ReqDoubleIn(req, "ecm", "lat", -90.0, 90.0);
                double lon = ReqDoubleIn(req, "ecm", "lon", -180.0, 180.0);
                geoPos = new GeoPosition(lat, lon, 0.0);
                o["lat"] = lat;
                o["lon"] = lon;
            }

            // JamTask.OnExecute toggles jamming OFF if the unit is already jamming the exact same
            // targetObj. Return idempotently instead of silently stopping the jammer.
            if (targetObj != null && IsAlreadyJammingTarget(u, targetObj))
            {
                o["alreadyJamming"] = true;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                o["executed"] = false;
                o["submitted"] = false;
                o["after"] = EcmRead(u);
                return o;
            }

            int freeBefore = u.NumberOfFreeJamChannels != null ? u.NumberOfFreeJamChannels.Value : 0;
            if (freeBefore <= 0)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "no free offensive jam channels remaining (call action='cease' first)";
                return o;
            }

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            JamTask jt = new JamTask(u, targetObj, geoPos, true, true);
            JObject after = EcmRead(u);
            o["after"] = after;
            bool jammingNow = (after["isOffensivelyJamming"] != null && (bool)after["isOffensivelyJamming"])
                || (after["freeJamChannels"] != null && (int)after["freeJamChannels"] < freeBefore)
                || (targetObj != null && IsAlreadyJammingTarget(u, targetObj));
            if (jt == null || !jammingNow)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["submitted"] = false;
                o["error"] = "JamTask did not engage any offensive ECM mount (target out of sector/range or mount busy)";
                return o;
            }
            o["executed"] = true;
            o["submitted"] = true;
            return o;
        }

        // =====================================================================
        // 5. Formations Read & Edit
        // =====================================================================

        internal static JObject FormationsRead()
        {
            RequireMain("formations");
            JObject o = new JObject();
            JArray forms = new JArray();

            Taskforce pf = Globals._playerTaskforce;
            if (pf != null && pf.Formations != null)
            {
                for (int i = 0; i < pf.Formations.Count; i++)
                {
                    UnitFormation f = pf.Formations[i];
                    if (f == null) continue;
                    forms.Add(DescribeFormation(f, i));
                }
            }
            o["count"] = forms.Count;
            o["formations"] = forms;
            return o;
        }

        internal static JObject FormationEdit(JObject req)
        {
            RequireMain("formations/edit");
            RejectUnknown(req, "formations/edit", new string[] {
                "action", "unit_id", "formation_index", "lat", "lon",
                "offset_east_nm", "offset_north_nm", "offset_x_m", "offset_z_m",
                "spacing", "set_height", "validate_only"
            });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            string action = ReqStrRequired(req, "formations/edit", "action").ToLowerInvariant();
            if (action != "move_station" && action != "swap_leader"
                && action != "break" && action != "rejoin" && action != "set_spacing")
                throw new ApiException(400, "bad_value",
                    "action must be one of move_station, swap_leader, break, rejoin, set_spacing", false);

            JObject o = new JObject();
            o["action"] = action;

            if (action == "set_spacing")
            {
                double spacing = ReqDoubleIn(req, "formations/edit", "spacing", 0.05, 100.0);
                UnitFormation targetForm = ResolveFormation(req);
                o["formationName"] = Tok(targetForm.Name);
                o["spacingBefore"] = FiniteOrNull(targetForm.Spacing);
                o["spacingRequested"] = spacing;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                InvokeRequired(targetForm, "set_Spacing", new object[] { (float)spacing });
                o["executed"] = true;
                o["spacingAfter"] = FiniteOrNull(targetForm.Spacing);
                return o;
            }

            int unitId = ReqInt(req, "formations/edit", "unit_id");
            ObjectBase u = FindOwnUnit(unitId);
            UnitFormation form = u.Formation;
            if (form == null)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "unit " + unitId + " is not assigned to a formation";
                return o;
            }
            Station st = form.GetStationForUnit(u);
            if (st == null)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "no station found for unit " + unitId + " in formation " + form.Name;
                return o;
            }

            o["unitId"] = unitId;
            o["formationName"] = Tok(form.Name);
            o["before"] = DescribeStation(st, form.GetStationIndex(u), form.LeaderStation);

            if (action == "swap_leader")
            {
                if (ReferenceEquals(st, form.LeaderStation))
                {
                    o["alreadyLeader"] = true;
                    if (validateOnly) o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                form.SwapLeader(u);
                o["executed"] = true;
                o["after"] = DescribeFormation(form, -1);
                return o;
            }

            if (action == "break")
            {
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                if (st.LeaveFormation != null && st.LeaveFormation.CanExecute(null))
                    st.LeaveFormation.Execute(null);
                else if (u.ActsIndependentlyInFormation != null)
                    u.ActsIndependentlyInFormation.Value = true;
                o["executed"] = true;
                o["after"] = DescribeStation(st, form.GetStationIndex(u), form.LeaderStation);
                return o;
            }

            if (action == "rejoin")
            {
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                if (st.ReturnToStation != null && st.ReturnToStation.CanExecute(null))
                    st.ReturnToStation.Execute(null);
                else if (u.ActsIndependentlyInFormation != null)
                    u.ActsIndependentlyInFormation.Value = false;
                o["executed"] = true;
                o["after"] = DescribeStation(st, form.GetStationIndex(u), form.LeaderStation);
                return o;
            }

            // action == "move_station"
            bool setHeight = OptBool(req, "set_height", false);
            bool hasGeo = req["lat"] != null && req["lon"] != null
                && req["lat"].Type != JTokenType.Null && req["lon"].Type != JTokenType.Null;
            bool hasNmOffset = (req["offset_east_nm"] != null && req["offset_east_nm"].Type != JTokenType.Null)
                || (req["offset_north_nm"] != null && req["offset_north_nm"].Type != JTokenType.Null);
            bool hasMeterOffset = (req["offset_x_m"] != null && req["offset_x_m"].Type != JTokenType.Null)
                || (req["offset_z_m"] != null && req["offset_z_m"].Type != JTokenType.Null);

            int modeCount = (hasGeo ? 1 : 0) + (hasNmOffset ? 1 : 0) + (hasMeterOffset ? 1 : 0);
            if (modeCount != 1)
                throw new ApiException(400, "bad_value",
                    "move_station requires exactly one of: (lat & lon), (offset_east_nm / offset_north_nm relative to leader), or (offset_x_m / offset_z_m relative to current station)",
                    false);

            if (hasGeo)
            {
                double lat = ReqDoubleIn(req, "formations/edit", "lat", -90.0, 90.0);
                double lon = ReqDoubleIn(req, "formations/edit", "lon", -180.0, 180.0);
                o["targetLat"] = lat;
                o["targetLon"] = lon;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                form.ChangeStationPosition(u, new GeoPosition(lat, lon, 0.0), setHeight);
            }
            else if (hasNmOffset)
            {
                double eastNm = OptDoubleIn(req, "formations/edit", "offset_east_nm", 0.0, -50.0, 50.0);
                double northNm = OptDoubleIn(req, "formations/edit", "offset_north_nm", 0.0, -50.0, 50.0);
                ObjectBase leader = form.LeaderStation != null ? form.LeaderStation.UnitObject : u;
                GeoPosition leaderGeo = leader != null ? leader._geoPosition : u._geoPosition;
                double cosLat = Math.Cos(leaderGeo._latitude * Math.PI / 180.0);
                if (Math.Abs(cosLat) < 0.05) cosLat = 0.05;
                double tLat = leaderGeo._latitude + (northNm / 60.0);
                double tLon = leaderGeo._longitude + (eastNm / (60.0 * cosLat));
                o["leaderLat"] = leaderGeo._latitude;
                o["leaderLon"] = leaderGeo._longitude;
                o["targetLat"] = tLat;
                o["targetLon"] = tLon;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                form.ChangeStationPosition(u, new GeoPosition(tLat, tLon, 0.0), setHeight);
            }
            else
            {
                double ox = OptDoubleIn(req, "formations/edit", "offset_x_m", 0.0, -50000.0, 50000.0);
                double oz = OptDoubleIn(req, "formations/edit", "offset_z_m", 0.0, -50000.0, 50000.0);
                o["offsetXM"] = ox;
                o["offsetZM"] = oz;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                form.OffsetStationPosition(st, new Vector3((float)ox, 0f, (float)oz), setHeight, true);
            }

            o["executed"] = true;
            o["after"] = DescribeStation(st, form.GetStationIndex(u), form.LeaderStation);
            return o;
        }

        private static JObject DescribeFormation(UnitFormation f, int index)
        {
            JObject jf = new JObject();
            if (index >= 0) jf["index"] = index;
            jf["name"] = Tok(f.Name);
            jf["spacing"] = FiniteOrNull(f.Spacing);
            jf["rotateStationsAroundLeader"] = f.RotateStationsAroundLeader;
            if (f.LeaderStation != null && f.LeaderStation.UnitObject != null)
            {
                jf["leaderId"] = f.LeaderStation.UnitObject.UniqueID;
                jf["leaderName"] = Tok(f.LeaderStation.UnitObject.Name != null ? f.LeaderStation.UnitObject.Name.Value : null);
            }
            JArray stations = new JArray();
            if (f.Stations != null)
            {
                for (int i = 0; i < f.Stations.Count; i++)
                {
                    Station st = f.Stations[i];
                    if (st == null) continue;
                    stations.Add(DescribeStation(st, i, f.LeaderStation));
                }
            }
            jf["stations"] = stations;
            return jf;
        }

        private static JObject DescribeStation(Station st, int index, Station leaderStation)
        {
            JObject js = new JObject();
            js["index"] = index;
            js["isLeader"] = ReferenceEquals(st, leaderStation);
            js["role"] = st.Role.ToString();
            js["disabled"] = st.Disabled;
            js["actsIndependently"] = st.UnitActsIndependently != null && st.UnitActsIndependently.Value;
            Vector3 sp = st.StationPosition;
            js["stationX"] = FiniteOrNull(sp.x);
            js["stationY"] = FiniteOrNull(sp.y);
            js["stationZ"] = FiniteOrNull(sp.z);
            GeoPosition gp = st.GeoPosition;
            if (!gp.IsInvalid())
            {
                js["lat"] = FiniteOrNull(gp._latitude);
                js["lon"] = FiniteOrNull(gp._longitude);
            }
            if (st.UnitObject != null)
            {
                js["unitId"] = st.UnitObject.UniqueID;
                js["unitName"] = Tok(st.UnitObject.Name != null ? st.UnitObject.Name.Value : null);
                js["unitClass"] = Tok(st.UnitObject.ClassName);
            }
            return js;
        }

        private static UnitFormation ResolveFormation(JObject req)
        {
            if (req != null && req["unit_id"] != null && req["unit_id"].Type != JTokenType.Null)
            {
                int uid = ReqInt(req, "formations/edit", "unit_id");
                ObjectBase u = FindOwnUnit(uid);
                if (u.Formation == null)
                    throw new ApiException(409, "no_formation", "unit " + uid + " is not in a formation", false);
                return u.Formation;
            }
            if (req != null && req["formation_index"] != null && req["formation_index"].Type != JTokenType.Null)
            {
                int idx = ReqInt(req, "formations/edit", "formation_index");
                Taskforce pf = Globals._playerTaskforce;
                if (pf == null || pf.Formations == null || idx < 0 || idx >= pf.Formations.Count || pf.Formations[idx] == null)
                    throw new ApiException(404, "formation_not_found", "formation_index out of range: " + idx, false);
                return pf.Formations[idx];
            }
            throw new ApiException(400, "missing_field", "provide unit_id or formation_index", false);
        }

        // =====================================================================
        // 6. 3D World Camera Control
        // =====================================================================

        internal static JObject CameraRead()
        {
            RequireMain("camera");
            JObject o = new JObject();
            bool hasCam = Singleton<CameraManager>.InstanceExists(false);
            bool hasRp = Singleton<RenderPosition>.InstanceExists(false);
            o["available"] = hasCam;

            if (hasCam)
            {
                CameraManager cm = Singleton<CameraManager>.Instance;
                o["mode"] = cm.CurrentMode.ToString();
                o["opticalViewMode"] = cm.CurrentOpticalViewMode.ToString();
                o["distanceToPivot"] = FiniteOrNull(cm.getDistanceToPivot());
                o["cameraHeight"] = FiniteOrNull(cm.getCameraHeight());
                o["cameraHeading"] = FiniteOrNull(cm.getCameraHeading());
                o["isUnderWater"] = cm.isUnderWater();
                o["fov"] = FiniteOrNull(cm.CameraFOV);
                o["overrideFov"] = cm.OverrideFOV;
                o["pipShown"] = cm.PipShown;
            }
            if (hasRp)
            {
                RenderPosition rp = Singleton<RenderPosition>.Instance;
                o["attached"] = rp.IsCameraAttachedToTarget;
                ObjectBase sel = rp.getSelectedObject();
                if (sel != null && IntelScope.PlayerKnows(sel))
                {
                    o["selectedUnitId"] = sel.UniqueID;
                    o["selectedUnitName"] = Tok(sel.Name != null ? sel.Name.Value : null);
                }
                else
                {
                    o["selectedUnitId"] = NullTok();
                    o["selectedUnitName"] = NullTok();
                }
            }
            return o;
        }

        internal static JObject CameraCommand(JObject req)
        {
            RequireMain("camera");
            RejectUnknown(req, "camera", new string[] {
                "unit_id", "mode", "distance", "optical", "cinematic",
                "smooth", "keep_rotation", "validate_only"
            });
            bool validateOnly = OptBool(req, "validate_only", false);
            if (CommsBridge.Hold && !validateOnly)
                throw new ApiException(409, "held", "operator HOLD is on", true);

            if (!Singleton<CameraManager>.InstanceExists(false))
                throw new ApiException(409, "camera_unavailable", "CameraManager is not active", true);

            bool hasUnit = req != null && req["unit_id"] != null && req["unit_id"].Type != JTokenType.Null;
            string modeStr = OptStr(req, "mode", null);
            bool hasDist = req != null && req["distance"] != null && req["distance"].Type != JTokenType.Null;
            string opticalStr = OptStr(req, "optical", null);
            bool? cinematic = OptNullableBool(req, "cinematic");
            bool smooth = OptBool(req, "smooth", false);
            bool keepRot = OptBool(req, "keep_rotation", false);

            if (!hasUnit && modeStr == null && !hasDist && opticalStr == null && !cinematic.HasValue)
                throw new ApiException(400, "missing_field",
                    "camera requires at least one of: unit_id, mode, distance, optical, cinematic", false);

            ObjectBase targetUnit = null;
            if (hasUnit)
            {
                int uid = ReqInt(req, "camera", "unit_id");
                targetUnit = Api.FindKnownUnit(uid);
            }

            CameraManager.Mode? parsedMode = null;
            if (modeStr != null)
            {
                string m = modeStr.ToLowerInvariant();
                if (m == "follow") parsedMode = CameraManager.Mode.Follow;
                else if (m == "flyby") parsedMode = CameraManager.Mode.Flyby;
                else if (m == "free") parsedMode = CameraManager.Mode.Free;
                else if (m == "follow_behind" || m == "followbehind") parsedMode = CameraManager.Mode.FollowBehind;
                else throw new ApiException(400, "bad_value",
                    "mode must be one of follow, flyby, free, follow_behind", false);
            }

            double distance = double.NaN;
            if (hasDist)
                distance = ReqDoubleIn(req, "camera", "distance", 1.0, 50000.0);

            CameraManager.OpticalViewMode? parsedOptical = null;
            ObjectBase optUnit = null;
            if (opticalStr != null)
            {
                string opm = opticalStr.ToLowerInvariant();
                if (opm == "none") parsedOptical = CameraManager.OpticalViewMode.None;
                else if (opm == "binoculars") parsedOptical = CameraManager.OpticalViewMode.Binoculars;
                else if (opm == "periscope") parsedOptical = CameraManager.OpticalViewMode.Periscope;
                else throw new ApiException(400, "bad_value",
                    "optical must be one of none, binoculars, periscope", false);

                // Resolve and validate optical target BEFORE validate_only and BEFORE mutating
                // any camera state so errors leave zero partial camera changes.
                if (parsedOptical.Value != CameraManager.OpticalViewMode.None)
                {
                    optUnit = targetUnit;
                    if (optUnit == null && Singleton<RenderPosition>.InstanceExists(false))
                        optUnit = Singleton<RenderPosition>.Instance.getSelectedObject();
                    if (optUnit == null)
                        throw new ApiException(409, "no_selected_unit",
                            "optical view requires a selected unit or unit_id", false);
                }
            }

            JObject o = new JObject();
            o["before"] = CameraRead();
            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            CameraManager cm = Singleton<CameraManager>.Instance;
            if (targetUnit != null && Singleton<RenderPosition>.InstanceExists(false))
            {
                Singleton<RenderPosition>.Instance.switchToObject(targetUnit, smooth, keepRot, false);
            }
            if (parsedMode.HasValue)
            {
                cm.setCurrentMode(parsedMode.Value, targetUnit != null, true);
            }
            if (!double.IsNaN(distance))
            {
                cm.setDistanceToPivot((float)distance);
            }
            if (parsedOptical.HasValue)
            {
                if (parsedOptical.Value == CameraManager.OpticalViewMode.None)
                    InvokeRequired(cm, "EndOpticalView", new object[0]);
                else
                    InvokeRequired(cm, "BeginOpticalView", new object[] { parsedOptical.Value, optUnit });
            }
            if (cinematic.HasValue)
            {
                cm.SetCinematicEnabled(cinematic.Value);
            }

            o["executed"] = true;
            o["after"] = CameraRead();
            return o;
        }

        // =====================================================================
        // 7. UI-Style Engage & Track-ID Visual Identification (VID)
        // =====================================================================

        internal static bool IsValidAmmoTypeName(string raw)
        {
            Ammunition.Type parsed;
            return TryParseAmmoType(raw, out parsed);
        }

        internal static string ValidAmmoTypeList()
        {
            string[] names = Enum.GetNames(typeof(Ammunition.Type));
            return "Auto, " + string.Join(", ", names);
        }

        private static bool TryParseAmmoType(string raw, out Ammunition.Type result)
        {
            result = Ammunition.Type.None;
            if (string.IsNullOrEmpty(raw)) return true;
            string trimmed = raw.Trim();
            if (trimmed.Length == 0
                || string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            {
                result = Ammunition.Type.None;
                return true;
            }
            string[] names = Enum.GetNames(typeof(Ammunition.Type));
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    result = (Ammunition.Type)Enum.Parse(typeof(Ammunition.Type), names[i], true);
                    return true;
                }
            }
            return false;
        }

        private static Vehicle FindVehicleInTable(PlottingTable pt, int trackId)
        {
            if (pt == null || trackId <= 0) return null;
            try
            {
                IEnumerable vs = pt.Vehicles;
                if (vs != null)
                {
                    foreach (object raw in vs)
                    {
                        Vehicle v = raw as Vehicle;
                        if (v != null && v.Id == trackId) return v;
                    }
                }
            }
            catch (Exception) { }
            try
            {
                IDictionary local = pt.LocalVehicles as IDictionary;
                if (local != null)
                {
                    foreach (DictionaryEntry de in local)
                    {
                        Vehicle v = de.Value as Vehicle;
                        if (v != null && v.Id == trackId) return v;
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        private static Vehicle FindPlayerTrackVehicle(int trackId, ObjectBase fallbackUnit)
        {
            Taskforce pf = Globals._playerTaskforce;
            PlottingTable ptf = pf != null ? pf.PlottingTable : null;
            if (ptf != null) return FindVehicleInTable(ptf, trackId);
            PlottingTable unitPt = fallbackUnit != null ? fallbackUnit.PlottingTable : null;
            return FindVehicleInTable(unitPt, trackId);
        }

        private static Vehicle FindPlayerVehicleForObject(ObjectBase target, ObjectBase fallbackUnit)
        {
            if (target == null) return null;
            try
            {
                Taskforce pf = Globals._playerTaskforce;
                PlottingTable ptf = pf != null ? pf.PlottingTable : null;
                if (ptf != null)
                {
                    Vehicle pv = ptf.VehicleForObject(target);
                    if (pv != null) return pv;
                }
            }
            catch (Exception) { }
            try
            {
                PlottingTable upt = fallbackUnit != null ? fallbackUnit.PlottingTable : null;
                if (upt != null)
                {
                    Vehicle uv = upt.VehicleForObject(target);
                    if (uv != null) return uv;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static ObjectBase VehicleTargetObject(Vehicle v)
        {
            if (v == null) return null;
            try { if (v.BaseObject != null) return v.BaseObject; } catch (Exception) { }
            try { if (v.Object != null) return v.Object; } catch (Exception) { }
            return null;
        }

        private static void ResolveOrderTarget(
            ObjectBase u,
            JObject req,
            string opName,
            out ObjectBase target,
            out Vehicle vehicle,
            out int trackId,
            out bool resolvedByTarget)
        {
            bool hasTrack = req != null && req["track_id"] != null && req["track_id"].Type != JTokenType.Null;
            bool hasTarget = req != null && req["target"] != null && req["target"].Type != JTokenType.Null;
            if (!hasTrack && !hasTarget)
                throw new ApiException(400, "missing_field",
                    "op '" + opName + "' requires either 'track_id' or 'target'", false);
            if (hasTrack && hasTarget)
                throw new ApiException(400, "bad_value",
                    "op '" + opName + "' accepts either 'track_id' or 'target', not both", false);

            if (hasTrack)
            {
                trackId = ReqInt(req, opName, "track_id");
                if (trackId <= 0)
                    throw new ApiException(400, "out_of_range",
                        opName + ": 'track_id' must be a positive integer", false);
                vehicle = FindPlayerTrackVehicle(trackId, u);
                if (vehicle == null)
                    throw new ApiException(404, "track_not_found",
                        "track not found on player plotting table: " + trackId, false);
                target = VehicleTargetObject(vehicle);
                if (target == null)
                    throw new ApiException(404, "track_not_found",
                        "track " + trackId + " has no live target object", false);
                resolvedByTarget = false;
                return;
            }

            int targetId = ReqInt(req, opName, "target");
            target = Api.FindKnownUnit(targetId);
            vehicle = FindPlayerVehicleForObject(target, u);
            trackId = vehicle != null ? vehicle.Id : -1;
            resolvedByTarget = true;
        }

        private static string ObservedRelationOf(Vehicle vehicle)
        {
            if (vehicle == null) return "Unknown";
            try { return Api.NormalizeRelation(vehicle.CurrentRelationship().ToString()); }
            catch (Exception) { return "Unknown"; }
        }

        private static bool IsNonOffensiveAmmoType(Ammunition.Type t)
        {
            return t == Ammunition.Type.Noisemaker
                || t == Ammunition.Type.Chaff
                || t == Ammunition.Type.Sonobuoy
                || t == Ammunition.Type.MOSS
                || t == Ammunition.Type.Paratrooper
                || t == Ammunition.Type.Fueltank
                || t == Ammunition.Type.None
                || t == Ammunition.Type.Unknown;
        }

        private static int SafeAmmoAmount(ObjectBase u, string ammoName)
        {
            if (u == null || string.IsNullOrEmpty(ammoName)) return 0;
            try { return u.getAmmunitionAmountByName(ammoName); }
            catch (Exception) { return 0; }
        }

        private static bool HasAnyOffensiveAmmo(ObjectBase u, Ammunition.Type filterType)
        {
            if (u == null) return false;
            try
            {
                UniRx.ReactiveDictionary<string, int> dict = u.AmmunitionAmountDictionary;
                if (dict == null) return false;
                foreach (KeyValuePair<string, int> kv in dict)
                {
                    if (kv.Value <= 0 || string.IsNullOrEmpty(kv.Key)) continue;
                    Ammunition am = u.getAmmunitionByName(kv.Key);
                    if (am == null || am._ap == null) continue;
                    Ammunition.Type at = am._ap._type;
                    if (IsNonOffensiveAmmoType(at)) continue;
                    if (filterType != Ammunition.Type.None && at != filterType) continue;
                    return true;
                }
            }
            catch (Exception) { return true; }
            return false;
        }

        private static bool IsUnitControllable(ObjectBase u)
        {
            if (u == null) return false;
            try
            {
                object accept = Api.Rx(u, "AcceptOrdersFromPlayer");
                if (accept is bool && !(bool)accept) return false;
            }
            catch (Exception) { }
            return true;
        }

        private static string PickAircraftEngageAmmo(ObjectBase u, ObjectBase target, Ammunition.Type filterType)
        {
            if (u == null || target == null) return null;

            if (filterType == Ammunition.Type.None)
            {
                try
                {
                    string defAmmo = u.GetDefaultAmmunitionForEngage(target, true);
                    if (!string.IsNullOrEmpty(defAmmo) && SafeAmmoAmount(u, defAmmo) > 0)
                    {
                        Ammunition defObj = u.getAmmunitionByName(defAmmo);
                        if (defObj != null && defObj._ap != null && !IsNonOffensiveAmmoType(defObj._ap._type))
                        {
                            bool sec;
                            if (u.DoesAmmoMatchTarget(defAmmo, target, out sec, true))
                                return defAmmo;
                        }
                    }
                }
                catch (Exception) { }
            }

            List<Ammunition> candidates = null;
            if (u._ai != null)
            {
                try { candidates = u._ai.AmmunitionForTarget(target, filterType); }
                catch (Exception) { candidates = null; }
            }

            string bestPrimary = null;
            float bestPrimaryRange = -1f;
            string bestSecondary = null;
            float bestSecondaryRange = -1f;

            if (candidates != null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    Ammunition am = candidates[i];
                    if (am == null || am._ap == null) continue;
                    Ammunition.Type at = am._ap._type;
                    if (IsNonOffensiveAmmoType(at)) continue;
                    if (filterType != Ammunition.Type.None && at != filterType) continue;
                    string name = am._ap._ammunitionFileName;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (SafeAmmoAmount(u, name) <= 0) continue;

                    bool isSec = false;
                    bool matches = false;
                    try { matches = u.DoesAmmoMatchTarget(name, target, out isSec, true); }
                    catch (Exception) { matches = true; isSec = false; }
                    if (!matches) continue;

                    float maxR = 0f;
                    try { maxR = u.GetMaxRangeForAmmo(am, target); }
                    catch (Exception) { maxR = 0f; }

                    if (!isSec)
                    {
                        if (bestPrimary == null || maxR > bestPrimaryRange)
                        {
                            bestPrimary = name;
                            bestPrimaryRange = maxR;
                        }
                    }
                    else
                    {
                        if (bestSecondary == null || maxR > bestSecondaryRange)
                        {
                            bestSecondary = name;
                            bestSecondaryRange = maxR;
                        }
                    }
                }
            }

            if (bestPrimary != null) return bestPrimary;
            if (bestSecondary != null) return bestSecondary;

            try
            {
                UniRx.ReactiveDictionary<string, int> dict = u.AmmunitionAmountDictionary;
                if (dict != null)
                {
                    foreach (KeyValuePair<string, int> kv in dict)
                    {
                        if (kv.Value <= 0 || string.IsNullOrEmpty(kv.Key)) continue;
                        Ammunition am = u.getAmmunitionByName(kv.Key);
                        if (am == null || am._ap == null) continue;
                        Ammunition.Type at = am._ap._type;
                        if (IsNonOffensiveAmmoType(at)) continue;
                        if (filterType != Ammunition.Type.None && at != filterType) continue;

                        bool isSec = false;
                        bool matches = false;
                        try { matches = u.DoesAmmoMatchTarget(kv.Key, target, out isSec, true); }
                        catch (Exception) { matches = false; }
                        if (!matches) continue;

                        float maxR = 0f;
                        try { maxR = u.GetMaxRangeForAmmo(am, target); }
                        catch (Exception) { maxR = 0f; }

                        if (!isSec)
                        {
                            if (bestPrimary == null || maxR > bestPrimaryRange)
                            {
                                bestPrimary = kv.Key;
                                bestPrimaryRange = maxR;
                            }
                        }
                        else if (bestSecondary == null || maxR > bestSecondaryRange)
                        {
                            bestSecondary = kv.Key;
                            bestSecondaryRange = maxR;
                        }
                    }
                }
            }
            catch (Exception) { }

            return bestPrimary != null ? bestPrimary : bestSecondary;
        }

        private static bool DetachWingmanIfNeeded(ObjectBase u, bool formation)
        {
            if (formation || u == null) return false;
            try
            {
                if (u.FollowingFormation && u.Formation != null && u.IsFormationWingman)
                {
                    u.Formation.MakeUnitActIndependently(u);
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        internal static JObject EngageCommand(ObjectBase u, JObject req)
        {
            RequireMain("engage");
            bool formation = OptBool(req, "formation", false);
            bool simple = OptBool(req, "simple", false);
            if (formation && simple)
                throw new ApiException(400, "bad_value",
                    "cannot set both formation=true and simple=true", false);
            bool append = OptBool(req, "append", false);
            string explicitAmmo = OptStr(req, "ammo", null);
            string ammoTypeRaw = OptStr(req, "ammo_type", null);
            Ammunition.Type ammoTypeEnum;
            if (!TryParseAmmoType(ammoTypeRaw, out ammoTypeEnum))
                throw new ApiException(400, "bad_value",
                    "unknown ammo_type '" + ammoTypeRaw + "'; expected one of " + ValidAmmoTypeList(), false);
            int salvo = OptInt(req, "salvo", 1);
            bool allowNeutral = OptBool(req, "allow_neutral", false);
            bool allowUnknown = OptBool(req, "allow_unknown", false);
            bool force = OptBool(req, "force", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            ObjectBase target;
            Vehicle vehicle;
            int trackId;
            bool resolvedByTarget;
            ResolveOrderTarget(u, req, "engage", out target, out vehicle, out trackId, out resolvedByTarget);

            bool identified = vehicle != null && Api.Truthy(vehicle.Identified);
            bool classified = vehicle != null && vehicle.IsClassified;
            string obsRel = ObservedRelationOf(vehicle);

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["action"] = "engage";
            o["validateOnly"] = validateOnly;
            if (trackId > 0) o["trackId"] = trackId;
            o["identified"] = identified;
            o["classified"] = classified;
            o["observedRelation"] = obsRel;
            if (resolvedByTarget || (identified && classified))
                o["targetObjectId"] = target.UniqueID;

            if (Api.SafeFlag(target, "destroyed"))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is already destroyed";
                return o;
            }

            // Friendly / self is a hard stop even when force=true.
            string trueRel = Api.NormalizeRelation(Api.RelationshipOf(u, target));
            if (target == u || Api.SafeFlag(target, "mine") || trueRel == "Friendly" || obsRel == "Friendly")
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is friendly or self; refusing friendly fire (even with force=true)";
                return o;
            }

            if (obsRel == "Neutral" && !allowNeutral && !force)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is observed as Neutral; pass allow_neutral=true (or force=true) to engage on purpose";
                return o;
            }
            if (obsRel == "Unknown" && !allowUnknown && !force)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is observed as Unknown (unidentified); pass allow_unknown=true (or force=true) to engage an unidentified contact, or call identify first";
                return o;
            }

            if (vehicle == null)
            {
                bool detected = false;
                try { detected = u.isObjectDetectedByTaskforce(target); }
                catch (Exception) { detected = false; }
                if (!detected && !force)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "target is not detected by player sensors";
                    return o;
                }
            }

            if (u._ai == null)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "unit has no AI controller";
                return o;
            }

            if (!IsUnitControllable(u))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "unit is not currently controllable (AcceptOrdersFromPlayer is false)";
                return o;
            }

            Aircraft ac = u as Aircraft;
            Helicopter helo = u as Helicopter;

            if (ac != null)
            {
                if (!ac._isInFlight)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "aircraft is not airborne (_isInFlight is false)";
                    return o;
                }

                string chosenAmmo = null;
                if (!string.IsNullOrEmpty(explicitAmmo))
                {
                    Ammunition found = null;
                    try { found = u.getAmmunitionByName(explicitAmmo); }
                    catch (Exception) { found = null; }
                    if (found == null || SafeAmmoAmount(u, explicitAmmo) <= 0)
                    {
                        o["ok"] = false;
                        o["refused"] = true;
                        o["executed"] = false;
                        o["error"] = "aircraft has no remaining rounds of ammo '" + explicitAmmo + "'";
                        return o;
                    }
                    chosenAmmo = explicitAmmo;
                }
                else
                {
                    chosenAmmo = PickAircraftEngageAmmo(u, target, ammoTypeEnum);
                    if (string.IsNullOrEmpty(chosenAmmo))
                    {
                        o["ok"] = false;
                        o["refused"] = true;
                        o["executed"] = false;
                        o["error"] = "no usable ammunition on this aircraft for this contact"
                            + (ammoTypeEnum != Ammunition.Type.None ? " matching ammo_type=" + ammoTypeEnum.ToString() : "");
                        return o;
                    }
                }

                bool canForm = u.FollowingFormation && u.Formation != null;
                bool useFormation = formation && !simple && canForm;

                List<ObjectBase> recipients = new List<ObjectBase>();
                List<string> recipientAmmos = new List<string>();
                recipients.Add(u);
                recipientAmmos.Add(chosenAmmo);

                if (useFormation && u.Formation.Stations != null)
                {
                    for (int i = 0; i < u.Formation.Stations.Count; i++)
                    {
                        Station st = u.Formation.Stations[i];
                        if (st == null || st.UnitObject == null) continue;
                        ObjectBase mate = st.UnitObject;
                        if (mate == u || Api.SafeFlag(mate, "destroyed")) continue;
                        if (!mate.FollowingFormation) continue;
                        Aircraft mac = mate as Aircraft;
                        if (mac == null || !mac._isInFlight || !IsUnitControllable(mate)) continue;

                        string mateAmmo = null;
                        if (!string.IsNullOrEmpty(explicitAmmo))
                        {
                            if (SafeAmmoAmount(mate, explicitAmmo) > 0) mateAmmo = explicitAmmo;
                        }
                        else
                        {
                            mateAmmo = PickAircraftEngageAmmo(mate, target, ammoTypeEnum);
                        }
                        if (string.IsNullOrEmpty(mateAmmo)) continue;
                        recipients.Add(mate);
                        recipientAmmos.Add(mateAmmo);
                    }
                }

                o["mode"] = "aircraft_engage";
                o["ammo"] = chosenAmmo;
                o["ammoType"] = ammoTypeEnum.ToString();
                o["salvo"] = salvo;
                o["simpleAttack"] = !useFormation;
                o["formationRequested"] = formation;
                o["formationApplied"] = useFormation;
                o["append"] = append;
                o["unitsMatched"] = recipients.Count;

                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }

                bool brokeFormation = DetachWingmanIfNeeded(u, useFormation);
                int queued = 0;
                for (int i = 0; i < recipients.Count; i++)
                {
                    ObjectBase r = recipients[i];
                    string rAmmo = recipientAmmos[i];
                    if (!append && !r.HasGuidingAlignment())
                    {
                        r.CeaseFire(false, true, false, false, false, true);
                    }
                    int prio = 1;
                    try
                    {
                        prio = r.GetEngagePriority(target);
                        if (prio <= 0) prio = 1;
                    }
                    catch (Exception) { prio = 1; }
                    EngageTask task = r.InsertEngageTask(rAmmo, target, Vector3.zero, salvo, prio, false, false, useFormation);
                    if (task != null) queued++;
                }

                o["brokeFormation"] = brokeFormation;
                o["unitsOrdered"] = queued;
                o["hasMoveToEngage"] = ac.HasMoveToEngageTask();
                o["engageTaskCount"] = Api.TaskCount(u);
                o["orderText"] = Tok(Api.SafeStr(Api.Rx(u, "CurrentOrderText")));
                o["orderFeedback"] = Tok(Api.SafeStr(Api.Rx(u, "OrderFeedbackText")));
                if (queued == 0)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["partialWrite"] = brokeFormation || !append;
                    o["error"] = "InsertEngageTask returned null for all matched aircraft";
                    return o;
                }
                o["executed"] = true;
                return o;
            }

            if (helo != null)
            {
                if (!ReadBoolField(helo, "_isInFlight", true))
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "helicopter is not airborne (_isInFlight is false)";
                    return o;
                }
                if (!append && u.HasGuidingAlignment())
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "helicopter is currently guiding a weapon; pass append=true or wait for weapon guidance to complete";
                    return o;
                }
            }

            if (!string.IsNullOrEmpty(explicitAmmo))
            {
                Ammunition found = null;
                try { found = u.getAmmunitionByName(explicitAmmo); }
                catch (Exception) { found = null; }
                if (found == null || SafeAmmoAmount(u, explicitAmmo) <= 0)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "unit has no remaining rounds of ammo '" + explicitAmmo + "'";
                    return o;
                }
                int beforeDirect = Api.TaskCount(u);
                o["mode"] = helo != null ? "helicopter_direct_engage" : "direct_engage";
                o["ammo"] = explicitAmmo;
                o["salvo"] = salvo;
                o["formation"] = formation;
                o["append"] = append;
                o["engageTaskCountBefore"] = beforeDirect;
                if (validateOnly)
                {
                    o["validated"] = true;
                    o["executed"] = false;
                    return o;
                }
                bool brokeHelo = DetachWingmanIfNeeded(u, formation);
                if (helo != null && !append)
                {
                    u.CeaseFire(false, true, formation, false, formation, true);
                }
                int prio = 1;
                try { prio = u.GetEngagePriority(target); if (prio <= 0) prio = 1; }
                catch (Exception) { prio = 1; }
                EngageTask directTask = u.InsertEngageTask(explicitAmmo, target, Vector3.zero, salvo, prio, false, false, formation);
                int afterDirect = Api.TaskCount(u);
                o["brokeFormation"] = brokeHelo;
                o["engageTaskCountAfter"] = afterDirect;
                o["orderText"] = Tok(Api.SafeStr(Api.Rx(u, "CurrentOrderText")));
                o["orderFeedback"] = Tok(Api.SafeStr(Api.Rx(u, "OrderFeedbackText")));
                if (directTask == null && afterDirect <= beforeDirect)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["partialWrite"] = brokeHelo || (helo != null && !append);
                    o["error"] = "InsertEngageTask returned null; no engage task was queued";
                    return o;
                }
                o["executed"] = true;
                return o;
            }

            // Pre-check offensive magazine availability BEFORE detaching or ceasefire so
            // AutoAttackByClick cannot silently no-op after mutating formation/order state.
            if (!HasAnyOffensiveAmmo(u, ammoTypeEnum))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "unit has no remaining offensive ammunition"
                    + (ammoTypeEnum != Ammunition.Type.None ? " matching ammo_type=" + ammoTypeEnum.ToString() : "");
                return o;
            }

            int beforeTasks = Api.TaskCount(u);
            string orderBefore = SafeOrderText(u);
            o["mode"] = helo != null ? "helicopter_auto_engage" : "auto_engage";
            o["ammoType"] = ammoTypeEnum.ToString();
            o["salvo"] = salvo;
            o["formation"] = formation;
            o["append"] = append;
            o["engageTaskCountBefore"] = beforeTasks;

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            bool brokeForm = DetachWingmanIfNeeded(u, formation);
            if (helo != null && !append)
            {
                u.CeaseFire(false, true, formation, false, formation, true);
            }
            u._ai.AutoAttackByClick(target, ammoTypeEnum, true, salvo, true, formation);

            int afterTasks = Api.TaskCount(u);
            string orderAfter = SafeOrderText(u);
            o["brokeFormation"] = brokeForm;
            o["engageTaskCountAfter"] = afterTasks;
            o["orderText"] = Tok(orderAfter);
            o["orderFeedback"] = Tok(Api.SafeStr(Api.Rx(u, "OrderFeedbackText")));

            bool formationQueued = formation && AnyFormationMemberHasEngageTasks(u);
            bool localQueued = afterTasks > beforeTasks || (afterTasks > 0 && !string.Equals(orderBefore, orderAfter, StringComparison.Ordinal));
            if (!localQueued && !formationQueued)
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["partialWrite"] = brokeForm || (helo != null && !append);
                o["error"] = "AutoAttackByClick queued no engage task (no matching weapon in range or target cannot be engaged)";
                return o;
            }
            o["executed"] = true;
            return o;
        }

        private static bool AnyFormationMemberHasEngageTasks(ObjectBase u)
        {
            if (u == null || !u.FollowingFormation || u.Formation == null || u.Formation.Stations == null)
                return false;
            for (int i = 0; i < u.Formation.Stations.Count; i++)
            {
                Station st = u.Formation.Stations[i];
                if (st == null || st.UnitObject == null) continue;
                ObjectBase mate = st.UnitObject;
                if (Api.SafeFlag(mate, "destroyed")) continue;
                if (Api.TaskCount(mate) > 0) return true;
            }
            return false;
        }

        internal static JObject IdentifyCommand(ObjectBase u, JObject req)
        {
            RequireMain("identify");
            bool formation = OptBool(req, "formation", false);
            bool validateOnly = OptBool(req, "validate_only", false);

            ObjectBase target;
            Vehicle vehicle;
            int trackId;
            bool resolvedByTarget;
            ResolveOrderTarget(u, req, "identify", out target, out vehicle, out trackId, out resolvedByTarget);

            bool identified = vehicle != null && Api.Truthy(vehicle.Identified);
            bool classified = vehicle != null && vehicle.IsClassified;
            string obsRel = ObservedRelationOf(vehicle);

            JObject o = new JObject();
            o["id"] = u.UniqueID;
            o["action"] = "identify";
            o["validateOnly"] = validateOnly;
            o["formation"] = formation;
            if (trackId > 0) o["trackId"] = trackId;
            o["identified"] = identified;
            o["classified"] = classified;
            o["observedRelation"] = obsRel;
            if (resolvedByTarget)
            {
                o["target"] = target.UniqueID;
                o["targetObjectId"] = target.UniqueID;
            }
            else if (identified && classified)
            {
                o["targetObjectId"] = target.UniqueID;
            }

            if (Api.SafeFlag(target, "destroyed"))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is already destroyed";
                return o;
            }

            string trueRel = Api.NormalizeRelation(Api.RelationshipOf(u, target));
            if (target == u || Api.SafeFlag(target, "mine") || trueRel == "Friendly" || obsRel == "Friendly")
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "target is friendly or self; visual identification is not applicable";
                return o;
            }

            if (!IsUnitControllable(u))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "unit is not currently controllable (AcceptOrdersFromPlayer is false)";
                return o;
            }

            Aircraft ac = u as Aircraft;
            Helicopter helo = u as Helicopter;
            if (ac != null)
            {
                if (!ac._isInFlight)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "aircraft is not airborne (_isInFlight is false)";
                    return o;
                }
                if (u._ai == null)
                {
                    o["ok"] = false;
                    o["refused"] = true;
                    o["executed"] = false;
                    o["error"] = "aircraft has no AI controller";
                    return o;
                }
            }
            else if (helo != null && !ReadBoolField(helo, "_isInFlight", true))
            {
                o["ok"] = false;
                o["refused"] = true;
                o["executed"] = false;
                o["error"] = "helicopter is not airborne (_isInFlight is false)";
                return o;
            }

            o["mode"] = ac != null ? "aircraft_vid" : "order_identify";

            if (validateOnly)
            {
                o["validated"] = true;
                o["executed"] = false;
                return o;
            }

            bool brokeFormation = DetachWingmanIfNeeded(u, formation);

            List<ObjectBase> recipients = new List<ObjectBase>();
            recipients.Add(u);
            if (formation && u.FollowingFormation && u.Formation != null && u.Formation.Stations != null)
            {
                for (int i = 0; i < u.Formation.Stations.Count; i++)
                {
                    Station st = u.Formation.Stations[i];
                    if (st == null || st.UnitObject == null) continue;
                    ObjectBase mate = st.UnitObject;
                    if (mate == u || Api.SafeFlag(mate, "destroyed")) continue;
                    if (!mate.FollowingFormation || !IsUnitControllable(mate)) continue;
                    Aircraft mac = mate as Aircraft;
                    if (mac != null && !mac._isInFlight) continue;
                    Helicopter mhelo = mate as Helicopter;
                    if (mhelo != null && !ReadBoolField(mhelo, "_isInFlight", true)) continue;
                    recipients.Add(mate);
                }
            }

            for (int i = 0; i < recipients.Count; i++)
            {
                ObjectBase r = recipients[i];
                if (r is Aircraft)
                {
                    if (!r.HasGuidingAlignment())
                        r.CeaseFire(false, false, false, false, false, true);
                    if (r._ai != null) r._ai._objectToIdentify = target;
                }
                else
                {
                    r.setOrder(Order.Type.Identify, target, true);
                }
            }

            o["executed"] = true;
            o["brokeFormation"] = brokeFormation;
            o["unitsOrdered"] = recipients.Count;
            o["aiObjectToIdentifySet"] = (u._ai != null && u._ai._objectToIdentify == target);
            o["orderText"] = Tok(Api.SafeStr(Api.Rx(u, "CurrentOrderText")));
            o["orderFeedback"] = Tok(Api.SafeStr(Api.Rx(u, "OrderFeedbackText")));
            return o;
        }

        // =====================================================================
        // 8. Unit Damage / Fires / Flooding / Fuel Readback (from PR 1)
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
        // 9. Shared Helpers
        // =====================================================================

        private static void RequireMain(string op)
        {
            if (!Core.IsMain)
                throw new ApiException(500, "off_main_thread", op + " must run on the Unity main thread", false);
        }

        private static ObjectBase FindOwnUnit(int id)
        {
            ObjectBase u = Api.FindKnownUnit(id);
            if (!u.IsPlayerUnit)
                throw new ApiException(409, "not_your_unit", "unit " + id + " does not belong to the player", false);
            return u;
        }

        private static string SafeOrderText(ObjectBase u)
        {
            try { return Api.SafeStr(Api.Rx(u, "CurrentOrderText")); }
            catch (Exception) { return null; }
        }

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

        private static bool TryInvoke(object target, string methodName, object[] args)
        {
            if (target == null) return false;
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
                        { match = false; break; }
                    }
                    if (!match) continue;
                    mi.Invoke(target, args);
                    return true;
                }
                t = t.BaseType;
            }
            return false;
        }

        private static void InvokeRequired(object target, string methodName, object[] args)
        {
            if (!TryInvoke(target, methodName, args))
                throw new ApiException(500, "member_not_found",
                    "method not found on " + (target != null ? target.GetType().FullName : "null") + ": " + methodName, false);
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

        private static bool ReadBoolField(object obj, string name, bool fallback)
        {
            object v = ReadField(obj, name);
            return v is bool ? (bool)v : fallback;
        }

        private static float ReadFloatField(object obj, string name, float fallback)
        {
            object v = ReadField(obj, name);
            if (v is float) return (float)v;
            if (v is double) return (float)(double)v;
            return fallback;
        }

        private static string CleanText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string s = MarkupRegex.Replace(raw, "");
            s = s.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"");
            s = WhitespaceRegex.Replace(s, " ").Trim();
            return s.Length == 0 ? null : s;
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

        private static double Clamp(double v, double lo, double hi)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return lo;
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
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

        private static string ReqStrRequired(JObject req, string op, string field)
        {
            string v = OptStr(req, field, null);
            if (string.IsNullOrEmpty(v))
                throw new ApiException(400, "missing_field", op + " requires '" + field + "'", false);
            return v;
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
            bool? v = OptNullableBool(req, field);
            return v.HasValue ? v.Value : fallback;
        }

        private static bool? OptNullableBool(JObject req, string field)
        {
            if (req == null) return null;
            JToken t = req[field];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.Boolean)
                throw new ApiException(400, "bad_type", field + " must be a boolean", false);
            return (bool)t;
        }

        private static int OptInt(JObject req, string field, int fallback)
        {
            if (req == null) return fallback;
            JToken t = req[field];
            if (t == null || t.Type == JTokenType.Null) return fallback;
            int parsed;
            if (t.Type == JTokenType.Integer) return (int)t;
            if (t.Type == JTokenType.Float)
            {
                double d = Convert.ToDouble(t, CultureInfo.InvariantCulture);
                if (!double.IsNaN(d) && !double.IsInfinity(d) && Math.Floor(d) == d && d >= int.MinValue && d <= int.MaxValue)
                    return (int)d;
            }
            if (t.Type == JTokenType.String && int.TryParse((string)t, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                return parsed;
            throw new ApiException(400, "bad_type", field + " must be an integer", false);
        }

        private static int ReqInt(JObject req, string op, string field)
        {
            if (req == null || req[field] == null || req[field].Type == JTokenType.Null)
                throw new ApiException(400, "missing_field", op + " requires integer '" + field + "'", false);
            JToken t = req[field];
            if (t.Type != JTokenType.Integer)
                throw new ApiException(400, "bad_type", op + ": '" + field + "' must be an integer", false);
            return (int)t;
        }

        private static double ReqDoubleIn(JObject req, string op, string field, double min, double max)
        {
            if (req == null || req[field] == null || req[field].Type == JTokenType.Null)
                throw new ApiException(400, "missing_field", op + " requires '" + field + "'", false);
            return OptDoubleIn(req, op, field, 0.0, min, max);
        }

        private static double OptDoubleIn(JObject req, string op, string field, double fallback, double min, double max)
        {
            if (req == null || req[field] == null || req[field].Type == JTokenType.Null)
                return fallback;
            JToken t = req[field];
            if (t.Type != JTokenType.Integer && t.Type != JTokenType.Float)
                throw new ApiException(400, "bad_type", op + ": '" + field + "' must be a number", false);
            double v = Convert.ToDouble(t, CultureInfo.InvariantCulture);
            if (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max)
                throw new ApiException(400, "out_of_range",
                    op + ": '" + field + "' must be within " + min + ".." + max, false);
            return v;
        }

        private static double ReqQueryDouble(JObject query, string field, double min, double max)
        {
            JToken t = query[field];
            double v;
            if (t.Type == JTokenType.Float || t.Type == JTokenType.Integer)
                v = Convert.ToDouble(t, CultureInfo.InvariantCulture);
            else if (t.Type == JTokenType.String && double.TryParse((string)t, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            { }
            else
                throw new ApiException(400, "bad_type", field + " must be a number", false);

            if (double.IsNaN(v) || double.IsInfinity(v) || v < min || v > max)
                throw new ApiException(400, "out_of_range", field + " must be within " + min + ".." + max, false);
            return v;
        }
    }
}
