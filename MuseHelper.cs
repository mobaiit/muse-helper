using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Collections.Generic;

[assembly: AssemblyTitle("Muse小助手")]
[assembly: AssemblyProduct("Muse小助手")]
[assembly: AssemblyDescription("Muse小助手：给 Muse 当手的 Windows 常驻小助手")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

class MuseHelper
{
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    // 程序自己的地盘：%LOCALAPPDATA%\MuseHelper，不往 Documents 堆文件
    static string AppDir = InitAppDir();
    static string OldDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    static string InitAppDir()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseHelper");
        try { Directory.CreateDirectory(dir); } catch { }
        return dir;
    }
    static string CmdFile { get { return Path.Combine(AppDir, "muse-helper-cmd.txt"); } }
    static string DoneFile { get { return Path.Combine(AppDir, "muse-helper-done.txt"); } }
    static string ShotFile { get { return Path.Combine(AppDir, "muse-helper-shot.jpg"); } }
    static string LogFile { get { return Path.Combine(AppDir, "muse-helper-log.txt"); } }
    // 结构化队列：一批指令一个文件放进这个目录，文件名即顺序（建议 <时间戳>-<id>.cmd），
    // 先写临时名再改名进来，避免读到写一半的文件。执行完同名 .done 是回执。
    static string QueueDir { get { return Path.Combine(AppDir, "muse-helper-queue"); } }
    static string ProcessedFile { get { return Path.Combine(AppDir, "muse-helper-processed.txt"); } }
    static string MqttConfigFile { get { return Path.Combine(AppDir, "muse-helper-mqtt.json"); } }
    static readonly object BatchLock = new object();
    static HashSet<string> ProcessedIds = null;
    static readonly object LogLock = new object();

    // 不打扰与托盘状态
    static volatile bool Paused = false;
    static string CurrentState = "空闲";
    static string LastCommandDesc = "";
    static string LastCommandTime = "";
    static uint HelperLastInputTick = 0;
    static SynchronizationContext UiContext = null;
    static Mutex SingleInstanceMutex = null;

    static void SetState(string state)
    {
        CurrentState = state;
        try
        {
            if (TrayRef == null) return;
            string text = "Muse小助手 v" + Version + " " + state;
            if (text.Length > 63) text = text.Substring(0, 63);
            if (UiContext != null)
                UiContext.Post(delegate { try { TrayRef.Text = text; } catch { } }, null);
            else
                TrayRef.Text = text;
        }
        catch { }
    }

    static void MarkHelperInput()
    {
        HelperLastInputTick = unchecked((uint)Environment.TickCount);
    }

    // 用户最近 1.2 秒内动过键鼠就算正在用电脑；小助手自己合成的输入不算。
    static bool UserActiveRecently()
    {
        try
        {
            var info = new LASTINPUTINFO();
            info.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref info)) return false;
            uint now = unchecked((uint)Environment.TickCount);
            uint age = unchecked(now - info.dwTime);
            if (age > 1200) return false;
            int diff = unchecked((int)(info.dwTime - HelperLastInputTick));
            if (diff >= -100 && diff <= 300) return false;
            return true;
        }
        catch { return false; }
    }

    static bool IsValidBatchId(string id)
    {
        if (id == null || id.Length == 0 || id.Length > 64) return false;
        foreach (char c in id)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
            if (!ok) return false;
        }
        return true;
    }

    // 批次头（可选，写在指令前面，一行一条）：
    //   #id <标识>        同一 id 只执行一次，重复提交回 duplicate
    //   #timeout <毫秒>   ps 指令超时，默认 60000
    //   #keep-focus       本批就是要切窗口，执行完不恢复焦点和鼠标位置
    //   #wait-user 0      不等用户停手，立即执行输入类指令
    static void ParseBatchHeader(List<string> lines, out string id, out int timeoutMs,
        out bool keepFocus, out bool waitUser, out List<string> commands)
    {
        id = null; timeoutMs = 60000; keepFocus = false; waitUser = true;
        commands = new List<string>();
        foreach (string rawLine in lines)
        {
            string t = rawLine.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("#id "))
            {
                string v = t.Substring(4).Trim();
                if (IsValidBatchId(v)) id = v;
                continue;
            }
            if (t.StartsWith("#timeout "))
            {
                int v;
                if (int.TryParse(t.Substring(9).Trim(), out v))
                    timeoutMs = Math.Max(1000, Math.Min(600000, v));
                continue;
            }
            if (t == "#keep-focus") { keepFocus = true; continue; }
            if (t.StartsWith("#wait-user "))
            {
                waitUser = t.Substring(11).Trim() != "0";
                continue;
            }
            if (t.StartsWith("#")) continue;
            commands.Add(t);
        }
    }

    static string ReceiptResult(int okCount, int failCount)
    {
        if (failCount == 0) return "ok";
        if (okCount == 0) return "fail";
        return "partial";
    }

    // 操作日志：每批指令、每条指令的成败和耗时都记下来，出了事能查到哪一步。
    // type 的文本和 ps 的命令只记长度不记内容，避免把输入的敏感内容写进日志。
    static string DescribeForLog(string t)
    {
        if (t.StartsWith("type ")) return "type <" + (t.Length - 5) + " chars>";
        if (t.StartsWith("ps ")) return "ps <" + (t.Length - 3) + " chars>";
        return t.Length > 200 ? t.Substring(0, 200) + "..." : t;
    }

    static void Log(string msg)
    {
        try
        {
            lock (LogLock)
            {
                // 日志超过 1MB 就只保留后半段，防止无限长大
                try
                {
                    var fi = new FileInfo(LogFile);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string all = File.ReadAllText(LogFile);
                        File.WriteAllText(LogFile, all.Substring(all.Length / 2));
                    }
                }
                catch { }
                File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + "\r\n");
            }
        }
        catch { }
    }

    // key 指令校验：{BACKSPACE} 和 BACKSPACE 都认；不认识的键名直接报错，
    // 不能再像以前那样悄悄不生效、还把整批指令卡住。
    static string NormalizeKey(string raw)
    {
        string k = raw.Trim();
        if (k.Length >= 2 && k[0] == '{' && k[k.Length - 1] == '}')
            k = k.Substring(1, k.Length - 2);
        if (k.IndexOfAny(new char[] { '^', '%', '~', '+' }) >= 0)
        {
            // 组合键如 ^v、%F4、+{TAB}：原样交给 SendKeys，但先粗验格式
            string mods = "";
            int i = 0;
            while (i < k.Length && "^%~+".IndexOf(k[i]) >= 0) { mods += k[i]; i++; }
            string rest = k.Substring(i);
            if (rest.Length == 0) throw new Exception("key 组合键不完整: " + raw);
            if (rest.Length == 1) return k;
            // %F4 这类写法也认，自动补花括号变成 %{F4}
            return mods + NormalizeKey(rest);
        }
        string up = k.ToUpperInvariant();
        string[] known = new string[] {
            "BACKSPACE","BS","BKSP","BREAK","CAPSLOCK","CLEAR","DEL","DELETE","DOWN","END",
            "ENTER","ESC","HELP","HOME","INS","INSERT","LEFT","NUMLOCK","PGDN","PGUP",
            "PRTSC","RIGHT","SCROLLLOCK","TAB","UP",
            "F1","F2","F3","F4","F5","F6","F7","F8","F9","F10","F11","F12",
            "F13","F14","F15","F16","ADD","SUBTRACT","MULTIPLY","DIVIDE"
        };
        foreach (string name in known)
            if (up == name) return "{" + up + "}";
        if (k.Length == 1) return k;
        throw new Exception("不认识的键名: " + raw);
    }

    static Random Rnd = new Random();
    static int Jitter(int v, int amt) { return v + Rnd.Next(-amt, amt + 1); }
    static string InstallPath { get { return Path.Combine(AppDir, "MuseHelper.exe"); } }
    const string Version = "1.2.0";
    const string UpdateApi = "https://api.github.com/repos/mobaiit/muse-helper/releases/latest";
    static string ConfigFile { get { return Path.Combine(AppDir, "muse-helper-config.txt"); } }
    static string LatestVersion = null;
    static string NotifiedVersion = null;
    static NotifyIcon TrayRef = null;
    static bool AutostartCache = true;
    static ToolStripMenuItem AutostartItemRef = null;
    static int AutostartGen = 0;

    static bool IsAdmin()
    {
        var id = WindowsIdentity.GetCurrent();
        var p = new WindowsPrincipal(id);
        return p.IsInRole(WindowsBuiltInRole.Administrator);
    }

    // 单实例锁：常驻模式只允许一个小助手在跑，免得两个进程抢指令文件。
    // 自更新时新进程先起来、旧进程后退出，所以等最多 10 秒交接，而不是立刻放弃。
    static bool AcquireSingleInstance()
    {
        try
        {
            bool created;
            SingleInstanceMutex = new Mutex(false, "Global\\MuseHelper.SingleInstance", out created);
            try
            {
                if (SingleInstanceMutex.WaitOne(10000)) return true;
            }
            catch (AbandonedMutexException) { return true; }
            return false;
        }
        catch
        {
            // 拿不到锁对象本身（权限等）时不拦启动，退回旧行为
            return true;
        }
    }

    // 纯逻辑自测：不碰界面和系统，只验批次头解析、id 校验和回执结果判定。
    static void SelfTest()
    {
        var lines = new List<string>(new string[] {
            "#id batch-1", "#timeout 5000", "#keep-focus", "#wait-user 0",
            "click 10 20", "", "# comment", "status" });
        string id; int timeout; bool keepFocus; bool waitUser; List<string> cmds;
        ParseBatchHeader(lines, out id, out timeout, out keepFocus, out waitUser, out cmds);
        bool ok = id == "batch-1" && timeout == 5000 && keepFocus && !waitUser &&
                  cmds.Count == 2 && cmds[0] == "click 10 20" && cmds[1] == "status" &&
                  IsValidBatchId("a.B_1-2") && !IsValidBatchId("bad id!") && !IsValidBatchId("") &&
                  ReceiptResult(2, 0) == "ok" && ReceiptResult(0, 2) == "fail" &&
                  ReceiptResult(1, 1) == "partial";
        try
        {
            var cfg = NewMqttConfig();
            var parsed = ParseMqttConfig(MqttConfigToJson(cfg));
            byte[] key = Convert.FromBase64String(cfg.Key);
            string wire = MqttEncrypt("#id t1\r\nstatus", key);
            bool cryptoOk = MqttDecrypt(wire, key) == "#id t1\r\nstatus";
            bool tamperRejected = false;
            try { MqttDecrypt(wire.Substring(0, wire.Length - 4) + "AAAA", key); }
            catch { tamperRejected = true; }
            ok = ok && parsed.Topic == cfg.Topic && parsed.Key == cfg.Key &&
                 parsed.Broker == cfg.Broker && parsed.Port == cfg.Port &&
                 cryptoOk && tamperRejected;
        }
        catch { ok = false; }
        try
        {
            File.WriteAllText(Path.Combine(AppDir, "muse-helper-selftest.txt"),
                (ok ? "SELFTEST OK" : "SELFTEST FAIL") + " v" + Version + "\r\n");
        }
        catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest") { SelfTest(); return; }
        SetProcessDPIAware();
        bool runMode = args.Length > 0 && args[0] == "--run";
        if (runMode && !AcquireSingleInstance()) return;
        if (!IsAdmin())
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, runMode ? "--run" : "");
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            try { Process.Start(psi); } catch { }
            return;
        }
        if (runMode)
        {
            MigrateFromDocuments();
            // 自动更新是原地替换 exe，老版本在 Documents 时新版也落在那儿：
            // 常驻进程不在安装目录就把自己搬过去、改计划任务、从新位置重启
            if (!string.Equals(Application.ExecutablePath, InstallPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Copy(Application.ExecutablePath, InstallPath, true);
                    bool autostartWasOff = TaskExists() && !AutostartEnabled();
                    Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run\" /sc onlogon /rl highest /f");
                    if (autostartWasOff) Run("schtasks", "/change /tn MuseHelper /disable");
                    Process.Start(InstallPath, "--run");
                    return;
                }
                catch { }
            }
            UiContext = SynchronizationContext.Current;
            var tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
            tray.Text = "Muse小助手 v" + Version + " 空闲";
            TrayRef = tray;
            tray.Visible = true;
            var menu = new ContextMenuStrip();
            var statusItem = new ToolStripMenuItem("Muse小助手 v" + Version + " 空闲");
            statusItem.Enabled = false;
            menu.Items.Add(statusItem);
            var pauseItem = new ToolStripMenuItem("暂停执行指令");
            pauseItem.Checked = Paused;
            pauseItem.Click += delegate
            {
                Paused = !Paused;
                pauseItem.Checked = Paused;
                SetState(Paused ? "已暂停" : "空闲");
                tray.ShowBalloonTip(3000, "Muse小助手",
                    Paused ? "已暂停，指令会排队等着，不执行" : "已恢复执行指令", ToolTipIcon.Info);
            };
            menu.Items.Add(pauseItem);
            tray.DoubleClick += delegate { ShowMainWindow(); };
            var autostartItem = new ToolStripMenuItem("开机自启");
            AutostartItemRef = autostartItem;
            autostartItem.Checked = AutostartCache;
            RefreshAutostartCache();
            autostartItem.Click += delegate
            {
                AutostartGen++;
                bool turnOn = !AutostartCache;
                AutostartCache = turnOn;
                autostartItem.Checked = turnOn;
                var toggleThread = new Thread(new ThreadStart(delegate
                {
                    SetAutostart(turnOn);
                    RefreshAutostartCache();
                }));
                toggleThread.IsBackground = true;
                toggleThread.Start();
                tray.ShowBalloonTip(3000, "Muse小助手", turnOn ? "开机自启已开启" : "开机自启已关闭，下次登录不会自动运行", ToolTipIcon.Info);
            };
            menu.Items.Add(autostartItem);
            var autoUpdateItem = new ToolStripMenuItem("自动更新");
            autoUpdateItem.Checked = AutoUpdateEnabled();
            autoUpdateItem.Click += delegate
            {
                bool turnOn = !AutoUpdateEnabled();
                SetAutoUpdate(turnOn);
                autoUpdateItem.Checked = turnOn;
                tray.ShowBalloonTip(3000, "Muse小助手", turnOn ? "自动更新已开启，有新版会静默切换" : "自动更新已关闭，只提示不自动装", ToolTipIcon.Info);
            };
            menu.Items.Add(autoUpdateItem);
            var openItem = new ToolStripMenuItem("打开主窗口");
            openItem.Click += delegate { ShowMainWindow(); };
            menu.Items.Add(openItem);
            var mqttItem = new ToolStripMenuItem("MQTT 设置…");
            mqttItem.Click += delegate { ShowMainWindow(); };
            menu.Items.Add(mqttItem);
            var checkItem = new ToolStripMenuItem("检查更新");
            checkItem.Click += delegate { CheckForUpdate(true); };
            menu.Items.Add(checkItem);
            menu.Opening += delegate
            {
                autostartItem.Checked = AutostartCache;
                autoUpdateItem.Checked = AutoUpdateEnabled();
                checkItem.Text = LatestVersion != null ? ("有新版 v" + LatestVersion + "，点此更新") : "检查更新";
                pauseItem.Checked = Paused;
                statusItem.Text = "Muse小助手 v" + Version + " " + CurrentState +
                    (LastCommandDesc.Length > 0 ? "｜上条 " + LastCommandTime + " " + LastCommandDesc : "");
            };
            menu.Items.Add("退出小助手", null, delegate { tray.Visible = false; Environment.Exit(0); });
            tray.ContextMenuStrip = menu;
            tray.ShowBalloonTip(4000, "Muse小助手", "v" + Version + " 已启动，帮 Muse 更好地操作这台电脑。双击托盘图标打开主窗口。", ToolTipIcon.Info);
            try { string bak = Application.ExecutablePath + ".bak"; if (File.Exists(bak)) File.Delete(bak); } catch { }
            var updateTimer = new System.Windows.Forms.Timer();
            updateTimer.Interval = 6 * 60 * 60 * 1000;
            updateTimer.Tick += delegate { CheckForUpdate(false); };
            updateTimer.Start();
            CheckForUpdate(false);
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
            var mqttThread = new Thread(MqttLoop);
            mqttThread.IsBackground = true;
            mqttThread.Start();
            Application.Run();
            return;
        }
        Install();
    }


    // 旧版把文件放在 Documents：迁到 AppDir（配置原样保留，主题/密钥不变），清掉旧文件
    static void MigrateFromDocuments()
    {
        try
        {
            string[] keep = { "muse-helper-mqtt.json", "muse-helper-config.txt",
                              "muse-helper-processed.txt", "muse-helper-log.txt" };
            foreach (string name in keep)
            {
                string src = Path.Combine(OldDocs, name);
                string dst = Path.Combine(AppDir, name);
                try
                {
                    if (File.Exists(src) && !File.Exists(dst)) File.Move(src, dst);
                    else if (File.Exists(src)) File.Delete(src);
                }
                catch { }
            }
            string[] junk = { "muse-helper-cmd.txt", "muse-helper-done.txt", "muse-helper-out.txt",
                              "muse-helper-shot.jpg", "muse-helper-selftest.txt", "muse-helper-new.exe" };
            foreach (string name in junk)
            {
                try { string p = Path.Combine(OldDocs, name); if (File.Exists(p)) File.Delete(p); } catch { }
            }
            try
            {
                string q = Path.Combine(OldDocs, "muse-helper-queue");
                if (Directory.Exists(q)) Directory.Delete(q, true);
            }
            catch { }
            try
            {
                string oldExe = Path.Combine(OldDocs, "MuseHelper.exe");
                if (File.Exists(oldExe) &&
                    !string.Equals(oldExe, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    File.Delete(oldExe);
            }
            catch { }
        }
        catch { }
    }

    static void Install()
    {
        try
        {
            string self = Application.ExecutablePath;
            Run("schtasks", "/end /tn MuseHelper");
            Thread.Sleep(500);
            foreach (var proc in Process.GetProcessesByName("MuseHelper"))
            {
                if (proc.Id != Process.GetCurrentProcess().Id)
                {
                    try { proc.Kill(); proc.WaitForExit(3000); } catch { }
                }
            }
            MigrateFromDocuments();
            try { File.WriteAllText(CmdFile, ""); } catch { }
            if (!string.Equals(self, InstallPath, StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstallPath, true);
            bool autostartWasOff = TaskExists() && !AutostartEnabled();
            Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run\" /sc onlogon /rl highest /f");
            Run("schtasks", "/run /tn MuseHelper");
            if (autostartWasOff) Run("schtasks", "/change /tn MuseHelper /disable");
            MessageBox.Show("Muse小助手已安装并启动（v" + Version + "）。\n它是给 Muse 当手的：帮 Muse 更好地操作这台电脑，包括管理员权限的应用。\n开机登录会自动运行，双击托盘图标打开主窗口。", "Muse小助手");
        }
        catch (Exception ex)
        {
            MessageBox.Show("安装失败：" + ex.Message, "Muse小助手");
        }
    }

    static bool AutoUpdateEnabled()
    {
        try
        {
            if (!File.Exists(ConfigFile)) return true;
            return File.ReadAllText(ConfigFile).IndexOf("autoupdate=0") < 0;
        }
        catch { return true; }
    }

    static void SetAutoUpdate(bool on)
    {
        try { File.WriteAllText(ConfigFile, "autoupdate=" + (on ? "1" : "0") + "\r\n"); } catch { }
    }

    static string Sha256Of(string path)
    {
        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(path))
        {
            byte[] hash = sha.ComputeHash(fs);
            string hex = "";
            foreach (byte b in hash) hex += b.ToString("x2");
            return hex;
        }
    }

    // 检查永远做（启动时 + 每 6 小时）；开关只决定查到新版后自动装还是只提示。手动检查弹窗确认。
    static void CheckForUpdate(bool manual)
    {
        var thread = new Thread(new ThreadStart(delegate
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                string latest = null;
                string downloadUrl = null;
                string digest = null;
                try
                {
                    string json;
                    using (var wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "MuseHelper/" + Version);
                        wc.Headers.Add("Accept", "application/vnd.github+json");
                        json = wc.DownloadString(UpdateApi);
                    }
                    var tagMatch = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([^\"]+)\"");
                    if (tagMatch.Success) latest = tagMatch.Groups[1].Value;
                    foreach (Match m in Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]*MuseHelper\\.exe)\""))
                        downloadUrl = m.Groups[1].Value;
                    var digestMatch = Regex.Match(json, "\"digest\"\\s*:\\s*\"sha256:([0-9a-fA-F]+)\"");
                    if (digestMatch.Success) digest = digestMatch.Groups[1].Value.ToLowerInvariant();
                }
                catch { latest = null; downloadUrl = null; digest = null; }
                if (latest == null || downloadUrl == null)
                {
                    // api.github.com 未登录限流 60 次/小时/IP，走代理共享出口很容易 403。
                    // 兜底：github.com 的 releases/latest 会重定向到最新 tag，不走 API 不限流。
                    // 这条路拿不到附件 sha256，只做大小校验。
                    var req = (HttpWebRequest)WebRequest.Create("https://github.com/mobaiit/muse-helper/releases/latest");
                    req.UserAgent = "MuseHelper/" + Version;
                    req.AllowAutoRedirect = false;
                    req.Timeout = 15000;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        string loc = resp.Headers["Location"];
                        var m = loc == null ? null : Regex.Match(loc, "/releases/tag/v?([^/?#]+)");
                        if (m == null || !m.Success) { if (manual) ShowUpdateMessage("检查更新失败，没拿到版本信息。"); return; }
                        latest = m.Groups[1].Value;
                    }
                    downloadUrl = "https://github.com/mobaiit/muse-helper/releases/download/v" + latest + "/MuseHelper.exe";
                    digest = null;
                }

                // 和最新版不一致就切换（版本号重置也能切过去）；同版本号比 sha
                bool versionDiffers = latest != Version;
                bool shaDiffers = false;
                if (!versionDiffers && digest != null)
                {
                    try { shaDiffers = Sha256Of(Application.ExecutablePath) != digest; } catch { }
                }
                if (!versionDiffers && !shaDiffers)
                {
                    LatestVersion = null;
                    if (manual) ShowUpdateMessage("已经是最新版 v" + Version + "。");
                    return;
                }
                LatestVersion = latest;

                if (manual)
                {
                    if (ConfirmUpdate(latest)) ApplyUpdate(latest, downloadUrl, digest);
                }
                else if (AutoUpdateEnabled())
                {
                    ApplyUpdate(latest, downloadUrl, digest);
                }
                else if (NotifiedVersion != latest)
                {
                    NotifiedVersion = latest;
                    if (TrayRef != null)
                        TrayRef.ShowBalloonTip(5000, "Muse小助手", "有新版 v" + latest + "，自动更新已关闭，右键托盘可手动更新", ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                if (manual) ShowUpdateMessage("检查更新失败：" + ex.Message);
            }
        }));
        thread.IsBackground = true;
        thread.Start();
    }

    static void ShowUpdateMessage(string text)
    {
        try { MessageBox.Show(text, "Muse小助手 v" + Version, MessageBoxButtons.OK, MessageBoxIcon.Information); } catch { }
    }

    static bool ConfirmUpdate(string latest)
    {
        bool yes = false;
        using (var form = new Form())
        {
            form.Text = "Muse小助手更新";
            form.Width = 380; form.Height = 170;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false; form.MinimizeBox = false;
            var label = new Label();
            label.Text = "有新版 v" + latest + "（当前 v" + Version + "），现在更新吗？\r\n更新后小助手会自动重启。";
            label.Left = 20; label.Top = 20; label.Width = 330; label.Height = 50;
            form.Controls.Add(label);
            var ok = new Button(); ok.Text = "立即更新"; ok.Left = 150; ok.Top = 90; ok.Width = 100;
            ok.Click += delegate { yes = true; form.Close(); };
            form.Controls.Add(ok);
            var cancel = new Button(); cancel.Text = "取消"; cancel.Left = 260; cancel.Top = 90; cancel.Width = 80;
            cancel.Click += delegate { form.Close(); };
            form.Controls.Add(cancel);
            form.ShowDialog();
        }
        return yes;
    }

    // 下载到临时文件，校验大小和 sha，通过才替换；失败保留当前版本。
    static void ApplyUpdate(string latest, string downloadUrl, string digest)
    {
        string tempFile = Path.Combine(AppDir, "muse-helper-new.exe");
        string current = InstallPath;
        string backup = current + ".bak";
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "MuseHelper/" + Version);
                wc.DownloadFile(downloadUrl, tempFile);
            }
            if (new FileInfo(tempFile).Length < 10240) throw new Exception("下载文件太小，不完整");
            if (digest != null && Sha256Of(tempFile) != digest) throw new Exception("下载文件 sha256 校验不通过");
            if (TrayRef != null)
                TrayRef.ShowBalloonTip(3000, "Muse小助手", "正在更新到 v" + latest + "，马上重启", ToolTipIcon.Info);
            Thread.Sleep(500);
            try { if (File.Exists(backup)) File.Delete(backup); } catch { }
            File.Move(current, backup);
            try
            {
                File.Move(tempFile, current);
            }
            catch
            {
                File.Move(backup, current);
                throw;
            }
            Process.Start(current, "--run");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            ShowUpdateMessage("更新到 v" + latest + " 失败，已保留当前版本 v" + Version + "。\r\n" + ex.Message);
        }
    }

    static string RunCapture(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            var proc = Process.Start(psi);
            string outText = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(10000);
            return outText;
        }
        catch { return ""; }
    }

    static bool TaskExists()
    {
        string outText = RunCapture("powershell.exe", "-NoProfile -Command \"if (Get-ScheduledTask -TaskName MuseHelper -ErrorAction SilentlyContinue) { 'exists' }\"");
        return outText.IndexOf("exists") >= 0;
    }

    // 查计划任务要跑 PowerShell，很慢，只能在后台线程查，界面只读缓存，不然托盘菜单点开就卡
    static void RefreshAutostartCache()
    {
        int gen = ++AutostartGen;
        var thread = new Thread(new ThreadStart(delegate
        {
            bool enabled = AutostartEnabled();
            if (gen != AutostartGen) return;
            AutostartCache = enabled;
            if (AutostartItemRef != null)
            {
                try
                {
                    var item = AutostartItemRef;
                    if (item.Owner != null && item.Owner.InvokeRequired)
                        item.Owner.BeginInvoke(new MethodInvoker(delegate { item.Checked = enabled; }));
                    else
                        item.Checked = enabled;
                }
                catch { }
            }
        }));
        thread.IsBackground = true;
        thread.Start();
    }

    static bool AutostartEnabled()
    {
        // 不能看 State：小助手正运行时 State 是 Running，哪怕自启已禁用也会误判成开启。要看 Settings.Enabled。
        string outText = RunCapture("powershell.exe", "-NoProfile -Command \"(Get-ScheduledTask -TaskName MuseHelper -ErrorAction SilentlyContinue).Settings.Enabled\"");
        return outText.IndexOf("True") >= 0;
    }

    static void SetAutostart(bool on)
    {
        if (on)
        {
            if (!TaskExists())
                Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run\" /sc onlogon /rl highest /f");
            Run("schtasks", "/change /tn MuseHelper /enable");
        }
        else
        {
            Run("schtasks", "/change /tn MuseHelper /disable");
        }
    }

    static void Run(string file, string args)
    {
        var psi = new ProcessStartInfo(file, args);
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        var p = Process.Start(psi);
        p.WaitForExit(10000);
    }

    static HashSet<string> LoadProcessedIds()
    {
        var set = new HashSet<string>();
        try
        {
            if (File.Exists(ProcessedFile))
                foreach (string line in File.ReadAllLines(ProcessedFile))
                {
                    string t = line.Trim();
                    if (t.Length > 0) set.Add(t);
                }
        }
        catch { }
        return set;
    }

    static void SaveProcessedId(string id, HashSet<string> set)
    {
        try
        {
            set.Add(id);
            var list = new List<string>(set);
            if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
            File.WriteAllLines(ProcessedFile, list.ToArray());
        }
        catch { }
    }

    static string[] PendingQueueFiles()
    {
        try
        {
            if (!Directory.Exists(QueueDir)) return new string[0];
            string[] files = Directory.GetFiles(QueueDir, "*.cmd");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files;
        }
        catch { return new string[0]; }
    }

    static bool IsInputCommand(string t)
    {
        string[] names = new string[] { "click", "rclick", "dblclick", "drag", "scroll", "move", "type", "key" };
        foreach (string n in names)
            if (t == n || t.StartsWith(n + " ")) return true;
        return false;
    }

    // 用户在小助手之后动过键鼠，就不要再抢焦点和鼠标位置回去。
    static bool UserTouchedAfterHelper()
    {
        try
        {
            var info = new LASTINPUTINFO();
            info.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref info)) return false;
            int diff = unchecked((int)(info.dwTime - HelperLastInputTick));
            return diff > 300;
        }
        catch { return false; }
    }

    // 每条指令执行前：暂停中就等恢复（status 除外，随时能查状态）；
    // 输入类指令等用户停手 1.2 秒再动手，不跟主人抢键鼠。
    static void WaitBeforeCommand(string t, bool waitUser)
    {
        if (t == "status") return;
        while (Paused)
        {
            SetState("已暂停");
            Thread.Sleep(300);
        }
        if (waitUser && IsInputCommand(t))
        {
            while (UserActiveRecently())
            {
                SetState("等待用户停手");
                Thread.Sleep(250);
                while (Paused)
                {
                    SetState("已暂停");
                    Thread.Sleep(300);
                }
            }
        }
        string desc = DescribeForLog(t);
        if (desc.Length > 24) desc = desc.Substring(0, 24);
        SetState("执行中：" + desc);
    }

    static string RunPs(string cmd, int timeoutMs)
    {
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + cmd.Replace("\"", "\\\"") + "\"");
        psi.WorkingDirectory = AppDir;
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        var sb = new System.Text.StringBuilder();
        var proc = Process.Start(psi);
        proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
        {
            if (e.Data != null) lock (sb) sb.AppendLine(e.Data);
        };
        proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
        {
            if (e.Data != null) lock (sb) sb.AppendLine(e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(); } catch { }
            try { proc.WaitForExit(3000); } catch { }
            string partial;
            lock (sb) partial = sb.ToString();
            File.WriteAllText(Path.Combine(AppDir, "muse-helper-out.txt"), partial);
            throw new Exception("ps 超时 " + timeoutMs + "ms，已终止");
        }
        proc.WaitForExit();
        string outText;
        lock (sb) outText = sb.ToString();
        File.WriteAllText(Path.Combine(AppDir, "muse-helper-out.txt"), outText);
        return outText;
    }

    static void ExecuteOne(string t, int timeoutMs)
    {
        string[] p = t.Split(new char[] { ' ' }, 3);
        if (p[0] == "click" && p.Length >= 3)
        {
            int tx = Jitter(int.Parse(p[1]), 6);
            int ty = Jitter(int.Parse(p[2]), 4);
            SetCursorPos(Jitter(tx, 40), Jitter(ty, 25));
            Thread.Sleep(Rnd.Next(120, 300));
            SetCursorPos(tx, ty);
            Thread.Sleep(Rnd.Next(80, 220));
            mouse_event(2, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(Rnd.Next(50, 130));
            mouse_event(4, 0, 0, 0, IntPtr.Zero);
            MarkHelperInput();
            Thread.Sleep(Rnd.Next(150, 450));
        }
        else if ((p[0] == "rclick" || p[0] == "dblclick") && p.Length >= 3)
        {
            int tx = int.Parse(p[1]);
            int ty = int.Parse(p[2]);
            SetCursorPos(tx, ty);
            Thread.Sleep(Rnd.Next(80, 200));
            if (p[0] == "rclick")
            {
                mouse_event(8, 0, 0, 0, IntPtr.Zero);
                Thread.Sleep(Rnd.Next(50, 120));
                mouse_event(16, 0, 0, 0, IntPtr.Zero);
            }
            else
            {
                for (int i = 0; i < 2; i++)
                {
                    mouse_event(2, 0, 0, 0, IntPtr.Zero);
                    Thread.Sleep(60);
                    mouse_event(4, 0, 0, 0, IntPtr.Zero);
                    Thread.Sleep(90);
                }
            }
            MarkHelperInput();
            Thread.Sleep(Rnd.Next(150, 400));
        }
        else if (p[0] == "drag" || p[0] == "scroll" || p[0] == "status")
        {
            string[] q = t.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p[0] == "drag" && q.Length >= 5)
            {
                int x1 = int.Parse(q[1]); int y1 = int.Parse(q[2]);
                int x2 = int.Parse(q[3]); int y2 = int.Parse(q[4]);
                SetCursorPos(x1, y1);
                Thread.Sleep(200);
                mouse_event(2, 0, 0, 0, IntPtr.Zero);
                Thread.Sleep(150);
                for (int i = 1; i <= 20; i++)
                {
                    SetCursorPos(x1 + (x2 - x1) * i / 20, y1 + (y2 - y1) * i / 20);
                    Thread.Sleep(30);
                }
                Thread.Sleep(150);
                mouse_event(4, 0, 0, 0, IntPtr.Zero);
                MarkHelperInput();
                Thread.Sleep(200);
            }
            else if (p[0] == "scroll" && q.Length >= 2)
            {
                int notches = int.Parse(q[1]);
                mouse_event(0x0800, 0, 0, unchecked((uint)(-notches * 120)), IntPtr.Zero);
                MarkHelperInput();
                Thread.Sleep(300);
            }
            else if (p[0] == "status")
            {
                var b = Screen.PrimaryScreen.Bounds;
                File.WriteAllText(Path.Combine(AppDir, "muse-helper-out.txt"),
                    "version=" + Version + "\r\nautostart=" + AutostartCache + "\r\nautoupdate=" + AutoUpdateEnabled() +
                    "\r\nscreen=" + b.Width + "x" + b.Height +
                    "\r\npaused=" + Paused + "\r\nstate=" + CurrentState + "\r\nmqtt=" + MqttState +
                    "\r\nqueue=" + PendingQueueFiles().Length + "\r\ndir=" + AppDir + "\r\n");
            }
            else
            {
                throw new Exception("不认识或参数不全的指令: " + DescribeForLog(t));
            }
        }
        else if (p[0] == "move" && p.Length >= 3)
        {
            SetCursorPos(int.Parse(p[1]), int.Parse(p[2]));
            MarkHelperInput();
        }
        else if (p[0] == "type" && p.Length >= 2)
        {
            string text = t.Substring(5);
            var th = new Thread(() => { try { Clipboard.SetText(text); } catch { } });
            th.SetApartmentState(ApartmentState.STA);
            th.Start(); th.Join();
            Thread.Sleep(200);
            SendKeys.SendWait("^v");
            MarkHelperInput();
        }
        else if (p[0] == "key" && p.Length >= 2)
        {
            SendKeys.SendWait(NormalizeKey(p[1]));
            MarkHelperInput();
        }
        else if (p[0] == "sleep" && p.Length >= 2)
        {
            Thread.Sleep(int.Parse(p[1]));
        }
        else if (p[0] == "ps" && p.Length >= 2)
        {
            RunPs(t.Substring(3), timeoutMs);
        }
        else if (p[0] == "capture")
        {
            string[] q = t.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var bounds = Screen.PrimaryScreen.Bounds;
            int cx = bounds.X, cy = bounds.Y, cw = bounds.Width, ch = bounds.Height;
            bool region = q.Length >= 5;
            if (region)
            {
                cx = int.Parse(q[1]); cy = int.Parse(q[2]);
                cw = int.Parse(q[3]); ch = int.Parse(q[4]);
            }
            using (var bmp = new Bitmap(cw, ch))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(cx, cy, 0, 0, bmp.Size);
                int outW = region ? Math.Min(cw, 1600) : 1280;
                int outH = region ? ch * outW / cw : 720;
                using (var small = new Bitmap(bmp, outW, outH))
                {
                    var enc = ImageCodecInfo.GetImageEncoders()[1];
                    var par = new EncoderParameters(1);
                    par.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                    small.Save(ShotFile, enc, par);
                }
            }
        }
        else
        {
            throw new Exception("不认识或参数不全的指令: " + DescribeForLog(t));
        }
    }

    // 执行一批指令，返回回执文本。暂停中且批次里有 status 以外的指令时返回 null，
    // 调用方保留原文件不消费，等恢复后按原顺序执行。
    static string ExecuteBatch(string raw, string source, HashSet<string> processedIds)
    {
        lock (BatchLock) { return ExecuteBatchInner(raw, source, processedIds); }
    }

    static string ExecuteBatchInner(string raw, string source, HashSet<string> processedIds)
    {
        var lines = new List<string>(raw.Split(new char[] { '\r', '\n' }));
        string id; int timeoutMs; bool keepFocus; bool waitUser; List<string> commands;
        ParseBatchHeader(lines, out id, out timeoutMs, out keepFocus, out waitUser, out commands);
        if (commands.Count == 0) return null;
        bool statusOnly = true;
        foreach (string c in commands) if (c != "status") statusOnly = false;
        if (Paused && !statusOnly) return null;

        string receiptHead = DateTime.Now.ToString("o") + "\r\nid=" + (id == null ? "-" : id) + "\r\n";
        if (id != null && processedIds.Contains(id))
        {
            Log("BATCH duplicate id=" + id + " source=" + source);
            return receiptHead + "result=duplicate\r\nsource=" + source +
                   "\r\nDUPLICATE id=" + id + " 已执行过，跳过\r\n";
        }

        IntPtr fgBefore = GetForegroundWindow();
        POINT cursorBefore;
        GetCursorPos(out cursorBefore);
        var results = new List<string>();
        int okCount = 0, failCount = 0;
        Log("BATCH start source=" + source + (id == null ? "" : " id=" + id));
        foreach (string t in commands)
        {
            WaitBeforeCommand(t, waitUser);
            var sw = Stopwatch.StartNew();
            try
            {
                ExecuteOne(t, timeoutMs);
                sw.Stop();
                okCount++;
                string okLine = "OK " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms)";
                results.Add(okLine);
                Log(okLine);
            }
            catch (Exception ex)
            {
                sw.Stop();
                failCount++;
                string failLine = "FAIL " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms): " + ex.Message;
                results.Add(failLine);
                Log(failLine);
                // 一条失败不拖垮整批：记下来，继续执行后面的
            }
            LastCommandDesc = DescribeForLog(t);
            LastCommandTime = DateTime.Now.ToString("HH:mm:ss");
        }
        if (id != null) SaveProcessedId(id, processedIds);
        Log("BATCH done");
        if (!keepFocus && !UserTouchedAfterHelper())
        {
            try
            {
                if (fgBefore != IntPtr.Zero && IsWindow(fgBefore) && GetForegroundWindow() != fgBefore)
                    SetForegroundWindow(fgBefore);
                SetCursorPos(cursorBefore.X, cursorBefore.Y);
                MarkHelperInput();
            }
            catch { }
        }
        SetState(Paused ? "已暂停" : "空闲");
        // done 文件第一行仍是时间戳（兼容旧读法），后面是 id/result/source 和每条指令的结果
        return receiptHead + "result=" + ReceiptResult(okCount, failCount) +
               "\r\nsource=" + source + "\r\n" + string.Join("\r\n", results.ToArray()) + "\r\n";
    }

    static void Loop()
    {
        MigrateFromDocuments();
        // Never replay a stale command left over from before a reboot/restart.
        try { File.WriteAllText(CmdFile, ""); } catch { }
        try { Directory.CreateDirectory(QueueDir); } catch { }
        Log("START v" + Version);
        ProcessedIds = LoadProcessedIds();
        var processedIds = ProcessedIds;
        // Event-driven wakeup: the OS tells us when the command file or a
        // queue file changes, so the thread sleeps instead of polling.
        // A slow 5s fallback poll covers any missed event.
        var wake = new AutoResetEvent(false);
        FileSystemWatcher watcher = null;
        FileSystemWatcher queueWatcher = null;
        try
        {
            watcher = new FileSystemWatcher(AppDir, Path.GetFileName(CmdFile));
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
            watcher.Changed += delegate { wake.Set(); };
            watcher.Created += delegate { wake.Set(); };
            watcher.Renamed += delegate { wake.Set(); };
            watcher.EnableRaisingEvents = true;
            queueWatcher = new FileSystemWatcher(QueueDir, "*.cmd");
            queueWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
            queueWatcher.Changed += delegate { wake.Set(); };
            queueWatcher.Created += delegate { wake.Set(); };
            queueWatcher.Renamed += delegate { wake.Set(); };
            queueWatcher.EnableRaisingEvents = true;
        }
        catch { watcher = null; queueWatcher = null; }
        while (true)
        {
            // Sleep until a file changes (or the fallback poll fires).
            // Paused or queue pending: check back sooner so resume is prompt.
            bool pending = PendingQueueFiles().Length > 0;
            wake.WaitOne((Paused || pending) ? 500 : 5000);
            // Debounce: let the writer finish before reading.
            Thread.Sleep(50);
            try
            {
                // 队列优先，按文件名顺序逐批执行；暂停时整批留队不消费。
                foreach (string queueFile in PendingQueueFiles())
                {
                    string raw;
                    try { raw = File.ReadAllText(queueFile); } catch { continue; }
                    if (raw.Trim().Length == 0)
                    {
                        try { File.Delete(queueFile); } catch { }
                        continue;
                    }
                    // 先探一遍暂停状态：要留队的批次不能先删文件
                    var probeLines = new List<string>(raw.Split(new char[] { '\r', '\n' }));
                    string pid; int pTimeout; bool pKeep; bool pWait; List<string> pCmds;
                    ParseBatchHeader(probeLines, out pid, out pTimeout, out pKeep, out pWait, out pCmds);
                    bool statusOnly = pCmds.Count > 0;
                    foreach (string c in pCmds) if (c != "status") statusOnly = false;
                    if (Paused && !statusOnly) break;
                    // Clear before executing: if a command reboots the PC
                    // or the helper restarts mid-batch, it must not replay.
                    try { File.Delete(queueFile); } catch { }
                    string receipt = ExecuteBatch(raw, "queue:" + Path.GetFileName(queueFile), processedIds);
                    if (receipt != null)
                    {
                        string donePath = Path.ChangeExtension(queueFile, ".done");
                        try { File.WriteAllText(donePath, receipt); } catch { }
                        try { File.WriteAllText(DoneFile, receipt); } catch { }
                    }
                }
                // 旧指令文件照常工作，行为和以前一致。
                if (File.Exists(CmdFile))
                {
                    string raw = File.ReadAllText(CmdFile);
                    if (raw.Trim().Length > 0)
                    {
                        var probeLines = new List<string>(raw.Split(new char[] { '\r', '\n' }));
                        string pid; int pTimeout; bool pKeep; bool pWait; List<string> pCmds;
                        ParseBatchHeader(probeLines, out pid, out pTimeout, out pKeep, out pWait, out pCmds);
                        bool statusOnly = pCmds.Count > 0;
                        foreach (string c in pCmds) if (c != "status") statusOnly = false;
                        if (!(Paused && !statusOnly))
                        {
                            try { File.WriteAllText(CmdFile, ""); } catch { }
                            string receipt = ExecuteBatch(raw, "cmd-file", processedIds);
                            if (receipt != null)
                                File.WriteAllText(DoneFile, receipt);
                        }
                    }
                }
            }
            catch (Exception ex) { Log("LOOP error: " + ex.Message); }
        }
    }
    // ---------- MQTT 可选通道 ----------
    // 文件通道是兜底，永远可用；MQTT 是可选的快通道：小助手主动外连 broker，
    // 智能体读 %LOCALAPPDATA%\\MuseHelper 里的 muse-helper-mqtt.json 拿到 broker/主题/密钥后发指令。
    // 首次启动自动随机生成主题和密钥并写好配置文件，不用注册账号、不用手动配。
    // 指令和回执都用密钥 AES-CBC 加密 + HMAC-SHA256 签名，公共 broker 上也只是乱码；
    // 带 #id 去重和 #ts 时间戳防重放。配置可在托盘「MQTT 设置」里改，保存即重连。

    class MqttConfig
    {
        public bool Enabled = true;
        public string Broker = "broker.emqx.io";
        public int Port = 1883;
        public bool Tls = false;
        public string Username = "";
        public string Password = "";
        public string Topic = "";
        public string Key = "";
    }

    static string RandomToken(int bytes)
    {
        byte[] b = new byte[bytes];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        return Convert.ToBase64String(b).Replace("+", "").Replace("/", "").Replace("=", "")
            .Replace("0", "a").Replace("1", "b").ToLowerInvariant();
    }

    static MqttConfig NewMqttConfig()
    {
        byte[] key = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
        var cfg = new MqttConfig();
        cfg.Topic = "muse-helper/" + RandomToken(12);
        cfg.Key = Convert.ToBase64String(key);
        return cfg;
    }

    static string JsonEscape(string s)
    {
        return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n");
    }

    static string MqttConfigToJson(MqttConfig c)
    {
        return "{\r\n" +
            "  \"enabled\": " + (c.Enabled ? "true" : "false") + ",\r\n" +
            "  \"broker\": \"" + JsonEscape(c.Broker) + "\",\r\n" +
            "  \"port\": " + c.Port + ",\r\n" +
            "  \"tls\": " + (c.Tls ? "true" : "false") + ",\r\n" +
            "  \"username\": \"" + JsonEscape(c.Username) + "\",\r\n" +
            "  \"password\": \"" + JsonEscape(c.Password) + "\",\r\n" +
            "  \"topic\": \"" + JsonEscape(c.Topic) + "\",\r\n" +
            "  \"key\": \"" + JsonEscape(c.Key) + "\"\r\n" +
            "}\r\n";
    }

    static string JsonGetString(string json, string name)
    {
        var m = Regex.Match(json, "\"" + name + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        if (!m.Success) return null;
        return m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\r", "\r")
            .Replace("\\n", "\n").Replace("\\\\", "\\");
    }

    static MqttConfig ParseMqttConfig(string json)
    {
        var c = new MqttConfig();
        c.Enabled = !Regex.IsMatch(json, "\"enabled\"\\s*:\\s*false");
        c.Tls = Regex.IsMatch(json, "\"tls\"\\s*:\\s*true");
        string broker = JsonGetString(json, "broker");
        if (!string.IsNullOrEmpty(broker)) c.Broker = broker;
        var pm = Regex.Match(json, "\"port\"\\s*:\\s*(\\d+)");
        if (pm.Success) c.Port = int.Parse(pm.Groups[1].Value);
        c.Username = JsonGetString(json, "username") ?? "";
        c.Password = JsonGetString(json, "password") ?? "";
        c.Topic = JsonGetString(json, "topic") ?? "";
        c.Key = JsonGetString(json, "key") ?? "";
        return c;
    }

    // 读配置；不存在或缺主题/密钥时自动生成一份写好，智能体读这个文件就能接入。
    static MqttConfig LoadOrCreateMqttConfig()
    {
        try
        {
            if (File.Exists(MqttConfigFile))
            {
                var cfg = ParseMqttConfig(File.ReadAllText(MqttConfigFile));
                if (cfg.Topic.Length > 0 && cfg.Key.Length > 0) return cfg;
                var fresh = NewMqttConfig();
                fresh.Enabled = cfg.Enabled; fresh.Broker = cfg.Broker; fresh.Port = cfg.Port;
                fresh.Tls = cfg.Tls; fresh.Username = cfg.Username; fresh.Password = cfg.Password;
                File.WriteAllText(MqttConfigFile, MqttConfigToJson(fresh));
                return fresh;
            }
        }
        catch { }
        var created = NewMqttConfig();
        try { File.WriteAllText(MqttConfigFile, MqttConfigToJson(created)); } catch { }
        return created;
    }

    static byte[] DeriveKey(byte[] key, string label)
    {
        using (var h = new HMACSHA256(key))
            return h.ComputeHash(Encoding.UTF8.GetBytes(label));
    }

    // 线格式：v1.<iv b64>.<密文 b64>.<hmac b64>，先验签再解密。
    static string MqttEncrypt(string plain, byte[] key)
    {
        byte[] iv = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
        byte[] cipher;
        using (var aes = Aes.Create())
        {
            aes.Key = DeriveKey(key, "muse-helper-enc");
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using (var enc = aes.CreateEncryptor())
            {
                byte[] data = Encoding.UTF8.GetBytes(plain);
                cipher = enc.TransformFinalBlock(data, 0, data.Length);
            }
        }
        byte[] mac;
        using (var h = new HMACSHA256(DeriveKey(key, "muse-helper-mac")))
        {
            byte[] buf = new byte[iv.Length + cipher.Length];
            Buffer.BlockCopy(iv, 0, buf, 0, iv.Length);
            Buffer.BlockCopy(cipher, 0, buf, iv.Length, cipher.Length);
            mac = h.ComputeHash(buf);
        }
        return "v1." + Convert.ToBase64String(iv) + "." +
               Convert.ToBase64String(cipher) + "." + Convert.ToBase64String(mac);
    }

    static string MqttDecrypt(string wire, byte[] key)
    {
        string[] parts = (wire ?? "").Trim().Split('.');
        if (parts.Length != 4 || parts[0] != "v1") throw new Exception("bad wire format");
        byte[] iv = Convert.FromBase64String(parts[1]);
        byte[] cipher = Convert.FromBase64String(parts[2]);
        byte[] mac = Convert.FromBase64String(parts[3]);
        byte[] expect;
        using (var h = new HMACSHA256(DeriveKey(key, "muse-helper-mac")))
        {
            byte[] buf = new byte[iv.Length + cipher.Length];
            Buffer.BlockCopy(iv, 0, buf, 0, iv.Length);
            Buffer.BlockCopy(cipher, 0, buf, iv.Length, cipher.Length);
            expect = h.ComputeHash(buf);
        }
        if (mac.Length != expect.Length) throw new Exception("bad mac");
        int diff = 0;
        for (int i = 0; i < mac.Length; i++) diff |= mac[i] ^ expect[i];
        if (diff != 0) throw new Exception("bad mac");
        using (var aes = Aes.Create())
        {
            aes.Key = DeriveKey(key, "muse-helper-enc");
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using (var dec = aes.CreateDecryptor())
            {
                byte[] data = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                return Encoding.UTF8.GetString(data);
            }
        }
    }

    // 最小 MQTT 3.1.1 客户端：只做 CONNECT/SUBSCRIBE/PUBLISH/PING，不引入第三方库。
    class MqttClient
    {
        TcpClient tcp;
        Stream stream;
        int nextPacketId = 1;
        readonly object writeLock = new object();
        public string LastError = "";

        static byte[] EncLen(int n)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(n % 128);
                n /= 128;
                if (n > 0) b |= 0x80;
                bytes.Add(b);
            } while (n > 0);
            return bytes.ToArray();
        }

        static byte[] Utf(string s)
        {
            byte[] data = Encoding.UTF8.GetBytes(s ?? "");
            byte[] outBytes = new byte[data.Length + 2];
            outBytes[0] = (byte)(data.Length >> 8);
            outBytes[1] = (byte)(data.Length & 0xff);
            Buffer.BlockCopy(data, 0, outBytes, 2, data.Length);
            return outBytes;
        }

        void SendPacket(byte type, byte[] payload)
        {
            lock (writeLock)
            {
                stream.WriteByte(type);
                byte[] len = EncLen(payload.Length);
                stream.Write(len, 0, len.Length);
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
            }
        }

        int ReadByte()
        {
            int b = stream.ReadByte();
            if (b < 0) throw new Exception("connection closed");
            return b;
        }

        // 返回包类型，payload 通过 out 给出；读超时抛异常由调用方处理。
        int ReadPacket(out byte[] payload)
        {
            int type = ReadByte();
            int multiplier = 1;
            int length = 0;
            while (true)
            {
                int b = ReadByte();
                length += (b & 0x7f) * multiplier;
                if ((b & 0x80) == 0) break;
                multiplier *= 128;
                if (multiplier > 128 * 128 * 128) throw new Exception("bad packet length");
            }
            if (length > 4 * 1024 * 1024) throw new Exception("packet too large");
            payload = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = stream.Read(payload, read, length - read);
                if (n <= 0) throw new Exception("connection closed");
                read += n;
            }
            return type;
        }

        public bool Connect(MqttConfig cfg, string clientId, string willTopic)
        {
            try
            {
                tcp = new TcpClient();
                tcp.ReceiveTimeout = 15000;
                tcp.SendTimeout = 15000;
                var ar = tcp.BeginConnect(cfg.Broker, cfg.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(10000)) throw new Exception("connect timeout");
                tcp.EndConnect(ar);
                stream = tcp.GetStream();
                if (cfg.Tls)
                {
                    var ssl = new SslStream(stream, false);
                    ssl.AuthenticateAsClient(cfg.Broker);
                    stream = ssl;
                }
                var body = new List<byte>();
                body.AddRange(Utf("MQTT"));
                byte flags = 0x02; // clean session
                if (willTopic != null) flags |= 0x04 | 0x20; // will + will retain, qos0
                if (!string.IsNullOrEmpty(cfg.Username)) flags |= 0x80;
                if (!string.IsNullOrEmpty(cfg.Password)) flags |= 0x40;
                body.Add(4);
                body.Add(flags);
                body.Add(0); body.Add(60); // keepalive 60s
                body.AddRange(Utf(clientId));
                if (willTopic != null)
                {
                    body.AddRange(Utf(willTopic));
                    body.AddRange(Utf("0"));
                }
                if (!string.IsNullOrEmpty(cfg.Username)) body.AddRange(Utf(cfg.Username));
                if (!string.IsNullOrEmpty(cfg.Password)) body.AddRange(Utf(cfg.Password));
                SendPacket(0x10, body.ToArray());
                byte[] payload;
                int type = ReadPacket(out payload);
                if ((type & 0xf0) != 0x20 || payload.Length < 2 || payload[1] != 0)
                    throw new Exception("connack rc=" + (payload.Length >= 2 ? payload[1].ToString() : "?"));
                tcp.ReceiveTimeout = 45000;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Close();
                return false;
            }
        }

        public void Subscribe(string topic)
        {
            int id = nextPacketId++;
            var body = new List<byte>();
            body.Add((byte)(id >> 8)); body.Add((byte)(id & 0xff));
            body.AddRange(Utf(topic));
            body.Add(1); // qos1
            SendPacket(0x82, body.ToArray());
        }

        public void Publish(string topic, string text, bool retain)
        {
            int id = nextPacketId++;
            var body = new List<byte>();
            body.AddRange(Utf(topic));
            body.Add((byte)(id >> 8)); body.Add((byte)(id & 0xff));
            body.AddRange(Encoding.UTF8.GetBytes(text));
            SendPacket((byte)(0x32 | (retain ? 0x01 : 0x00)), body.ToArray());
        }

        public void Ping() { SendPacket(0xc0, new byte[0]); }

        void PubAck(int packetId)
        {
            SendPacket(0x40, new byte[] { (byte)(packetId >> 8), (byte)(packetId & 0xff) });
        }

        // 阻塞读一个包；是指令发布时返回主题和文本，其他包内部消化后返回 null。
        public bool ReadMessage(out string topic, out string text)
        {
            topic = null; text = null;
            byte[] payload;
            int type = ReadPacket(out payload);
            if ((type & 0xf0) != 0x30) return false;
            int qos = (type >> 1) & 0x03;
            int pos = 0;
            int topicLen = (payload[pos] << 8) | payload[pos + 1];
            pos += 2;
            topic = Encoding.UTF8.GetString(payload, pos, topicLen);
            pos += topicLen;
            if (qos > 0)
            {
                int packetId = (payload[pos] << 8) | payload[pos + 1];
                pos += 2;
                if (qos == 1) PubAck(packetId);
            }
            text = Encoding.UTF8.GetString(payload, pos, payload.Length - pos);
            return true;
        }

        public void Close()
        {
            try { if (stream != null) stream.Close(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
            stream = null; tcp = null;
        }
    }

    static volatile string MqttState = "disabled";
    static volatile bool MqttRestartRequested = false;
    static MqttClient MqttConn = null;

    static void RequestMqttRestart()
    {
        MqttRestartRequested = true;
        try { if (MqttConn != null) MqttConn.Close(); } catch { }
    }

    // 处理一条 MQTT 指令：验签解密、防重放、执行、加密回执。
    // 暂停中返回 false 表示还没执行，调用方稍后重试同一条（时间戳只在首次验）。
    static bool HandleMqttCommand(string wire, MqttConfig cfg, byte[] key, MqttClient client, bool tsAlreadyChecked)
    {
        string plain;
        try { plain = MqttDecrypt(wire, key); }
        catch { Log("MQTT drop: bad signature/format"); return true; }
        string id = null;
        long ts = 0;
        foreach (string line in plain.Split(new char[] { '\r', '\n' }))
        {
            string t = line.Trim();
            if (t.StartsWith("#id ")) id = t.Substring(4).Trim();
            if (t.StartsWith("#ts ")) long.TryParse(t.Substring(4).Trim(), out ts);
        }
        if (!tsAlreadyChecked)
        {
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            if (ts == 0 || Math.Abs(now - ts) > 300)
            {
                Log("MQTT drop: stale timestamp id=" + (id ?? "-"));
                return true;
            }
        }
        if (ProcessedIds == null) ProcessedIds = LoadProcessedIds();
        string receipt = ExecuteBatch(plain, "mqtt", ProcessedIds);
        if (receipt == null) return false; // 暂停中，等恢复
        var result = new System.Text.StringBuilder(receipt);
        try
        {
            string outPath = Path.Combine(AppDir, "muse-helper-out.txt");
            if (File.Exists(outPath))
                result.Append("\r\n---OUT---\r\n").Append(File.ReadAllText(outPath));
        }
        catch { }
        try
        {
            if (plain.IndexOf("capture") >= 0 && File.Exists(ShotFile) &&
                new FileInfo(ShotFile).Length < 800 * 1024)
                result.Append("\r\n---SHOT-BASE64---\r\n")
                      .Append(Convert.ToBase64String(File.ReadAllBytes(ShotFile)));
        }
        catch { }
        try { File.WriteAllText(DoneFile, receipt); } catch { }
        client.Publish(cfg.Topic + "/result", MqttEncrypt(result.ToString(), key), false);
        return true;
    }

    static void MqttLoop()
    {
        int backoffSec = 2;
        while (true)
        {
            MqttConfig cfg = null;
            try { cfg = LoadOrCreateMqttConfig(); } catch { }
            if (cfg == null || !cfg.Enabled)
            {
                MqttState = "disabled";
                Thread.Sleep(5000);
                continue;
            }
            byte[] key;
            try { key = Convert.FromBase64String(cfg.Key); }
            catch { MqttState = "bad-key"; Thread.Sleep(5000); continue; }
            var client = new MqttClient();
            MqttConn = client;
            MqttRestartRequested = false;
            string clientId = "muse-helper-" + RandomToken(6);
            if (!client.Connect(cfg, clientId, cfg.Topic + "/online"))
            {
                MqttState = "disconnected";
                Log("MQTT connect failed " + cfg.Broker + ":" + cfg.Port + " " + client.LastError);
                Thread.Sleep(backoffSec * 1000);
                backoffSec = Math.Min(30, backoffSec * 2);
                continue;
            }
            backoffSec = 2;
            MqttState = "connected";
            Log("MQTT connected " + cfg.Broker + ":" + cfg.Port + " topic=" + cfg.Topic);
            try
            {
                client.Subscribe(cfg.Topic + "/cmd");
                client.Publish(cfg.Topic + "/online", "1", true);
                var lastPing = DateTime.UtcNow;
                string pendingWire = null;
                bool pendingTsChecked = false;
                while (!MqttRestartRequested)
                {
                    if (pendingWire != null)
                    {
                        if (HandleMqttCommand(pendingWire, cfg, key, client, pendingTsChecked))
                        {
                            pendingWire = null;
                            pendingTsChecked = false;
                        }
                        else
                        {
                            pendingTsChecked = true;
                            Thread.Sleep(500);
                        }
                        continue;
                    }
                    string topic, text;
                    bool isMsg;
                    try { isMsg = client.ReadMessage(out topic, out text); }
                    catch (Exception ex)
                    {
                        // 读超时就发 ping 探活，其他异常断开重连
                        if (ex.Message.IndexOf("timed out") >= 0 || ex is IOException && DateTime.UtcNow - lastPing > TimeSpan.FromSeconds(40))
                        {
                            client.Ping();
                            lastPing = DateTime.UtcNow;
                            continue;
                        }
                        throw;
                    }
                    if (DateTime.UtcNow - lastPing > TimeSpan.FromSeconds(30))
                    {
                        client.Ping();
                        lastPing = DateTime.UtcNow;
                    }
                    if (isMsg && topic == cfg.Topic + "/cmd")
                        pendingWire = text;
                }
            }
            catch (Exception ex)
            {
                Log("MQTT disconnected: " + ex.Message);
            }
            MqttState = MqttRestartRequested ? "restarting" : "disconnected";
            client.Close();
            if (!MqttRestartRequested) Thread.Sleep(backoffSec * 1000);
        }
    }


    static Form MainFormRef = null;

    // 主窗口：照 DeepSeek 启动器的样子——左侧导航 + 右侧页面，关窗缩回托盘不退出。
    static void ShowMainWindow()
    {
        if (MainFormRef != null && !MainFormRef.IsDisposed)
        {
            MainFormRef.Show();
            MainFormRef.WindowState = FormWindowState.Normal;
            MainFormRef.Activate();
            return;
        }
        var form = new Form();
        MainFormRef = form;
        form.Text = "Muse小助手";
        form.Size = new Size(660, 520);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.Font = new Font("Microsoft YaHei UI", 10f);
        try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        form.FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            form.Hide();
        };

        var content = new Panel();
        content.Dock = DockStyle.Fill;
        content.BackColor = Color.FromArgb(250, 251, 252);
        form.Controls.Add(content);
        var side = new Panel();
        side.Dock = DockStyle.Left;
        side.Width = 150;
        side.BackColor = Color.FromArgb(240, 241, 244);
        form.Controls.Add(side);

        var pageStatus = new Panel(); pageStatus.Dock = DockStyle.Fill;
        pageStatus.BackColor = Color.FromArgb(250, 251, 252);
        content.Controls.Add(pageStatus);
        var pageMqtt = new Panel(); pageMqtt.Dock = DockStyle.Fill;
        pageMqtt.BackColor = Color.FromArgb(250, 251, 252); pageMqtt.Visible = false;
        content.Controls.Add(pageMqtt);
        var pageAbout = new Panel(); pageAbout.Dock = DockStyle.Fill;
        pageAbout.BackColor = Color.FromArgb(250, 251, 252); pageAbout.Visible = false;
        content.Controls.Add(pageAbout);

        Button navStatus = null, navMqtt = null, navAbout = null;
        Action<int> showPage = delegate(int index)
        {
            pageStatus.Visible = index == 0;
            pageMqtt.Visible = index == 1;
            pageAbout.Visible = index == 2;
            navStatus.BackColor = index == 0 ? Color.White : Color.FromArgb(240, 241, 244);
            navMqtt.BackColor = index == 1 ? Color.White : Color.FromArgb(240, 241, 244);
            navAbout.BackColor = index == 2 ? Color.White : Color.FromArgb(240, 241, 244);
        };
        Func<string, int, int, Button> makeNav = delegate(string text, int y, int index)
        {
            var b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.Padding = new Padding(10, 0, 0, 0);
            b.Location = new Point(8, y);
            b.Size = new Size(134, 36);
            b.BackColor = Color.FromArgb(240, 241, 244);
            b.Cursor = Cursors.Hand;
            b.Click += delegate { showPage(index); };
            side.Controls.Add(b);
            return b;
        };
        navStatus = makeNav("小助手状态", 20, 0);
        navMqtt = makeNav("MQTT 设置", 64, 1);
        navAbout = makeNav("关于", 108, 2);

        Func<Panel, string, int, int, Button> makeBtn = delegate(Panel page, string text, int x, int y)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(124, 32);
            b.Location = new Point(x, y);
            page.Controls.Add(b);
            return b;
        };
        Func<Panel, string, Label> makeTitle = delegate(Panel page, string text)
        {
            var t = new Label();
            t.Text = text;
            t.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
            t.AutoSize = true;
            t.Location = new Point(16, 14);
            page.Controls.Add(t);
            return t;
        };

        // 状态页
        makeTitle(pageStatus, "小助手状态");
        var pic = new PictureBox();
        pic.Location = new Point(16, 52);
        pic.Size = new Size(44, 44);
        pic.SizeMode = PictureBoxSizeMode.Zoom;
        try { pic.Image = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap(); } catch { }
        pageStatus.Controls.Add(pic);
        var lblState = new Label();
        lblState.AutoSize = true;
        lblState.Location = new Point(70, 52);
        lblState.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
        pageStatus.Controls.Add(lblState);
        var lblDetail = new Label();
        lblDetail.AutoSize = true;
        lblDetail.Location = new Point(70, 80);
        lblDetail.ForeColor = Color.DimGray;
        pageStatus.Controls.Add(lblDetail);
        var pauseBtn = makeBtn(pageStatus, "暂停执行", 16, 112);
        pauseBtn.Click += delegate { Paused = !Paused; SetState(Paused ? "已暂停" : "空闲"); };
        var checkBtn = makeBtn(pageStatus, "检查更新", 150, 112);
        checkBtn.Click += delegate { CheckForUpdate(true); };
        var dirBtn = makeBtn(pageStatus, "打开目录", 284, 112);
        dirBtn.Click += delegate { try { Process.Start("explorer.exe", AppDir); } catch { } };
        var autostartBox = new CheckBox();
        autostartBox.Text = "开机自启";
        autostartBox.Location = new Point(16, 156); autostartBox.Width = 110;
        autostartBox.Checked = AutostartCache;
        autostartBox.Click += delegate
        {
            AutostartGen++;
            bool turnOn = autostartBox.Checked;
            AutostartCache = turnOn;
            var th = new Thread(new ThreadStart(delegate { SetAutostart(turnOn); RefreshAutostartCache(); }));
            th.IsBackground = true; th.Start();
        };
        pageStatus.Controls.Add(autostartBox);
        var autoUpdateBox = new CheckBox();
        autoUpdateBox.Text = "自动更新";
        autoUpdateBox.Location = new Point(150, 156); autoUpdateBox.Width = 110;
        autoUpdateBox.Checked = AutoUpdateEnabled();
        autoUpdateBox.Click += delegate { SetAutoUpdate(autoUpdateBox.Checked); };
        pageStatus.Controls.Add(autoUpdateBox);
        var lblVersion = new Label();
        lblVersion.AutoSize = true;
        lblVersion.Location = new Point(16, 190);
        lblVersion.ForeColor = Color.DimGray;
        pageStatus.Controls.Add(lblVersion);
        var logBox = new TextBox();
        logBox.Multiline = true; logBox.ReadOnly = true;
        logBox.ScrollBars = ScrollBars.Vertical;
        logBox.Location = new Point(16, 218);
        logBox.Size = new Size(462, 222);
        logBox.Font = new Font("Consolas", 9f);
        pageStatus.Controls.Add(logBox);

        // MQTT 页
        makeTitle(pageMqtt, "MQTT 设置");
        var cfg = LoadOrCreateMqttConfig();
        int my = 56;
        var enabledBox = new CheckBox();
        enabledBox.Text = "启用 MQTT（文件通道始终保留作兜底）";
        enabledBox.Location = new Point(16, my); enabledBox.Width = 380;
        enabledBox.Checked = cfg.Enabled;
        pageMqtt.Controls.Add(enabledBox);
        my += 36;
        Func<string, string, TextBox> addField = delegate(string label, string value)
        {
            var l = new Label(); l.Text = label; l.Location = new Point(16, my + 3); l.Width = 80;
            pageMqtt.Controls.Add(l);
            var box = new TextBox(); box.Text = value;
            box.Location = new Point(100, my); box.Width = 378;
            pageMqtt.Controls.Add(box);
            my += 36;
            return box;
        };
        var brokerBox = addField("Broker", cfg.Broker);
        var portBox = addField("端口", cfg.Port.ToString());
        var tlsBox = new CheckBox();
        tlsBox.Text = "TLS 加密连接（私有 broker 用 8883 时勾选）";
        tlsBox.Location = new Point(100, my); tlsBox.Width = 378;
        tlsBox.Checked = cfg.Tls;
        pageMqtt.Controls.Add(tlsBox);
        my += 36;
        var userBox = addField("用户名", cfg.Username);
        var passBox = addField("密码", cfg.Password);
        passBox.UseSystemPasswordChar = true;
        var topicBox = addField("主题前缀", cfg.Topic);
        var keyBox = addField("密钥", cfg.Key);
        var hint = new Label();
        hint.Text = "智能体读安装目录下的 muse-helper-mqtt.json 自动接入，换主题或密钥后旧配置立刻失效。";
        hint.ForeColor = Color.DimGray;
        hint.Location = new Point(16, my + 2); hint.Width = 462; hint.Height = 36;
        pageMqtt.Controls.Add(hint);
        my += 44;
        var regen = makeBtn(pageMqtt, "随机生成主题和密钥", 16, my);
        regen.Width = 180;
        regen.Click += delegate
        {
            var fresh = NewMqttConfig();
            topicBox.Text = fresh.Topic;
            keyBox.Text = fresh.Key;
        };
        var save = makeBtn(pageMqtt, "保存并重连", 210, my);
        save.Click += delegate
        {
            var next = new MqttConfig();
            next.Enabled = enabledBox.Checked;
            next.Broker = brokerBox.Text.Trim();
            int port;
            next.Port = int.TryParse(portBox.Text.Trim(), out port) ? port : 1883;
            next.Tls = tlsBox.Checked;
            next.Username = userBox.Text.Trim();
            next.Password = passBox.Text;
            next.Topic = topicBox.Text.Trim().Trim('/');
            next.Key = keyBox.Text.Trim();
            try { File.WriteAllText(MqttConfigFile, MqttConfigToJson(next)); } catch { }
            RequestMqttRestart();
            if (TrayRef != null)
                TrayRef.ShowBalloonTip(3000, "Muse小助手",
                    next.Enabled ? "MQTT 配置已保存，正在重连" : "MQTT 已关闭，文件通道继续工作",
                    ToolTipIcon.Info);
        };

        // 关于页
        makeTitle(pageAbout, "关于");
        var card = new Panel();
        card.BackColor = Color.White;
        card.Location = new Point(16, 56);
        card.Size = new Size(462, 150);
        pageAbout.Controls.Add(card);
        var name = new Label();
        name.Text = "Muse小助手";
        name.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
        name.AutoSize = true; name.Location = new Point(16, 14);
        card.Controls.Add(name);
        var ver = new Label();
        ver.Text = "版本 v" + Version;
        ver.ForeColor = Color.Gray;
        ver.AutoSize = true; ver.Location = new Point(16, 46);
        card.Controls.Add(ver);
        var desc = new Label();
        desc.Text = "帮 Muse 操作这台电脑的管理员常驻小助手：点击、打字、截图、执行命令。\r\n指令经 MQTT（加密签名）或文件通道到达，文件通道作兜底。";
        desc.Location = new Point(16, 74); desc.Width = 430; desc.Height = 44;
        card.Controls.Add(desc);
        var dirLabel = new Label();
        dirLabel.Text = "安装目录：" + AppDir;
        dirLabel.ForeColor = Color.DimGray;
        dirLabel.Location = new Point(16, 222); dirLabel.Width = 462;
        pageAbout.Controls.Add(dirLabel);
        var exitBtn = makeBtn(pageAbout, "退出小助手", 16, 256);
        exitBtn.Click += delegate { if (TrayRef != null) TrayRef.Visible = false; Environment.Exit(0); };

        string lastLogTail = "";
        Action refresh = delegate
        {
            int queue = 0;
            try { queue = Directory.GetFiles(QueueDir, "*.cmd").Length; } catch { }
            lblState.Text = "状态：" + CurrentState;
            lblState.ForeColor = Paused ? Color.FromArgb(160, 0, 0)
                : (CurrentState == "空闲" ? Color.FromArgb(0, 128, 0) : Color.FromArgb(0, 100, 200));
            lblDetail.Text = "MQTT：" + MqttState + "    队列：" + queue + " 条";
            pauseBtn.Text = Paused ? "恢复执行" : "暂停执行";
            if (autostartBox.Checked != AutostartCache) autostartBox.Checked = AutostartCache;
            lblVersion.Text = "版本 v" + Version +
                (LatestVersion != null ? "    有新版 v" + LatestVersion : "") +
                "    上条：" + (LastCommandDesc.Length > 0 ? LastCommandTime + " " + LastCommandDesc : "无");
            try
            {
                if (File.Exists(LogFile))
                {
                    string all = File.ReadAllText(LogFile);
                    string tail = all.Length > 6000 ? all.Substring(all.Length - 6000) : all;
                    if (tail != lastLogTail)
                    {
                        lastLogTail = tail;
                        logBox.Text = tail;
                        logBox.SelectionStart = logBox.Text.Length;
                        logBox.ScrollToCaret();
                    }
                }
            }
            catch { }
        };
        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += delegate { if (form.Visible) refresh(); };
        timer.Start();
        showPage(0);
        refresh();
        form.Show();
        form.Activate();
    }

    static void ShowMqttSettings()
    {
        var cfg = LoadOrCreateMqttConfig();
        using (var form = new Form())
        {
            form.Text = "Muse小助手 MQTT 设置";
            form.Width = 460; form.Height = 430;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false; form.MinimizeBox = false;
            int y = 16;
            Func<string, string, TextBox> addField = delegate(string label, string value)
            {
                var l = new Label(); l.Text = label; l.Left = 20; l.Top = y + 3; l.Width = 90;
                form.Controls.Add(l);
                var box = new TextBox(); box.Text = value; box.Left = 115; box.Top = y; box.Width = 310;
                form.Controls.Add(box);
                y += 34;
                return box;
            };
            var enabledBox = new CheckBox();
            enabledBox.Text = "启用 MQTT 通道（文件通道始终保留作兜底）";
            enabledBox.Left = 20; enabledBox.Top = y; enabledBox.Width = 400;
            enabledBox.Checked = cfg.Enabled;
            form.Controls.Add(enabledBox);
            y += 34;
            var brokerBox = addField("Broker", cfg.Broker);
            var portBox = addField("端口", cfg.Port.ToString());
            var tlsBox = new CheckBox();
            tlsBox.Text = "TLS 加密连接（私有 broker 用 8883 时勾选）";
            tlsBox.Left = 115; tlsBox.Top = y; tlsBox.Width = 310;
            tlsBox.Checked = cfg.Tls;
            form.Controls.Add(tlsBox);
            y += 34;
            var userBox = addField("用户名", cfg.Username);
            var passBox = addField("密码", cfg.Password);
            passBox.UseSystemPasswordChar = true;
            var topicBox = addField("主题前缀", cfg.Topic);
            var keyBox = addField("密钥", cfg.Key);
            var hint = new Label();
            hint.Text = "智能体读 %LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json 自动接入。\r\n换主题或密钥后，旧配置立刻失效。当前状态：" + MqttState;
            hint.Left = 20; hint.Top = y + 2; hint.Width = 420; hint.Height = 40;
            form.Controls.Add(hint);
            y += 48;
            var regen = new Button(); regen.Text = "随机生成主题和密钥";
            regen.Left = 20; regen.Top = y; regen.Width = 170;
            regen.Click += delegate
            {
                var fresh = NewMqttConfig();
                topicBox.Text = fresh.Topic;
                keyBox.Text = fresh.Key;
            };
            form.Controls.Add(regen);
            var save = new Button(); save.Text = "保存并重连";
            save.Left = 250; save.Top = y; save.Width = 110;
            save.Click += delegate
            {
                var next = new MqttConfig();
                next.Enabled = enabledBox.Checked;
                next.Broker = brokerBox.Text.Trim();
                int port;
                next.Port = int.TryParse(portBox.Text.Trim(), out port) ? port : 1883;
                next.Tls = tlsBox.Checked;
                next.Username = userBox.Text.Trim();
                next.Password = passBox.Text;
                next.Topic = topicBox.Text.Trim().Trim('/');
                next.Key = keyBox.Text.Trim();
                try { File.WriteAllText(MqttConfigFile, MqttConfigToJson(next)); } catch { }
                RequestMqttRestart();
                form.Close();
                if (TrayRef != null)
                    TrayRef.ShowBalloonTip(3000, "Muse小助手",
                        next.Enabled ? "MQTT 配置已保存，正在重连" : "MQTT 已关闭，文件通道继续工作",
                        ToolTipIcon.Info);
            };
            form.Controls.Add(save);
            var cancel = new Button(); cancel.Text = "取消";
            cancel.Left = 370; cancel.Top = y; cancel.Width = 60;
            cancel.Click += delegate { form.Close(); };
            form.Controls.Add(cancel);
            form.ShowDialog();
        }
    }

}
