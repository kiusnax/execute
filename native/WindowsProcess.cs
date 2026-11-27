using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CmdMultiTask
{
    internal static class WindowsProcess
    {
        internal const string WorkerArgument = "--task-worker";
        private const string PipeVariable = "CMD_MULTI_TASK_PIPE";
        private const string CommandVariable = "CMD_MULTI_TASK_COMMAND";
        private const string DirectoryVariable = "CMD_MULTI_TASK_DIRECTORY";
        private const uint Suspended = 0x4, UnicodeEnvironment = 0x400, NoWindow = 0x08000000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            internal int Size;
            internal string Reserved, Desktop, Title;
            internal uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            internal ushort Show, ReservedLength;
            internal IntPtr ReservedData, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            internal IntPtr Process, Thread;
            internal uint ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal int Size;
            internal IntPtr Descriptor;
            [MarshalAs(UnmanagedType.Bool)] internal bool Inherit;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            internal long ProcessTime, JobTime;
            internal uint Flags;
            internal UIntPtr MinWorkingSet, MaxWorkingSet;
            internal uint ProcessCount;
            internal UIntPtr Affinity;
            internal uint Priority, Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            internal BasicLimits Basic;
            internal ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
            internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Accounting
        {
            internal long UserTime, KernelTime, ThisUserTime, ThisKernelTime;
            internal uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string app, StringBuilder args, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInfo process);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessWithTokenW(SafeFileHandle token, uint logonFlags, string app,
            StringBuilder args, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeFileHandle process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeFileHandle handle, uint timeout);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits data, int length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting data, int length, IntPtr returned);
        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        private static extern bool QueryJobProcesses(SafeFileHandle job, int kind, IntPtr data, int length, IntPtr returned);

        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeFileHandle token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(SafeFileHandle token, uint access, IntPtr attributes,
            int impersonation, int tokenType, out SafeFileHandle copy);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(SafeFileHandle token, int kind, out int value, int length, out int returned);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        private static extern bool ReadTokenInformation(SafeFileHandle token, int kind, IntPtr value, int length, out int returned);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
        [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeFileHandle token, bool inherit);
        [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, int version,
            out IntPtr descriptor, IntPtr size);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipe(string name, uint access, uint mode, uint instances,
            uint output, uint input, uint timeout, ref SecurityAttributes attributes);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes attributes,
            uint disposition, uint flags, IntPtr template);

        private static Win32Exception Error(string operation)
        {
            int code = Marshal.GetLastWin32Error();
            return new Win32Exception(code, operation + "：" + new Win32Exception(code).Message + " (" + code + ")");
        }

        internal static SafeFileHandle DesktopToken()
        {
            uint pid;
            IntPtr desktop = GetShellWindow();
            if (desktop == IntPtr.Zero || GetWindowThreadProcessId(desktop, out pid) == 0)
                throw new InvalidOperationException("找不到当前 Windows 桌面登录会话。");
            using (var process = OpenProcess(0x1000, false, pid))
            {
                if (process.IsInvalid) throw Error("打开桌面进程失败");
                SafeFileHandle token;
                if (!OpenProcessToken(process, 0xA, out token)) throw Error("读取桌面用户令牌失败");
                using (token)
                {
                    int elevated, size;
                    if (!GetTokenInformation(token, 20, out elevated, sizeof(int), out size))
                        throw Error("检查桌面用户权限失败");
                    if (elevated != 0 || GetIntegrityLevel(token) >= 0x3000)
                        throw new InvalidOperationException("当前桌面没有可用的普通用户令牌。");
                    SafeFileHandle copy;
                    if (!DuplicateTokenEx(token, 0xB, IntPtr.Zero, 2, 1, out copy))
                        throw Error("复制普通用户令牌失败");
                    return copy;
                }
            }
        }

        private static int GetIntegrityLevel(SafeFileHandle token)
        {
            int size;
            ReadTokenInformation(token, 25, IntPtr.Zero, 0, out size);
            if (size <= 0) throw Error("读取完整性级别失败");
            IntPtr data = Marshal.AllocHGlobal(size);
            try
            {
                if (!ReadTokenInformation(token, 25, data, size, out size)) throw Error("读取完整性级别失败");
                IntPtr sid = Marshal.ReadIntPtr(data);
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1)));
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        internal static NamedPipeServerStream CreateLogPipe(string name, string sid)
        {
            IntPtr descriptor;
            string acl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;" + sid + ")S:(ML;;NW;;;ME)";
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(acl, 1, out descriptor, IntPtr.Zero))
                throw Error("创建日志管道权限失败");
            try
            {
                var attributes = new SecurityAttributes { Size = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = descriptor };
                var handle = CreateNamedPipe(@"\\.\pipe\" + name, 0x40080001, 0x8, 1, 0, 65536, 0, ref attributes);
                if (handle.IsInvalid) { handle.Dispose(); throw Error("创建日志管道失败"); }
                try { return new NamedPipeServerStream(PipeDirection.In, true, false, handle); }
                catch { handle.Dispose(); throw; }
            }
            finally { LocalFree(descriptor); }
        }

        internal static bool IsExpectedClient(NamedPipeServerStream pipe, uint pid)
        {
            uint client;
            return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out client) && client == pid;
        }

        internal static SafeFileHandle CreateTaskJob()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) throw Error("创建进程组失败");
            var limits = new ExtendedLimits();
            limits.Basic.Flags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(ExtendedLimits))))
            {
                var error = Error("设置进程组失败");
                job.Dispose();
                throw error;
            }
            return job;
        }

        private static IntPtr WorkerEnvironment(SafeFileHandle token, string pipe, string command, string directory)
        {
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (token == null)
            {
                foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
                    env[(string)item.Key] = (string)item.Value;
            }
            else
            {
                IntPtr block;
                if (!CreateEnvironmentBlock(out block, token, false)) throw Error("读取桌面用户环境失败");
                try
                {
                    IntPtr item = block;
                    while (Marshal.ReadInt16(item) != 0)
                    {
                        string entry = Marshal.PtrToStringUni(item);
                        int separator = entry.IndexOf('=', 1);
                        if (separator > 0) env[entry.Substring(0, separator)] = entry.Substring(separator + 1);
                        item = IntPtr.Add(item, (entry.Length + 1) * 2);
                    }
                }
                finally { DestroyEnvironmentBlock(block); }
            }
            env[PipeVariable] = pipe;
            env[CommandVariable] = command;
            env[DirectoryVariable] = directory;
            env["FORCE_COLOR"] = env["CLICOLOR_FORCE"] = env["PYTHONUNBUFFERED"] = "1";
            env["TERM"] = "xterm-256color";
            var text = new StringBuilder();
            foreach (var pair in env) text.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
            return Marshal.StringToHGlobalUni(text.ToString()); // The marshaler adds the second NUL.
        }

        internal static SafeFileHandle Launch(SafeFileHandle job, SafeFileHandle token, string exe,
            string pipe, string command, string directory, out uint pid)
        {
            if (command.IndexOf('\0') >= 0) throw new ArgumentException("命令不能包含 NUL 字符。");
            IntPtr environment = WorkerEnvironment(token, pipe, command, directory);
            ProcessInfo info;
            var startup = NewStartupInfo();
            var args = new StringBuilder("\"" + exe + "\" " + WorkerArgument);
            try
            {
                uint flags = Suspended | UnicodeEnvironment | NoWindow;
                string baseDirectory = Path.GetDirectoryName(exe);
                bool started = token == null
                    ? CreateProcessW(exe, args, IntPtr.Zero, IntPtr.Zero, false, flags, environment, baseDirectory, ref startup, out info)
                    : CreateProcessWithTokenW(token, 0, exe, args, flags, environment, Environment.SystemDirectory, ref startup, out info);
                if (!started) throw Error(token == null ? "启动管理员任务失败" : "启动普通用户任务失败");
            }
            finally { Marshal.FreeHGlobal(environment); }
            var process = new SafeFileHandle(info.Process, true);
            using (var thread = new SafeFileHandle(info.Thread, true))
            {
                try
                {
                    if (!AssignProcessToJobObject(job, process)) throw Error("加入进程组失败");
                    if (ResumeThread(thread) == uint.MaxValue) throw Error("恢复任务进程失败");
                    pid = info.ProcessId;
                    return process;
                }
                catch
                {
                    TerminateProcess(process, 1);
                    process.Dispose();
                    throw;
                }
            }
        }

        private static StartupInfo NewStartupInfo()
        {
            return new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)), Flags = 1, Show = 0 };
        }

        internal static int Worker()
        {
            string name = Environment.GetEnvironmentVariable(PipeVariable);
            string command = Environment.GetEnvironmentVariable(CommandVariable);
            string directory = Environment.GetEnvironmentVariable(DirectoryVariable);
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(command) || string.IsNullOrEmpty(directory)) return 1;
            Environment.SetEnvironmentVariable(PipeVariable, null);
            Environment.SetEnvironmentVariable(CommandVariable, null);
            Environment.SetEnvironmentVariable(DirectoryVariable, null);
            ProcessInfo info;
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.None,
                TokenImpersonationLevel.Identification, HandleInheritability.Inheritable))
            {
                pipe.Connect(8000);
                try
                {
                    var attributes = new SecurityAttributes { Size = Marshal.SizeOf(typeof(SecurityAttributes)), Inherit = true };
                    using (var input = CreateFile("NUL", 0x80000000, 3, ref attributes, 3, 0, IntPtr.Zero))
                    {
                        if (input.IsInvalid) throw Error("打开空输入流失败");
                        var startup = NewStartupInfo();
                        startup.Flags |= 0x100; // STARTF_USESTDHANDLES
                        startup.Input = input.DangerousGetHandle();
                        startup.Output = startup.Error = pipe.SafePipeHandle.DangerousGetHandle();
                        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                        var args = new StringBuilder("\"" + cmd + "\" /d /s /c \"" + command + "\"");
                        if (!CreateProcessW(cmd, args, IntPtr.Zero, IntPtr.Zero, true, NoWindow,
                            IntPtr.Zero, directory, ref startup, out info)) throw Error("执行命令失败");
                    }
                }
                catch (Exception ex)
                {
                    byte[] text = Encoding.UTF8.GetBytes("执行失败：" + ex.Message + Environment.NewLine);
                    pipe.Write(text, 0, text.Length);
                    return 1;
                }
            }
            using (var thread = new SafeFileHandle(info.Thread, true)) { }
            using (var process = new SafeFileHandle(info.Process, true))
            {
                if (WaitForSingleObject(process, uint.MaxValue) != 0) return 1;
                return ExitCode(process) ?? 1;
            }
        }

        internal static int? ExitCode(SafeFileHandle process)
        {
            uint wait = WaitForSingleObject(process, 0);
            if (wait == 258) return null;
            uint code;
            if (wait != 0 || !GetExitCodeProcess(process, out code)) throw Error("读取进程退出码失败");
            return unchecked((int)code);
        }

        internal static Accounting GetAccounting(SafeFileHandle job)
        {
            Accounting data;
            if (!QueryInformationJobObject(job, 1, out data, Marshal.SizeOf(typeof(Accounting)), IntPtr.Zero))
                throw Error("读取进程组状态失败");
            return data;
        }

        internal static IEnumerable<int> GetProcessIds(SafeFileHandle job)
        {
            for (int capacity = 16; capacity <= 4096; capacity *= 2)
            {
                int length = 8 + capacity * IntPtr.Size;
                IntPtr data = Marshal.AllocHGlobal(length);
                try
                {
                    if (!QueryJobProcesses(job, 3, data, length, IntPtr.Zero))
                    {
                        if (Marshal.GetLastWin32Error() == 234) continue;
                        throw Error("读取进程组成员失败");
                    }
                    var result = new List<int>();
                    for (int i = 0, count = Marshal.ReadInt32(data, 4); i < count; i++)
                        result.Add((int)Marshal.ReadIntPtr(data, 8 + i * IntPtr.Size).ToInt64());
                    return result;
                }
                finally { Marshal.FreeHGlobal(data); }
            }
            return new int[0];
        }

        internal static void Stop(SafeFileHandle job)
        {
            if (GetAccounting(job).ActiveProcesses == 0) return;
            if (!TerminateJobObject(job, 1)) throw Error("停止进程组失败");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (GetAccounting(job).ActiveProcesses != 0)
            {
                if (timer.ElapsedMilliseconds > 4000) throw new TimeoutException("等待任务退出超时。");
                System.Threading.Thread.Sleep(20);
            }
        }
    }
}
