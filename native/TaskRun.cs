using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CmdMultiTask
{
    internal sealed class TaskRun : IDisposable
    {
        private readonly SafeFileHandle job, process;
        private readonly NamedPipeServerStream pipe;
        private readonly Task reader;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double lastSeconds;
        private long lastCpu;
        internal uint Pid { get; private set; }
        internal bool IsRunning { get { return WindowsProcess.GetAccounting(job).ActiveProcesses > 0; } }
        internal int? ExitCode { get { return WindowsProcess.ExitCode(process); } }
        internal bool LogsFinished { get { return reader.IsCompleted; } }

        private TaskRun(SafeFileHandle job, SafeFileHandle process, NamedPipeServerStream pipe, uint pid, Action<string> log)
        {
            this.job = job;
            this.process = process;
            this.pipe = pipe;
            Pid = pid;
            reader = Task.Run(() => ReadLogs(log));
        }

        internal static TaskRun Start(TaskConfig config, string executable, string baseDirectory, Action<string> log)
        {
            string cwd = config.ResolveDirectory(baseDirectory);
            if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException("工作目录不存在：" + cwd);
            if (config.RunAs != "admin" && config.RunAs != "user") throw new InvalidDataException("运行身份无效。");
            SafeFileHandle job = null, process = null, token = null;
            NamedPipeServerStream pipe = null;
            try
            {
                string pipeName = "CmdMultiTask-" + Guid.NewGuid().ToString("N");
                if (config.RunAs == "user") token = WindowsProcess.DesktopToken();
                using (var identity = token == null ? WindowsIdentity.GetCurrent() : new WindowsIdentity(token.DangerousGetHandle()))
                    pipe = WindowsProcess.CreateLogPipe(pipeName, identity.User.Value);
                job = WindowsProcess.CreateTaskJob();
                uint pid;
                process = WindowsProcess.Launch(job, token, executable, pipeName, config.Command, cwd, out pid);
                log("\x1b[36m[" + DateTime.Now.ToString("HH:mm:ss") + "] 任务已启动（" + config.Identity + "，PID: " + pid + "）\x1b[0m");
                return new TaskRun(job, process, pipe, pid, log);
            }
            catch
            {
                if (job != null) job.Dispose();
                if (process != null) process.Dispose();
                if (pipe != null) pipe.Dispose();
                throw;
            }
            finally { if (token != null) token.Dispose(); }
        }

        private void ReadLogs(Action<string> log)
        {
            try
            {
                var connection = pipe.BeginWaitForConnection(null, null);
                using (var ready = connection.AsyncWaitHandle)
                {
                    if (!ready.WaitOne(10000)) throw new TimeoutException("任务未连接日志管道。");
                    pipe.EndWaitForConnection(connection);
                }
                if (!WindowsProcess.IsExpectedClient(pipe, Pid)) throw new IOException("日志连接身份无效。");

                byte[] chunk = new byte[4096], line = new byte[8192];
                int read, length = 0;
                while ((read = pipe.Read(chunk, 0, chunk.Length)) != 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        if (chunk[i] == '\n')
                        {
                            log(Decode(line, length).TrimEnd('\r'));
                            length = 0;
                        }
                        else
                        {
                            line[length++] = chunk[i];
                            if (length == line.Length) { log(Decode(line, length)); length = 0; }
                        }
                    }
                }
                if (length > 0) log(Decode(line, length));
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { log("\x1b[31m读取日志失败：" + ex.Message + "\x1b[0m"); }
            finally { pipe.Dispose(); }
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly Encoding StrictGbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        private static string Decode(byte[] bytes, int length)
        {
            try { return StrictUtf8.GetString(bytes, 0, length); }
            catch (DecoderFallbackException) { }
            try { return StrictGbk.GetString(bytes, 0, length); }
            catch (DecoderFallbackException) { return Encoding.Default.GetString(bytes, 0, length); }
        }

        internal string Sample()
        {
            var data = WindowsProcess.GetAccounting(job);
            long cpu = data.UserTime + data.KernelTime;
            double time = clock.Elapsed.TotalSeconds;
            double usage = lastSeconds == 0 || time <= lastSeconds ? 0 : (cpu - lastCpu) / 100000.0 / (time - lastSeconds);
            lastCpu = cpu;
            lastSeconds = time;
            long memory = 0;
            foreach (int pid in WindowsProcess.GetProcessIds(job))
            {
                try { using (var member = Process.GetProcessById(pid)) memory += member.WorkingSet64; }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            string duration = clock.Elapsed.ToString(clock.Elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss");
            return string.Format("已运行 {0}     CPU {1:0.0}%     内存 {2:0.0} MB",
                duration, usage, memory / 1048576.0);
        }

        internal void Stop() { WindowsProcess.Stop(job); }
        internal void FinishLogs(int milliseconds) { reader.Wait(milliseconds); }

        public void Dispose()
        {
            job.Dispose();
            pipe.Dispose();
            process.Dispose();
        }
    }

    internal sealed class TaskEntry : INotifyPropertyChanged
    {
        private readonly Queue<string> pending = new Queue<string>();
        internal readonly Queue<string> History = new Queue<string>();
        internal const int HistoryLimit = 1200, HistoryChars = 512 * 1024;
        internal int Characters;
        internal TaskConfig Config;
        internal TaskRun Run;
        internal string RunningIdentity;
        internal bool Busy;
        internal bool Failed;
        internal string Error = "";
        internal string Stats = "";
        internal bool FollowLog = true;
        internal bool DarkTheme;
        public string Name { get { return Config.Name; } }
        public string Summary
        {
            get
            {
                return (Busy ? "正在处理" : Run != null ? "运行中" : Failed ? "异常" : "已停止")
                    + " · " + (Run != null ? RunningIdentity : Config.Identity);
            }
        }
        public string StateColor
        {
            get
            {
                if (Busy) return DarkTheme ? "#F2C483" : "#936022";
                if (Run != null) return DarkTheme ? "#83DDA4" : "#177449";
                if (Failed) return DarkTheme ? "#FFA4A4" : "#B43737";
                return DarkTheme ? "#B4C2D4" : "#64758B";
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;

        internal TaskEntry(TaskConfig config) { Config = config; }
        internal void Changed()
        {
            var change = PropertyChanged;
            if (change != null)
                foreach (string property in new[] { "Name", "Summary", "StateColor" })
                    change(this, new PropertyChangedEventArgs(property));
        }

        internal void Log(string line)
        {
            lock (pending)
            {
                if (pending.Count >= 512) pending.Dequeue();
                pending.Enqueue(line);
            }
        }

        internal List<string> Drain(int max)
        {
            var lines = new List<string>();
            lock (pending)
                while (pending.Count > 0 && lines.Count < max) lines.Add(pending.Dequeue());
            foreach (string line in lines)
            {
                History.Enqueue(line);
                Characters += line.Length;
            }
            while (History.Count > HistoryLimit || Characters > HistoryChars) Characters -= History.Dequeue().Length;
            return lines;
        }

        internal void Clear()
        {
            lock (pending) pending.Clear();
            History.Clear();
            Characters = 0;
        }
    }
}
