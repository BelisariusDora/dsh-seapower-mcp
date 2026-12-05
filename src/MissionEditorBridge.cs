using Newtonsoft.Json.Linq;
using SeaPower;
using SeapowerUI;
using SeapowerUI.ViewModels;

namespace SeaPowerAgentBridge
{
    internal static class MissionEditorBridge
    {
        internal static JObject State()
        {
            return Describe(GetMenu());
        }

        internal static JObject Open()
        {
            MenuSystemViewModel menu = GetMenu();
            if (menu != null && menu.CurrentWindow is MissionEditorView)
                return Describe(menu);

            if (!CanOpen(menu))
                throw new ApiException(409, "editor_menu_required",
                    "Open the Sea Power main menu before opening the mission editor.", true);

            // Same transition as MainMenuView.ButtonEditor_Click.
            menu.CurrentWindow = new MissionEditorView();
            return Describe(menu);
        }

        internal static JObject Focus(float latitude, float longitude, float zoom)
        {
            MenuSystemViewModel menu = GetMenu();
            MissionEditorViewModel editor = GetEditor(menu);
            MapViewModel map = editor == null || editor.Map == null ? null : editor.Map.Map;
            if (map == null || editor.DialogDisplayed)
                throw new ApiException(409, "editor_map_unavailable",
                    "Open the mission editor map and dismiss any editor dialog first.", true);

            // Center and zoom are viewport properties. The editor's geographic
            // mission origin is managed separately by SetNewGeoCenter.
            map.Center = new GeoPosition(latitude, longitude, 0.0);
            if (!float.IsNaN(zoom))
                map.Zoom = zoom;

            return Describe(menu);
        }

        private static MenuSystemViewModel GetMenu()
        {
            return MenuSystemViewModel.InstanceExists() ? MenuSystemViewModel.Instance : null;
        }

        private static bool CanOpen(MenuSystemViewModel menu)
        {
            return menu != null && menu.CurrentWindow is MainMenuView && GameMain.Instance == null;
        }

        private static MissionEditorViewModel GetEditor(MenuSystemViewModel menu)
        {
            MissionEditorView view = menu == null ? null : menu.CurrentWindow as MissionEditorView;
            return view == null ? null : view.DataContext as MissionEditorViewModel;
        }

        private static JObject Describe(MenuSystemViewModel menu)
        {
            MissionEditorViewModel editor = GetEditor(menu);
            MapViewModel map = editor == null || editor.Map == null ? null : editor.Map.Map;
            JObject state = new JObject();
            state["editor_open"] = editor != null;
            state["can_open"] = CanOpen(menu);
            state["dialog_open"] = editor != null && editor.DialogDisplayed;
            state["map_ready"] = map != null;
            if (editor != null)
                state["filename"] = editor.Filename;
            if (map != null)
            {
                GeoPosition center = map.Center;
                state["zoom"] = map.Zoom;
                if (!center.IsInvalid())
                {
                    state["lat"] = center._latitude;
                    state["lon"] = center._longitude;
                }
            }
            return state;
        }
    }
}
