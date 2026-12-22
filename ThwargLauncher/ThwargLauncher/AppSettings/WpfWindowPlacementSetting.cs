using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using WindowPlacementUtil;

namespace ThwargLauncher.AppSettings
{
    class WpfWindowPlacementSetting
    {
        public static void Persist(Window window, string key=null, Func<bool> alreadySaved = null)
        {
            if (string.IsNullOrEmpty(key))
            {
                var st = new System.Diagnostics.StackFrame(1);
                var classname = st.GetMethod().DeclaringType.Name;
                key = classname + "Placement";
            }
            var settings = PersistenceHelper.SettingsFactory.Get();
            window.SourceInitialized += (sender, e) => { LoadPlacement(settings, window, key); };
            window.Closing += (sender, e) =>
            {
                if (alreadySaved == null || !alreadySaved()) SavePlacement(settings, window, key);
            };
        }
        static void LoadPlacement(PersistenceHelper.ISettings settings, Window window, string key)
        {
            if (!IsShiftDown())
            {
                // string loaded from disk
                string placementSerialized = settings.GetString(key, null);
                // string used to set WPF window placement
                window.SetPlacement(placementSerialized);
            }
        }
        private static bool IsShiftDown()
        {
            return (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) == System.Windows.Input.ModifierKeys.Shift;
        }
        // Capture both views into the settings transaction before update shutdown.
        internal static void CaptureForUpdate(Window window)
        {
            if (!IsShiftDown())
                PersistenceHelper.SettingsFactory.Get().SetString(window.GetType().Name + "Placement", window.GetPlacement());
        }

        static void SavePlacement(PersistenceHelper.ISettings settings, Window window, string key)
        {
            if (!IsShiftDown())
            {
                // WPF Window placement flattened into string
                string placementSerialized = window.GetPlacement();
                // string saved to disk
                settings.SetString(key, placementSerialized);
                settings.Save();
            }
        }
    }
}
