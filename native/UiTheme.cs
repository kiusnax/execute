using System.Windows;
using System.Windows.Markup;
using Microsoft.Win32;

namespace CmdMultiTask
{
    internal static class UiTheme
    {
        internal static void EnsureStyles(ResourceDictionary resources)
        {
            if (resources.Contains("PrimaryButton")) return;
            using (var source = Program.Resource("UiStyles.xaml"))
                resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(source));
        }

        internal static bool IsDarkMode()
        {
            return Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1), 0);
        }

        internal static void Apply(ResourceDictionary resources, bool useDark)
        {
            string[] keys = { "Canvas", "Surface", "Sidebar", "Selection", "Hover", "Divider", "Text", "Muted", "Accent",
                "AccentText", "ButtonSurface", "Input", "ControlLine", "LogSurface", "LogText", "ErrorText" };
            string[] colors = useDark
                ? new[] { "#202020", "#2A2A2A", "#202020", "#2F2F2F", "#2C2C2C", "#353535", "#F5F5F5", "#C8C8C8", "#60CDFF",
                    "#152029", "#353535", "#292929", "#898989", "#242424", "#E2E2E2", "#FFA4A4" }
                : new[] { "#F4F7FC", "#FBFCFE", "#F4F7FC", "#E6EBF4", "#EDF0F6", "#E1E6EE", "#1B1B1B", "#555A61", "#0067C0",
                    "#FFFFFF", "#FFFFFF", "#FFFFFF", "#68717A", "#F5F7FA", "#273444", "#A42128" };
            for (int i = 0; i < keys.Length; i++) resources[keys[i]] = LogDisplay.BrushOf(colors[i]);
        }
    }
}
