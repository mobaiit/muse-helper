using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

// Muse小助手 v2.0.0 · 通道与认证核心
// 四个通道门（本地命名管道 / Tailscale TCP 15299 / MQTT 多 topic / 文件兼容）
// 同时可开，共用同一道认证关卡（配对码 + 每智能体独立令牌 + 权限档）；
// 执行侧多智能体按资源域并行（只读无锁、输入锁、shell 锁、ESP32/投屏
// 独立锁，见设计文档第九节）。旧共享 key、旧线格式一律不认。
// 用户可见文案双语：Lang.T(中文, English)（UiKit.cs 的 Lang，智能体=Agent），
// 连接卡/配对提示/状态/日志跟随界面语言生成。
partial class MuseHelper
{
    // ---------- 对外 API 类型（见 V2-INTERFACE.md） ----------
    public class BrainInfo
    {
        public string Id, Name, ColorHex, Channel, Permission, ClientId;
        public long PairedUnix, LastActiveUnix;
        public int CommandCount;
        public bool Online;
        public string AllowedChannels;
    }

    public static bool IsTestMode = false;
    public static string PipeName = "MuseHelper";
    const int TailscalePort = 15299;

    // ---------- 智能体注册表 ----------
    class BrainRecord
    {
        public string Id = "";
        public string Name = "";
        public string ColorHex = "#888888";
        public string Permission = "full";          // readonly|control|full
        public string AllowedChannels = "local,tailscale,mqtt,file";
        public long PairedUnix = 0;
        public long LastActiveUnix = 0;
        public int CommandCount = 0;
        public string TokenHash = "";               // SHA256(token) 的 hex，不存明文
        public string SessionTopic = "";            // MQTT 会话 topic（独立随机串）
        public string LastChannel = "";
        public string ClientId = "";                // 客户端自报的稳定 UUID，身份唯一键
        public string PendingTokenHash = "";        // 旧版刷新遗留字段，已停用
        public string PendingSessionTopic = "";
        public long PendingExpiryUnix = 0;
        // 刷新连接：旧令牌立即失效执行指令；旧哈希/旧 topic 只保留作
        // retained 刷新包加密与 ack 校验，ack 或新令牌首条指令后清除。
        public string PrevTokenHash = "";
        public string PrevSessionTopic = "";
        public long RefreshPendingUnix = 0;         // 0=无待确认刷新
        public long RefreshPublished = 0;           // retained 包是否已发布
    }


    static readonly object BrainsLock = new object();
    static List<BrainRecord> Brains = null;         // null=未加载
    // 刷新连接待下发的新令牌明文只放内存，下发确认后清掉；进程重启则丢失，
    // 旧令牌仍有效，主人再点一次「刷新连接」即可重新生成。
    static readonly Dictionary<string, string> PendingTokenPlain = new Dictionary<string, string>();
    static long BrainsLastSaveUnix = 0;

    static string BrainsFile { get { return Path.Combine(AppDir, "brains.json"); } }

    static readonly string[] BrainPalette = new string[] {
        "#e05252", "#3f7fbf", "#2e9e6b", "#d98a1f", "#8a5fc0",
        "#1f9ea8", "#c74b86", "#6b8e23", "#b5651d", "#4a6fa5"
    };

    static void EnsureBrainsLoaded()
    {
        lock (BrainsLock)
        {
            if (Brains != null) return;
            Brains = new List<BrainRecord>();
            try
            {
                if (!File.Exists(BrainsFile)) return;
                var ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 16 * 1024 * 1024;
                var root = ser.DeserializeObject(File.ReadAllText(BrainsFile))
                    as Dictionary<string, object>;
                if (root == null) return;
                object arrObj;
                object[] arr = root.TryGetValue("brains", out arrObj) ? arrObj as object[] : null;
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        var b = new BrainRecord();
                        b.Id = JsonGet(d, "id");
                        b.Name = JsonGet(d, "name");
                        b.ColorHex = JsonGet(d, "color");
                        b.Permission = NormalizePermission(JsonGet(d, "permission"));
                        b.AllowedChannels = JsonGet(d, "allowedChannels");
                        if (b.AllowedChannels.Length == 0)
                            b.AllowedChannels = "local,tailscale,mqtt,file";
                        b.PairedUnix = JsonGetLong(d, "pairedUnix");
                        b.LastActiveUnix = JsonGetLong(d, "lastActiveUnix");
                        b.CommandCount = (int)JsonGetLong(d, "commandCount");
                        b.TokenHash = JsonGet(d, "tokenHash");
                        b.SessionTopic = JsonGet(d, "sessionTopic");
                        b.LastChannel = JsonGet(d, "lastChannel");
                        b.ClientId = JsonGet(d, "clientId");
                        b.PendingTokenHash = JsonGet(d, "pendingTokenHash");
                        b.PendingSessionTopic = JsonGet(d, "pendingSessionTopic");
                        b.PendingExpiryUnix = JsonGetLong(d, "pendingExpiryUnix");
                        b.PrevTokenHash = JsonGet(d, "prevTokenHash");
                        b.PrevSessionTopic = JsonGet(d, "prevSessionTopic");
                        b.RefreshPendingUnix = JsonGetLong(d, "refreshPendingUnix");
                        b.RefreshPublished = JsonGetLong(d, "refreshPublished");
                        if (b.Id.Length > 0 && b.TokenHash.Length > 0) Brains.Add(b);
                    }
                }
            }
            catch (Exception ex) { Log("BRAINS load failed: " + ex.Message); }
            // 旧版刷新遗留的 pending：新令牌明文只在内存，重启后无法下发，清掉避免误以为双有效。
            bool cleaned = false;
            foreach (BrainRecord b in Brains)
                if (b.PendingTokenHash.Length > 0)
                { b.PendingTokenHash = ""; b.PendingSessionTopic = ""; b.PendingExpiryUnix = 0; cleaned = true; }
            if (cleaned) SaveBrainsLocked();
        }
    }

    // 调用方须持 BrainsLock（或接受内部再锁；Monitor 可重入）。
    static void SaveBrainsLocked()
    {
        try
        {
            var list = new List<object>();
            foreach (BrainRecord b in Brains)
            {
                var d = new Dictionary<string, object>();
                d["id"] = b.Id; d["name"] = b.Name; d["color"] = b.ColorHex;
                d["permission"] = b.Permission;
                d["allowedChannels"] = b.AllowedChannels;
                d["pairedUnix"] = b.PairedUnix;
                d["lastActiveUnix"] = b.LastActiveUnix;
                d["commandCount"] = b.CommandCount;
                d["tokenHash"] = b.TokenHash;
                d["sessionTopic"] = b.SessionTopic;
                d["lastChannel"] = b.LastChannel;
                d["clientId"] = b.ClientId;
                d["pendingTokenHash"] = b.PendingTokenHash;
                d["pendingSessionTopic"] = b.PendingSessionTopic;
                d["pendingExpiryUnix"] = b.PendingExpiryUnix;
                d["prevTokenHash"] = b.PrevTokenHash;
                d["prevSessionTopic"] = b.PrevSessionTopic;
                d["refreshPendingUnix"] = b.RefreshPendingUnix;
                d["refreshPublished"] = b.RefreshPublished;
                list.Add(d);
            }
            var root = new Dictionary<string, object>();
            root["brains"] = list;
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            AtomicWriteText(BrainsFile, ser.Serialize(root) + "\r\n");
            BrainsLastSaveUnix = UnixNow();
        }
        catch (Exception ex) { Log("BRAINS save failed: " + ex.Message); }
    }

    static void SaveBrainsThrottled()
    {
        lock (BrainsLock)
        {
            if (UnixNow() - BrainsLastSaveUnix >= 10) SaveBrainsLocked();
        }
    }

    static BrainRecord FindBrain(string id)
    {
        EnsureBrainsLoaded();
        lock (BrainsLock)
        {
            foreach (BrainRecord b in Brains)
                if (b.Id == id) return b;
        }
        return null;
    }

    // ---------- JSON 小工具 ----------
    static string JsonGet(Dictionary<string, object> d, string key)
    {
        object v;
        if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
        return "";
    }

    static long JsonGetLong(Dictionary<string, object> d, string key)
    {
        object v;
        if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
        try { return Convert.ToInt64(v); } catch { return 0; }
    }

    static Dictionary<string, object> JsonParseObject(string json)
    {
        var ser = new JavaScriptSerializer();
        ser.MaxJsonLength = 16 * 1024 * 1024;
        return ser.DeserializeObject(json) as Dictionary<string, object>;
    }

    static string JsonBuild(Dictionary<string, object> d)
    {
        var ser = new JavaScriptSerializer();
        ser.MaxJsonLength = 16 * 1024 * 1024;
        return ser.Serialize(d);
    }

    // ---------- 令牌 ----------
    static string NewBrainToken()
    {
        byte[] b = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        return Convert.ToBase64String(b);
    }

    // 令牌哈希 = SHA256(令牌 UTF-8)；同时它也是 MQTT/文件通道的密钥材料：
    // 客户端持令牌可算出同一把钥匙，小助手只存哈希也能解密验签。
    // brains.json 泄露者能解密流量，但拿不到令牌本身，过不了 cmd 里的令牌校验。
    static byte[] TokenKeyBytes(string token)
    {
        using (var sha = SHA256.Create())
            return sha.ComputeHash(Encoding.UTF8.GetBytes(token ?? ""));
    }

    static string TokenHashHex(string token)
    {
        return BytesToHex(TokenKeyBytes(token));
    }

    static string BytesToHex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 2);
        foreach (byte x in b) sb.Append(x.ToString("x2"));
        return sb.ToString();
    }

    static byte[] HexToBytes(string hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return new byte[0];
        byte[] b = new byte[hex.Length / 2];
        for (int i = 0; i < b.Length; i++)
        {
            int hi = HexVal(hex[i * 2]), lo = HexVal(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0) return new byte[0];
            b[i] = (byte)(hi * 16 + lo);
        }
        return b;
    }

    static int HexVal(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }

    static bool HashEquals(string a, string b)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    // 校验令牌：1=当前令牌，0=不通过。刷新后旧令牌立即失效，
    // PrevTokenHash 只作刷新包加密/ack，不再能执行指令。
    static int CheckBrainToken(BrainRecord brain, string token)
    {
        if (brain == null || string.IsNullOrEmpty(token)) return 0;
        return HashEquals(TokenHashHex(token), brain.TokenHash) ? 1 : 0;
    }

    static bool IsPrevToken(BrainRecord brain, string token)
    {
        return brain != null && brain.RefreshPendingUnix > 0 &&
               brain.PrevTokenHash.Length > 0 && !string.IsNullOrEmpty(token) &&
               HashEquals(TokenHashHex(token), brain.PrevTokenHash);
    }

    // 生成/轮换一枚新令牌并组刷新包明文。调用方持 BrainsLock 外也可，
    // 内部加锁。plainOut 为新令牌明文（只放内存/加密包，不落盘）。
    static string MakeRefreshPackageLocked(BrainRecord brain, string newToken)
    {
        var pkg = new Dictionary<string, object>();
        pkg["type"] = "refresh";
        pkg["brainId"] = brain.Id;
        pkg["newToken"] = newToken;
        pkg["newSessionTopic"] = brain.SessionTopic;
        pkg["issuedAt"] = UnixNow();
        return JsonBuild(pkg);
    }

    // 把 retained 刷新包发到旧会话 topic/refresh（旧令牌加密）。
    // MQTT 未连接时返回 false，连接恢复后由 MqttLoopV2 补发（届时再轮换一枚）。
    static bool PublishRefreshPackage(BrainRecord brain, string newToken)
    {
        try
        {
            if (MqttConn == null || brain.PrevSessionTopic.Length == 0) return false;
            string wire = MqttEncryptV2(MakeRefreshPackageLocked(brain, newToken),
                                        HexToBytes(brain.PrevTokenHash), brain.Id);
            MqttConn.Publish(brain.PrevSessionTopic + "/refresh", wire, true);
            lock (BrainsLock) { brain.RefreshPublished = 1; SaveBrainsLocked(); }
            Log("BRAIN refresh package published retained id=" + brain.Id);
            return true;
        }
        catch (Exception ex)
        {
            Log("BRAIN refresh package publish failed id=" + brain.Id + ": " + ex.Message);
            return false;
        }
    }

    // ack 或新令牌首条指令 = 刷新确认：清 retained 包与旧凭据保留。
    static void ClearRefreshPending(BrainRecord brain, MqttClient client)
    {
        string prevTopic;
        lock (BrainsLock)
        {
            if (brain.RefreshPendingUnix == 0) return;
            prevTopic = brain.PrevSessionTopic;
            brain.PrevTokenHash = "";
            brain.PrevSessionTopic = "";
            brain.RefreshPendingUnix = 0;
            brain.RefreshPublished = 0;
            PendingTokenPlain.Remove(brain.Id);
            SaveBrainsLocked();
        }
        try
        {
            MqttClient c = client ?? MqttConn;
            if (c != null && prevTopic.Length > 0)
                c.Publish(prevTopic + "/refresh", "", true);   // 空 retained = 删除
        }
        catch { }
        Log("BRAIN refresh confirmed, retained cleared id=" + brain.Id + " name=" + brain.Name);
        RecordActivity(brain, brain.LastChannel, "refresh-confirm", true, 0);
    }

    // ---------- 机器身份 ----------
    static string MachineId()
    {
        string id = ReadConfigValue("machineid");
        if (string.IsNullOrEmpty(id))
        {
            id = RandomToken(6);
            WriteConfigValue("machineid", id);
        }
        return id;
    }

    static string MachineLabel()
    {
        string label = ReadConfigValue("machinelabel");
        if (string.IsNullOrEmpty(label)) label = ReadConfigValue("purposelabel");
        string host = Environment.MachineName;
        return (string.IsNullOrEmpty(label) ? host : label + " · " + host);
    }

    // ---------- 权限档 ----------
    static string NormalizePermission(string p)
    {
        p = (p ?? "").Trim().ToLowerInvariant();
        if (p == "readonly" || p == "control" || p == "full") return p;
        return "full";
    }

    static int PermissionRank(string p)
    {
        if (p == "readonly") return 0;
        if (p == "control") return 1;
        return 2;
    }

    static string PermissionText(string p)
    {
        if (p == "readonly") return Lang.T("只读（status/截图）", "Read-only (status/screenshot)");
        if (p == "control") return Lang.T("可点击打字", "Click & type");
        return Lang.T("全部权限（含执行命令）", "Full access (incl. commands)");
    }

    // 一条指令需要的最低权限档（与 V2-INTERFACE.md 约定一致）。
    static string RequiredPermission(string t)
    {
        string s = (t ?? "").Trim();
        string[] p = s.Split(new char[] { ' ' }, 3);
        string name = p.Length > 0 ? p[0].ToLowerInvariant() : "";
        if (name == "status" || name == "capture" || name == "sleep") return "readonly";
        if (name == "esp32")
        {
            string sub = s.Length > 6 ? s.Substring(6).Trim().ToLowerInvariant() : "";
            if (sub == "status") return "readonly";
            if (sub == "pair" || sub.StartsWith("pair ") ||
                sub == "connect" || sub.StartsWith("connect ") ||
                sub == "disconnect") return "full";
            return "control";   // scan 与板子 HID 指令
        }
        if (name == "airplay")
        {
            string sub = p.Length >= 2 ? p[1].ToLowerInvariant() : "";
            if (sub == "status" || sub == "diag") return "readonly";
            if (sub == "install" || sub == "uninstall") return "full";
            return "control";   // start/stop/set
        }
        if (name == "click" || name == "rclick" || name == "dblclick" ||
            name == "drag" || name == "scroll" || name == "move" ||
            name == "type" || name == "key") return "control";
        return "full";          // ps 与未知指令
    }

    static bool PermissionAllows(string brainPerm, string command)
    {
        return PermissionRank(NormalizePermission(brainPerm)) >=
               PermissionRank(RequiredPermission(command));
    }

    static bool BrainChannelAllowed(BrainRecord brain, string channel)
    {
        foreach (string c in (brain.AllowedChannels ?? "").Split(','))
            if (c.Trim() == channel) return true;
        return false;
    }

    // ---------- 通道开关（独立开关、同时开；存 config 的 ch_* 键） ----------
    static readonly object ChannelStateLock = new object();
    static Dictionary<string, bool> ChannelStates = null;
    static bool ChannelsStarted = false;
    // 状态字段只存状态码（not-started/disabled/listening/error:<原文> 等），
    // 显示时由 ChannelStatusCodeText 按当前界面语言翻译。
    static volatile string PipeStatus = "not-started";
    static volatile string TailscaleStatus = "not-started";
    static volatile string FileStatus = "not-started";

    static string NormalizeChannel(string ch)
    {
        ch = (ch ?? "").Trim().ToLowerInvariant();
        if (ch == "local" || ch == "tailscale" || ch == "mqtt" || ch == "file") return ch;
        return "";
    }

    static string ChannelText(string ch)
    {
        if (ch == "local") return Lang.T("本地连接", "Local");
        if (ch == "tailscale") return Lang.T("私有直连 Tailscale", "Tailscale direct");
        if (ch == "mqtt") return Lang.T("远程连接 MQTT", "Remote MQTT");
        if (ch == "file") return Lang.T("文件兼容", "File (compat)");
        return ch;
    }

    static void EnsureChannelStatesLoaded()
    {
        lock (ChannelStateLock)
        {
            if (ChannelStates != null) return;
            ChannelStates = new Dictionary<string, bool>();
            // 默认：本地/公共 MQTT/Tailscale 开，文件兼容关。
            // 老用户迁移：旧 workmode=file 的保持文件通道开；旧 MQTT 手动断开的保持关。
            ChannelStates["local"] = ReadConfigValue("ch_local") != "0";
            ChannelStates["tailscale"] = ReadConfigValue("ch_tailscale") != "0";
            string mqttCfg = ReadConfigValue("ch_mqtt");
            ChannelStates["mqtt"] = mqttCfg != null ? mqttCfg != "0" : !MqttManualOff;
            string fileCfg = ReadConfigValue("ch_file");
            ChannelStates["file"] = fileCfg != null
                ? fileCfg == "1"
                : ReadConfigValue("workmode") == "file";
        }
    }

    public static bool ChannelEnabled(string ch)
    {
        ch = NormalizeChannel(ch);
        if (ch.Length == 0) return false;
        EnsureChannelStatesLoaded();
        lock (ChannelStateLock) return ChannelStates[ch];
    }

    public static void SetChannelEnabled(string ch, bool on)
    {
        ch = NormalizeChannel(ch);
        if (ch.Length == 0) return;
        EnsureChannelStatesLoaded();
        lock (ChannelStateLock)
        {
            if (ChannelStates[ch] == on) return;
            ChannelStates[ch] = on;
        }
        WriteConfigValue("ch_" + ch, on ? "1" : "0");
        Log("CHANNEL " + ch + (on ? " enabled" : " disabled"));
        RecordActivity(null, ch, on ? "channel-on" : "channel-off", true, 0);
        if (ch == "mqtt")
        {
            if (on && MqttManualOff) SetMqttManualOff(false);
            RequestMqttRestart();
        }
        if (ch == "local" && !on) ClosePipeListener();
        if (ch == "tailscale" && !on) CloseTcpListener();
        // 文件通道由监听线程轮询开关，1 秒内生效。
    }

    static int OnlineBrainCount(string channel)
    {
        EnsureBrainsLoaded();
        long now = UnixNow();
        int n = 0;
        lock (BrainsLock)
        {
            foreach (BrainRecord b in Brains)
                if (now - b.LastActiveUnix < 180 &&
                    (channel == null || b.LastChannel == channel)) n++;
        }
        return n;
    }

    // 状态码 -> 当前语言文案。未知码原样返回（异常原文等）。
    static string ChannelStatusCodeText(string code)
    {
        code = code ?? "";
        if (code == "not-started") return Lang.T("未启动", "Not started");
        if (code == "disabled") return Lang.T("未启用", "Disabled");
        if (code == "listening") return Lang.T("监听中", "Listening");
        if (code == "ts-not-installed") return Lang.T("未安装", "Not installed");
        if (code == "ts-not-logged-in") return Lang.T("已安装未登录", "Installed, not signed in");
        if (code.StartsWith("ts-listening:"))
            return Lang.T("已登录 ", "Signed in ") + code.Substring(13) +
                   Lang.T("，监听 ", ", listening on ") + TailscalePort;
        if (code.StartsWith("error:"))
            return Lang.T("异常：", "Error: ") + code.Substring(6);
        if (code == "mqtt-not-configured")
            return Lang.T("MQTT 还没配置好（broker/topic 为空）",
                          "MQTT is not configured yet (broker/topic empty)");
        if (code == "mqtt-connect-failed")
            return Lang.T("无法连接 broker", "Cannot connect to broker");
        return code;
    }

    static string AgentsOnlineText(string channel)
    {
        int n = OnlineBrainCount(channel);
        return Lang.IsEnglish
            ? n + (n == 1 ? " agent online" : " agents online")
            : n + " 个智能体在线";
    }

    public static string ChannelStatusText(string ch)
    {
        ch = NormalizeChannel(ch);
        if (ch.Length == 0) return "";
        if (!ChannelEnabled(ch)) return Lang.T("未启用", "Disabled");
        if (ch == "local")
            return ChannelStatusCodeText(PipeStatus) +
                   Lang.T("（管道 ", " (pipe ") + PipeName +
                   Lang.T("，", ", ") + AgentsOnlineText("local") +
                   Lang.T("）", ")");
        if (ch == "tailscale")
            return ChannelStatusCodeText(TailscaleStatus);
        if (ch == "mqtt")
        {
            if (MqttManualOff) return Lang.T("已手动断开", "Disconnected manually");
            string s = MqttState == "connected" ? Lang.T("已连接", "Connected")
                : MqttState == "restarting" ? Lang.T("重连中", "Reconnecting")
                : MqttState == "bad-key" ? Lang.T("配置异常", "Config error")
                : MqttState == "manual-off" ? Lang.T("已手动断开", "Disconnected manually")
                : MqttState == "disabled" ? Lang.T("未启用", "Disabled")
                : Lang.T("连接失败", "Connection failed");
            if (MqttLastError.Length > 0 && MqttState != "connected")
                s += Lang.T("：", ": ") + ChannelStatusCodeText(MqttLastError);
            return s + Lang.T("（", " (") + AgentsOnlineText("mqtt") +
                   Lang.T("）", ")");
        }
        return ChannelStatusCodeText(FileStatus) + Lang.T("（", " (") +
               AgentsOnlineText("file") + Lang.T("）", ")");
    }

    static string ChannelStatusSummary()
    {
        return "local:" + (ChannelEnabled("local") ? "on" : "off") +
               ",tailscale:" + (ChannelEnabled("tailscale") ? "on" : "off") +
               ",mqtt:" + (ChannelEnabled("mqtt") ? MqttState : "off") +
               ",file:" + (ChannelEnabled("file") ? "on" : "off");
    }

    // ---------- Tailscale 检测（注册表/文件/网卡，不跑可能卡住的 CLI） ----------
    static string TailscaleAddrCache = null;
    static long TailscaleAddrCacheUnix = 0;

    static string FindTailscaleAddress()
    {
        long now = UnixNow();
        if (TailscaleAddrCache != null && now - TailscaleAddrCacheUnix < 5)
            return TailscaleAddrCache;
        string found = "";
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    // Tailscale 地址在 CGNAT 段 100.64.0.0/10
                    if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                    {
                        found = ua.Address.ToString();
                        break;
                    }
                }
                if (found.Length > 0) break;
            }
        }
        catch { }
        TailscaleAddrCache = found;
        TailscaleAddrCacheUnix = now;
        return found;
    }

    static bool TailscaleInstalled()
    {
        try
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (File.Exists(Path.Combine(pf, "Tailscale", "tailscale.exe"))) return true;
            string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            if (!string.IsNullOrEmpty(pf86) &&
                File.Exists(Path.Combine(pf86, "Tailscale", "tailscale.exe"))) return true;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Tailscale"))
                if (k != null) return true;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(
                       @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Tailscale"))
                if (k != null) return true;
        }
        catch { }
        return false;
    }

    public static string TailscaleStateText()
    {
        string addr = FindTailscaleAddress();
        if (addr.Length > 0) return Lang.T("已登录 ", "Signed in ") + addr;
        return TailscaleInstalled()
            ? Lang.T("已安装未登录", "Installed, not signed in")
            : Lang.T("未安装", "Not installed");
    }

    // ---------- 活动日志（内存一份供界面筛选，文件一份走 Log） ----------
    class ActivityEntry
    {
        public long Unix;
        public string BrainId = "";
        public string BrainName = "";
        public string ColorHex = "";
        public string Channel = "";
        public string Action = "";
        public bool Ok;
        public long Ms;
    }

    static readonly object ActivityLock = new object();
    static readonly List<ActivityEntry> Activity = new List<ActivityEntry>();

    static void RecordActivity(BrainRecord brain, string channel, string action, bool ok, long ms)
    {
        var e = new ActivityEntry();
        e.Unix = UnixNow();
        e.BrainId = brain != null ? brain.Id : "";
        e.BrainName = brain != null ? brain.Name : "主人";
        e.ColorHex = brain != null ? brain.ColorHex : "";
        e.Channel = channel ?? "";
        e.Action = action ?? "";
        e.Ok = ok;
        e.Ms = ms;
        lock (ActivityLock)
        {
            Activity.Add(e);
            if (Activity.Count > 500) Activity.RemoveRange(0, Activity.Count - 500);
        }
        // 只记智能体/通道/动作/成败/耗时，不记输入原文。
        Log("ACT brain=" + (e.BrainId.Length > 0 ? e.BrainId : "-") +
            " name=" + e.BrainName + " ch=" + e.Channel +
            " action=" + e.Action + " ok=" + (ok ? "1" : "0") + " ms=" + ms);
    }

    // 日志条目一律英文打印（等级标签 INFO/WARN/ERROR/ADMIN），
    // 不随界面语言切换；界面其他文案仍跟随中英切换。
    static string ActivityLevel(ActivityEntry e)
    {
        string a = e.Action ?? "";
        if (!e.Ok)
            return (a.IndexOf("rejected") >= 0 || a.IndexOf("timeout") >= 0)
                ? "WARN" : "ERROR";
        if (a == "pair" || a == "revoke" || a.StartsWith("permission:") ||
            a.StartsWith("channels:") || a == "channel-on" ||
            a == "channel-off" || a.StartsWith("refresh"))
            return "ADMIN";
        return "INFO";
    }

    static string LogChannelText(string ch)
    {
        if (ch == "local") return "Local";
        if (ch == "tailscale") return "Tailscale";
        if (ch == "mqtt") return "MQTT";
        if (ch == "file") return "File";
        return ch ?? "";
    }

    // 指令列业务名（英文）：不只写 ps/stdio 这类技术名，
    // 技术名作次要标注保留，如 run command (ps)。
    static string ActivityActionText(string action)
    {
        string a = (action ?? "").Trim();
        string lower = a.ToLowerInvariant();
        switch (lower)
        {
            case "ps": return "run command (ps)";
            case "click": return "click";
            case "rclick": return "right click";
            case "dblclick": return "double click";
            case "drag": return "drag";
            case "scroll": return "scroll";
            case "move": return "move mouse";
            case "type": return "type text";
            case "key": return "press key";
            case "capture": return "screenshot (capture)";
            case "status": return "check status";
            case "sleep": return "wait (sleep)";
            case "stdio": return "MCP session (stdio)";
            case "pair": return "pair agent";
            case "revoke": return "revoke agent";
            case "channel-on": return "channel on";
            case "channel-off": return "channel off";
            case "refresh": return "refresh connection";
            case "refresh-confirm": return "confirm refresh";
            case "batch-rejected": return "batch rejected";
        }
        if (lower.StartsWith("permission:"))
            return "set permission: " + a.Substring("permission:".Length);
        if (lower.StartsWith("channels:"))
            return "set allowed channels";
        if (lower.StartsWith("pair-rejected"))
            return "pairing rejected";
        if (lower.StartsWith("esp32 "))
            return "ESP32 " + a.Substring(6);
        if (lower.StartsWith("airplay "))
            return "AirPlay " + a.Substring(8);
        return a;
    }

    // 固定列宽填充（CJK 按双宽计），过长截断加省略号，不撑乱行宽
    static string PadColumn(string text, int width)
    {
        text = text ?? "";
        int w = 0;
        foreach (char c in text) w += c >= 0x2e80 ? 2 : 1;
        if (w <= width) return text + new string(' ', width - w);
        var sb = new StringBuilder();
        w = 0;
        foreach (char c in text)
        {
            int cw = c >= 0x2e80 ? 2 : 1;
            if (w + cw > width - 1) break;
            sb.Append(c);
            w += cw;
        }
        sb.Append('…');
        w += 1;
        if (w < width) sb.Append(' ', width - w);
        return sb.ToString();
    }

    // 日志行固定列：时间(带年月日) / 等级 / 智能体 / 连接方式 /
    // 指令(业务名) / 结果 / 耗时，等宽字体下逐列对齐。
    static string FormatActivity(ActivityEntry e)
    {
        string time = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            .AddSeconds(e.Unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        string who = e.BrainName == "主人" ? "Owner" : e.BrainName;
        string ms = e.Ms > 0 ? e.Ms + "ms" : "-";
        return time + " " +
               PadColumn("[" + ActivityLevel(e) + "]", 7) + " " +
               PadColumn("● " + who, 16) + " " +
               PadColumn("[" + LogChannelText(e.Channel) + "]", 11) + " " +
               PadColumn(ActivityActionText(e.Action), 30) + " " +
               PadColumn(e.Ok ? "OK" : "FAILED", 6) + " " +
               ms.PadLeft(7);
    }

    // 清空活动记录（日志页「清空日志」；不删原始日志文件）
    public static void ClearActivity()
    {
        lock (ActivityLock) Activity.Clear();
    }

    public static List<string> RecentActivity(int n)
    {
        var result = new List<string>();
        lock (ActivityLock)
        {
            for (int i = Activity.Count - 1; i >= 0 && result.Count < n; i--)
                result.Add(FormatActivity(Activity[i]));
        }
        return result;
    }

    public static List<string> FilteredLog(string brainId, string channel, bool failOnly, string keyword)
    {
        var result = new List<string>();
        lock (ActivityLock)
        {
            for (int i = Activity.Count - 1; i >= 0 && result.Count < 500; i--)
            {
                ActivityEntry e = Activity[i];
                if (!string.IsNullOrEmpty(brainId) && e.BrainId != brainId) continue;
                if (!string.IsNullOrEmpty(channel) && e.Channel != channel) continue;
                if (failOnly && e.Ok) continue;
                if (!string.IsNullOrEmpty(keyword) &&
                    e.Action.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                    e.BrainName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                result.Add(FormatActivity(e));
            }
        }
        return result;
    }

    // 多智能体并行执行状态快照：执行侧（MuseHelper.cs 并发改造）每当
    // 正在执行的批次集合变化时调 SetExecutingTasks 喂一份快照进来，
    // 这里就能同时显示多个智能体。没人喂（旧单执行路径）时回退读
    // MuseHelper 的单执行字段 ExecutorCurrentTask，保持兼容。
    static volatile BatchTask[] ExecutingTasksSnapshot = null;

    public static void SetExecutingTasks(BatchTask[] tasks)
    {
        ExecutingTasksSnapshot = tasks;
    }

    public static string CurrentOperatorText()
    {
        BatchTask[] running = ExecutingTasksSnapshot;
        if (running == null)
        {
            BatchTask cur = ExecutorCurrentTask;
            running = cur != null ? new BatchTask[] { cur } : new BatchTask[0];
        }
        var names = new List<string>();
        var seen = new List<string>();
        bool anyRunning = false;
        foreach (BatchTask t in running)
        {
            if (t == null) continue;
            anyRunning = true;
            if (t.Source == null || !t.Source.StartsWith("ch:")) continue;
            string[] parts = t.Source.Split(':');
            if (parts.Length < 3 || seen.Contains(parts[2])) continue;
            BrainRecord b = FindBrain(parts[2]);
            if (b == null) continue;
            seen.Add(parts[2]);
            names.Add("● " + b.Name + " · " + b.Id +
                      Lang.T("（", " (") + ChannelText(parts[1]) +
                      Lang.T("）", ")"));
        }
        string who;
        if (names.Count > 0)
            who = string.Join(Lang.T("、", ", "), names.ToArray()) +
                  Lang.T(" 正在操作", " operating");
        else if (anyRunning)
            who = Lang.T("正在操作", "Operating");
        else
            who = Lang.T("空闲", "Idle");
        RefreshQueueHealth();
        if (QueueCount > 0)
            who += Lang.IsEnglish
                ? ", " + QueueCount + (QueueCount == 1 ? " batch queued" : " batches queued")
                : "，排队 " + QueueCount + " 批";
        if (Paused) who += Lang.T("，已暂停（全部拒绝）", ", paused (all rejected)");
        return who;
    }

    // ---------- 智能体管理 API ----------
    public static List<BrainInfo> ListBrains()
    {
        EnsureBrainsLoaded();
        long now = UnixNow();
        var result = new List<BrainInfo>();
        lock (BrainsLock)
        {
            foreach (BrainRecord b in Brains)
            {
                var info = new BrainInfo();
                info.Id = b.Id; info.Name = b.Name; info.ColorHex = b.ColorHex;
                info.Channel = b.LastChannel; info.Permission = b.Permission;
                info.PairedUnix = b.PairedUnix;
                info.LastActiveUnix = b.LastActiveUnix;
                info.CommandCount = b.CommandCount;
                info.Online = now - b.LastActiveUnix < 180;
                info.AllowedChannels = b.AllowedChannels;
                info.ClientId = b.ClientId;
                result.Add(info);
            }
        }
        return result;
    }

    public static bool RevokeBrain(string id)
    {
        EnsureBrainsLoaded();
        BrainRecord removed = null;
        lock (BrainsLock)
        {
            for (int i = Brains.Count - 1; i >= 0; i--)
                if (Brains[i].Id == id) { removed = Brains[i]; Brains.RemoveAt(i); }
            if (removed != null)
            {
                PendingTokenPlain.Remove(id);
                SaveBrainsLocked();
            }
        }
        if (removed == null) return false;
        Log("BRAIN revoked id=" + removed.Id + " name=" + removed.Name);
        RecordActivity(removed, removed.LastChannel, "revoke", true, 0);
        RequestMqttRestart();
        return true;
    }

    public static bool SetBrainPermission(string id, string perm)
    {
        BrainRecord b = FindBrain(id);
        if (b == null) return false;
        lock (BrainsLock)
        {
            b.Permission = NormalizePermission(perm);
            SaveBrainsLocked();
        }
        Log("BRAIN permission id=" + id + " -> " + b.Permission);
        RecordActivity(b, b.LastChannel, "permission:" + b.Permission, true, 0);
        return true;
    }

    public static bool SetBrainAllowedChannels(string id, string csv)
    {
        BrainRecord b = FindBrain(id);
        if (b == null) return false;
        var kept = new List<string>();
        foreach (string c in (csv ?? "").Split(','))
        {
            string n = NormalizeChannel(c);
            if (n.Length > 0 && !kept.Contains(n)) kept.Add(n);
        }
        lock (BrainsLock)
        {
            b.AllowedChannels = string.Join(",", kept.ToArray());
            SaveBrainsLocked();
        }
        Log("BRAIN channels id=" + id + " -> " + b.AllowedChannels);
        RecordActivity(b, b.LastChannel, "channels:" + b.AllowedChannels, true, 0);
        return true;
    }

    public static bool RenameBrain(string id, string name)
    {
        BrainRecord b = FindBrain(id);
        if (b == null || string.IsNullOrEmpty((name ?? "").Trim())) return false;
        lock (BrainsLock)
        {
            b.Name = name.Trim();
            SaveBrainsLocked();
        }
        return true;
    }

    // ---------- 配对码（6 位、5 分钟、一次性、可刷新） ----------
    static readonly object PairingLock = new object();
    static string PairingCodeValue = "";
    static long PairingCodeExpiryUnix = 0;
    static long PairingCodeGeneratedUnix = 0;
    static int PairingCodeAttempts = 0;
    static int PairConfirmInProgress = 0;
    // 配对成功计数+最近成功者：接入弹窗靠它判断「接入完成」并自动
    // 关闭（同 client_id 复用记录时智能体数不变，不能只数个数）。
    static int PairSuccessSeq = 0;
    static string PairSuccessName = "";

    static string GeneratePairingCodeLocked()
    {
        byte[] b = new byte[4];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        int n = (int)(BitConverter.ToUInt32(b, 0) % 1000000);
        PairingCodeValue = n.ToString("D6");
        PairingCodeExpiryUnix = UnixNow() + 300;
        PairingCodeGeneratedUnix = UnixNow();
        PairingCodeAttempts = 0;
        return PairingCodeValue;
    }

    public static string CurrentPairingCode()
    {
        lock (PairingLock)
        {
            if (PairingCodeValue.Length == 0 || UnixNow() > PairingCodeExpiryUnix)
                return GeneratePairingCodeLocked();
            return PairingCodeValue;
        }
    }

    public static int PairingSecondsLeft()
    {
        lock (PairingLock)
        {
            if (PairingCodeValue.Length == 0) return 0;
            long left = PairingCodeExpiryUnix - UnixNow();
            return left > 0 ? (int)left : 0;
        }
    }

    public static string RefreshPairingCode()
    {
        lock (PairingLock)
        {
            // 倒计时到 0 时 UI 调刷新、CurrentPairingCode 也会自动生成新码：
            // 刚生成（2 秒内）的码直接返回，避免两次生成互相作废。
            if (PairingCodeValue.Length > 0 && UnixNow() <= PairingCodeExpiryUnix &&
                UnixNow() - PairingCodeGeneratedUnix < 2)
                return PairingCodeValue;
            return GeneratePairingCodeLocked();
        }
    }

    // 校验配对码；输错累计 5 次作废当前码。consume=true 时校验通过即作废（一次性）。
    static bool CheckPairingCode(string code, bool consume)
    {
        lock (PairingLock)
        {
            if (PairingCodeValue.Length == 0 || UnixNow() > PairingCodeExpiryUnix)
                return false;
            if (!HashEquals((code ?? "").Trim(), PairingCodeValue))
            {
                PairingCodeAttempts++;
                if (PairingCodeAttempts >= 5)
                {
                    PairingCodeValue = "";
                    PairingCodeExpiryUnix = 0;
                    Log("PAIR code invalidated after too many wrong attempts");
                }
                return false;
            }
            if (consume)
            {
                PairingCodeValue = "";
                PairingCodeExpiryUnix = 0;
                PairingCodeAttempts = 0;
            }
            return true;
        }
    }

    // MQTT 配对消息的加密钥匙：由配对码派生，码不在 broker 上明文传输。
    static byte[] PairingKeyBytes(string code)
    {
        using (var sha = SHA256.Create())
            return sha.ComputeHash(Encoding.UTF8.GetBytes("muse-helper-pair:" + (code ?? "")));
    }

    // ---------- MQTT 线格式 v2 ----------
    // v2.<brainId>.<iv b64>.<AES-256-CBC 密文 b64>.<HMAC b64>
    // 主密钥 = SHA256(令牌 UTF-8)，即注册表里存的令牌哈希字节；
    // enc/mac 子密钥沿用旧标签，MAC 覆盖 iv+密文。v1 帧一律拒绝。
    // 配对帧 brainId 段写 "pair"，主密钥 = SHA256("muse-helper-pair:"+配对码)。
    static string MqttEncryptV2(string plain, byte[] masterKey, string brainId)
    {
        byte[] iv = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
        byte[] cipher;
        using (var aes = Aes.Create())
        {
            aes.Key = DeriveKey(masterKey, "muse-helper-enc");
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
        using (var h = new HMACSHA256(DeriveKey(masterKey, "muse-helper-mac")))
        {
            byte[] buf = new byte[iv.Length + cipher.Length];
            Buffer.BlockCopy(iv, 0, buf, 0, iv.Length);
            Buffer.BlockCopy(cipher, 0, buf, iv.Length, cipher.Length);
            mac = h.ComputeHash(buf);
        }
        return "v2." + brainId + "." + Convert.ToBase64String(iv) + "." +
               Convert.ToBase64String(cipher) + "." + Convert.ToBase64String(mac);
    }

    static string MqttDecryptV2(string wire, byte[] masterKey, out string brainId)
    {
        brainId = "";
        string[] parts = (wire ?? "").Trim().Split('.');
        if (parts.Length != 5 || parts[0] != "v2") throw new Exception("bad wire format");
        brainId = parts[1];
        byte[] iv = Convert.FromBase64String(parts[2]);
        byte[] cipher = Convert.FromBase64String(parts[3]);
        byte[] mac = Convert.FromBase64String(parts[4]);
        byte[] expect;
        using (var h = new HMACSHA256(DeriveKey(masterKey, "muse-helper-mac")))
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
            aes.Key = DeriveKey(masterKey, "muse-helper-enc");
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

    static Dictionary<string, object> ErrorJson(string code, string message)
    {
        var d = new Dictionary<string, object>();
        d["type"] = "error";
        d["code"] = code;
        d["error"] = message;
        return d;
    }

    // ---------- 配对确认弹窗 ----------
    static bool TestAutoConfirm()
    {
        return IsTestMode &&
            Environment.GetEnvironmentVariable("MUSEHELPER_TEST_AUTOCONFIRM") == "1";
    }

    // 弹窗让主人确认接入并选权限档（默认全部权限）；60 秒不理自动拒绝。
    // 返回选定的权限档，拒绝/超时返回 null。
    static string ConfirmPairing(string brainName, string channel, string remoteDesc)
    {
        if (TestAutoConfirm()) return "full";
        if (Interlocked.CompareExchange(ref PairConfirmInProgress, 1, 0) != 0)
            return null;   // 已有待确认请求，防弹窗轰炸
        try
        {
            string chosen = null;
            // 弹窗必须在主窗口 UI 线程弹、以当前最前模态窗（或主窗口）
            // 为 owner，否则会躲到主窗口底下。后台线程只等结果。
            Action showDialog = delegate
            {
                try
                {
                    using (var form = new Form())
                    {
                        form.Text = Lang.T("Muse小助手 · 新智能体接入",
                                           "Muse Helper · New agent") +
                                    (IsTestMode ? Lang.T("（测试）", " (test)") : "");
                        form.Width = Lang.IsEnglish ? 480 : 420;
                        form.Height = 260;
                        form.StartPosition = FormStartPosition.CenterParent;
                        form.TopMost = true;
                        form.Shown += delegate { form.Activate(); form.BringToFront(); };
                        form.FormBorderStyle = FormBorderStyle.FixedDialog;
                        form.MaximizeBox = false;
                        form.MinimizeBox = false;
                        var label = new Label();
                        label.Left = 20; label.Top = 18;
                        label.Width = form.Width - 40; label.Height = 90;
                        string remote = remoteDesc == "本机"
                            ? Lang.T("本机", "this computer") : remoteDesc;
                        label.Text = Lang.T("「", "\u201c") + brainName +
                                     Lang.T("」想接入这台电脑（", "\u201d wants to access this computer (") +
                                     MachineLabel() + Lang.T("）", ")") + "\r\n" +
                                     Lang.T("通道：", "Channel: ") + ChannelText(channel) +
                                     (string.IsNullOrEmpty(remote) ? ""
                                         : Lang.T("（", " (") + remote + Lang.T("）", ")")) + "\r\n" +
                                     Lang.T("允许后它就能按所选权限操作这台电脑。",
                                            "If allowed, it can operate this computer with the permission below.");
                        form.Controls.Add(label);
                        var permLabel = new Label();
                        permLabel.Left = 20; permLabel.Top = 118;
                        permLabel.Width = Lang.IsEnglish ? 90 : 80;
                        permLabel.Text = Lang.T("权限档：", "Permission:");
                        form.Controls.Add(permLabel);
                        var combo = new ComboBox();
                        combo.Left = Lang.IsEnglish ? 115 : 100; combo.Top = 114;
                        combo.Width = form.Width - combo.Left - 40;
                        combo.DropDownStyle = ComboBoxStyle.DropDownList;
                        combo.Items.Add(PermissionText("full"));
                        combo.Items.Add(PermissionText("control"));
                        combo.Items.Add(PermissionText("readonly"));
                        combo.SelectedIndex = 0;
                        form.Controls.Add(combo);
                        var allow = new Button();
                        allow.Left = form.Width - 280; allow.Top = 168;
                        allow.Width = 120; allow.Height = 36;
                        allow.Text = Lang.T("允许接入", "Allow access");
                        allow.Click += delegate
                        {
                            chosen = combo.SelectedIndex == 1 ? "control"
                                   : combo.SelectedIndex == 2 ? "readonly" : "full";
                            form.DialogResult = DialogResult.OK;
                            form.Close();
                        };
                        form.Controls.Add(allow);
                        var reject = new Button();
                        reject.Left = form.Width - 145; reject.Top = 168;
                        reject.Width = 110; reject.Height = 36;
                        reject.Text = Lang.T("拒绝", "Reject");
                        reject.Click += delegate
                        {
                            chosen = null;
                            form.DialogResult = DialogResult.Cancel;
                            form.Close();
                        };
                        form.Controls.Add(reject);
                        var timer = new System.Windows.Forms.Timer();
                        timer.Interval = 60000;
                        timer.Tick += delegate { timer.Stop(); form.Close(); };
                        timer.Start();
                        Form owner = Form.ActiveForm;
                        if (owner == null || owner == form || owner.IsDisposed)
                            owner = MainFormRef;
                        if (owner != null && !owner.IsDisposed && owner.Visible)
                            form.ShowDialog(owner);
                        else
                        {
                            form.StartPosition = FormStartPosition.CenterScreen;
                            form.ShowDialog();
                        }
                        timer.Stop();
                    }
                }
                catch { chosen = null; }
            };
            if (MainFormRef != null && MainFormRef.IsHandleCreated &&
                !MainFormRef.IsDisposed)
            {
                // Invoke 会阻塞到弹窗关闭（最长 60 秒自动拒绝），
                // 调用方是通道后台线程，不堵主界面其他事。
                try { MainFormRef.Invoke(showDialog); }
                catch { chosen = null; }
            }
            else
            {
                var th = new Thread(new ThreadStart(delegate { showDialog(); }));
                th.SetApartmentState(ApartmentState.STA);
                th.IsBackground = true;
                th.Start();
                if (!th.Join(70000)) return null;
            }
            return chosen;
        }
        finally { Interlocked.Exchange(ref PairConfirmInProgress, 0); }
    }

    // ---------- 配对处理 ----------
    // 返回响应 JSON（paired 或 error）。MQTT 通道必须带有效配对码；
    // 本地/Tailscale 可无码走弹窗，带码则先验码再弹窗。
    static Dictionary<string, object> HandlePair(string channel, Dictionary<string, object> req,
        string remoteDesc)
    {
        string name = JsonGet(req, "name").Trim();
        if (name.Length == 0) name = Lang.T("未命名智能体", "Unnamed agent");
        if (name.Length > 40) name = name.Substring(0, 40);
        // 身份唯一性：客户端必须自报稳定 client_id（本地生成 UUID 并
        // 持久保存复用）。同一 client_id 重复配对复用原记录（短编号
        // 不变、只轮换令牌），不新建智能体条目。
        string clientId = JsonGet(req, "client_id").Trim();
        if (clientId.Length == 0) clientId = JsonGet(req, "clientId").Trim();
        if (clientId.Length == 0 || clientId.Length > 64)
            return ErrorJson("client-id-required",
                Lang.T("配对必须带 client_id：请在客户端本地生成一个 UUID 并持久保存，" +
                       "以后每次配对都复用同一个 client_id，身份才不会重复建档",
                       "Pairing requires client_id: generate a UUID on the client, " +
                       "persist it, and reuse the same client_id for every pairing " +
                       "so the identity is not duplicated"));
        foreach (char c in clientId)
        {
            bool okc = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                       (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!okc)
                return ErrorJson("client-id-required",
                    Lang.T("client_id 只能含字母、数字、-、_（建议用 UUID）",
                           "client_id may only contain letters, digits, - and _ (a UUID is recommended)"));
        }
        string code = JsonGet(req, "code").Trim();
        string wantMachine = JsonGet(req, "machineId").Trim();
        if (wantMachine.Length > 0 && wantMachine != MachineId())
            return ErrorJson("wrong-machine",
                Lang.T("这张连接卡是给另一台电脑的（本机标识 ",
                       "This connection card is for another computer (this machine id ") +
                MachineId() + Lang.T("）", ")"));
        if (channel == "mqtt" || channel == "file")
        {
            if (code.Length == 0)
                return ErrorJson("code-required",
                    Lang.T("远程配对必须带 6 位配对码",
                           "Remote pairing requires the 6-digit pairing code"));
            if (!CheckPairingCode(code, false))
            {
                Log("PAIR rejected ch=" + channel + " name=" + name + " reason=bad-code");
                return ErrorJson("bad-code",
                    Lang.T("配对码不正确或已过期，请让主人在小助手里刷新配对码",
                           "Pairing code is wrong or expired; ask the owner to refresh it in Muse Helper"));
            }
        }
        else if (code.Length > 0 && !CheckPairingCode(code, false))
        {
            return ErrorJson("bad-code",
                Lang.T("配对码不正确或已过期", "Pairing code is wrong or expired"));
        }

        string permission = ConfirmPairing(name, channel, remoteDesc);
        if (permission == null)
        {
            Log("PAIR rejected ch=" + channel + " name=" + name + " reason=owner-rejected");
            RecordActivity(null, channel, "pair-rejected:" + name, false, 0);
            return ErrorJson("rejected",
                Lang.T("主人拒绝了这次接入（或 60 秒内未确认）",
                       "The owner rejected this access (or did not confirm within 60 seconds)"));
        }
        if (code.Length > 0) CheckPairingCode(code, true);   // 一次性，配对成功即作废

        string token = NewBrainToken();
        EnsureBrainsLoaded();
        BrainRecord brain = null;
        bool reused = false;
        lock (BrainsLock)
        {
            foreach (BrainRecord b in Brains)
                if (b.ClientId.Length > 0 && b.ClientId == clientId)
                { brain = b; break; }
            if (brain != null)
            {
                // 同一 client_id 再配对：复用原记录，短编号/颜色/会话
                // topic/配对时间不变，只更新名称/权限/通道并轮换令牌。
                reused = true;
                brain.Name = name;
                brain.Permission = permission;
                brain.LastActiveUnix = UnixNow();
                brain.TokenHash = TokenHashHex(token);
                brain.PendingTokenHash = "";
                brain.PendingSessionTopic = "";
                brain.PendingExpiryUnix = 0;
                brain.LastChannel = channel;
            }
            else
            {
                brain = new BrainRecord();
                // 短编号配对时生成一次、固定不变；生成时避开已有编号
                string newId;
                bool clash;
                do
                {
                    newId = RandomToken(5);
                    clash = false;
                    foreach (BrainRecord b in Brains)
                        if (b.Id == newId) { clash = true; break; }
                } while (clash);
                brain.Id = newId;
                brain.Name = name;
                brain.Permission = permission;
                brain.AllowedChannels = "local,tailscale,mqtt,file";
                brain.PairedUnix = UnixNow();
                brain.LastActiveUnix = UnixNow();
                brain.TokenHash = TokenHashHex(token);
                brain.SessionTopic = "muse-helper/s/" + RandomToken(12);
                brain.LastChannel = channel;
                brain.ClientId = clientId;
                brain.ColorHex = BrainPalette[Brains.Count % BrainPalette.Length];
                Brains.Add(brain);
            }
            SaveBrainsLocked();
        }
        lock (PairingLock) { PairSuccessSeq++; PairSuccessName = name; }
        Log("PAIR ok ch=" + channel + " id=" + brain.Id + " name=" + name +
            " perm=" + permission + (reused ? " reused=1" : ""));
        RecordActivity(brain, channel, "pair", true, 0);
        // 立刻在现有 MQTT 连接上订阅新智能体会话 topic，否则配对后第一条
        // 指令会发到未订阅的 topic 被 broker 丢弃；订阅失败才延迟重启兜底。
        bool subscribed = false;
        try
        {
            if (MqttConn != null)
            {
                MqttConn.Subscribe(brain.SessionTopic + "/cmd");
                subscribed = true;
            }
        }
        catch { }
        if (!subscribed && channel == "mqtt")
        {
            var restartTh = new Thread(new ThreadStart(delegate
            {
                Thread.Sleep(4000);
                RequestMqttRestart();
            }));
            restartTh.IsBackground = true;
            restartTh.Start();
        }
        try
        {
            if (TrayRef != null)
                TrayRef.ShowBalloonTip(3000, Lang.T("Muse小助手", "Muse Helper"),
                    Lang.T("「", "\u201c") + name +
                    Lang.T("」已接入（", "\u201d connected (") +
                    PermissionText(permission) + Lang.T("）", ")"),
                    ToolTipIcon.Info);
        }
        catch { }

        var resp = new Dictionary<string, object>();
        resp["type"] = "paired";
        resp["brainId"] = brain.Id;
        resp["token"] = token;                 // 只在配对响应里发这一次
        resp["machine"] = MachineId();
        resp["machineLabel"] = MachineLabel();
        resp["sessionTopic"] = brain.SessionTopic;
        resp["permission"] = permission;
        resp["clientId"] = clientId;
        resp["existing"] = reused;   // true=同一 client_id 复用原记录
        resp["version"] = Version;
        string reqId = JsonGet(req, "reqId");
        if (reqId.Length > 0) resp["reqId"] = reqId;
        return resp;
    }

    // ---------- 指令认证与执行 ----------
    // 认证通过返回智能体记录；tokenKind 输出 1=当前令牌 2=新令牌。
    static BrainRecord AuthenticateBrain(Dictionary<string, object> req, string channel,
        out int tokenKind, out Dictionary<string, object> error)
    {
        tokenKind = 0;
        error = null;
        string brainId = JsonGet(req, "brainId").Trim();
        string token = JsonGet(req, "token");
        BrainRecord brain = FindBrain(brainId);
        if (brain == null)
        {
            error = ErrorJson("unknown-brain",
                Lang.T("这个智能体还没配对（或已被吊销），请先配对",
                       "This agent is not paired (or was revoked); pair first"));
            return null;
        }
        tokenKind = CheckBrainToken(brain, token);
        if (tokenKind == 0)
        {
            Log("AUTH fail ch=" + channel + " id=" + brainId);
            if (IsPrevToken(brain, token))
            {
                // 旧令牌已因刷新失效：不执行指令，随拒绝下发刷新包
                // （本地管道/Tailscale 下次连接即自动换新令牌）。
                error = ErrorJson("token-refreshed",
                    Lang.T("连接已刷新，旧令牌立即失效；请用响应里的 newToken 换新令牌后重试",
                           "Connection was refreshed; the old token is invalid. " +
                           "Adopt newToken from this response and retry"));
                string plain;
                lock (BrainsLock)
                {
                    if (!PendingTokenPlain.TryGetValue(brain.Id, out plain) ||
                        plain.Length == 0)
                    {
                        // 明文已随重启丢失：再轮换一枚当场下发，旧保留不变。
                        plain = NewBrainToken();
                        brain.TokenHash = TokenHashHex(plain);
                        brain.RefreshPublished = 0;
                        PendingTokenPlain[brain.Id] = plain;
                        SaveBrainsLocked();
                    }
                }
                error["newToken"] = plain;
                error["newSessionTopic"] = brain.SessionTopic;
                error["brainId"] = brain.Id;
                PublishRefreshPackage(brain, plain);
                return null;
            }
            error = ErrorJson("bad-token",
                Lang.T("令牌不正确，请重新配对", "Token is invalid; pair again"));
            return null;
        }
        if (!BrainChannelAllowed(brain, channel))
        {
            error = ErrorJson("channel-not-allowed",
                Lang.T("主人已限定这个智能体不能走", "The owner does not allow this agent on the ") +
                ChannelText(channel) + Lang.T("通道", " channel"));
            return null;
        }
        long ts = JsonGetLong(req, "ts");
        if (ts > 0 && Math.Abs(UnixNow() - ts) > SchedulerCore.QueueTtlSeconds)
        {
            error = ErrorJson("stale-ts",
                Lang.T("指令时间戳过期，请校准时钟后重试",
                       "Command timestamp is stale; sync your clock and retry"));
            return null;
        }
        return brain;
    }

    static string SanitizeBatchId(string id, string brainId)
    {
        var sb = new StringBuilder();
        foreach (char c in (id ?? ""))
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
            if (ok) sb.Append(c);
        }
        string clean = sb.ToString();
        if (clean.Length == 0) clean = Guid.NewGuid().ToString("N").Substring(0, 12);
        string full = brainId + "-" + clean;
        if (full.Length > 64) full = full.Substring(0, 64);
        return full;
    }

    // 把一批指令注入现有调度队列；权限不够的指令不进队列、直接记 FAIL 行，
    // 其余照常执行，回执逐条对齐原顺序。done 回调收到 result JSON 对象。
    static void EnqueueBrainCommands(BrainRecord brain, string channel, string clientId,
        List<string> commands, int timeoutMs, bool keepFocus, bool waitUser,
        int connectionId, Action<Dictionary<string, object>> done)
    {
        // 原生协议 commands 里可带批次头（#timeout/#keep-focus/#wait-user/#id，
        // 见 AGENT.md 示例）：先剥出来合并参数，不能当指令进队列——否则执行
        // 条数与回执对不齐，多出一条「无回执」FAIL、整批变 partial。
        var stripped = new List<string>();
        foreach (string rawCmd in commands)
        {
            string c = (rawCmd ?? "").Trim();
            if (c.StartsWith("#timeout "))
            {
                int v;
                if (int.TryParse(c.Substring(9).Trim(), out v) && v > 0) timeoutMs = v;
            }
            else if (c == "#keep-focus") keepFocus = true;
            else if (c.StartsWith("#wait-user "))
            {
                if (c.Substring(11).Trim() == "0") waitUser = false;
            }
            else if (c.StartsWith("#id ")) { /* 批次 id 以协议 id 字段为准 */ }
            else stripped.Add(rawCmd);
        }
        commands = stripped;
        var allowed = new List<string>();
        var allowedIndex = new List<int>();
        var deniedLines = new Dictionary<int, string>();
        for (int i = 0; i < commands.Count; i++)
        {
            string cmd = (commands[i] ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            commands[i] = cmd;
            if (cmd.Length == 0)
            {
                deniedLines[i] = Lang.T("FAIL (空指令) (0ms): 空指令",
                                        "FAIL (empty) (0ms): empty command");
                continue;
            }
            if (!PermissionAllows(brain.Permission, cmd))
            {
                deniedLines[i] = "FAIL " + DescribeForLog(cmd) +
                    Lang.T(" (0ms): 权限不足（需要 ", " (0ms): insufficient permission (needs ") +
                    PermissionText(RequiredPermission(cmd)) +
                    Lang.T("，当前 ", ", current ") +
                    PermissionText(brain.Permission) + Lang.T("）", ")");
                continue;
            }
            allowed.Add(cmd);
            allowedIndex.Add(i);
        }

        Action<BatchTask> finish = delegate(BatchTask task)
        {
            var lines = new string[commands.Count];
            foreach (KeyValuePair<int, string> kv in deniedLines) lines[kv.Key] = kv.Value;
            int okCount = 0, failCount = deniedLines.Count;
            string result;
            if (task != null && task.DropResult != null)
            {
                result = task.DropResult;
                foreach (int idx in allowedIndex)
                {
                    lines[idx] = "FAIL " + DescribeForLog(commands[idx]) +
                                 (task.DropResult == "paused"
                                     ? Lang.T(" (0ms): paused 主人已暂停，全部指令拒绝执行，恢复后再发",
                                              " (0ms): paused by owner; all commands rejected, retry after resume")
                                     : Lang.T(" (0ms): 批次未执行（", " (0ms): batch not executed (") +
                                       task.DropResult + Lang.T("）", ")"));
                    failCount++;
                }
            }
            else
            {
                // 回执文本：头三行（时间/id/result/source）之后是逐条 OK/FAIL 行
                var receiptLines = new List<string>();
                if (task != null && task.Receipt != null)
                {
                    foreach (string line in task.Receipt.Split(new char[] { '\r', '\n' }))
                    {
                        string t = line.Trim();
                        if (t.StartsWith("OK ") || t.StartsWith("FAIL ")) receiptLines.Add(t);
                    }
                }
                for (int k = 0; k < allowedIndex.Count; k++)
                {
                    string line = k < receiptLines.Count ? receiptLines[k]
                        : "FAIL " + DescribeForLog(commands[allowedIndex[k]]) +
                          Lang.T(" (0ms): 无回执", " (0ms): no receipt");
                    lines[allowedIndex[k]] = line;
                    if (line.StartsWith("OK ")) okCount++; else failCount++;
                }
                result = ReceiptResult(okCount, failCount);
            }
            var resp = new Dictionary<string, object>();
            resp["type"] = "result";
            resp["id"] = clientId ?? "";
            resp["result"] = result;
            var lineList = new List<object>();
            foreach (string l in lines) lineList.Add(l ?? "");
            resp["lines"] = lineList;
            resp["out"] = task != null && task.OutText != null ? task.OutText : "";
            if (task != null && task.ShotBase64 != null &&
                task.ShotBase64.Length < 1100 * 1024)
                resp["shot"] = task.ShotBase64;
            resp["machine"] = MachineId();
            // 活动日志逐条记（动作只记指令名，不记参数原文）
            for (int i = 0; i < commands.Count; i++)
            {
                string line = lines[i] ?? "";
                long ms = 0;
                int lp = line.LastIndexOf(" (");
                int rp = line.IndexOf("ms)", lp >= 0 ? lp : 0);
                if (lp >= 0 && rp > lp)
                    long.TryParse(line.Substring(lp + 2, rp - lp - 2), out ms);
                string action = commands[i].Split(' ')[0];
                if (action == "esp32" || action == "airplay")
                {
                    string[] parts = commands[i].Split(' ');
                    if (parts.Length >= 2) action += " " + parts[1];
                }
                RecordActivity(brain, channel, action, line.StartsWith("OK "), ms);
            }
            lock (BrainsLock)
            {
                brain.LastActiveUnix = UnixNow();
                brain.LastChannel = channel;
                brain.CommandCount += commands.Count;
            }
            SaveBrainsThrottled();
            if (done != null) done(resp);
        };

        if (allowed.Count == 0)
        {
            finish(null);
            return;
        }
        var raw = new StringBuilder();
        raw.Append("#id ").Append(SanitizeBatchId(clientId, brain.Id)).Append("\r\n");
        if (timeoutMs > 0) raw.Append("#timeout ").Append(timeoutMs).Append("\r\n");
        if (keepFocus) raw.Append("#keep-focus\r\n");
        if (!waitUser) raw.Append("#wait-user 0\r\n");
        foreach (string cmd in allowed) raw.Append(cmd).Append("\r\n");
        BatchTask task = CreateTask(raw.ToString(), "ch:" + channel + ":" + brain.Id,
            0, connectionId, finish);
        EnqueueTask(task);
    }

    // 同步版（管道/TCP 每连接一个线程，阻塞等回执没问题）。
    static Dictionary<string, object> ExecuteBrainCommandsSync(BrainRecord brain, string channel,
        string clientId, List<string> commands, int timeoutMs, bool keepFocus, bool waitUser)
    {
        Dictionary<string, object> resp = null;
        var ev = new ManualResetEvent(false);
        EnqueueBrainCommands(brain, channel, clientId, commands, timeoutMs, keepFocus,
            waitUser, 0, delegate(Dictionary<string, object> r) { resp = r; ev.Set(); });
        // 队列过期 300 秒 + 最长单条指令（airplay install 600 秒）留足余量
        if (!ev.WaitOne(15 * 60 * 1000))
            return ErrorJson("timeout",
                Lang.T("指令执行超时（批次可能仍在队列中，勿用相同 id 重发）",
                       "Command timed out (the batch may still be queued; do not resend with the same id)"));
        return resp;
    }

    static List<string> ExtractCommands(Dictionary<string, object> req)
    {
        var commands = new List<string>();
        object arrObj;
        object[] arr = req.TryGetValue("commands", out arrObj) ? arrObj as object[] : null;
        if (arr != null)
        {
            foreach (object o in arr)
                if (o != null) commands.Add(o.ToString());
        }
        string single = JsonGet(req, "command");
        if (commands.Count == 0 && single.Length > 0) commands.Add(single);
        return commands;
    }

    // 原生协议入口（管道/TCP 的 JSON 行；MQTT 解密后也走这里，connectionId 传连接代次）。
    static Dictionary<string, object> HandleNativeJson(string channel, string json,
        string remoteDesc, int connectionId, Action<Dictionary<string, object>> asyncDone)
    {
        Dictionary<string, object> req;
        try { req = JsonParseObject(json); }
        catch { return ErrorJson("bad-json", Lang.T("请求不是合法 JSON", "Request is not valid JSON")); }
        if (req == null) return ErrorJson("bad-json", Lang.T("请求不是合法 JSON", "Request is not valid JSON"));
        string type = JsonGet(req, "type").Trim().ToLowerInvariant();

        if (type == "hello" || type == "ping")
        {
            var resp = new Dictionary<string, object>();
            resp["type"] = "hello";
            resp["machine"] = MachineId();
            resp["machineLabel"] = MachineLabel();
            resp["hostname"] = Environment.MachineName;
            resp["version"] = Version;
            resp["paused"] = Paused;
            var chans = new List<object>();
            foreach (string ch in new string[] { "local", "tailscale", "mqtt", "file" })
                if (ChannelEnabled(ch)) chans.Add(ch);
            resp["channels"] = chans;
            return resp;
        }
        if (type == "pair")
        {
            if (!ChannelEnabled(channel))
                return ErrorJson("channel-off",
                    ChannelText(channel) + Lang.T("通道未启用", " channel is disabled"));
            return HandlePair(channel, req, remoteDesc);
        }
        if (type == "cmd")
        {
            if (!ChannelEnabled(channel))
                return ErrorJson("channel-off",
                    ChannelText(channel) + Lang.T("通道未启用", " channel is disabled"));
            int tokenKind;
            Dictionary<string, object> error;
            BrainRecord brain = AuthenticateBrain(req, channel, out tokenKind, out error);
            if (brain == null) return error;
            // 新令牌首条指令 = 刷新确认，清 retained 包（MQTT 在 HandleMqttWire 里清）。
            List<string> commands = ExtractCommands(req);
            if (commands.Count == 0)
                return ErrorJson("empty", Lang.T("commands 为空", "commands is empty"));
            string clientId = JsonGet(req, "id");
            int timeoutMs = (int)JsonGetLong(req, "timeoutMs");
            object kfObj, wuObj;
            bool keepFocus = req.TryGetValue("keepFocus", out kfObj) &&
                             kfObj is bool && (bool)kfObj;
            bool waitUser = !(req.TryGetValue("waitUser", out wuObj) &&
                              wuObj is bool && !(bool)wuObj);
            lock (BrainsLock)
            {
                brain.LastActiveUnix = UnixNow();
                brain.LastChannel = channel;
            }
            if (asyncDone != null)
            {
                EnqueueBrainCommands(brain, channel, clientId, commands, timeoutMs,
                    keepFocus, waitUser, connectionId, asyncDone);
                return null;   // 结果经 asyncDone 回
            }
            return ExecuteBrainCommandsSync(brain, channel, clientId, commands,
                timeoutMs, keepFocus, waitUser);
        }
        return ErrorJson("bad-type", Lang.T("不认识的 type：", "Unknown type: ") + type);
    }

    // ---------- 本地命名管道 ----------
    static NamedPipeServerStream PipeListener = null;

    static void ClosePipeListener()
    {
        NamedPipeServerStream p = PipeListener;
        PipeListener = null;
        try { if (p != null) p.Dispose(); } catch { }
    }

    static void PipeServerLoop()
    {
        while (true)
        {
            if (!ChannelEnabled("local"))
            {
                PipeStatus = "disabled";
                Thread.Sleep(1000);
                continue;
            }
            NamedPipeServerStream server = null;
            try
            {
                // ACL 只放行当前登录用户：挡其他 Windows 用户和系统服务，
                // 连进来之后仍要过配对令牌认证（两层防护）。
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    WindowsIdentity.GetCurrent().User,
                    PipeAccessRights.FullControl, AccessControlType.Allow));
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, security);
                PipeListener = server;
                PipeStatus = "listening";
                server.WaitForConnection();
                NamedPipeServerStream conn = server;
                server = null;
                PipeListener = null;
                var th = new Thread(new ThreadStart(delegate { HandleLineConnection(conn, "local", "本机"); }));
                th.IsBackground = true;
                th.Start();
            }
            catch (Exception ex)
            {
                if (ChannelEnabled("local"))
                {
                    PipeStatus = "error:" + ex.Message;
                    Log("PIPE error: " + ex.Message);
                    Thread.Sleep(2000);
                }
            }
            finally
            {
                if (server != null) { try { server.Dispose(); } catch { } }
            }
        }
    }

    // 管道/TCP 共用：JSON 行协议，一行请求一行响应，长连接可连续发。
    static void HandleLineConnection(Stream stream, string channel, string remoteDesc)
    {
        try
        {
            using (stream)
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.AutoFlush = true;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Trim().Length == 0) continue;
                    Dictionary<string, object> resp;
                    try { resp = HandleNativeJson(channel, line, remoteDesc, 0, null); }
                    catch (Exception ex) { resp = ErrorJson("internal", ex.Message); }
                    if (resp != null) writer.WriteLine(JsonBuild(resp));
                }
            }
        }
        catch { }
    }

    // ---------- Tailscale TCP 15299 ----------
    static TcpListener TcpListenerRef = null;
    static bool TailscaleFirewallAttempted = false;

    static void CloseTcpListener()
    {
        TcpListener l = TcpListenerRef;
        TcpListenerRef = null;
        try { if (l != null) l.Stop(); } catch { }
    }

    static void EnsureTailscaleFirewallRule()
    {
        if (TailscaleFirewallAttempted || IsTestMode) return;
        TailscaleFirewallAttempted = true;
        try
        {
            string show = RunCapture("netsh.exe",
                "advfirewall firewall show rule name=\"MuseHelper Tailscale\"");
            if (show != null && show.IndexOf("MuseHelper Tailscale") >= 0) return;
            RunCapture("netsh.exe",
                "advfirewall firewall add rule name=\"MuseHelper Tailscale\" dir=in " +
                "action=allow protocol=TCP localport=" + TailscalePort + " profile=any");
            Log("TAILSCALE firewall rule added for port " + TailscalePort);
        }
        catch { }
    }

    static void TcpServerLoop()
    {
        while (true)
        {
            if (!ChannelEnabled("tailscale"))
            {
                TailscaleStatus = "disabled";
                Thread.Sleep(1000);
                continue;
            }
            string addr = FindTailscaleAddress();
            if (addr.Length == 0)
            {
                // 没登录/没装 Tailscale 就不监听，状态如实显示，不占端口。
                TailscaleStatus = TailscaleInstalled()
                    ? "ts-not-logged-in" : "ts-not-installed";
                Thread.Sleep(5000);
                continue;
            }
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Parse(addr), TailscalePort);
                listener.Start();
                TcpListenerRef = listener;
                TailscaleStatus = "ts-listening:" + addr;
                Log("TAILSCALE listening " + addr + ":" + TailscalePort);
                EnsureTailscaleFirewallRule();
                while (ChannelEnabled("tailscale") && FindTailscaleAddress() == addr)
                {
                    if (!listener.Pending()) { Thread.Sleep(200); continue; }
                    TcpClient client = listener.AcceptTcpClient();
                    string remote = "";
                    try { remote = client.Client.RemoteEndPoint.ToString(); } catch { }
                    var th = new Thread(new ThreadStart(delegate
                    {
                        try { HandleLineConnection(client.GetStream(), "tailscale", remote); }
                        catch { }
                        try { client.Close(); } catch { }
                    }));
                    th.IsBackground = true;
                    th.Start();
                }
            }
            catch (Exception ex)
            {
                if (ChannelEnabled("tailscale"))
                {
                    TailscaleStatus = "error:" + ex.Message;
                    Log("TAILSCALE error: " + ex.Message);
                    Thread.Sleep(3000);
                }
            }
            finally
            {
                if (TcpListenerRef == listener) TcpListenerRef = null;
                try { if (listener != null) listener.Stop(); } catch { }
            }
        }
    }

    // ---------- 文件兼容通道（默认关，令牌签名才执行） ----------
    // 格式：首行 #brain <id>，次行 #sig <base64>，其后 #id/#ts/指令。
    // 签名密钥由令牌派生：SignFileBatch(body, SHA256(令牌))，规范化沿用旧逻辑。
    static bool IsFileSource(string source)
    {
        return source != null && (source.StartsWith("queue:") ||
               source == "cmd-file" || source.StartsWith("ch:file"));
    }

    static void FileChannelLoop()
    {
        bool wasEnabled = false;
        while (true)
        {
            if (!ChannelEnabled("file"))
            {
                FileStatus = "disabled";
                wasEnabled = false;
                Thread.Sleep(1000);
                continue;
            }
            if (!wasEnabled)
            {
                // 刚开启：建队列目录、清旧指令文件防重放。
                try { Directory.CreateDirectory(QueueDir); } catch { }
                try { File.WriteAllText(CmdFile, ""); } catch { }
                CleanupQueueDoneFiles();
                wasEnabled = true;
                FileStatus = "listening";
                Log("FILE channel enabled, dir=" + AppDir);
            }
            try
            {
                lock (FileScanLock)
                {
                    foreach (string queueFile in PendingQueueFiles())
                    {
                        string raw;
                        if (!TryReadStableText(queueFile, out raw)) continue;
                        if (raw.Trim().Length == 0)
                        {
                            try { File.Delete(queueFile); } catch { }
                            continue;
                        }
                        string donePath = Path.ChangeExtension(queueFile, ".done");
                        try { File.Delete(queueFile); } catch { }
                        ProcessFileBatch(raw, donePath);
                    }
                    if (File.Exists(CmdFile))
                    {
                        string raw;
                        if (TryReadStableText(CmdFile, out raw) && raw.Trim().Length > 0)
                        {
                            try { File.WriteAllText(CmdFile, ""); } catch { }
                            ProcessFileBatch(raw, null);
                        }
                    }
                }
            }
            catch (Exception ex) { Log("FILE loop error: " + ex.Message); }
            Thread.Sleep(800);
        }
    }

    static void ProcessFileBatch(string raw, string donePath)
    {
        string text = (raw ?? "").TrimStart('\uFEFF');
        int nl = text.IndexOf('\n');
        string first = (nl < 0 ? text : text.Substring(0, nl)).Trim();
        string rest = nl < 0 ? "" : text.Substring(nl + 1);
        BrainRecord brain = null;
        if (first.StartsWith("#brain "))
            brain = FindBrain(first.Substring(7).Trim());
        string body, reason;
        bool ok = false;
        if (brain != null && BrainChannelAllowed(brain, "file"))
            ok = VerifyFileBatch(rest, HexToBytes(brain.TokenHash), UnixNow(),
                                 out body, out reason);
        else { body = null; reason = brain == null ? "unknown-brain" : "channel-not-allowed"; }
        if (!ok)
        {
            Log("FILE batch rejected reason=" + reason);
            string rej = RejectedReceipt("ch:file");
            try { if (donePath != null) AtomicWriteText(donePath, rej); } catch { }
            try { AtomicWriteText(DoneFile, rej); } catch { }
            if (brain != null) RecordActivity(brain, "file", "batch-rejected", false, 0);
            return;
        }
        // 解析指令做权限过滤，越权指令不进队列、回执里记 FAIL 行。
        var lines = new List<string>(body.Split(new char[] { '\r', '\n' }));
        string batchId; int timeoutMs; bool keepFocus, waitUser;
        List<string> commands;
        ParseBatchHeader(lines, out batchId, out timeoutMs, out keepFocus, out waitUser,
                         out commands);
        lock (BrainsLock)
        {
            brain.LastActiveUnix = UnixNow();
            brain.LastChannel = "file";
        }
        EnqueueBrainCommands(brain, "file", batchId ?? "", commands, timeoutMs,
            keepFocus, waitUser, 0, delegate(Dictionary<string, object> resp)
            {
                var sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("o")).Append("\r\n");
                sb.Append("id=").Append(JsonGet(resp, "id")).Append("\r\n");
                sb.Append("result=").Append(JsonGet(resp, "result")).Append("\r\n");
                sb.Append("source=ch:file:").Append(brain.Id).Append("\r\n");
                object arrObj;
                object[] arr = resp.TryGetValue("lines", out arrObj) ? arrObj as object[] : null;
                if (arr != null)
                    foreach (object o in arr) sb.Append(o).Append("\r\n");
                string outText = JsonGet(resp, "out");
                if (outText.Length > 0)
                    sb.Append("---OUT---\r\n").Append(outText).Append("\r\n");
                string receipt = sb.ToString();
                try { if (donePath != null) AtomicWriteText(donePath, receipt); } catch { }
                try { AtomicWriteText(DoneFile, receipt); } catch { }
            });
    }

    // ---------- MQTT 多 topic ----------
    // 基础 topic 只作配对入口：<base>/pair 收、<base>/pair-result 回；
    // 每智能体独立会话 topic：<session>/cmd 收、<session>/result 回。
    static void HandleMqttWire(string topic, string wire, MqttConfig cfg,
        MqttClient client, int connectionId)
    {
        string baseTopic = cfg.Topic;
        if (topic == baseTopic + "/pair")
        {
            string code;
            lock (PairingLock) code = PairingCodeValue;
            if (code.Length == 0 || PairingSecondsLeft() == 0)
            {
                Log("MQTT pair dropped: no active pairing code");
                return;
            }
            string plain, frameBrain;
            try { plain = MqttDecryptV2(wire, PairingKeyBytes(code), out frameBrain); }
            catch { Log("MQTT pair dropped: bad signature/format (code mismatch or v1 frame)"); return; }
            if (frameBrain != "pair") { Log("MQTT pair dropped: bad frame brain segment"); return; }
            // 配对弹窗最长 60 秒，放独立线程不堵其他智能体的指令。
            var th = new Thread(new ThreadStart(delegate
            {
                Dictionary<string, object> resp;
                try { resp = HandleNativeJson("mqtt", plain, "MQTT", connectionId, null); }
                catch (Exception ex) { resp = ErrorJson("internal", ex.Message); }
                try
                {
                    client.Publish(baseTopic + "/pair-result",
                        MqttEncryptV2(JsonBuild(resp), PairingKeyBytes(code), "pair"), false);
                }
                catch (Exception ex)
                {
                    Log("MQTT pair-result publish failed: " + ex.Message);
                    try { client.Close(); } catch { }
                }
            }));
            th.IsBackground = true;
            th.Start();
            return;
        }

        // 会话 topic：当前 topic 收指令；旧 topic 只收 refresh-ack，
        // 旧 topic 的指令明确拒绝并附刷新包（旧令牌已失效）。
        BrainRecord brain = null;
        bool prevTopic = false, ackTopic = false;
        EnsureBrainsLoaded();
        lock (BrainsLock)
        {
            foreach (BrainRecord b in Brains)
            {
                if (topic == b.SessionTopic + "/cmd") { brain = b; break; }
                if (b.RefreshPendingUnix > 0 && b.PrevSessionTopic.Length > 0 &&
                    topic == b.PrevSessionTopic + "/refresh-ack")
                { brain = b; ackTopic = true; break; }
                if (b.RefreshPendingUnix > 0 && b.PrevSessionTopic.Length > 0 &&
                    topic == b.PrevSessionTopic + "/cmd")
                { brain = b; prevTopic = true; break; }
            }
        }
        if (brain == null)
        {
            Log("MQTT drop: unknown session topic " + topic);
            return;
        }
        byte[] masterKey = HexToBytes((prevTopic || ackTopic) ? brain.PrevTokenHash : brain.TokenHash);
        string plain2, frameBrain2;
        try { plain2 = MqttDecryptV2(wire, masterKey, out frameBrain2); }
        catch { Log("MQTT drop: bad signature/format brain=" + brain.Id); return; }
        if (frameBrain2 != brain.Id)
        {
            Log("MQTT drop: frame brain mismatch topic brain=" + brain.Id);
            return;
        }
        if (ackTopic)
        {
            try
            {
                var ack = JsonParseObject(plain2);
                if (ack != null && JsonGet(ack, "type") == "refresh-ack" &&
                    JsonGet(ack, "brainId") == brain.Id)
                    ClearRefreshPending(brain, client);
            }
            catch { }
            return;
        }
        if (prevTopic)
        {
            // 旧令牌指令：拒绝执行，加密回 token-refreshed + 刷新包字段。
            string plainTok;
            lock (BrainsLock)
            {
                if (!PendingTokenPlain.TryGetValue(brain.Id, out plainTok) ||
                    plainTok.Length == 0)
                {
                    plainTok = NewBrainToken();
                    brain.TokenHash = TokenHashHex(plainTok);
                    brain.RefreshPublished = 0;
                    PendingTokenPlain[brain.Id] = plainTok;
                    SaveBrainsLocked();
                }
            }
            var err = ErrorJson("token-refreshed",
                Lang.T("连接已刷新，旧令牌立即失效；请换新令牌后重试",
                       "Connection was refreshed; the old token is invalid. Adopt the new token and retry"));
            err["newToken"] = plainTok;
            err["newSessionTopic"] = brain.SessionTopic;
            err["brainId"] = brain.Id;
            try
            {
                client.Publish(brain.PrevSessionTopic + "/result",
                    MqttEncryptV2(JsonBuild(err), masterKey, brain.Id), false);
            }
            catch { }
            PublishRefreshPackage(brain, plainTok);
            Log("MQTT old-token command rejected (refreshed) id=" + brain.Id);
            return;
        }
        // 新令牌指令且刷新待确认：解密成功即证明已拿到新令牌，清 retained。
        if (brain.RefreshPendingUnix > 0) ClearRefreshPending(brain, client);
        string resultTopic = brain.SessionTopic + "/result";
        Dictionary<string, object> syncResp = HandleNativeJson("mqtt", plain2, "MQTT",
            connectionId, delegate(Dictionary<string, object> resp)
            {
                try
                {
                    client.Publish(resultTopic,
                        MqttEncryptV2(JsonBuild(resp), masterKey, brain.Id), false);
                }
                catch (Exception ex)
                {
                    Log("MQTT result publish failed: " + ex.Message);
                    try { client.Close(); } catch { }
                }
            });
        if (syncResp != null)
        {
            // 认证失败等同步错误也加密回给该智能体的 result topic。
            try
            {
                client.Publish(resultTopic,
                    MqttEncryptV2(JsonBuild(syncResp), masterKey, brain.Id), false);
            }
            catch { try { client.Close(); } catch { } }
        }
    }

    static void MqttLoopV2()
    {
        int backoffSec = 2;
        while (true)
        {
            MqttRestartEvent.Reset();
            MqttRestartRequested = false;
            if (!ChannelEnabled("mqtt"))
            {
                MqttState = "disabled";
                MqttLastError = "";
                WaitMqttRestart(1000);
                continue;
            }
            if (MqttManualOff)
            {
                MqttState = "manual-off";
                MqttLastError = "";
                WaitMqttRestart(1000);
                continue;
            }
            MqttConfig cfg = null;
            try { cfg = LoadOrCreateMqttConfig(); } catch { }
            if (cfg == null || string.IsNullOrEmpty(cfg.Broker) ||
                string.IsNullOrEmpty(cfg.Topic))
            {
                MqttState = "disabled";
                MqttLastError = "mqtt-not-configured";
                WaitMqttRestart(5000);
                continue;
            }
            var client = new MqttClient();
            MqttConn = client;
            string clientId = "muse-helper-" + RandomToken(6);
            if (!client.Connect(cfg, clientId, cfg.Topic + "/online"))
            {
                MqttState = "disconnected";
                MqttLastError = string.IsNullOrEmpty(client.LastError)
                    ? "mqtt-connect-failed" : client.LastError;
                Log("MQTT connect failed " + cfg.Broker + ":" + cfg.Port + " " + client.LastError);
                if (WaitMqttRestart(backoffSec * 1000)) backoffSec = 2;
                else backoffSec = Math.Min(30, backoffSec * 2);
                continue;
            }
            var connectedAt = DateTime.UtcNow;
            MqttLastError = "";
            MqttState = "connected";
            Log("MQTT connected " + cfg.Broker + ":" + cfg.Port + " baseTopic=" + cfg.Topic);
            try
            {
                client.Subscribe(cfg.Topic + "/pair");
                EnsureBrainsLoaded();
                lock (BrainsLock)
                {
                    foreach (BrainRecord b in Brains)
                    {
                        if (b.SessionTopic.Length > 0)
                            client.Subscribe(b.SessionTopic + "/cmd");
                        if (b.RefreshPendingUnix > 0 && b.PrevSessionTopic.Length > 0)
                        {
                            client.Subscribe(b.PrevSessionTopic + "/refresh-ack");
                            client.Subscribe(b.PrevSessionTopic + "/cmd");
                        }
                    }
                }
                client.Publish(cfg.Topic + "/online", "1", true);
                // 刷新包还没发布出去的（刷新时 MQTT 断开/进程重启丢明文）：
                // 再轮换一枚新令牌补发 retained，旧保留不变，客户端下次运行自动换。
                EnsureBrainsLoaded();
                List<BrainRecord> needPublish = new List<BrainRecord>();
                lock (BrainsLock)
                {
                    foreach (BrainRecord b in Brains)
                        if (b.RefreshPendingUnix > 0 && b.RefreshPublished == 0)
                            needPublish.Add(b);
                }
                foreach (BrainRecord b in needPublish)
                {
                    string tok = NewBrainToken();
                    lock (BrainsLock)
                    {
                        b.TokenHash = TokenHashHex(tok);
                        PendingTokenPlain[b.Id] = tok;
                        SaveBrainsLocked();
                    }
                    PublishRefreshPackage(b, tok);
                }
                int connectionId = Interlocked.Increment(ref MqttConnectionSeq);
                var connDead = new ManualResetEvent(false);
                string deadReason = "";
                var reader = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        while (!MqttRestartRequested)
                        {
                            string topic, text;
                            bool isMsg;
                            try { isMsg = client.ReadMessage(out topic, out text); }
                            catch (Exception ex)
                            {
                                string d = DescribeException(ex);
                                if (d.IndexOf("timed out") >= 0 || d.IndexOf("10060") >= 0) continue;
                                throw;
                            }
                            if (isMsg) HandleMqttWire(topic, text, cfg, client, connectionId);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!MqttRestartRequested)
                        {
                            deadReason = DescribeException(ex);
                            Log("MQTT read failed: " + ex.Message);
                        }
                    }
                    finally { connDead.Set(); }
                }));
                reader.IsBackground = true;
                reader.Start();
                var pinger = new Thread(new ThreadStart(delegate
                {
                    while (!MqttRestartRequested && !connDead.WaitOne(0))
                    {
                        for (int i = 0; i < 20; i++)
                        {
                            if (MqttRestartRequested || connDead.WaitOne(0)) return;
                            Thread.Sleep(1000);
                        }
                        try { client.Ping(); }
                        catch (Exception ex)
                        {
                            if (!MqttRestartRequested)
                            {
                                deadReason = DescribeException(ex);
                                Log("MQTT ping failed: " + ex.Message);
                            }
                            connDead.Set();
                            try { client.Close(); } catch { }
                            return;
                        }
                    }
                }));
                pinger.IsBackground = true;
                pinger.Start();
                while (!MqttRestartRequested && !connDead.WaitOne(500)) { }
                ClearMqttTasks(connectionId, "connection closed");
                try { client.Close(); } catch { }
                if (!MqttRestartRequested && deadReason.Length > 0)
                    throw new Exception(deadReason);
            }
            catch (Exception ex)
            {
                if (MqttRestartRequested)
                {
                    MqttLastError = "";
                    Log("MQTT disconnected for restart");
                }
                else
                {
                    MqttLastError = DescribeException(ex);
                    Log("MQTT disconnected: " + ex.Message);
                }
            }
            MqttState = MqttRestartRequested ? "restarting" : "disconnected";
            client.Close();
            if (!MqttRestartRequested)
            {
                if ((DateTime.UtcNow - connectedAt).TotalSeconds > 60) backoffSec = 2;
                if (WaitMqttRestart(backoffSec * 1000)) backoffSec = 2;
                else backoffSec = Math.Min(30, backoffSec * 2);
            }
        }
    }

    // ---------- 通道总启动（Main 调用） ----------
    public static void StartChannels()
    {
        if (ChannelsStarted) return;
        ChannelsStarted = true;
        EnsureBrainsLoaded();
        EnsureChannelStatesLoaded();
        if (ProcessedIds == null)
            ProcessedIds = LoadProcessedIds();
        Log("CHANNELS start local=" + ChannelEnabled("local") +
            " tailscale=" + ChannelEnabled("tailscale") +
            " mqtt=" + ChannelEnabled("mqtt") +
            " file=" + ChannelEnabled("file") +
            " brains=" + ListBrains().Count +
            (IsTestMode ? " TEST datadir=" + AppDir : ""));
        var pipe = new Thread(PipeServerLoop);
        pipe.IsBackground = true;
        pipe.Start();
        var tcp = new Thread(TcpServerLoop);
        tcp.IsBackground = true;
        tcp.Start();
        var mqtt = new Thread(MqttLoopV2);
        mqtt.IsBackground = true;
        mqtt.Start();
        var file = new Thread(FileChannelLoop);
        file.IsBackground = true;
        file.Start();
    }

    // ---------- 连接卡 ----------
    // 卡里只有 5 分钟短命配对码，绝不放长期令牌/主密钥。
    // EMQX 直接用共享账号进卡；未确认时返回 NEED_SHARED_CONFIRM:，
    // 主人确认后走 MakeConnectionCardSharedConfirmed 生成。
    public static string MakeConnectionCard(string kind)
    {
        return BuildConnectionCard(kind, false);
    }

    public static string MakeConnectionCardSharedConfirmed(string kind)
    {
        return BuildConnectionCard(kind, true);
    }

    static string BuildConnectionCard(string kind, bool sharedConfirmed)
    {
        kind = (kind ?? "all").Trim().ToLowerInvariant();
        if (kind != "local" && kind != "remote" && kind != "all") kind = "all";
        MqttConfig cfg = LoadOrCreateMqttConfig();
        bool wantLocal = kind != "remote" && ChannelEnabled("local");
        bool wantTailscale = kind != "local" && ChannelEnabled("tailscale") &&
                             FindTailscaleAddress().Length > 0;
        bool wantMqtt = kind != "local" && ChannelEnabled("mqtt") &&
                        !string.IsNullOrEmpty(cfg.Broker);
        bool wantFile = kind == "all" && ChannelEnabled("file");
        if (!wantLocal && !wantTailscale && !wantMqtt && !wantFile)
            throw new InvalidOperationException(Lang.T(
                "没有可用通道：先在「连接」页开启至少一个通道，再接入智能体。",
                "No channel available: enable at least one channel on the Connections page first."));

        string mqttUser = "", mqttPass = "", mqttNote = "";
        if (wantMqtt)
        {
            if (cfg.Channel == "emqx")
            {
                // EMQX 直接用共享账号进卡，生成前弹一次简短确认。
                if (!sharedConfirmed) return "NEED_SHARED_CONFIRM:";
                mqttUser = cfg.EmqxUsername;
                mqttPass = cfg.EmqxPassword;
                mqttNote = Lang.T(
                    "风险：卡里含 EMQX 账号密码，请勿泄露给无关的人。",
                    "Risk: this card contains the EMQX account password; do not share it with unrelated people.");
            }
            else
            {
                mqttUser = cfg.PublicUsername;
                mqttPass = cfg.PublicPassword;
                mqttNote = (mqttUser.Length > 0 || mqttPass.Length > 0)
                    ? Lang.T(
                        "风险：卡里 broker 账号密码是长期凭据，拿到卡能连 broker 看会话 topic，但指令加密、无配对码/主人确认/令牌执行不了；吊销单个智能体不能失效它，改 broker 密码才行。",
                        "Risk: the broker username/password in this card is a long-lived credential; anyone with the card can connect and see session topics, but payloads are encrypted and commands need the code, owner confirmation and a token. Revoking one agent does not invalidate it; changing the broker password does.")
                    : Lang.T(
                        "风险：公共 MQTT broker 谁都能连、能看会话 topic，但指令加密、无配对码/主人确认/令牌执行不了指令。",
                        "Risk: anyone can connect to this public MQTT broker and see session topics, but payloads are encrypted and commands need the code, owner confirmation and a token.");
            }
        }

        string pairingCode = kind == "local" ? "" : CurrentPairingCode();
        long pairingExpiresAt = kind == "local" ? 0 : UnixNow() + PairingSecondsLeft();

        var bounds = Screen.PrimaryScreen.Bounds;
        var machine = new Dictionary<string, object>();
        machine["id"] = MachineId();
        machine["hostname"] = Environment.MachineName;
        machine["label"] = MachineLabel();
        machine["os"] = Environment.OSVersion.VersionString;
        machine["screen"] = bounds.Width + "x" + bounds.Height;
        machine["helperVersion"] = Version;

        var channels = new Dictionary<string, object>();
        var order = new List<object>();
        if (wantLocal)
        {
            var d = new Dictionary<string, object>();
            d["pipe"] = PipeName;
            channels["local"] = d;
            order.Add("local");
        }
        if (wantTailscale)
        {
            var d = new Dictionary<string, object>();
            d["host"] = FindTailscaleAddress();
            d["port"] = TailscalePort;
            channels["tailscale"] = d;
            order.Add("tailscale");
        }
        if (wantMqtt)
        {
            var d = new Dictionary<string, object>();
            d["broker"] = cfg.Broker;
            d["port"] = cfg.Port;
            d["tls"] = cfg.Tls;
            d["username"] = mqttUser;
            d["password"] = mqttPass;
            d["baseTopic"] = cfg.Topic;
            channels["mqtt"] = d;
            order.Add("mqtt");
        }
        if (wantFile)
        {
            var d = new Dictionary<string, object>();
            d["dir"] = AppDir;
            channels["file"] = d;
            order.Add("file");
        }

        var card = new Dictionary<string, object>();
        card["version"] = 2;
        card["kind"] = kind;   // local=给本地智能体 remote=给远程智能体 all=全通道
        card["language"] = Lang.IsEnglish ? "en" : "zh";
        card["machine"] = machine;
        card["pairingCode"] = pairingCode;
        card["pairingExpiresAt"] = pairingExpiresAt;
        card["channels"] = channels;
        card["order"] = order;

        string kindText = kind == "local"
            ? Lang.T("给本地智能体", "For a local agent")
            : kind == "remote"
                ? Lang.T("给远程智能体", "For a remote agent")
                : Lang.T("全通道", "All channels");
        // 精简版式：一行人话 + JSON + 配对/指令/注意；与 JSON 重复的字段不再用文字重复。
        var sb = new StringBuilder();
        sb.AppendLine(Lang.T("【Muse小助手连接卡】", "[Muse Helper connection card] ") +
                      MachineLabel() + (IsTestMode ? Lang.T("（测试实例）", " (test instance)") : "") +
                      " · " + kindText + " · " +
                      (pairingCode.Length > 0
                          ? Lang.T("配对码 " + pairingCode + "，5 分钟内有效、只能用一次，配对时主人还会在电脑上点允许",
                                   "pairing code " + pairingCode + ", valid 5 minutes, single use; the owner also clicks Allow")
                          : Lang.T("无需配对码，主人在电脑上弹窗确认",
                                   "no pairing code; the owner confirms in a popup")));
        sb.AppendLine(Lang.T("⚠ 不要搜索本地文件或旧仓库，按本卡直接写最小客户端连，先完成配对。",
                             "⚠ Do NOT search local files or old repos; write a minimal client from this card and pair first."));
        if (mqttNote.Length > 0) sb.AppendLine(mqttNote);
        sb.AppendLine("```json");
        sb.AppendLine(JsonBuild(card));
        sb.AppendLine("```");
        sb.AppendLine(Lang.T("■ 配对（通道按 JSON 的 order 顺序试，一次会话只走一条）",
                             "■ Pairing (try channels in the JSON order; one per session)"));
        sb.AppendLine(Lang.T("  先发 {\"type\":\"hello\"} 核对 machine=",
                             "  Send {\"type\":\"hello\"} first, check machine=") +
                      MachineId() + Lang.T("，再发配对请求（本地/私有直连可不带 code）：",
                                           ", then pair (local/private direct may omit code):"));
        sb.AppendLine("  {\"type\":\"pair\",\"name\":\"你的名字\",\"client_id\":\"<本地持久保存的UUID>\",\"code\":\"配对码\",\"channel\":\"通道名\",\"machineId\":\"" + MachineId() + "\"}");
        sb.AppendLine(Lang.T("  client_id 必须持久保存复用，不要每次新生成；同一 client_id 重新配对复用原记录、短编号不变。成功返回 {type:\"paired\",brainId,token,machine,sessionTopic,existing}，token 只发一次，保存好。",
                             "  Persist and reuse client_id; pairing again with the same client_id reuses the record and short id. Success returns {type:\"paired\",brainId,token,machine,sessionTopic,existing}; the token is sent once, store it."));
        sb.AppendLine(Lang.T("■ 指令", "■ Commands"));
        sb.AppendLine("  {\"type\":\"cmd\",\"brainId\":\"..\",\"token\":\"..\",\"id\":\"唯一编号\",\"ts\":当前unix秒,\"commands\":[\"status\"]} → {type:\"result\",id,result,lines[],out,shot}（shot=截图 JPEG base64）");
        sb.AppendLine(Lang.T("  click/rclick/dblclick x y，drag x1 y1 x2 y2，scroll n，move x y；type 文本，key 键名；capture [x y w h]（物理像素，截图已缩放，点前换算）；ps 命令，status，sleep 毫秒",
                             "  click/rclick/dblclick x y, drag x1 y1 x2 y2, scroll n, move x y; type text, key name; capture [x y w h] (physical pixels; screenshots are scaled, convert before clicking); ps command, status, sleep ms"));
        sb.AppendLine("  esp32 scan|pair|connect|disconnect|status|<板子指令>；airplay install|uninstall|start|stop|status|diag|set fps=30 size=portrait720");
        if (wantMqtt)
        {
            sb.AppendLine(Lang.T("  MQTT 线格式 v2：帧 v2.<brainId>.<iv b64>.<AES-256-CBC密文 b64>.<HMAC b64>；主密钥=SHA256(令牌UTF-8)，enc/mac 子密钥=HMAC(主密钥,\"muse-helper-enc\"/\"muse-helper-mac\")，MAC 覆盖 iv+密文。AES 可用系统 openssl。",
                                 "  MQTT wire v2: frame v2.<brainId>.<iv b64>.<AES-256-CBC ciphertext b64>.<HMAC b64>; master=SHA256(token UTF-8), enc/mac subkeys=HMAC(master,\"muse-helper-enc\"/\"muse-helper-mac\"), MAC over iv+ciphertext. AES via system openssl."));
            sb.AppendLine(Lang.T("  配对帧 brainId 段写 pair、主密钥=SHA256(\"muse-helper-pair:\"+配对码)，先订 <baseTopic>/pair-result 再发 <baseTopic>/pair；指令发 <sessionTopic>/cmd、收 <sessionTopic>/result。",
                                 "  Pairing frame: brainId segment=pair, master=SHA256(\"muse-helper-pair:\"+code); subscribe <baseTopic>/pair-result before publishing <baseTopic>/pair. Commands: publish <sessionTopic>/cmd, subscribe <sessionTopic>/result."));
            sb.AppendLine(Lang.T("  刷新：主人点刷新后旧令牌立即失效；每次连 MQTT 先订 <sessionTopic>/refresh（retained，旧令牌加密），解出 newToken/newSessionTopic 换新后回 ack 到 <旧sessionTopic>/refresh-ack，再用新令牌发指令。",
                                 "  Refresh: after the owner refreshes, the old token is invalid immediately. On each MQTT connect first subscribe <sessionTopic>/refresh (retained, encrypted with the old token), adopt newToken/newSessionTopic, ack on <oldSessionTopic>/refresh-ack, then command with the new token."));
        }
        if (wantFile)
            sb.AppendLine(Lang.T("  文件兼容：首行 #brain <brainId>，次行 #sig <base64>，其后 #id/#ts/指令；签名=HMAC-SHA256(规范化正文，密钥=HMAC(SHA256(令牌),\"muse-helper-file-mac\"))；写 muse-helper-queue\\<时间戳>-<id>.cmd（先临时名再改名），同名 .done 为回执。",
                                 "  File compat: line1 #brain <brainId>, line2 #sig <base64>, then #id/#ts/commands; sig=HMAC-SHA256(normalized body, key=HMAC(SHA256(token),\"muse-helper-file-mac\")); write muse-helper-queue\\<timestamp>-<id>.cmd (temp then rename), matching .done is the receipt."));
        sb.AppendLine(Lang.T("■ 注意：锁屏/登录界面/UAC 安全桌面操作不了；主人暂停时全部指令一律拒绝（result=paused，包括 status/截图），恢复后再发。",
                             "■ Notes: lock/sign-in/UAC secure desktop cannot be operated; while paused all commands are rejected (result=paused, including status/capture); retry after resume."));
        if (kind == "local")
        {
            sb.AppendLine(Lang.T("■ 最小本地客户端（保存为 muse_local_client.py 直接运行，Python 标准库；改 name 为你的名字，token 存 ~/.muse-helper-local.json 复用）",
                                 "■ Minimal local client (save as muse_local_client.py and run, stdlib only; set name to yours, token saved in ~/.muse-helper-local.json)"));
            sb.AppendLine("```python");
            sb.AppendLine("import json, os, time, uuid");
            sb.AppendLine("PIPE = r\"\\\\.\\pipe\\" + PipeName + "\"");
            sb.AppendLine("MACHINE = \"" + MachineId() + "\"");
            sb.AppendLine("STATE = os.path.expanduser('~/.muse-helper-local.json')");
            sb.AppendLine("st = json.load(open(STATE)) if os.path.exists(STATE) else {}");
            sb.AppendLine("st.setdefault('client_id', str(uuid.uuid4()))");
            sb.AppendLine("f = open(PIPE, 'r+b', buffering=0)");
            sb.AppendLine("def rpc(obj):");
            sb.AppendLine("    f.write((json.dumps(obj) + '\\n').encode()); return json.loads(f.readline())");
            sb.AppendLine("hello = rpc({'type': 'hello'})");
            sb.AppendLine("assert hello.get('machine') == MACHINE, hello");
            sb.AppendLine("if not st.get('token'):");
            sb.AppendLine("    r = rpc({'type': 'pair', 'name': 'MyAgent', 'client_id': st['client_id'],");
            sb.AppendLine("             'channel': 'local', 'machineId': MACHINE})");
            sb.AppendLine("    assert r.get('type') == 'paired', r  # owner clicks Allow in the popup");
            sb.AppendLine("    st.update(brainId=r['brainId'], token=r['token'])");
            sb.AppendLine("    json.dump(st, open(STATE, 'w'))");
            sb.AppendLine("r = rpc({'type': 'cmd', 'brainId': st['brainId'], 'token': st['token'],");
            sb.AppendLine("         'id': uuid.uuid4().hex, 'ts': int(time.time()), 'commands': ['status']})");
            sb.AppendLine("print(json.dumps(r, ensure_ascii=False, indent=1))");
            sb.AppendLine("```");
        }
        return sb.ToString();
    }

    public static string MakeMcpConfig()
    {
        string exe = System.Windows.Forms.Application.ExecutablePath;
        var args = new List<object>();
        args.Add("--mcp");
        if (IsTestMode)
        {
            args.Add("--test");
            args.Add("--datadir");
            args.Add(AppDir);
            args.Add("--pipe");
            args.Add(PipeName);
        }
        var server = new Dictionary<string, object>();
        server["command"] = exe;
        server["args"] = args;
        var servers = new Dictionary<string, object>();
        servers["muse-helper"] = server;
        var root = new Dictionary<string, object>();
        root["mcpServers"] = servers;
        var sb = new StringBuilder();
        sb.AppendLine(Lang.T(
            "把下面这段粘进你的 MCP 客户端配置（Cursor / Claude Desktop 等），" +
            "重启客户端后就能看到小助手的工具：",
            "Paste this into your MCP client config (Cursor / Claude Desktop etc.) " +
            "and restart the client to see the Muse Helper tools:"));
        sb.AppendLine("```json");
        sb.AppendLine(JsonBuild(root));
        sb.AppendLine("```");
        sb.AppendLine(Lang.T("首次调用时小助手会在电脑上弹窗确认配对，令牌保存在 ",
                             "On first use Muse Helper pops up a pairing confirmation; " +
                             "the token is stored in ") +
                      Path.Combine(AppDir, "mcp-token.json") + Lang.T("。", "."));
        sb.AppendLine(Lang.T("前提：Muse小助手常驻实例正在运行（托盘里有图标）。",
                             "Prerequisite: the Muse Helper resident instance is running (tray icon)."));
        return sb.ToString();
    }

    // ---------- 刷新连接（旧令牌立即失效，新令牌 retained 加密下发） ----------
    // 口径：点刷新 = 旧令牌立即不能执行指令；新令牌/新会话 topic 用旧令牌
    // 加密、以 MQTT retained 发到旧会话 topic/refresh，客户端下次运行先订阅
    // 该 topic、解密换令牌、回 ack 后清除 retained。用户不用转交连接卡。
    // 本地管道/Tailscale：下次连接用旧令牌发指令时，拒绝响应里附刷新包。
    public static string RefreshBrainConnection(string id)
    {
        BrainRecord brain = FindBrain(id);
        if (brain == null)
            return Lang.T("没找到这个智能体（可能已被吊销）。",
                          "Agent not found (it may have been revoked).");
        string newToken = NewBrainToken();
        lock (BrainsLock)
        {
            if (brain.RefreshPendingUnix == 0)
            {
                brain.PrevTokenHash = brain.TokenHash;
                brain.PrevSessionTopic = brain.SessionTopic;
            }
            // 已有待确认刷新时保留最初的旧保留（客户端手里那枚），只再轮换新令牌。
            brain.TokenHash = TokenHashHex(newToken);
            brain.SessionTopic = "muse-helper/s/" + RandomToken(12);
            brain.RefreshPendingUnix = UnixNow();
            brain.RefreshPublished = 0;
            brain.PendingTokenHash = "";
            brain.PendingSessionTopic = "";
            brain.PendingExpiryUnix = 0;
            PendingTokenPlain[brain.Id] = newToken;
            SaveBrainsLocked();
        }
        Log("BRAIN refresh: old token invalidated immediately id=" + brain.Id + " name=" + brain.Name);
        RecordActivity(brain, brain.LastChannel, "refresh", true, 0);
        bool published = PublishRefreshPackage(brain, newToken);
        bool subscribed = false;
        try
        {
            if (MqttConn != null)
            {
                MqttConn.Subscribe(brain.SessionTopic + "/cmd");
                if (brain.PrevSessionTopic.Length > 0)
                {
                    MqttConn.Subscribe(brain.PrevSessionTopic + "/refresh-ack");
                    MqttConn.Subscribe(brain.PrevSessionTopic + "/cmd");
                }
                subscribed = true;
            }
        }
        catch { }
        if (!subscribed) RequestMqttRestart();
        return Lang.T("已刷新「", "Refreshed \u201c") + brain.Name +
               Lang.T("」：旧令牌已立即失效。", "\u201d: its old token is invalid now. ") +
               (published
                   ? Lang.T("新令牌已加密下发，它下次运行时会自动换新令牌，不用你转交连接卡。",
                            "The new token was sent encrypted; it will adopt it automatically next run. No card to hand over.")
                   : Lang.T("MQTT 当前未连接，新令牌将在 MQTT 重连后加密下发，它下次运行时自动换新，不用你转交连接卡。",
                            "MQTT is offline; the new token will be sent encrypted once MQTT reconnects and adopted automatically next run. No card to hand over.")) +
               Lang.T("名称和短编号不变。", " Name and short id are unchanged.");
    }

    // ---------- MCP stdio 适配器（--mcp） ----------
    // 客户端以 stdio 拉起本进程（普通权限），它经命名管道连常驻实例转发；
    // 首次连接走配对弹窗，令牌存 AppDir\mcp-token.json（测试模式即 datadir）。
    static NamedPipeClientStream McpPipe = null;
    static StreamReader McpPipeReader = null;
    static StreamWriter McpPipeWriter = null;
    static string McpBrainId = "";
    static string McpToken = "";
    static string McpClientId = "";   // 稳定 UUID，存 mcp-token.json 复用
    static string McpClientName = "";   // 空 = 用当前语言的默认名

    static string McpTokenFile { get { return Path.Combine(AppDir, "mcp-token.json"); } }

    static void McpLoadToken()
    {
        try
        {
            if (!File.Exists(McpTokenFile)) return;
            var d = JsonParseObject(File.ReadAllText(McpTokenFile));
            if (d == null) return;
            McpBrainId = JsonGet(d, "brainId");
            McpToken = JsonGet(d, "token");
            McpClientId = JsonGet(d, "clientId");
        }
        catch { }
    }

    static void McpSaveToken()
    {
        try
        {
            var d = new Dictionary<string, object>();
            d["brainId"] = McpBrainId;
            d["token"] = McpToken;
            d["clientId"] = McpClientId;
            d["pipe"] = PipeName;
            AtomicWriteText(McpTokenFile, JsonBuild(d) + "\r\n");
        }
        catch { }
    }

    static bool McpConnectPipe()
    {
        try
        {
            if (McpPipe != null && McpPipe.IsConnected) return true;
        }
        catch { }
        try
        {
            if (McpPipe != null) McpPipe.Dispose();
        }
        catch { }
        McpPipe = null;
        try
        {
            var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(3000);
            McpPipe = pipe;
            McpPipeReader = new StreamReader(pipe, new UTF8Encoding(false));
            McpPipeWriter = new StreamWriter(pipe, new UTF8Encoding(false));
            McpPipeWriter.AutoFlush = true;
            return true;
        }
        catch { return false; }
    }

    // 发一条原生协议 JSON，读回一行响应；管道断了重连重试一次。
    static Dictionary<string, object> McpSendNative(Dictionary<string, object> req)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!McpConnectPipe())
                return ErrorJson("helper-offline",
                    Lang.T("连不上 Muse小助手常驻实例（管道 ",
                           "Cannot reach the Muse Helper resident instance (pipe ") +
                    PipeName +
                    Lang.T("），请先启动小助手（托盘里应有图标）",
                           "); start Muse Helper first (look for the tray icon)"));
            try
            {
                McpPipeWriter.WriteLine(JsonBuild(req));
                string line = McpPipeReader.ReadLine();
                if (line == null) throw new IOException("pipe closed");
                var resp = JsonParseObject(line);
                if (resp == null)
                    return ErrorJson("bad-response",
                        Lang.T("小助手返回了无法解析的响应",
                               "Muse Helper returned an unparseable response"));
                {

                    string newToken = JsonGet(resp, "newToken");
                    if (newToken.Length > 0)
                    {
                        McpToken = newToken;
                        McpSaveToken();
                    }
                    return resp;
                }
            }
            catch
            {
                try { if (McpPipe != null) McpPipe.Dispose(); } catch { }
                McpPipe = null;
            }
        }
        return ErrorJson("pipe-error",
            Lang.T("与小助手常驻实例的管道通信失败",
                   "Pipe communication with the Muse Helper resident instance failed"));
    }

    static Dictionary<string, object> McpPair()
    {
        var req = new Dictionary<string, object>();
        req["type"] = "pair";
        req["name"] = McpClientName.Length > 0
            ? McpClientName : Lang.T("MCP 客户端", "MCP client");
        req["channel"] = "local";
        if (McpClientId.Length == 0)
        {
            McpClientId = Guid.NewGuid().ToString();
            McpSaveToken();
        }
        req["client_id"] = McpClientId;
        Dictionary<string, object> resp = McpSendNative(req);
        if (JsonGet(resp, "type") == "paired")
        {
            McpBrainId = JsonGet(resp, "brainId");
            McpToken = JsonGet(resp, "token");
            McpSaveToken();
        }
        return resp;
    }

    static Dictionary<string, object> McpRunCommands(List<string> commands, int timeoutMs)
    {
        if (McpBrainId.Length == 0 || McpToken.Length == 0)
        {
            Dictionary<string, object> pairResp = McpPair();
            if (JsonGet(pairResp, "type") != "paired") return pairResp;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var req = new Dictionary<string, object>();
            req["type"] = "cmd";
            req["brainId"] = McpBrainId;
            req["token"] = McpToken;
            req["id"] = Guid.NewGuid().ToString("N").Substring(0, 12);
            req["ts"] = UnixNow();
            var arr = new List<object>();
            foreach (string c in commands) arr.Add(c);
            req["commands"] = arr;
            if (timeoutMs > 0) req["timeoutMs"] = timeoutMs;
            Dictionary<string, object> resp = McpSendNative(req);
            string code = JsonGet(resp, "code");
            if (attempt == 0 && (code == "bad-token" || code == "unknown-brain"))
            {
                // 令牌被吊销/失效：重新配对（弹窗确认）后重试一次。
                McpBrainId = "";
                McpToken = "";
                Dictionary<string, object> pairResp = McpPair();
                if (JsonGet(pairResp, "type") != "paired") return pairResp;
                continue;
            }
            return resp;
        }
        return ErrorJson("auth", Lang.T("配对失败", "Pairing failed"));
    }

    static Dictionary<string, object> McpTool(string name, string desc,
        Dictionary<string, object> properties, string[] required)
    {
        var schema = new Dictionary<string, object>();
        schema["type"] = "object";
        schema["properties"] = properties;
        var reqList = new List<object>();
        foreach (string r in required) reqList.Add(r);
        schema["required"] = reqList;
        var tool = new Dictionary<string, object>();
        tool["name"] = name;
        tool["description"] = desc;
        tool["inputSchema"] = schema;
        return tool;
    }

    static Dictionary<string, object> McpProp(string type, string desc)
    {
        var d = new Dictionary<string, object>();
        d["type"] = type;
        d["description"] = desc;
        return d;
    }

    static List<object> McpToolList()
    {
        var tools = new List<object>();
        tools.Add(McpTool("status", Lang.T("查看电脑与小助手状态（版本/屏幕/暂停/通道/队列/ESP32/投屏）", "Computer and Muse Helper status (version/screen/paused/channels/queue/ESP32/AirPlay)"),
            new Dictionary<string, object>(), new string[0]));
        var shotProps = new Dictionary<string, object>();
        shotProps["x"] = McpProp("integer", Lang.T("区域左上角 x（物理像素，可选）", "Region left x (physical pixels, optional)"));
        shotProps["y"] = McpProp("integer", Lang.T("区域左上角 y（可选）", "Region top y (optional)"));
        shotProps["w"] = McpProp("integer", Lang.T("区域宽（可选）", "Region width (optional)"));
        shotProps["h"] = McpProp("integer", Lang.T("区域高（可选）", "Region height (optional)"));
        tools.Add(McpTool("screenshot", Lang.T("截屏（全屏或指定区域），返回 JPEG 图片", "Screenshot (full screen or region), returns a JPEG image"), shotProps, new string[0]));
        var xy = new Dictionary<string, object>();
        xy["x"] = McpProp("integer", Lang.T("x 坐标（物理像素）", "x coordinate (physical pixels)"));
        xy["y"] = McpProp("integer", Lang.T("y 坐标（物理像素）", "y coordinate (physical pixels)"));
        tools.Add(McpTool("click", Lang.T("左键单击", "Left click"), xy, new string[] { "x", "y" }));
        tools.Add(McpTool("rclick", Lang.T("右键单击", "Right click"), xy, new string[] { "x", "y" }));
        tools.Add(McpTool("dblclick", Lang.T("左键双击", "Double click"), xy, new string[] { "x", "y" }));
        tools.Add(McpTool("move", Lang.T("移动鼠标", "Move mouse"), xy, new string[] { "x", "y" }));
        var dragProps = new Dictionary<string, object>();
        dragProps["x1"] = McpProp("integer", Lang.T("起点 x", "Start x"));
        dragProps["y1"] = McpProp("integer", Lang.T("起点 y", "Start y"));
        dragProps["x2"] = McpProp("integer", Lang.T("终点 x", "End x"));
        dragProps["y2"] = McpProp("integer", Lang.T("终点 y", "End y"));
        tools.Add(McpTool("drag", Lang.T("拖拽", "Drag"), dragProps, new string[] { "x1", "y1", "x2", "y2" }));
        var scrollProps = new Dictionary<string, object>();
        scrollProps["notches"] = McpProp("integer", Lang.T("滚动格数，正数向下", "Wheel notches, positive scrolls down"));
        tools.Add(McpTool("scroll", Lang.T("滚轮滚动", "Scroll wheel"), scrollProps, new string[] { "notches" }));
        var typeProps = new Dictionary<string, object>();
        typeProps["text"] = McpProp("string", Lang.T("要输入的文本（中文走剪贴板）", "Text to type (CJK goes via clipboard)"));
        tools.Add(McpTool("type", Lang.T("输入文本", "Type text"), typeProps, new string[] { "text" }));
        var keyProps = new Dictionary<string, object>();
        keyProps["keys"] = McpProp("string", Lang.T("键名，如 ENTER、TAB、F5、^v、%F4", "Key name, e.g. ENTER, TAB, F5, ^v, %F4"));
        tools.Add(McpTool("key", Lang.T("按键", "Press key"), keyProps, new string[] { "keys" }));
        var sleepProps = new Dictionary<string, object>();
        sleepProps["ms"] = McpProp("integer", Lang.T("等待毫秒", "Milliseconds to wait"));
        tools.Add(McpTool("sleep", Lang.T("等待", "Wait"), sleepProps, new string[] { "ms" }));
        var psProps = new Dictionary<string, object>();
        psProps["command"] = McpProp("string", Lang.T("PowerShell 命令（管理员权限）", "PowerShell command (admin)"));
        psProps["timeoutMs"] = McpProp("integer", Lang.T("超时毫秒，默认 60000", "Timeout in ms, default 60000"));
        tools.Add(McpTool("run_command", Lang.T("以管理员权限执行 PowerShell 命令", "Run a PowerShell command as admin"), psProps,
            new string[] { "command" }));
        var espProps = new Dictionary<string, object>();
        espProps["action"] = McpProp("string",
            Lang.T("status|scan|pair|connect|disconnect|command（command 时 arg 为板子指令，如 ping/home/click/move 200 0）", "status|scan|pair|connect|disconnect|command (with command, arg is a board command such as ping/home/click/move 200 0)"));
        espProps["arg"] = McpProp("string", Lang.T("pair/connect 的板子名字片段，或 command 的板子指令", "Board name fragment for pair/connect, or the board command for command"));
        tools.Add(McpTool("esp32", Lang.T("ESP32 蓝牙连板（借板子以 HID 操作手机）", "ESP32 Bluetooth board (operate a phone via HID through the board)"), espProps,
            new string[] { "action" }));
        var airProps = new Dictionary<string, object>();
        airProps["action"] = McpProp("string", "status|diag|start|stop|install|uninstall|set");
        airProps["params"] = McpProp("string", Lang.T(
            "action=set 时的参数，如 fps=30 size=portrait720 audio=off（decode/fps/sync/size/audio/h265/topmost/winsize）",
            "For action=set, e.g. fps=30 size=portrait720 audio=off (decode/fps/sync/size/audio/h265/topmost/winsize)"));
        tools.Add(McpTool("airplay", Lang.T("UxPlay 投屏（接收 iPhone 投屏）管理", "UxPlay AirPlay receiver management (iPhone screen mirroring)"), airProps,
            new string[] { "action" }));
        return tools;
    }

    static string McpArgString(Dictionary<string, object> args, string key)
    {
        return args == null ? "" : JsonGet(args, key);
    }

    static int McpArgInt(Dictionary<string, object> args, string key, int fallback)
    {
        if (args == null) return fallback;
        object v;
        if (!args.TryGetValue(key, out v) || v == null) return fallback;
        try { return Convert.ToInt32(v); } catch { return fallback; }
    }

    static Dictionary<string, object> McpCallTool(string name, Dictionary<string, object> args)
    {
        string command = null;
        int timeoutMs = 0;
        if (name == "status") command = "status";
        else if (name == "screenshot")
        {
            int w = McpArgInt(args, "w", 0), h = McpArgInt(args, "h", 0);
            command = (w > 0 && h > 0)
                ? "capture " + McpArgInt(args, "x", 0) + " " + McpArgInt(args, "y", 0) +
                  " " + w + " " + h
                : "capture";
        }
        else if (name == "click" || name == "rclick" || name == "dblclick" || name == "move")
            command = name + " " + McpArgInt(args, "x", 0) + " " + McpArgInt(args, "y", 0);
        else if (name == "drag")
            command = "drag " + McpArgInt(args, "x1", 0) + " " + McpArgInt(args, "y1", 0) +
                      " " + McpArgInt(args, "x2", 0) + " " + McpArgInt(args, "y2", 0);
        else if (name == "scroll")
            command = "scroll " + McpArgInt(args, "notches", 0);
        else if (name == "type")
            command = "type " + McpArgString(args, "text").Replace("\r", " ").Replace("\n", " ");
        else if (name == "key")
            command = "key " + McpArgString(args, "keys").Trim();
        else if (name == "sleep")
            command = "sleep " + McpArgInt(args, "ms", 0);
        else if (name == "run_command")
        {
            command = "ps " + McpArgString(args, "command").Replace("\r", " ").Replace("\n", " ");
            timeoutMs = McpArgInt(args, "timeoutMs", 0);
        }
        else if (name == "esp32")
        {
            string action = McpArgString(args, "action").Trim().ToLowerInvariant();
            string arg = McpArgString(args, "arg").Trim();
            if (action == "command") command = "esp32 " + arg;
            else command = "esp32 " + action + (arg.Length > 0 ? " " + arg : "");
        }
        else if (name == "airplay")
            command = "airplay " + McpArgString(args, "action").Trim().ToLowerInvariant();
            string airParams = McpArgString(args, "params").Trim();
            if (airParams.Length > 0) command += " " + airParams;
        else
            return ErrorJson("unknown-tool",
                Lang.T("不认识的工具：", "Unknown tool: ") + name);

        Dictionary<string, object> resp = McpRunCommands(
            new List<string> { command }, timeoutMs);
        var content = new List<object>();
        bool isError = false;
        if (JsonGet(resp, "type") == "error")
        {
            isError = true;
            var item = new Dictionary<string, object>();
            item["type"] = "text";
            item["text"] = JsonGet(resp, "error");
            content.Add(item);
        }
        else
        {
            string result = JsonGet(resp, "result");
            isError = result != "ok";
            var sb = new StringBuilder();
            object arrObj;
            object[] arr = resp.TryGetValue("lines", out arrObj) ? arrObj as object[] : null;
            if (arr != null)
                foreach (object o in arr) sb.AppendLine(o == null ? "" : o.ToString());
            string outText = JsonGet(resp, "out");
            if (outText.Length > 0) sb.Append(outText);
            var item = new Dictionary<string, object>();
            item["type"] = "text";
            item["text"] = sb.ToString().TrimEnd();
            content.Add(item);
            string shot = JsonGet(resp, "shot");
            if (shot.Length > 0)
            {
                var img = new Dictionary<string, object>();
                img["type"] = "image";
                img["data"] = shot;
                img["mimeType"] = "image/jpeg";
                content.Add(img);
            }
        }
        var resultObj = new Dictionary<string, object>();
        resultObj["content"] = content;
        resultObj["isError"] = isError;
        return resultObj;
    }

    static void RunMcpAdapter()
    {
        McpLoadToken();
        using (var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
        using (var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
        {
            writer.AutoFlush = true;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                Dictionary<string, object> req;
                try { req = JsonParseObject(line); }
                catch { continue; }
                if (req == null) continue;
                string method = JsonGet(req, "method");
                object idObj;
                bool hasId = req.TryGetValue("id", out idObj) && idObj != null;
                object paramsObj;
                var parms = req.TryGetValue("params", out paramsObj)
                    ? paramsObj as Dictionary<string, object> : null;
                Dictionary<string, object> result = null;
                Dictionary<string, object> rpcError = null;

                if (method == "initialize")
                {
                    string proto = parms != null ? JsonGet(parms, "protocolVersion") : "";
                    if (parms != null)
                    {
                        object ciObj;
                        var ci = parms.TryGetValue("clientInfo", out ciObj)
                            ? ciObj as Dictionary<string, object> : null;
                        if (ci != null && JsonGet(ci, "name").Length > 0)
                            McpClientName = JsonGet(ci, "name");
                    }
                    result = new Dictionary<string, object>();
                    result["protocolVersion"] = proto.Length > 0 ? proto : "2024-11-05";
                    var caps = new Dictionary<string, object>();
                    caps["tools"] = new Dictionary<string, object>();
                    result["capabilities"] = caps;
                    var info = new Dictionary<string, object>();
                    info["name"] = "muse-helper";
                    info["version"] = Version;
                    result["serverInfo"] = info;
                }
                else if (method == "ping")
                {
                    result = new Dictionary<string, object>();
                }
                else if (method == "tools/list")
                {
                    result = new Dictionary<string, object>();
                    result["tools"] = McpToolList();
                }
                else if (method == "tools/call")
                {
                    string toolName = parms != null ? JsonGet(parms, "name") : "";
                    object argsObj;
                    var args = parms != null && parms.TryGetValue("arguments", out argsObj)
                        ? argsObj as Dictionary<string, object> : null;
                    try { result = McpCallTool(toolName, args); }
                    catch (Exception ex)
                    {
                        rpcError = new Dictionary<string, object>();
                        rpcError["code"] = -32603;
                        rpcError["message"] = ex.Message;
                    }
                }
                else if (method.StartsWith("notifications/"))
                {
                    continue;
                }
                else
                {
                    rpcError = new Dictionary<string, object>();
                    rpcError["code"] = -32601;
                    rpcError["message"] = "method not found: " + method;
                }

                if (!hasId) continue;
                var resp = new Dictionary<string, object>();
                resp["jsonrpc"] = "2.0";
                resp["id"] = idObj;
                if (rpcError != null) resp["error"] = rpcError;
                else resp["result"] = result;
                writer.WriteLine(JsonBuild(resp));
            }
        }
    }
}
