using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using Microsoft.Win32;

namespace CmdMultiTask
{
    internal static class Program
    {
        [STAThread]
        internal static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == WindowsProcess.WorkerArgument)
            {
                try { return WindowsProcess.Worker(); }
                catch { return 1; }
            }

            bool minimized = args.Contains("--minimized");
            string executable = Assembly.GetExecutingAssembly().Location;
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    {
                        try
                        {
                            using (Process.Start(new ProcessStartInfo(executable, minimized ? "--minimized" : "")
                            { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(executable) })) { }
                            return 0;
                        }
                        catch (Win32Exception ex) { if (ex.NativeErrorCode == 1223) return 1; throw; }
                    }
                }

                bool first;
                using (var mutex = new Mutex(false, @"Local\CmdMultiTask.Manager", out first))
                using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CmdMultiTask.Show"))
                {
                    if (!first) { show.Set(); return 0; }
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var manager = new Manager(app, executable, Path.Combine(Path.GetDirectoryName(executable), "config.json"));
                    var listener = ThreadPool.RegisterWaitForSingleObject(show,
                        (state, timedOut) => app.Dispatcher.BeginInvoke(new Action(manager.Show)), null, Timeout.Infinite, false);
                    try
                    {
                        if (!minimized) manager.Show();
                        app.Dispatcher.BeginInvoke(new Action(manager.StartConfiguredTasks));
                        return app.Run();
                    }
                    finally { listener.Unregister(null); manager.Dispose(); }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    UiTheme.EnsureStyles(app.Resources);
                    UiTheme.Apply(app.Resources, UiTheme.IsDarkMode());
                    AppPrompt.Show(null, "启动失败", ex.Message);
                }
                catch
                {
                    MessageBox.Show(ex.Message, "CMD 多任务管理器 · 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return 1;
            }
        }

        internal static Stream Resource(string name)
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        internal static Window LoadWindow(string name)
        {
            using (var xaml = Resource(name)) return (Window)XamlReader.Load(xaml);
        }
    }

    internal static class StartupTask
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Entry = "CmdMultiTask";
        private static string Command(string executable) { return "\"" + executable + "\" --minimized"; }

        internal static bool IsEnabled(string executable)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && string.Equals(key.GetValue(Entry) as string, Command(executable), StringComparison.OrdinalIgnoreCase);
        }

        internal static void Set(string executable, bool enabled)
        {
            if (enabled)
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                    key.SetValue(Entry, Command(executable), RegistryValueKind.String);
            }
            else
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                    if (key != null) key.DeleteValue(Entry, false);
            }
        }
    }
}
