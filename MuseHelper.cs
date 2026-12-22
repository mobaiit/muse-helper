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
using System.Security.Cryptography;
using System.Text.RegularExpressions;

[assembly: AssemblyTitle("Muse小助手")]
[assembly: AssemblyProduct("Muse小助手")]
[assembly: AssemblyDescription("Muse小助手：给 Muse 当手的 Windows 常驻小助手")]
[assembly: AssemblyVersion("1.0.3.0")]
[assembly: AssemblyFileVersion("1.0.3.0")]

class MuseHelper
{
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    static string Docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
    static string CmdFile { get { return Path.Combine(Docs, "muse-helper-cmd.txt"); } }
    static string DoneFile { get { return Path.Combine(Docs, "muse-helper-done.txt"); } }
    static string ShotFile { get { return Path.Combine(Docs, "muse-helper-shot.jpg"); } }
    static string LogFile { get { return Path.Combine(Docs, "muse-helper-log.txt"); } }
    static readonly object LogLock = new object();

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
    static string InstallPath { get { return Path.Combine(Docs, "MuseHelper.exe"); } }
    const string Version = "1.0.3";
    const string UpdateApi = "https://api.github.com/repos/mobaiit/muse-helper/releases/latest";
    static string ConfigFile { get { return Path.Combine(Docs, "muse-helper-config.txt"); } }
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

    [STAThread]
    static void Main(string[] args)
    {
        SetProcessDPIAware();
        bool runMode = args.Length > 0 && args[0] == "--run";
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
            var tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
            tray.Text = "Muse小助手 v" + Version + " 运行中";
            TrayRef = tray;
            tray.Visible = true;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Muse小助手 v" + Version + " 运行中").Enabled = false;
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
            var checkItem = new ToolStripMenuItem("检查更新");
            checkItem.Click += delegate { CheckForUpdate(true); };
            menu.Items.Add(checkItem);
            menu.Opening += delegate
            {
                autostartItem.Checked = AutostartCache;
                autoUpdateItem.Checked = AutoUpdateEnabled();
                checkItem.Text = LatestVersion != null ? ("有新版 v" + LatestVersion + "，点此更新") : "检查更新";
            };
            menu.Items.Add("退出小助手", null, delegate { tray.Visible = false; Environment.Exit(0); });
            tray.ContextMenuStrip = menu;
            tray.ShowBalloonTip(4000, "Muse小助手", "v" + Version + " 已启动，帮 Muse 更好地操作这台电脑。右键托盘图标可设置开机自启和自动更新。", ToolTipIcon.Info);
            try { string bak = Application.ExecutablePath + ".bak"; if (File.Exists(bak)) File.Delete(bak); } catch { }
            var updateTimer = new System.Windows.Forms.Timer();
            updateTimer.Interval = 6 * 60 * 60 * 1000;
            updateTimer.Tick += delegate { CheckForUpdate(false); };
            updateTimer.Start();
            CheckForUpdate(false);
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
            Application.Run();
            return;
        }
        Install();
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
            try { File.WriteAllText(CmdFile, ""); } catch { }
            if (!string.Equals(self, InstallPath, StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstallPath, true);
            bool autostartWasOff = TaskExists() && !AutostartEnabled();
            Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run\" /sc onlogon /rl highest /f");
            Run("schtasks", "/run /tn MuseHelper");
            if (autostartWasOff) Run("schtasks", "/change /tn MuseHelper /disable");
            MessageBox.Show("Muse小助手已安装并启动（v" + Version + "）。\n它是给 Muse 当手的：帮 Muse 更好地操作这台电脑，包括管理员权限的应用。\n开机登录会自动运行，右键托盘图标可设置开机自启和自动更新。", "Muse小助手");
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
        string tempFile = Path.Combine(Docs, "muse-helper-new.exe");
        string current = Application.ExecutablePath;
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
            try
            {
                if (!string.Equals(InstallPath, current, StringComparison.OrdinalIgnoreCase) && File.Exists(InstallPath))
                    File.Copy(current, InstallPath, true);
            }
            catch { }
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

    static void Loop()
    {
        // Never replay a stale command left over from before a reboot/restart.
        try { File.WriteAllText(CmdFile, ""); } catch { }
        Log("START v" + Version);
        string last = "";
        // Event-driven wakeup: the OS tells us when the command file changes,
        // so the thread sleeps instead of polling. A slow 5s fallback poll
        // covers any missed event.
        var wake = new AutoResetEvent(false);
        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(Docs, Path.GetFileName(CmdFile));
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
            watcher.Changed += delegate { wake.Set(); };
            watcher.Created += delegate { wake.Set(); };
            watcher.Renamed += delegate { wake.Set(); };
            watcher.EnableRaisingEvents = true;
        }
        catch { watcher = null; }
        while (true)
        {
            // Sleep until the file changes (or the 5s fallback fires).
            wake.WaitOne(5000);
            // Debounce: let the writer finish before reading.
            Thread.Sleep(50);
            try
            {
                if (File.Exists(CmdFile))
                {
                    string raw = File.ReadAllText(CmdFile);
                    if (raw.Trim().Length == 0) last = "";
                    if (raw.Trim().Length > 0 && raw != last)
                    {
                        last = raw;
                        // Clear before executing: if a command reboots the PC
                        // or the helper restarts mid-batch, it must not replay.
                        try { File.WriteAllText(CmdFile, ""); } catch { }
                        var results = new System.Collections.Generic.List<string>();
                        Log("BATCH start");
                        foreach (string line in raw.Split(new char[] { '\r', '\n' }))
                        {
                            string t = line.Trim();
                            if (t.Length == 0) continue;
                            var sw = Stopwatch.StartNew();
                            try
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
                                    Thread.Sleep(200);
                                }
                                else if (p[0] == "scroll" && q.Length >= 2)
                                {
                                    int notches = int.Parse(q[1]);
                                    mouse_event(0x0800, 0, 0, unchecked((uint)(-notches * 120)), IntPtr.Zero);
                                    Thread.Sleep(300);
                                }
                                else if (p[0] == "status")
                                {
                                    var b = Screen.PrimaryScreen.Bounds;
                                    File.WriteAllText(Path.Combine(Docs, "muse-helper-out.txt"),
                                        "version=" + Version + "\r\nautostart=" + AutostartCache + "\r\nautoupdate=" + AutoUpdateEnabled() + "\r\nscreen=" + b.Width + "x" + b.Height + "\r\n");
                                }
                            }
                            else if (p[0] == "move" && p.Length >= 3)
                            {
                                SetCursorPos(int.Parse(p[1]), int.Parse(p[2]));
                            }
                            else if (p[0] == "type" && p.Length >= 2)
                            {
                                string text = t.Substring(5);
                                var th = new Thread(() => { try { Clipboard.SetText(text); } catch { } });
                                th.SetApartmentState(ApartmentState.STA);
                                th.Start(); th.Join();
                                Thread.Sleep(200);
                                SendKeys.SendWait("^v");
                            }
                            else if (p[0] == "key" && p.Length >= 2)
                            {
                                SendKeys.SendWait(NormalizeKey(p[1]));
                            }
                            else if (p[0] == "sleep" && p.Length >= 2)
                            {
                                Thread.Sleep(int.Parse(p[1]));
                            }
                            else if (p[0] == "ps" && p.Length >= 2)
                            {
                                string cmd = t.Substring(3);
                                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + cmd.Replace("\"", "\\\"") + "\"");
                                psi.CreateNoWindow = true;
                                psi.UseShellExecute = false;
                                psi.RedirectStandardOutput = true;
                                psi.RedirectStandardError = true;
                                var proc = Process.Start(psi);
                                string outText = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
                                proc.WaitForExit(60000);
                                File.WriteAllText(Path.Combine(Docs, "muse-helper-out.txt"), outText);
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
                                        par.Param[0] = new EncoderParameter(Encoder.Quality, 80L);
                                        small.Save(ShotFile, enc, par);
                                    }
                                }
                            }
                            else
                            {
                                throw new Exception("不认识或参数不全的指令: " + DescribeForLog(t));
                            }
                            sw.Stop();
                            string okLine = "OK " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms)";
                            results.Add(okLine);
                            Log(okLine);
                            }
                            catch (Exception ex)
                            {
                                sw.Stop();
                                string failLine = "FAIL " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms): " + ex.Message;
                                results.Add(failLine);
                                Log(failLine);
                                // 一条失败不拖垮整批：记下来，继续执行后面的
                            }
                        }
                        Log("BATCH done");
                        // done 文件第一行仍是时间戳（兼容旧读法），后面跟每条指令的结果
                        File.WriteAllText(DoneFile, DateTime.Now.ToString("o") + "\r\n" + string.Join("\r\n", results.ToArray()) + "\r\n");
                    }
                }
            }
            catch (Exception ex) { Log("LOOP error: " + ex.Message); }
        }
    }
}
