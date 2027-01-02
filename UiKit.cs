using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using System.Threading;
using System.Collections.Generic;
using System.Globalization;

// Muse小助手 · 界面基础件（纯 GDI+ 自绘，无第三方依赖，.NET Framework 4.x / C# 5）

// 自绘单行文字标签：标准 Label 绘制时首字左轴承落在控件左边缘外被裁
// （副标题「配」、状态「已」左端被切，右移坐标和 Padding 都治不好，
// Padding 在兼容绘制下不生效）。这里文字从内缩 4px 处画起，首字完整。
internal class UiTextLabel : Control
{
    public bool Ellipsis;
    public bool Wrap; // 多行换行（顶部栏当前操作者等长文本）
    public UiTextLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
    }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Invalidate(); }
    protected override void OnForeColorChanged(EventArgs e) { base.OnForeColorChanged(e); Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        TextFormatFlags mf = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        if (Wrap)
        {
            TextRenderer.DrawText(e.Graphics, Text, Font,
                new Rectangle(2, 0, Math.Max(1, Width - 4), Height), ForeColor,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak |
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }
        else if (Ellipsis)
        {
            // 矩形从 0 起不裁左轴承，前导空格把字形推离左边缘
            TextRenderer.DrawText(e.Graphics, " " + Text, Font,
                new Rectangle(0, 0, Width, Height), ForeColor,
                mf | TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
        else
        {
            // GDI TextRenderer 在此字号下首字左笔画缺失（实测矩形/按点都缺），
            // 改 GDI+ DrawString + GenericTypographic，字形完整。
            Graphics g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            SizeF gs = g.MeasureString(Text, Font, int.MaxValue, StringFormat.GenericTypographic);
            using (SolidBrush b = new SolidBrush(ForeColor))
                g.DrawString(Text, Font, b, 6f, Math.Max(0f, (Height - gs.Height) / 2f),
                    StringFormat.GenericTypographic);
        }
    }
}


// ===== 多语言资源（中/英）=====
// 全界面文案统一走这里：其他文件（Channels.cs 生成连接卡、托盘菜单等）
// 直接用 Lang.T("中文", "English") 取当前语言文案，或用 Lang.IsEnglish 分支。
// 模式存 config 的 language 键：auto（跟随系统，中文系统中文、其余英文）/ zh / en。
// SetMode 切换即时生效：先刷新所有 Bind/Track 注册过的控件，再触发 Changed，
// 订阅方在 Changed 里刷新动态文案（状态、计数等）。
internal static class Lang
{
    public static bool IsEnglish;
    public static string Mode = "auto";
    public static event Action Changed;

    static Lang()
    {
        IsEnglish = !SystemIsChinese();
    }

    public static bool SystemIsChinese()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        }
        catch { return false; }
    }

    // 当前语言文案：所有新文案都用这个，zh/en 成对写在调用处。
    public static string T(string zh, string en)
    {
        return IsEnglish ? (en ?? zh ?? "") : (zh ?? en ?? "");
    }

    // 带占位符的文案：Lang.F("共 {0} 个", "{0} total", n)
    public static string F(string zhFormat, string enFormat, params object[] args)
    {
        try { return string.Format(T(zhFormat, enFormat), args); }
        catch { return T(zhFormat, enFormat); }
    }

    // 按中文原文查字典翻译（静态标签/按钮/导航的自动翻译走这里）。
    // 字典没有的原文原样返回，动态拼接文案请改用 T/F。
    public static string Tr(string zh)
    {
        if (!IsEnglish || string.IsNullOrEmpty(zh)) return zh;
        string en;
        return En.TryGetValue(zh, out en) ? en : zh;
    }

    public static bool HasTranslation(string zh)
    {
        return !string.IsNullOrEmpty(zh) && En.ContainsKey(zh);
    }

    // 不受当前语言影响的英文译文。切换回调执行时 IsEnglish 已翻转，
    // 拿 Tr(zh) 和控件现有文字比对在英->中方向永远对不上，必须用这个。
    public static string EnglishOf(string zh)
    {
        string en;
        return zh != null && En.TryGetValue(zh, out en) ? en : zh;
    }

    // 把一段已生成的文本里已知的中文短语换成英文（反之亦然），
    // 给状态/结果这类动态文本在切换语言时兜底刷新用。
    public static string TranslateKnown(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string result = text;
        if (IsEnglish)
        {
            foreach (string zh in ZhKeysByLength)
                if (result.IndexOf(zh, StringComparison.Ordinal) >= 0)
                    result = result.Replace(zh, En[zh]);
        }
        else
        {
            foreach (KeyValuePair<string, string> kv in EnByValueLength)
                if (kv.Value.Length >= 3 &&
                    result.IndexOf(kv.Value, StringComparison.Ordinal) >= 0)
                    result = result.Replace(kv.Value, kv.Key);
        }
        return result;
    }

    // 切换语言模式（auto/zh/en）；有效语言变了才刷新控件并触发 Changed。
    // 必须在 UI 线程调用（会直接改控件文字）。
    public static void SetMode(string mode)
    {
        string m = (mode ?? "auto").Trim().ToLowerInvariant();
        if (m != "zh" && m != "en") m = "auto";
        Mode = m;
        bool en = m == "en" || (m == "auto" && !SystemIsChinese());
        if (en == IsEnglish) return;
        IsEnglish = en;
        ApplyBindings();
        Action h = Changed;
        if (h != null) h();
    }

    private class Binding
    {
        public WeakReference<Control> ControlRef;
        public Func<string> Text;
        public Func<Control, string> Apply;
    }

    private static readonly List<Binding> Bindings = new List<Binding>();

    // 把控件文字绑定到当前语言：立即赋值，之后每次切换语言自动刷新。
    // 例：Lang.Bind(label, delegate { return Lang.T("首页", "Home"); });
    public static void Bind(Control control, Func<string> text)
    {
        if (control == null || text == null) return;
        Bindings.Add(new Binding
        {
            ControlRef = new WeakReference<Control>(control),
            Text = text
        });
        try { control.Text = text(); } catch { }
    }

    public static void Bind(Control control, string zh, string en)
    {
        Bind(control, delegate { return T(zh, en); });
    }

    // 自定义刷新：apply 收到控件，返回要赋给 Text 的字符串，
    // 返回 null 表示不改 Text（只做重绘/改宽度等副作用）。
    public static void Track(Control control, Func<Control, string> apply)
    {
        if (control == null || apply == null) return;
        Bindings.Add(new Binding
        {
            ControlRef = new WeakReference<Control>(control),
            Apply = apply
        });
    }

    private static void ApplyBindings()
    {
        for (int i = Bindings.Count - 1; i >= 0; i--)
        {
            Binding b = Bindings[i];
            Control c;
            if (!b.ControlRef.TryGetTarget(out c) || c.IsDisposed)
            {
                Bindings.RemoveAt(i);
                continue;
            }
            try
            {
                if (b.Apply != null)
                {
                    string next = b.Apply(c);
                    if (next != null) c.Text = next;
                }
                else if (b.Text != null) c.Text = b.Text();
            }
            catch { }
        }
    }

    private static List<string> zhKeysByLength;
    private static List<string> ZhKeysByLength
    {
        get
        {
            if (zhKeysByLength == null)
            {
                zhKeysByLength = new List<string>(En.Keys);
                zhKeysByLength.Sort(delegate(string a, string b)
                { return b.Length.CompareTo(a.Length); });
            }
            return zhKeysByLength;
        }
    }

    private static List<KeyValuePair<string, string>> enByValueLength;
    private static List<KeyValuePair<string, string>> EnByValueLength
    {
        get
        {
            if (enByValueLength == null)
            {
                enByValueLength = new List<KeyValuePair<string, string>>(En);
                enByValueLength.Sort(delegate(KeyValuePair<string, string> a,
                                              KeyValuePair<string, string> b)
                { return b.Value.Length.CompareTo(a.Value.Length); });
            }
            return enByValueLength;
        }
    }

    // 静态文案字典：键是界面上的中文原文，值是英文。
    // 动态拼接文案不在这里，调用处用 Lang.T / Lang.F 成对写。
    private static readonly Dictionary<string, string> En =
        new Dictionary<string, string>
    {
        { "Muse 小助手", "Muse Helper" },
        { "Muse小助手", "Muse Helper" },
        { "Muse小助手（测试）", "Muse Helper (Test)" },
        { "首页", "Home" },
        { "开关与配置在「连接」页", "Switches and settings are on the Connections page" },
        { "当前执行 / 指令队列", "Now running / Command queue" },
        { "通道", "Channels" },
        { "连接", "Connections" },
        { "智能体", "Agents" },
        { "日志", "Log" },
        { "UxPlay投屏", "UxPlay Mirroring" },
        { "ESP32 板子", "ESP32 Board" },
        { "设置", "Settings" },
        { "关于", "About" },
        { "Computer Use", "Computer Use" },
        { "关闭窗口后在托盘运行", "Runs in the tray when closed" },
        { "测试模式", "Test mode" },
        { "当前操作者：空闲", "Current operator: idle" },
        { "暂停执行", "Pause" },
        { "已暂停 · 点击恢复", "Paused · Resume" },
        { "已暂停", "Paused" },
        { "空闲", "Idle" },
        { "运行正常", "Running normally" },
        { "运行中", "Running" },
        { "执行中", "Working" },
        { "正在执行指令", "Running a command" },
        { "队列堵住", "Queue stuck" },
                { "复制 MCP 配置", "Copy MCP config" },
        { "接入智能体", "Connect Agent" },
            { "在智能体页管理 ›", "Manage on Agents page ›" },
                        { "先选智能体的类型，选完显示配对码，连接卡会自动复制到剪贴板，粘贴给它即可。",
              "Pick the agent type first; then the pairing code shows and the card is copied to the clipboard automatically." },
            { "连接卡已复制到剪贴板，粘贴给智能体即可；它连接时会用下面这个配对码完成配对。",
              "The connection card is copied to the clipboard; paste it to the agent. It pairs with the code below when connecting." },
            { "返回选类型", "Back to types" },
{ "给本地 AI（含 MCP 配置）", "For a local AI (incl. MCP config)" },
            { "给远程 AI", "For a remote AI" },
            { "复制给智能体（带上面这个配对码）", "Copy for the agent (with the code above)" },
            { "把配对码告诉要接入的智能体，或在下方复制一份给它，它连接时用这个码完成配对。",
              "Tell the agent this pairing code, or copy one of the options below; it pairs with this code when connecting." },
            { "智能体就在这台电脑上：本地连接卡 + MCP 配置一起复制",
              "The agent is on this computer: local card + MCP config together" },
        { "粘贴给云端 / 远程智能体", "Paste to a cloud / remote agent" },
        { "粘贴给这台电脑上的本地智能体", "Paste to a local agent on this PC" },
        { "显示配对码给智能体输入", "Show a pairing code for the agent" },
        { "本地连接", "Local connection" },
        { "远程连接", "Remote connection" },
        { "私有直连", "Private direct" },
        { "文件兼容", "File compatibility" },
        { "命名管道", "Named pipe" },
        { "指令文件", "Command file" },
        { "最近活动", "Recent activity" },
            { "当前执行指令序列", "Current command queue" },
        { "查看全部", "View all" },
        { "完整日志在左侧「日志」页", "Full log is on the Log page" },
        { "在左侧「智能体」页管理", "Manage on the Agents page" },
        { "指令队列", "Command queue" },
        { "等待执行的指令", "commands waiting to run" },
        { "还没有执行过指令", "No commands run yet" },
        { "上次指令 —", "Last command —" },
        { "清理队列", "Clear queue" },
            { "清空队列", "Clear queue" },
            { "清空日志", "Clear log" },
        { "打开目录", "Open folder" },
        { "打开 Tailscale", "Open Tailscale" },
        { "配置", "Configure" },
        { "测试连接", "Test connection" },
        { "一键安装", "Install" },
        { "去登录", "Sign in" },
        { "这台电脑上的智能体直连，默认开启，无需配置。",
          "Agents on this PC connect directly. On by default, nothing to configure." },
        { "云端或另一台设备上的智能体经 broker 连进来。",
          "Cloud agents or agents on another device connect via a broker." },
        { "老脚本兼容通道，默认关。能写指令文件目录的程序就能冒充智能体，风险较高，不用请关掉。",
          "Legacy script channel, off by default. Higher risk: programs that can write the folder can impersonate an agent." },
        { "指令带签名校验，伪造会被拒绝。",
          "Commands are signature-checked; forgeries are rejected." },
        { "展开或收起 MQTT 配置（预设、broker 字段、测试连接、保存）",
          "Expand or collapse MQTT settings (preset, broker fields, test, save)" },
        { "安装 Tailscale", "Install Tailscale" },
        { "远程连接（MQTT）", "Remote connection (MQTT)" },
        { "远程连接 MQTT", "Remote connection \u00b7 MQTT" },
        { "其他连接", "Other connections" },
        { "私有直连 Tailscale", "Private direct \u00b7 Tailscale" },
        { "本地直连", "Local direct" },
        { "预设三选一：公共免费开箱即用，EMQX 用自己的部署，自定义填任意 broker。",
          "Pick a preset: public is ready to use, EMQX uses your deployment, custom takes any broker." },
        { "已配对智能体", "Paired agents" },
        { "还没有智能体接入。点右上角「接入智能体」，把配对码或连接卡给你的智能体。",
          "No agents yet. Use Connect Agent at the top right to give it the pairing code or card." },
        { "只读（只能看）", "Read-only (view only)" },
        { "可操作（点击打字）", "Control (click & type)" },
        { "全部权限", "Full access" },
        { "本地", "Local" },
        { "文件", "File" },
        { "在线", "Online" },
        { "离线", "Offline" },
        { "权限", "Permission" },
        { "允许通道", "Allowed channels" },
        { "刷新连接", "Refresh connection" },
        { "吊销", "Revoke" },
        { "全部智能体", "All agents" },
        { "全部通道", "All channels" },
        { "本地两种接法：原生协议或 MCP 配置，在「接入智能体」选「给本地 AI」一次复制好。\r\n首次连接弹窗确认，之后凭令牌直连，无需配对码。管道只允许当前登录用户访问。", "Two local options: native protocol or MCP config, copied once via Connect Agent > For local AI.\r\nFirst connection asks on this PC; later ones use the token. Pipe accepts only the current Windows user." },
        { "用法：对方设备登录同一 Tailscale 账号，选「给远程 AI」把连接卡发给它。\r\n不经公网 broker；首次弹窗确认，之后凭令牌直连。端口 15299 只对 Tailscale 网络开放。", "Sign the other device into the same Tailscale account, then send it the card from Connect Agent > For remote AI.\r\nNo public broker; first connection asks on this PC, later ones use the token. Port 15299 is only reachable inside Tailscale." },
        { "接入方式：原生协议 / MCP 配置（选「给本地 AI」一次复制好）\r\n首次连接：本机弹窗点允许，不需要配对码\r\n之后连接：凭令牌直连，吊销后立即失效\r\n访问范围：命名管道只允许当前登录 Windows 用户\r\n关闭开关：本地智能体立即连不进来，已配对记录保留", "How: native protocol / MCP config (copied once via For local AI)\r\nFirst connection: click Allow on this PC, no pairing code\r\nLater: token direct, revocation takes effect at once\r\nScope: named pipe accepts only the current Windows user\r\nSwitch off: local agents cannot connect; pairing records are kept" },
        { "接入方式：选「给远程 AI」，把连接卡发给对方智能体\r\n\r\n首次连接：配对码 + 本机弹窗确认\r\n\r\n之后连接：凭令牌直连，不再输码\r\n\r\n监听端口：15299，只对 Tailscale 网络开放\r\n\r\n流量路径：设备间直连，不经公网 broker\r\n\r\n关闭开关：立即断开私有直连，MQTT / 本地连接不受影响\r\n\r\n没装 Tailscale：点右上按钮打开官网下载，装好登录同一账号即可", "How: choose For remote AI and send the card to the agent\r\n\r\nFirst connection: pairing code + confirm on this PC\r\n\r\nLater: token direct, no code again\r\n\r\nPort: 15299, reachable only inside Tailscale\r\n\r\nPath: device-to-device, no public broker\r\n\r\nSwitch off: private direct drops at once; MQTT / local unaffected\r\n\r\nNo Tailscale yet: use the top-right button to download it, then sign into the same account" },
        { "指令文件带令牌签名校验，伪造或过期指令会被拒绝。\r\n只在其他连接方式都用不了时开启，用完关掉。", "Command files carry token signatures; forged or expired commands are rejected.\r\nEnable only when other connection methods cannot work, then turn it off." },
        { "字号", "Font" },
        { "只看失败", "Only failures" },
        { "原始日志", "Raw log" },
        { "实时刷新", "Live" },
        { "关键词", "Keyword" },
        { "复制日志", "Copy log" },
        { "打开日志文件", "Open log file" },
        { "开机自启", "Start on login" },
        { "登录 Windows 后自动在后台运行（不弹出主窗口）。",
          "Runs in the background after you sign in to Windows (no window shown)." },
        { "自动更新", "Auto update" },
        { "启动时与每 6 小时检查 GitHub 新版本，发现新版自动下载并重启。",
          "Checks GitHub on startup and every 6 hours; downloads and restarts when a new version is found." },
        { "检查更新", "Check for updates" },
        { "安装与数据", "Install & data" },
        { "安装目录", "Install folder" },
        { "数据目录", "Data folder" },
        { "用途标签", "Purpose label" },
        { "给这台电脑起个名字，顶部栏会显示「标签 · 主机名」，多台电脑时一眼分清。",
          "Name this PC; the top bar shows “label · hostname” so multiple PCs are easy to tell apart." },
        { "保存标签", "Save label" },
        { "语言", "Language" },
        { "界面语言，切换立即生效，不用重启。",
          "Interface language. Applies immediately, no restart needed." },
        { "公共免费", "Public (free)" },
        { "自定义", "Custom" },
        { "文件位置", "Config location" },
        { "Broker 连接", "Broker connection" },
        { "公共MQTT连接信息。", "Public MQTT connection details." },
        { "Broker 地址", "Broker address" },
        { "端口", "Port" },
        { "TLS 加密", "TLS" },
        { "用户名", "Username" },
        { "密码", "Password" },
        { "主题前缀", "Topic prefix" },
        { "密钥", "Key" },
        { "保存并重连", "Save & reconnect" },
        { "随机生成主题和密钥", "Regenerate topic & key" },
        { "有未保存的修改", "Unsaved changes" },
        { "平台配置", "Platform" },
        { "部署连接", "Deployment" },
        { "填写 EMQX Cloud Platform API 凭据。",
          "Enter your EMQX Cloud Platform API credentials." },
        { "API 基础地址", "API base URL" },
        { "云平台（新建部署时用）", "Cloud platform (new deployments)" },
        { "区域（新建部署时用）", "Region (new deployments)" },
        { "一键创建并启用", "Create & enable" },
        { "尚未执行", "Not run yet" },
        { "部署连接信息", "Deployment connection" },
        { "填写部署的 Broker 连接信息。", "Enter the deployment broker connection details." },
        { "Windows 常驻助手", "Windows resident helper" },
        { "帮 Muse 操作这台电脑的管理员常驻小助手。\r\n多通道同时在线（本地 / MQTT / Tailscale / 文件），每个智能体单独配对、单独授权。",
          "An admin resident helper that lets Muse operate this PC.\r\nMultiple channels at once (local / MQTT / Tailscale / file); each agent pairs and is authorized separately." },
        { "模拟点击", "Clicks" },
        { "键盘输入", "Typing" },
        { "屏幕截图", "Screenshots" },
        { "执行命令", "Commands" },
        { "ESP32 连接", "ESP32 link" },
        { "手机投屏", "Mirroring" },
        { "当前版本", "Version" },
        { "GitHub 仓库", "GitHub repo" },
        { "GitHub 更新", "GitHub releases" },
        { "ESP32 仓库", "ESP32 repo" },
        { "功能介绍", "Features" },
        { "点击、打字、截图、执行命令、ESP32 连接、手机投屏",
          "Clicks, typing, screenshots, commands, ESP32 link, phone mirroring" },
        { "关闭窗口不会退出，小助手会继续在系统托盘运行。退出在托盘右键菜单。",
          "Closing the window does not quit; the helper keeps running in the system tray. Quit from the tray menu." },
        { "状态面板", "Status" },
        { "最近结果", "Latest result" },
        { "暂无", "None yet" },
        { "控制面板", "Controls" },
        { "附近的板子（自动扫描），选中一块再操作", "Nearby boards (auto-scan), select one to operate" },
        { "连接选中板子", "Connect selected board" },
        { "断开", "Disconnect" },
        { "测试 ping", "Test ping" },
        { "清除配对记录", "Clear pairing record" },
        { "扫描板子", "Scan boards" },
        { "取消连接", "Cancel connect" },
        { "取消重连", "Cancel reconnect" },
        { "已连接", "Connected" },
        { "启动/重启", "Start / Restart" },
        { "停止投屏", "Stop mirroring" },
        { "卸载投屏", "Uninstall" },
        { "一键安装UxPlay", "Install UxPlay" },
        { "复位窗口", "Reset window" },
        { "投屏检测", "Diagnostics" },
        { "投屏设置", "Mirroring settings" },
        { "画质预设", "Quality" },
        { "最低（流畅省流）", "Lowest (smooth, less data)" },
        { "拉满（最高画质）", "Max (best quality)" },
        { "高质低负载（保时长）", "High quality / low load" },
        { "重启投屏生效", "Applies after restarting mirroring" },
        { "解码方式", "Decode" },
        { "自动（推荐）", "Auto (recommended)" },
        { "硬件解码", "Hardware" },
        { "软件解码", "Software" },
        { "延迟模式", "Latency" },
        { "低延迟流畅（推荐）", "Low latency (recommended)" },
        { "音画同步（时间戳）", "A/V sync (timestamps)" },
        { "帧率", "FPS" },
        { "5 fps（保时长）", "5 fps (longer sessions)" },
        { "30 fps（流畅推荐）", "30 fps (recommended)" },
        { "画面模式", "Picture" },
        { "竖屏 720p（推荐）", "Portrait 720p (recommended)" },
        { "竖屏填满 1080p", "Portrait full 1080p" },
        { "横屏 1080p", "Landscape 1080p" },
        { "投屏音频", "Audio" },
        { "关闭（推荐）", "Off (recommended)" },
        { "开启", "On" },
        { "立即生效", "Applies immediately" },
        { "窗口置顶", "On top" },
        { "自适应屏幕", "Adaptive" },
        { "开启（推荐）", "On (recommended)" },
        { "窗口尺寸", "Window" },
        { "小 420×800", "Small 420×800" },
        { "中 480×854（默认）", "Medium 480×854 (default)" },
        { "大 540×960", "Large 540×960" },
        { "特大 560×996", "X-Large 560×996" },
        { "超大 600×1067", "XX-Large 600×1067" },
        { "H.265 编码", "H.265 encoding" },
        { "关闭（H.264）", "Off (H.264)" },
        { "开启（HEVC，默认）", "On (HEVC, default)" },
        { "提示", "Tips" },
        { "指令通道也能发：airplay start / stop / status，结果写 muse-helper-out.txt。",
          "Also available via command channel: airplay start / stop / status; results go to muse-helper-out.txt." },
        { "取消", "Cancel" },
        { "关闭", "Close" },
        { "确定", "OK" },
        { "复制报告", "Copy report" },
        { "刷新配对码", "Refresh code" },
        { "等待智能体连接…", "Waiting for the agent to connect…" },
        { "把配对码告诉要接入的智能体（或让它读连接卡），它连接时输入这个码完成配对。",
          "Give this pairing code to the agent (or let it read the connection card); it enters the code to pair." },
        { "选好类型复制，粘贴给智能体，它自己会连过来配对。",
          "Pick a type, copy, and paste it to the agent; it will connect and pair itself." },
        { "给本地智能体", "For a local agent" },
        { "智能体就在这台电脑上（命名管道，最快最稳）",
          "The agent runs on this PC (named pipe, fastest and most reliable)" },
        { "给远程智能体", "For a remote agent" },
        { "云端智能体或另一台设备（MQTT / Tailscale）",
          "A cloud agent or another device (MQTT / Tailscale)" },
        { "全通道", "All channels" },
        { "本地和远程都包含，一张卡全搞定", "Local and remote in one card" },
        { "同一 Tailscale 网络里的智能体直连这台电脑，不经公网 broker。",
          "Agents on the same Tailscale network connect directly, without a public broker." },
        { "老脚本兼容通道，默认关；指令文件带签名校验。",
          "Legacy script channel, off by default; command files are signature-checked." },
        { "暂无活动日志", "No activity log yet" },
        { "未启用", "Disabled" },
        { "未安装", "Not installed" },
        { "异常", "Error" },
        { "失败", "Failed" },
        { "清理等待执行的指令（不影响正在执行的）", "Clear waiting commands (the running one is not affected)" },
        { "智能体名称，改完按回车或点别处保存", "Agent name; press Enter or click elsewhere to save" },
        { "轮换这个智能体的连接凭据：在线直接下发，离线生成新连接卡复制给你",
          "Rotate this agent\u2019s credentials: pushed directly if online, otherwise a new connection card is copied for you" },
        { "看小助手原始日志文件（排障用），筛选不生效",
          "View the raw log file (for troubleshooting); filters do not apply" },
        { "配置与日志都保存在此目录；EMQX Platform API Key/Secret 只写入本机配置，不写日志。",
          "Config and logs live in this folder; the EMQX Platform API Key/Secret is stored only in local config, never in logs." },
        { "点击打开文件夹", "Click to open the folder" },
        { "测试模式不设置开机自启", "Test mode does not set start-on-login" },
        { "测试模式不自动更新", "Test mode does not auto-update" },
        { "远程连接（MQTT）开关：关=断开且不自动重连",
          "Remote connection (MQTT) switch: off disconnects and stops auto-reconnect" },
        { "复制给远程智能体的连接卡。连接卡不含长期密钥，智能体连上后用配对码完成配对。",
          "Copy a connection card for a remote agent. The card holds no long-term key; the agent pairs with a pairing code after connecting." },
        { "点击打开配置文件所在文件夹", "Click to open the config file folder" },
        { "配置文件：%LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json。\r\n更换主题或密钥后旧配置立即失效，智能体需重新读取配置。",
          "Config file: %LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json.\r\nChanging the topic or key invalidates the old config immediately; agents must read the new config." },
        { "公共MQTT连接信息。主题前缀和密钥用于加密签名，智能体读取配置文件后才能发指令；更换后旧配置立即失效。",
          "Public MQTT connection details. The topic prefix and key encrypt and sign messages; agents read the config file before sending commands. Changing them invalidates the old config." },
        { "在 EMQX Cloud 控制台 → Settings → Platform API Key 创建（需 Deployment 管理权限）。\r\n国际站与国内站域名不同，填错区域 Key 会验证失败；Key/Secret 只存本机配置，不写日志。\r\n点击「一键创建并启用」会自动复用已有 Serverless 部署，没有则新建（新建前会弹确认；建议先在控制台把消费限额设为 0）。",
          "Create it in the EMQX Cloud console under Settings → Platform API Key (Deployment management permission required).\r\nGlobal and China sites use different domains; a key for the wrong region fails validation. Key/Secret are stored only in local config, never in logs.\r\n“Create & enable” reuses an existing Serverless deployment or creates one (with confirmation; set the spending limit to 0 in the console first)." },
        { "填 EMQX Cloud 的 Platform API 凭据，一键复用或创建 Serverless 部署。Key/Secret 只存本机配置，不写日志。",
          "Enter EMQX Cloud Platform API credentials to reuse or create a Serverless deployment in one click. Key/Secret are stored only in local config, never in logs." },
        { "国际站默认 aws / us-east-1。国内站（cloud.emqx.com）的平台与区域取值请照控制台已有部署的 platform / region 填写，填错创建会报错；已有部署时这两个值不参与连接。",
          "Global site defaults: aws / us-east-1. For the China site (cloud.emqx.com), copy platform / region from an existing deployment in the console; wrong values fail creation. With an existing deployment these values do not affect the connection." },
        { "EMQX Serverless 不支持通过 Platform API 创建 MQTT 账号：请到控制台 → 访问控制 → 认证，添加该部署的 MQTT 用户名/密码后填到上面，再点「保存并重连」。\r\nBroker 地址请填域名不要填 IP：TLS 证书按域名校验（SNI），填 IP 会握手失败。status 回执里 mqtt=connected 即成功；长期无连接部署可能被系统暂停，连接失败时可在远程连接 MQTT 页看到状态，也可一键切回公共MQTT。",
          "EMQX Serverless cannot create MQTT accounts via the Platform API: in the console, go to Access Control → Authentication, add an MQTT username/password for this deployment, enter them above, then click “Save & reconnect”.\r\nUse a domain name for the broker, not an IP: TLS certificates are checked against the domain (SNI), so an IP fails the handshake. mqtt=connected in the status reply means success; idle deployments may be paused by the system. On failure, check the status on the Remote connection \u00b7 MQTT tab or switch back to public MQTT." },
        { "部署的 Broker 连接信息。Broker 地址填域名不要填 IP，TLS 证书按域名校验。用户名/密码在 EMQX 控制台「访问控制 → 认证」里添加。",
          "Deployment broker connection details. Use a domain name, not an IP; TLS certificates are checked against the domain. Add the username/password in the EMQX console under Access Control → Authentication." },
        { "点击打开仓库", "Click to open the repository" },
        { "点击打开更新页面", "Click to open the releases page" },
        { "点击打开 ESP32 板子硬件仓库", "Click to open the ESP32 board hardware repository" },
    };
}

internal static class UiTheme
{
    public static readonly Color Bg = Color.FromArgb(244, 246, 250);
    public static readonly Color Sidebar = Color.FromArgb(27, 30, 38);
    public static readonly Color SidebarTop = Color.FromArgb(28, 31, 40);
    public static readonly Color SidebarBottom = Color.FromArgb(34, 39, 52);
    public static readonly Color SidebarHi = Color.FromArgb(37, 42, 54);
    public static readonly Color SidebarSel = Color.FromArgb(43, 51, 68);
    public static readonly Color SidebarText = Color.FromArgb(154, 163, 180);
    public static readonly Color SidebarMuted = Color.FromArgb(110, 119, 139);
    public static readonly Color Accent = Color.FromArgb(59, 183, 207);
    public static readonly Color AccentHi = Color.FromArgb(88, 204, 224);
    public static readonly Color AccentLo = Color.FromArgb(44, 154, 176);
    public static readonly Color AccentSoft = Color.FromArgb(232, 247, 251);
    public static readonly Color Card = Color.White;
    public static readonly Color Border = Color.FromArgb(228, 232, 240);
    public static readonly Color BorderHi = Color.FromArgb(200, 210, 224);
    public static readonly Color Text = Color.FromArgb(27, 31, 42);
    public static readonly Color SubText = Color.FromArgb(98, 107, 125);
    public static readonly Color Muted = Color.FromArgb(146, 154, 170);
    public static readonly Color Success = Color.FromArgb(34, 180, 110);
    public static readonly Color SuccessSoft = Color.FromArgb(232, 248, 239);
    public static readonly Color Warning = Color.FromArgb(206, 132, 18);
    public static readonly Color WarningSoft = Color.FromArgb(255, 245, 225);
    public static readonly Color Danger = Color.FromArgb(225, 70, 70);
    public static readonly Color DangerSoft = Color.FromArgb(253, 236, 236);
    public static readonly Color Info = Color.FromArgb(56, 130, 220);
    public static readonly Color InfoSoft = Color.FromArgb(232, 242, 253);
    public static readonly Color LogBg = Color.FromArgb(20, 23, 31);
    public static readonly Color LogText = Color.FromArgb(200, 208, 222);

    // ===== 统一字阶（系统默认界面字体 + 整数字号，不随窗口缩放字号）=====
    // 字体族取系统默认界面字体（SystemFonts.MessageBoxFont = 微软雅黑 UI）；
    // 页面标题 18 / 展示标题 16 / 卡片标题 12 / 小节标题 11 /
    // 字段标签 10 / 按钮·状态 pill 10 加粗 / 正文·说明 10 / 次要说明 9 /
    // 输入框·下拉 10 / 导航 10 / 列表行 10 / 托盘菜单 10。
    // 粗体只留标题、按钮、强调；字号固定，窗口切换只缩放布局不改字号。
    public static readonly FontFamily UiFamily = SystemFonts.MessageBoxFont.FontFamily;
    public static readonly Font H1 = new Font(UiFamily, 18f, FontStyle.Bold);        // 页面标题
    public static readonly Font DisplayFont = new Font(UiFamily, 16f, FontStyle.Bold); // 关于页名称
    public static readonly Font H2 = new Font(UiFamily, 12f, FontStyle.Bold);        // 卡片标题/状态大字
    public static readonly Font H3 = new Font(UiFamily, 11f, FontStyle.Bold);        // 小节标题/指标值
    public static readonly Font LabelFont = new Font(UiFamily, 10f);                 // 字段标签
    public static readonly Font ButtonFont = new Font(UiFamily, 10f, FontStyle.Bold); // 按钮
    public static readonly Font TagFont = new Font(UiFamily, 10f, FontStyle.Bold);   // 状态 pill
    public static readonly Font Body = new Font(UiFamily, 10f);                      // 正文/说明
    public static readonly Font BodyBold = new Font(UiFamily, 10f, FontStyle.Bold);  // 正文强调
    public static readonly Font Small = new Font(UiFamily, 9f);                      // 次要说明
    public static readonly Font SmallBold = new Font(UiFamily, 9f, FontStyle.Bold);  // 次要加粗/指标名
    public static readonly Font InputFont = new Font(UiFamily, 10f);                 // 输入框/下拉
    public static readonly Font ListFont = Body;                                                 // 列表行
    public static readonly Font DescFont = Body;                                                 // 字段说明
    public static readonly Font MenuFont = Body;                                                 // 托盘菜单
    public static readonly Font Brand = new Font(UiFamily, 12f, FontStyle.Bold);     // 侧栏品牌
    public static readonly Font BrandSub = new Font(UiFamily, 9f);                   // 侧栏副标题
    public static readonly Font Nav = new Font(UiFamily, 10f);                       // 左侧导航
    public static readonly Font NavBold = new Font(UiFamily, 10f, FontStyle.Bold);   // 导航选中
    public static readonly Font Icon = new Font("Segoe MDL2 Assets", 12f);
    public static readonly Font IconSmall = new Font("Segoe MDL2 Assets", 10f);
    public static readonly Font IconLarge = new Font("Segoe MDL2 Assets", 15f);
    public static readonly Font Mono = new Font("Consolas", 10f);                    // 日志初始（两档覆盖）
    public static readonly Font MonoSmall = new Font("Consolas", 9f);                // 首页最近活动（与日志页同格式列对齐）
    public static bool IsSharedFont(Font font)
    {
        return object.ReferenceEquals(font, H1) || object.ReferenceEquals(font, DisplayFont) ||
            object.ReferenceEquals(font, H2) || object.ReferenceEquals(font, H3) ||
            object.ReferenceEquals(font, LabelFont) || object.ReferenceEquals(font, ButtonFont) ||
            object.ReferenceEquals(font, TagFont) || object.ReferenceEquals(font, Body) ||
            object.ReferenceEquals(font, BodyBold) || object.ReferenceEquals(font, Small) ||
            object.ReferenceEquals(font, SmallBold) || object.ReferenceEquals(font, InputFont) ||
            object.ReferenceEquals(font, ListFont) || object.ReferenceEquals(font, DescFont) ||
            object.ReferenceEquals(font, MenuFont) || object.ReferenceEquals(font, Brand) ||
            object.ReferenceEquals(font, BrandSub) || object.ReferenceEquals(font, Nav) ||
            object.ReferenceEquals(font, NavBold) || object.ReferenceEquals(font, Icon) ||
            object.ReferenceEquals(font, IconSmall) || object.ReferenceEquals(font, IconLarge) ||
            object.ReferenceEquals(font, Mono) || object.ReferenceEquals(font, MonoSmall);
    }
}

internal static class UiDraw
{
    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        if (radius <= 0.01f || r.Width <= 0 || r.Height <= 0)
        {
            p.AddRectangle(r);
            return p;
        }
        float d = radius * 2f;
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using (GraphicsPath p = RoundRect(r, radius))
        using (SolidBrush b = new SolidBrush(c))
            g.FillPath(b, p);
    }

    public static void DrawRound(Graphics g, Color c, RectangleF r, float radius, float width)
    {
        using (GraphicsPath p = RoundRect(r, radius))
        using (Pen pen = new Pen(c, width))
            g.DrawPath(pen, p);
    }
}

// 深色渐变侧栏底板
internal class SidebarPanel : Panel
{
    public SidebarPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using (LinearGradientBrush b = new LinearGradientBrush(
            new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height)),
            UiTheme.SidebarTop, UiTheme.SidebarBottom, 90f))
            e.Graphics.FillRectangle(b, ClientRectangle);
    }
}

// 圆角白卡片
internal class CardPanel : Panel
{
    public int Radius = 14;
    public Color FillColor = Color.White;
    public Color BorderColor = Color.FromArgb(228, 232, 240);
    public bool ShowShadow = true;

    public CardPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        if (r.Width > 0 && r.Height > 0)
        {
            if (ShowShadow && r.Width > 8 && r.Height > 8)
                UiDraw.FillRound(e.Graphics, Color.FromArgb(18, 18, 28, 45),
                    new RectangleF(1.5f, 2.5f, r.Width - 1.5f, r.Height - 2.5f), Radius);
            UiDraw.FillRound(e.Graphics, FillColor, r, Radius);
            if (BorderColor != Color.Transparent)
                UiDraw.DrawRound(e.Graphics, BorderColor, r, Radius, 1f);
        }
    }
}

// 侧栏导航项（扁平八项同级）：圆角高亮 + 左侧强调条 + 图标
internal class NavItem : Control
{
    private bool hover;
    private bool selected;
    public string Glyph = "";
    private string caption = "";
    public string Caption
    {
        get { return Lang.Tr(caption); }
        set { caption = value ?? ""; Invalidate(); }
    }

    public bool Selected
    {
        get { return selected; }
        set { if (selected != value) { selected = value; Invalidate(); } }
    }

    public NavItem()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Font = UiTheme.Nav;
        Size = new Size(188, 46);
        Lang.Track(this, delegate(Control c) { c.Invalidate(); return null; });
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); base.OnMouseDown(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (selected || hover)
        {
            UiDraw.FillRound(g, selected ? UiTheme.SidebarSel : UiTheme.SidebarHi,
                new RectangleF(0, 0, Width, Height), 10f);
        }
        if (selected)
        {
            UiDraw.FillRound(g, UiTheme.Accent,
                new RectangleF(0f, (Height - 18f) / 2f, 3.5f, 18f), 1.75f);
        }
        Color fg = selected ? Color.White
            : (hover ? Color.FromArgb(222, 228, 238) : UiTheme.SidebarText);
        Color gg = selected ? UiTheme.Accent : fg;
        TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        if (!string.IsNullOrEmpty(Glyph))
            TextRenderer.DrawText(g, Glyph, UiTheme.Icon,
                new Rectangle(16, 0, 28, Height), gg, flags);
        // 用控件自身 Font（applyLayout 控制字号），选中只切加粗不改字号；
        // 文字区留右内边距并省略号截断，英文长导航名不溢出侧栏
        using (Font nf = new Font(Font.FontFamily, Font.Size,
                   selected ? FontStyle.Bold : FontStyle.Regular))
            TextRenderer.DrawText(g, Caption, nf,
                new Rectangle(52, 0, Math.Max(10, Width - 52 - 12), Height), fg, flags);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; }
        base.OnKeyDown(e);
    }
}

internal enum ButtonKind { Primary, Secondary, Soft, Danger, Ghost }

// 扁平圆角按钮：支持图标 + 悬停/按下/焦点状态
internal class ModernButton : Control
{
    private bool hover;
    private bool pressed;
    public string Glyph = "";
    public int GlyphGap = 8; // 图标与文字间距（px，设计坐标；顶部栏等紧贴场景设 2）
    public ButtonKind Kind = ButtonKind.Secondary;
    // 布局缩放倍率（applyLayout 更新）：图标字号跟着缩放，否则图标不缩小、
    // 把文字挤到按钮右缘外（关于页「访问」被裁）。
    public double LayoutScale = 1.0;
    private string i18nKey;      // 静态文案的中文原文（字典自动翻译）
    private bool applyingI18n;

    public ModernButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Font = UiTheme.ButtonFont;
        Size = new Size(140, 42);
        Lang.Track(this, delegate(Control c)
        {
            ModernButton b = (ModernButton)c;
            return b.i18nKey == null ? null : Lang.Tr(b.i18nKey);
        });
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (!applyingI18n)
        {
            if (Lang.HasTranslation(Text))
            {
                i18nKey = Text;
                string tr = Lang.Tr(Text);
                if (tr != Text)
                {
                    applyingI18n = true;
                    Text = tr;
                    applyingI18n = false;
                }
            }
            else if (i18nKey != null && Text != Lang.Tr(i18nKey) && Text != i18nKey)
                i18nKey = null; // 动态文案接管，静态翻译不再覆盖
        }
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { pressed = true; Focus(); Invalidate(); }
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color back, border, fore, glyphColor;
        switch (Kind)
        {
            case ButtonKind.Primary:
                back = pressed ? UiTheme.AccentLo : (hover ? UiTheme.AccentHi : UiTheme.Accent);
                border = Color.Transparent; fore = Color.White; glyphColor = Color.White; break;
            case ButtonKind.Soft:
                back = pressed ? Color.FromArgb(210, 240, 247) : (hover ? Color.FromArgb(220, 244, 249) : UiTheme.AccentSoft);
                border = Color.Transparent; fore = Color.FromArgb(18, 118, 138); glyphColor = Color.FromArgb(18, 118, 138); break;
            case ButtonKind.Danger:
                back = pressed ? Color.FromArgb(250, 226, 226) : (hover ? Color.FromArgb(254, 242, 242) : Color.White);
                border = Color.FromArgb(240, 196, 196); fore = UiTheme.Danger; glyphColor = UiTheme.Danger; break;
            case ButtonKind.Ghost:
                back = pressed ? Color.FromArgb(230, 235, 243) : (hover ? Color.FromArgb(238, 242, 248) : Color.Transparent);
                border = Color.Transparent; fore = UiTheme.SubText; glyphColor = UiTheme.SubText; break;
            default:
                back = pressed ? Color.FromArgb(237, 243, 250) : (hover ? Color.FromArgb(247, 250, 253) : Color.White);
                border = hover ? UiTheme.BorderHi : UiTheme.Border; fore = Color.FromArgb(40, 48, 64); glyphColor = UiTheme.SubText; break;
        }
        if (!Enabled)
        {
            // 禁用态必须看得出来：之前绘制不看 Enabled，按钮禁用了外观不变，
            // 用户以为没点上/没状态。统一灰底灰字。
            back = Color.FromArgb(241, 244, 248);
            border = UiTheme.Border;
            fore = Color.FromArgb(148, 158, 172);
            glyphColor = fore;
        }
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        if (back != Color.Transparent) UiDraw.FillRound(g, back, r, 10f);
        if (border != Color.Transparent) UiDraw.DrawRound(g, border, r, 10f, 1f);
        if (Focused && ShowFocusCues)
            UiDraw.DrawRound(g, Color.FromArgb(120, 100, 116, 140), new RectangleF(2.5f, 2.5f, Width - 5f, Height - 5f), 8f, 1f);

        // NoPrefix：文案里的 &（Save & reconnect）原样显示，不作快捷键下划线吞字
        TextFormatFlags mf = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
        // 用控件自身 Font（applyLayout 已按双界面缩放），与按钮盒子同比例
        Size ts = string.IsNullOrEmpty(Text) ? Size.Empty : TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), mf);
        Font iconFont = UiTheme.Icon;
        if (Math.Abs(LayoutScale - 1.0) > 0.01)
            iconFont = new Font(UiTheme.Icon.FontFamily, (float)Math.Max(8.0, Math.Round(UiTheme.Icon.Size * LayoutScale)));
        Size gs = string.IsNullOrEmpty(Glyph) ? Size.Empty : TextRenderer.MeasureText(Glyph, iconFont, new Size(int.MaxValue, int.MaxValue), mf);
        int gap = (gs.Width > 0 && ts.Width > 0) ? (int)Math.Round(GlyphGap * LayoutScale) : 0;
        int total = gs.Width + gap + ts.Width;
        int x = (Width - total) / 2; // 左右内边距对称；写死最小左边距会把窄按钮文字顶出右缘裁切
        int cy = Height / 2;
        if (gs.Width > 0) TextRenderer.DrawText(g, Glyph, iconFont, new Point(x, cy - gs.Height / 2), glyphColor, mf);
        if (ts.Width > 0) TextRenderer.DrawText(g, Text, Font, new Point(x + gs.Width + gap, cy - ts.Height / 2), fore, mf);
        if (!ReferenceEquals(iconFont, UiTheme.Icon)) iconFont.Dispose();
    }
}

// 胶囊标签：状态 / 版本 / 特性
internal class TagLabel : Control
{
    public bool ShowDot = true;
    // 双界面缩放倍率：Set 按缩放后宽度定尺寸，避免每秒刷新把标签
    // 重置回设计宽度、与 applyLayout 的缩放位置不一致造成跳动。
    public double LayoutScale = 1.0;
    public Color DotColor = Color.Empty;
    private Color backColor = UiTheme.SuccessSoft;
    private Color foreColor = Color.FromArgb(22, 130, 84);
    public string Caption = "";
    private string rawCaption = "";
    private const TextFormatFlags MF = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

    public TagLabel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = UiTheme.TagFont;
        Height = 34;
        TabStop = false;
        Lang.Track(this, delegate(Control c)
        {
            ((TagLabel)c).RefreshCaption();
            return null;
        });
    }

    // 语言切换后按新文案重算胶囊宽度（位置由调用方/刷新重摆）。
    public void RefreshCaption()
    {
        Caption = Lang.Tr(rawCaption);
        Size sz = TextRenderer.MeasureText(Caption, UiTheme.TagFont,
            new Size(int.MaxValue, int.MaxValue), MF);
        int w = (int)Math.Round((16 + (ShowDot ? 13 : 0) + sz.Width + 16) * LayoutScale);
        if (w != Width) Width = w;
        Invalidate();
    }

    public void Set(string text, Color back, Color fore)
    {
        string raw = text ?? "";
        string cap = Lang.Tr(raw);
        Size sz = TextRenderer.MeasureText(cap, UiTheme.TagFont, new Size(int.MaxValue, int.MaxValue), MF);
        int w = (int)Math.Round((16 + (ShowDot ? 13 : 0) + sz.Width + 16) * LayoutScale);
        // 无变化不重设尺寸/不重绘：每秒刷新调用时保持静止
        if (raw == rawCaption && cap == Caption && back == backColor && fore == foreColor && w == Width) return;
        rawCaption = raw;
        Caption = cap;
        backColor = back; foreColor = fore;
        if (w != Width) Width = w;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        UiDraw.FillRound(g, backColor, new RectangleF(0, 0, Width, Height), Height / 2f);
        // 圆点/文字偏移与字号随双界面缩放（Font 由 applyLayout 缩放），
        // 与 Set 算出的缩放宽度配套，胶囊内边距两态一致。
        float s = (float)LayoutScale;
        int x = (int)Math.Round(16 * s);
        if (ShowDot)
        {
            using (SolidBrush b = new SolidBrush(DotColor.IsEmpty ? foreColor : DotColor))
                g.FillEllipse(b, 15f * s, Height / 2f - 3.5f * s, 7f * s, 7f * s);
            x = (int)Math.Round(29 * s);
        }
        Font f = Font ?? UiTheme.TagFont;
        TextRenderer.DrawText(g, Caption, f, new Point(x, (Height - TextRenderer.MeasureText(Caption, f, new Size(int.MaxValue, int.MaxValue), MF).Height) / 2), foreColor, MF);
    }
}

// 圆角输入框：外层负责边框与聚焦高亮，内部是原生 TextBox
internal class InputBox : Control
{
    private readonly TextBox box;
    private bool passwordMode;
    private bool revealed;
    private bool eyeHover;
    private bool hover;
    public TextBox Inner { get { return box; } }

    public new string Text
    {
        get { return box.Text; }
        set { box.Text = value ?? ""; }
    }

    // 密码模式：默认掩码，框右端内侧带小眼睛，点击切换明文/掩码；
    // 只切换显示，不改内容、不触发保存/重连。
    public bool UseSystemPasswordChar
    {
        get { return passwordMode; }
        set
        {
            passwordMode = value;
            revealed = false;
            box.UseSystemPasswordChar = value;
            LayoutBox();
            Invalidate();
        }
    }

    // 小眼睛点击区：输入框右端内侧，右留 5px 边距、垂直居中，
    // 不伸出框外、不贴卡片边。字形在 OnPaint 里自绘放大。
    private Rectangle EyeRect
    {
        get { return new Rectangle(Width - 43, (Height - 32) / 2, 38, 32); }
    }

    public InputBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.White;
        Height = 40;
        TabStop = false;
        Cursor = Cursors.IBeam;
        box = new TextBox();
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Color.White;
        box.ForeColor = UiTheme.Text;
        box.Font = UiTheme.InputFont;
        box.TabStop = true;
        box.Enter += delegate { Invalidate(); };
        box.Leave += delegate { Invalidate(); };
        Controls.Add(box);
        LayoutBox();
    }

    private void LayoutBox()
    {
        if (box == null) return;
        // 密码模式给小眼睛留 48px，框内文字不与眼睛重叠
        box.Width = Math.Max(10, Width - 24 - (passwordMode ? 48 : 0));
        box.Left = 12;
        box.Top = Math.Max(0, (Height - box.PreferredHeight) / 2);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutBox(); }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        box.BackColor = Enabled ? Color.White : Color.FromArgb(241, 244, 248);
        box.ForeColor = Enabled ? UiTheme.Text : UiTheme.Muted;
        Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool over = passwordMode && EyeRect.Contains(e.Location);
        if (over != eyeHover) { eyeHover = over; Invalidate(EyeRect); }
        Cursor = over ? Cursors.Hand : Cursors.IBeam;
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hover = false; Invalidate();
        if (eyeHover) { eyeHover = false; Invalidate(EyeRect); }
        Cursor = Cursors.IBeam;
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (passwordMode && EyeRect.Contains(e.Location))
        {
            revealed = !revealed;
            box.UseSystemPasswordChar = !revealed;
            Invalidate(EyeRect);
            box.Focus();
            box.SelectionStart = box.Text.Length;
        }
        else box.Focus();
        base.OnMouseDown(e);
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); box.Focus(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        UiDraw.FillRound(g, Enabled ? Color.White : Color.FromArgb(241, 244, 248), r, 9f);
        if (!Enabled)
            UiDraw.DrawRound(g, UiTheme.Border, r, 9f, 1f);
        else if (box.Focused)
        {
            UiDraw.DrawRound(g, UiTheme.Accent, r, 9f, 1.6f);
            UiDraw.DrawRound(g, Color.FromArgb(60, 59, 183, 207), new RectangleF(2f, 2f, Width - 4f, Height - 4f), 7.5f, 1f);
        }
        else UiDraw.DrawRound(g, hover ? UiTheme.BorderHi : Color.FromArgb(214, 220, 231), r, 9f, 1f);

        if (passwordMode)
        {
            Rectangle er = EyeRect;
            // 悬停/明文状态：浅色圆底；明文字形带斜线（ED1A）且变强调色
            if (eyeHover || revealed)
                UiDraw.FillRound(g, revealed ? UiTheme.AccentSoft : Color.FromArgb(238, 241, 246),
                    new RectangleF(er.X, er.Y, er.Width, er.Height), 8f);
            string glyph = revealed ? "\uED1A" : "\uE7B3";
            Color fore = revealed ? UiTheme.Accent : (eyeHover ? UiTheme.Text : UiTheme.SubText);
            TextFormatFlags mf = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            Size gs = TextRenderer.MeasureText(glyph, UiTheme.IconLarge, new Size(int.MaxValue, int.MaxValue), mf);
            TextRenderer.DrawText(g, glyph, UiTheme.IconLarge,
                new Point(er.X + (er.Width - gs.Width) / 2, er.Y + (er.Height - gs.Height) / 2), fore, mf);
        }
    }
}

// 开关（替代系统 CheckBox）
internal class ToggleSwitch : Control
{
    private bool isChecked;
    private bool hover;
    public event EventHandler CheckedChanged;

    public bool Checked
    {
        get { return isChecked; }
        set { if (isChecked != value) { isChecked = value; Invalidate(); } }
    }

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Size = new Size(46, 26);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnClick(EventArgs e)
    {
        isChecked = !isChecked;
        Invalidate();
        base.OnClick(e);
        EventHandler h = CheckedChanged;
        if (h != null) h(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { OnClick(EventArgs.Empty); e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color track = !Enabled ? Color.FromArgb(222, 227, 236)
            : isChecked ? (hover ? UiTheme.AccentHi : UiTheme.Accent)
            : (hover ? Color.FromArgb(188, 197, 212) : Color.FromArgb(201, 209, 222));
        UiDraw.FillRound(g, track, new RectangleF(0, 0, Width, Height), Height / 2f);
        float d = Height - 6f;
        float x = isChecked ? Width - d - 3f : 3f;
        using (SolidBrush sh = new SolidBrush(Color.FromArgb(36, 0, 0, 0)))
            g.FillEllipse(sh, x, 4f, d, d);
        using (SolidBrush b = new SolidBrush(Enabled ? Color.White : Color.FromArgb(241, 244, 248)))
            g.FillEllipse(b, x, 3f, d, d);
        if (Focused && ShowFocusCues && Enabled)
            UiDraw.DrawRound(g, Color.FromArgb(140, 59, 183, 207),
                new RectangleF(1f, 1f, Width - 2f, Height - 2f), Height / 2f - 1f, 1.4f);
    }
}


// 圆角下拉框：继承原生 ComboBox 保住弹出列表/键盘/焦点行为，
// 关闭态与下拉项全部自绘（圆角白底、强调色边框/选中底、chevron 图标），
// 与 InputBox / ModernButton 同一套边框与状态色。高度/项高按字体算，
// 125%/150% DPI 下字体变大盒子跟着长，英文长项省略号截断不溢出。
internal class ModernComboBox : ComboBox
{
    private bool hover;
    public ModernComboBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        IntegralHeight = false;
        BackColor = Color.White;
        ForeColor = UiTheme.Text;
        Font = UiTheme.InputFont;
        Cursor = Cursors.Hand;
        UpdateItemHeight();
    }
    private void UpdateItemHeight()
    {
        int h = Font.Height + 14;
        if (ItemHeight != h) ItemHeight = h;
        DropDownHeight = Math.Max(h * 2, Math.Min(h * 8, h * Math.Max(1, Items.Count) + 4));
        // 弹出列表按最长项加宽：英文长项在列表里整行可见，不被框宽截断
        int longest = Width;
        foreach (object item in Items)
        {
            if (item == null) continue;
            int w = TextRenderer.MeasureText(item.ToString(), Font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + 32;
            if (w > longest) longest = w;
        }
        if (DropDownWidth != longest) DropDownWidth = longest;
    }
    protected override void OnFontChanged(EventArgs e)
    { base.OnFontChanged(e); UpdateItemHeight(); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnDropDown(EventArgs e) { UpdateItemHeight(); Invalidate(); base.OnDropDown(e); }
    protected override void OnDropDownClosed(EventArgs e) { Invalidate(); base.OnDropDownClosed(e); }
    protected override void OnSelectedIndexChanged(EventArgs e) { Invalidate(); base.OnSelectedIndexChanged(e); }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        Graphics g = e.Graphics;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        bool focusedItem = (e.State & DrawItemState.Focus) != 0;
        using (SolidBrush b = new SolidBrush(selected ? UiTheme.AccentSoft : Color.White))
            g.FillRectangle(b, e.Bounds);
        if (selected)
            using (SolidBrush b = new SolidBrush(UiTheme.Accent))
                g.FillRectangle(b, e.Bounds.X, e.Bounds.Y + 4, 3, e.Bounds.Height - 8);
        string text = Items[e.Index] == null ? "" : Items[e.Index].ToString();
        Color fore = !Enabled ? UiTheme.Muted
            : (selected ? Color.FromArgb(18, 118, 138) : UiTheme.Text);
        TextRenderer.DrawText(g, text, Font,
            new Rectangle(e.Bounds.X + 12, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 20), e.Bounds.Height),
            fore, TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                  TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        if (focusedItem && ShowFocusCues)
            using (Pen pen = new Pen(Color.FromArgb(120, 59, 183, 207)))
                g.DrawRectangle(pen, e.Bounds.X + 1, e.Bounds.Y + 1, e.Bounds.Width - 3, e.Bounds.Height - 3);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        UiDraw.FillRound(g, Enabled ? Color.White : Color.FromArgb(241, 244, 248), r, 9f);
        if (!Enabled)
            UiDraw.DrawRound(g, UiTheme.Border, r, 9f, 1f);
        else if (Focused || DroppedDown)
        {
            UiDraw.DrawRound(g, UiTheme.Accent, r, 9f, 1.6f);
            UiDraw.DrawRound(g, Color.FromArgb(60, 59, 183, 207),
                new RectangleF(2f, 2f, Width - 4f, Height - 4f), 7.5f, 1f);
        }
        else UiDraw.DrawRound(g, hover ? UiTheme.BorderHi : Color.FromArgb(214, 220, 231), r, 9f, 1f);
        // 右侧 chevron 区：浅色分隔 + 图标，展开时翻转
        int chevW = Math.Max(30, Height - 6);
        if (Enabled && (hover || Focused || DroppedDown))
            UiDraw.FillRound(g, UiTheme.AccentSoft,
                new RectangleF(Width - chevW - 3, 3, chevW, Height - 6), 7f);
        string glyph = DroppedDown ? "\uE70E" : "\uE70D";
        Color glyphFore = !Enabled ? UiTheme.Muted
            : ((hover || Focused || DroppedDown) ? UiTheme.AccentLo : UiTheme.SubText);
        TextRenderer.DrawText(g, glyph, UiTheme.IconSmall,
            new Rectangle(Width - chevW - 3, 0, chevW, Height), glyphFore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        string text = SelectedIndex >= 0 && SelectedIndex < Items.Count && Items[SelectedIndex] != null
            ? Items[SelectedIndex].ToString() : "";
        TextRenderer.DrawText(g, text, Font,
            new Rectangle(12, 0, Math.Max(10, Width - chevW - 24), Height),
            Enabled ? UiTheme.Text : UiTheme.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}

// 圆角复选框：自绘方框 + 对勾 + 文字，AutoSize 按实际文字量宽
// （旧原生 CheckBox 定宽把 Tailscale 截成 Tailscal 的根源就是定宽）。
internal class ModernCheckBox : Control
{
    private bool isChecked;
    private bool hover;
    public event EventHandler CheckedChanged;
    public bool Checked
    {
        get { return isChecked; }
        set { if (isChecked != value) { isChecked = value; Invalidate(); } }
    }
    public ModernCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Font = UiTheme.Small;
        ForeColor = UiTheme.Text;
        Height = 28;
    }
    // 按当前字体/文字算自然宽度：方框 + 间距 + 文字 + 右余量，DPI/英文都不截断
    public int NaturalWidth
    {
        get
        {
            int box = BoxSize;
            int textW = TextRenderer.MeasureText(Text ?? "", Font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            return box + 8 + textW + 6;
        }
    }
    private int BoxSize { get { return Math.Max(16, Math.Min(22, Height - 8)); } }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnClick(EventArgs e)
    {
        if (!Enabled) return;
        isChecked = !isChecked;
        Invalidate();
        base.OnClick(e);
        EventHandler h = CheckedChanged;
        if (h != null) h(this, EventArgs.Empty);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { OnClick(EventArgs.Empty); e.Handled = true; }
        base.OnKeyDown(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int box = BoxSize;
        int boxY = (Height - box) / 2;
        RectangleF r = new RectangleF(0.5f, boxY + 0.5f, box - 1f, box - 1f);
        if (!Enabled)
        {
            UiDraw.FillRound(g, Color.FromArgb(241, 244, 248), r, 5f);
            UiDraw.DrawRound(g, UiTheme.Border, r, 5f, 1f);
        }
        else if (isChecked)
        {
            UiDraw.FillRound(g, hover ? UiTheme.AccentHi : UiTheme.Accent, r, 5f);
            // 对勾：按方框比例画折线，任意 DPI 不变形
            using (Pen pen = new Pen(Color.White, Math.Max(1.8f, box / 9f)))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(box * 0.24f, boxY + box * 0.52f),
                    new PointF(box * 0.43f, boxY + box * 0.70f),
                    new PointF(box * 0.76f, boxY + box * 0.30f)
                });
            }
        }
        else
        {
            UiDraw.FillRound(g, hover ? UiTheme.AccentSoft : Color.White, r, 5f);
            UiDraw.DrawRound(g, hover ? UiTheme.Accent : Color.FromArgb(190, 198, 214), r, 5f, 1.2f);
        }
        if (Focused && ShowFocusCues && Enabled)
            UiDraw.DrawRound(g, Color.FromArgb(140, 59, 183, 207),
                new RectangleF(0, 1, Width - 1f, Height - 2f), 7f, 1f);
        TextRenderer.DrawText(g, Text ?? "", Font,
            new Rectangle(box + 8, 0, Math.Max(10, Width - box - 10), Height),
            Enabled ? ForeColor : UiTheme.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}

// 可滚动容器：原生 Panel 的 AutoScroll 只在自己拿到焦点时响应滚轮，
// 子卡片铺满时滚轮/PageDown 经常够不着（智能体列表实测）。这里把
// 容器做成可聚焦，滚轮挂到全部子控件上转发，鼠标进入即聚焦
// （正在编辑子控件时不抢），PageUp/PageDown/Home/End 直接滚动。
internal class ScrollPanel : Panel
{
    public ScrollPanel()
    {
        AutoScroll = true;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
    }

    public void ScrollBy(int dy)
    {
        if (dy == 0 || !VerticalScroll.Visible) return;
        int cur = -AutoScrollPosition.Y;
        int max = Math.Max(0, VerticalScroll.Maximum -
            VerticalScroll.LargeChange + 1);
        int next = Math.Max(0, Math.Min(max, cur + dy));
        if (next != cur)
            AutoScrollPosition = new Point(-AutoScrollPosition.X, next);
    }

    private void HandleWheel(MouseEventArgs e)
    {
        // 一格滚轮约三行；高精度滚轮的小 Delta 按比例走
        ScrollBy(-(e.Delta * 108 / 120));
        HandledMouseEventArgs h = e as HandledMouseEventArgs;
        if (h != null) h.Handled = true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        // 不调 base：ScrollableControl 的默认滚轮会再滚一次，叠成双倍
        HandleWheel(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        if (!ContainsFocus) Focus();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
    }

    // 子控件（卡片/按钮/输入框）上的滚轮与进入事件都转发到容器：
    // 滚轮在哪里转都滚列表，不会误改下拉框选项；进入列表即聚焦，
    // PageDown 随即生效。正在编辑（焦点已在列表内）时不抢焦点。
    public void HookWheel(Control c)
    {
        if (c == null) return;
        c.MouseWheel += delegate(object sender, MouseEventArgs e)
        { HandleWheel(e); };
        c.MouseEnter += delegate
        { if (!ContainsFocus) Focus(); };
        if (c is CardPanel || c is Label || c is TagLabel ||
            c is UiTextLabel)
            c.MouseDown += delegate { Focus(); };
        foreach (Control child in c.Controls) HookWheel(child);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key == Keys.PageDown || key == Keys.PageUp ||
            key == Keys.Home || key == Keys.End)
        {
            // 正在改名/选权限时按键留给输入控件，不抢
            Form f = FindForm();
            Control foc = f != null ? f.ActiveControl : null;
            if (!(foc is TextBox) && !(foc is ComboBox))
            {
                int page = Math.Max(80, ClientSize.Height - 48);
                if (key == Keys.PageDown) ScrollBy(page);
                else if (key == Keys.PageUp) ScrollBy(-page);
                else if (key == Keys.Home) ScrollBy(-1000000);
                else ScrollBy(1000000);
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}

// 圆角列表：继承原生 ListBox 保住滚动/键盘/选择行为，行自绘
// （选中浅青底 + 左侧强调条），边框与卡片同色。项高按字体算。
internal class ModernListBox : ListBox
{
    public ModernListBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        BorderStyle = BorderStyle.FixedSingle;
        IntegralHeight = false;
        BackColor = Color.White;
        ForeColor = UiTheme.Text;
        Font = UiTheme.ListFont;
        UpdateItemHeight();
    }
    private void UpdateItemHeight()
    {
        int h = Font.Height + 14;
        if (ItemHeight != h) ItemHeight = h;
    }
    protected override void OnFontChanged(EventArgs e)
    { base.OnFontChanged(e); UpdateItemHeight(); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        Graphics g = e.Graphics;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (SolidBrush b = new SolidBrush(
            !Enabled ? Color.FromArgb(248, 249, 251)
            : selected ? UiTheme.AccentSoft
            : (e.Index % 2 == 1 ? Color.FromArgb(249, 250, 252) : Color.White)))
            g.FillRectangle(b, e.Bounds);
        if (selected && Enabled)
            using (SolidBrush b = new SolidBrush(UiTheme.Accent))
                g.FillRectangle(b, e.Bounds.X, e.Bounds.Y + 5, 3, e.Bounds.Height - 10);
        string text = Items[e.Index] == null ? "" : Items[e.Index].ToString();
        TextRenderer.DrawText(g, text, Font,
            new Rectangle(e.Bounds.X + 14, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 24), e.Bounds.Height),
            !Enabled ? UiTheme.Muted : (selected ? Color.FromArgb(18, 118, 138) : UiTheme.Text),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        if ((e.State & DrawItemState.Focus) != 0 && ShowFocusCues && Enabled)
            using (Pen pen = new Pen(Color.FromArgb(120, 59, 183, 207)))
                g.DrawRectangle(pen, e.Bounds.X + 1, e.Bounds.Y + 1, e.Bounds.Width - 3, e.Bounds.Height - 3);
    }
}

// 深色日志控制台：按行着色，自动滚动到底部
internal class LogConsole : Panel
{
    private readonly RichTextBox rtb;
    private string last = null;
    private Font ownedFont;

    public LogConsole()
    {
        BackColor = UiTheme.LogBg;
        Padding = new Padding(14, 8, 6, 8);
        rtb = new RichTextBox();
        rtb.Dock = DockStyle.Fill;
        rtb.BorderStyle = BorderStyle.None;
        rtb.ReadOnly = true;
        rtb.BackColor = UiTheme.LogBg;
        rtb.ForeColor = UiTheme.LogText;
        rtb.Font = UiTheme.Mono;
        rtb.DetectUrls = false;
        rtb.WordWrap = true;
        rtb.ScrollBars = RichTextBoxScrollBars.Vertical;
        rtb.ShortcutsEnabled = true;
        rtb.TabStop = false;
        Controls.Add(rtb);
        Lang.Track(this, delegate(Control c)
        {
            LogConsole lc = (LogConsole)c;
            string keep = lc.last;
            lc.last = null;
            lc.SetLog(keep ?? "");
            return null;
        });
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Width > 0 && Height > 0)
        {
            Region old = Region;
            Region = new Region(UiDraw.RoundRect(new RectangleF(0, 0, Width, Height), 12f));
            if (old != null) old.Dispose();
        }
    }

    // 日志按等级着色（克制：左侧色条 + 状态词着色，正文保持可读的
    // 灰蓝，不整行大红大绿）：成功绿 / 失败红 / 警告橙 /
    // 管理事件（配对/吊销/开关/权限）紫 / 信息灰蓝。
    internal static Color LevelColorForLine(string line)
    {
        if (line == null) return UiTheme.LogText;
        string l = line;
        if (l.IndexOf("[ADMIN]", StringComparison.Ordinal) >= 0)
            return Color.FromArgb(192, 132, 252);          // 管理事件 紫
        if (l.IndexOf("[WARN]", StringComparison.Ordinal) >= 0)
            return Color.FromArgb(251, 191, 36);          // 警告 橙
        bool management =
            l.IndexOf(" pair", StringComparison.Ordinal) >= 0 ||
            l.IndexOf(" revoke", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("permission:", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("channels:", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("channel-on", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("channel-off", StringComparison.Ordinal) >= 0 ||
            l.IndexOf(" refresh", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("配对", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("吊销", StringComparison.Ordinal) >= 0;
        if (l.IndexOf("[ERROR]", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("失败", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("FAILED", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("FAIL", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("rejected", StringComparison.OrdinalIgnoreCase) >= 0 ||
            l.IndexOf("拒绝", StringComparison.Ordinal) >= 0)
            return Color.FromArgb(248, 113, 113);          // 失败 红
        if (management)
            return Color.FromArgb(192, 132, 252);          // 管理事件 紫
        if (l.IndexOf("disconnected", StringComparison.OrdinalIgnoreCase) >= 0 ||
            l.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0 ||
            l.IndexOf("stuck", StringComparison.OrdinalIgnoreCase) >= 0 ||
            l.IndexOf("warn", StringComparison.OrdinalIgnoreCase) >= 0 ||
            l.IndexOf("堵住", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("过期", StringComparison.Ordinal) >= 0)
            return Color.FromArgb(251, 191, 36);          // 警告 橙
        if (l.IndexOf("成功", StringComparison.Ordinal) >= 0 ||
            l.IndexOf(" OK", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("connected", StringComparison.OrdinalIgnoreCase) >= 0)
            return Color.FromArgb(74, 222, 128);          // 成功 绿
        if (l.IndexOf("BATCH", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("START", StringComparison.Ordinal) >= 0 ||
            l.IndexOf("hello", StringComparison.OrdinalIgnoreCase) >= 0)
            return Color.FromArgb(96, 165, 250);          // 信息 灰蓝
        return Color.FromArgb(125, 170, 235);              // 普通 灰蓝
    }

    // 日志字号随窗口宽度变：窗口越小字越大、行数越少，保证看得清。
    // 由界面按档位调用（<900:12pt / 900-1200:11pt / >1200:10pt）。
    public void SetFontSize(float size)
    {
        if (Math.Abs(rtb.Font.Size - size) < 0.01f) return;
        Font next = new Font(rtb.Font.FontFamily, size, rtb.Font.Style);
        Font old = ownedFont;
        rtb.Font = next;
        ownedFont = next;
        if (old != null) old.Dispose();
        string keep = last;
        last = null;
        SetLog(keep ?? "");
    }

    public void SetLog(string text)
    {
        if (text == last) return;
        int firstLine = 0;
        bool followTail = true;
        if (rtb.TextLength > 0)
        {
            try
            {
                firstLine = rtb.GetLineFromCharIndex(rtb.GetCharIndexFromPosition(new Point(2, 2)));
                int bottomLine = rtb.GetLineFromCharIndex(rtb.GetCharIndexFromPosition(new Point(2, Math.Max(2, rtb.ClientSize.Height - 4))));
                followTail = bottomLine >= Math.Max(0, rtb.Lines.Length - 2);
            }
            catch { followTail = true; }
        }
        last = text;
        rtb.SuspendLayout();
        rtb.Clear();
        if (string.IsNullOrEmpty(text))
        {
            rtb.SelectionColor = Color.FromArgb(120, 130, 150);
            rtb.AppendText(Lang.T("暂无活动日志", "No activity log yet"));
        }
        else
        {
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            Font bold = null;
            try { bold = new Font(rtb.Font, FontStyle.Bold); } catch { }
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0 && i == lines.Length - 1) continue;
                // 整行按等级鲜明着色：成功绿/失败红/警告橙/信息蓝/
                // 管理紫；时间灰蓝、等级标签加粗、智能体圆点同色。
                Color level = LevelColorForLine(line);
                bool structured = line.Length > 28 &&
                    char.IsDigit(line[0]) && line[4] == '-' && line[13] == ':';
                if (structured)
                {
                    rtb.SelectionFont = rtb.Font;
                    rtb.SelectionColor = Color.FromArgb(130, 145, 170);
                    rtb.AppendText(line.Substring(0, 20));
                    if (bold != null) rtb.SelectionFont = bold;
                    rtb.SelectionColor = level;
                    rtb.AppendText(line.Substring(20, 8));
                    rtb.SelectionFont = rtb.Font;
                    rtb.SelectionColor = level;
                    rtb.AppendText(line.Substring(28));
                }
                else
                {
                    rtb.SelectionFont = rtb.Font;
                    rtb.SelectionColor = level;
                    rtb.AppendText(line);
                }
                if (i < lines.Length - 1) rtb.AppendText("\n");
            }
            if (bold != null) bold.Dispose();
            ApplyCompactLineSpacing();
        }
        if (followTail)
        {
            rtb.SelectionStart = rtb.TextLength;
            rtb.SelectionLength = 0;
            rtb.ScrollToCaret();
        }
        else if (rtb.Lines.Length > 0)
        {
            int line = Math.Min(firstLine, rtb.Lines.Length - 1);
            rtb.SelectionStart = rtb.GetFirstCharIndexFromLine(Math.Max(0, line));
            rtb.SelectionLength = 0;
            rtb.ScrollToCaret();
        }
        rtb.ResumeLayout();
    }

    // 行距收紧：RichTextBox 默认行距偏开，用段落格式设为字号的
    // 约 1.05 倍（twips），打印紧凑。
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ParaFormat2
    {
        public int cbSize;
        public uint dwMask;
        public short wNumbering;
        public short wReserved;
        public int dxStartIndent;
        public int dxRightIndent;
        public int dxOffset;
        public short wAlignment;
        public short cTabCount;
        [System.Runtime.InteropServices.MarshalAs(
            System.Runtime.InteropServices.UnmanagedType.ByValArray, SizeConst = 32)]
        public int[] rgxTabs;
        public int dySpaceBefore;
        public int dySpaceAfter;
        public int dyLineSpacing;
        public short sStyle;
        public byte bLineSpacingRule;
        public byte bOutlineLevel;
        public short wShadingWeight;
        public short wShadingStyle;
        public short wNumberingStart;
        public short wNumberingStyle;
        public short wNumberingTab;
        public short wBorderSpace;
        public short wBorderWidth;
        public short wBorders;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet =
        System.Runtime.InteropServices.CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg,
        IntPtr wParam, ref ParaFormat2 lParam);

    private void ApplyCompactLineSpacing()
    {
        try
        {
            int keepStart = rtb.SelectionStart;
            rtb.SelectAll();
            var pf = new ParaFormat2();
            pf.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(pf);
            pf.rgxTabs = new int[32];
            pf.dwMask = 0x00000100; // PFM_LINESPACING
            pf.bLineSpacingRule = 4; // exact
            pf.dyLineSpacing = (int)(rtb.Font.SizeInPoints * 20f * 1.08f);
            SendMessage(rtb.Handle, 0x0447, IntPtr.Zero, ref pf); // EM_SETPARAFORMAT
            rtb.SelectionStart = Math.Min(keepStart, rtb.TextLength);
            rtb.SelectionLength = 0;
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && ownedFont != null) { ownedFont.Dispose(); ownedFont = null; }
        base.Dispose(disposing);
    }
}

// 应用内 Toast：主窗口右上角滑入的圆角横幅，几秒自动消失，点击关闭。
internal enum ToastKind { Info, Success, Warning, Error }

internal class ToastBanner : Panel
{
    private readonly Label titleLabel;
    private readonly Label textLabel;
    private readonly Label closeLabel;
    private readonly Panel accentBar;
    private readonly System.Windows.Forms.Timer timer;
    private int targetTop;
    private int hideAtTick;
    public bool Showing;

    public ToastBanner()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Visible = false;
        Width = 380;
        accentBar = new Panel();
        accentBar.Location = new Point(0, 0);
        accentBar.Width = 5;
        Controls.Add(accentBar);
        titleLabel = new Label();
        titleLabel.UseMnemonic = false; // & 原样显示（Install & data），不作快捷键下划线
        titleLabel.Font = UiTheme.BodyBold;
        titleLabel.ForeColor = UiTheme.Text;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.AutoSize = false;
        titleLabel.Location = new Point(18, 10);
        Controls.Add(titleLabel);
        textLabel = new Label();
        textLabel.UseMnemonic = false;
        textLabel.Font = UiTheme.Small;
        textLabel.ForeColor = UiTheme.SubText;
        textLabel.BackColor = Color.Transparent;
        textLabel.AutoSize = false;
        textLabel.Location = new Point(18, 36);
        Controls.Add(textLabel);
        closeLabel = new Label();
        closeLabel.Text = "\uE711";
        closeLabel.Font = UiTheme.IconSmall;
        closeLabel.ForeColor = UiTheme.Muted;
        closeLabel.BackColor = Color.Transparent;
        closeLabel.AutoSize = true;
        closeLabel.Cursor = Cursors.Hand;
        closeLabel.Click += delegate { HideToast(); };
        Controls.Add(closeLabel);
        Click += delegate { HideToast(); };
        titleLabel.Click += delegate { HideToast(); };
        textLabel.Click += delegate { HideToast(); };
        timer = new System.Windows.Forms.Timer();
        timer.Interval = 16;
        timer.Tick += delegate
        {
            if (Top < targetTop) Top = Math.Min(targetTop, Top + 6);
            else if (Environment.TickCount >= hideAtTick) HideToast();
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        UiDraw.FillRound(g, Color.White, r, 12f);
        UiDraw.DrawRound(g, UiTheme.BorderHi, r, 12f, 1f);
    }

    public void ShowToast(string title, string text, ToastKind kind, int rightEdge, int top)
    {
        Color accent = kind == ToastKind.Success ? UiTheme.Success :
                       kind == ToastKind.Warning ? UiTheme.Warning :
                       kind == ToastKind.Error ? UiTheme.Danger : UiTheme.Info;
        accentBar.BackColor = accent;
        accentBar.Height = Height;
        titleLabel.Text = title ?? "";
        textLabel.Text = text ?? "";
        int textW = Width - 18 - 34;
        titleLabel.Size = new Size(textW, 20);
        Size sz = TextRenderer.MeasureText(textLabel.Text, UiTheme.Small, new Size(textW, 200),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        int textH = Math.Max(20, Math.Min(80, sz.Height + 2));
        textLabel.Size = new Size(textW, textH);
        Height = 36 + textH + 12;
        accentBar.Height = Height;
        closeLabel.Location = new Point(Width - 28, 10);
        Left = rightEdge - Width;
        targetTop = top;
        Top = top - Height - 8;
        Visible = true;
        BringToFront();
        Showing = true;
        hideAtTick = Environment.TickCount + 4200;
        timer.Start();
    }

    public void HideToast()
    {
        timer.Stop();
        Visible = false;
        Showing = false;
    }
}

// 应用内模态确认：半透明感遮罩（深色底）+ 居中圆角卡片，替代系统 MessageBox。
// 弹窗遮罩：WinForms 的 Transparent 面板不会与下层兄弟控件做 alpha
// 弹窗一律普通模态窗（与版本更新弹窗同款），背景保持原样，
// 不做遮罩/压暗/截图贴图。
internal class ConfirmOverlay : Form
{
    private readonly CardPanel card;
    private readonly Label titleLabel;
    private readonly Label bodyLabel;
    private readonly ModernButton okBtn;
    private readonly ModernButton cancelBtn;
    private Action<bool> callback;
    private readonly Form defaultOwner;

    public ConfirmOverlay(Form owner = null)
    {
        defaultOwner = owner;
        Shown += delegate { Activate(); BringToFront(); };
        Text = Lang.T("请确认", "Confirm");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = new Size(472, 264);
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = UiTheme.Bg;
        Font = UiTheme.Body;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        card = new CardPanel();
        card.Size = new Size(440, 232);
        Controls.Add(card);
        titleLabel = new Label();
        titleLabel.UseMnemonic = false;
        titleLabel.Font = UiTheme.H3;
        titleLabel.ForeColor = UiTheme.Text;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.AutoSize = true;
        titleLabel.Location = new Point(24, 20);
        card.Controls.Add(titleLabel);
        bodyLabel = new Label();
        bodyLabel.UseMnemonic = false;
        bodyLabel.Font = UiTheme.Body;
        bodyLabel.ForeColor = UiTheme.SubText;
        bodyLabel.BackColor = Color.Transparent;
        bodyLabel.AutoSize = false;
        bodyLabel.Location = new Point(24, 52);
        bodyLabel.Size = new Size(392, 108);
        card.Controls.Add(bodyLabel);
        okBtn = new ModernButton();
        okBtn.Kind = ButtonKind.Primary;
        okBtn.Text = "确定";
        okBtn.Size = new Size(104, 38);
        okBtn.Click += delegate { DialogResult = DialogResult.OK; };
        card.Controls.Add(okBtn);
        cancelBtn = new ModernButton();
        cancelBtn.Kind = ButtonKind.Secondary;
        cancelBtn.Text = "取消";
        cancelBtn.Size = new Size(88, 38);
        cancelBtn.Click += delegate { DialogResult = DialogResult.Cancel; };
        card.Controls.Add(cancelBtn);
    }


    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (Visible)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            if (key == Keys.Enter) { DialogResult = DialogResult.OK; return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutCard();
    }

    private void LayoutCard()
    {
        if (card == null || okBtn == null || cancelBtn == null) return;
        card.Left = 16;
        card.Top = 16;
        cancelBtn.Location = new Point(card.Width - 24 - 88, card.Height - 24 - 38);
        okBtn.Location = new Point(card.Width - 24 - 88 - 12 - 104, card.Height - 24 - 38);
    }

    // owner 必须显式传当前最前面的模态窗（如接入智能体弹窗），
    // 不传则用主窗口；靠 Form.ActiveForm 猜会猜到主窗口，
    // 弹窗就躲到接入弹窗/主窗口底下看不见。
    public void ShowConfirm(string title, string body, Action<bool> cb,
                            Form owner = null)
    {
        titleLabel.Text = title ?? "";
        bodyLabel.Text = body ?? "";
        callback = cb;
        // 正文长短不一：按实际文字量
        // 撑高卡片，短确认保持原来的紧凑高度，长文不被裁。
        int bodyH = TextRenderer.MeasureText(bodyLabel.Text, bodyLabel.Font,
            new Size(bodyLabel.Width, int.MaxValue),
            TextFormatFlags.WordBreak).Height;
        bodyLabel.Height = Math.Max(108, bodyH + 8);
        card.Height = 52 + bodyLabel.Height + 24 + 38 + 24;
        ClientSize = new Size(card.Width + 32, card.Height + 32);
        LayoutCard();
        Form o = owner ?? defaultOwner;
        if (o == this || (o != null && o.IsDisposed)) o = null;
        DialogResult r = o != null ? ShowDialog(o) : ShowDialog();
        Action<bool> done = callback;
        callback = null;
        if (done != null) done(r == DialogResult.OK);
    }
}


// Shared background operation and diagnostic feedback helpers.
internal static class UiInteraction
{
    public static void Run(Control owner, Action<string> setBusy, Func<string> work, Action<string> completed)
    {
        if (owner == null || owner.IsDisposed) return;
        if (setBusy != null) setBusy(null);
        Thread th = new Thread(new ThreadStart(delegate
        {
            string result;
            try { result = work != null ? work() : ""; }
            catch (Exception ex) { result = "失败：" + ex.Message; }
            try
            {
                if (owner.IsDisposed) return;
                owner.BeginInvoke(new Action(delegate
                {
                    if (completed != null) completed(result);
                }));
            }
            catch { }
        }));
        th.IsBackground = true;
        th.Start();
    }

    public static void SetEnabled(bool enabled, params Control[] controls)
    {
        if (controls == null) return;
        foreach (Control c in controls) if (c != null && !c.IsDisposed) c.Enabled = enabled;
    }

    public static void ShowReport(Form owner, string title, string report)
    {
        var dlg = new Form();
        dlg.Text = title ?? "详细信息";
        dlg.StartPosition = FormStartPosition.CenterParent;
        dlg.ClientSize = new Size(760, 500);
        dlg.MinimizeBox = false;
        dlg.MaximizeBox = true;
        dlg.FormBorderStyle = FormBorderStyle.Sizable;
        dlg.BackColor = UiTheme.Bg;
        dlg.Font = UiTheme.Body;

        // 报告区：无边框深色文本 + 外层同色内边距，与日志控制台同风格
        var boxHost = new Panel();
        boxHost.Dock = DockStyle.Fill;
        boxHost.BackColor = UiTheme.LogBg;
        boxHost.Padding = new Padding(14, 12, 8, 12);
        var box = new TextBox();
        box.Multiline = true;
        box.ReadOnly = true;
        box.BorderStyle = BorderStyle.None;
        box.ScrollBars = ScrollBars.Vertical;
        box.WordWrap = true;
        box.Font = UiTheme.Mono;
        box.BackColor = UiTheme.LogBg;
        box.ForeColor = UiTheme.LogText;
        box.Text = report ?? "";
        box.Dock = DockStyle.Fill;
        boxHost.Controls.Add(box);
        dlg.Controls.Add(boxHost);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 54, BackColor = UiTheme.Bg };
        var copy = new ModernButton { Text = "复制报告", Kind = ButtonKind.Secondary, Size = new Size(108, 36), Location = new Point(520, 9) };
        var close = new ModernButton { Text = "关闭", Kind = ButtonKind.Primary, Size = new Size(88, 36), Location = new Point(640, 9) };
        copy.Click += delegate { try { Clipboard.SetText(box.Text); } catch { } };
        close.Click += delegate { dlg.Close(); };
        bottom.Controls.Add(copy); bottom.Controls.Add(close); dlg.Controls.Add(bottom);
        dlg.Resize += delegate
        {
            close.Left = Math.Max(12, dlg.ClientSize.Width - 100);
            copy.Left = Math.Max(12, dlg.ClientSize.Width - 220);
        };
        dlg.Shown += delegate { box.Focus(); box.Select(0, 0); };
        if (owner != null && !owner.IsDisposed) dlg.ShowDialog(owner); else dlg.ShowDialog();
    }
}
