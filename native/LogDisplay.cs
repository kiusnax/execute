using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace CmdMultiTask
{
    internal static class LogDisplay
    {
        private static readonly Regex Ansi = new Regex("\\x1b\\[([0-9;]*)m");
        private static readonly Dictionary<string, Brush> DarkColors = CreateColors(new[] {
            "#A2ADBE", "#F08891", "#A6DFAE", "#F5CE83", "#88B8FF", "#D8A9EE", "#7ECFD8", "#DCE6F1",
            "#ABB8CB", "#FFA5A5", "#B4F2BE", "#FFE2A2", "#A8CAFF", "#ECBFFC", "#9EE8EA", "#FFFFFF"
        });
        private static readonly Dictionary<string, Brush> LightColors = CreateColors(new[] {
            "#404956", "#A22734", "#196238", "#725215", "#125496", "#78368F", "#126268", "#384D65",
            "#5C6674", "#A02435", "#1B663D", "#714D10", "#094D86", "#71288A", "#146772", "#24354B"
        });

        private static Dictionary<string, Brush> CreateColors(string[] colors)
        {
            var palette = new Dictionary<string, Brush>();
            for (int i = 0; i < colors.Length; i++) palette.Add((i < 8 ? i + 30 : i + 82).ToString(), BrushOf(colors[i]));
            return palette;
        }

        internal static Brush BrushOf(string color)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        internal static string Plain(string line) { return Ansi.Replace(line, ""); }

        internal static Paragraph Format(string line, bool dark)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
            var colors = dark ? DarkColors : LightColors;
            bool bold = false;
            Brush brush = null;
            int position = 0;
            foreach (Match match in Ansi.Matches(line))
            {
                Append(paragraph, line.Substring(position, match.Index - position), bold, brush);
                foreach (string code in match.Groups[1].Value.Split(';'))
                {
                    if (code == "" || code == "0") { bold = false; brush = null; }
                    else if (code == "1") bold = true;
                    else if (code == "22") bold = false;
                    else if (code == "39") brush = null;
                    else if (colors.ContainsKey(code)) brush = colors[code];
                }
                position = match.Index + match.Length;
            }
            Append(paragraph, line.Substring(position), bold, brush);
            return paragraph;
        }

        private static void Append(Paragraph paragraph, string text, bool bold, Brush brush)
        {
            if (text.Length == 0) return;
            var run = new Run(text);
            if (bold) run.FontWeight = FontWeights.Bold;
            if (brush != null) run.Foreground = brush;
            paragraph.Inlines.Add(run);
        }
    }
}
