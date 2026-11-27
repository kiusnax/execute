using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CmdMultiTask
{
    internal static class WindowFrame
    {
        private const int ExtendedStyle = -20;
        private const int DialogFrame = 0x0001;
        private const int SetIcon = 0x0080;
        private const int CaptionColor = 35, TextColor = 36, BorderColor = 34;
        private const int ImmersiveDark = 20, LegacyImmersiveDark = 19;
        private const uint RefreshFrame = 0x0037; // SWP_FRAMECHANGED | NOACTIVATE | NOZORDER | NOMOVE | NOSIZE

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        internal static void HideCaptionIcon(Window window)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            // A standard caption can fall back to the large icon when the small icon is empty.
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | DialogFrame);
            SendMessage(handle, SetIcon, IntPtr.Zero, IntPtr.Zero); // ICON_SMALL
            SendMessage(handle, SetIcon, new IntPtr(1), IntPtr.Zero); // ICON_BIG
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, RefreshFrame);
        }

        internal static void SetColors(Window window, bool dark, Color canvas, Color text, Color border)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            if (SetAttribute(handle, ImmersiveDark, dark ? 1 : 0) != 0)
                SetAttribute(handle, LegacyImmersiveDark, dark ? 1 : 0);

            // Windows 11 honors these explicit colors over the system accent.
            SetAttribute(handle, CaptionColor, ColorRef(canvas));
            SetAttribute(handle, TextColor, ColorRef(text));
            SetAttribute(handle, BorderColor, ColorRef(border));
        }

        internal static void ActivatePopup(Visual popup)
        {
            var source = PresentationSource.FromVisual(popup) as HwndSource;
            if (source != null) SetForegroundWindow(source.Handle);
        }

        private static int SetAttribute(IntPtr handle, int attribute, int value)
        {
            return DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }

        private static int ColorRef(Color color) { return color.R | (color.G << 8) | (color.B << 16); }
    }
}
