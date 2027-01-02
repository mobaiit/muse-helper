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
using System.Web.Script.Serialization;

[assembly: AssemblyTitle("Muse小助手")]
[assembly: AssemblyProduct("Muse小助手")]
[assembly: AssemblyDescription("Muse小助手：给 Muse 当手的 Windows 常驻小助手")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]

partial class MuseHelper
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
    // 旧输入执行锁：v2 并发改造后批次执行不再整批拿这把锁，输入域互斥改由
    // InputDomainLock（FairDomainLock，见调度段）逐条指令负责。此对象保留
    // 仅供 Esp32Ble 心跳的 Monitor.TryEnter 旧路径使用（心跳另有
    // BatchExecuting 守卫）；心跳应改走 Esp32DomainLock.TryAcquire，见汇报。
    static readonly object InputExecutionLock = new object();
    // 文件通道共享输出文件（out/shot）写入锁：多批并行时防互相覆盖/替换竞态。
    // 非文件通道输出随任务对象走内存，不需要这把锁。
    static readonly object FileOutputLock = new object();
    static HashSet<string> ProcessedIds = null;
    static readonly object ProcessedLock = new object();
    static readonly object LogLock = new object();

    // 工作模式二选一（v1.3.7 重构）：mqtt / file，不再双通道兜底。
    // MQTT 模式：指令与回执全走 MQTT，除日志（小助手日志+投屏日志）与改设置时的
    // 配置文件外不写任何文件，去重记录只放内存。文件模式：原文件通道逻辑，
    // MQTT 完全断开。模式存 config 的 workmode，重启保持；新装默认 mqtt。
    static volatile string WorkMode = "mqtt";
    // MQTT 手动断开：与切文件模式区分，仍是 MQTT 模式只是通道断开；
    // 手动断开后不自动重连，存 config 跨重启保持，点「连接 MQTT」才恢复。
    static volatile bool MqttManualOff = false;
    static volatile bool BatchExecuting = false;
    // 队列健康状态（status/界面用）：条数、队头、队头等待秒数、堵住原因。
    // 堵住时如实显示，不再队列堆满还显示“运行正常”。
    static volatile int QueueCount = 0;
    static volatile string QueueHead = "-";
    static volatile int QueueWaitSec = 0;
    static volatile string QueueBlockedReason = "";
    static readonly AutoResetEvent ModeWake = new AutoResetEvent(false);
    // 当前线程正在执行的任务：输出与截图写进任务对象，随回执发回，
    // 不再用全局 LastOut/LastShot，status 与输入批次并行也不串输出。
    [ThreadStatic] static BatchTask CurrentTask;

    static void InitWorkMode()
    {
        string m = ReadConfigValue("workmode");
        WorkMode = (m == "file") ? "file" : "mqtt";
        MqttManualOff = ReadConfigValue("mqttmanualoff") == "1";
    }

    static void SetMqttManualOff(bool off)
    {
        if (MqttManualOff == off) return;
        MqttManualOff = off;
        WriteConfigValue("mqttmanualoff", off ? "1" : "0");
        Log(off ? "MQTT manual disconnect (no auto-reconnect)" : "MQTT manual connect");
        RequestMqttRestart();
    }

    static string WorkModeText() { return WorkMode == "file" ? "文件模式" : "MQTT 模式"; }

    // MQTT 是否已配置到可连接：主题/密钥/broker 齐全且密钥是合法 Base64。
    // 新装 LoadOrCreate 会自动生成公共 broker + 主题/密钥，所以默认可切。
    static bool MqttConfigured(out string why)
    {
        why = null;
        try
        {
            var cfg = LoadOrCreateMqttConfig();
            if (string.IsNullOrEmpty(cfg.Topic))
            { why = "基础主题为空"; return false; }
            if (string.IsNullOrEmpty(cfg.Broker))
            { why = cfg.Channel == "emqx" ? "EMQX Cloud 还没填 Broker 地址" : "Broker 地址为空"; return false; }
            return true;
        }
        catch { why = "配置读取失败"; return false; }
    }

    // v2 通道同时开、不再二选一；旧模式切换入口保留兼容界面：
    // 切到 mqtt = 开 MQTT 通道，切到 file = 开文件兼容通道，都不关其他通道。
    static void DoModeSwitchAsync(string target, Action<string> done)
    {
        var th = new Thread(new ThreadStart(delegate
        {
            string msg;
            try
            {
                if (target == "mqtt")
                {
                    string why;
                    if (!MqttConfigured(out why))
                    {
                        if (done != null) done("MQTT 还没配置好（" + why + "），先去连接页填好再开。");
                        return;
                    }
                    SetChannelEnabled("mqtt", true);
                    WorkMode = "mqtt";
                    msg = "MQTT 通道已开启（其他通道保持不变）";
                }
                else
                {
                    SetChannelEnabled("file", true);
                    WorkMode = "file";
                    msg = "文件兼容通道已开启（其他通道保持不变；指令须带智能体令牌签名）";
                }
                WriteConfigValue("workmode", WorkMode);
            }
            catch (Exception ex) { msg = "切换失败：" + ex.Message; }
            if (done != null) done(msg);
        }));
        th.IsBackground = true;
        th.Start();
    }

    // 批次输出出口：MQTT 批次只进内存，文件批次写 out 文件（原逻辑）。
    static void AtomicWriteText(string path, string text)
    {
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, text ?? "", new UTF8Encoding(false));
            if (File.Exists(path))
            {
                try { File.Replace(temp, path, null); }
                catch
                {
                    try { File.Delete(path); } catch { }
                    File.Move(temp, path);
                }
            }
            else File.Move(temp, path);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
    }

    static void AtomicWriteBytes(string path, byte[] bytes)
    {
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes ?? new byte[0]);
            if (File.Exists(path))
            {
                try { File.Replace(temp, path, null); }
                catch
                {
                    try { File.Delete(path); } catch { }
                    File.Move(temp, path);
                }
            }
            else File.Move(temp, path);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
    }

    static bool TryReadStableText(string path, out string text)
    {
        text = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                FileInfo before = new FileInfo(path);
                if (!before.Exists) return false;
                string value;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                    value = sr.ReadToEnd();
                FileInfo after = new FileInfo(path);
                if (after.Exists && before.Length == after.Length &&
                    before.LastWriteTimeUtc == after.LastWriteTimeUtc)
                {
                    text = value;
                    return true;
                }
            }
            catch { }
            Thread.Sleep(40);
        }
        return false;
    }

    static void WriteOut(string text)
    {
        BatchTask task = CurrentTask;
        if (task == null) return;
        task.OutText = text;
        if (!IsFileSource(task.Source)) return;
        try
        {
            lock (FileOutputLock)
                AtomicWriteText(Path.Combine(AppDir, "muse-helper-out.txt"), text);
        }
        catch { }
    }

    // 不打扰与托盘状态
    static volatile bool Paused = false;
    // 当前状态文案保持中文原样：status 的 state= 字段是既有协议值，
    // 不做语言本地化；界面层如需多语言自行映射显示。
    static volatile string CurrentState = "空闲";
    static volatile string LastCommandDesc = "";
    static volatile string LastCommandTime = "";
    static readonly object StateLock = new object();
    static volatile uint HelperLastInputTick = 0;
    static SynchronizationContext UiContext = null;
    static Mutex SingleInstanceMutex = null;

    static void SetStateRaw(string state)
    {
        lock (StateLock) CurrentState = state;
        try
        {
            if (TrayRef == null) return;
            string text = "Muse小助手 v" + Version + (IsTestMode ? "（测试）" : "") + " " + state;
            if (text.Length > 63) text = text.Substring(0, 63);
            if (UiContext != null)
                UiContext.Post(delegate { try { TrayRef.Text = text; } catch { } }, null);
            else
                TrayRef.Text = text;
        }
        catch { }
    }

    // 多批并行时，单批结束/暂停开关写的「空闲/已暂停」不能盖掉其他
    // 正在执行的批次：有批次在跑时改由执行集合派生状态文案。
    static void SetState(string state)
    {
        if ((state == "空闲" || state == "已暂停") && ExecutorRunningCount() > 0)
            state = DeriveTrayState();
        SetStateRaw(state);
    }

    static void RefreshTrayState()
    {
        SetStateRaw(DeriveTrayState());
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

    // Random 非线程安全：输入指令虽由输入域锁串行，仍统一加锁防其他路径并发取数。
    static Random Rnd = new Random();
    static readonly object RndLock = new object();
    static int RndNext(int min, int max) { lock (RndLock) return Rnd.Next(min, max); }
    static int Jitter(int v, int amt) { return v + RndNext(-amt, amt + 1); }
    static string InstallPath { get { return Path.Combine(AppDir, "MuseHelper.exe"); } }
    const string Version = "2.0.0";
    const string UpdateApi = "https://api.github.com/repos/mobaiit/muse-helper/releases/latest";
    static string ConfigFile { get { return Path.Combine(AppDir, "muse-helper-config.txt"); } }
    static string LatestVersion = null;
    static string LatestNotes = null;        // 最新版本的更新内容（release body）
    static string LatestReleaseUrl = null;   // 最新版本的 release 页面地址
    static string NotifiedVersion = null;
    static int UpdateCheckRunning = 0;
    // 更新/首次安装后首次启动要弹的提示文案，窗口显示后清掉
    static string PendingStartupToast = null;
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
            SingleInstanceMutex = new Mutex(false,
                "Global\\MuseHelper.SingleInstance" + (IsTestMode ? ".Test" : ""), out created);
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
            // 一键复制连接信息：假数据验字段齐全、渠道对应、不带 Platform API 凭据
            var copyCfg = new MqttConfig();
            copyCfg.Channel = "public";
            copyCfg.PublicBroker = "pub.example"; copyCfg.PublicPort = 1883;
            copyCfg.PublicTls = false; copyCfg.PublicUsername = "pu";
            copyCfg.PublicPassword = "pp"; copyCfg.Topic = "muse-helper/test";
            copyCfg.Key = cfg.Key;
            copyCfg.EmqxBroker = "emqx.example"; copyCfg.EmqxPort = 8883;
            copyCfg.EmqxTls = true; copyCfg.EmqxUsername = "eu";
            copyCfg.EmqxPassword = "ep"; copyCfg.EmqxApiKey = "api-key-x";
            copyCfg.EmqxApiSecret = "api-secret-x";
            string pubCopy = MqttConnectionInfoJson(copyCfg);
            var pubParsed = ParseMqttConfig(pubCopy);
            bool copyOk = pubParsed.Channel == "public" &&
                pubParsed.Broker == "pub.example" && pubParsed.Port == 1883 &&
                !pubParsed.Tls && pubParsed.Username == "pu" &&
                pubParsed.Password == "pp" && pubParsed.Topic == copyCfg.Topic &&
                pubParsed.Key == copyCfg.Key &&
                pubCopy.IndexOf("api-key-x") < 0 && pubCopy.IndexOf("api-secret-x") < 0 &&
                pubCopy.IndexOf("emqx.example") < 0 && pubCopy.IndexOf("\"ep\"") < 0;
            copyCfg.Channel = "emqx";
            string emqxCopy = MqttConnectionInfoJson(copyCfg);
            var emqxParsed = ParseMqttConfig(emqxCopy);
            copyOk = copyOk && emqxParsed.Channel == "emqx" &&
                emqxParsed.Broker == "emqx.example" && emqxParsed.Port == 8883 &&
                emqxParsed.Tls && emqxParsed.Username == "eu" &&
                emqxParsed.Password == "ep" &&
                emqxCopy.IndexOf("api-key-x") < 0 &&
                emqxCopy.IndexOf("pub.example") < 0;
            ok = ok && copyOk;
            // 文件通道签名：带签名通过，无签名/篡改/过期拒绝
            long now = 1700000000;
            string fbody = "#id f1\r\n#ts " + now + "\r\nstatus\r\n";
            string signed = "#sig " + SignFileBatch(fbody, key) + "\r\n" + fbody;
            string vbody, vreason;
            bool signOk = VerifyFileBatch(signed, key, now, out vbody, out vreason);
            bool unsignedRejected = !VerifyFileBatch(fbody, key, now, out vbody, out vreason);
            bool tamperFileRejected = !VerifyFileBatch(
                signed.Replace("status", "ps calc"), key, now, out vbody, out vreason);
            bool staleRejected = !VerifyFileBatch(signed, key, now + 301, out vbody, out vreason);
            ok = ok && signOk && unsignedRejected && tamperFileRejected && staleRejected && Esp32CryptoSelfTest();
            // v2：权限档、令牌哈希派生、MQTT v2 线格式（v1 拒绝）
            string token = NewBrainToken();
            byte[] master = HexToBytes(TokenHashHex(token));
            string wire2 = MqttEncryptV2("{\"type\":\"cmd\"}", master, "brain1");
            string frameBrain;
            bool v2Ok = MqttDecryptV2(wire2, master, out frameBrain) == "{\"type\":\"cmd\"}" &&
                        frameBrain == "brain1" &&
                        TokenHashHex(token) == BytesToHex(TokenKeyBytes(token));
            bool v1Rejected = false;
            try { MqttDecryptV2(wire, master, out frameBrain); }
            catch { v1Rejected = true; }
            bool permOk = PermissionAllows("readonly", "status") &&
                          PermissionAllows("readonly", "capture 0 0 100 100") &&
                          !PermissionAllows("readonly", "click 1 2") &&
                          PermissionAllows("control", "click 1 2") &&
                          PermissionAllows("control", "esp32 click") &&
                          PermissionAllows("control", "airplay start") &&
                          !PermissionAllows("control", "ps calc") &&
                          !PermissionAllows("control", "esp32 pair") &&
                          !PermissionAllows("control", "airplay install") &&
                          PermissionAllows("full", "ps calc");
            ok = ok && v2Ok && v1Rejected && permOk;
        }
        catch { ok = false; }
        try
        {
            // 调度核心：分类、资源域、智能体派生、并行派发（保序/暂停/僵尸/域饱和）、
            // 过期、队列上限、指令截止时间、公平域锁轮转与中止
            var nowUtc = DateTime.UtcNow;
            Func<string, List<string>, BatchTask> mkA = delegate(string agent, List<string> cs)
            {
                return new BatchTask
                {
                    Source = "ch:mqtt:" + agent,
                    AgentKey = agent,
                    Commands = cs,
                    Kind = SchedulerCore.Classify(cs),
                    EnqueuedUtc = nowUtc,
                    ExpiresUtc = nowUtc.AddSeconds(SchedulerCore.QueueTtlSeconds)
                };
            };
            Func<List<string>, BatchTask> mk = delegate(List<string> cs)
            {
                return mkA("a", cs);
            };
            // q: a 的纯输入、b 的只读、a 的纯输入（同智能体后批不得越过队头）
            var q = new List<BatchTask>
            {
                mkA("a", new List<string> { "click 1 2" }),
                mkA("b", new List<string> { "capture" }),
                mkA("a", new List<string> { "click 3 4" })
            };
            List<int> expiredIdx;
            var noRunning = new HashSet<string>();
            var noSaturated = new HashSet<CommandDomain>();
            var picksNormal = SchedulerCore.ChooseDispatchIndices(
                q, noRunning, false, false, noSaturated, 16, nowUtc, out expiredIdx);
            var picksPaused = SchedulerCore.ChooseDispatchIndices(
                q, noRunning, true, false, noSaturated, 16, nowUtc, out expiredIdx);
            var picksZombie = SchedulerCore.ChooseDispatchIndices(
                q, noRunning, false, true, noSaturated, 16, nowUtc, out expiredIdx);
            var picksRunningA = SchedulerCore.ChooseDispatchIndices(
                q, new HashSet<string> { "a" }, false, false, noSaturated, 16, nowUtc, out expiredIdx);
            // 暂停时 ps/esp32/airplay/混合批次照常派发，纯输入留队
            var q2 = new List<BatchTask>
            {
                mkA("a", new List<string> { "ps echo" }),
                mkA("b", new List<string> { "esp32 click" }),
                mkA("c", new List<string> { "airplay start" }),
                mkA("d", new List<string> { "ps echo", "click 1 2" }),
                mkA("e", new List<string> { "click 1 2" })
            };
            var picksPaused2 = SchedulerCore.ChooseDispatchIndices(
                q2, noRunning, true, false, noSaturated, 16, nowUtc, out expiredIdx);
            // 首条指令域饱和时暂不派发（留在队列），其他域照常
            var picksSaturated = SchedulerCore.ChooseDispatchIndices(
                q2, noRunning, false, false,
                new HashSet<CommandDomain> { CommandDomain.Shell }, 16, nowUtc, out expiredIdx);
            bool schedOk =
                SchedulerCore.Classify(new List<string>()) == BatchKind.Empty &&
                SchedulerCore.Classify(new List<string> { "status" }) == BatchKind.StatusOnly &&
                SchedulerCore.Classify(new List<string> { "capture", "esp32 status" }) == BatchKind.ReadOnly &&
                SchedulerCore.Classify(new List<string> { "capture", "click 1 2" }) == BatchKind.Input &&
                SchedulerCore.DomainOf("click 1 2") == CommandDomain.Input &&
                SchedulerCore.DomainOf("type hi") == CommandDomain.Input &&
                SchedulerCore.DomainOf("ps echo") == CommandDomain.Shell &&
                SchedulerCore.DomainOf("esp32 status") == CommandDomain.Esp32 &&
                SchedulerCore.DomainOf("airplay diag") == CommandDomain.AirPlay &&
                SchedulerCore.DomainOf("status") == CommandDomain.None &&
                SchedulerCore.DomainOf("capture") == CommandDomain.None &&
                SchedulerCore.DomainOf("sleep 100") == CommandDomain.None &&
                SchedulerCore.AgentKeyOfSource("ch:mqtt:brain1") == "brain1" &&
                SchedulerCore.AgentKeyOfSource("ch:file:brain1") == "brain1" &&
                SchedulerCore.AgentKeyOfSource("queue:x.cmd") == "queue" &&
                SchedulerCore.AgentKeyOfSource("cmd-file") == "cmd-file" &&
                // 不同智能体并行派发，同智能体只派队头
                picksNormal.Count == 2 && picksNormal[0] == 0 && picksNormal[1] == 1 &&
                // 调度器内部暂停/输入僵尸：纯输入留队，只读照常（用户暂停在入队入口全部拒绝，不走这里）
                picksPaused.Count == 1 && picksPaused[0] == 1 &&
                picksZombie.Count == 1 && picksZombie[0] == 1 &&
                // a 已在跑：a 的批次都不派发，b 照常
                picksRunningA.Count == 1 && picksRunningA[0] == 1 &&
                picksPaused2.Count == 4 && picksPaused2[3] == 3 &&
                // shell 域饱和：a/d 首条 ps 暂缓，b/c/e 照常
                picksSaturated.Count == 3 && picksSaturated[0] == 1 &&
                SchedulerCore.CanEnqueue(SchedulerCore.MaxQueuedTasks - 1, BatchKind.Input) &&
                !SchedulerCore.CanEnqueue(SchedulerCore.MaxQueuedTasks, BatchKind.Input) &&
                !SchedulerCore.CanEnqueue(SchedulerCore.MaxStatusTasks, BatchKind.StatusOnly) &&
                SchedulerCore.CommandTimeoutMs("ps x", 5000) == 5000 &&
                SchedulerCore.CommandTimeoutMs("esp32 scan", 60000) == 20000 &&
                SchedulerCore.CommandTimeoutMs("airplay install", 60000) == 600000;
            q[0].ExpiresUtc = nowUtc.AddSeconds(-1);
            var picksAfterExpire = SchedulerCore.ChooseDispatchIndices(
                q, noRunning, true, false, noSaturated, 16, nowUtc, out expiredIdx);
            schedOk = schedOk && expiredIdx.Count == 1 && expiredIdx[0] == 0 &&
                      picksAfterExpire.Count == 1 && picksAfterExpire[0] == 1;
            // 公平域锁：同智能体排队者先到、其他智能体后到，释放时轮转给其他智能体
            var fair = new FairDomainLock();
            DomainLockToken tokA = fair.Acquire("a", null);
            var grantOrder = new List<string>();
            object grantLock = new object();
            var thC = new Thread(new ThreadStart(delegate
            {
                DomainLockToken t = fair.Acquire("a", null);
                lock (grantLock) grantOrder.Add("a2");
                Thread.Sleep(50);
                t.Release();
            }));
            var thB = new Thread(new ThreadStart(delegate
            {
                DomainLockToken t = fair.Acquire("b", null);
                lock (grantLock) grantOrder.Add("b");
                Thread.Sleep(50);
                t.Release();
            }));
            thC.IsBackground = true; thB.IsBackground = true;
            thC.Start(); Thread.Sleep(150);   // a 的第二批先排队
            thB.Start(); Thread.Sleep(150);   // b 后排队
            DomainLockToken tokTry;
            bool tryBlocked = !fair.TryAcquire("c", out tokTry); // 有人排队不插队
            tokA.Release();
            bool fairJoined = thB.Join(3000) && thC.Join(3000);
            // 中止等待：持有中 Acquire 且 shouldAbort 为真应返回 null 不死等
            DomainLockToken tokHold = fair.Acquire("a", null);
            DomainLockToken tokAbort = fair.Acquire("b", delegate { return true; });
            tokHold.Release();
            DomainLockToken tokFree;
            bool tryFree = fair.TryAcquire("c", out tokFree);
            if (tokFree != null) tokFree.Release();
            schedOk = schedOk && fairJoined && tryBlocked && tokAbort == null && tryFree &&
                      grantOrder.Count == 2 && grantOrder[0] == "b" && grantOrder[1] == "a2";
            // 输出随任务走：两个任务交替写输出互不覆盖
            var t1 = mk(new List<string> { "status" });
            var t2 = mk(new List<string> { "status" });
            CurrentTask = t1; WriteOut("one");
            CurrentTask = t2; WriteOut("two");
            CurrentTask = null;
            schedOk = schedOk && t1.OutText == "one" && t2.OutText == "two";
            // 手动清理：暂停队列排空、status 队列一并清、正在执行的任务不在队列里不受影响、
            // 清理后新任务可入队、空队列清理无副作用、被清任务回执 cleared 只回一次
            var executing = mk(new List<string> { "click 9 9" });
            var waitQ = new List<BatchTask>
            {
                mk(new List<string> { "ps echo" }),
                mk(new List<string> { "click 5 6" })
            };
            var waitStatusQ = new List<BatchTask> { mk(new List<string> { "status" }) };
            var clearedTasks = SchedulerCore.DrainQueues(waitQ, waitStatusQ);
            int replyCount = 0;
            foreach (BatchTask ct in clearedTasks)
            {
                ct.Source = "mqtt";
                ct.Reply = delegate(BatchTask t) { replyCount++; };
                FinishDroppedTask(ct, "cleared", "CLEARED 已被用户清理，排队批次未执行", false);
            }
            waitQ.Add(mk(new List<string> { "capture" }));
            var clearedEmpty = SchedulerCore.DrainQueues(
                new List<BatchTask>(), new List<BatchTask>());
            schedOk = schedOk && clearedTasks.Count == 3 &&
                      waitStatusQ.Count == 0 && waitQ.Count == 1 &&
                      executing.Receipt == null && executing.DropResult == null &&
                      replyCount == 3 && clearedEmpty.Count == 0 &&
                      clearedTasks[0].Receipt.IndexOf("result=cleared") >= 0 &&
                      clearedTasks[2].Receipt.IndexOf("result=cleared") >= 0;
            ok = ok && schedOk;
        }
        catch { ok = false; }
        try
        {
            AtomicWriteText(Path.Combine(AppDir, "muse-helper-selftest.txt"),
                (ok ? "SELFTEST OK" : "SELFTEST FAIL") + " v" + Version + "\r\n");
        }
        catch { }
    }

    // 统一 TLS：.NET Framework 默认可能只开 TLS1.0，EMQX 要求 TLS1.2+，
    // SslStream 不设协议会握手失败（SSPI）。3072=TLS1.2，12288=TLS1.3（系统支持才生效）。
    static void EnsureTls()
    {
        try
        {
            ServicePointManager.SecurityProtocol =
                (SecurityProtocolType)(3072 | 12288);
        }
        catch
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        }
    }

    static string DescribeException(Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        for (Exception e = ex; e != null; e = e.InnerException)
        {
            if (sb.Length > 0) sb.Append(" -> ");
            sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
        }
        return sb.ToString();
    }

    [STAThread]
    static void Main(string[] args)
    {
        EnsureTls();
        // v2 运行模式：--test --datadir <dir> 测试实例（数据/互斥/管道隔离，
        // 不自启不更新不搬家，不启 ESP32 自动重连/心跳与投屏组件）；
        // --mcp [--pipe <name>] MCP stdio 适配器（普通权限，经管道连常驻实例）。
        bool mcpMode = false;
        string dataDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--test") IsTestMode = true;
            else if (args[i] == "--mcp") mcpMode = true;
            else if (args[i] == "--datadir" && i + 1 < args.Length) dataDir = args[++i];
            else if (args[i] == "--pipe" && i + 1 < args.Length) PipeName = args[++i];
        }
        if (IsTestMode)
        {
            if (PipeName == "MuseHelper") PipeName = "MuseHelperTest";
            if (!string.IsNullOrEmpty(dataDir))
            {
                AppDir = dataDir;
                try { Directory.CreateDirectory(AppDir); } catch { }
            }
        }
        else if (!string.IsNullOrEmpty(dataDir))
        {
            AppDir = dataDir;
            try { Directory.CreateDirectory(AppDir); } catch { }
        }
        // 未处理异常落日志（排障用；不吞异常，进程仍按系统方式退出）
        AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
        {
            try { Log("FATAL unhandled: " + e.ExceptionObject); } catch { }
        };
        System.Windows.Forms.Application.ThreadException += delegate(object sender, System.Threading.ThreadExceptionEventArgs e)
        {
            try { Log("FATAL thread: " + e.Exception); } catch { }
            throw e.Exception;
        };
        if (mcpMode) { RunMcpAdapter(); return; }
        if (args.Length > 0 && args[0] == "--selftest") { SelfTest(); return; }
        if (args.Length != 0 && args[0] == "--ui-preview")
        {
            // 仅用于界面预览/截图，不启动后台监听，也不要求管理员权限。
            UiContext = SynchronizationContext.Current;
            ShowMainWindow();
            Application.Run();
            return;
        }
        SetProcessDPIAware();
        bool runMode = IsTestMode, silentMode = false;
        foreach (string a in args)
        {
            if (a == "--run") runMode = true;
            if (a == "--silent") silentMode = true;
        }
        if (runMode && !AcquireSingleInstance()) return;
        if (!IsTestMode && !IsAdmin())
        {
            string relaunchArgs = runMode ? ("--run" + (silentMode ? " --silent" : "")) : "";
            if (!string.IsNullOrEmpty(dataDir)) relaunchArgs += " --datadir \"" + dataDir + "\"";
            var psi = new ProcessStartInfo(Application.ExecutablePath, relaunchArgs);
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            try { Process.Start(psi); } catch { }
            return;
        }
        if (runMode)
        {
            if (!IsTestMode) MigrateFromDocuments();
            // 自动更新是原地替换 exe，老版本在 Documents 时新版也落在那儿：
            // 常驻进程不在安装目录就把自己搬过去、改计划任务、从新位置重启
            if (!IsTestMode &&
                !string.Equals(Application.ExecutablePath, InstallPath, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Copy(Application.ExecutablePath, InstallPath, true);
                    bool autostartWasOff = TaskExists() && !AutostartEnabled();
                    Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run --silent\" /sc onlogon /rl highest /f");
                    if (autostartWasOff) Run("schtasks", "/change /tn MuseHelper /disable");
                    Process.Start(InstallPath, silentMode ? "--run --silent" : "--run");
                    return;
                }
                catch { }
            }
            UiContext = SynchronizationContext.Current;
            var tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
            tray.Text = "Muse小助手 v" + Version + (IsTestMode ? "（测试）" : "") + " 空闲";
            TrayRef = tray;
            tray.Visible = true;
            // 左键单击托盘图标 → 直接打开/激活主窗口（右键仍弹菜单）
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowMainWindow();
            };
            var menu = new ContextMenuStrip();
            menu.Font = UiTheme.MenuFont;
            var openItem = new ToolStripMenuItem("打开主窗口");
            openItem.Click += delegate { ShowMainWindow(); };
            menu.Items.Add(openItem);
            menu.Items.Add(new ToolStripSeparator());
            var pauseItem = new ToolStripMenuItem("暂停执行指令");
            pauseItem.Checked = Paused;
            pauseItem.Click += delegate
            {
                SetPaused(!Paused);
                pauseItem.Checked = Paused;
                SetState(Paused ? "已暂停" : "空闲");
                tray.ShowBalloonTip(3000, "Muse小助手",
                    Paused ? "已暂停，全部指令拒绝执行" : "已恢复执行指令", ToolTipIcon.Info);
            };
            menu.Items.Add(pauseItem);
            var airplayToggleItem = new ToolStripMenuItem("启动投屏");
            airplayToggleItem.Click += delegate
            {
                var th = new Thread(new ThreadStart(delegate
                {
                    string r;
                    try { r = AirPlayRunning() ? AirPlayStop() : AirPlayStart(); }
                    catch (Exception ex) { r = "失败：" + ex.Message; }
                    tray.ShowBalloonTip(4000, "投屏", r, ToolTipIcon.Info);
                }));
                th.IsBackground = true;
                th.Start();
            };
            menu.Items.Add(airplayToggleItem);
            var esp32PairItem = new ToolStripMenuItem("ESP32 一键连接");
            esp32PairItem.Click += delegate
            {
                var th = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        string r = Esp32PairAndConnect();
                        tray.ShowBalloonTip(4000, "ESP32", r, ToolTipIcon.Info);
                    }
                    catch (Exception ex)
                    {
                        tray.ShowBalloonTip(6000, "ESP32 连接失败",
                            ex.Message + "（配对前先点板子屏幕「配对」）", ToolTipIcon.Warning);
                    }
                }));
                th.IsBackground = true;
                th.Start();
            };
            menu.Items.Add(esp32PairItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出小助手", null, delegate { tray.Visible = false; Environment.Exit(0); });
            menu.Opening += delegate
            {
                pauseItem.Checked = Paused;
                airplayToggleItem.Text = AirPlayRunning() ? "停止投屏" : "启动投屏";
            };
            tray.ContextMenuStrip = menu;
            try { string bak = Application.ExecutablePath + ".bak"; if (File.Exists(bak)) File.Delete(bak); } catch { }
            if (!IsTestMode)
            {
                var updateTimer = new System.Windows.Forms.Timer();
                updateTimer.Interval = 6 * 60 * 60 * 1000;
                updateTimer.Tick += delegate { CheckForUpdate(false); };
                updateTimer.Start();
                CheckForUpdate(false);
            }
            InitWorkMode();
            Log("START v" + Version + (IsTestMode ? " TEST datadir=" + AppDir : ""));
            StartScheduler();
            StartChannels();
            if (!IsTestMode)
            {
                StartEsp32AutoReconnect();
                StartEsp32Heartbeat();
                try { if (AirPlayRunning()) AirPlayStartWindowWatch(); } catch { }
            }
            // 更新成功/首次安装后的第一次启动自动弹出主窗口提示新版本，
            // 靠 lastseenversion 与当前 Version 比对；版本一致的日常自启保持进托盘。
            string lastSeen = ReadConfigValue("lastseenversion");
            bool versionChanged = !IsTestMode && lastSeen != Version;
            if (versionChanged)
            {
                bool freshInstall = string.IsNullOrEmpty(lastSeen) &&
                    !File.Exists(MqttConfigFile) && !File.Exists(ConfigFile);
                PendingStartupToast = freshInstall
                    ? "欢迎使用 Muse小助手 v" + Version + "，先确认一下 MQTT 设置"
                    : "已更新到 v" + Version;
                WriteConfigValue("lastseenversion", Version);
            }
            if (!silentMode || versionChanged) ShowMainWindow();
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
            if (!string.Equals(self, InstallPath, StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstallPath, true);
            bool autostartWasOff = TaskExists() && !AutostartEnabled();
            Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run --silent\" /sc onlogon /rl highest /f");
            Process.Start(InstallPath, "--run");
            if (autostartWasOff) Run("schtasks", "/change /tn MuseHelper /disable");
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
        WriteConfigValue("autoupdate", on ? "1" : "0");
    }

    // muse-helper-config.txt 是 key=value 一行一条；读写都保留其他键，
    // 免得改 autoupdate 时把 lastseenversion 冲掉（反之亦然）。
    static readonly object ConfigLock = new object();
    static string ReadConfigValue(string key)
    {
        lock (ConfigLock) return ReadConfigValueLocked(key);
    }
    static string ReadConfigValueLocked(string key)
    {
        try
        {
            if (!File.Exists(ConfigFile)) return null;
            foreach (string line in File.ReadAllLines(ConfigFile))
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim() == key)
                    return line.Substring(eq + 1).Trim();
            }
        }
        catch { }
        return null;
    }

    static void WriteConfigValue(string key, string value)
    {
        lock (ConfigLock) WriteConfigValueLocked(key, value);
    }
    static void WriteConfigValueLocked(string key, string value)
    {
        try
        {
            var lines = new List<string>();
            bool replaced = false;
            if (File.Exists(ConfigFile))
            {
                foreach (string line in File.ReadAllLines(ConfigFile))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim() == key)
                    {
                        if (!replaced) { lines.Add(key + "=" + value); replaced = true; }
                    }
                    else if (line.Trim().Length > 0) lines.Add(line);
                }
            }
            if (!replaced) lines.Add(key + "=" + value);
            AtomicWriteText(ConfigFile, string.Join("\r\n", lines.ToArray()) + "\r\n");
        }
        catch { }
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

    // 比较版本号：返回 >0 表示 a 比 b 新
    static int CompareVersions(string a, string b)
    {
        string[] pa = (a ?? "").Trim().TrimStart('v', 'V').Split('.');
        string[] pb = (b ?? "").Trim().TrimStart('v', 'V').Split('.');
        int n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            int x = 0, y = 0;
            if (i < pa.Length) int.TryParse(pa[i], out x);
            if (i < pb.Length) int.TryParse(pb[i], out y);
            if (x != y) return x > y ? 1 : -1;
        }
        return 0;
    }
    // 检查永远做（启动时 + 每 6 小时）；开关只决定查到新版后自动装还是只提示。手动检查弹窗确认。
    static bool TryParseReleaseJson(string json, out string latest, out string downloadUrl,
        out string digest, out string notes, out string htmlUrl)
    {
        latest = null; downloadUrl = null; digest = null; notes = null; htmlUrl = null;
        try
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 8 * 1024 * 1024;
            var root = ser.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) return false;
            object value;
            if (root.TryGetValue("tag_name", out value) && value != null)
                latest = value.ToString().Trim().TrimStart('v', 'V');
            if (root.TryGetValue("body", out value) && value != null) notes = value.ToString();
            if (root.TryGetValue("html_url", out value) && value != null) htmlUrl = value.ToString();
            object assetsObj;
            if (root.TryGetValue("assets", out assetsObj))
            {
                var assets = assetsObj as object[];
                if (assets != null)
                {
                    foreach (object assetObj in assets)
                    {
                        var asset = assetObj as Dictionary<string, object>;
                        if (asset == null) continue;
                        string name = "", url = "", assetDigest = "";
                        if (asset.TryGetValue("name", out value) && value != null) name = value.ToString();
                        if (asset.TryGetValue("browser_download_url", out value) && value != null) url = value.ToString();
                        if (asset.TryGetValue("digest", out value) && value != null) assetDigest = value.ToString();
                        if (name.Equals("MuseHelper.exe", StringComparison.OrdinalIgnoreCase) && url.Length > 0)
                        {
                            downloadUrl = url;
                            if (assetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                digest = assetDigest.Substring(7).ToLowerInvariant();
                            break;
                        }
                    }
                }
            }
            return !string.IsNullOrEmpty(latest);
        }
        catch { return false; }
    }

    static void CheckForUpdate(bool manual)
    {
        if (Interlocked.Exchange(ref UpdateCheckRunning, 1) != 0) return;
        var thread = new Thread(new ThreadStart(delegate
        {
            // 手动检查先弹窗显示加载状态，再发网络请求填充结果
            if (manual) ShowUpdateDialogLoading();
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                string latest = null;
                string downloadUrl = null;
                string digest = null;
                string notes = null;
                string htmlUrl = null;
                try
                {
                    string json;
                    var apiReq = (HttpWebRequest)WebRequest.Create(UpdateApi);
                    apiReq.UserAgent = "MuseHelper/" + Version;
                    apiReq.Accept = "application/vnd.github+json";
                    apiReq.Timeout = 15000;
                    apiReq.ReadWriteTimeout = 15000;
                    using (var resp = (HttpWebResponse)apiReq.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8, true))
                        json = sr.ReadToEnd();
                    if (!TryParseReleaseJson(json, out latest, out downloadUrl, out digest, out notes, out htmlUrl))
                        throw new Exception("GitHub Release JSON 格式无效或缺少版本号");
                }
                catch (Exception ex) { latest = null; downloadUrl = null; digest = null; notes = null; htmlUrl = null; Log("update api failed: " + ex.Message); }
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
                        if (m == null || !m.Success) { if (manual) { FillUpdateDialog(null, null, null, false, "检查更新失败，没拿到版本信息。"); WaitUpdateDialog(); } return; }
                        latest = m.Groups[1].Value;
                    }
                    downloadUrl = "https://github.com/mobaiit/muse-helper/releases/download/v" + latest + "/MuseHelper.exe";
                    digest = null;
                }

                if (htmlUrl == null) htmlUrl = "https://github.com/mobaiit/muse-helper/releases/tag/v" + latest;
                LatestNotes = notes;
                LatestReleaseUrl = htmlUrl;

                // v1.3.0 起改为只升级到更高的版本号：自定义界面版不会被旧 Release 反向覆盖。
                if (CompareVersions(latest, Version) <= 0)
                {
                    LatestVersion = null;
                    if (manual) { FillUpdateDialog(latest, notes, htmlUrl, false, null); WaitUpdateDialog(); }
                    return;
                }
                LatestVersion = latest;

                if (manual)
                {
                    FillUpdateDialog(latest, notes, htmlUrl, true, null);
                    if (WaitUpdateDialog()) ApplyUpdate(latest, downloadUrl, digest);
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
                if (manual) { FillUpdateDialog(null, null, null, false, "检查更新失败：" + ex.Message); WaitUpdateDialog(); }
            }
            finally { Interlocked.Exchange(ref UpdateCheckRunning, 0); }
        }));
        thread.IsBackground = true;
        thread.Start();
    }

    // GitHub release JSON 字符串反转义（\n \r \t \" \\ \uXXXX 等）
    static string JsonUnescape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
            char n = s[++i];
            if (n == 'n') sb.Append('\n');
            else if (n == 'r') sb.Append('\r');
            else if (n == 't') sb.Append('\t');
            else if (n == '"') sb.Append('"');
            else if (n == '\\') sb.Append('\\');
            else if (n == '/') sb.Append('/');
            else if (n == 'b') sb.Append('\b');
            else if (n == 'f') sb.Append('\f');
            else if (n == 'u')
            {
                int code;
                if (i + 4 < s.Length && int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out code))
                { sb.Append((char)code); i += 4; }
            }
            else sb.Append(n);
        }
        return sb.ToString();
    }

    static void ShowUpdateMessage(string text)
    {
        try { MessageBox.Show(text, "Muse小助手 v" + Version, MessageBoxButtons.OK, MessageBoxIcon.Information); } catch { }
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
            Process.Start(current, "--run --silent");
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
                Run("schtasks", "/create /tn MuseHelper /tr \"\\\"" + InstallPath + "\\\" --run --silent\" /sc onlogon /rl highest /f");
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

    static void SaveProcessedId(string id, HashSet<string> set, string source)
    {
        try
        {
          lock (ProcessedLock)
          {
            set.Add(id);
            // 非文件通道去重只放内存不落盘（重启清空）；
            // 文件兼容通道按原逻辑写 processed 文件。
            if (!IsFileSource(source))
            {
                if (set.Count > 500)
                {
                    var old = new List<string>(set);
                    for (int i = 0; i < old.Count - 500; i++) set.Remove(old[i]);
                }
                return;
            }
            var list = new List<string>(set);
            if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
            File.WriteAllLines(ProcessedFile, list.ToArray());
          }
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

    static void CleanupQueueDoneFiles()
    {
        try
        {
            if (!Directory.Exists(QueueDir)) return;
            DateTime cutoff = DateTime.Now.AddDays(-7);
            var files = new List<FileInfo>();
            foreach (string path in Directory.GetFiles(QueueDir, "*.done"))
            {
                try { files.Add(new FileInfo(path)); } catch { }
            }
            files.Sort(delegate(FileInfo a, FileInfo b)
            {
                return b.LastWriteTime.CompareTo(a.LastWriteTime);
            });
            for (int i = 0; i < files.Count; i++)
            {
                try { if (files[i].LastWriteTime < cutoff || i >= 200) files[i].Delete(); }
                catch { }
            }
        }
        catch { }
    }

    static bool IsInputCommand(string t)
    {
        return SchedulerCore.IsInputCommandName(t);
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

    // 每条指令执行前：暂停只挡输入域指令——status/只读/ps/esp32/airplay
    // 暂停时照常执行（与旧 ReadOnly 放行语义对齐并扩展到 ps/esp32/airplay，
    // 它们不抢主人键鼠）；输入指令中途被暂停就等恢复，等待有界：
    // 批次过期就放弃剩余指令回执，不无限挂住执行器。
    // 输入指令等用户停手 1.2 秒再动手，不跟主人抢键鼠；等用户最多 120 秒，
    // 超时该条指令失败、本批后续输入指令直接失败，不再每条干等。
    // 本函数在取域锁之前调用：等暂停/等用户时不占输入锁，
    // 不挡其他智能体 #wait-user 0 的输入指令。
    static void WaitBeforeCommand(BatchTask task, string t)
    {
        // 暂停 = 全部拒绝：任何指令（含 status/截图/ps/ESP32/投屏）
        // 都不执行、不等待恢复；批次中途被暂停，剩余指令直接失败。
        if (Paused)
            throw new Exception("paused: 主人已暂停，全部指令拒绝执行，恢复后再发");
        if (SchedulerCore.DomainOf(t) != CommandDomain.Input) return;
        if (task.WaitUser)
        {
            if (task.UserWaitTimedOut)
                throw new Exception("等待用户停手已超时，本批输入指令跳过");
            var waitStart = DateTime.UtcNow;
            while (UserActiveRecently())
            {
                SetExecutingPhase(task, "等待用户停手");
                TouchExecutorHeartbeat();
                if ((DateTime.UtcNow - waitStart).TotalSeconds > 120)
                {
                    task.UserWaitTimedOut = true;
                    throw new Exception("等待用户停手超过 120 秒，指令跳过");
                }
                Thread.Sleep(250);
                if (Paused)
                    throw new Exception("paused: 主人已暂停，全部指令拒绝执行，恢复后再发");
            }
        }
        string desc = DescribeForLog(t);
        if (desc.Length > 24) desc = desc.Substring(0, 24);
        SetExecutingPhase(task, "执行中：" + desc);
    }

    static string RunPs(string cmd, int timeoutMs)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(cmd ?? ""));
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + encoded);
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
            WriteOut(partial);
            throw new Exception("ps 超时 " + timeoutMs + "ms，已终止");
        }
        proc.WaitForExit();
        string outText;
        lock (sb) outText = sb.ToString();
        WriteOut(outText);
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
            Thread.Sleep(RndNext(120, 300));
            SetCursorPos(tx, ty);
            Thread.Sleep(RndNext(80, 220));
            mouse_event(2, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(RndNext(50, 130));
            mouse_event(4, 0, 0, 0, IntPtr.Zero);
            MarkHelperInput();
            Thread.Sleep(RndNext(150, 450));
        }
        else if ((p[0] == "rclick" || p[0] == "dblclick") && p.Length >= 3)
        {
            int tx = int.Parse(p[1]);
            int ty = int.Parse(p[2]);
            SetCursorPos(tx, ty);
            Thread.Sleep(RndNext(80, 200));
            if (p[0] == "rclick")
            {
                mouse_event(8, 0, 0, 0, IntPtr.Zero);
                Thread.Sleep(RndNext(50, 120));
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
            Thread.Sleep(RndNext(150, 400));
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
                WriteOut(
                    "version=" + Version + "\r\nmode=" + WorkMode +
                    "\r\ntestmode=" + IsTestMode +
                    "\r\nautostart=" + (IsTestMode ? false : AutostartCache) +
                    "\r\nautoupdate=" + (IsTestMode ? false : AutoUpdateEnabled()) +
                    "\r\nscreen=" + b.Width + "x" + b.Height +
                    "\r\npaused=" + Paused + "\r\nstate=" + CurrentState + "\r\nmqtt=" + MqttState +
                    "\r\nqueue=" + QueueCount +
                    "\r\nqueue_head=" + QueueHead +
                    "\r\nqueue_wait_sec=" + QueueWaitSec +
                    "\r\nqueue_blocked=" + (QueueBlockedReason.Length > 0 ? QueueBlockedReason : "-") +
                    "\r\nexecutor=" + ExecutorStateText() +
                    "\r\nchannels=" + ChannelStatusSummary() +
                    "\r\nmachine=" + MachineId() +
                    "\r\nesp32=" + Esp32StatusLine() +
                    "\r\nairplay=" + AirPlayStatusLine() +
                    "\r\ndir=" + AppDir + "\r\n");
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
            IDataObject previous = null;
            bool clipboardSet = false;
            var th = new Thread(() =>
            {
                try
                {
                    previous = Clipboard.GetDataObject();
                    Clipboard.SetText(text);
                    clipboardSet = true;
                }
                catch { }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.Start(); if (!th.Join(5000)) throw new Exception("写入剪贴板超时");
            if (!clipboardSet) throw new Exception("无法写入剪贴板");
            Thread.Sleep(200);
            try
            {
                SendKeys.SendWait("^v");
                MarkHelperInput();
            }
            finally
            {
                var restore = new Thread(() =>
                {
                    try
                    {
                        if (Clipboard.ContainsText() && Clipboard.GetText() == text)
                        {
                            if (previous != null) Clipboard.SetDataObject(previous, true);
                            else Clipboard.Clear();
                        }
                    }
                    catch { }
                });
                restore.SetApartmentState(ApartmentState.STA);
                restore.Start(); restore.Join(3000);
            }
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
        else if (p[0] == "esp32" && p.Length >= 2)
        {
            // esp32 scan|pair [名字片段]|connect [名字片段]|disconnect|status，
            // 或直接发板子指令：esp32 ping / home / move 200 0 / click
            string sub = t.Substring(6).Trim();
            string result;
            if (sub == "scan") result = Esp32ScanText();
            else if (sub == "pair" || sub.StartsWith("pair "))
                result = Esp32Connect(sub.Length > 4 ? sub.Substring(5).Trim() : "");  // pair 指令保留兼容，内部统一连接/自动配对
            else if (sub == "connect" || sub.StartsWith("connect "))
                result = Esp32Connect(sub.Length > 7 ? sub.Substring(8).Trim() : "");
            else if (sub == "disconnect") { Esp32Disconnect(); result = "已手动断开（自动重连已停）"; }
            else if (sub == "status") result = Esp32StatusLine();
            else result = Esp32Command(sub);
            WriteOut("esp32=" + Esp32StatusLine() + "\r\nreply=" + result + "\r\n");
        }
        else if (p[0] == "airplay" && p.Length >= 2)
        {
            // airplay start|stop|status：投屏组件（UxPlay）启停与状态
            string sub = p[1].ToLowerInvariant();
            string result;
            if (sub == "start") result = AirPlayStart();
            else if (sub == "stop") result = AirPlayStop();
            else if (sub == "status") result = AirPlayStatusLine();
            else if (sub == "install") result = AirPlayInstall(null);
            else if (sub == "uninstall") result = AirPlayUninstall();
            else if (sub == "set")
            {
                string rest = t.Length > 12 ? t.Substring(12).Trim() : "";
                result = AirPlaySetParams(rest);
            }
            else if (sub == "diag") result = AirPlayDiagnose();
            else throw new Exception("airplay 只支持 install|uninstall|start|stop|status|diag|set key=value");
            WriteOut("airplay=" + AirPlayStatusLine() +
                     "\r\nparams=" + AirPlayParamsLine() +
                     "\r\nreply=" + result + "\r\n");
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
            if (cw <= 0 || ch <= 0) throw new Exception("截图区域宽高必须大于 0");
            using (var bmp = new Bitmap(cw, ch))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(cx, cy, 0, 0, bmp.Size);
                int outW = region ? Math.Min(cw, 1600) : 1280;
                int outH = region ? Math.Max(1, ch * outW / cw) : 720;
                using (var small = new Bitmap(bmp, outW, outH))
                {
                    ImageCodecInfo enc = null;
                    foreach (ImageCodecInfo item in ImageCodecInfo.GetImageEncoders())
                        if (string.Equals(item.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase)) { enc = item; break; }
                    if (enc == null) throw new Exception("系统没有可用的 JPEG 编码器");
                    var par = new EncoderParameters(1);
                    par.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                    if (CurrentTask != null && !IsFileSource(CurrentTask.Source))
                    {
                        // 非文件通道截图只进内存随本批回执发回，不写 shot 文件
                        using (var ms = new MemoryStream())
                        {
                            small.Save(ms, enc, par);
                            CurrentTask.ShotBase64 = Convert.ToBase64String(ms.ToArray());
                        }
                    }
                    else
                    {
                        using (var ms = new MemoryStream())
                        {
                            small.Save(ms, enc, par);
                            // 文件通道截图共用一个 shot 文件：并行抓屏时串行落盘防替换竞态
                            lock (FileOutputLock)
                                AtomicWriteBytes(ShotFile, ms.ToArray());
                        }
                    }
                }
            }
        }
        else
        {
            throw new Exception("不认识或参数不全的指令: " + DescribeForLog(t));
        }
    }

    // ---------- 任务调度与执行 ----------
    // 结构：通道（MQTT 读线程/文件扫描）只负责验签、建任务、入队；
    // 调度器（ExecutorLoop）集中管规则（同智能体保序、暂停只挡纯输入批次、
    // 过期丢弃、队列上限、域饱和暂缓派发），可同时派发多批给不同智能体并行；
    // 每批一个执行线程，批内指令顺序执行、逐条取所属资源域的公平锁
    // （只读无锁、输入/shell/esp32/airplay 各一域），不整批占大锁。
    // status 走独立只读通道（StatusLoop 派发，跨智能体并行、同智能体保序），
    // 不进普通队列、不挡普通批次。连接线程只管连接/心跳/重连，不兼任执行。
    // 输出随任务对象走。锁顺序固定：FileScanLock -> SchedulerLock ->
    // ExecutingLock；ProcessedLock/ZombieLock/StateLock/域锁只在最内层单独拿，
    // 不反向嵌套，避免死锁。
    static readonly object SchedulerLock = new object();
    // 文件扫描与手动清理互斥：清理删 .cmd 文件时扫描线程不能同时读文件入队，
    // 否则已清理的批次会在清理后又进队列。锁顺序固定 FileScanLock -> SchedulerLock。
    static readonly object FileScanLock = new object();
    static readonly List<BatchTask> TaskQueue = new List<BatchTask>();
    static readonly List<BatchTask> StatusQueue = new List<BatchTask>();
    static readonly HashSet<string> QueuedIds = new HashSet<string>();
    static readonly AutoResetEvent SchedulerWake = new AutoResetEvent(false);
    static readonly AutoResetEvent StatusWake = new AutoResetEvent(false);
    static int SchedulerEpoch = 1;        // 模式切换推进：旧代次任务不执行
    static int MqttConnectionSeq = 0;     // MQTT 连接代次：旧连接任务不执行
    static long NextTaskSeq = 0;          // 入队序号（SchedulerLock 内赋值）
    static long ExecutorHeartbeatTicks = DateTime.UtcNow.Ticks;
    // 兼容字段：最近派发且仍在跑的一批。Channels.CurrentOperatorText 旧版读它；
    // 多智能体显示应改读 RunningTasksSnapshot()（见汇报的对齐点）。
    static volatile BatchTask ExecutorCurrentTask = null;
    static volatile string ExecutorCurrentCommand = "";
    static bool SchedulerStarted = false;

    // 资源域公平锁：同域串行、跨智能体轮转。只读域无锁。
    static readonly FairDomainLock InputDomainLock = new FairDomainLock();
    static readonly FairDomainLock ShellDomainLock = new FairDomainLock();
    static readonly FairDomainLock Esp32DomainLock = new FairDomainLock();
    static readonly FairDomainLock AirPlayDomainLock = new FairDomainLock();

    static FairDomainLock DomainLockOf(CommandDomain domain)
    {
        switch (domain)
        {
            case CommandDomain.Input: return InputDomainLock;
            case CommandDomain.Shell: return ShellDomainLock;
            case CommandDomain.Esp32: return Esp32DomainLock;
            case CommandDomain.AirPlay: return AirPlayDomainLock;
            default: return null;
        }
    }

    // 超时隔离的僵尸指令，按域登记：僵尸只堵它所属的域，
    // 其他域与只读/status 照常。僵尸线程真正结束（域锁令牌随之释放）后自动恢复。
    class ZombieInfo { public Thread Worker; public string Desc; }
    static readonly object ZombieLock = new object();
    static readonly Dictionary<CommandDomain, ZombieInfo> DomainZombies =
        new Dictionary<CommandDomain, ZombieInfo>();

    static void TouchExecutorHeartbeat()
    {
        Interlocked.Exchange(ref ExecutorHeartbeatTicks, DateTime.UtcNow.Ticks);
    }

    static bool DomainBlockedByZombie(CommandDomain domain, out string desc)
    {
        desc = "";
        lock (ZombieLock)
        {
            ZombieInfo z;
            if (!DomainZombies.TryGetValue(domain, out z)) return false;
            if (z.Worker != null && z.Worker.IsAlive) { desc = z.Desc; return true; }
            DomainZombies.Remove(domain); // 僵尸已结束，清理登记
            return false;
        }
    }

    static bool InputBlockedByZombie()
    {
        string desc;
        return DomainBlockedByZombie(CommandDomain.Input, out desc);
    }

    // 当前执行集合：多批并行时顶部状态/status/日志都从这里读。
    class ExecutingInfo
    {
        public BatchTask Task;
        public string AgentKey;
        public bool IsStatus;
        public string Phase = "";            // 执行中：<指令> / 已暂停 / 等待用户停手 / 等待<域>锁
        public string CurrentCommand = "";   // DescribeForLog 过的指令（不含明文）
        public CommandDomain CurrentDomain = CommandDomain.None;
        public long CommandStartedTicks;
        public long StartedTicks;
    }
    static readonly object ExecutingLock = new object();
    static readonly Dictionary<BatchTask, ExecutingInfo> ExecutingTasks =
        new Dictionary<BatchTask, ExecutingInfo>();
    // 以下计数/集合只在 SchedulerLock 内改（派发与收尾各一次）。
    static readonly HashSet<string> RunningAgents = new HashSet<string>();
    static readonly HashSet<string> RunningStatusAgents = new HashSet<string>();
    static int RunningBatchCount = 0;
    static int RunningStatusCount = 0;

    static int ExecutorRunningCount()
    {
        lock (ExecutingLock)
        {
            int n = 0;
            foreach (ExecutingInfo info in ExecutingTasks.Values)
                if (!info.IsStatus) n++;
            return n;
        }
    }

    // 正在执行的普通批次快照（按入队顺序）。Channels 顶部状态用它
    // 显示多个智能体同时操作；status 批次不计（与旧语义一致）。
    static List<BatchTask> RunningTasksSnapshot()
    {
        var list = new List<BatchTask>();
        lock (ExecutingLock)
        {
            foreach (ExecutingInfo info in ExecutingTasks.Values)
                if (!info.IsStatus) list.Add(info.Task);
        }
        list.Sort(delegate(BatchTask a, BatchTask b) { return a.Seq.CompareTo(b.Seq); });
        return list;
    }

    // 把当前执行集合快照喂给 Channels.CurrentOperatorText（顶部状态
    // 显示多个智能体同时操作）。派发与收尾时各调一次。
    static void PublishExecutingSnapshot()
    {
        SetExecutingTasks(RunningTasksSnapshot().ToArray());
    }

    static List<ExecutingInfo> ExecutingSnapshot()
    {
        var list = new List<ExecutingInfo>();
        lock (ExecutingLock)
        {
            foreach (ExecutingInfo info in ExecutingTasks.Values)
                if (!info.IsStatus) list.Add(info);
        }
        list.Sort(delegate(ExecutingInfo a, ExecutingInfo b)
        {
            return a.Task.Seq.CompareTo(b.Task.Seq);
        });
        return list;
    }

    static string DeriveTrayState()
    {
        List<ExecutingInfo> infos = ExecutingSnapshot();
        if (infos.Count == 0) return Paused ? "已暂停" : "空闲";
        if (infos.Count > 1) return "执行中：" + infos.Count + "批并行";
        if (infos[0].Phase.Length > 0) return infos[0].Phase;
        return "执行中";
    }

    static void SetExecutingPhase(BatchTask task, string phase)
    {
        bool changed = false;
        lock (ExecutingLock)
        {
            ExecutingInfo info;
            if (ExecutingTasks.TryGetValue(task, out info) && info.Phase != phase)
            {
                info.Phase = phase;
                changed = true;
            }
        }
        if (changed) RefreshTrayState();
    }

    static void SetExecutingCommand(BatchTask task, string desc, CommandDomain domain)
    {
        ExecutorCurrentCommand = desc;
        string shortDesc = desc.Length > 24 ? desc.Substring(0, 24) : desc;
        bool changed = false;
        lock (ExecutingLock)
        {
            ExecutingInfo info;
            if (ExecutingTasks.TryGetValue(task, out info))
            {
                info.CurrentCommand = desc;
                info.CurrentDomain = domain;
                info.CommandStartedTicks = DateTime.UtcNow.Ticks;
                string phase = "执行中：" + shortDesc;
                if (info.Phase != phase) { info.Phase = phase; changed = true; }
            }
        }
        if (changed) RefreshTrayState();
    }

    static BatchTask CreateTask(string raw, string source, long tsUnix, int connectionId,
        Action<BatchTask> reply)
    {
        var lines = new List<string>((raw ?? "").Split(new char[] { '\r', '\n' }));
        string id; int timeoutMs; bool keepFocus; bool waitUser; List<string> commands;
        ParseBatchHeader(lines, out id, out timeoutMs, out keepFocus, out waitUser, out commands);
        DateTime now = DateTime.UtcNow;
        DateTime expires = now.AddSeconds(SchedulerCore.QueueTtlSeconds);
        if (tsUnix > 0)
        {
            DateTime tsExpires = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                .AddSeconds(tsUnix + SchedulerCore.QueueTtlSeconds);
            if (tsExpires < expires) expires = tsExpires;
        }
        return new BatchTask
        {
            Id = id,
            Source = source,
            AgentKey = SchedulerCore.AgentKeyOfSource(source),
            Raw = raw,
            Commands = commands,
            TimeoutMs = timeoutMs,
            KeepFocus = keepFocus,
            WaitUser = waitUser,
            Kind = SchedulerCore.Classify(commands),
            EnqueuedUtc = now,
            ExpiresUtc = expires,
            ConnectionId = connectionId,
            Epoch = SchedulerEpoch,
            Reply = reply
        };
    }

    static string TaskReceiptHead(BatchTask task)
    {
        return DateTime.Now.ToString("o") + "\r\nid=" + (task.Id ?? "-") + "\r\n";
    }

    static void FinishDroppedTask(BatchTask task, string result, string detail, bool markProcessed)
    {
        task.DropResult = result;
        task.Receipt = TaskReceiptHead(task) + "result=" + result + "\r\nsource=" + task.Source +
                       "\r\n" + detail + "\r\n";
        Log("BATCH " + result + " source=" + task.Source +
            " agent=" + SchedulerCore.AgentKeyOf(task) +
            (task.Id == null ? "" : " id=" + task.Id) + " " + detail);
        if (markProcessed && task.Id != null && ProcessedIds != null)
            SaveProcessedId(task.Id, ProcessedIds, task.Source);
        lock (SchedulerLock)
        {
            if (task.Queued && task.Id != null) QueuedIds.Remove(task.Id);
            task.Queued = false;
        }
        ReplyTask(task);
    }

    static void ReplyTask(BatchTask task)
    {
        try { if (task.Reply != null) task.Reply(task); }
        catch (Exception ex) { Log("BATCH reply failed source=" + task.Source + ": " + ex.Message); }
    }

    // 入队：空/重复/过期/超限立即丢弃并回执（不留队、不无声堆积），
    // 其余进调度队列。status-only 进独立只读队列，不堵普通队列。
    // 队列上限仍按排队批数算（64/16），正在执行的批次不占排队名额（旧语义）。
    static void EnqueueTask(BatchTask task)
    {
        string drop = null, detail = null;
        bool mark = false;
        lock (SchedulerLock)
        {
            if (ProcessedIds == null) ProcessedIds = new HashSet<string>();
            if (string.IsNullOrEmpty(task.AgentKey))
                task.AgentKey = SchedulerCore.AgentKeyOfSource(task.Source);
            task.Seq = ++NextTaskSeq;
            bool duplicate = task.Id != null &&
                (QueuedIds.Contains(task.Id) || ProcessedContains(task.Id));
            if (Paused)
            { drop = "paused"; detail = "PAUSED 主人已暂停，全部指令拒绝执行（包括 status/截图/ps/ESP32/投屏），恢复后再发"; }
            else if (task.Kind == BatchKind.Empty)
            { drop = "empty"; detail = "EMPTY 批次里没有有效指令，已丢弃"; mark = true; }
            else if (duplicate)
            { drop = "duplicate"; detail = "DUPLICATE id=" + task.Id + " 已执行过，跳过"; }
            else if (SchedulerCore.IsExpired(task, DateTime.UtcNow))
            { drop = "expired"; detail = "EXPIRED 批次已超过有效期，未执行"; }
            else if (!SchedulerCore.CanEnqueue(
                         task.Kind == BatchKind.StatusOnly ? StatusQueue.Count : TaskQueue.Count,
                         task.Kind))
            {
                drop = "queue-full";
                detail = "QUEUE-FULL 队列已满（上限 " +
                    (task.Kind == BatchKind.StatusOnly
                        ? SchedulerCore.MaxStatusTasks : SchedulerCore.MaxQueuedTasks) +
                    "），批次未执行，可稍后重试";
            }
            else
            {
                task.Queued = true;
                if (task.Id != null) QueuedIds.Add(task.Id);
                if (task.Kind == BatchKind.StatusOnly) StatusQueue.Add(task);
                else TaskQueue.Add(task);
            }
        }
        RefreshQueueHealth();
        if (drop != null) { FinishDroppedTask(task, drop, detail, mark); return; }
        if (task.Kind == BatchKind.StatusOnly) StatusWake.Set();
        else SchedulerWake.Set();
    }

    static bool ProcessedContains(string id)
    {
        lock (ProcessedLock)
            return ProcessedIds != null && ProcessedIds.Contains(id);
    }

    // 刷新队列健康状态（条数/队头/等待/堵住原因），status 与界面共用。
    // 调用方不得持有 SchedulerLock（本函数自己拿）。
    static void RefreshQueueHealth()
    {
        // 文件模式下还没被扫描入队的 .cmd 文件也算等待执行，
        // 界面条数、清理按钮可用状态与 status 的 queue 都包含它们。
        string[] pendingFiles = ChannelEnabled("file") ? PendingQueueFiles() : new string[0];
        lock (SchedulerLock)
        {
            QueueCount = TaskQueue.Count + StatusQueue.Count + pendingFiles.Length;
            if (TaskQueue.Count == 0)
            {
                if (StatusQueue.Count > 0)
                {
                    QueueHead = "status:id=" + (StatusQueue[0].Id ?? "-");
                    QueueWaitSec = (int)(DateTime.UtcNow - StatusQueue[0].EnqueuedUtc).TotalSeconds;
                }
                else if (pendingFiles.Length > 0)
                {
                    QueueHead = "file:" + Path.GetFileName(pendingFiles[0]);
                    QueueWaitSec = 0;
                }
                else
                {
                    QueueHead = "-";
                    QueueWaitSec = 0;
                }
                QueueBlockedReason = "";
                return;
            }
            BatchTask head = TaskQueue[0];
            int wait = (int)(DateTime.UtcNow - head.EnqueuedUtc).TotalSeconds;
            QueueWaitSec = wait;
            string reason = "";
            string zombieDesc;
            if (DomainBlockedByZombie(CommandDomain.Input, out zombieDesc) &&
                SchedulerCore.IsAllInputCommands(head.Commands))
                reason = "stuck:" + zombieDesc;
            else if (Paused && SchedulerCore.IsAllInputCommands(head.Commands))
                reason = "paused";
            else if (RunningBatchCount > 0 && wait > 60) reason = "executing";
            QueueHead = (reason.Length > 0 ? reason + ":" : "") + "id=" + (head.Id ?? "-");
            QueueBlockedReason = reason;
        }
    }

    // status 的 executor= 字段（协议值保持英文）：idle /
    // running:<批数>[<智能体>:<指令>:<秒>s,...] /
    // stuck:<域>:<指令>（可与 running 并存，用 ; 连接）。
    // 指令描述经 DescribeForLog，type/ps 只记长度不记明文。
    static string ExecutorStateText()
    {
        var parts = new List<string>();
        lock (ZombieLock)
        {
            var dead = new List<CommandDomain>();
            foreach (KeyValuePair<CommandDomain, ZombieInfo> kv in DomainZombies)
            {
                if (kv.Value.Worker != null && kv.Value.Worker.IsAlive)
                    parts.Add("stuck:" + SchedulerCore.DomainName(kv.Key) + ":" + kv.Value.Desc);
                else dead.Add(kv.Key);
            }
            foreach (CommandDomain d in dead) DomainZombies.Remove(d);
        }
        List<ExecutingInfo> infos = ExecutingSnapshot();
        if (infos.Count > 0)
        {
            var items = new List<string>();
            foreach (ExecutingInfo info in infos)
            {
                int sec = info.CommandStartedTicks == 0 ? 0
                    : (int)((DateTime.UtcNow.Ticks - info.CommandStartedTicks) / TimeSpan.TicksPerSecond);
                items.Add(info.AgentKey + ":" +
                          (info.CurrentCommand.Length > 0 ? info.CurrentCommand : "-") +
                          ":" + sec + "s");
            }
            parts.Add("running:" + infos.Count + "[" + string.Join(",", items.ToArray()) + "]");
        }
        if (parts.Count == 0) return "idle";
        return string.Join(";", parts.ToArray());
    }

    static bool IsQueueStuck()
    {
        RefreshQueueHealth();
        return QueueBlockedReason.StartsWith("stuck") ||
               (QueueCount > 0 && QueueWaitSec > 60 && QueueBlockedReason != "paused");
    }

    // 已派发但还没真正执行任何指令的批次（多为等域锁/等暂停）：
    // 清理/通道切换时给它们打取消标记，执行线程在第一条指令真正
    // 开始前检查到就回执取消结果；已开始执行的批次不受影响（旧语义）。
    // 与 StartedAnyCommand 的置位同在 ExecutingLock 内，判定原子。
    static int CancelNotStartedRunning(Func<BatchTask, bool> match,
        string result, string detail)
    {
        int count = 0;
        lock (ExecutingLock)
        {
            foreach (ExecutingInfo info in ExecutingTasks.Values)
            {
                BatchTask t = info.Task;
                if (t.StartedAnyCommand || t.CancelRequested) continue;
                if (match != null && !match(t)) continue;
                t.CancelResult = result;
                t.CancelDetail = detail;
                t.CancelRequested = true;
                count++;
            }
        }
        if (count > 0) { SchedulerWake.Set(); StatusWake.Set(); }
        return count;
    }

    // 模式切换/连接断开时清掉排队任务：旧队列丢弃防重放（原语义保持），
    // 每条都回执 dropped，不无声消失。正在执行的任务跑完为止；
    // 已派发未开始的同样取消（并行派发后这类批次比旧版多，不能漏）。
    static void ClearSchedulerTasks(string reason)
    {
        var dropped = new List<BatchTask>();
        lock (SchedulerLock)
        {
            SchedulerEpoch++;
            dropped.AddRange(TaskQueue);
            dropped.AddRange(StatusQueue);
            TaskQueue.Clear();
            StatusQueue.Clear();
        }
        CancelNotStartedRunning(null, "dropped",
            "DROPPED " + reason + "，批次未执行");
        RefreshQueueHealth();
        foreach (BatchTask t in dropped)
            FinishDroppedTask(t, "dropped", "DROPPED " + reason + "，排队批次未执行", false);
        SchedulerWake.Set();
        StatusWake.Set();
    }

    static void ClearMqttTasks(int connectionId, string reason)
    {
        var dropped = new List<BatchTask>();
        lock (SchedulerLock)
        {
            for (int i = TaskQueue.Count - 1; i >= 0; i--)
                if (TaskQueue[i].Source != null && TaskQueue[i].Source.StartsWith("ch:mqtt") && TaskQueue[i].ConnectionId == connectionId)
                { dropped.Add(TaskQueue[i]); TaskQueue.RemoveAt(i); }
            for (int i = StatusQueue.Count - 1; i >= 0; i--)
                if (StatusQueue[i].Source != null && StatusQueue[i].Source.StartsWith("ch:mqtt") && StatusQueue[i].ConnectionId == connectionId)
                { dropped.Add(StatusQueue[i]); StatusQueue.RemoveAt(i); }
            foreach (BatchTask t in dropped)
            {
                if (t.Id != null) QueuedIds.Remove(t.Id);
                t.Queued = false;
            }
        }
        CancelNotStartedRunning(
            delegate(BatchTask t)
            {
                return t.Source != null && t.Source.StartsWith("ch:mqtt") &&
                       t.ConnectionId == connectionId;
            },
            "dropped", "DROPPED " + reason + "，批次未执行");
        RefreshQueueHealth();
        foreach (BatchTask t in dropped)
            Log("BATCH dropped source=mqtt id=" + (t.Id ?? "-") + " " + reason);
        SchedulerWake.Set();
        StatusWake.Set();
    }

    // 用户在运行状态页点「清理」：清掉所有等待执行的排队指令，立即生效不确认。
    // MQTT 模式清普通队列与 status 队列中尚未执行的任务，逐条回执 result=cleared；
    // 文件模式另删队列目录里等待执行的 .cmd 文件（写同名 .done 回执 cleared）
    // 并清空旧指令文件，不动 done 回执和用户其他文件。
    // 已派发但还没开始执行任何指令的批次一并取消回执 cleared；
    // 已开始执行的那一批不受影响。暂停状态不变（清理不等于恢复执行），
    // 清理后新指令照常入队。返回清理条数。回执在锁外发送，
    // 避免发布慢时堵住入队/出队。
    // 暂停开关统一入口：暂停即全部拒绝——新批次在 EnqueueTask 直接
    // 回 paused，已排队/已派发未开始的批次一并拒绝清空（result=paused），
    // 恢复后不会补执行。正在执行的那条指令不强杀，剩余指令在
    // WaitBeforeCommand 被拒。
    static void SetPaused(bool paused)
    {
        if (Paused == paused) return;
        Paused = paused;
        if (!paused) { Log("PAUSE resumed"); return; }
        int n = ClearQueuedTasks("paused",
            "PAUSED 主人已暂停，排队批次拒绝执行，恢复后不补执行");
        Log("PAUSE on: all commands rejected, " + n + " queued task(s) rejected");
    }

    static int ClearQueuedTasks()
    {
        return ClearQueuedTasks("cleared", null);
    }

    static int ClearQueuedTasks(string result, string detailOverride)
    {
        var cleared = new List<BatchTask>();
        int fileCleared = 0;
        lock (FileScanLock)
        {
            if (ChannelEnabled("file"))
            {
                foreach (string queueFile in PendingQueueFiles())
                {
                    try { File.Delete(queueFile); }
                    catch { continue; }
                    fileCleared++;
                    string src = "queue:" + Path.GetFileName(queueFile);
                    string receipt = DateTime.Now.ToString("o") +
                        "\r\nid=-\r\nresult=" + result + "\r\nsource=" + src +
                        "\r\n" + (detailOverride ?? "CLEARED 已被用户清理，排队批次未执行") + "\r\n";
                    try { AtomicWriteText(Path.ChangeExtension(queueFile, ".done"), receipt); } catch { }
                    try { AtomicWriteText(DoneFile, receipt); } catch { }
                }
                try
                {
                    if (File.Exists(CmdFile) && File.ReadAllText(CmdFile).Trim().Length > 0)
                    {
                        File.WriteAllText(CmdFile, "");
                        fileCleared++;
                        string receipt = DateTime.Now.ToString("o") +
                            "\r\nid=-\r\nresult=" + result + "\r\nsource=cmd-file" +
                            "\r\n" + (detailOverride ?? "CLEARED 已被用户清理，排队批次未执行") + "\r\n";
                        try { AtomicWriteText(DoneFile, receipt); } catch { }
                    }
                }
                catch { }
            }
            lock (SchedulerLock)
            {
                cleared = SchedulerCore.DrainQueues(TaskQueue, StatusQueue);
                foreach (BatchTask t in cleared)
                {
                    if (t.Id != null) QueuedIds.Remove(t.Id);
                    t.Queued = false;
                }
            }
        }
        int cancelledRunning = CancelNotStartedRunning(null, result,
            detailOverride ?? "CLEARED 已被用户清理，批次未执行（正在执行的批次不受影响）");
        RefreshQueueHealth();
        foreach (BatchTask t in cleared)
            FinishDroppedTask(t, result,
                detailOverride ?? "CLEARED 已被用户清理，排队批次未执行（正在执行的批次不受影响）", false);
        int total = cleared.Count + fileCleared + cancelledRunning;
        Log("QUEUE cleared by user: " + total + " waiting task(s) removed" +
            (fileCleared > 0 ? " (" + fileCleared + " queue file(s))" : "") +
            (cancelledRunning > 0 ? " (" + cancelledRunning + " dispatched-not-started cancelled)" : "") +
            ", executing task untouched, paused=" + Paused);
        RefreshQueueHealth();
        SchedulerWake.Set();
        StatusWake.Set();
        return total;
    }

    static void StartScheduler()
    {
        if (SchedulerStarted) return;
        SchedulerStarted = true;
        // 域锁释放后唤醒调度器：饱和域空出来，排队队头可立即派发。
        Action wake = delegate { SchedulerWake.Set(); };
        InputDomainLock.OnReleased = wake;
        ShellDomainLock.OnReleased = wake;
        Esp32DomainLock.OnReleased = wake;
        AirPlayDomainLock.OnReleased = wake;
        PublishExecutingSnapshot(); // 初始空数组，顶部状态不走旧单执行回退
        var exec = new Thread(ExecutorLoop);
        exec.IsBackground = true;
        exec.Name = "scheduler";
        exec.Start();
        var status = new Thread(StatusLoop);
        status.IsBackground = true;
        status.Name = "status-scheduler";
        status.Start();
        var watchdog = new Thread(WatchdogLoop);
        watchdog.IsBackground = true;
        watchdog.Name = "watchdog";
        watchdog.Start();
    }

    // 看门狗：队列堵住超过阈值记一次日志（不刷屏），界面/status 读健康状态如实显示。
    static void WatchdogLoop()
    {
        string lastLogged = "";
        while (true)
        {
            Thread.Sleep(5000);
            try
            {
                RefreshQueueHealth();
                string key = "";
                string zombieDesc;
                if (DomainBlockedByZombie(CommandDomain.Input, out zombieDesc))
                    key = "stuck:input:" + zombieDesc;
                else if (QueueCount > 0 && QueueWaitSec > 60 && QueueBlockedReason != "paused")
                    key = "waiting:" + QueueHead;
                else if (ExecutorRunningCount() > 0 &&
                         (DateTime.UtcNow.Ticks - Interlocked.Read(ref ExecutorHeartbeatTicks)) /
                             (double)TimeSpan.TicksPerSecond > 30)
                    key = "executor-heartbeat-stale";
                if (key.Length > 0 && key != lastLogged)
                {
                    lastLogged = key;
                    Log("QUEUE watchdog: " + key + " queue=" + QueueCount +
                        " head=" + QueueHead + " wait=" + QueueWaitSec + "s executor=" +
                        ExecutorStateText());
                }
                if (key.Length == 0) lastLogged = "";
            }
            catch { }
        }
    }

    // 派发登记（调用方持 SchedulerLock）：先登记执行集合再起线程，
    // 关闭「批次已派发但 BatchExecuting/执行集合还看不见」的竞态窗口
    // （ESP32 心跳与清理取消都靠它判定）。
    static void RegisterExecutingLocked(BatchTask task, bool isStatus)
    {
        string agent = SchedulerCore.AgentKeyOf(task);
        lock (ExecutingLock)
        {
            ExecutingTasks[task] = new ExecutingInfo
            {
                Task = task,
                AgentKey = agent,
                IsStatus = isStatus,
                StartedTicks = DateTime.UtcNow.Ticks
            };
        }
        if (isStatus)
        {
            RunningStatusAgents.Add(agent);
            RunningStatusCount++;
        }
        else
        {
            RunningAgents.Add(agent);
            RunningBatchCount++;
            ExecutorCurrentTask = task;
            BatchExecuting = true;
        }
    }

    static void DispatchBatchThread(BatchTask task)
    {
        var th = new Thread(new ThreadStart(delegate { ExecuteAndReply(task); }));
        th.IsBackground = true;
        th.Name = "batch-" + SchedulerCore.AgentKeyOf(task);
        th.Start();
    }

    // status 独立通道派发：跨智能体并行（上限 MaxConcurrentStatus），
    // 同智能体保序（同时只跑一批）；过期照旧丢弃回执。
    // status 不受暂停/输入僵尸影响（旧语义）。
    static void StatusLoop()
    {
        while (true)
        {
            var picks = new List<BatchTask>();
            var expired = new List<BatchTask>();
            lock (SchedulerLock)
            {
                DateTime now = DateTime.UtcNow;
                for (int i = StatusQueue.Count - 1; i >= 0; i--)
                {
                    if (SchedulerCore.IsExpired(StatusQueue[i], now))
                    {
                        expired.Add(StatusQueue[i]);
                        StatusQueue.RemoveAt(i);
                    }
                }
                var seen = new HashSet<string>(RunningStatusAgents);
                for (int i = 0; i < StatusQueue.Count &&
                                RunningStatusCount + picks.Count < SchedulerCore.MaxConcurrentStatus; i++)
                {
                    string agent = SchedulerCore.AgentKeyOf(StatusQueue[i]);
                    if (seen.Contains(agent)) continue;
                    seen.Add(agent);
                    picks.Add(StatusQueue[i]);
                }
                foreach (BatchTask t in picks)
                {
                    StatusQueue.Remove(t);
                    RegisterExecutingLocked(t, true);
                }
            }
            RefreshQueueHealth();
            foreach (BatchTask t in expired)
                FinishDroppedTask(t, "expired", "EXPIRED 排队超过有效期，未执行", false);
            foreach (BatchTask t in picks) DispatchBatchThread(t);
            if (picks.Count == 0 && expired.Count == 0) StatusWake.WaitOne(500);
        }
    }

    // 普通队列调度器：每轮按 SchedulerCore.ChooseDispatchIndices
    // 选出可派发批次（不同智能体并行、同智能体保序、纯输入批次
    // 暂停/僵尸时留队、首条域饱和时暂缓），过期批次挑出丢弃回执。
    static void ExecutorLoop()
    {
        string pauseLoggedHeadId = null;
        while (true)
        {
            TouchExecutorHeartbeat();
            var picks = new List<BatchTask>();
            var expired = new List<BatchTask>();
            lock (SchedulerLock)
            {
                var saturated = new HashSet<CommandDomain>();
                if (InputDomainLock.IsSaturated) saturated.Add(CommandDomain.Input);
                if (ShellDomainLock.IsSaturated) saturated.Add(CommandDomain.Shell);
                if (Esp32DomainLock.IsSaturated) saturated.Add(CommandDomain.Esp32);
                if (AirPlayDomainLock.IsSaturated) saturated.Add(CommandDomain.AirPlay);
                List<int> expiredIdx;
                List<int> pickIdx = SchedulerCore.ChooseDispatchIndices(
                    TaskQueue, new HashSet<string>(RunningAgents), Paused,
                    InputBlockedByZombie(), saturated,
                    SchedulerCore.MaxConcurrentBatches - RunningBatchCount,
                    DateTime.UtcNow, out expiredIdx);
                foreach (int i in expiredIdx) expired.Add(TaskQueue[i]);
                foreach (int i in pickIdx) picks.Add(TaskQueue[i]);
                foreach (BatchTask t in expired) TaskQueue.Remove(t);
                foreach (BatchTask t in picks)
                {
                    TaskQueue.Remove(t);
                    RegisterExecutingLocked(t, false);
                }
            }
            RefreshQueueHealth();
            foreach (BatchTask t in expired)
            {
                int age = (int)(DateTime.UtcNow - t.EnqueuedUtc).TotalSeconds;
                FinishDroppedTask(t, "expired",
                    "EXPIRED 排队 " + age + " 秒超过 " + SchedulerCore.QueueTtlSeconds +
                    " 秒有效期，批次未执行", false);
            }
            if (picks.Count > 0)
            {
                pauseLoggedHeadId = null;
                PublishExecutingSnapshot();
                RefreshTrayState();
                foreach (BatchTask t in picks) DispatchBatchThread(t);
                continue; // 立刻再看一轮，还有名额就继续派发
            }
            if (Paused && QueueCount > 0 && QueueHead != pauseLoggedHeadId)
            {
                pauseLoggedHeadId = QueueHead;
                Log("QUEUE paused: head " + QueueHead + " waiting, queue=" + QueueCount +
                    " (status/readonly/ps/esp32/airplay still run; queued input batches expire after " +
                    SchedulerCore.QueueTtlSeconds + "s)");
            }
            if (!Paused) pauseLoggedHeadId = null;
            SchedulerWake.WaitOne(250);
        }
    }

    static void ExecuteAndReply(BatchTask task)
    {
        try { ExecuteTask(task); }
        catch (Exception ex)
        {
            Log("BATCH error source=" + task.Source +
                " agent=" + SchedulerCore.AgentKeyOf(task) +
                " id=" + (task.Id ?? "-") + ": " + ex.Message);
            if (task.Receipt == null)
                task.Receipt = TaskReceiptHead(task) + "result=fail\r\nsource=" + task.Source +
                               "\r\nFAIL " + ex.Message + "\r\n";
        }
        // 收尾登记：移出执行集合、释放智能体名额、更新兼容字段，
        // 再回执（回执发布慢不占智能体保序名额）。
        lock (SchedulerLock)
        {
            bool isStatus = task.Kind == BatchKind.StatusOnly;
            lock (ExecutingLock) ExecutingTasks.Remove(task);
            if (isStatus)
            {
                RunningStatusAgents.Remove(SchedulerCore.AgentKeyOf(task));
                if (RunningStatusCount > 0) RunningStatusCount--;
            }
            else
            {
                RunningAgents.Remove(SchedulerCore.AgentKeyOf(task));
                if (RunningBatchCount > 0) RunningBatchCount--;
                BatchExecuting = RunningBatchCount > 0;
                if (ExecutorCurrentTask == task)
                {
                    List<BatchTask> rest = RunningTasksSnapshot();
                    ExecutorCurrentTask = rest.Count > 0 ? rest[rest.Count - 1] : null;
                }
            }
            if (task.Queued && task.Id != null) QueuedIds.Remove(task.Id);
            task.Queued = false;
        }
        RefreshQueueHealth();
        PublishExecutingSnapshot();
        RefreshTrayState();
        ReplyTask(task);
        SchedulerWake.Set();
        StatusWake.Set();
    }

    static bool IsStaleTask(BatchTask task)
    {
        return task.Epoch != SchedulerEpoch ||
               (task.Source != null && task.Source.StartsWith("ch:mqtt") &&
                task.ConnectionId != MqttConnectionSeq);
    }

    // 执行一个任务并填回执。不再整批拿输入锁：批内逐条指令按资源域取锁
    // （ExecuteCommandWithDeadline），只读无锁、不同域可与其它智能体并行。
    static void ExecuteTask(BatchTask task)
    {
        if (IsStaleTask(task))
        {
            task.DropResult = "dropped";
            task.Receipt = TaskReceiptHead(task) + "result=dropped\r\nsource=" + task.Source +
                           "\r\nDROPPED 通道已切换/重连，旧批次未执行\r\n";
            Log("BATCH dropped stale source=" + task.Source +
                " agent=" + SchedulerCore.AgentKeyOf(task) + " id=" + (task.Id ?? "-"));
            return;
        }
        ExecuteTaskBody(task);
    }

    // 已派发未开始就被清理/切换取消，或派发后通道已切换：整批按
    // 取消/丢弃回执，不执行。返回 true 表示已填回执、调用方直接返回。
    // 指令循环每轮前后都查：等锁期间被取消的那条指令会先记一条 FAIL，
    // 单指令批次也要在这里把回执纠正为 cleared/dropped。
    static bool TryFinishCancelledOrStale(BatchTask task, string agent)
    {
        if (task.StartedAnyCommand) return false;
        if (task.CancelRequested)
        {
            task.DropResult = task.CancelResult ?? "cleared";
            task.Receipt = TaskReceiptHead(task) + "result=" + task.DropResult +
                           "\r\nsource=" + task.Source + "\r\n" +
                           (task.CancelDetail ?? "CLEARED 批次未执行") + "\r\n";
            Log("BATCH " + task.DropResult + " dispatched-not-started source=" +
                task.Source + " agent=" + agent + " id=" + (task.Id ?? "-"));
            return true;
        }
        if (IsStaleTask(task))
        {
            task.DropResult = "dropped";
            task.Receipt = TaskReceiptHead(task) + "result=dropped\r\nsource=" + task.Source +
                           "\r\nDROPPED 通道已切换/重连，旧批次未执行\r\n";
            Log("BATCH dropped stale source=" + task.Source + " agent=" + agent +
                " id=" + (task.Id ?? "-"));
            return true;
        }
        return false;
    }

    static void ExecuteTaskBody(BatchTask task)
    {
        CurrentTask = task;
        string agent = SchedulerCore.AgentKeyOf(task);
        try
        {
            if (task.Id != null && ProcessedContains(task.Id))
            {
                task.DropResult = "duplicate";
                task.Receipt = TaskReceiptHead(task) + "result=duplicate\r\nsource=" + task.Source +
                               "\r\nDUPLICATE id=" + task.Id + " 已执行过，跳过\r\n";
                Log("BATCH duplicate id=" + task.Id + " source=" + task.Source + " agent=" + agent);
                return;
            }
            bool hasInput = SchedulerCore.HasInputCommand(task.Commands);
            IntPtr fgBefore = hasInput ? GetForegroundWindow() : IntPtr.Zero;
            POINT cursorBefore;
            GetCursorPos(out cursorBefore);
            var results = new List<string>();
            int okCount = 0, failCount = 0;
            bool executedInput = false;
            Log("BATCH start source=" + task.Source + " agent=" + agent +
                (task.Id == null ? "" : " id=" + task.Id) +
                " kind=" + task.Kind + " cmds=" + task.Commands.Count);
            foreach (string t in task.Commands)
            {
                if (TryFinishCancelledOrStale(task, agent)) return;
                var sw = Stopwatch.StartNew();
                try
                {
                    if (task.ExpiredWhileWaiting)
                        throw new Exception("批次已过期，剩余指令未执行");
                    WaitBeforeCommand(task, t);
                    if (SchedulerCore.DomainOf(t) == CommandDomain.Input)
                        executedInput = true;
                    ExecuteCommandWithDeadline(task, t);
                    sw.Stop();
                    okCount++;
                    string okLine = "OK " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms)";
                    results.Add(okLine);
                    Log("[" + agent + "] " + okLine);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    failCount++;
                    string failLine = "FAIL " + DescribeForLog(t) + " (" + sw.ElapsedMilliseconds + "ms): " + ex.Message;
                    results.Add(failLine);
                    Log("[" + agent + "] " + failLine);
                    // 一条失败不拖垮整批：记下来，继续执行后面的
                    // （输入域超时隔离除外：本批后续输入指令直接失败，
                    //   不和僵尸交错动手；其他域指令照常继续）
                    if (SchedulerCore.DomainOf(t) == CommandDomain.Input &&
                        InputBlockedByZombie())
                        task.UserWaitTimedOut = true;
                }
                lock (StateLock)
                {
                    LastCommandDesc = DescribeForLog(t);
                    LastCommandTime = DateTime.Now.ToString("HH:mm:ss");
                }
                TouchExecutorHeartbeat();
                if (TryFinishCancelledOrStale(task, agent)) return;
            }
            if (task.Id != null && ProcessedIds != null)
                SaveProcessedId(task.Id, ProcessedIds, task.Source);
            Log("BATCH done source=" + task.Source + " agent=" + agent +
                (task.Id == null ? "" : " id=" + task.Id) +
                " ok=" + okCount + " fail=" + failCount);
            // 焦点/鼠标恢复只在本批真动过输入、且输入域此刻没被其他智能体
            // 占用时做（TryAcquire 拿不到就跳过，绝不把别人的鼠标拽回去）。
            if (!task.KeepFocus && executedInput && !UserTouchedAfterHelper())
            {
                DomainLockToken token;
                if (InputDomainLock.TryAcquire(agent, out token))
                {
                    try
                    {
                        if (fgBefore != IntPtr.Zero && IsWindow(fgBefore) && GetForegroundWindow() != fgBefore)
                            SetForegroundWindow(fgBefore);
                        SetCursorPos(cursorBefore.X, cursorBefore.Y);
                        MarkHelperInput();
                    }
                    catch { }
                    finally { token.Release(); }
                }
            }
            task.Receipt = TaskReceiptHead(task) +
                "result=" + ReceiptResult(okCount, failCount) +
                "\r\nsource=" + task.Source + "\r\n" + string.Join("\r\n", results.ToArray()) + "\r\n";
        }
        finally
        {
            CurrentTask = null;
            TouchExecutorHeartbeat();
        }
    }

    // 指令统一截止时间 + 资源域锁：先按域取公平锁（只读无锁），
    // 再在工作线程跑指令、执行线程等到截止时间。等锁期间批次过期
    // 或被取消（未开始）就放弃该指令，不执行陈旧指令。
    // ps 内部会杀子进程、esp32/airplay 内部有界，正常不会走到隔离；
    // 真挂住的阻塞调用无法真正取消——超时后回执 FAIL 并按域隔离：
    // 域锁令牌转交僵尸工作线程，由它真正结束时释放；期间同域指令
    // 快速失败（不等锁）、其他域与只读/status 照常，绝不交错动手。
    static void ExecuteCommandWithDeadline(BatchTask task, string t)
    {
        string agent = SchedulerCore.AgentKeyOf(task);
        CommandDomain domain = SchedulerCore.DomainOf(t);
        string zombieDesc;
        if (domain != CommandDomain.None &&
            DomainBlockedByZombie(domain, out zombieDesc))
            throw new Exception("上一条" + SchedulerCore.DomainName(domain) +
                "指令超时隔离中（" + zombieDesc + "），本条跳过");
        int deadlineMs = SchedulerCore.CommandTimeoutMs(t, task.TimeoutMs);
        if (task.Kind != BatchKind.StatusOnly)
            SetExecutingCommand(task, DescribeForLog(t), domain);

        DomainLockToken token = null;
        FairDomainLock domainLock = DomainLockOf(domain);
        if (domainLock != null)
        {
            while (true)
            {
                if (domainLock.IsHeld)
                    SetExecutingPhase(task, "等待" + SchedulerCore.DomainName(domain) + "锁");
                token = domainLock.Acquire(agent, delegate
                {
                    TouchExecutorHeartbeat();
                    return ((task.CancelRequested || IsStaleTask(task)) &&
                            !task.StartedAnyCommand) ||
                           DateTime.UtcNow > task.ExpiresUtc;
                });
                if (token == null)
                {
                    if ((task.CancelRequested || IsStaleTask(task)) &&
                        !task.StartedAnyCommand)
                        throw new Exception("批次已被清理/切换取消，未执行");
                    task.ExpiredWhileWaiting = true;
                    throw new Exception("批次在等待" + SchedulerCore.DomainName(domain) +
                        "锁期间过期，剩余指令未执行");
                }
                // 等锁期间被暂停：放掉输入锁回暂停等待（不占锁堵其他域/智能体），
                // 恢复后再重新排队取锁（公平轮转照常生效）。
                if (domain == CommandDomain.Input && Paused)
                {
                    token.Release();
                    token = null;
                    WaitBeforeCommand(task, t);
                    continue;
                }
                break;
            }
        }

        Exception error = null;
        object gate = new object();
        bool workerDone = false;
        bool tokenTransferred = false;
        var worker = new Thread(new ThreadStart(delegate
        {
            CurrentTask = task;
            try { ExecuteOne(t, task.TimeoutMs); }
            catch (Exception ex) { error = ex; }
            finally
            {
                CurrentTask = null;
                lock (gate)
                {
                    workerDone = true;
                    if (tokenTransferred && token != null) token.Release();
                }
            }
        }));
        worker.IsBackground = true;
        worker.Name = "cmd-" + SchedulerCore.DomainName(domain) + "-" + agent;
        // 真正开始执行的原子判定：与 CancelNotStartedRunning 同锁，
        // 取消标记先到则本条不启动、整批按取消回执（见 ExecuteTaskBody）。
        lock (ExecutingLock)
        {
            if ((task.CancelRequested || IsStaleTask(task)) &&
                !task.StartedAnyCommand)
            {
                if (token != null) token.Release();
                throw new Exception("批次已被清理/切换取消，未执行");
            }
            task.StartedAnyCommand = true;
        }
        worker.Start();
        try
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(deadlineMs);
            while (!worker.Join(500))
            {
                if (task.Kind != BatchKind.StatusOnly)
                    TouchExecutorHeartbeat();
                if (DateTime.UtcNow >= deadline)
                {
                    bool transfer = false;
                    lock (gate)
                    {
                        if (!workerDone) { tokenTransferred = true; transfer = true; }
                    }
                    if (!transfer)
                    {
                        worker.Join(); // 刚好跑完，按完成处理
                        break;
                    }
                    if (domain != CommandDomain.None)
                    {
                        lock (ZombieLock)
                            DomainZombies[domain] = new ZombieInfo
                            {
                                Worker = worker,
                                Desc = DescribeForLog(t)
                            };
                    }
                    Log("COMMAND timeout isolated: " + DescribeForLog(t) +
                        " domain=" + SchedulerCore.DomainName(domain) +
                        " deadline=" + deadlineMs + "ms source=" + task.Source +
                        " agent=" + agent);
                    throw new Exception("指令超时 " + deadlineMs + "ms，已隔离等待其结束：" +
                                        DescribeForLog(t));
                }
            }
        }
        finally
        {
            // 超时隔离时令牌已转交僵尸线程释放，这里不重复放；
            // 正常/失败完成由执行线程释放，下一智能体按轮转接手。
            if (token != null && !tokenTransferred) token.Release();
        }
        if (task.Kind != BatchKind.StatusOnly)
            TouchExecutorHeartbeat();
        if (error != null) throw error;
    }

    static long ParseTsUnix(string raw)
    {
        long ts = 0;
        foreach (string line in (raw ?? "").Split(new char[] { '\r', '\n' }))
        {
            string t = line.Trim();
            if (t.StartsWith("#ts ")) long.TryParse(t.Substring(4).Trim(), out ts);
        }
        return ts;
    }

    // ---------- MQTT 配置与加密原语 ----------
    // v2 通道同时开，MQTT 只是其中一个门（循环见 Channels.cs 的 MqttLoopV2）。
    // broker/topic 配置保留在 muse-helper-mqtt.json（EMQX 配置升级原样保留）；
    // 旧共享 key 已退役：认证走配对令牌，加密密钥由令牌派生，cfg.Key 不再使用。

    class MqttConfig
    {
        // 当前生效的连接参数（MqttLoop 直接使用这一组）
        public bool Enabled = true;
        public string Broker = "broker.emqx.io";
        public int Port = 1883;
        public bool Tls = false;
        public string Username = "";
        public string Password = "";
        // 公共主题与加密密钥，两个通道共用
        public string Topic = "";
        public string Key = "";

        // 通道选择：public = 公共 broker；emqx = EMQX Cloud Serverless
        public string Channel = "public";
        // 公共 broker 自己的一套参数，切走再切回不丢
        public string PublicBroker = "broker.emqx.io";
        public int PublicPort = 1883;
        public bool PublicTls = false;
        public string PublicUsername = "";
        public string PublicPassword = "";
        // EMQX Cloud 通道自己的一套参数
        public string EmqxBroker = "";
        public int EmqxPort = 8883;
        public bool EmqxTls = true;
        public string EmqxUsername = "";
        public string EmqxPassword = "";
        // EMQX Platform API 配置（账号级密钥只存本机配置，不写日志、不回显明文）
        public string EmqxApiBase = "https://cloud-intl.emqx.com/public_api/v1";
        public string EmqxApiKey = "";
        public string EmqxApiSecret = "";
        public string EmqxDeploymentId = "";
        public string EmqxProjectId = "";
        // 新建部署时用的云平台/区域（国际站默认 aws/us-east-1；国内站按控制台已有部署的值填）
        public string EmqxPlatform = "aws";
        public string EmqxRegion = "us-east-1";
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
            "  \"key\": \"" + JsonEscape(c.Key) + "\",\r\n" +
            "  \"channel\": \"" + JsonEscape(c.Channel) + "\",\r\n" +
            "  \"publicBroker\": \"" + JsonEscape(c.PublicBroker) + "\",\r\n" +
            "  \"publicPort\": " + c.PublicPort + ",\r\n" +
            "  \"publicTls\": " + (c.PublicTls ? "true" : "false") + ",\r\n" +
            "  \"publicUsername\": \"" + JsonEscape(c.PublicUsername) + "\",\r\n" +
            "  \"publicPassword\": \"" + JsonEscape(c.PublicPassword) + "\",\r\n" +
            "  \"emqxBroker\": \"" + JsonEscape(c.EmqxBroker) + "\",\r\n" +
            "  \"emqxPort\": " + c.EmqxPort + ",\r\n" +
            "  \"emqxTls\": " + (c.EmqxTls ? "true" : "false") + ",\r\n" +
            "  \"emqxUsername\": \"" + JsonEscape(c.EmqxUsername) + "\",\r\n" +
            "  \"emqxPassword\": \"" + JsonEscape(c.EmqxPassword) + "\",\r\n" +
            "  \"emqxApiBase\": \"" + JsonEscape(c.EmqxApiBase) + "\",\r\n" +
            "  \"emqxApiKey\": \"" + JsonEscape(c.EmqxApiKey) + "\",\r\n" +
            "  \"emqxApiSecret\": \"" + JsonEscape(c.EmqxApiSecret) + "\",\r\n" +
            "  \"emqxDeploymentId\": \"" + JsonEscape(c.EmqxDeploymentId) + "\",\r\n" +
            "  \"emqxProjectId\": \"" + JsonEscape(c.EmqxProjectId) + "\",\r\n" +
            "  \"emqxPlatform\": \"" + JsonEscape(c.EmqxPlatform) + "\",\r\n" +
            "  \"emqxRegion\": \"" + JsonEscape(c.EmqxRegion) + "\"\r\n" +
            "}\r\n";
    }

    // 一键复制连接信息：只导出当前生效渠道的连接字段（与 muse-helper-mqtt.json
    // 兼容，智能体存成配置文件可直接用）；不带 EMQX Platform API Key/Secret，
    // 也不带另一渠道的密码，避免把用不上的凭据一起发出去。
    static string MqttConnectionInfoJson(MqttConfig c)
    {
        bool emqx = c.Channel == "emqx";
        string broker = emqx ? c.EmqxBroker : c.PublicBroker;
        int port = emqx ? c.EmqxPort : c.PublicPort;
        bool tls = emqx ? c.EmqxTls : c.PublicTls;
        string user = emqx ? c.EmqxUsername : c.PublicUsername;
        string pass = emqx ? c.EmqxPassword : c.PublicPassword;
        // 老配置渠道字段可能为空，回退到当前生效参数
        if (string.IsNullOrEmpty(broker)) { broker = c.Broker; port = c.Port; tls = c.Tls; user = c.Username; pass = c.Password; }
        string head = "{\r\n" +
            "  \"enabled\": true,\r\n" +
            "  \"broker\": \"" + JsonEscape(broker) + "\",\r\n" +
            "  \"port\": " + port + ",\r\n" +
            "  \"tls\": " + (tls ? "true" : "false") + ",\r\n" +
            "  \"username\": \"" + JsonEscape(user) + "\",\r\n" +
            "  \"password\": \"" + JsonEscape(pass) + "\",\r\n" +
            "  \"topic\": \"" + JsonEscape(c.Topic) + "\",\r\n" +
            "  \"key\": \"" + JsonEscape(c.Key) + "\",\r\n" +
            "  \"channel\": \"" + (emqx ? "emqx" : "public") + "\",\r\n";
        string tail = emqx
            ? "  \"emqxBroker\": \"" + JsonEscape(broker) + "\",\r\n" +
              "  \"emqxPort\": " + port + ",\r\n" +
              "  \"emqxTls\": " + (tls ? "true" : "false") + ",\r\n" +
              "  \"emqxUsername\": \"" + JsonEscape(user) + "\",\r\n" +
              "  \"emqxPassword\": \"" + JsonEscape(pass) + "\"\r\n"
            : "  \"publicBroker\": \"" + JsonEscape(broker) + "\",\r\n" +
              "  \"publicPort\": " + port + ",\r\n" +
              "  \"publicTls\": " + (tls ? "true" : "false") + ",\r\n" +
              "  \"publicUsername\": \"" + JsonEscape(user) + "\",\r\n" +
              "  \"publicPassword\": \"" + JsonEscape(pass) + "\"\r\n";
        return head + tail + "}\r\n";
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

        // 老配置没有通道字段：默认走公共 broker，并把当前生效参数当作公共通道参数。
        string ch = JsonGetString(json, "channel");
        c.Channel = ch == "emqx" ? "emqx" : "public";
        c.PublicBroker = c.Broker;
        c.PublicPort = c.Port;
        c.PublicTls = c.Tls;
        c.PublicUsername = c.Username;
        c.PublicPassword = c.Password;
        string pb = JsonGetString(json, "publicBroker");
        if (pb != null) c.PublicBroker = pb;
        var ppm = Regex.Match(json, "\"publicPort\"\\s*:\\s*(\\d+)");
        if (ppm.Success) c.PublicPort = int.Parse(ppm.Groups[1].Value);
        if (Regex.IsMatch(json, "\"publicTls\"\\s*:\\s*true")) c.PublicTls = true;
        if (Regex.IsMatch(json, "\"publicTls\"\\s*:\\s*false")) c.PublicTls = false;
        string pu = JsonGetString(json, "publicUsername");
        if (pu != null) c.PublicUsername = pu;
        string pp = JsonGetString(json, "publicPassword");
        if (pp != null) c.PublicPassword = pp;

        string eb = JsonGetString(json, "emqxBroker");
        if (eb != null) c.EmqxBroker = eb;
        var epm = Regex.Match(json, "\"emqxPort\"\\s*:\\s*(\\d+)");
        if (epm.Success) c.EmqxPort = int.Parse(epm.Groups[1].Value);
        if (Regex.IsMatch(json, "\"emqxTls\"\\s*:\\s*false")) c.EmqxTls = false;
        if (Regex.IsMatch(json, "\"emqxTls\"\\s*:\\s*true")) c.EmqxTls = true;
        string eu = JsonGetString(json, "emqxUsername");
        if (eu != null) c.EmqxUsername = eu;
        string ep = JsonGetString(json, "emqxPassword");
        if (ep != null) c.EmqxPassword = ep;
        string ebase = JsonGetString(json, "emqxApiBase");
        if (!string.IsNullOrEmpty(ebase)) c.EmqxApiBase = ebase;
        string ekey = JsonGetString(json, "emqxApiKey");
        if (ekey != null) c.EmqxApiKey = ekey;
        string esec = JsonGetString(json, "emqxApiSecret");
        if (esec != null) c.EmqxApiSecret = esec;
        string edep = JsonGetString(json, "emqxDeploymentId");
        if (edep != null) c.EmqxDeploymentId = edep;
        string eproj = JsonGetString(json, "emqxProjectId");
        if (eproj != null) c.EmqxProjectId = eproj;
        string eplat = JsonGetString(json, "emqxPlatform");
        if (!string.IsNullOrEmpty(eplat)) c.EmqxPlatform = eplat;
        string ereg = JsonGetString(json, "emqxRegion");
        if (!string.IsNullOrEmpty(ereg)) c.EmqxRegion = ereg;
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
                fresh.Channel = cfg.Channel;
                fresh.PublicBroker = cfg.PublicBroker; fresh.PublicPort = cfg.PublicPort; fresh.PublicTls = cfg.PublicTls;
                fresh.PublicUsername = cfg.PublicUsername; fresh.PublicPassword = cfg.PublicPassword;
                fresh.EmqxBroker = cfg.EmqxBroker; fresh.EmqxPort = cfg.EmqxPort; fresh.EmqxTls = cfg.EmqxTls;
                fresh.EmqxUsername = cfg.EmqxUsername; fresh.EmqxPassword = cfg.EmqxPassword;
                fresh.EmqxApiBase = cfg.EmqxApiBase; fresh.EmqxApiKey = cfg.EmqxApiKey; fresh.EmqxApiSecret = cfg.EmqxApiSecret;
                fresh.EmqxDeploymentId = cfg.EmqxDeploymentId; fresh.EmqxProjectId = cfg.EmqxProjectId;
                fresh.EmqxPlatform = cfg.EmqxPlatform; fresh.EmqxRegion = cfg.EmqxRegion;
                AtomicWriteText(MqttConfigFile, MqttConfigToJson(fresh));
                return fresh;
            }
        }
        catch { }
        var created = NewMqttConfig();
        try { AtomicWriteText(MqttConfigFile, MqttConfigToJson(created)); } catch { }
        return created;
    }

    static byte[] DeriveKey(byte[] key, string label)
    {
        using (var h = new HMACSHA256(key))
            return h.ComputeHash(Encoding.UTF8.GetBytes(label));
    }

    // ---------- 文件通道签名 ----------
    // 文件通道和 MQTT 用同一把配置密钥、同一套 HMAC-SHA256 派生（标签不同，
    // 防 MQTT 的签名拿来文件通道重放）。批次格式：
    //   #sig <base64 HMAC>          必须是第一行
    //   #id <标识>                  去重，照旧
    //   #ts <unix 秒>               必填，与本机时间差超过 300 秒丢弃
    //   <指令...>
    // 签名覆盖 #sig 行之后的全部内容，规范化方式：逐行 Trim、去掉空行、
    // 用 \n 连接、UTF-8 编码。没有签名、签不对、缺 #ts 或 #ts 过期的批次
    // 一律拒绝执行并记日志。密钥读 muse-helper-mqtt.json 的 key。
    static string CanonicalBatchBody(string body)
    {
        var kept = new List<string>();
        foreach (string line in (body ?? "").Split(new char[] { '\r', '\n' }))
        {
            string t = line.Trim();
            if (t.Length > 0) kept.Add(t);
        }
        return string.Join("\n", kept.ToArray());
    }

    static string SignFileBatch(string body, byte[] key)
    {
        using (var h = new HMACSHA256(DeriveKey(key, "muse-helper-file-mac")))
            return Convert.ToBase64String(
                h.ComputeHash(Encoding.UTF8.GetBytes(CanonicalBatchBody(body))));
    }

    // 验签通过返回 true 并给出去掉 #sig 行的正文；不通过返回 false 和原因。
    static bool VerifyFileBatch(string raw, byte[] key, long nowUnix,
        out string body, out string reason)
    {
        body = null; reason = null;
        string text = (raw ?? "").TrimStart('\uFEFF');
        int nl = text.IndexOf('\n');
        string first = (nl < 0 ? text : text.Substring(0, nl)).Trim();
        if (!first.StartsWith("#sig "))
        {
            reason = "missing-sig";
            return false;
        }
        body = nl < 0 ? "" : text.Substring(nl + 1);
        byte[] given;
        try { given = Convert.FromBase64String(first.Substring(5).Trim()); }
        catch { reason = "bad-sig-format"; return false; }
        byte[] expect;
        using (var h = new HMACSHA256(DeriveKey(key, "muse-helper-file-mac")))
            expect = h.ComputeHash(Encoding.UTF8.GetBytes(CanonicalBatchBody(body)));
        if (given.Length != expect.Length) { reason = "bad-sig"; return false; }
        int diff = 0;
        for (int i = 0; i < given.Length; i++) diff |= given[i] ^ expect[i];
        if (diff != 0) { reason = "bad-sig"; return false; }
        long ts = 0;
        foreach (string line in body.Split(new char[] { '\r', '\n' }))
        {
            string t = line.Trim();
            if (t.StartsWith("#ts ")) long.TryParse(t.Substring(4).Trim(), out ts);
        }
        if (ts == 0) { reason = "missing-ts"; return false; }
        if (Math.Abs(nowUnix - ts) > 300) { reason = "stale-ts"; return false; }
        return true;
    }

    static long UnixNow()
    {
        return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
    }

    static string RejectedReceipt(string source)
    {
        return DateTime.Now.ToString("o") + "\r\nid=-\r\nresult=rejected" +
               "\r\nsource=" + source + "\r\nREJECTED 签名校验未通过，批次未执行\r\n";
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
                Stream s = stream;
                if (s == null) throw new IOException("connection closed");
                s.WriteByte(type);
                byte[] len = EncLen(payload.Length);
                s.Write(len, 0, len.Length);
                s.Write(payload, 0, payload.Length);
                s.Flush();
            }
        }

        int ReadByte()
        {
            Stream s = stream;
            if (s == null) throw new IOException("connection closed");
            int b = s.ReadByte();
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
                Stream s = stream;
                if (s == null) throw new IOException("connection closed");
                int n = s.Read(payload, read, length - read);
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
                    EnsureTls();
                    var ssl = new SslStream(stream, false);
                    // targetHost 用 broker 域名做 SNI + 证书校验，填 IP 会校验失败。
                    ssl.AuthenticateAsClient(cfg.Broker,
                        null,
                        System.Security.Authentication.SslProtocols.Tls12 |
                        (System.Security.Authentication.SslProtocols)12288,
                        false);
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
                LastError = DescribeException(ex);
                Close();
                return false;
            }
        }

        public void Subscribe(string topic)
        {
            int id = Interlocked.Increment(ref nextPacketId);
            var body = new List<byte>();
            body.Add((byte)(id >> 8)); body.Add((byte)(id & 0xff));
            body.AddRange(Utf(topic));
            body.Add(1); // qos1
            SendPacket(0x82, body.ToArray());
        }

        public void Publish(string topic, string text, bool retain)
        {
            int id = Interlocked.Increment(ref nextPacketId);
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
            // 先原子摘掉引用再关：读线程拿到的是本地副本，不会空引用。
            Stream s = Interlocked.Exchange(ref stream, null);
            TcpClient t = Interlocked.Exchange(ref tcp, null);
            try { if (s != null) s.Close(); } catch { }
            try { if (t != null) t.Close(); } catch { }
        }
    }

    static volatile string MqttState = "disabled";
    static volatile string MqttLastError = "";
    static volatile bool MqttRestartRequested = false;
    static readonly ManualResetEvent MqttRestartEvent = new ManualResetEvent(false);
    static MqttClient MqttConn = null;

    static void RequestMqttRestart()
    {
        MqttRestartRequested = true;
        MqttRestartEvent.Set();
        try { if (MqttConn != null) MqttConn.Close(); } catch { }
    }

    // 可中断等待：睡满返回 false；期间收到重启请求立即返回 true 并消费掉标志。
    static bool WaitMqttRestart(int ms)
    {
        if (MqttRestartEvent.WaitOne(ms))
        {
            MqttRestartEvent.Reset();
            MqttRestartRequested = false;
            return true;
        }
        return false;
    }

    static Form MainFormRef = null;

    // 主窗口：照 DeepSeek 启动器的样子——左侧导航 + 右侧页面，关窗缩回托盘不退出。

    // 界面代码见 MuseUi.cs（v1.3.0 界面优化版）
}
