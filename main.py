import os
import re
import json
import sys
import subprocess
import threading
import time
import winreg
import ctypes
import webbrowser
import psutil
from datetime import datetime

import tkinter as tk
from tkinter import ttk, messagebox, scrolledtext, filedialog
import pystray
from PIL import Image, ImageDraw, ImageTk

# ================= 基础路径与环境配置 =================

def get_work_dir():
    """获取工作目录，兼容脚本运行和 PyInstaller 打包"""
    if getattr(sys, 'frozen', False):
        return os.path.dirname(os.path.abspath(sys.executable))
    return os.path.dirname(os.path.abspath(__file__))


WORK_DIR = get_work_dir()
CONFIG_FILE = os.path.join(WORK_DIR, "config.json")
MAX_LOG_LINES = 2500  # 单个任务日志最大保留行数，防止内存溢出


def get_resource_path(relative_path):
    """获取资源绝对路径，兼容脚本运行和 PyInstaller 打包"""
    if hasattr(sys, '_MEIPASS'):
        return os.path.join(sys._MEIPASS, relative_path)
    return os.path.join(WORK_DIR, relative_path)


ICON_FILE = get_resource_path("icon.ico")

DEFAULT_CONFIG = {
    "auto_start_app": False,
    "commands": [
        {
            "name": "Python Server",
            "command": "python -m http.server 8080",
            "working_dir": ".",
            "web_url": "http://127.0.0.1:8080",
            "auto_start_task": False
        }
    ]
}

# ================= Windows 主题与动态图标生成 =================

def is_system_light_theme():
    """检测 Windows 任务栏/系统当前是否为浅色模式 (Light Theme)
    - True: 浅色任务栏 (需使用黑色图标)
    - False: 深色任务栏 (需使用白色图标)
    """
    try:
        key = winreg.OpenKey(
            winreg.HKEY_CURRENT_USER,
            r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"
        )
        value, _ = winreg.QueryValueEx(key, "SystemUsesLightTheme")
        winreg.CloseKey(key)
        return value == 1
    except Exception:
        # 无法读取时，Windows 默认多数为深色任务栏
        return False


def create_tray_image(is_light_theme=None):
    """动态生成适配 Windows 任务栏明暗主题的高清剪影托盘图标 (64x64):
    - 浅色任务栏 (is_light_theme=True): 深黑外框 (#191919) + 科技蓝
    - 深色任务栏 (is_light_theme=False): 纯白外框 (#ffffff) + 霓虹青
    """
    if is_light_theme is None:
        is_light_theme = is_system_light_theme()

    scale = 4
    canvas_size = 64 * scale
    img = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)

    fg_color = (25, 25, 25, 255) if is_light_theme else (255, 255, 255, 255)
    accent_color = (0, 120, 215, 255) if is_light_theme else (0, 242, 254, 255)

    # 1. 终端外框 (圆角矩形)
    border_w = 4 * scale
    radius = 12 * scale
    draw.rounded_rectangle(
        [6 * scale, 10 * scale, 58 * scale, 54 * scale],
        radius=radius,
        outline=fg_color,
        width=border_w
    )

    # 2. 命令行提示符 >
    draw.line(
        [(17 * scale, 22 * scale), (27 * scale, 32 * scale), (17 * scale, 42 * scale)],
        fill=accent_color,
        width=4 * scale,
        joint="curve"
    )

    # 3. 下划线光标 _
    draw.line(
        [(32 * scale, 42 * scale), (47 * scale, 42 * scale)],
        fill=fg_color,
        width=4 * scale
    )

    # 降采样抗锯齿为 64x64 托盘高清图标
    return img.resize((64, 64), Image.Resampling.LANCZOS)


def create_circle_icon(fill_color, outline_color=None, size=12):
    """使用 PIL 生成高质量抗锯齿的彩色圆形图标 (解决 Windows GDI 无法渲染 Emoji 颜色的问题)"""
    scale = 4
    canvas_size = size * scale
    img = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    padding = 2 * scale
    draw.ellipse(
        [padding, padding, canvas_size - padding, canvas_size - padding],
        fill=fill_color,
        outline=outline_color or fill_color,
        width=scale
    )
    img = img.resize((size, size), Image.Resampling.LANCZOS)
    return ImageTk.PhotoImage(img)


# ================= ANSI 终端颜色解析支持 =================

# ANSI 16 色与高亮色映射表 (针对暗黑模式优化)
ANSI_COLOR_MAP = {
    # 标准前景色 (30-37)
    "30": "#4f5666",  # 黑色/深灰
    "31": "#e06c75",  # 红色
    "32": "#98c379",  # 绿色
    "33": "#e5c07b",  # 黄色
    "34": "#61afef",  # 蓝色
    "35": "#c678dd",  # 洋红/紫色
    "36": "#56b6c2",  # 青色
    "37": "#abb2bf",  # 白色/浅灰
    # 高亮前景色 (90-97)
    "90": "#7f848e",  # 亮黑/灰色
    "91": "#ff7b72",  # 亮红
    "92": "#7ee787",  # 亮绿
    "93": "#f2cc60",  # 亮黄
    "94": "#79c0ff",  # 亮蓝
    "95": "#d2a8ff",  # 亮紫
    "96": "#56d4dd",  # 亮青
    "97": "#ffffff",  # 亮白
}

# 匹配 ANSI 转义序列正则 (如 \x1b[32m, \033[1;31m, \x1b[0m 等)
ANSI_REGEX = re.compile(r'\x1b\[([0-9;]*)m')


def setup_ansi_tags(text_widget: tk.Text):
    """为 Text 控件预注册所有 ANSI 颜色和样式标签"""
    for code, color in ANSI_COLOR_MAP.items():
        text_widget.tag_config(f"ansi_{code}", foreground=color)
        text_widget.tag_config(
            f"ansi_bold_{code}",
            foreground=color,
            font=("Consolas", 10, "bold")
        )
    text_widget.tag_config("ansi_bold", font=("Consolas", 10, "bold"))


def insert_ansi_text(text_widget: tk.Text, raw_text: str):
    """解析带有 ANSI 转义序列的文本并带样式分段插入到 Text 控件"""
    if not raw_text:
        return

    current_color_code = None
    is_bold = False
    last_idx = 0

    for match in ANSI_REGEX.finditer(raw_text):
        # 1. 插入上一个匹配与当前匹配之间的纯文本片段
        text_chunk = raw_text[last_idx:match.start()]
        if text_chunk:
            tags = []
            if current_color_code and is_bold:
                tags.append(f"ansi_bold_{current_color_code}")
            elif current_color_code:
                tags.append(f"ansi_{current_color_code}")
            elif is_bold:
                tags.append("ansi_bold")

            text_widget.insert(tk.END, text_chunk, tuple(tags) if tags else None)

        # 2. 解析 ANSI 控制码指令
        codes = match.group(1).split(';') if match.group(1) else ['0']
        for code in codes:
            code = code.strip()
            if code in ('0', ''):  # 恢复默认
                current_color_code = None
                is_bold = False
            elif code == '1':      # 加粗/高亮
                is_bold = True
            elif code in ANSI_COLOR_MAP:
                current_color_code = code

        last_idx = match.end()

    # 3. 插入尾部剩余文本片段
    remaining_chunk = raw_text[last_idx:]
    if remaining_chunk:
        tags = []
        if current_color_code and is_bold:
            tags.append(f"ansi_bold_{current_color_code}")
        elif current_color_code:
            tags.append(f"ansi_{current_color_code}")
        elif is_bold:
            tags.append("ansi_bold")
        text_widget.insert(tk.END, remaining_chunk, tuple(tags) if tags else None)


# ================= 系统工具函数 =================

def is_admin():
    """检查当前是否以管理员身份运行"""
    try:
        return ctypes.windll.shell32.IsUserAnAdmin() != 0
    except Exception:
        return False


def run_as_admin():
    """提升管理员权限重新运行"""
    params = " ".join([f'"{arg}"' for arg in sys.argv])
    ctypes.windll.shell32.ShellExecuteW(
        None, "runas", sys.executable, params, None, 1
    )
    sys.exit(0)


def safe_decode(raw_bytes):
    """智能容错多编码解码器，优先 UTF-8，回退 GBK / ANSI"""
    if not raw_bytes:
        return ""
    for enc in ("utf-8", "gbk", "cp936", "ansi"):
        try:
            return raw_bytes.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw_bytes.decode("utf-8", errors="replace")


def atomic_save_config(filepath, config_data):
    """原子化写入配置文件，防止断电或崩溃导致 json 损坏"""
    temp_file = f"{filepath}.tmp"
    with open(temp_file, "w", encoding="utf-8") as f:
        json.dump(config_data, f, indent=4, ensure_ascii=False)
    os.replace(temp_file, filepath)


def load_config():
    """加载配置并校验结构完整性"""
    if os.path.exists(CONFIG_FILE):
        try:
            with open(CONFIG_FILE, "r", encoding="utf-8") as f:
                data = json.load(f)
                if isinstance(data, dict) and "commands" in data:
                    return data
        except Exception:
            pass
    return DEFAULT_CONFIG


# ================= 进程管理核心类 =================

class CommandProcess:
    """管理单个外部命令进程的生命周期与监控"""

    def __init__(self, name, command, working_dir, log_callback):
        self.name = name
        self.command = command
        self.working_dir = working_dir
        self.log_callback = log_callback
        self.process = None
        self.start_time = None
        self._is_stopping = False
        self.status = "stopped"  # "stopped" (未启动/已停止), "running" (运行中), "failed" (启动失败/异常退出)
        self.error_msg = ""

    def is_running(self):
        """检查进程是否处于运行中"""
        return self.process is not None and self.process.poll() is None

    def get_stats(self):
        """获取当前进程及其子进程的 CPU、内存占用及运行时间"""
        if not self.is_running() or not self.start_time:
            return None

        try:
            p = psutil.Process(self.process.pid)
            total_mem = p.memory_info().rss
            total_cpu = p.cpu_percent(interval=None)

            # 遍历所有子孙进程求和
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
                "mem": f"{total_mem / (1024 * 1024):.1f} MB",
                "uptime": uptime_str,
                "start": self.start_time.strftime("%H:%M:%S")
            }
        except (psutil.NoSuchProcess, psutil.AccessDenied):
            return None

    def get_status_info(self):
        """获取当前任务的完整状态信息 (status_type, status_text, fg_color)"""
        if self.is_running() and self.start_time:
            stats = self.get_stats()
            if stats:
                desc = f"运行中 | 启动: {stats['start']} | 时长: {stats['uptime']} | CPU: {stats['cpu']} | 内存: {stats['mem']}"
            else:
                desc = "运行中"
            return "running", desc, "#28a745"

        if self.status == "failed":
            err = self.error_msg or "启动失败或异常退出"
            return "failed", err, "#dc3545"

        if self.error_msg:
            return "stopped", f"已停止 ({self.error_msg})", "#6c757d"
        return "stopped", "未启动", "#6c757d"

    def start(self):
        """启动任务命令"""
        if self.is_running():
            return False

        try:
            self._is_stopping = False
            self.start_time = datetime.now()

            # 确保工作目录有效
            cwd = self.working_dir
            if not os.path.isabs(cwd):
                cwd = os.path.abspath(os.path.join(WORK_DIR, cwd))
            if not os.path.exists(cwd):
                cwd = WORK_DIR

            # 注入环境变量强制启用终端彩色输出 (针对 Node, Go, Rust, Python 等 CLI)
            env = os.environ.copy()
            env["FORCE_COLOR"] = "1"
            env["CLICOLOR_FORCE"] = "1"
            env["PYTHONUNBUFFERED"] = "1"
            env["TERM"] = "xterm-256color"

            # 彻底隐藏控制台黑窗口
            si = subprocess.STARTUPINFO()
            si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            si.wShowWindow = subprocess.SW_HIDE

            self.process = subprocess.Popen(
                self.command,
                shell=True,
                cwd=cwd,
                env=env,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                stdin=subprocess.PIPE,
                bufsize=0,
                startupinfo=si,
                creationflags=subprocess.CREATE_NO_WINDOW
            )

            self.status = "running"
            self.error_msg = ""
            self.log_callback(f"\x1b[36m[{datetime.now().strftime('%H:%M:%S')}] 任务已启动 (PID: {self.process.pid})\x1b[0m\n")
            threading.Thread(target=self._read_logs, daemon=True).start()
            return True
        except Exception as e:
            self.status = "failed"
            self.error_msg = f"启动失败: {str(e)}"
            self.log_callback(f"\x1b[31m启动失败: {str(e)}\x1b[0m\n")
            self.process = None
            return False

    def stop(self):
        """彻底终止进程树并安全释放资源"""
        if self.process:
            self._is_stopping = True
            pid = self.process.pid
            try:
                # 递归强行杀掉子进程树
                subprocess.run(
                    f"taskkill /F /T /PID {pid}",
                    shell=True,
                    capture_output=True,
                    creationflags=subprocess.CREATE_NO_WINDOW
                )
                self.process.wait(timeout=1.5)
            except Exception:
                pass
            finally:
                self.process = None
                self.start_time = None
                self.status = "stopped"
                self.error_msg = ""
                self.log_callback(f"\x1b[33m[{datetime.now().strftime('%H:%M:%S')}] --- 任务已停止 ---\x1b[0m\n")

    def restart(self):
        """安全重启：先停止并等待释放，再重新启动"""
        self.stop()
        time.sleep(0.3)
        return self.start()

    def _read_logs(self):
        """在后台守护线程中读取输出流，使用二进制流和智能解码保证绝对稳定"""
        try:
            if not self.process or not self.process.stdout:
                return
            for raw_line in iter(self.process.stdout.readline, b""):
                if not raw_line:
                    break
                text = safe_decode(raw_line)
                self.log_callback(text)
            self.process.stdout.close()
        except Exception:
            pass
        finally:
            if not self._is_stopping and self.process and self.process.poll() is not None:
                exit_code = self.process.poll()
                if exit_code != 0:
                    self.status = "failed"
                    self.error_msg = f"异常退出 (退出码: {exit_code})"
                else:
                    self.status = "stopped"
                    self.error_msg = f"已退出 (退出码: 0)"
                self.log_callback(f"\x1b[90m[{datetime.now().strftime('%H:%M:%S')}] 进程已退出 (退出码: {exit_code})\x1b[0m\n")


# ================= 主窗口与 UI 实现 =================

class App(tk.Tk):
    def __init__(self, config):
        super().__init__()
        title_prefix = "[管理员] " if is_admin() else ""
        self.title(f"{title_prefix}CMD 多任务管理器")
        self.geometry("880x640")
        self.minsize(720, 500)

        # 窗口图标 (主窗口与任务栏大图标)
        if os.path.exists(ICON_FILE):
            try:
                self.iconbitmap(ICON_FILE)
            except Exception:
                pass

        # 初始化高质量彩色圆形状态图标 (解决 Windows GDI 无法渲染 Emoji 颜色的问题)
        self.status_icons = {
            "running": create_circle_icon("#28a745", "#1e7e34", size=12),   # 鲜绿色
            "failed":  create_circle_icon("#dc3545", "#bd2130", size=12),   # 醒目红
            "stopped": create_circle_icon("#adb5bd", "#6c757d", size=12)    # 经典灰
        }

        # 记录当前任务栏明暗主题
        self.current_theme_is_light = is_system_light_theme()

        # 检查是否以最小化模式启动
        if "--minimized" in sys.argv:
            self.withdraw()
        else:
            self.center_window(self)

        self.config_data = config
        self.tab_data = []

        self.protocol("WM_DELETE_WINDOW", self.hide_window)
        self._setup_ui()
        self._create_tray_icon()

        # 延迟自启任务
        self.after(500, self._auto_run_tasks)
        # 定时刷新统计数据、状态及任务栏主题变化
        self.after(1000, self._update_stats_loop)

    def center_window(self, target, width=None, height=None):
        """窗口居中对齐"""
        target.update_idletasks()
        w = width or target.winfo_width()
        h = height or target.winfo_height()

        if isinstance(target, tk.Toplevel):
            parent = self
            x = parent.winfo_x() + (parent.winfo_width() // 2) - (w // 2)
            y = parent.winfo_y() + (parent.winfo_height() // 2) - (h // 2)
        else:
            x = (target.winfo_screenwidth() // 2) - (w // 2)
            y = (target.winfo_screenheight() // 2) - (h // 2)

        target.geometry(f'{w}x{h}+{x}+{y}')

    def copy_to_clipboard(self, text, btn=None):
        """复制文本至系统剪贴板并给出动态视觉反馈"""
        if not text:
            return
        self.clipboard_clear()
        self.clipboard_append(text)
        if btn:
            orig_text = btn.cget("text")
            btn.config(text="已复制 ✓")
            self.after(1200, lambda: btn.config(text=orig_text) if self.winfo_exists() else None)

    def open_directory(self, target_dir):
        """在 Windows 文件资源管理器中打开指定工作目录"""
        if not target_dir:
            return
        if not os.path.exists(target_dir):
            messagebox.showwarning("提示", f"该工作目录不存在:\n{target_dir}")
            return
        try:
            os.startfile(target_dir)
        except Exception as e:
            messagebox.showerror("错误", f"无法打开目录: {e}")

    def open_web_url(self, target_url):
        """在默认浏览器中打开指定 Web 网址"""
        url = (target_url or "").strip()
        if not url:
            messagebox.showinfo("提示", "当前任务未配置 Web 访问网址。")
            return
        if not (url.startswith("http://") or url.startswith("https://")):
            url = "http://" + url
        try:
            webbrowser.open(url)
        except Exception as e:
            messagebox.showerror("错误", f"无法打开浏览器: {e}")

    def _setup_ui(self):
        # 菜单栏
        menubar = tk.Menu(self)
        self.config(menu=menubar)

        task_menu = tk.Menu(menubar, tearoff=0)
        menubar.add_cascade(label="任务管理", menu=task_menu)
        task_menu.add_command(label="添加新任务", command=self.show_add_dialog)
        task_menu.add_command(label="编辑当前任务", command=self.show_edit_dialog)
        task_menu.add_command(label="删除当前任务", command=self.delete_current_tab)
        task_menu.add_separator()
        task_menu.add_command(label="全部启动", command=self.start_all)
        task_menu.add_command(label="全部停止", command=self.stop_all)
        task_menu.add_command(label="全部重启", command=self.restart_all)

        setting_menu = tk.Menu(menubar, tearoff=0)
        menubar.add_cascade(label="系统设置", menu=setting_menu)
        setting_menu.add_command(
            label="开机自启 (切换)", command=self.toggle_autostart_app)
        setting_menu.add_separator()
        setting_menu.add_command(label="彻底退出", command=self.quit_app)

        # 1. 顶部操作栏
        top_bar = ttk.Frame(self)
        top_bar.pack(fill="x", padx=10, pady=(8, 4))

        # 任务汇总统计徽标栏 (使用标准 Label 确保 Windows 下 100% 真实色彩生效)
        summary_frame = ttk.Frame(top_bar)
        summary_frame.pack(side="left", padx=(0, 12))

        tk.Label(summary_frame, text="任务总数:", font=("Segoe UI", 9)).pack(side="left")
        self.lbl_total = tk.Label(summary_frame, text="0", font=("Segoe UI", 10, "bold"), fg="#0066cc")
        self.lbl_total.pack(side="left", padx=(2, 6))

        tk.Label(summary_frame, text=" |  运行中:", font=("Segoe UI", 9)).pack(side="left")
        self.lbl_running = tk.Label(summary_frame, text="0", font=("Segoe UI", 10, "bold"), fg="#28a745")
        self.lbl_running.pack(side="left", padx=(2, 6))

        self.lbl_failed_sep = tk.Label(summary_frame, text=" |  异常:", font=("Segoe UI", 9))
        self.lbl_failed = tk.Label(summary_frame, text="0", font=("Segoe UI", 10, "bold"), fg="#dc3545")

        # 默认折叠的“批量操作”下拉菜单按钮
        batch_btn = ttk.Menubutton(top_bar, text="⚡ 批量操作 ▾")
        batch_menu = tk.Menu(batch_btn, tearoff=0)
        batch_menu.add_command(label="▶ 全部启动", command=self.start_all)
        batch_menu.add_command(label="⏹ 全部停止", command=self.stop_all)
        batch_menu.add_separator()
        batch_menu.add_command(label="🔄 全部重启", command=self.restart_all)
        batch_btn["menu"] = batch_menu
        batch_btn.pack(side="left", padx=5)

        # 右上角：“添加任务”按钮
        ttk.Button(top_bar, text="➕ 添加任务", command=self.show_add_dialog).pack(side="right")

        # 2. 底部任务详情栏 (显示完整运行命令和目录，支持复制与直接打开)
        bottom_frame = ttk.LabelFrame(self, text="当前任务详情", padding=(8, 6))
        bottom_frame.pack(side="bottom", fill="x", padx=10, pady=(2, 8))

        self.bottom_cmd_var = tk.StringVar()
        self.bottom_dir_var = tk.StringVar()

        # 第一行：完整命令展示与复制
        cmd_row = ttk.Frame(bottom_frame)
        cmd_row.pack(fill="x", pady=2)
        ttk.Label(cmd_row, text="执行命令:", width=9, anchor="e").pack(side="left", padx=(0, 4))
        cmd_entry = ttk.Entry(cmd_row, textvariable=self.bottom_cmd_var, state="readonly", font=("Consolas", 9))
        cmd_entry.pack(side="left", fill="x", expand=True, padx=(0, 6))
        cmd_copy_btn = ttk.Button(cmd_row, text="复制命令", width=10)
        cmd_copy_btn.config(command=lambda: self.copy_to_clipboard(self.bottom_cmd_var.get(), cmd_copy_btn))
        cmd_copy_btn.pack(side="right")

        # 第二行：工作目录展示与打开
        dir_row = ttk.Frame(bottom_frame)
        dir_row.pack(fill="x", pady=2)
        ttk.Label(dir_row, text="工作目录:", width=9, anchor="e").pack(side="left", padx=(0, 4))
        dir_entry = ttk.Entry(dir_row, textvariable=self.bottom_dir_var, state="readonly", font=("Consolas", 9))
        dir_entry.pack(side="left", fill="x", expand=True, padx=(0, 6))
        dir_open_btn = ttk.Button(dir_row, text="打开目录", width=10)
        dir_open_btn.config(command=lambda: self.open_directory(self.bottom_dir_var.get()))
        dir_open_btn.pack(side="right")

        # 3. 中间标签页容器
        self.notebook = ttk.Notebook(self)
        self.notebook.pack(expand=True, fill="both", padx=10, pady=(2, 4))
        self.notebook.bind("<<NotebookTabChanged>>", self._on_tab_changed)

        for cmd_info in self.config_data.get("commands", []):
            self.add_command_tab(cmd_info)

        self._update_summary()
        self._on_tab_changed()

    def _on_tab_changed(self, event=None):
        """当选中的标签页切换时，同步更新底部详情栏"""
        try:
            idx = self.notebook.index("current")
            if 0 <= idx < len(self.tab_data):
                cmd_data = self.tab_data[idx]["config"]
                cmd = cmd_data.get("command", "")
                wdir = cmd_data.get("working_dir", ".")
                if not os.path.isabs(wdir):
                    abs_dir = os.path.abspath(os.path.join(WORK_DIR, wdir))
                else:
                    abs_dir = wdir
                self.bottom_cmd_var.set(cmd)
                self.bottom_dir_var.set(abs_dir)
            else:
                self.bottom_cmd_var.set("")
                self.bottom_dir_var.set("")
        except Exception:
            self.bottom_cmd_var.set("")
            self.bottom_dir_var.set("")

    def _update_summary(self):
        """更新顶部统计汇总数据及状态高亮颜色"""
        total = len(self.tab_data)
        running = sum(1 for d in self.tab_data if d["process"].is_running())
        failed = sum(1 for d in self.tab_data if d["process"].status == "failed")

        self.lbl_total.config(text=str(total))
        self.lbl_running.config(text=str(running))

        if failed > 0:
            self.lbl_failed.config(text=str(failed))
            if not self.lbl_failed_sep.winfo_ismapped():
                self.lbl_failed_sep.pack(side="left")
                self.lbl_failed.pack(side="left", padx=(2, 4))
        else:
            if self.lbl_failed_sep.winfo_ismapped():
                self.lbl_failed_sep.pack_forget()
                self.lbl_failed.pack_forget()

    def add_command_tab(self, cmd_info):
        idx = len(self.tab_data)
        frame = ttk.Frame(self.notebook)
        # 使用动态生成的真实彩色图片图标
        self.notebook.add(
            frame,
            text=f" {cmd_info['name']}",
            image=self.status_icons["stopped"],
            compound="left"
        )

        # 1. 状态栏
        stats_frame = ttk.Frame(frame)
        stats_frame.pack(fill="x", padx=8, pady=(6, 2))
        stats_label = tk.Label(
            stats_frame,
            text=" 未启动",
            image=self.status_icons["stopped"],
            compound="left",
            font=("Segoe UI", 9, "bold"),
            fg="#6c757d"
        )
        stats_label.pack(side="left")

        # 2. 控制栏
        ctrl_frame = ttk.Frame(frame)
        ctrl_frame.pack(fill="x", padx=6, pady=4)

        # 3. 日志区域
        log_area = scrolledtext.ScrolledText(
            frame, wrap=tk.WORD, bg="#1e1e1e", fg="#d4d4d4",
            insertbackground="white", font=("Consolas", 10))
        log_area.pack(expand=True, fill="both", padx=6, pady=6)

        # 为日志框配置 ANSI 颜色标签
        setup_ansi_tags(log_area)

        # 自动滚屏复选框变量
        auto_scroll_var = tk.BooleanVar(value=True)

        # 线程安全的日志写入分发
        def safe_log_callback(text):
            if self.winfo_exists():
                self.after(0, self._append_log_to_tab, idx, text)

        p = CommandProcess(
            name=cmd_info["name"],
            command=cmd_info["command"],
            working_dir=cmd_info.get("working_dir", "."),
            log_callback=safe_log_callback
        )

        # 控制按钮
        ttk.Button(ctrl_frame, text="启动", command=p.start).pack(side="left", padx=4)
        ttk.Button(ctrl_frame, text="停止", command=p.stop).pack(side="left", padx=4)
        ttk.Button(ctrl_frame, text="重启", command=p.restart).pack(side="left", padx=4)
        ttk.Button(ctrl_frame, text="清空日志", command=lambda la=log_area: la.delete("1.0", tk.END)).pack(side="left", padx=4)
        export_btn = ttk.Button(ctrl_frame, text="导出日志", command=lambda i=idx: self.export_tab_log(i))
        export_btn.pack(side="left", padx=4)

        # “打开网页”按钮（放在“导出日志”后面，有 URL 才显示）
        web_btn = ttk.Button(ctrl_frame, text="打开网页")
        url = cmd_info.get("web_url", "").strip()
        if url:
            web_btn.config(command=lambda u=url: self.open_web_url(u))
            web_btn.pack(side="left", padx=4)

        ttk.Checkbutton(ctrl_frame, text="自动滚屏", variable=auto_scroll_var).pack(side="left", padx=10)

        auto_badge = " [开机自启任务]" if cmd_info.get("auto_start_task") else ""
        if auto_badge:
            ttk.Label(ctrl_frame, text=auto_badge, foreground="#0088cc", font=("Segoe UI", 9, "italic")).pack(side="right", padx=6)

        tab_item = {
            "process": p,
            "log_area": log_area,
            "config": cmd_info,
            "stats_label": stats_label,
            "auto_scroll_var": auto_scroll_var,
            "export_btn": export_btn,
            "web_btn": web_btn,
            "frame": frame
        }
        self.tab_data.append(tab_item)

    def _update_tab_web_btn(self, tab_idx):
        """动态更新标签页的“打开网页”按钮（有配置 URL 则显示在导出日志后，无则隐藏）"""
        if tab_idx >= len(self.tab_data):
            return
        data = self.tab_data[tab_idx]
        url = data["config"].get("web_url", "").strip()
        btn = data.get("web_btn")
        if btn:
            if url:
                btn.config(command=lambda u=url: self.open_web_url(u))
                btn.pack(side="left", padx=4, after=data["export_btn"])
            else:
                btn.pack_forget()

    def _append_log_to_tab(self, tab_index, text):
        """主线程安全追加日志，解析 ANSI 颜色并维护最大行数防止内存泄漏"""
        if tab_index >= len(self.tab_data):
            return
        data = self.tab_data[tab_index]
        log_area = data["log_area"]
        auto_scroll = data["auto_scroll_var"].get()

        try:
            # 限制总行数，如果超出上限则修剪最旧的部分
            line_count = int(log_area.index("end-1c").split(".")[0])
            if line_count > MAX_LOG_LINES:
                trim_to = line_count - (MAX_LOG_LINES - 500)
                log_area.delete("1.0", f"{trim_to}.0")

            # 带 ANSI 颜色解析插入
            insert_ansi_text(log_area, text)

            if auto_scroll:
                log_area.see(tk.END)
        except Exception:
            pass

    def export_tab_log(self, tab_index):
        """导出指定任务的日志为文本文件 (自动提取纯文本)"""
        if tab_index >= len(self.tab_data):
            return
        data = self.tab_data[tab_index]
        content = data["log_area"].get("1.0", tk.END).strip()
        if not content:
            messagebox.showinfo("提示", "当前没有可导出的日志。")
            return

        task_name = data["config"]["name"]
        default_file = f"{task_name}_{datetime.now().strftime('%Y%m%d_%H%M%S')}.log"
        filepath = filedialog.asksaveasfilename(
            title=f"导出 [{task_name}] 日志",
            defaultextension=".log",
            filetypes=[("Log Files", "*.log"), ("Text Files", "*.txt"), ("All Files", "*.*")],
            initialfile=default_file
        )
        if filepath:
            try:
                with open(filepath, "w", encoding="utf-8") as f:
                    f.write(content)
                messagebox.showinfo("成功", f"日志已成功导出至:\n{filepath}")
            except Exception as e:
                messagebox.showerror("错误", f"导出日志失败: {e}")

    def _update_stats_loop(self):
        """定时刷新所有任务的资源占用、运行状态指示及任务栏主题自适应"""
        # 1. 刷新所有 Tab 的任务运行状态
        for idx, data in enumerate(self.tab_data):
            p = data["process"]
            status_type, status_text, fg_color = p.get_status_info()
            label = data["stats_label"]
            name = data["config"]["name"]
            icon = self.status_icons[status_type]

            label.config(text=f" {status_text}", image=icon, fg=fg_color)
            self.notebook.tab(idx, image=icon, text=f" {name}", compound="left")

        # 2. 刷新顶部汇总统计
        self._update_summary()

        # 3. 动态检测 Windows 任务栏明暗主题切换并自适应更新托盘图标
        new_theme_is_light = is_system_light_theme()
        if hasattr(self, 'tray_icon') and new_theme_is_light != self.current_theme_is_light:
            self.current_theme_is_light = new_theme_is_light
            try:
                self.tray_icon.icon = create_tray_image(new_theme_is_light)
            except Exception:
                pass

        # 每 2 秒更新一次
        self.after(2000, self._update_stats_loop)

    def _auto_run_tasks(self):
        """自动运行配置了 auto_start_task 的任务"""
        for data in self.tab_data:
            if data["config"].get("auto_start_task"):
                data["process"].start()

    def start_all(self):
        """一键启动所有任务"""
        for data in self.tab_data:
            data["process"].start()

    def stop_all(self):
        """一键停止所有任务"""
        for data in self.tab_data:
            data["process"].stop()

    def restart_all(self):
        """一键重启所有任务"""
        for data in self.tab_data:
            data["process"].restart()

    def show_add_dialog(self):
        self._edit_dialog(
            "添加任务",
            {"name": "新任务", "command": "", "working_dir": ".", "web_url": "", "auto_start_task": False},
            is_new=True
        )

    def show_edit_dialog(self):
        idx = self.notebook.index("current")
        if idx < 0 or idx >= len(self.tab_data):
            return
        self._edit_dialog(
            "编辑任务",
            self.config_data["commands"][idx],
            is_new=False,
            index=idx
        )

    def _edit_dialog(self, title, initial_data, is_new=True, index=None):
        dialog = tk.Toplevel(self)
        dialog.title(title)
        dialog.geometry("520x370")
        dialog.transient(self)
        dialog.grab_set()
        self.center_window(dialog, 520, 370)

        row = 0
        ttk.Label(dialog, text="任务名称:").grid(
            row=row, column=0, padx=12, pady=8, sticky="e")
        name_ent = ttk.Entry(dialog, width=42)
        name_ent.insert(0, initial_data.get("name", ""))
        name_ent.grid(row=row, column=1, padx=6, pady=8, sticky="w")

        row += 1
        ttk.Label(dialog, text="执行命令:").grid(
            row=row, column=0, padx=12, pady=8, sticky="e")
        cmd_ent = ttk.Entry(dialog, width=42)
        cmd_ent.insert(0, initial_data.get("command", ""))
        cmd_ent.grid(row=row, column=1, padx=6, pady=8, sticky="w")

        row += 1
        ttk.Label(dialog, text="工作目录:").grid(
            row=row, column=0, padx=12, pady=8, sticky="e")
        dir_frame = ttk.Frame(dialog)
        dir_frame.grid(row=row, column=1, padx=6, pady=8, sticky="w")

        dir_ent = ttk.Entry(dir_frame, width=32)
        dir_ent.insert(0, initial_data.get("working_dir", "."))
        dir_ent.pack(side="left", padx=(0, 6))

        def browse_directory():
            chosen = filedialog.askdirectory(
                title="选择工作目录",
                initialdir=os.path.abspath(dir_ent.get() or WORK_DIR),
                parent=dialog
            )
            if chosen:
                dir_ent.delete(0, tk.END)
                dir_ent.insert(0, chosen)

        ttk.Button(dir_frame, text="浏览...", command=browse_directory).pack(side="left")

        row += 1
        ttk.Label(dialog, text="Web 网址 (可选):").grid(
            row=row, column=0, padx=12, pady=8, sticky="e")
        url_ent = ttk.Entry(dialog, width=42)
        url_ent.insert(0, initial_data.get("web_url", ""))
        url_ent.grid(row=row, column=1, padx=6, pady=8, sticky="w")

        row += 1
        auto_var = tk.BooleanVar(
            value=initial_data.get("auto_start_task", False))
        ttk.Checkbutton(dialog, text="启动软件后自动运行该任务", variable=auto_var).grid(
            row=row, column=1, padx=6, pady=6, sticky="w")

        def save():
            new_data = {
                "name": name_ent.get().strip(),
                "command": cmd_ent.get().strip(),
                "working_dir": dir_ent.get().strip() or ".",
                "web_url": url_ent.get().strip(),
                "auto_start_task": auto_var.get()
            }
            if not new_data["name"] or not new_data["command"]:
                messagebox.showwarning("错误", "任务名称和执行命令不能为空！", parent=dialog)
                return

            if is_new:
                self.config_data["commands"].append(new_data)
                self.add_command_tab(new_data)
                self.notebook.select(len(self.tab_data) - 1)
            else:
                self.config_data["commands"][index] = new_data
                p = self.tab_data[index]["process"]
                p.name = new_data["name"]
                p.command = new_data["command"]
                p.working_dir = new_data["working_dir"]
                self.tab_data[index]["config"] = new_data
                self.notebook.tab(
                    index,
                    image=self.status_icons[p.status],
                    text=f" {new_data['name']}",
                    compound="left"
                )
                self._update_tab_web_btn(index)

            self.save_config()
            self._update_summary()
            self._on_tab_changed()
            dialog.destroy()
            if not is_new:
                messagebox.showinfo("提示", "配置已更新，正在运行的任务需重启后生效。")

        row += 1
        btn_frame = ttk.Frame(dialog)
        btn_frame.grid(row=row, column=0, columnspan=2, pady=16)
        ttk.Button(btn_frame, text="保存配置", command=save, width=12).pack(side="left", padx=8)
        ttk.Button(btn_frame, text="取消", command=dialog.destroy, width=12).pack(side="left", padx=8)

    def delete_current_tab(self):
        idx = self.notebook.index("current")
        if idx < 0 or idx >= len(self.tab_data):
            return
        task_name = self.tab_data[idx]["process"].name
        if messagebox.askyesno("确认删除", f"确定要删除任务 '{task_name}' 吗？\n如果该任务正在运行，它将被终止。"):
            self.tab_data[idx]["process"].stop()
            self.tab_data.pop(idx)
            self.config_data["commands"].pop(idx)
            self.notebook.forget(idx)
            self.save_config()
            self._update_summary()
            self._on_tab_changed()

    def toggle_autostart_app(self):
        key_path = r"Software\Microsoft\Windows\CurrentVersion\Run"
        app_name = "CmdMultiTask"

        # 兼容脚本与打包 exe 的自启路径
        if getattr(sys, 'frozen', False):
            app_path = f'"{sys.executable}" --minimized'
        else:
            app_path = f'"{sys.executable}" "{os.path.abspath(__file__)}" --minimized'

        try:
            key = winreg.OpenKey(winreg.HKEY_CURRENT_USER, key_path, 0, winreg.KEY_SET_VALUE)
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
            messagebox.showerror("错误", f"设置开机自启失败: {e}")

    def save_config(self):
        try:
            atomic_save_config(CONFIG_FILE, self.config_data)
        except Exception as e:
            messagebox.showerror("错误", f"保存配置文件失败: {e}")

    def hide_window(self):
        self.withdraw()

    def show_window(self):
        self.deiconify()
        self.lift()
        self.focus_force()

    def _create_tray_icon(self):
        # 初始根据 Windows 任务栏主题生成对应托盘图标
        image = create_tray_image(self.current_theme_is_light)

        menu = pystray.Menu(
            pystray.MenuItem("打开主界面", self.show_window, default=True),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("▶ 全部启动", self.start_all),
            pystray.MenuItem("⏹ 全部停止", self.stop_all),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("退出程序", self.quit_app)
        )
        self.tray_icon = pystray.Icon("CmdManager", image, "CMD 多任务管理器", menu)
        threading.Thread(target=self.tray_icon.run, daemon=True).start()

    def quit_app(self):
        if messagebox.askokcancel("退出确认", "确定退出吗？所有后台任务将被全部终止。"):
            for data in self.tab_data:
                data["process"].stop()
            if hasattr(self, 'tray_icon'):
                self.tray_icon.stop()
            self.destroy()
            sys.exit(0)


# ================= 单实例互斥体检测 =================

_instance_mutex = None


def check_single_instance():
    """使用 Mutex 保证全局单实例运行"""
    global _instance_mutex
    mutex_name = "Global\\CmdMultiTask_SingleInstance_Mutex"
    kernel32 = ctypes.windll.kernel32
    _instance_mutex = kernel32.CreateMutexW(None, False, mutex_name)
    if kernel32.GetLastError() == 183:  # ERROR_ALREADY_EXISTS
        # 尝试唤醒已有窗口
        user32 = ctypes.windll.user32
        for title in ("[管理员] CMD 多任务管理器", "CMD 多任务管理器"):
            hwnd = user32.FindWindowW(None, title)
            if hwnd:
                user32.ShowWindowAsync(hwnd, 9)  # SW_RESTORE
                user32.SetForegroundWindow(hwnd)
                sys.exit(0)

        user32.MessageBoxW(0, "程序已经在运行中，请检查系统托盘。", "提示", 0x40 | 0x1)
        sys.exit(0)


# ================= 主程序入口 =================

if __name__ == "__main__":
    # 1. 检查多实例限制
    check_single_instance()

    # 2. 检查并请求管理员权限
    if not is_admin():
        run_as_admin()

    # 3. 加载配置并运行应用
    config = load_config()
    app = App(config)
    app.mainloop()
