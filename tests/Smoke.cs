using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CmdMultiTask
{
    internal static class Smoke
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        private static void Check(bool result, string problem)
        {
            if (!result) throw new InvalidOperationException(problem);
        }

        private static void Until(Func<bool> condition, string error, bool pump = false)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > 10000) throw new TimeoutException(error);
                if (pump)
                {
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                }
                Thread.Sleep(20);
            }
        }

        private static T FindVisual<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            var match = root as T;
            if (match != null) return match;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                match = FindVisual<T>(VisualTreeHelper.GetChild(root, i));
                if (match != null) return match;
            }
            return null;
        }

        private static void CheckWindowChrome(Window window, Application app)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            Check((GetWindowLong(handle, -20) & 1) != 0, "The title-bar icon was not suppressed.");
            Check(SendMessage(handle, 0x007F, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero &&
                SendMessage(handle, 0x007F, new IntPtr(1), IntPtr.Zero) == IntPtr.Zero,
                "The caption has a small or fallback icon.");
            Check((GetWindowLong(handle, -16) & 0x00030000) == 0x00030000, "Native minimize or maximize was removed.");

            int caption;
            if (DwmGetWindowAttribute(handle, 35, out caption, sizeof(int)) == 0)
            {
                Color canvas = ((SolidColorBrush)app.Resources["Canvas"]).Color;
                Check(caption == (canvas.R | (canvas.G << 8) | (canvas.B << 16)),
                    "The title bar does not use the main canvas color.");
            }

            var button = (Button)window.FindName("Batch");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var flyout = WaitForFlyout("The batch menu did not open.");
            try
            {
                Check(flyout.Items.Count == 3 && flyout.Placement == PlacementMode.Top &&
                    flyout.PointToScreen(new Point(0, flyout.ActualHeight)).Y < button.PointToScreen(new Point()).Y,
                    "The batch menu overflowed its anchor or lost commands.");
                Check(flyout.Style == window.FindResource("FlyoutMenu") &&
                    flyout.Items.OfType<MenuItem>().All(item => item.Style == window.FindResource("FlyoutItem")),
                    "The batch menu is rendering with the default menu gutters.");
            }
            finally { flyout.IsOpen = false; }
        }

        private static ContextMenu WaitForFlyout(string message)
        {
            ContextMenu flyout = null;
            Until(() =>
            {
                flyout = PresentationSource.CurrentSources.OfType<HwndSource>()
                    .Select(source => FindVisual<ContextMenu>(source.RootVisual)).FirstOrDefault(menu => menu != null && menu.IsOpen);
                return flyout != null && flyout.ActualHeight > 0;
            }, message, true);
            return flyout;
        }

        private static void CheckTrayMenu(Manager manager, Window window)
        {
            window.Hide();
            manager.ShowTrayMenu();
            var flyout = WaitForFlyout("The tray menu did not open with the main window hidden.");
            try
            {
                Check(!window.IsVisible && flyout.Placement == PlacementMode.MousePoint,
                    "Opening the tray menu showed the main window or changed its anchor.");
                var actions = flyout.Items.OfType<MenuItem>().ToArray();
                Check(actions.Length == 4 && flyout.Style == window.FindResource("FlyoutMenu") &&
                    actions.All(item => item.Style == window.FindResource("FlyoutItem")) &&
                    TextOptions.GetTextRenderingMode(flyout) == TextRenderingMode.Grayscale,
                    "The tray menu does not share the window menu style.");
                actions[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(window.IsVisible, "The tray command could not restore the window.");
            }
            finally { flyout.IsOpen = false; }
        }

        private static void CheckSidebarLayout(Window window)
        {
            var count = (TextBlock)window.FindName("TaskCount");
            var add = (Button)window.FindName("Add");
            string previous = count.Text;
            count.Text = "123456 个任务 · 123456 个运行中 · 123456 个异常";
            window.UpdateLayout();
            try
            {
                Check(count.TextWrapping == TextWrapping.Wrap && count.ActualWidth > 0 &&
                    count.TranslatePoint(new Point(), window).Y >= add.TranslatePoint(new Point(0, add.ActualHeight), window).Y,
                    "The task summary is covered by the add button.");
            }
            finally { count.Text = previous; }
        }

        private static void CheckQuitPrompt(Window window, Application app)
        {
            Exception problem = null;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var prompt = app.Windows.OfType<Window>().SingleOrDefault(open => open != window);
                try
                {
                    Check(prompt != null && prompt.Owner == window && prompt.WindowStyle == WindowStyle.None,
                        "Quit did not open the shared themed prompt.");
                    var accept = (Button)prompt.FindName("PromptAccept");
                    var cancel = (Button)prompt.FindName("PromptCancel");
                    Check((string)accept.Content == "退出" && cancel.IsCancel && cancel.IsDefault &&
                        accept.Style == window.FindResource("PrimaryButton"), "The quit prompt has the wrong actions or styling.");
                }
                catch (Exception ex) { problem = ex; }
                finally { if (prompt != null) prompt.DialogResult = false; }
            }));
            ((Button)window.FindName("ExitManager")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (problem != null) throw problem;
            Check(window.IsVisible && app.Windows.Count == 1, "Cancelling the prompt did not restore the main window.");
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                string path = Path.Combine(args[1], "config.json");
                string exe = Path.GetFullPath(args[0]);
                File.WriteAllText(path, "{\"auto_start_app\":false,\"commands\":[{\"name\":\"Web 服务\",\"command\":\"echo ui-native & ping -n 8 127.0.0.1 > NUL\"}]}");
                var config = AppConfig.Read(path);
                Check(config.Tasks[0].RunAs == "admin" && config.Tasks[0].Directory == ".", "Legacy defaults changed.");
                var example = TaskConfig.NewTask();
                example.Name = "普通任务";
                example.Command = "echo user-native";
                config.Tasks.Add(example);
                config.Write(path);
                Check(AppConfig.Read(path).Tasks[1].RunAs == "user", "Identity was lost across write.");
                Console.WriteLine("legacy configuration and identity persistence: pass");

                var logs = new ConcurrentQueue<string>();
                var task = config.Tasks[0].Copy();
                task.Command = "echo stdout-native & echo stderr-native 1>&2 & exit /b 17";
                using (var run = TaskRun.Start(task, exe, args[1], logs.Enqueue))
                {
                    Until(() => !run.IsRunning, "Command did not exit.");
                    run.FinishLogs(3000);
                    Check(run.ExitCode == 17, "Wrong exit code or worker startup failure. " + string.Join("|", logs));
                    Check(logs.Any(line => line.Contains("stdout-native")) && logs.Any(line => line.Contains("stderr-native")),
                        "Standard output or error was not captured. " + string.Join("|", logs));
                }
                Console.WriteLine("real CMD stdout, stderr and nonzero exit: pass");

                task.Command = "start \"\" /b \"%SystemRoot%\\System32\\ping.exe\" -n 40 127.0.0.1 & exit /b 0";
                using (var run = TaskRun.Start(task, exe, args[1], logs.Enqueue))
                {
                    Until(() => run.ExitCode.HasValue, "Root command did not exit.");
                    Check(run.IsRunning, "Child left the job when its parent exited.");
                    Check(run.Sample().Contains("CPU"), "Job metrics failed.");
                    run.Stop();
                    Check(!run.IsRunning, "The child was not stopped.");
                }
                Console.WriteLine("descendant tracking, job metrics and stop: pass");

                using (var token = WindowsProcess.DesktopToken()) Check(!token.IsInvalid, "No desktop token");
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    {
                        example.Command = "echo user-native & whoami /groups /fo csv /nh";
                        using (var run = TaskRun.Start(example, exe, args[1], logs.Enqueue))
                        {
                            Until(() => !run.IsRunning, "Ordinary command did not exit.");
                            run.FinishLogs(3000);
                            Check(run.ExitCode == 0 && logs.Any(line => line.Contains("user-native")) &&
                                logs.Any(line => line.Contains("S-1-16-8192")) &&
                                !logs.Any(line => line.Contains("S-1-16-12288")), "Ordinary identity was not used.");
                        }
                        Console.WriteLine("ordinary desktop identity: pass");
                    }
                    else
                    {
                        try
                        {
                            using (TaskRun.Start(example, exe, args[1], logs.Enqueue)) { }
                            throw new InvalidOperationException("Unexpected ordinary task launch without elevated privileges.");
                        }
                        catch (Win32Exception ex) { Check(ex.NativeErrorCode == 1314, "Unexpected ordinary launch error."); }
                        Console.WriteLine("desktop token verified; elevated ordinary-user launch needs an administrator session");
                    }
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var manager = new Manager(app, exe, path))
                {
                    manager.Show();
                    var window = app.Windows.OfType<Window>().Single();
                    CheckWindowChrome(window, app);
                    CheckTrayMenu(manager, window);
                    CheckSidebarLayout(window);
                    Check(TextOptions.GetTextRenderingMode(window) == TextRenderingMode.Grayscale,
                        "The main window is using colored subpixel antialiasing.");
                    var list = (ListBox)window.FindName("TaskList");
                    Check(list.Items.Count == 2 && list.SelectedIndex == 0, "Task list did not bind.");
                    var settingsNav = (RadioButton)window.FindName("SettingsNav");
                    settingsNav.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                    Check(((FrameworkElement)window.FindName("SettingsPage")).Visibility == Visibility.Visible &&
                        ((FrameworkElement)window.FindName("TasksPage")).Visibility == Visibility.Collapsed,
                        "Settings navigation did not switch pages.");
                    CheckQuitPrompt(window, app);
                    var search = (TextBox)window.FindName("SearchTasks");
                    search.Text = "user-native";
                    Check(list.Items.Count == 1 && ((TaskEntry)list.SelectedItem).Name == "普通任务" &&
                        ((FrameworkElement)window.FindName("TasksPage")).Visibility == Visibility.Visible,
                        "Search did not filter tasks and return to the task page.");
                    search.Text = "missing-task-for-smoke-test";
                    Check(list.Items.IsEmpty && ((TextBlock)window.FindName("EmptyTitle")).Text == "没有匹配的任务",
                        "Missing search results did not show the empty state.");
                    ((Button)window.FindName("EmptyAdd")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(list.Items.Count == 2 && search.Text.Length == 0, "Clear search did not restore the list.");
                    list.SelectedIndex = 0;
                    var start = (Button)window.FindName("Start");
                    var statistics = (TextBlock)window.FindName("Statistics");
                    window.UpdateLayout();
                    double stoppedHeight = ((FrameworkElement)((FrameworkElement)statistics.Parent).Parent).ActualHeight;
                    Check(statistics.Visibility == Visibility.Hidden && statistics.ActualHeight > 0,
                        "The stopped task did not reserve a row for statistics.");
                    var follow = (ToggleButton)window.FindName("FollowLog");
                    Check(follow.Style == window.FindResource("SettingSwitch"), "Auto-scroll is not using the shared switch.");
                    follow.IsChecked = false;
                    follow.RaiseEvent(new RoutedEventArgs(ToggleButton.ClickEvent));
                    Check(!((TaskEntry)list.SelectedItem).FollowLog, "Auto-scroll did not update the selected task.");
                    Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
                    var log = (RichTextBox)window.FindName("LogView");
                    Until(() => new TextRange(log.Document.ContentStart, log.Document.ContentEnd).Text.Contains("ui-native"),
                        "The WPF view did not receive native task logs.", true);
                    Until(() => statistics.Visibility == Visibility.Visible && statistics.Text.Contains("CPU"),
                        "Running statistics were not displayed.", true);
                    window.UpdateLayout();
                    Check(Math.Abs(((FrameworkElement)((FrameworkElement)statistics.Parent).Parent).ActualHeight - stoppedHeight) < 0.1,
                        "The task control card changed height after starting.");
                    for (int i = 0; i < 130; i++) ((TaskEntry)list.SelectedItem).Log("scroll-test-" + i);
                    Until(() => new TextRange(log.Document.ContentStart, log.Document.ContentEnd).Text.Contains("scroll-test-129"),
                        "Long log output did not reach the log view.", true);
                    var logScroll = FindVisual<ScrollViewer>(log);
                    Check(logScroll != null && logScroll.ScrollableHeight > 0 && logScroll.VerticalOffset == 0,
                        "The log scrolled while automatic scrolling was disabled.");
                    follow.IsChecked = true;
                    follow.RaiseEvent(new RoutedEventArgs(ToggleButton.ClickEvent));
                    Until(() => logScroll.VerticalOffset >= logScroll.ScrollableHeight - 0.5,
                        "Re-enabling automatic scrolling did not reach the last line.", true);
                    follow.IsChecked = false;
                    follow.RaiseEvent(new RoutedEventArgs(ToggleButton.ClickEvent));
                    list.SelectedIndex = 1;
                    Check(follow.IsChecked == true, "Auto-scroll leaked into a different task.");
                    Check(!new TextRange(log.Document.ContentStart, log.Document.ContentEnd).Text.Contains("ui-native"),
                        "Task log leaked into a different selection.");
                    var edit = (Button)window.FindName("Edit");
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        var dialog = app.Windows.OfType<Window>().Single(w => w != window);
                        var identities = (ComboBox)dialog.FindName("Identity");
                        Check(identities.SelectedIndex == 0, "Ordinary identity was not shown in the editor.");
                        identities.SelectedIndex = 1;
                        ((Button)dialog.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }));
                    edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(AppConfig.Read(path).Tasks[1].RunAs == "admin", "Editor did not persist the new identity.");
                }
                app.Shutdown();
                Console.WriteLine("WPF prompts, sidebar layout, stable task row, auto-scroll, tray menu, search, logs and editor: pass");
                return 0;
            }
            catch (Exception ex)
            {
                for (Exception error = ex; error != null; error = error.InnerException)
                {
                    Console.Error.WriteLine(error.GetType().FullName);
                    Console.Error.WriteLine(error.Message);
                    Console.Error.WriteLine(error.StackTrace);
                }
                return 1;
            }
        }
    }
}
