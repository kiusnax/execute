using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace CmdMultiTask
{
    [DataContract]
    internal sealed class TaskConfig
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "command")] public string Command;
        [DataMember(Name = "working_dir")] public string Directory;
        [DataMember(Name = "web_url")] public string WebUrl;
        [DataMember(Name = "run_as")] public string RunAs;
        [DataMember(Name = "auto_start_task")] public bool AutoStart;

        [OnDeserializing]
        private void SetLegacyDefaults(StreamingContext context) { RunAs = "admin"; }

        internal static TaskConfig NewTask()
        {
            return new TaskConfig { Name = "", Command = "", Directory = ".", WebUrl = "", RunAs = "user" };
        }
        internal string Identity { get { return RunAs == "admin" ? "管理员" : "当前普通用户"; } }
        internal TaskConfig Copy() { return (TaskConfig)MemberwiseClone(); }
        internal string ResolveDirectory(string baseDirectory)
        {
            return Path.GetFullPath(Path.Combine(baseDirectory, Directory));
        }
    }

    [DataContract]
    internal sealed class AppConfig
    {
        [DataMember(Name = "auto_start_app")] public bool AutoStart;
        [DataMember(Name = "commands", IsRequired = true)] public List<TaskConfig> Tasks;

        internal static AppConfig Empty() { return new AppConfig { Tasks = new List<TaskConfig>() }; }
        internal static AppConfig Read(string path)
        {
            if (!File.Exists(path)) return Empty();
            AppConfig config;
            using (var stream = File.OpenRead(path))
                config = (AppConfig)new DataContractJsonSerializer(typeof(AppConfig)).ReadObject(stream);
            if (config == null || config.Tasks == null) throw new InvalidDataException("commands 必须是任务列表。");
            for (int i = 0; i < config.Tasks.Count; i++)
            {
                var task = config.Tasks[i];
                if (task == null || string.IsNullOrWhiteSpace(task.Name) || string.IsNullOrWhiteSpace(task.Command))
                    throw new InvalidDataException("第 " + (i + 1) + " 个任务缺少名称或命令。");
                if (string.IsNullOrWhiteSpace(task.Directory)) task.Directory = ".";
                if (task.WebUrl == null) task.WebUrl = "";
                if (task.RunAs != "user" && task.RunAs != "admin")
                    throw new InvalidDataException("第 " + (i + 1) + " 个任务的运行身份无效。");
            }
            return config;
        }

        internal void Write(string path)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    using (var json = JsonReaderWriterFactory.CreateJsonWriter(stream, new UTF8Encoding(false), false, true, "  "))
                        new DataContractJsonSerializer(typeof(AppConfig)).WriteObject(json, this);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
