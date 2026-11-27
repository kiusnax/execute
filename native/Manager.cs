using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace CmdMultiTask
{
    internal sealed class Manager : IDisposable
    {
        private readonly Application app;
        private readonly string executable, configPath, baseDirectory;
        private readonly ObservableCollection<TaskEntry> tasks;
        private readonly AppConfig config;
        private readonly Window window;
        private readonly ListBox list;
        private readonly TextBox search;
        private readonly ICollectionView taskView;
        private readonly RichTextBox logView;
        private readonly DispatcherTimer timer;
        private readonly Forms.NotifyIcon tray;
        private readonly System.Drawing.Icon trayImage;
        private readonly HashSet<ContextMenu> menus = new HashSet<ContextMenu>();
        private TaskEntry selected;
        private DateTime nextStats;
        private bool quitting, confirmingQuit, changingSelection, settingsVisible, refreshingFilter;
        private int displayedLines;
        private bool? dark;

        internal Manager(Application app, string executable, string configPath, bool showTray = true)
        {
            this.app = app;
            this.executable = executable;
            this.configPath = configPath;
            baseDirectory = Path.GetDirectoryName(executable);
            config = AppConfig.Read(configPath);
            tasks = new ObservableCollection<TaskEntry>(config.Tasks.Select(task => new TaskEntry(task)));

            UiTheme.EnsureStyles(app.Resources);
            window = Program.LoadWindow("MainWindow.xaml");
            window.SourceInitialized += (s, e) => InitializeTitleBar(window);
            ApplyTheme();
            list = Find<ListBox>("TaskList");
            search = Find<TextBox>("SearchTasks");
            logView = Find<RichTextBox>("LogView");
            taskView = CollectionViewSource.GetDefaultView(tasks);
            taskView.Filter = item => MatchesSearch((TaskEntry)item);
            list.SelectionChanged += (s, e) =>
            {
                if (!refreshingFilter && list.SelectedItem != null && settingsVisible) ShowPage(false);
                SelectCurrent();
            };
            list.PreviewMouseLeftButtonUp += (s, e) =>
            {
                var origin = e.OriginalSource as DependencyObject;
                if (settingsVisible && origin != null && ItemsControl.ContainerFromElement(list, origin) != null)
                    ShowPage(false);
            };
            list.PreviewKeyDown += (s, e) =>
            {
                if (settingsVisible && e.Key == Key.Enter && list.SelectedItem != null) ShowPage(false);
            };
            list.ItemsSource = taskView;
            search.TextChanged += (s, e) =>
            {
                if (settingsVisible) ShowPage(false);
                RefreshTaskFilter();
            };
            window.Closing += (s, e) => { e.Cancel = true; window.Hide(); };

            OnClick("Add", () => EditTask(null));
            OnClick("EmptyAdd", () =>
            {
                if (tasks.Count > 0 && list.Items.Count == 0) search.Clear();
                else EditTask(null);
            });
            OnClick("Edit", () => { if (selected != null) EditTask(selected); });
            OnClick("Start", async () => { if (selected != null) await Operate(selected, "start"); });
            OnClick("Stop", async () => { if (selected != null) await Operate(selected, "stop"); });
            OnClick("Restart", async () => { if (selected != null) await Operate(selected, "restart"); });
            OnClick("ClearLog", () => { if (selected != null) { selected.Clear(); RefreshLog(); } });
            OnClick("ExportLog", ExportLog);
            OnClick("OpenWeb", () => { if (selected != null) OpenWeb(selected.Config.WebUrl); });
            OnClick("Batch", () => ShowMenu("Batch",
                MenuItem("全部启动", async () => await Batch("start")),
                MenuItem("全部停止", async () => await Batch("stop")),
                MenuItem("全部重启", async () => await Batch("restart"))));
            OnClick("TaskMenu", () => ShowMenu("TaskMenu",
                MenuItem("复制命令", () => { if (selected != null) TryAction(() => Clipboard.SetText(selected.Config.Command)); }),
                MenuItem("打开工作目录", () => { if (selected != null) TryAction(() => Open(selected.Config.ResolveDirectory(baseDirectory))); }),
                new Separator(), MenuItem("删除任务", async () => await DeleteTask())));
            Find<RadioButton>("TasksNav").Click += (s, e) => ShowPage(false);
            Find<RadioButton>("SettingsNav").Click += (s, e) => ShowPage(true);
            Find<ToggleButton>("StartupToggle").Click += (s, e) => ChangeStartup();
            OnClick("HideManager", () => window.Hide());
            OnClick("ExitManager", async () => await Quit());

            var follow = Find<ToggleButton>("FollowLog");
            follow.Click += (s, e) =>
            {
                if (!changingSelection && selected != null)
                {
                    selected.FollowLog = follow.IsChecked == true;
                    if (selected.FollowLog) logView.ScrollToEnd();
                }
            };
            if (showTray)
            {
                using (var stream = Program.Resource("App.ico"))
                using (var icon = new System.Drawing.Icon(stream))
                    trayImage = (System.Drawing.Icon)icon.Clone();
                tray = new Forms.NotifyIcon { Icon = trayImage, Text = "CMD 多任务管理器", Visible = true };
                tray.MouseUp += (s, e) =>
                {
                    if (e.Button == Forms.MouseButtons.Right) Dispatch(ShowTrayMenu);
                };
                tray.MouseClick += (s, e) =>
                {
                    if (e.Button == Forms.MouseButtons.Left) Dispatch(Show);
                };
            }
            if (tasks.Count > 0) list.SelectedIndex = 0;
            RefreshDetails();
            timer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) => Update();
            timer.Start();
        }

        internal void Show()
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        internal async void StartConfiguredTasks()
        {
            await Task.WhenAll(tasks.Where(item => item.Config.AutoStart).Select(item => Operate(item, "start")).ToArray());
        }

        private T Find<T>(string name) where T : class { return (T)window.FindName(name); }
        private void OnClick(string name, Action action) { Find<Button>(name).Click += (s, e) => action(); }
        private void Dispatch(Action action) { app.Dispatcher.BeginInvoke(action); }

        private static MenuItem MenuItem(string label, Action action)
        {
            var item = new MenuItem { Header = label };
            item.Click += (s, e) => action();
            return item;
        }
        private void ShowMenu(string name, params Control[] entries)
        {
            var target = Find<Button>(name);
            bool batchMenu = name == "Batch";
            var menu = CreateFlyout(entries);
            menu.PlacementTarget = target;
            menu.Placement = batchMenu ? PlacementMode.Top : PlacementMode.Bottom;
            menu.VerticalOffset = batchMenu ? -6 : 6;
            menu.MinWidth = batchMenu ? target.ActualWidth : 166;
            menu.IsOpen = true;
        }

        internal void ShowTrayMenu()
        {
            var menu = CreateFlyout(MenuItem("打开主窗口", Show), new Separator(),
                MenuItem("全部启动", async () => await Batch("start")),
                MenuItem("全部停止", async () => await Batch("stop")),
                new Separator(), MenuItem("退出管理器", async () => await Quit()));
            menu.MinWidth = 162;
            menu.Placement = PlacementMode.MousePoint;
            menu.Opened += (s, e) => WindowFrame.ActivatePopup(menu);
            menu.IsOpen = true;
        }

        private ContextMenu CreateFlyout(params Control[] entries)
        {
            foreach (var open in menus.ToArray()) open.IsOpen = false;
            var menu = new ContextMenu { Style = (Style)window.FindResource("FlyoutMenu") };
            foreach (var entry in entries)
            {
                entry.Style = (Style)window.FindResource(entry is Separator ? "FlyoutSeparator" : "FlyoutItem");
                menu.Items.Add(entry);
            }
            menus.Add(menu);
            menu.Closed += (s, e) => menus.Remove(menu);
            return menu;
        }

        private void ShowPage(bool showSettings)
        {
            settingsVisible = showSettings;
            list.Tag = showSettings ? "Settings" : "Tasks";
            Find<RadioButton>(showSettings ? "SettingsNav" : "TasksNav").IsChecked = true;
            Find<Grid>("TasksPage").Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
            Find<ScrollViewer>("SettingsPage").Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
            if (showSettings) RefreshStartup();
        }

        private bool MatchesSearch(TaskEntry entry)
        {
            string query = search.Text.Trim();
            return query.Length == 0 || entry.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
                || entry.Config.Command.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void RefreshTaskFilter()
        {
            var previous = selected;
            refreshingFilter = true;
            try
            {
                taskView.Refresh();
                if (previous != null && list.Items.Contains(previous)) list.SelectedItem = previous;
                if (list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
            }
            finally { refreshingFilter = false; }
            RefreshDetails();
        }

        private void RefreshStartup()
        {
            var toggle = Find<ToggleButton>("StartupToggle");
            bool enabled = false;
            bool readable = TryAction(() => enabled = StartupTask.IsEnabled(executable));
            toggle.IsEnabled = readable && !quitting;
            toggle.IsChecked = enabled;
            Find<TextBlock>("StartupState").Text = !readable ? "不可用" : enabled ? "开" : "关";
        }

        private void ChangeStartup()
        {
            bool requested = Find<ToggleButton>("StartupToggle").IsChecked == true;
            TryAction(() =>
            {
                bool previous = StartupTask.IsEnabled(executable);
                if (requested == previous) return;
                bool previousPreference = config.AutoStart;
                if (!Persist(config.Tasks, requested)) return;
                try { StartupTask.Set(executable, requested); }
                catch
                {
                    Persist(config.Tasks, previousPreference);
                    throw;
                }
            });
            RefreshStartup();
        }

        private void ApplyTheme()
        {
            bool useDark = UiTheme.IsDarkMode();
            if (dark == useDark) return;
            dark = useDark;
            UiTheme.Apply(app.Resources, useDark);
            foreach (var task in tasks)
            {
                task.DarkTheme = useDark;
                task.Changed();
            }
            ApplyTitleBar(window);
            foreach (Window owned in window.OwnedWindows) ApplyTitleBar(owned);
            if (logView != null) RefreshLog();
        }

        private void InitializeTitleBar(Window target)
        {
            WindowFrame.HideCaptionIcon(target);
            ApplyTitleBar(target);
        }

        private void ApplyTitleBar(Window target)
        {
            WindowFrame.SetColors(target, dark == true, ((SolidColorBrush)app.Resources["Canvas"]).Color,
                ((SolidColorBrush)app.Resources["Text"]).Color, ((SolidColorBrush)app.Resources["Divider"]).Color);
        }

        private void EditTask(TaskEntry entry)
        {
            if (quitting) return;
            var dialog = Program.LoadWindow("TaskDialog.xaml");
            dialog.Owner = window;
            dialog.SourceInitialized += (s, e) => InitializeTitleBar(dialog);
            dialog.Title = entry == null ? "添加任务" : "编辑任务";
            var draft = entry == null ? TaskConfig.NewTask() : entry.Config.Copy();
            var name = (TextBox)dialog.FindName("NameBox");
            var command = (TextBox)dialog.FindName("CommandBox");
            var directory = (TextBox)dialog.FindName("DirectoryBox");
            var website = (TextBox)dialog.FindName("UrlBox");
            var identity = (ComboBox)dialog.FindName("Identity");
            var auto = (ToggleButton)dialog.FindName("AutoStart");
            var validation = (TextBlock)dialog.FindName("Validation");
            ((TextBlock)dialog.FindName("Heading")).Text = dialog.Title;
            name.Text = draft.Name;
            command.Text = draft.Command;
            directory.Text = draft.Directory;
            website.Text = draft.WebUrl;
            identity.SelectedIndex = draft.RunAs == "admin" ? 1 : 0;
            auto.IsChecked = draft.AutoStart;
            ((Button)dialog.FindName("Browse")).Click += (s, e) =>
            {
                using (var browse = new Forms.FolderBrowserDialog { Description = "选择任务的工作目录" })
                {
                    try
                    {
                        string path = Path.GetFullPath(Path.Combine(baseDirectory, directory.Text.Trim()));
                        if (Directory.Exists(path)) browse.SelectedPath = path;
                    }
                    catch (ArgumentException) { }
                    catch (NotSupportedException) { }
                    if (browse.ShowDialog(new DialogOwner(dialog)) == Forms.DialogResult.OK) directory.Text = browse.SelectedPath;
                }
            };
            ((Button)dialog.FindName("Save")).Click += (s, e) =>
            {
                draft.Name = name.Text.Trim();
                draft.Command = command.Text.Trim();
                draft.Directory = string.IsNullOrWhiteSpace(directory.Text) ? "." : directory.Text.Trim();
                draft.WebUrl = website.Text.Trim();
                draft.RunAs = identity.SelectedIndex == 1 ? "admin" : "user";
                draft.AutoStart = auto.IsChecked == true;
                if (draft.Name.Length == 0 || draft.Command.Length == 0)
                {
                    validation.Text = "请填写任务名称和执行命令。";
                    return;
                }
                if (draft.WebUrl.Length != 0 && ParseWebUrl(draft.WebUrl) == null)
                {
                    validation.Text = "请输入有效的 HTTP 或 HTTPS 网址。";
                    return;
                }
                var updated = tasks.Select(item => item == entry ? draft : item.Config).ToList();
                if (entry == null) updated.Add(draft);
                if (!Persist(updated, config.AutoStart)) return;
                if (entry == null)
                {
                    entry = new TaskEntry(draft) { DarkTheme = dark == true };
                    tasks.Add(entry);
                }
                else
                {
                    entry.Config = draft;
                    entry.Changed();
                }
                ShowPage(false);
                if (!MatchesSearch(entry)) search.Clear();
                RefreshTaskFilter();
                list.SelectedItem = entry;
                RefreshDetails();
                dialog.DialogResult = true;
            };
            dialog.Loaded += (s, e) => name.Focus();
            dialog.ShowDialog();
        }

        private sealed class DialogOwner : Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            internal DialogOwner(Window owner) { Handle = new WindowInteropHelper(owner).Handle; }
        }

        private bool Persist(List<TaskConfig> updated, bool autoStart)
        {
            return TryAction(() =>
            {
                var next = new AppConfig { Tasks = updated, AutoStart = autoStart };
                next.Write(configPath);
                config.Tasks = updated;
                config.AutoStart = autoStart;
            });
        }

        private async Task DeleteTask()
        {
            var item = selected;
            if (item == null || item.Busy || quitting) return;
            if (!AppPrompt.Show(window, "删除任务？", "任务“" + item.Name + "”将从列表中移除，正在运行的进程会先停止。", "删除")) return;
            if (!await Operate(item, "stop"))
            {
                ShowError("任务未能停止，请查看日志。");
                return;
            }
            if (!Persist(tasks.Where(task => task != item).Select(task => task.Config).ToList(), config.AutoStart)) return;
            int index = list.SelectedIndex;
            tasks.Remove(item);
            if (list.Items.Count > 0 && list.SelectedItem == null) list.SelectedIndex = Math.Max(0, Math.Min(index, list.Items.Count - 1));
            RefreshDetails();
        }

        private void SelectCurrent()
        {
            selected = list.SelectedItem as TaskEntry;
            changingSelection = true;
            Find<ToggleButton>("FollowLog").IsChecked = selected == null || selected.FollowLog;
            changingSelection = false;
            RefreshDetails();
            RefreshLog();
        }

        private void RefreshDetails()
        {
            int running = tasks.Count(x => x.Run != null);
            int failed = tasks.Count(x => x.Failed);
            Find<TextBlock>("TaskCount").Text = string.Format("{0} 个任务 · {1} 个运行中{2}", tasks.Count, running,
                failed == 0 ? "" : " · " + failed + " 个异常");
            Find<StackPanel>("EmptyPane").Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
            Find<Grid>("DetailPane").Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
            if (selected == null)
            {
                bool filtered = tasks.Count > 0 && list.Items.Count == 0;
                Find<TextBlock>("EmptyTitle").Text = filtered ? "没有匹配的任务" : "暂无任务";
                Find<Button>("EmptyAdd").Content = filtered ? "清除搜索" : "添加任务";
                return;
            }
            Find<TextBlock>("TaskName").Text = selected.Name;
            var command = Find<TextBlock>("CommandText");
            command.Text = selected.Config.Command;
            command.ToolTip = selected.Config.Command;
            var directory = Find<TextBlock>("DirectoryText");
            directory.Text = "工作目录  " + selected.Config.Directory;
            directory.ToolTip = selected.Config.Directory;
            var state = Find<TextBlock>("TaskState");
            state.Text = selected.Summary;
            state.Foreground = LogDisplay.BrushOf(selected.StateColor);
            Find<Ellipse>("StateDot").Fill = state.Foreground;
            string stats = selected.Error.Length > 0 ? selected.Error : selected.Stats;
            if (selected.Run != null && selected.RunningIdentity != selected.Config.Identity)
                stats += "    下次启动：" + selected.Config.Identity;
            var statsText = Find<TextBlock>("Statistics");
            statsText.Text = stats;
            statsText.ToolTip = stats;
            statsText.Visibility = stats.Length == 0 ? Visibility.Hidden : Visibility.Visible;
            Find<Button>("OpenWeb").Visibility = selected.Config.WebUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool ready = !selected.Busy && !quitting;
            Find<Button>("Start").IsEnabled = ready && selected.Run == null;
            Find<Button>("Stop").IsEnabled = ready && selected.Run != null;
            Find<Button>("Restart").IsEnabled = ready;
            Find<Button>("Edit").IsEnabled = !quitting;
        }

        private void RefreshLog()
        {
            logView.Document.Blocks.Clear();
            displayedLines = 0;
            if (selected == null) return;
            foreach (string line in selected.History) logView.Document.Blocks.Add(LogDisplay.Format(line, dark == true));
            displayedLines = selected.History.Count;
            if (selected.FollowLog) logView.ScrollToEnd();
        }

        private void Update()
        {
            bool sample = DateTime.UtcNow >= nextStats;
            if (sample)
            {
                nextStats = DateTime.UtcNow.AddSeconds(1);
                ApplyTheme();
            }
            foreach (var item in tasks)
            {
                if (sample && !item.Busy && item.Run != null)
                {
                    try
                    {
                        if (item.Run.IsRunning) item.Stats = item.Run.Sample();
                        else if (item.Run.LogsFinished)
                        {
                            int code = item.Run.ExitCode ?? 1;
                            item.Run.Dispose();
                            item.Run = null;
                            item.Failed = code != 0;
                            item.Error = "已退出（退出码：" + code + "）";
                            item.Log((code == 0 ? "\x1b[90m" : "\x1b[31m") + item.Error + "\x1b[0m");
                            item.Changed();
                        }
                    }
                    catch (Exception ex) { item.Error = ex.Message; }
                }
                var lines = item.Drain(48);
                if (item != selected || lines.Count == 0) continue;
                foreach (string line in lines) logView.Document.Blocks.Add(LogDisplay.Format(line, dark == true));
                displayedLines += lines.Count;
                while (displayedLines > item.History.Count)
                {
                    logView.Document.Blocks.Remove(logView.Document.Blocks.FirstBlock);
                    displayedLines--;
                }
                if (item.FollowLog) logView.ScrollToEnd();
            }
            if (sample) RefreshDetails();
        }

        private async Task<bool> Operate(TaskEntry item, string action, bool duringQuit = false)
        {
            if (item.Busy || (quitting && !duringQuit)) return false;
            if (action == "start" && item.Run != null) return true;
            if (action == "stop" && item.Run == null) return true;
            item.Busy = true;
            item.Changed();
            RefreshDetails();
            TaskRun current = item.Run;
            TaskConfig snapshot = item.Config.Copy();
            string error = "";
            try
            {
                await Task.Run(() =>
                {
                    if (action != "start" && current != null)
                    {
                        current.Stop();
                        current.FinishLogs(400);
                        current.Dispose();
                        current = null;
                        item.Log("\x1b[33m任务已停止\x1b[0m");
                    }
                    if (action != "stop")
                        current = TaskRun.Start(snapshot, executable, baseDirectory, item.Log);
                });
            }
            catch (Exception ex)
            {
                error = ex.Message;
                item.Log("\x1b[31m" + error + "\x1b[0m");
            }
            if (current != item.Run && current != null) item.RunningIdentity = snapshot.Identity;
            item.Run = current;
            item.Busy = false;
            item.Failed = error.Length > 0 && current == null;
            item.Error = error;
            item.Stats = "";
            item.Changed();
            RefreshDetails();
            return error.Length == 0;
        }

        private Task Batch(string action)
        {
            return Task.WhenAll(tasks.Select(item => Operate(item, action)).ToArray());
        }

        private async Task Quit()
        {
            if (quitting || confirmingQuit) return;
            Show();
            confirmingQuit = true;
            try
            {
                if (!AppPrompt.Show(window, "退出管理器？", "正在运行的任务将全部停止。", "退出")) return;
            }
            finally { confirmingQuit = false; }
            quitting = true;
            Find<ToggleButton>("StartupToggle").IsEnabled = false;
            RefreshDetails();
            while (tasks.Any(item => item.Busy)) await Task.Delay(50);
            bool[] stopped = await Task.WhenAll(tasks.Select(item => Operate(item, "stop", true)).ToArray());
            if (stopped.Any(result => !result))
            {
                quitting = false;
                if (settingsVisible) RefreshStartup();
                RefreshDetails();
                ShowError("部分任务未能停止，请查看日志。");
                return;
            }
            app.Shutdown();
        }

        private void ExportLog()
        {
            var item = selected;
            if (item == null) return;
            item.Drain(TaskEntry.HistoryLimit);
            RefreshLog();
            string name = string.Concat(item.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var save = new SaveFileDialog { Filter = "日志文件 (*.log)|*.log|文本文件 (*.txt)|*.txt", DefaultExt = ".log",
                FileName = name + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log" };
            if (save.ShowDialog(window) == true)
                TryAction(() => File.WriteAllLines(save.FileName, item.History.Select(LogDisplay.Plain), new UTF8Encoding(false)));
        }

        private static Uri ParseWebUrl(string text)
        {
            Uri result;
            if (!text.Contains("://")) text = "http://" + text;
            return Uri.TryCreate(text, UriKind.Absolute, out result) &&
                (result.Scheme == Uri.UriSchemeHttp || result.Scheme == Uri.UriSchemeHttps) ? result : null;
        }
        private void OpenWeb(string text)
        {
            var url = ParseWebUrl(text);
            if (url != null) TryAction(() => Open(url.AbsoluteUri));
            else ShowError("访问网址无效。");
        }
        private static void Open(string path)
        {
            using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
        }
        private bool TryAction(Action action)
        {
            try { action(); return true; }
            catch (Exception ex) { ShowError(ex.Message); return false; }
        }
        private void ShowError(string text)
        {
            AppPrompt.Show(window, "操作失败", text);
        }
        public void Dispose()
        {
            timer.Stop();
            foreach (var menu in menus.ToArray()) menu.IsOpen = false;
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                trayImage.Dispose();
            }
            foreach (var item in tasks)
                if (item.Run != null) item.Run.Dispose();
        }
    }
}
