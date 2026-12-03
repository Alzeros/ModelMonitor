// ============================================================
//  ModelMonitor 托盘中枢
//  - 单实例(Mutex):重复启动只重开界面窗口
//  - 拉起/停止后台服务:node apps/server/src/index.mjs(隐藏窗口,日志到 data/app-server.log)
//  - 服务识别/收养:netstat 找 3000 端口属主 + WMI 校验命令行(node.exe + index.mjs)
//  - 界面:Edge/Chrome --app 应用模式窗口(独立 profile),兜底默认浏览器
//  编译(见 scripts/install-app.ps1):
//    csc /target:winexe /out:scripts\bin\ModelMonitorTray.exe
//        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll
// ============================================================
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Collections.Generic;
using System.Management;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ModelMonitorTray
{
    internal static class Program
    {
        private const string OpenUiEventName = @"Local\ModelMonitorTray.OpenUi";
        private static EventWaitHandle _openUiEvent;

        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\ModelMonitorTray", out createdNew))
            {
                if (!createdNew)
                {
                    // 已有托盘在跑:通知主实例打开界面,不在本进程里直接拉 Edge。
                    // 关键:第二实例的权限级别取决于启动它的进程(如提权 Explorer 下为 High),
                    // 若由它启动 Edge,同一 AppProfile 会混入不同完整性级别的实例,
                    // Edge 就会弹「现有实例正在以提升的权限运行」。统一由主实例启动可根除。
                    if (!SignalPrimaryOpenUi())
                        TrayApp.OpenUi(); // 极端竞态兜底(主实例尚未建好命名事件)
                    return;
                }

                // 主实例:命名事件接收第二实例的「打开界面」请求(必须与 mutex 同权限级)
                _openUiEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OpenUiEventName);
                var uiThread = new Thread(() =>
                {
                    while (_openUiEvent.WaitOne())
                        TrayApp.OpenUi();
                }) { IsBackground = true, Name = "OpenUiSignal" };
                uiThread.Start();

                Application.EnableVisualStyles();
                Application.Run(new TrayApp());
            }
        }

        // 通知已在运行的主实例打开界面;主实例刚拿到 mutex 时事件可能还没创建,留 3 秒重试
        private static bool SignalPrimaryOpenUi()
        {
            for (int i = 0; i < 30; i++)
            {
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(OpenUiEventName))
                    {
                        ev.Set();
                        return true;
                    }
                }
                catch (WaitHandleCannotBeOpenedException) { }
                catch (UnauthorizedAccessException) { }
                Thread.Sleep(100);
            }
            return false;
        }
    }

    internal class TrayApp : ApplicationContext
    {
        private const int Port = 3000;
        private static readonly string ExeDir =
            Path.GetDirectoryName(Application.ExecutablePath);
        // 安装版 exe 放在 %LOCALAPPDATA%\ModelMonitor\bin(本地路径),
        // 避免从 S: 等项目盘启动时被安全策略降权;项目根由 MODELMONITOR_ROOT
        // 环境变量或 --root 参数传入,开发版仍回退到 exe 的上两级(scripts\bin)
        private static readonly string Root = ResolveRoot();

        private static string ResolveRoot()
        {
            var env = Environment.GetEnvironmentVariable("MODELMONITOR_ROOT");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
                return Path.GetFullPath(env);

            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "--root" && Directory.Exists(args[i + 1]))
                    return Path.GetFullPath(args[i + 1]);

            // 安装目录旁的 root.txt(安装脚本写入),便于不经快捷方式直接启动
            var rootFile = Path.Combine(ExeDir, "root.txt");
            if (File.Exists(rootFile))
            {
                try
                {
                    var saved = File.ReadAllText(rootFile).Trim();
                    if (saved.Length > 0 && Directory.Exists(saved))
                        return Path.GetFullPath(saved);
                }
                catch { }
            }

            return Path.GetFullPath(Path.Combine(ExeDir, "..", ".."));
        }

        private readonly NotifyIcon _icon;
        private readonly ToolStripMenuItem _miToggle;
        private readonly System.Windows.Forms.Timer _watch; // 服务存活监视
        private readonly System.Windows.Forms.Timer _boot;  // 启动引导(等消息循环起来)
        private static readonly object _logLock = new object();
        private Process _server;

        public TrayApp()
        {
            Directory.CreateDirectory(Path.Combine(Root, "data"));

            // 权限记录:UAC 关闭的机器上托盘会继承桌面(High)权限,属正常;
            // --no-sandbox 已保证两种权限级别下都能渲染。关键是同一 AppProfile 的
            // 所有 Edge 必须由主实例以同一权限级别启动,避免「提升权限实例」对话框。
            var elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator);
            AppendLog("---- 托盘启动,管理员权限=" + (elevated ? "是" : "否") + " ----");

            // 清理上次异常退出残留的应用窗口 Edge(仅 AppProfile 实例,不碰日常浏览器),
            // 防止旧实例占着 profile 且与主实例权限级别不同
            var staleEdges = AppEdgePids();
            if (staleEdges.Count > 0)
            {
                AppendLog("---- 清理残留应用窗口 PID=" + string.Join(",", staleEdges) + " ----");
                KillAppEdgeLeftovers();
            }

            var menu = new ContextMenuStrip();
            _miToggle = new ToolStripMenuItem("启动服务", null,
                (s, e) => ToggleService());
            var miOpen = new ToolStripMenuItem("打开界面", null,
                (s, e) => OpenUi());
            var miExit = new ToolStripMenuItem("退出", null,
                (s, e) => ExitApp());
            menu.Items.AddRange(new ToolStripItem[] { miOpen, _miToggle, new ToolStripSeparator(), miExit });

            _icon = new NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "ModelMonitor 监控台",
                ContextMenuStrip = menu,
                Visible = true
            };
            _icon.DoubleClick += (s, e) => OpenUi();

            _watch = new System.Windows.Forms.Timer { Interval = 3000 };
            _watch.Tick += WatchTick;
            _watch.Start();

            _boot = new System.Windows.Forms.Timer { Interval = 400 };
            _boot.Tick += BootTick;
            _boot.Start();
        }

        // ---- 启动引导:确保服务在跑,再开界面 ----
        private void BootTick(object sender, EventArgs e)
        {
            _boot.Stop();
            if (StartService()) OpenUi();
        }

        // ---- 服务监视:意外退出弹气泡,菜单文案跟随状态 ----
        private void WatchTick(object sender, EventArgs e)
        {
            if (_server != null && _server.HasExited)
            {
                var p = _server;
                _server = null;
                try { AppendLog("---- 服务进程退出 code=" + p.ExitCode + " ----"); }
                catch { }
                Warn("服务已退出", "后台服务进程意外结束,可从托盘菜单重新启动。");
            }
            RefreshMenu();
        }

        // ---- 菜单 ----
        private void ToggleService()
        {
            if (IsServiceRunning()) StopService();
            else StartService();
        }

        private void ExitApp()
        {
            CloseAppWindows();      // 先优雅关闭应用窗口(避免「意外关闭,恢复页面?」提示)
            StopService();          // 退出 = 停止服务,避免幽灵服务
            _icon.Visible = false;
            _icon.Dispose();
            Application.Exit();
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_RESTORE = 9;

        // 已有应用窗口时恢复并置前(含最小化状态),避免重复开窗/重复拉 Edge
        private static bool TryActivateAppWindow()
        {
            foreach (var pid in AppEdgePids())
            {
                IntPtr hWnd = IntPtr.Zero;
                try { hWnd = Process.GetProcessById(pid).MainWindowHandle; } catch { }
                if (hWnd == IntPtr.Zero) continue;
                ShowWindow(hWnd, SW_RESTORE);
                SetForegroundWindow(hWnd);
                return true;
            }
            return false;
        }

        // 优雅关闭本应用的 Edge 窗口(仅限 AppProfile 实例,绝不触碰用户日常浏览器),
        // 让 Edge 正常走关闭流程,下次打开不会弹「意外关闭,是否恢复页面」
        private void CloseAppWindows()
        {
            PostCloseToAppWindows();
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                if (!AnyAppEdgeAlive()) return;
                Thread.Sleep(300);
            }
            KillAppEdgeLeftovers(); // 优雅关闭超时才强杀残留
        }

        private static void PostCloseToAppWindows()
        {
            foreach (var pid in AppEdgePids())
            {
                IntPtr hWnd = IntPtr.Zero;
                try { hWnd = Process.GetProcessById(pid).MainWindowHandle; } catch { }
                if (hWnd != IntPtr.Zero)
                    PostMessage(hWnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private static void KillAppEdgeLeftovers()
        {
            foreach (var pid in AppEdgePids())
                RunHidden("taskkill", "/PID " + pid + " /T /F");
        }

        private static bool AnyAppEdgeAlive()
        {
            return AppEdgePids().Count > 0;
        }

        // AppProfile 实例的 msedge 进程 PID 列表(按命令行过滤,主浏览器不受影响)
        private static List<int> AppEdgePids()
        {
            var result = new List<int>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe'"))
                {
                    foreach (var o in searcher.Get())
                    {
                        var cl = (o["CommandLine"] as string) ?? "";
                        if (cl.IndexOf("AppProfile", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        int pid;
                        if (int.TryParse(Convert.ToString(o["ProcessId"]), out pid) && pid != 0)
                            result.Add(pid);
                    }
                }
            }
            catch { }
            return result;
        }

        private void RefreshMenu()
        {
            _miToggle.Text = IsServiceRunning() ? "停止服务" : "启动服务";
        }

        // ---- 服务生命周期 ----
        // 返回 true = 调用后服务处于运行状态(已在跑/收养/新拉起成功)
        private bool StartService()
        {
            if (IsServiceRunning()) { RefreshMenu(); return true; }

            // 依赖自检:托盘不做安装工作
            if (!File.Exists(Path.Combine(Root, @"apps\web\dist\index.html")) ||
                !File.Exists(Path.Combine(Root, @"apps\server\src\index.mjs")))
            {
                Warn("尚未安装", "缺少构建产物,请先运行根目录 install-app.bat 完成安装。");
                return false;
            }

            var owner = FindPortOwnerPid();
            if (owner != 0)
            {
                Process ownerProc = null;
                try { ownerProc = Process.GetProcessById(owner); } catch { }
                if (!IsOurServer(ownerProc))
                {
                    Warn("端口被占用", "端口 3000 被其他程序占用(PID=" + owner + "),本次不启动、不误杀。");
                    return false;
                }
                // 自己人已在跑(如由 start-app.bat 启动):收养即可
                AppendLog("---- 收养已运行的服务 PID=" + owner + " ----");
                RefreshMenu();
                return true;
            }

            var psi = new ProcessStartInfo("node", @"apps\server\src\index.mjs")
            {
                WorkingDirectory = Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            try { _server = Process.Start(psi); }
            catch (Exception ex)
            {
                Warn("启动失败", "node 启动出错:" + ex.Message);
                return false;
            }
            _server.OutputDataReceived += (s, e) => AppendLog(e.Data);
            _server.ErrorDataReceived += (s, e) => AppendLog(e.Data);
            _server.BeginOutputReadLine();
            _server.BeginErrorReadLine();
            AppendLog("---- 服务启动 PID=" + _server.Id + " ----");

            // 等服务真正可应答(HTTP 200),而非仅端口监听(最多 30 秒)
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !TryHttpGetRoot())
                Thread.Sleep(250);
            if (!TryHttpGetRoot())
            {
                Warn("启动超时", "30 秒内服务未就绪,详见 data\\app-server.log。");
                return false;
            }
            RefreshMenu();
            return true;
        }

        private void StopService()
        {
            var pid = FindPortOwnerPid();
            if (pid == 0) { RefreshMenu(); return; }

            Process p = null;
            try { p = Process.GetProcessById(pid); } catch { }
            if (p == null || !IsOurServer(p))
            {
                if (p != null)
                    Warn("未停止", "端口 3000 由其他程序占用(PID=" + pid + "),不执行停止。");
                return;
            }
            RunHidden("taskkill", "/PID " + pid + " /T /F");
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && FindPortOwnerPid() != 0)
                Thread.Sleep(200);
            if (_server != null) { try { _server.Dispose(); } catch { } _server = null; }
            AppendLog("---- 服务已停止 ----");
            RefreshMenu();
        }

        private bool IsServiceRunning()
        {
            var pid = FindPortOwnerPid();
            if (pid == 0) return false;
            Process p = null;
            try { p = Process.GetProcessById(pid); } catch { }
            return IsOurServer(p);
        }

        // ---- 端口属主:netstat -ano 找 LISTENING :3000 ----
        private static int FindPortOwnerPid()
        {
            try
            {
                var psi = new ProcessStartInfo("netstat", "-ano -p tcp")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                string output;
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                }
                foreach (var raw in output.Split('\n'))
                {
                    var parts = raw.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5 || parts[3] != "LISTENING") continue;
                    if (!parts[1].EndsWith(":" + Port)) continue;
                    int pid;
                    if (int.TryParse(parts[4], out pid) && pid != 0) return pid;
                }
            }
            catch { }
            return 0;
        }

        // ---- 服务身份:node.exe 且命令行含 server + index.mjs(与 start-app.ps1 判据一致)----
        private static bool IsOurServer(Process p)
        {
            if (p == null || p.ProcessName != "node") return false;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + p.Id))
                {
                    foreach (var o in searcher.Get())
                    {
                        var cl = (o["CommandLine"] as string) ?? "";
                        return cl.Contains("index.mjs") && cl.Contains("server");
                    }
                }
            }
            catch { }
            return false;
        }

        private static void RunHidden(string fileName, string args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(fileName, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                }).WaitForExit(5000);
            }
            catch { }
        }

        // ---- 界面窗口 ----
        public static void OpenUi()
        {
            // 已有应用窗口(可能已最小化)时恢复并置前,不重复拉 Edge
            if (TryActivateAppWindow()) return;

            var url = "http://127.0.0.1:" + Port + "/";
            var browser = FindEdgeOrChrome();
            if (browser != null)
            {
                var profile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ModelMonitor", "AppProfile");
                // --no-proxy-server:本地应用窗口不走任何代理,排除系统代理/扩展干扰
                // --disable-background-networking:掐掉 Edge 后台服务请求,避免受限网络下拖慢首屏
                // --disable-background-mode:减少关窗后的后台 Edge 驻留,降低旧实例冲突概率
                // --no-sandbox + --test-type:见 LaunchBrowser 内注释
                var args = "--app=" + url + " --user-data-dir=\"" + profile + "\"" +
                    " --no-first-run --no-default-browser-check" +
                    " --no-proxy-server --disable-background-networking" +
                    " --disable-background-mode" +
                    " --no-sandbox --test-type";
                try
                {
                    LaunchBrowser(browser, args);
                    if (WaitForEdgeConnected(10)) return;
                    // 偶发:Edge 进程在但首屏导航从未连上服务(白屏)。
                    // 服务本身健康时,把 URL 再投一次——移交现有会话会重新导航,实测可自愈。
                    if (TryHttpGetRoot())
                    {
                        AppendLog("---- 界面首次导航未连上服务,自动重投 URL ----");
                        LaunchBrowser(browser, args);
                        WaitForEdgeConnected(6);
                    }
                    return;
                }
                catch { }
            }
            // 兜底:系统默认浏览器普通标签页
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }

        private static void LaunchBrowser(string exe, string args)
        {
            // 直接 CreateProcess 启动 Edge 并接管 std 句柄(stderr 进日志,便于溯源)。
            // --no-sandbox 是定稿取舍:GUI 无控制台的 .NET 托盘进程作为 Edge 父进程时,
            // 渲染进程的沙箱孵化会被阻断(浏览器/网络层正常但永远白屏,各权限上下文均可复现,
            // 控制台父进程无此问题)。本窗口只加载本地自家服务内容,关沙箱可接受;
            // --test-type 用于压掉「不受支持的命令行标志」警告条。
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                WorkingDirectory = Root,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            var proc = Process.Start(psi);
            if (proc == null) return;
            proc.ErrorDataReceived += (s, e) => AppendLog("edge| " + e.Data);
            proc.OutputDataReceived += (s, e) => AppendLog("edge| " + e.Data);
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            if (proc == null) return;
            AppendLog("Edge 已启动 PID=" + proc.Id + " args=" + args);
            proc.EnableRaisingEvents = true;
            proc.Exited += (s, e) =>
            {
                try { AppendLog("Edge 进程退出 PID=" + proc.Id + " code=" + proc.ExitCode); }
                catch { }
            };
        }

        // 轮询是否有 ESTABLISHED 连接落在服务端口上(界面真正在取数)
        private static bool WaitForEdgeConnected(int seconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                if (AnyEstablishedToPort()) return true;
                Thread.Sleep(300);
            }
            return AnyEstablishedToPort();
        }

        private static bool AnyEstablishedToPort()
        {
            try
            {
                var psi = new ProcessStartInfo("netstat", "-ano -p tcp")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                string output;
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                }
                foreach (var raw in output.Split('\n'))
                {
                    var parts = raw.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 4 || parts[3] != "ESTABLISHED") continue;
                    if (parts[1].EndsWith(":" + Port) || parts[2].EndsWith(":" + Port)) return true;
                }
            }
            catch { }
            return false;
        }

        // 真实发一次 HTTP GET /,验证服务可应答(而非仅端口监听)
        private static bool TryHttpGetRoot()
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect("127.0.0.1", Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(800) || !client.Connected)
                    {
                        try { client.Close(); } catch { }
                        return false;
                    }
                    client.EndConnect(ar);
                    using (var s = client.GetStream())
                    {
                        var req = Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\nHost: 127.0.0.1\r\n\r\n");
                        s.Write(req, 0, req.Length);
                        s.ReadTimeout = 1500;
                        var buf = new byte[256];
                        int n = s.Read(buf, 0, buf.Length);
                        if (n <= 0) return false;
                        var head = Encoding.ASCII.GetString(buf, 0, n);
                        return head.StartsWith("HTTP/1.1 200") || head.StartsWith("HTTP/1.0 200");
                    }
                }
            }
            catch { return false; }
        }

        private static string FindEdgeOrChrome()
        {
            string[] regKeys =
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe"
            };
            foreach (var key in regKeys)
                foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
                    try
                    {
                        using (var k = hive.OpenSubKey(key))
                        {
                            if (k == null) continue;
                            var v = k.GetValue(null) as string;
                            if (!string.IsNullOrEmpty(v) && File.Exists(v)) return v;
                        }
                    }
                    catch { }

            string[] files =
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe"
            };
            foreach (var f in files)
                if (File.Exists(f)) return f;
            return null;
        }

        // ---- 杂项 ----
        private void Warn(string title, string text)
        {
            _icon.ShowBalloonTip(5000, title, text, ToolTipIcon.Warning);
        }

        private static void AppendLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (_logLock)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Root, "data", "app-server.log"),
                        line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }

        private Icon LoadIcon()
        {
            try
            {
                var p = Path.Combine(ExeDir, "tray.ico");
                if (File.Exists(p)) return new Icon(p);
            }
            catch { }
            return SystemIcons.Application;
        }
    }
}
