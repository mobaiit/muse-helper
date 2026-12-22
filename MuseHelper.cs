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
using System.Collections.Generic;

[assembly: AssemblyTitle("Muse小助手")]
[assembly: AssemblyProduct("Muse小助手")]
[assembly: AssemblyDescription("Muse小助手：给 Muse 当手的 Windows 常驻小助手")]
[assembly: AssemblyVersion("1.0.4.0")]
[assembly: AssemblyFileVersion("1.0.4.0")]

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

    static string Docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
    static string CmdFile { get { return Path.Combine(Docs, "muse-helper-cmd.txt"); } }
    static string DoneFile { get { return Path.Combine(Docs, "muse-helper-done.txt"); } }
    static string ShotFile { get { return Path.Combine(Docs, "muse-helper-shot.jpg"); } }
    static string LogFile { get { return Path.Combine(Docs, "muse-helper-log.txt"); } }
    // 结构化队列：一批指令一个文件放进这个目录，文件名即顺序（建议 <时间戳>-<id>.cmd），
    // 先写临时名再改名进来，避免读到写一半的文件。执行完同名 .done 是回执。
    static string QueueDir { get { return Path.Combine(Docs, "muse-helper-queue"); } }
    static string ProcessedFile { get { return Path.Combine(Docs, "muse-helper-processed.txt"); } }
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
    static string InstallPath { get { return Path.Combine(Docs, "MuseHelper.exe"); } }
    const string Version = "1.0.4";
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
            File.WriteAllText(Path.Combine(Docs, "muse-helper-selftest.txt"),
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
            tray.DoubleClick += delegate
            {
                Paused = !Paused;
                pauseItem.Checked = Paused;
                SetState(Paused ? "已暂停" : "空闲");
                tray.ShowBalloonTip(3000, "Muse小助手",
                    Paused ? "已暂停，指令会排队等着，不执行" : "已恢复执行指令", ToolTipIcon.Info);
            };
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
                pauseItem.Checked = Paused;
                statusItem.Text = "Muse小助手 v" + Version + " " + CurrentState +
                    (LastCommandDesc.Length > 0 ? "｜上条 " + LastCommandTime + " " + LastCommandDesc : "");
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
            File.WriteAllText(Path.Combine(Docs, "muse-helper-out.txt"), partial);
            throw new Exception("ps 超时 " + timeoutMs + "ms，已终止");
        }
        proc.WaitForExit();
        string outText;
        lock (sb) outText = sb.ToString();
        File.WriteAllText(Path.Combine(Docs, "muse-helper-out.txt"), outText);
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
                File.WriteAllText(Path.Combine(Docs, "muse-helper-out.txt"),
                    "version=" + Version + "\r\nautostart=" + AutostartCache + "\r\nautoupdate=" + AutoUpdateEnabled() +
                    "\r\nscreen=" + b.Width + "x" + b.Height +
                    "\r\npaused=" + Paused + "\r\nstate=" + CurrentState +
                    "\r\nqueue=" + PendingQueueFiles().Length + "\r\n");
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
                    par.Param[0] = new EncoderParameter(Encoder.Quality, 80L);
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
        // Never replay a stale command left over from before a reboot/restart.
        try { File.WriteAllText(CmdFile, ""); } catch { }
        try { Directory.CreateDirectory(QueueDir); } catch { }
        Log("START v" + Version);
        var processedIds = LoadProcessedIds();
        // Event-driven wakeup: the OS tells us when the command file or a
        // queue file changes, so the thread sleeps instead of polling.
        // A slow 5s fallback poll covers any missed event.
        var wake = new AutoResetEvent(false);
        FileSystemWatcher watcher = null;
        FileSystemWatcher queueWatcher = null;
        try
        {
            watcher = new FileSystemWatcher(Docs, Path.GetFileName(CmdFile));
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
}
