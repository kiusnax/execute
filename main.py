import os
import json
import sys
import subprocess
import threading
import tkinter as tk
from tkinter import ttk, messagebox, scrolledtext
import pystray
from PIL import Image, ImageDraw
import winreg
import ctypes
import psutil
from datetime import datetime

# 获取当前文件目录


def get_resource_path(relative_path):
    """ 获取资源绝对路径，兼容脚本运行和 PyInstaller 打包 """
    if hasattr(sys, '_MEIPASS'):
        return os.path.join(sys._MEIPASS, relative_path)
    return os.path.join(WORK_DIR, relative_path)


def get_work_dir():
    if getattr(sys, 'frozen', False):
        return os.path.dirname(os.path.abspath(sys.executable))
    return os.path.dirname(os.path.abspath(__file__))


WORK_DIR = get_work_dir()
CONFIG_FILE = os.path.join(WORK_DIR, "config.json")
ICON_FILE = get_resource_path("icon.ico")
# 默认配置
DEFAULT_CONFIG = {
    "auto_start_app": False,
    "commands": [
        # {"name": "Nginx", "command": "nginx -g 'daemon off;'", "working_dir": ".", "auto_start_task": False},
        {"name": "Python Server", "command": "python -m http.server 8080",
            "working_dir": ".", "auto_start_task": False}
    ]
}


def is_admin():
    try:
        return ctypes.windll.shell32.IsUserAnAdmin()
    except:
        return False


def run_as_admin():
    params = " ".join([f'"{arg}"' for arg in sys.argv])
    ctypes.windll.shell32.ShellExecuteW(
        None, "runas", sys.executable, params, None, 1)
    sys.exit()


class CommandProcess:
    """管理单个外部命令进程"""

    def __init__(self, name, command, working_dir, log_callback):
        self.name = name
        self.command = command
        self.working_dir = working_dir
        self.log_callback = log_callback
        self.process = None
        self.start_time = None

    def get_stats(self):
        """获取当前进程及其子进程的 CPU 和内存占用"""
        if not self.process or self.process.poll() is not None:
            return None

        try:
            p = psutil.Process(self.process.pid)
            # 获取所有子进程，计算进程树总和
            total_mem = p.memory_info().rss
            # 首次调用 cpu_percent(interval=None) 返回 0.0，需要在循环中持续调用
            total_cpu = p.cpu_percent(interval=None)

            for child in p.children(recursive=True):
                try:
                    total_mem += child.memory_info().rss
                    total_cpu += child.cpu_percent(interval=None)
                except (psutil.NoSuchProcess, psutil.AccessDenied):
                    continue

            uptime = datetime.now() - self.start_time
            uptime_str = str(uptime).split(".")[0]  # 去掉微秒

            return {
                "cpu": f"{total_cpu:.1f}%",
                "mem": f"{total_mem / (1024*1024):.1f} MB",
                "uptime": uptime_str,
                "start": self.start_time.strftime("%H:%M:%S")
            }
        except (psutil.NoSuchProcess, psutil.AccessDenied):
            return None

    def start(self):
        if self.process and self.process.poll() is None:
            return False

        try:
            self.start_time = datetime.now()
            # 彻底隐藏黑窗口的配置
            si = subprocess.STARTUPINFO()
            si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            si.wShowWindow = subprocess.SW_HIDE

            self.process = subprocess.Popen(
                self.command,
                shell=True,
                cwd=self.working_dir,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                stdin=subprocess.PIPE,
                text=True,
                bufsize=1,
                startupinfo=si,
                creationflags=subprocess.CREATE_NO_WINDOW
            )

            threading.Thread(target=self._read_logs, daemon=True).start()
            return True
        except Exception as e:
            self.log_callback(f"启动失败: {str(e)}\n")
            return False

    def stop(self):
        if self.process:
            # 停止时也要隐藏 taskkill 窗口
            subprocess.run(
                f"taskkill /F /T /PID {self.process.pid}",
                shell=True,
                capture_output=True,
                creationflags=subprocess.CREATE_NO_WINDOW
            )
            self.process = None
            self.log_callback("--- 进程已停止 ---\n")

    def _read_logs(self):
        try:
            for line in iter(self.process.stdout.readline, ""):
                if line:
                    self.log_callback(line)
            self.process.stdout.close()
        except:
            pass


class App(tk.Tk):
    def __init__(self, config):
        super().__init__()
        title_prefix = "[管理员] " if is_admin() else ""
        self.title(f"{title_prefix}CMD 多任务管理器")
        self.geometry("800x600")

        # 设置窗口图标
        if os.path.exists(ICON_FILE):
            try:
                self.iconbitmap(ICON_FILE)
            except:
                pass

        # 如果带有 --minimized 参数，则初始不显示窗口
        if "--minimized" in sys.argv:
            self.withdraw()
        else:
            self.center_window(self)

        self.config_data = config
        self.processes = []
        self.tab_data = []

        self.protocol("WM_DELETE_WINDOW", self.hide_window)
        self._setup_ui()
        self._create_tray_icon()

        # 软件启动后，自动运行标记了 auto_start_task 的任务
        self.after(500, self._auto_run_tasks)
        # 开启统计信息更新循环
        self.after(1000, self._update_stats_loop)

    def _update_stats_loop(self):
        """定时刷新所有运行中任务的资源占用信息"""
        for data in self.tab_data:
            stats = data["process"].get_stats()
            label = data["stats_label"]
            if stats:
                text = f"运行中 | 启动: {stats['start']} | 时长: {stats['uptime']} | CPU: {stats['cpu']} | 内存: {stats['mem']}"
                label.config(text=text, foreground="#00aa00")
            else:
                label.config(text="未运行", foreground="gray")

        # 每 2 秒更新一次
        self.after(2000, self._update_stats_loop)

    def center_window(self, target, width=None, height=None):
        """将窗口居中于屏幕或父窗口"""
        target.update_idletasks()
        w = width or target.winfo_width()
        h = height or target.winfo_height()

        # 如果是顶层窗口且有父窗口，则相对于父窗口居中
        if isinstance(target, tk.Toplevel):
            parent = self
            x = parent.winfo_x() + (parent.winfo_width() // 2) - (w // 2)
            y = parent.winfo_y() + (parent.winfo_height() // 2) - (h // 2)
        else:
            # 相对于屏幕居中
            x = (target.winfo_screenwidth() // 2) - (w // 2)
            y = (target.winfo_screenheight() // 2) - (h // 2)

        target.geometry(f'{w}x{h}+{x}+{y}')

    def _setup_ui(self):
        menubar = tk.Menu(self)
        self.config(menu=menubar)

        task_menu = tk.Menu(menubar, tearoff=0)
        menubar.add_cascade(label="任务管理", menu=task_menu)
        task_menu.add_command(label="添加新任务", command=self.show_add_dialog)
        task_menu.add_command(label="编辑当前任务", command=self.show_edit_dialog)
        task_menu.add_command(label="删除当前任务", command=self.delete_current_tab)

        setting_menu = tk.Menu(menubar, tearoff=0)
        menubar.add_cascade(label="系统设置", menu=setting_menu)
        setting_menu.add_command(
            label="开机自启 (切换)", command=self.toggle_autostart_app)
        setting_menu.add_separator()
        setting_menu.add_command(label="彻底退出", command=self.quit_app)

        self.notebook = ttk.Notebook(self)
        self.notebook.pack(expand=True, fill="both", padx=10, pady=10)

        for cmd_info in self.config_data["commands"]:
            self.add_command_tab(cmd_info)

    def add_command_tab(self, cmd_info):
        frame = ttk.Frame(self.notebook)
        self.notebook.add(frame, text=cmd_info["name"])

        # 统计信息栏
        stats_frame = ttk.Frame(frame)
        stats_frame.pack(fill="x", padx=10, pady=(5, 0))
        stats_label = ttk.Label(
            stats_frame, text="等待启动...", font=("Consolas", 9, "bold"))
        stats_label.pack(side="left")

        # 控制栏
        ctrl_frame = ttk.Frame(frame)
        ctrl_frame.pack(fill="x", padx=5, pady=5)

        log_area = scrolledtext.ScrolledText(
            frame, wrap=tk.WORD, bg="black", fg="white", font=("Consolas", 10))
        log_area.pack(expand=True, fill="both", padx=5, pady=5)

        def log_write(text):
            if self.winfo_exists():
                log_area.insert(tk.END, text)
                log_area.see(tk.END)

        p = CommandProcess(cmd_info["name"], cmd_info["command"], cmd_info.get(
            "working_dir", "."), log_write)
        self.processes.append(p)
        self.tab_data.append({
            "process": p,
            "log_area": log_area,
            "config": cmd_info,
            "stats_label": stats_label
        })

        ttk.Button(ctrl_frame, text="启动", command=p.start).pack(
            side="left", padx=5)
        ttk.Button(ctrl_frame, text="停止", command=p.stop).pack(
            side="left", padx=5)
        ttk.Button(ctrl_frame, text="重启", command=lambda: (
            p.stop(), p.start())).pack(side="left", padx=5)
        ttk.Button(ctrl_frame, text="清空日志", command=lambda: log_area.delete(
            1.0, tk.END)).pack(side="left", padx=5)

        auto_label = " (自动启动)" if cmd_info.get("auto_start_task") else ""
        ttk.Label(ctrl_frame, text=f"命令: {cmd_info['command']}{auto_label}", foreground="gray").pack(
            side="right", padx=10)

    def _auto_run_tasks(self):
        for data in self.tab_data:
            if data["config"].get("auto_start_task"):
                data["process"].start()

    def show_add_dialog(self):
        self._edit_dialog("添加任务", {"name": "新任务", "command": "",
                          "working_dir": ".", "auto_start_task": False}, is_new=True)

    def show_edit_dialog(self):
        idx = self.notebook.index("current")
        if idx < 0:
            return
        self._edit_dialog(
            "编辑任务", self.config_data["commands"][idx], is_new=False, index=idx)

    def _edit_dialog(self, title, initial_data, is_new=True, index=None):
        dialog = tk.Toplevel(self)
        dialog.title(title)
        dialog.geometry("450x300")
        dialog.transient(self)
        dialog.grab_set()
        self.center_window(dialog, 450, 300)

        # 布局
        row = 0
        ttk.Label(dialog, text="任务名称:").grid(
            row=row, column=0, padx=10, pady=10, sticky="e")
        name_ent = ttk.Entry(dialog, width=40)
        name_ent.insert(0, initial_data["name"])
        name_ent.grid(row=row, column=1, padx=10, pady=10)

        row += 1
        ttk.Label(dialog, text="执行命令:").grid(
            row=row, column=0, padx=10, pady=10, sticky="e")
        cmd_ent = ttk.Entry(dialog, width=40)
        cmd_ent.insert(0, initial_data["command"])
        cmd_ent.grid(row=row, column=1, padx=10, pady=10)

        row += 1
        ttk.Label(dialog, text="工作目录:").grid(
            row=row, column=0, padx=10, pady=10, sticky="e")
        dir_ent = ttk.Entry(dialog, width=40)
        dir_ent.insert(0, initial_data.get("working_dir", "."))
        dir_ent.grid(row=row, column=1, padx=10, pady=10)

        row += 1
        auto_var = tk.BooleanVar(
            value=initial_data.get("auto_start_task", False))
        ttk.Checkbutton(dialog, text="启动软件后自动运行该任务", variable=auto_var).grid(
            row=row, column=1, padx=10, pady=5, sticky="w")

        def save():
            new_data = {
                "name": name_ent.get(),
                "command": cmd_ent.get(),
                "working_dir": dir_ent.get(),
                "auto_start_task": auto_var.get()
            }
            if not new_data["name"] or not new_data["command"]:
                messagebox.showwarning("错误", "名称和命令不能为空", parent=dialog)
                return

            if is_new:
                self.config_data["commands"].append(new_data)
                self.add_command_tab(new_data)
            else:
                self.config_data["commands"][index] = new_data
                self.notebook.tab(index, text=new_data["name"])
                p = self.processes[index]
                p.name = new_data["name"]
                p.command = new_data["command"]
                p.working_dir = new_data["working_dir"]
                self.tab_data[index]["config"] = new_data

            self.save_config()
            dialog.destroy()
            if not is_new:
                messagebox.showinfo("提示", "配置已更新，部分修改可能需要重启任务生效。")

        row += 1
        ttk.Button(dialog, text="保存配置", command=save).grid(
            row=row, column=0, columnspan=2, pady=20)

    def delete_current_tab(self):
        idx = self.notebook.index("current")
        if idx < 0:
            return
        if messagebox.askyesno("确认删除", f"确定要删除任务 '{self.tab_data[idx]['process'].name}' 吗？"):
            self.processes[idx].stop()
            self.processes.pop(idx)
            self.tab_data.pop(idx)
            self.config_data["commands"].pop(idx)
            self.notebook.forget(idx)
            self.save_config()

    def toggle_autostart_app(self):
        key_path = r"Software\Microsoft\Windows\CurrentVersion\Run"
        app_name = "CmdMultiTask"
        # 增加 --minimized 参数
        app_path = f'"{os.path.abspath(sys.argv[0])}" --minimized'

        try:
            key = winreg.OpenKey(winreg.HKEY_CURRENT_USER,
                                 key_path, 0, winreg.KEY_SET_VALUE)
            if self.config_data.get("auto_start_app", False):
                winreg.DeleteValue(key, app_name)
                self.config_data["auto_start_app"] = False
                messagebox.showinfo("提示", "已关闭开机自启")
            else:
                winreg.SetValueEx(key, app_name, 0, winreg.REG_SZ, app_path)
                self.config_data["auto_start_app"] = True
                messagebox.showinfo("提示", "已开启开机自启")
            winreg.CloseKey(key)
            self.save_config()
        except Exception as e:
            messagebox.showerror("错误", f"设置失败: {e}")

    def save_config(self):
        with open(CONFIG_FILE, "w", encoding="utf-8") as f:
            json.dump(self.config_data, f, indent=4)

    def hide_window(self):
        self.withdraw()

    def show_window(self):
        self.deiconify()
        self.lift()
        self.focus_force()

    def _create_tray_icon(self):
        if os.path.exists(ICON_FILE):
            image = Image.open(ICON_FILE)
        else:
            image = Image.new('RGB', (64, 64), color=(73, 109, 137))
            d = ImageDraw.Draw(image)
            d.rectangle([16, 16, 48, 48], fill=(255, 255, 255))

        menu = pystray.Menu(
            pystray.MenuItem("打开主界面", self.show_window, default=True),
            pystray.MenuItem("退出程序", self.quit_app)
        )
        self.tray_icon = pystray.Icon("CmdManager", image, "命令管理器", menu)
        threading.Thread(target=self.tray_icon.run, daemon=True).start()

    def quit_app(self):
        if messagebox.askokcancel("退出确认", "确定退出吗？所有后台任务将被终止。"):
            for p in self.processes:
                p.stop()
            if hasattr(self, 'tray_icon'):
                self.tray_icon.stop()
            self.destroy()
            sys.exit(0)


# 全局变量保存 Mutex 句柄，防止被垃圾回收
_instance_mutex = None


def check_single_instance():
    global _instance_mutex
    # 使用唯一的 Mutex 名称
    mutex_name = "Global\\CmdMultiTask_SingleInstance_Mutex"
    kernel32 = ctypes.windll.kernel32
    # 创建命名互斥体
    _instance_mutex = kernel32.CreateMutexW(None, False, mutex_name)
    # 如果互斥体已存在，说明已有实例在运行
    if kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
        ctypes.windll.user32.MessageBoxW(
            0, "程序已经在运行中，请检查系统托盘。", "提示", 0x40 | 0x1)
        sys.exit(0)


def load_config():
    if os.path.exists(CONFIG_FILE):
        with open(CONFIG_FILE, "r", encoding="utf-8") as f:
            return json.load(f)
    return DEFAULT_CONFIG


if __name__ == "__main__":
    # 1. 优先检查多实例限制，防止重复弹出 UAC 或启动
    check_single_instance()

    # 2. 检查管理员权限
    if not is_admin():
        run_as_admin()

    # 3. 加载配置并启动应用
    config = load_config()
    app = App(config)
    app.mainloop()
