using System.Windows;
using System.Windows.Controls;

namespace CmdMultiTask
{
    internal static class AppPrompt
    {
        internal static bool Show(Window owner, string title, string message, string action = null)
        {
            var dialog = Program.LoadWindow("AppPrompt.xaml");
            if (owner != null && owner.IsVisible) dialog.Owner = owner;
            else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            dialog.Title = title;
            ((TextBlock)dialog.FindName("PromptTitle")).Text = title;
            ((TextBlock)dialog.FindName("PromptBody")).Text = message;
            var accept = (Button)dialog.FindName("PromptAccept");
            var cancel = (Button)dialog.FindName("PromptCancel");
            accept.Click += (s, e) => dialog.DialogResult = true;
            accept.Content = action ?? "确定";
            if (action == null)
            {
                accept.Margin = new Thickness(0);
                accept.IsDefault = true;
                cancel.Visibility = Visibility.Collapsed;
            }
            else cancel.IsDefault = true;
            dialog.Loaded += (s, e) => (action == null ? accept : cancel).Focus();
            return dialog.ShowDialog() == true;
        }
    }
}
