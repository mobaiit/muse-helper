using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

// Muse小助手 · 主界面（v2.0.0）
// 左侧深色扁平导航 + 顶部常驻栏 + 右侧浅色内容区：
// 首页 / 通道 / 智能体 / 日志 / 投屏 / ESP32 / 设置 / 关于，每页独占内容区，不做分组嵌套。
// 通道与智能体的数据全部走 Channels.cs 的 API（见 V2-INTERFACE.md），本文件只管界面。
// 界面文案中英双语走 UiKit.cs 的 Lang（设置页切换，config 键 language=auto/zh/en）。
partial class MuseHelper
{
    static string UiMqttText(string state)
    {
        switch (state)
        {
            case "connected": return Lang.T("已连接", "Connected");
            case "disabled": return Lang.T("已关闭", "Off");
            case "restarting": return Lang.T("重连中", "Reconnecting");
            case "bad-key": return Lang.T("密钥异常", "Key error");
            case "disconnected": return Lang.T("未连接", "Not connected");
            case "manual-off": return Lang.T("已断开", "Disconnected");
            default: return string.IsNullOrEmpty(state) ? Lang.T("未知", "Unknown") : state;
        }
    }

    static Color UiMqttColor(string state)
    {
        switch (state)
        {
            case "connected": return Color.FromArgb(22, 150, 92);
            case "disabled": return UiTheme.Muted;
            case "restarting": return UiTheme.Info;
            case "bad-key": return UiTheme.Danger;
            default: return UiTheme.Warning;
        }
    }

    static Color UiMqttBack(string state)
    {
        switch (state)
        {
            case "connected": return UiTheme.SuccessSoft;
            case "disabled": return Color.FromArgb(240, 242, 246);
            case "restarting": return UiTheme.InfoSoft;
            case "bad-key": return UiTheme.DangerSoft;
            default: return UiTheme.WarningSoft;
        }
    }

    // 顶部栏机器身份：用途标签（设置页可改，存 config 的 machinelabel）+ 主机名。
    static string MachineIdentityText()
    {
        string label = "";
        try { label = (ReadConfigValue("machinelabel") ?? "").Trim(); } catch { }
        string host = Environment.MachineName;
        return label.Length > 0 ? label + " · " + host : host;
    }

    // 通道键 -> 说人话的名称（技术名作副标题，见设计文档第十五节）
    static string ChannelDisplayName(string ch)
    {
        switch (ch)
        {
            case "local": return Lang.T("本地连接", "Local connection");
            case "mqtt": return Lang.T("远程连接", "Remote connection");
            case "tailscale": return Lang.T("私有直连", "Private direct");
            case "file": return Lang.T("文件兼容", "File compatibility");
            default: return ch ?? "";
        }
    }

    static string ChannelDisplaySub(string ch)
    {
        switch (ch)
        {
            case "local": return Lang.T("命名管道", "Named pipe");
            case "mqtt": return "MQTT";
            case "tailscale": return "Tailscale";
            case "file": return Lang.T("指令文件", "Command file");
            default: return "";
        }
    }

    // 智能体颜色标记：ColorHex 形如 #RRGGBB / RRGGBB，解析失败给主题色。
    static Color ParseBrainColor(string hex)
    {
        try
        {
            string h = (hex ?? "").Trim().TrimStart('#');
            if (h.Length == 6)
                return Color.FromArgb(
                    Convert.ToInt32(h.Substring(0, 2), 16),
                    Convert.ToInt32(h.Substring(2, 2), 16),
                    Convert.ToInt32(h.Substring(4, 2), 16));
        }
        catch { }
        return UiTheme.Accent;
    }

    static string ShortBrainId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        return id.Length > 8 ? id.Substring(0, 8) : id;
    }

    // Unix 秒 -> 本地时间文字；0/负数视为无记录。
    static string UnixLocalText(long unix)
    {
        if (unix <= 0) return "—";
        try
        {
            DateTime utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unix);
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { return "—"; }
    }

    static Label UiLabel(string text, Font font, Color fore, int x, int y, bool autoSize)
    {
        Label l = new Label();
        l.UseMnemonic = false; // & 原样显示（Install & data），不作快捷键下划线吞字
        l.Text = Lang.Tr(text);
        // 静态文案（字典里有）切换语言自动刷新；之后被动态文案接管的
        // 标签当前文字对不上原文，绑定自动跳过，由刷新逻辑负责。
        if (Lang.HasTranslation(text))
        {
            string zhText = text;
            string enText = Lang.EnglishOf(text);
            Lang.Track(l, delegate(Control c)
            {
                return (c.Text == zhText || c.Text == enText)
                    ? Lang.Tr(zhText) : null;
            });
        }
        l.Font = font;
        l.ForeColor = fore;
        l.BackColor = Color.Transparent;
        // 用默认 GDI 文本渲染（清晰工整）；GDI+ 兼容绘制会发虚。
        l.UseCompatibleTextRendering = false;
        l.AutoSize = autoSize;
        l.Location = new Point(x, y);
        return l;
    }

    static UiTextLabel UiEllipsisLabel(string text, Font font, Color fore, int x, int y, int width)
    {
        var l = new UiTextLabel();
        l.Text = Lang.Tr(text);
        if (Lang.HasTranslation(text))
        {
            string zhText = text;
            string enText = Lang.EnglishOf(text);
            Lang.Track(l, delegate(Control c)
            {
                return (c.Text == zhText || c.Text == enText)
                    ? Lang.Tr(zhText) : null;
            });
        }
        l.Font = font;
        l.ForeColor = fore;
        l.Ellipsis = true;
        l.Location = new Point(x, y);
        l.Size = new Size(width, 26); // Body 字高约 20，18 会把文字上下裁掉
        return l;
    }

    // 默认窗口（逻辑像素，100% DPI 基准）：1440x900，内容区铺满不缩水；
    // 最小 1280x720（设计宽，英文文案不截断），高不够时各页内部滚动。
    // 125%/150% DPI 时按比例放大物理尺寸并封顶到工作区，见 ShowMainWindow。
    const int DefaultWinW = 1440;
    const int DefaultWinH = 900;
    const int MinWinW = 1280;
    const int MinWinH = 720;

    static void SaveWindowBounds(Form form)
    {
        try
        {
            if (form.WindowState == FormWindowState.Maximized)
                WriteConfigValue("win_state", "full");
            else if (form.WindowState == FormWindowState.Normal)
            {
                WriteConfigValue("win_state", "small");
                WriteConfigValue("win_x", form.Location.X.ToString());
                WriteConfigValue("win_y", form.Location.Y.ToString());
                WriteConfigValue("win_w", form.ClientSize.Width.ToString());
                WriteConfigValue("win_h", form.ClientSize.Height.ToString());
            }
        }
        catch { }
    }

    static void ShowMainWindow()
    {
        if (MainFormRef != null && !MainFormRef.IsDisposed)
        {
            MainFormRef.Show();
            if (MainFormRef.WindowState == FormWindowState.Minimized)
                MainFormRef.WindowState = ReadConfigValue("win_state") == "full"
                    ? FormWindowState.Maximized : FormWindowState.Normal;
            MainFormRef.Activate();
            return;
        }

        // 界面语言：config 的 language=auto/zh/en，auto 跟随系统。
        Lang.SetMode(ReadConfigValue("language"));
        var form = new Form();
        MainFormRef = form;
        form.Text = IsTestMode ? Lang.T("Muse小助手（测试）", "Muse Helper (Test)")
                               : Lang.T("Muse小助手", "Muse Helper");
        // 普通可调整窗口：默认 1440x900 客户区（逻辑像素），可拖拽改大小 / 最大化 / 吸附；
        // 内容按可用宽度横向铺满、纵向按可用高度伸展（见 applyLayout），不再等比缩小居中。
        // DPI：进程已 SetProcessDPIAware，字号（pt）随系统缩放自动变大，
        // 所以默认/最小物理尺寸都要乘 DPI 倍率，否则 125%/150% 下文字挤爆定宽盒子；
        // 乘完封顶到工作区 96%，小屏/高 DPI 不超出屏幕。
        double dpiScale = 1.0;
        try
        {
            using (Graphics g = form.CreateGraphics())
                dpiScale = Math.Max(1.0, g.DpiX / 96.0);
        }
        catch { }
        Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
        int capW = Math.Max(800, (int)Math.Round(workArea.Width * 0.96));
        int capH = Math.Max(560, (int)Math.Round(workArea.Height * 0.96));
        int savedX = int.MinValue, savedY = int.MinValue;
        int.TryParse(ReadConfigValue("win_x"), out savedX);
        int.TryParse(ReadConfigValue("win_y"), out savedY);
        int savedW = 0, savedH = 0;
        bool hasSavedSize = int.TryParse(ReadConfigValue("win_w"), out savedW) &&
                            int.TryParse(ReadConfigValue("win_h"), out savedH) &&
                            savedW > 0 && savedH > 0;
        // 旧版小窗口（1120x784 一档）保存值直接抬到新默认，不让老配置把界面继续压小；
        // 主人自己拖过的尺寸（>= 最小尺寸且不是旧默认档）照常恢复。
        if (!hasSavedSize || (savedW <= 1120 && savedH <= 784))
        {
            savedW = (int)Math.Round(DefaultWinW * dpiScale);
            savedH = (int)Math.Round(DefaultWinH * dpiScale);
        }
        int minClientW = Math.Min(capW, (int)Math.Round(MinWinW * dpiScale));
        int minClientH = Math.Min(capH, (int)Math.Round(MinWinH * dpiScale));
        if (savedW < minClientW) savedW = minClientW;
        if (savedH < minClientH) savedH = minClientH;
        if (savedW > capW) savedW = capW;
        if (savedH > capH) savedH = capH;
        bool startFull = ReadConfigValue("win_state") == "full";
        form.ClientSize = new Size(savedW, savedH);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.Sizable;
        // MinimumSize 是外框尺寸：客户区最小值 + 边框/标题栏（约 16x39，随 DPI 放大）
        form.MinimumSize = new Size(
            minClientW + (int)Math.Round(16 * dpiScale),
            minClientH + (int)Math.Round(39 * dpiScale));
        form.MaximizeBox = true;
        form.MinimizeBox = true;
        form.BackColor = UiTheme.Bg;
        form.Font = UiTheme.Body;
        try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        form.FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            SaveWindowBounds(form);
            form.Hide();
        };

        Bitmap appBmp = null;
        try
        {
            using (Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                if (ic != null) appBmp = ic.ToBitmap();
        }
        catch { }

        // 语言切换时要重跑的注册动作（页眉几何、组合框条目、提示文字等）
        var i18nActions = new List<Action>();
        Action<Action> regI18n = delegate(Action a) { i18nActions.Add(a); };
        // 每秒刷新也要重跑的几何重排（页眉副标题位置、关于页标签行等，
        // 它们依赖当前语言文字宽度，applyLayout 按原始坐标缩放后要再对齐）
        var relayoutActions = new List<Action>();
        // layoutSx/layoutSy：设计坐标 -> 物理像素的横/纵倍率（applyLayout 更新，
        // 已含 DPI）；layoutDpi：系统 DPI 倍率（1 / 1.25 / 1.5），定宽文案盒子按它留余量。
        double layoutSx = 1.0, layoutSy = 1.0;
        double layoutDpi = dpiScale;

        int cw = 1280;   // 设计宽
        int ch = 896;    // 设计高
        int sideW = 248;
        int contentW = cw - sideW;        // 1032
        int innerW = contentW - 32;       // 1000：内容区左右各 16 小边距，卡片横向铺满

        var content = new Panel();
        content.Dock = DockStyle.Fill;
        content.BackColor = UiTheme.Bg;
        form.Controls.Add(content);

        var side = new SidebarPanel();
        side.Dock = DockStyle.Left;
        side.Width = sideW;
        form.Controls.Add(side);

        // ---------------- 侧栏 ----------------
        if (appBmp != null)
        {
            var logo = new PictureBox();
            logo.Location = new Point(22, 24);
            logo.Size = new Size(44, 44);
            logo.SizeMode = PictureBoxSizeMode.Zoom;
            logo.BackColor = Color.Transparent;
            logo.Image = appBmp;
            side.Controls.Add(logo);
        }
        side.Controls.Add(UiLabel("Muse 小助手", UiTheme.Brand, Color.White, 76, 24, true));
        // 标题下方：当前版本，点击触发「检查更新」
        var sideVerLink = UiLabel("", UiTheme.BrandSub, UiTheme.SidebarMuted, 77, 54, true);
        Lang.Bind(sideVerLink, delegate
        { return "v" + Version + " · " + Lang.T("检查更新", "Check for updates"); });
        sideVerLink.Cursor = Cursors.Hand;
        sideVerLink.Click += delegate { CheckForUpdate(true); };
        sideVerLink.MouseEnter += delegate { sideVerLink.ForeColor = Color.White; };
        sideVerLink.MouseLeave += delegate { sideVerLink.ForeColor = UiTheme.SidebarMuted; };
        side.Controls.Add(sideVerLink);
        // 英文副标题「v2.0.0 · Check for updates」比侧栏剩余宽长，
        // 按实测文字宽逐档缩字号到放得下为止（中文短，不受影响）；
        // 每秒 relayout 跑一遍，语言/缩放变化后自动跟上，不截断。
        relayoutActions.Add(delegate
        {
            double fs = Math.Min(layoutSx, layoutSy) / layoutDpi;
            if (fs < 1.0) fs = 1.0;
            if (fs > 1.12) fs = 1.12;
            float size = (float)Math.Round(9.0 * fs);
            int avail = side.Width - sideVerLink.Left -
                (int)Math.Round(12 * layoutDpi);
            while (size > 7.0f)
            {
                using (Font probe = new Font(UiTheme.UiFamily, size))
                {
                    int w = TextRenderer.MeasureText(sideVerLink.Text, probe,
                        new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                    if (w <= avail) break;
                }
                size -= 0.5f;
            }
            if (Math.Abs(sideVerLink.Font.Size - size) > 0.01f)
            {
                Font oldFont = sideVerLink.Font;
                sideVerLink.Font = new Font(UiTheme.UiFamily, size);
                if (!UiTheme.IsSharedFont(oldFont)) oldFont.Dispose();
            }
        });
        var sideDivider = new Panel();
        sideDivider.BackColor = Color.FromArgb(45, 51, 66);
        sideDivider.Location = new Point(24, 94);
        sideDivider.Size = new Size(200, 1);
        side.Controls.Add(sideDivider);

        // 扁平导航：首页 / 通道 / 智能体 / 日志 / 投屏 / ESP32 / 设置 / 关于，
        // 八项同级同高同缩进，不做分组嵌套（旧「连接」组标题已去掉）。
        Func<string, string, int, NavItem> makeNav =
            delegate(string caption, string glyph, int y)
        {
            var nav = new NavItem();
            nav.Caption = caption;
            nav.Glyph = glyph;
            nav.Width = 216;
            nav.Height = 48;
            nav.Location = new Point(16, y);
            side.Controls.Add(nav);
            return nav;
        };
        var navOverview = makeNav("首页", "\uE80F", 112);
        var navChannels = makeNav("连接", "\uE774", 168);
        var navAgents = makeNav("智能体", "\uE716", 224);
        var navLog = makeNav("日志", "\uE8A5", 280);
        var navAirPlay = makeNav("UxPlay投屏", "\uE7F4", 336);
        var navEsp32 = makeNav("ESP32 板子", "\uE702", 392);
        var navSettings = makeNav("设置", "\uE713", 448);
        var navAbout = makeNav("关于", "\uE946", 504);

        var sideVersionLabel = UiLabel("Computer Use", UiTheme.SmallBold, Color.FromArgb(166, 176, 196), 24, ch - 62, true);
        side.Controls.Add(sideVersionLabel);
        var sideHintLabel = UiLabel("关闭窗口后在托盘运行", UiTheme.Small, UiTheme.SidebarMuted, 24, ch - 38, true);
        side.Controls.Add(sideHintLabel);

        // ---------------- 页面容器 ----------------
        // 八页各独占内容区：首页/通道/智能体/日志/投屏/ESP32/设置/关于。
        Func<bool, Panel> makePage = delegate(bool autoScroll)
        {
            var page = new Panel();
            page.Dock = DockStyle.Fill;
            page.AutoScroll = autoScroll;
            page.BackColor = UiTheme.Bg;
            page.Visible = false;
            content.Controls.Add(page);
            return page;
        };
        var pageOverview = makePage(false);
        var pageChannels = makePage(false);
        var pageAgents = makePage(false);
        var pageLog = makePage(false);
        var pageAirPlay = makePage(true);
        var pageEsp32 = makePage(true);
        var pageSettings = makePage(true);
        var pageAbout = makePage(true); // 窗口矮时可滚动，内容不被底边裁掉
        pageOverview.Visible = true;
        // 首页/通道/智能体/日志的滚动内容区：页眉之下独占剩余高度，长列表在里面滚动。
        Func<Panel, Panel> makeBody = delegate(Panel page)
        {
            var body = new Panel();
            body.Location = new Point(0, 66);
            body.Size = new Size(contentW, ch - 66); // 底部不留空带，列表/卡片在里面铺满
            body.BackColor = UiTheme.Bg;
            body.AutoScroll = true;
            page.Controls.Add(body);
            return body;
        };
        var overviewBody = makeBody(pageOverview);
        var channelsBody = makeBody(pageChannels);
        var agentsBody = makeBody(pageAgents);
        var logBody = makeBody(pageLog);

        // 无界面顶栏：机器身份/测试模式/暂停都在首页「运行状态」区，
        // 当前操作者并入首页「当前执行指令序列」一行，不重复显示。
        Action refresh = null;
        Action applyLayoutRef = null;
        Action esp32PageShown = null;
        int currentPage = 0;
        var allPages = new Panel[]
        {
            pageOverview, pageChannels, pageAgents, pageLog,
            pageAirPlay, pageEsp32, pageSettings, pageAbout
        };
        var allNavs = new NavItem[]
        {
            navOverview, navChannels, navAgents, navLog,
            navAirPlay, navEsp32, navSettings, navAbout
        };
        Action<int> showPage = delegate(int index)
        {
            currentPage = index;
            for (int i = 0; i < allPages.Length; i++)
            {
                allPages[i].Visible = i == index;
                allNavs[i].Selected = i == index;
            }
            if (index == 5 && esp32PageShown != null) esp32PageShown();
            if (refresh != null) refresh();
        };
        navOverview.Click += delegate { showPage(0); };
        navChannels.Click += delegate { showPage(1); };
        navAgents.Click += delegate { showPage(2); };
        navLog.Click += delegate { showPage(3); };
        navAirPlay.Click += delegate { showPage(4); };
        navEsp32.Click += delegate { showPage(5); };
        navSettings.Click += delegate { showPage(6); };
        navAbout.Click += delegate { showPage(7); };

        // 页眉：标题 + 同行副标题，中英成对传入；副标题位置按当前语言
        // 标题宽度算，语言切换和窗口缩放后由 relayoutActions 重对齐。
        Action<Panel, string, string, string, string> addHeader =
            delegate(Panel page, string zhTitle, string enTitle, string zhSub, string enSub)
        {
            // 标题 AutoSize：高度由字体自己决定。旧版定高 40 再乘缩放倍率，
            // 字号与盒高两套缩放对不齐时大标题顶部被切（截图实测只剩底部一截）。
            var titleLabel = UiLabel(zhTitle, UiTheme.H1, UiTheme.Text, 16, 12, true);
            Lang.Bind(titleLabel, delegate { return Lang.T(zhTitle, enTitle); });
            page.Controls.Add(titleLabel);
            var titleAccent = new Panel();
            titleAccent.BackColor = UiTheme.Accent;
            titleAccent.Location = new Point(16, 54);
            titleAccent.Size = new Size(72, 3);
            page.Controls.Add(titleAccent);
            var subLabel = new UiTextLabel();
            subLabel.Font = UiTheme.Body; // 页副标题=正文类
            subLabel.ForeColor = Color.FromArgb(66, 77, 99);
            Lang.Bind(subLabel, delegate { return Lang.T(zhSub, enSub); });
            page.Controls.Add(subLabel);
            titleLabel.BringToFront();
            titleAccent.BringToFront();
            subLabel.BringToFront();
            Action layoutHeader = delegate
            {
                // 按标题当前实际字体量宽（字号随布局/DPI 变），不再拿设计字号量完再乘倍率；
                // 副标题从标题右侧排到页右缘，英文长副标题有整行宽度，不截断不重叠。
                int left = (int)Math.Round(16 * layoutSx);
                int top = (int)Math.Round(10 * layoutSy);
                titleLabel.Location = new Point(left, top);
                int titleW = Math.Max(titleLabel.Width,
                    TextRenderer.MeasureText(Lang.T(zhTitle, enTitle), titleLabel.Font).Width);
                int accentY = top + Math.Max(titleLabel.Height,
                    (int)Math.Round(38 * layoutSy)) + (int)Math.Round(4 * layoutSy);
                titleAccent.Location = new Point(left, accentY);
                titleAccent.Size = new Size((int)Math.Round(72 * layoutSx),
                    Math.Max(3, (int)Math.Round(3 * layoutDpi)));
                int subX = left + titleW + (int)Math.Round(20 * layoutDpi);
                int pageW = page.ClientSize.Width > 200
                    ? page.ClientSize.Width
                    : (int)Math.Round(contentW * layoutSx);
                subLabel.Location = new Point(subX,
                    top + Math.Max(0, (titleLabel.Height -
                        (int)Math.Round(28 * layoutDpi)) / 2));
                subLabel.Size = new Size(
                    Math.Max((int)Math.Round(160 * layoutDpi),
                        pageW - subX - (int)Math.Round(16 * layoutSx)),
                    (int)Math.Round(28 * layoutDpi));
            };
            layoutHeader();
            relayoutActions.Add(layoutHeader);
        };

        // 提示类文案统一收进“i”小图标：悬停或点击显示 Tip，不再铺在界面上。
        var uiTips = new ToolTip();
        uiTips.AutoPopDelay = 20000;
        uiTips.InitialDelay = 200;
        uiTips.ReshowDelay = 100;
        uiTips.ShowAlways = true;
        // 提示气泡自绘：白底圆角 + 强调色细边，与卡片同风格（替代系统黄气泡）
        uiTips.OwnerDraw = true;
        uiTips.Popup += delegate(object sender, PopupEventArgs e)
        {
            string tipText = uiTips.GetToolTip(e.AssociatedControl) ?? "";
            Size sz = TextRenderer.MeasureText(tipText, UiTheme.Small,
                new Size((int)Math.Round(420 * layoutDpi), int.MaxValue),
                TextFormatFlags.WordBreak);
            e.ToolTipSize = new Size(sz.Width + (int)Math.Round(24 * layoutDpi),
                sz.Height + (int)Math.Round(18 * layoutDpi));
        };
        uiTips.Draw += delegate(object sender, DrawToolTipEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(0.5f, 0.5f, e.Bounds.Width - 1f, e.Bounds.Height - 1f);
            UiDraw.FillRound(g, Color.White, r, 9f);
            UiDraw.DrawRound(g, Color.FromArgb(190, 229, 237), r, 9f, 1f);
            int padX = (int)Math.Round(12 * layoutDpi);
            int padY = (int)Math.Round(9 * layoutDpi);
            TextRenderer.DrawText(g, e.ToolTipText ?? "", UiTheme.Small,
                new Rectangle(padX, padY, e.Bounds.Width - padX * 2, e.Bounds.Height - padY * 2),
                UiTheme.Text, TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
        };
        // 静态提示文字：按字典翻译，切换语言自动刷新。
        Action<Control, string> setTipAuto = delegate(Control c, string text)
        {
            uiTips.SetToolTip(c, Lang.Tr(text));
            regI18n(delegate
            { if (!c.IsDisposed) uiTips.SetToolTip(c, Lang.Tr(text)); });
        };
        // 静态下拉条目：中文原文数组，显示按当前语言，切换时原地替换保选中项。
        Action<ModernComboBox, string[]> regCombo = delegate(ModernComboBox cb, string[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (i < cb.Items.Count) cb.Items[i] = Lang.Tr(items[i]);
                else cb.Items.Add(Lang.Tr(items[i]));
            }
            regI18n(delegate
            {
                for (int i = 0; i < items.Length && i < cb.Items.Count; i++)
                    cb.Items[i] = Lang.Tr(items[i]);
                cb.Invalidate(); // 自绘关闭态按新语言文案重画
            });
        };
        Func<Control, string, int, int, Label> addTip = delegate(Control parent, string text, int x, int y)
        {
            var tip = new Label();
            tip.Text = "\uE946";
            tip.Font = UiTheme.IconSmall;
            tip.ForeColor = UiTheme.Muted;
            tip.BackColor = Color.Transparent;
            tip.AutoSize = true;
            tip.Location = new Point(x, y);
            tip.Cursor = Cursors.Help;
            parent.Controls.Add(tip);
            setTipAuto(tip, text);
            tip.Click += delegate { try { uiTips.Show(Lang.Tr(text), tip, 0, tip.Height + 4, 15000); } catch { } };
            return tip;
        };
        // 提示图标贴在标签文字右侧：按标签实际文字宽度定位，不写死坐标，避免压住文字末尾。
        Func<Control, string, Label, Label> addTipAfter = delegate(Control parent, string text, Label anchor)
        {
            int w = TextRenderer.MeasureText(anchor.Text, anchor.Font).Width;
            Label tip = addTip(parent, text, anchor.Left + w + 6, anchor.Top + 3);
            int anchorLeft = anchor.Left, anchorTop = anchor.Top;
            relayoutActions.Add(delegate
            {
                int tw = TextRenderer.MeasureText(anchor.Text, anchor.Font).Width;
                tip.Location = new Point(
                    (int)Math.Round(anchorLeft * layoutSx) + tw + 6,
                    (int)Math.Round((anchorTop + 3) * layoutSy));
            });
            return tip;
        };

        DateTime logStamp = DateTime.MinValue;
        long logLength = -1;
        bool logKnown = false;

        // 应用内 Toast 与模态确认（替代系统气泡/MessageBox）；窗口隐藏时才用托盘气泡兜底。
        var toastBanner = new ToastBanner();
        form.Controls.Add(toastBanner);
        var confirmOverlay = new ConfirmOverlay(form); // 普通模态窗，无遮罩，owner=主窗口
        Action<string, string, ToastKind> showToast = delegate(string title, string text, ToastKind kind)
        {
            if (form.Visible && form.WindowState != FormWindowState.Minimized)
                toastBanner.ShowToast(title, text, kind, form.ClientSize.Width - 20, 16);
            else
            {
                try
                {
                    if (TrayRef != null)
                        TrayRef.ShowBalloonTip(4000, title, text,
                            kind == ToastKind.Error ? ToolTipIcon.Error :
                            kind == ToastKind.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
                }
                catch { }
            }
        };

        // 可点击链接（安装目录/更新来源/配置文件）：主题色+下划线+Hand 光标+悬停变色，失败走 Toast。
        Action<string> openFolder = delegate(string path)
        {
            try { Process.Start("explorer.exe", "\"" + path + "\""); }
            catch (Exception ex) { showToast(Lang.T("打开失败", "Could not open"), Lang.T("无法打开文件夹：", "Could not open folder: ") + ex.Message, ToastKind.Error); }
        };
        Action<string> openUrl = delegate(string url)
        {
            try { Process.Start(url); }
            catch (Exception ex) { showToast(Lang.T("打开失败", "Could not open"), Lang.T("无法打开链接：", "Could not open link: ") + ex.Message, ToastKind.Error); }
        };
        Action<Control, string, Action> makeLink = delegate(Control l, string tooltip, Action onClick)
        {
            l.ForeColor = UiTheme.AccentLo;
            l.Font = new Font(l.Font, FontStyle.Underline);
            l.Cursor = Cursors.Hand;
            setTipAuto(l, tooltip);
            l.MouseEnter += delegate { l.ForeColor = UiTheme.Accent; };
            l.MouseLeave += delegate { l.ForeColor = UiTheme.AccentLo; };
            l.Click += delegate { onClick(); };
        };

        // ================= 首页 / 通道 / 智能体 / 日志 =================
        addHeader(pageOverview, "首页", "Home",
            "运行状态、当前执行、智能体与最近活动，都在这里。",
            "Run status, current execution, agents and recent activity.");
        addHeader(pageChannels, "连接", "Connections",
            "远程连接、私有直连、本地直连三个标签，四种连接独立开关。",
            "Remote, private direct, and local direct on separate tabs; four independent switches.");
        addHeader(pageAgents, "智能体", "Agents",
            "已配对智能体的权限、允许通道与吊销都在这里。",
            "Manage paired agents: permissions, allowed channels, and revocation.");
        addHeader(pageLog, "日志", "Log",
            "每条指令是谁发的、走哪条通道、成败与耗时。",
            "Every command: which agent sent it, channel, result, and duration.");

        // Channels API 的安全包装：通道层还没起来或抛错时界面不跟着崩，
        // 状态行如实显示「未就绪」，下一秒刷新自动恢复。
        Func<string, bool> safeChanEnabled = delegate(string ch)
        {
            try { return ChannelEnabled(ch); } catch { return false; }
        };
        Func<string, string> safeChanStatus = delegate(string ch)
        {
            try
            {
                string t = ChannelStatusText(ch);
                return string.IsNullOrEmpty(t) ? "—" : t;
            }
            catch { return Lang.T("未就绪", "Not ready"); }
        };
        Func<List<BrainInfo>> safeBrains = delegate
        {
            try { return ListBrains() ?? new List<BrainInfo>(); }
            catch { return new List<BrainInfo>(); }
        };

        // 通道开关统一入口：文件兼容开启前先讲清风险，取消则开关弹回。
        Action<string, bool, ToggleSwitch> setChannelUi = null;
        setChannelUi = delegate(string ch, bool on, ToggleSwitch toggle)
        {
            if (ch == "file" && on)
            {
                confirmOverlay.ShowConfirm(Lang.T("开启文件兼容通道", "Enable file compatibility channel"),
                    Lang.T("文件兼容是给老脚本留的后门通道：指令走本机文件，靠签名防伪造。\r\n" +
                    "能写这个目录的程序就能冒充智能体发指令，风险比其他通道高。\r\n\r\n" +
                    "确定开启吗？不用时请关掉。",
                    "File compatibility is a back-door channel for legacy scripts: commands travel through local files, protected only by signatures.\r\n" +
                    "Any program that can write to this folder can impersonate an agent, so the risk is higher than other channels.\r\n\r\n" +
                    "Enable it? Turn it off when not needed."),
                    delegate(bool yes)
                    {
                        if (!yes) { if (toggle != null) toggle.Checked = false; return; }
                        try { SetChannelEnabled("file", true); } catch { }
                        if (refresh != null) refresh();
                    });
                return;
            }
            try { SetChannelEnabled(ch, on); }
            catch (Exception ex) { showToast(Lang.T("通道开关失败", "Could not switch channel"), ex.Message, ToastKind.Error); }
            if (refresh != null) refresh();
        };

        // ---- 复制连接卡 / MCP 配置（首页、通道、智能体页共用） ----
        Action<string, string> copyToClipboard = delegate(string text, string okMsg)
        {
            if (string.IsNullOrEmpty(text))
            {
                showToast(Lang.T("复制失败", "Copy failed"), Lang.T("生成的内容是空的，请稍后再试。", "Generated content is empty; please try again later."), ToastKind.Error);
                return;
            }
            try
            {
                Clipboard.SetText(text ?? "");
                showToast(Lang.T("Muse小助手", "Muse Helper"), okMsg, ToastKind.Success);
            }
            catch (Exception ex)
            {
                showToast(Lang.T("复制失败", "Copy failed"), Lang.T("无法写入剪贴板：", "Could not write to clipboard: ") + ex.Message, ToastKind.Error);
            }
        };
        Action<string, Form> copyConnectionCard = null;
        copyConnectionCard = delegate(string kind, Form owner)
        {
            string card;
            try { card = MakeConnectionCard(kind); }
            catch (Exception ex) { showToast(Lang.T("生成连接卡失败", "Could not create connection card"), ex.Message, ToastKind.Error); return; }
            if (card != null && card.StartsWith("NEED_SHARED_CONFIRM:"))
            {
                confirmOverlay.ShowConfirm(Lang.T("生成连接卡？", "Create connection card?"),
                    Lang.T("连接卡包含 EMQX 账号密码，请勿泄露给无关的人。确定生成？",
                           "The card contains the EMQX account password. Do not share it with unrelated people. Create it?"),
                    delegate(bool yes)
                    {
                        if (!yes) return;
                        try
                        {
                            string shared = MakeConnectionCardSharedConfirmed(kind);
                            copyToClipboard(shared, Lang.T("已复制，粘贴给智能体即可连接", "Copied; paste it to the agent to connect"));
                        }
                        catch (Exception ex) { showToast(Lang.T("生成连接卡失败", "Could not create connection card"), ex.Message, ToastKind.Error); }
                    }, owner);
                return;
            }
            copyToClipboard(card, Lang.T("已复制，粘贴给智能体即可连接", "Copied; paste it to the agent to connect"));
        };
        Action copyMcpConfig = delegate
        {
            try { copyToClipboard(MakeMcpConfig(), Lang.T("已复制 MCP 配置，粘贴给本地智能体的 MCP 设置即可", "MCP config copied; paste it into the local agent\u2019s MCP settings")); }
            catch (Exception ex) { showToast(Lang.T("生成 MCP 配置失败", "Could not create MCP config"), ex.Message, ToastKind.Error); }
        };

        // ---- 接入智能体（唯一入口，两步） ----
        // 复制连接卡 / 复制 MCP / 接入智能体是同一件事，统一到这里：
        // 第一步选类型（给本地 AI 含 MCP 配置 / 给远程 AI / 全通道），
        // 第二步直接显示配对码（倒计时+刷新；本地不显示码），同时连接卡已
        // 自动复制到剪贴板并明示，不用再点复制按钮。刷新码时同步
        // 重新复制新卡并明示。界面其他位置不再放复制连接卡/复制 MCP
        // 独立入口；托盘菜单本来就没有复制连接卡项。
        // 普通模态窗（与版本更新弹窗同款）：直接弹在当前页面上，
        // 背景保持原样，不做遮罩/压暗/截图贴图。
        var pairOverlay = new Form();
        pairOverlay.Text = Lang.T("接入智能体", "Connect agent");
        pairOverlay.FormBorderStyle = FormBorderStyle.FixedDialog;
        pairOverlay.ClientSize = new Size(592, 462);
        pairOverlay.StartPosition = FormStartPosition.CenterParent;
        pairOverlay.MaximizeBox = false;
        pairOverlay.MinimizeBox = false;
        pairOverlay.BackColor = UiTheme.Bg;
        pairOverlay.Font = UiTheme.Body;
        try { pairOverlay.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        string pairKind = "remote";
        Action<string, bool> copyPairCard = null;   // (kind, isRefresh)

        // 第一步：类型选择
        var pairTypeCard = new CardPanel();
        pairTypeCard.Size = new Size(560, 430);
        pairOverlay.Controls.Add(pairTypeCard);
        var pairTypeAccent = new Panel();
        pairTypeAccent.BackColor = UiTheme.Accent;
        pairTypeAccent.Location = new Point(24, 0);
        pairTypeAccent.Size = new Size(72, 4);
        pairTypeCard.Controls.Add(pairTypeAccent);
        pairTypeCard.Controls.Add(UiLabel("接入智能体", UiTheme.H2, UiTheme.Text, 24, 20, true));
        var pairTypeHint = UiLabel("先选智能体的类型，选完显示配对码，连接卡会自动复制到剪贴板，粘贴给它即可。",
            UiTheme.Small, UiTheme.SubText, 24, 50, false);
        pairTypeHint.Size = new Size(560 - 48, 40);
        pairTypeCard.Controls.Add(pairTypeHint);
        string[,] pairCopyKinds = new string[,]
        {
            { "local", "给本地 AI（含 MCP 配置）", "智能体就在这台电脑上：本地连接卡 + MCP 配置一起复制" },
            { "remote", "给远程 AI", "云端智能体或另一台设备（MQTT / Tailscale）" },
            { "all", "全通道", "本地和远程都包含，一张卡全搞定" },
        };
        var pairTypeBtns = new ModernButton[3];
        for (int ci = 0; ci < 3; ci++)
        {
            string kind = pairCopyKinds[ci, 0];
            var optBtn = new ModernButton();
            optBtn.Kind = ci == 2 ? ButtonKind.Primary : ButtonKind.Secondary;
            optBtn.Text = pairCopyKinds[ci, 1];
            optBtn.Location = new Point(24, 104 + ci * 72);
            optBtn.Size = new Size(238, 52);
            pairTypeBtns[ci] = optBtn;
            pairTypeCard.Controls.Add(optBtn);
            var optDesc = UiLabel(pairCopyKinds[ci, 2], UiTheme.Small, UiTheme.SubText, 276, 118 + ci * 72, false);
            optDesc.Size = new Size(560 - 276 - 20, 40);
            pairTypeCard.Controls.Add(optDesc);
        }
        var pairTypeCancel = new ModernButton();
        pairTypeCancel.Kind = ButtonKind.Ghost;
        pairTypeCancel.Text = "取消";
        pairTypeCancel.Location = new Point(560 - 24 - 88, 430 - 24 - 38);
        pairTypeCancel.Size = new Size(88, 38);
        pairTypeCancel.Click += delegate { pairOverlay.DialogResult = DialogResult.Cancel; };
        pairTypeCard.Controls.Add(pairTypeCancel);

        // 第二步：配对码（倒计时+刷新；本地无码）+ 已复制明示
        var pairCard = new CardPanel();
        pairCard.Size = new Size(560, 380);
        pairCard.Visible = false;
        pairOverlay.Controls.Add(pairCard);
        var pairAccent = new Panel();
        pairAccent.BackColor = UiTheme.Accent;
        pairAccent.Location = new Point(24, 0);
        pairAccent.Size = new Size(72, 4);
        pairCard.Controls.Add(pairAccent);
        pairCard.Controls.Add(UiLabel("接入智能体", UiTheme.H2, UiTheme.Text, 24, 20, true));
        var pairHint = UiLabel("连接卡已复制到剪贴板，粘贴给智能体即可；它连接时会用下面这个配对码完成配对。",
            UiTheme.Small, UiTheme.SubText, 24, 50, false);
        pairHint.Size = new Size(560 - 48, 40);
        pairCard.Controls.Add(pairHint);
        var pairCodeLabel = UiLabel("------", new Font(UiTheme.UiFamily, 44f, FontStyle.Bold), UiTheme.Text, 24, 98, false);
        pairCodeLabel.Size = new Size(560 - 48, 76);
        pairCodeLabel.TextAlign = ContentAlignment.MiddleCenter;
        pairCard.Controls.Add(pairCodeLabel);
        var pairCountLabel = UiLabel("", UiTheme.BodyBold, UiTheme.Warning, 24, 182, false);
        pairCountLabel.Size = new Size(560 - 48, 28);
        pairCountLabel.TextAlign = ContentAlignment.MiddleCenter;
        pairCard.Controls.Add(pairCountLabel);
        var pairStatusLabel = UiLabel("等待智能体连接…", UiTheme.Body, UiTheme.SubText, 24, 216, false);
        pairStatusLabel.Size = new Size(560 - 48, 28);
        pairStatusLabel.TextAlign = ContentAlignment.MiddleCenter;
        pairCard.Controls.Add(pairStatusLabel);
        // 已复制明示（自动复制/刷新重复制都在这里说清）
        var pairCopiedLabel = UiLabel("", UiTheme.BodyBold, Color.FromArgb(22, 130, 84), 24, 252, false);
        pairCopiedLabel.Size = new Size(560 - 48, 44);
        pairCopiedLabel.TextAlign = ContentAlignment.MiddleCenter;
        pairCard.Controls.Add(pairCopiedLabel);
        Action<string> showPairCode = delegate(string code)
        {
            pairCodeLabel.Text = code;
        };
        copyPairCard = delegate(string kind, bool isRefresh)
        {
            // 复制前对齐弹窗码，保证复制内容带的就是当前这个码（本地无码）
            if (kind != "local")
                try { showPairCode(CurrentPairingCode()); } catch { }
            string kindName = kind == "local"
                ? Lang.T("给本地 AI 的连接卡 + MCP 配置", "local AI card + MCP config")
                : kind == "remote"
                    ? Lang.T("给远程 AI 的连接卡", "remote AI card")
                    : Lang.T("全通道连接卡", "all-channel card");
            Action<string> done = delegate(string text)
            {
                try
                {
                    Clipboard.SetText(text ?? "");
                    pairCopiedLabel.Text = isRefresh
                        ? Lang.F("已按新配对码重新复制：{0}", "Re-copied with the new code: {0}", kindName)
                        : Lang.F("已复制到剪贴板：{0}，粘贴给智能体即可", "Copied to clipboard: {0}", kindName);
                    pairCopiedLabel.ForeColor = Color.FromArgb(22, 130, 84);
                }
                catch (Exception ex)
                {
                    pairCopiedLabel.Text = Lang.T("复制失败：", "Copy failed: ") + ex.Message;
                    pairCopiedLabel.ForeColor = UiTheme.Danger;
                }
            };
            try
            {
                if (kind == "local")
                {
                    done(MakeConnectionCard("local") +
                        "\r\n\r\n" + Lang.T("【MCP 配置】粘贴到本地智能体的 MCP 设置即可：",
                                            "[MCP config] Paste into the local agent's MCP settings:") +
                        "\r\n" + MakeMcpConfig());
                    return;
                }
                string card = MakeConnectionCard(kind);
                if (card != null && card.StartsWith("NEED_SHARED_CONFIRM:"))
                {
                    // 未确认前不生成、不复制；确认/取消都回写状态行，
                    // 不能停在「确认后生成…」假装还没好或已复制。
                    pairCopiedLabel.Text = Lang.T("确认后生成连接卡…",
                                                  "Confirm to create the card…");
                    pairCopiedLabel.ForeColor = UiTheme.SubText;
                    confirmOverlay.ShowConfirm(Lang.T("生成连接卡？", "Create connection card?"),
                        Lang.T("连接卡包含 EMQX 账号密码，请勿泄露给无关的人。确定生成？",
                               "The card contains the EMQX account password. Do not share it with unrelated people. Create it?"),
                        delegate(bool yes)
                        {
                            if (!yes)
                            {
                                pairCopiedLabel.Text = Lang.T("已取消生成连接卡，剪贴板未写入新卡。",
                                                              "Card creation cancelled; nothing new was copied.");
                                pairCopiedLabel.ForeColor = UiTheme.Warning;
                                if (isRefresh)
                                {
                                    // 刷新已换码，剪贴板里的旧卡作废，清掉免得误粘。
                                    try { Clipboard.Clear(); } catch { }
                                }
                                return;
                            }
                            try { done(MakeConnectionCardSharedConfirmed(kind)); }
                            catch (Exception ex)
                            {
                                pairCopiedLabel.Text = Lang.T("生成连接卡失败：", "Could not create card: ") + ex.Message;
                                pairCopiedLabel.ForeColor = UiTheme.Danger;
                            }
                        }, pairOverlay);   // 确认弹窗以接入弹窗为 owner，压在最前
                    return;
                }
                done(card);
            }
            catch (Exception ex)
            {
                pairCopiedLabel.Text = Lang.T("生成连接卡失败：", "Could not create card: ") + ex.Message;
                pairCopiedLabel.ForeColor = UiTheme.Danger;
            }
        };
        var pairRefreshBtn = new ModernButton();
        pairRefreshBtn.Kind = ButtonKind.Secondary;
        pairRefreshBtn.Glyph = "";
        pairRefreshBtn.Text = "刷新配对码";
        pairRefreshBtn.Location = new Point(24, 380 - 24 - 44);
        pairRefreshBtn.Size = new Size(170, 44);
        pairRefreshBtn.Click += delegate
        {
            try { showPairCode(RefreshPairingCode()); }
            catch (Exception ex) { showToast(Lang.T("刷新配对码失败", "Could not refresh pairing code"), ex.Message, ToastKind.Error); return; }
            copyPairCard(pairKind, true);   // 刷新后同步重新复制新卡
            if (refresh != null) refresh();
        };
        pairCard.Controls.Add(pairRefreshBtn);
        var pairBackBtn = new ModernButton();
        pairBackBtn.Kind = ButtonKind.Ghost;
        pairBackBtn.Text = "返回选类型";
        pairBackBtn.Location = new Point(560 - 24 - 120 - 12 - 130, 380 - 24 - 44);
        pairBackBtn.Size = new Size(130, 44);
        pairCard.Controls.Add(pairBackBtn);
        var pairCloseBtn = new ModernButton();
        pairCloseBtn.Kind = ButtonKind.Primary;
        pairCloseBtn.Text = "关闭";
        pairCloseBtn.Location = new Point(560 - 24 - 120, 380 - 24 - 44);
        pairCloseBtn.Size = new Size(120, 44);
        pairCloseBtn.Click += delegate { pairOverlay.DialogResult = DialogResult.Cancel; };
        pairCard.Controls.Add(pairCloseBtn);
        // 本地接入无配对码：藏码/倒计时/刷新，弹窗收紧；远程/全通道显示码。
        Action<string> layoutPairCard = delegate(string kind)
        {
            bool local = kind == "local";
            pairCodeLabel.Visible = !local;
            pairCountLabel.Visible = !local;
            pairRefreshBtn.Visible = !local;
            pairHint.Text = local
                ? Lang.T("把连接卡和 MCP 配置粘贴给本地智能体即可；它连接时你在这台电脑上弹窗点允许，不需要配对码。",
                         "Paste the local card and MCP config to the local agent. You click Allow in a popup on this PC; no pairing code is needed.")
                : Lang.T("把连接卡粘贴给智能体即可；它连接时会用下面这个配对码完成配对。",
                         "Paste the connection card to the agent. It uses the pairing code below to pair.");
            int h = local ? 300 : 380;
            pairCard.Height = h;
            pairStatusLabel.Top = local ? 104 : 216;
            pairCopiedLabel.Top = local ? 142 : 252;
            int btnY = h - 24 - 44;
            pairRefreshBtn.Top = btnY;
            pairBackBtn.Top = btnY;
            pairCloseBtn.Top = btnY;
        };
        Action centerPair = delegate
        {
            pairTypeCard.Left = Math.Max(0, (pairOverlay.ClientSize.Width - pairTypeCard.Width) / 2);
            pairTypeCard.Top = Math.Max(0, (pairOverlay.ClientSize.Height - pairTypeCard.Height) / 2);
            pairCard.Left = Math.Max(0, (pairOverlay.ClientSize.Width - pairCard.Width) / 2);
            pairCard.Top = Math.Max(0, (pairOverlay.ClientSize.Height - pairCard.Height) / 2);
        };
        pairOverlay.Resize += delegate { centerPair(); };
        pairOverlay.Shown += delegate { pairOverlay.Activate(); pairOverlay.BringToFront(); };
        int pairBrainCountAtOpen = -1;
        int pairSuccessSeqAtOpen = -1;
        bool pairAutoClosing = false;
        var pairAutoCloseTimer = new System.Windows.Forms.Timer();
        pairAutoCloseTimer.Interval = 900;
        pairAutoCloseTimer.Tick += delegate
        {
            pairAutoCloseTimer.Stop();
            pairAutoClosing = false;
            if (pairOverlay.Visible) pairOverlay.DialogResult = DialogResult.OK;
        };
        pairBackBtn.Click += delegate
        {
            pairCard.Visible = false;
            pairTypeCard.Visible = true;
            centerPair();
        };
        for (int ci = 0; ci < 3; ci++)
        {
            string kind = pairCopyKinds[ci, 0];
            pairTypeBtns[ci].Click += delegate
            {
                pairKind = kind;
                pairTypeCard.Visible = false;
                pairCard.Visible = true;
                pairBrainCountAtOpen = safeBrains().Count;
                lock (PairingLock) pairSuccessSeqAtOpen = PairSuccessSeq;
                pairAutoClosing = false;
                pairAutoCloseTimer.Stop();
                pairStatusLabel.Text = Lang.T("等待智能体连接…", "Waiting for the agent to connect…");
                pairStatusLabel.ForeColor = UiTheme.SubText;
                pairCopiedLabel.Text = "";   // 返回重选时清掉上一种类型的旧状态
                layoutPairCard(kind);
                centerPair();
                copyPairCard(kind, false);   // 选完自动复制，明示在弹窗里
                if (refresh != null) refresh();
            };
        }
        Action openPairing = delegate
        {
            lock (PairingLock) pairSuccessSeqAtOpen = PairSuccessSeq;
            pairAutoClosing = false;
            pairAutoCloseTimer.Stop();
            pairCard.Visible = false;
            pairTypeCard.Visible = true;
            centerPair();
            if (refresh != null) refresh();
            pairOverlay.ShowDialog(form);
        };

        // ================= 首页（状态展示为主，尽量少操作） =================
        // 自上而下四块：运行状态 → 当前执行指令序列（一行）→ 智能体
        // → 最近活动（最底）。同一数据只出现一处：机器身份/测试模式/
        // 暂停在运行状态区，操作者+队列在当前执行行，智能体在线状态
        // 在智能体区，上次指令并入最近活动。复制连接卡是首页核心操作。
        var hero = new CardPanel();
        hero.Location = new Point(16, 0);
        hero.Size = new Size(innerW, 104);
        hero.FillColor = Color.FromArgb(251, 254, 255);
        hero.BorderColor = Color.FromArgb(190, 229, 237);
        overviewBody.Controls.Add(hero);
        var heroRail = new Panel();
        heroRail.BackColor = UiTheme.Accent;
        heroRail.Location = new Point(0, 12);
        heroRail.Size = new Size(5, 80);
        hero.Controls.Add(heroRail);
        if (appBmp != null)
        {
            var pic = new PictureBox();
            pic.Location = new Point(22, 24);
            pic.Size = new Size(56, 56);
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.Transparent;
            pic.Image = appBmp;
            hero.Controls.Add(pic);
        }
        // 运行状态只用一个表达（运行中/已暂停/队列堵住），不再
        // 「运行正常」标题 + 「运行中」胶囊两个并列说同一件事。
        var lblHeroTitle = UiLabel("运行中", UiTheme.H2, UiTheme.Text, 96, 14, true);
        hero.Controls.Add(lblHeroTitle);
        // 暂停按钮紧跟运行状态右边
        var pauseBtn = new ModernButton();
        pauseBtn.Kind = ButtonKind.Secondary;
        pauseBtn.Text = "暂停执行";
        pauseBtn.Glyph = "";
        pauseBtn.Location = new Point(250, 12);
        pauseBtn.Size = new Size(200, 40);
        pauseBtn.Click += delegate
        {
            SetPaused(!Paused);
            SetState(Paused ? "已暂停" : "空闲");
            if (refresh != null) refresh();
        };
        hero.Controls.Add(pauseBtn);
        var heroTestTag = new TagLabel();
        heroTestTag.ShowDot = false;
        heroTestTag.Set("测试模式", UiTheme.WarningSoft, UiTheme.Warning);
        heroTestTag.Location = new Point(466, 16);
        heroTestTag.Visible = IsTestMode;
        hero.Controls.Add(heroTestTag);
        // 机器身份一行（标签 · 主机名 + 版本）：多台电脑一眼认出是哪台
        var lblHeroIdentity = UiEllipsisLabel("", UiTheme.BodyBold, UiTheme.SubText, 96, 62, 560);
        hero.Controls.Add(lblHeroIdentity);
        // 首页唯一核心操作：接入智能体（配对码/复制都在弹窗里）
        var copyCardBtn = new ModernButton();
        copyCardBtn.Kind = ButtonKind.Primary;
        copyCardBtn.Glyph = "";
        copyCardBtn.Text = "接入智能体";
        copyCardBtn.Location = new Point(innerW - 22 - 230, 29);
        copyCardBtn.Size = new Size(230, 46);
        copyCardBtn.Click += delegate { openPairing(); };
        hero.Controls.Add(copyCardBtn);

        // 当前执行指令序列：单独一行说清在执行什么、队列几个。
        // 操作者与队列数只在这里出现，运行状态区不重复。
        var execCard = new CardPanel();
        execCard.Location = new Point(16, 116);
        execCard.Size = new Size(innerW, 64);
        overviewBody.Controls.Add(execCard);
        var execTitle = UiLabel("当前执行指令序列", UiTheme.H3, UiTheme.Text, 22, 18, true);
        execCard.Controls.Add(execTitle);
        var execValueLabel = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 240, 20, innerW - 240 - 22);
        execCard.Controls.Add(execValueLabel);
        // 清空队列放在队列旁边（首页当前执行行右侧），不在日志页
        var clearQueueBtn = new ModernButton();
        clearQueueBtn.Kind = ButtonKind.Secondary;
        clearQueueBtn.Text = "清空队列";
        clearQueueBtn.Glyph = "\uE74D";
        clearQueueBtn.GlyphGap = 2;
        clearQueueBtn.Location = new Point(innerW - 22 - 150, 12);
        clearQueueBtn.Size = new Size(150, 40);
        clearQueueBtn.Enabled = false;
        setTipAuto(clearQueueBtn, "清理等待执行的指令（不影响正在执行的）");
        clearQueueBtn.Click += delegate
        {
            clearQueueBtn.Enabled = false;
            var th = new Thread(new ThreadStart(delegate
            {
                int n = 0;
                try { n = ClearQueuedTasks(); } catch { }
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        if (refresh != null) refresh();
                        if (n > 0)
                            showToast(Lang.T("Muse小助手", "Muse Helper"),
                                Lang.F("已清理 {0} 条等待执行的指令", "Cleared {0} waiting commands", n),
                                ToastKind.Info);
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };
        execCard.Controls.Add(clearQueueBtn);

        // 智能体（谁连着、在线状态；通道详情只在「连接」页看）。
        // 多余高度全给这张卡，行距均分（applyLayout 重排）。
        var ovBrainCard = new CardPanel();
        ovBrainCard.Location = new Point(16, 192);
        ovBrainCard.Size = new Size(innerW, 320);
        overviewBody.Controls.Add(ovBrainCard);
        ovBrainCard.Controls.Add(UiLabel("智能体", UiTheme.H3, UiTheme.Text, 22, 14, true));
        var ovBrainCount = UiLabel("", UiTheme.Small, UiTheme.Muted, 0, 18, true);
        ovBrainCard.Controls.Add(ovBrainCount);
        // 首页只显示最近活跃的 5 个；管理入口在标题行最右边
        var ovBrainManage = UiLabel("在智能体页管理 ›", UiTheme.Small, UiTheme.Info, 0, 18, true);
        ovBrainManage.Cursor = Cursors.Hand;
        ovBrainManage.Click += delegate { showPage(2); };   // 智能体页
        ovBrainCard.Controls.Add(ovBrainManage);
        int homeBrainVisible = 0;
        var ovBrainRows = new UiTextLabel[5];
        var ovBrainCols = new UiTextLabel[5, 4]; // 连接方式/状态/最近活跃/累计指令 固定列
        var ovBrainDots = new Panel[5];
        var ovBrainSeps = new Panel[4];
        for (int bi = 0; bi < 5; bi++)
        {
            int rowY = 52 + bi * 32;
            var dot = new Panel();
            dot.Location = new Point(22, rowY + 5);
            dot.Size = new Size(12, 12);
            dot.BackColor = UiTheme.Muted;
            dot.Visible = false;
            ovBrainCard.Controls.Add(dot);
            ovBrainDots[bi] = dot;
            var row = UiEllipsisLabel("", UiTheme.Body, UiTheme.Text, 48, rowY, 300);
            ovBrainCard.Controls.Add(row);
            ovBrainRows[bi] = row;
            for (int ci = 0; ci < 4; ci++)
            {
                var col = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 360 + ci * 160, rowY, 150);
                ovBrainCard.Controls.Add(col);
                ovBrainCols[bi, ci] = col;
            }
            if (bi < 4)
            {
                var sep = new Panel();
                sep.BackColor = UiTheme.Border;
                sep.Location = new Point(22, rowY + 26);
                sep.Size = new Size(innerW - 44, 1);
                ovBrainCard.Controls.Add(sep);
                ovBrainSeps[bi] = sep;
            }
        }

        // 最近活动（最底）：最近 5 条，上次指令也在这里看，
        // 不再单独放「上次指令」一行。完整记录在日志页。
        var activityCard = new CardPanel();
        activityCard.Location = new Point(16, 524);
        activityCard.Size = new Size(innerW, 180);
        overviewBody.Controls.Add(activityCard);
        activityCard.Controls.Add(UiLabel("最近活动", UiTheme.H3, UiTheme.Text, 22, 14, true));
        var activityRows = new UiTextLabel[24];
        for (int ai = 0; ai < 24; ai++)
        {
            var row = UiEllipsisLabel("", UiTheme.MonoSmall, UiTheme.SubText,
                22, 50 + ai * 26, innerW - 44);
            activityCard.Controls.Add(row);
            activityRows[ai] = row;
        }
        // ================= 通道页：横向标签切换 =================
        // 标签一「远程连接 MQTT」：状态胶囊+开关行、预设栏、MQTT 表单
        // （公共免费/EMQX Cloud/自定义，表单在下方 MQTT 配置区建）。
        // 标签二「其他连接」：本地/Tailscale/文件兼容一行一个，
        // 状态+开关；Tailscale 行内一键安装/去登录，登录后显示
        // 100.x 与端口 15299；本地只显示状态与管道名；文件行风险
        // 说明+指令文件路径文本（无打开目录按钮）。
        // 标签条固定在页眉之下（不随内容滚动），样式与 EMQX 子页签
        // 一致：CardPanel 底板 + ModernButton，选中 Primary。
        // 两页内容都弹性铺满内容区：MQTT 页多余高度分给状态行/预设
        // 栏/表单卡（字段行距与输入框高有上限、整组居中），其他页
        // 多余高度均分到三行、行内内容按权重纵向展开，不留底空。
        int chanTab = 0; // 0=远程连接 MQTT 1=私有直连 Tailscale 2=本地直连（含文件兼容一行）
        Action layoutChannels = null; // MQTT 表单建好后赋值
        var chanTabCard = new CardPanel();
        chanTabCard.Location = new Point(16, 66);
        chanTabCard.Size = new Size(innerW, 58);
        pageChannels.Controls.Add(chanTabCard);
        string[] chanTabTexts = new string[]
            { "远程连接 MQTT", "私有直连 Tailscale", "本地直连" };
        string[] chanTabGlyphs = new string[]
            { "\uE774", "\uE753", "\uE71B" };
        var chanTabBtns = new ModernButton[3];
        for (int ti = 0; ti < 3; ti++)
        {
            int tabIdx = ti;
            var tabBtn = new ModernButton();
            tabBtn.Kind = ti == 0 ? ButtonKind.Primary : ButtonKind.Secondary;
            tabBtn.Glyph = chanTabGlyphs[ti];
            tabBtn.GlyphGap = 6;
            tabBtn.Text = chanTabTexts[ti];
            tabBtn.Location = new Point(8 + ti * 330, 8);
            tabBtn.Size = new Size(322, 42);
            tabBtn.Click += delegate
            {
                if (chanTab == tabIdx) return;
                chanTab = tabIdx;
                channelsBody.AutoScrollPosition = Point.Empty;
                if (layoutChannels != null) layoutChannels();
                if (refresh != null) refresh();
            };
            chanTabCard.Controls.Add(tabBtn);
            chanTabBtns[ti] = tabBtn;
        }

        var chanRowCards = new List<CardPanel>();
        var chanRowInner = new List<List<Control>>();
        var chanRowBaseY = new List<List<int>>();
        // 行高弹性时每个控件分到的纵向展开权重（0=贴顶，1=贴底）
        var chanRowWeight = new List<List<double>>();
        var chanRowBaseH = new List<int>();
        var chanRowName = new List<Label>();
        var chanRowTech = new List<Label>();
        var chanRowDesc = new List<Label>();
        Action<CardPanel, Control, int, double> chanRowAdd =
            delegate(CardPanel card, Control c, int baseY, double weight)
        {
            int idx = chanRowCards.IndexOf(card);
            card.Controls.Add(c);
            chanRowInner[idx].Add(c);
            chanRowBaseY[idx].Add(baseY);
            chanRowWeight[idx].Add(weight);
        };
        // 状态列设计 x=470：左列名+说明，右列状态，动作按钮与开关靠右。
        Func<int, string, string, string, CardPanel> channelRow =
            delegate(int baseH, string title, string tech, string desc)
        {
            var card = new CardPanel();
            card.Location = new Point(16, 0);
            card.Size = new Size(innerW, baseH);
            channelsBody.Controls.Add(card);
            chanRowCards.Add(card);
            chanRowInner.Add(new List<Control>());
            chanRowBaseY.Add(new List<int>());
            chanRowWeight.Add(new List<double>());
            chanRowBaseH.Add(baseH);
            var nameLabel = UiLabel(title, UiTheme.H3, UiTheme.Text, 18, 8, true);
            chanRowAdd(card, nameLabel, 8, 0.15);
            chanRowName.Add(nameLabel);
            var techLabel = UiLabel(tech, UiTheme.Small, UiTheme.Muted, 120, 12, true);
            chanRowAdd(card, techLabel, 12, 0.15);
            chanRowTech.Add(techLabel);
            var descLabel = UiLabel(desc, UiTheme.Small, UiTheme.SubText, 18, 36, false);
            descLabel.Size = new Size(436, 34); // 英文说明两行内，不压状态列
            chanRowAdd(card, descLabel, 36, 0.25);
            chanRowDesc.Add(descLabel);
            return card;
        };
        Func<CardPanel, string, ToggleSwitch> channelToggle =
            delegate(CardPanel card, string ch)
        {
            var toggle = new ToggleSwitch();
            toggle.Location = new Point(innerW - 18 - 46, 23);
            toggle.Checked = safeChanEnabled(ch);
            toggle.CheckedChanged += delegate { setChannelUi(ch, toggle.Checked, toggle); };
            chanRowAdd(card, toggle, 23, 0.5);
            return toggle;
        };

        // ---- 本地连接：只显示状态（默认开、无配置），管道名在状态下行 ----
        var localCard = channelRow(72, "本地直连", "命名管道",
            "这台电脑上的智能体直连，默认开启，无需配置。");
        var localStatusLabel = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 470, 10, innerW - 470 - 90);
        chanRowAdd(localCard, localStatusLabel, 10, 0.75);
        var localPipeLabel = UiEllipsisLabel("", UiTheme.Small, UiTheme.Muted, 470, 38, innerW - 470 - 90);
        chanRowAdd(localCard, localPipeLabel, 38, 0.9);
        var localToggle = channelToggle(localCard, "local");
        var localInfo = UiLabel("本地两种接法：原生协议或 MCP 配置，在「接入智能体」选「给本地 AI」一次复制好。\r\n首次连接弹窗确认，之后凭令牌直连，无需配对码。管道只允许当前登录用户访问。",
            UiTheme.Body, UiTheme.SubText, 18, 84, false);
        localInfo.Size = new Size(430, 56);
        chanRowAdd(localCard, localInfo, 84, 0);
        var localDetail = UiLabel("接入方式：原生协议 / MCP 配置（选「给本地 AI」一次复制好）\r\n首次连接：本机弹窗点允许，不需要配对码\r\n之后连接：凭令牌直连，吊销后立即失效\r\n访问范围：命名管道只允许当前登录 Windows 用户\r\n关闭开关：本地智能体立即连不进来，已配对记录保留",
            UiTheme.Body, UiTheme.SubText, 18, 152, false);
        localDetail.Size = new Size(900, 140);
        chanRowAdd(localCard, localDetail, 152, 0);

        // ---- 远程连接（MQTT）：状态胶囊 + 开关，配置在同页下方 ----
        var mqttCard = channelRow(72, "远程连接", "MQTT",
            "云端或另一台设备上的智能体经 broker 连进来。");
        var mqttStateTag = new TagLabel();
        mqttStateTag.ShowDot = true;
        mqttStateTag.Set(safeChanStatus("mqtt"), UiTheme.WarningSoft, UiTheme.Warning);
        mqttStateTag.Location = new Point(560, 19);
        chanRowAdd(mqttCard, mqttStateTag, 19, 0.5);
        var mqttToggle = new ToggleSwitch();
        mqttToggle.Checked = safeChanEnabled("mqtt");
        mqttToggle.Location = new Point(innerW - 18 - 46, 23);
        mqttToggle.Size = new Size(46, 26);
        setTipAuto(mqttToggle, "远程连接（MQTT）开关：关=断开且不自动重连");
        mqttToggle.CheckedChanged += delegate
        {
            setChannelUi("mqtt", mqttToggle.Checked, mqttToggle);
        };
        chanRowAdd(mqttCard, mqttToggle, 23, 0.5);

        // ---- 私有直连（Tailscale）：状态行内按钮随状态变 ----
        var tsCard = channelRow(72, "私有直连", "Tailscale",
            "同一 Tailscale 网络里的智能体直连这台电脑，不经公网 broker。");
        var tsStatusLabel = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 470, 10, innerW - 470 - 280);
        chanRowAdd(tsCard, tsStatusLabel, 10, 0.75);
        var tsSubLabel = UiEllipsisLabel("", UiTheme.Small, UiTheme.Muted, 470, 38, innerW - 470 - 280);
        chanRowAdd(tsCard, tsSubLabel, 38, 0.9);
        var tsActionBtn = new ModernButton();
        tsActionBtn.Kind = ButtonKind.Secondary;
        tsActionBtn.Text = "打开 Tailscale";
        tsActionBtn.Location = new Point(innerW - 18 - 46 - 12 - 176, 16);
        tsActionBtn.Size = new Size(176, 40); // 英文 Open Tailscale 整词可见
        tsActionBtn.Click += delegate
        {
            if (!TailscaleInstalled())
            {
                openUrl("https://tailscale.com/download");
                return;
            }
            // 已安装：拉起托盘程序让主人登录/查看；找不到就打开官网说明。
            string[] candidates = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale-ipn.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tailscale", "tailscale-ipn.exe"),
            };
            foreach (string p in candidates)
            {
                if (File.Exists(p))
                {
                    try { Process.Start(p); return; } catch { }
                }
            }
            showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.T("没找到 Tailscale 程序，请从系统托盘或开始菜单打开它。", "Tailscale program not found; open it from the system tray or Start menu."), ToastKind.Warning);
        };
        chanRowAdd(tsCard, tsActionBtn, 16, 0.5);
        var tsToggle = channelToggle(tsCard, "tailscale");
        var tsInfo = UiLabel("用法：对方设备登录同一 Tailscale 账号，选「给远程 AI」把连接卡发给它。\r\n不经公网 broker；首次弹窗确认，之后凭令牌直连。端口 15299 只对 Tailscale 网络开放。",
            UiTheme.Body, UiTheme.SubText, 18, 84, false);
        tsInfo.Size = new Size(430, 56);
        chanRowAdd(tsCard, tsInfo, 84, 0);
        var tsDetail = UiLabel("接入方式：选「给远程 AI」，把连接卡发给对方智能体\r\n\r\n首次连接：配对码 + 本机弹窗确认\r\n\r\n之后连接：凭令牌直连，不再输码\r\n\r\n监听端口：15299，只对 Tailscale 网络开放\r\n\r\n流量路径：设备间直连，不经公网 broker\r\n\r\n关闭开关：立即断开私有直连，MQTT / 本地连接不受影响\r\n\r\n没装 Tailscale：点右上按钮打开官网下载，装好登录同一账号即可",
            UiTheme.Body, UiTheme.SubText, 18, 152, false);
        tsDetail.Size = new Size(900, 330);
        chanRowAdd(tsCard, tsDetail, 152, 0);

        // ---- 文件兼容：开关 + 风险说明 + 指令文件路径（无打开目录按钮） ----
        var fileCard = channelRow(104, "文件兼容", "指令文件",
            "老脚本兼容通道，默认关。能写指令文件目录的程序就能冒充智能体，风险较高，不用请关掉。");
        // 路径文本在说明下方整行显示（悬停看全路径），不放打开目录按钮。
        var filePathLabel = UiEllipsisLabel("", UiTheme.Small, UiTheme.Muted, 18, 76, 436);
        chanRowAdd(fileCard, filePathLabel, 76, 0.9);
        var fileStatusLabel = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 470, 26, innerW - 470 - 90);
        chanRowAdd(fileCard, fileStatusLabel, 26, 0.75);
        var fileSubLabel = UiEllipsisLabel("指令带签名校验，伪造会被拒绝。",
            UiTheme.Small, UiTheme.Muted, 470, 54, innerW - 470 - 90);
        chanRowAdd(fileCard, fileSubLabel, 54, 0.9);
        var fileDetail = UiLabel("指令文件带令牌签名校验，伪造或过期指令会被拒绝。\r\n只在其他连接方式都用不了时开启，用完关掉。",
            UiTheme.Body, UiTheme.SubText, 18, 118, false);
        fileDetail.Size = new Size(900, 56);
        chanRowAdd(fileCard, fileDetail, 118, 0);
        var fileToggle = channelToggle(fileCard, "file");
        fileToggle.Location = new Point(innerW - 18 - 46, 39);
        chanRowBaseY[3][chanRowInner[3].IndexOf(fileToggle)] = 39;

        // 私有/本地/文件卡内容紧凑排布：权重清零，不随卡高摊开
        foreach (int zi in new int[] { 0, 2, 3 })
            for (int zj = 0; zj < chanRowWeight[zi].Count; zj++)
                chanRowWeight[zi][zj] = 0;

        // 日志筛选控件前置声明：智能体卡点指令数要跳日志页筛选
        ModernComboBox logBrainCombo = null;
        var logBrainIds = new List<string>();

        // ================= 智能体页 =================
        var brainCountLabel = UiLabel("已配对智能体", UiTheme.H3, UiTheme.Text, 16, 10, true);
        agentsBody.Controls.Add(brainCountLabel);
        var addBrainBtn = new ModernButton();
        addBrainBtn.Kind = ButtonKind.Primary;
        addBrainBtn.Glyph = "\uE710";
        addBrainBtn.Text = "接入智能体";
        addBrainBtn.Location = new Point(16 + innerW - 240, 0);
        addBrainBtn.Size = new Size(240, 44);
        addBrainBtn.Click += delegate { openPairing(); };
        agentsBody.Controls.Add(addBrainBtn);
        // 列表自己滚动，外层不再套一层滚动（嵌套滚动是滚轮够不着
        // 的原因之一）；ScrollPanel 保证滚轮/PageDown 在卡片上也生效。
        agentsBody.AutoScroll = false;
        var brainScroll = new ScrollPanel();
        brainScroll.Location = new Point(16, 56);
        brainScroll.Size = new Size(innerW, ch - 66 - 56 - 10);
        brainScroll.BackColor = UiTheme.Bg;
        agentsBody.Controls.Add(brainScroll);
        var brainEmptyCard = new CardPanel();
        brainEmptyCard.Location = new Point(16, 56);
        brainEmptyCard.Size = new Size(innerW, ch - 66 - 56 - 10);
        agentsBody.Controls.Add(brainEmptyCard);
        var brainEmptyLabel = UiLabel("还没有智能体接入。点右上角「接入智能体」，把配对码或连接卡给你的智能体。",
            UiTheme.Body, UiTheme.SubText, 24, 120, false);
        brainEmptyLabel.Size = new Size(innerW - 48, 60);
        brainEmptyLabel.TextAlign = ContentAlignment.MiddleCenter;
        brainEmptyCard.Controls.Add(brainEmptyLabel);
        brainEmptyCard.BringToFront();

        string brainSignature = null;
        int lastBrainGridW = 0; // 上次建网格时的容器宽，变宽/窄重排列数
        // 智能体卡片标准化字段行：编号/状态/连接方式/最近活跃/累计指令
        // 每行「标签：值」，标签列定宽对齐，不放散句。
        var brainFieldLabels = new Dictionary<string, Label[]>();
        var brainOnlineTags = new Dictionary<string, TagLabel>();
        Action rebuildBrains = null;
        rebuildBrains = delegate
        {
            List<BrainInfo> brains = safeBrains();
            int keepScrollY = -brainScroll.AutoScrollPosition.Y;
            brainScroll.SuspendLayout();
            while (brainScroll.Controls.Count > 0)
            {
                Control old = brainScroll.Controls[0];
                brainScroll.Controls.Remove(old);
                old.Dispose();
            }
            brainFieldLabels.Clear();
            brainOnlineTags.Clear();
            brainEmptyCard.Visible = brains.Count == 0;
            brainCountLabel.Text = Lang.F("已配对智能体（{0}）", "Paired agents ({0})", brains.Count);
            // 小卡片网格：宽时一行 3 个、窄时 2 个，按容器实际宽算；
            // 预留滚动条宽度，滚动条出现时卡片不横向溢出。
            double du = layoutDpi;
            Func<int, int> U = delegate(int v)
            { return (int)Math.Round(v * du); };
            lastBrainGridW = brainScroll.ClientSize.Width;
            int gridW = Math.Max(U(560), brainScroll.ClientSize.Width -
                SystemInformation.VerticalScrollBarWidth - 2);
            int gap = U(12);
            int cols = gridW >= U(1044) ? 3 : 2;
            int cardW = (gridW - gap * (cols - 1)) / cols;
            int pad = U(16);
            int inner = cardW - pad * 2;
            string[] permKeys = new string[] { "readonly", "control", "full" };
            string[] permNames = new string[] { Lang.T("只读（只能看）", "Read-only (view only)"), Lang.T("可操作（点击打字）", "Control (click & type)"), Lang.T("全部权限", "Full access") };
            string[] allowKeys = new string[] { "local", "tailscale", "mqtt", "file" };
            string[] allowNames = new string[] { Lang.T("本地", "Local"), "Tailscale", "MQTT", Lang.T("文件", "File") };
            // 允许通道复选框自然宽（与 ModernCheckBox.NaturalWidth 同公式）：
            // 一行放得下就一行，放不下 2x2，英文整词可见不截断
            int[] checkW = new int[4];
            int checksSum = 0;
            for (int ai = 0; ai < 4; ai++)
            {
                checkW[ai] = 36 + TextRenderer.MeasureText(allowNames[ai],
                    UiTheme.Small, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding |
                    TextFormatFlags.SingleLine).Width;
                checksSum += checkW[ai];
            }
            bool checksOneRow = checksSum + U(10) * 3 <= inner;
            int checksH = checksOneRow ? U(30) : U(66);
            // 卡内纵向排布（设计坐标乘 DPI）：名称行/标准化字段行/
            // 权限/允许通道/操作按钮，卡高由此定死，网格整齐对齐
            int nameY = pad;
            int fieldsY = nameY + U(50);
            int fieldRowH = U(25);
            // 字段行不含状态（右上已有在线徽标，不重复）：编号/连接方式/
            // 最近活跃/累计指令；权限标签与下拉同行
            int fieldRows = 4;
            int permRowY = fieldsY + fieldRows * fieldRowH + U(12);
            int allowLabelY = permRowY + U(38) + U(12);
            int checksY = allowLabelY + U(24);
            int btnY = checksY + checksH + U(14);
            int btnH = U(40);
            int cardH = btnY + btnH + pad;
            int index = 0;
            foreach (BrainInfo brain in brains)
            {
                BrainInfo b = brain;
                int col = index % cols;
                int row = index / cols;
                index++;
                var card = new CardPanel();
                card.Location = new Point(col * (cardW + gap),
                    row * (cardH + gap));
                card.Size = new Size(cardW, cardH);
                brainScroll.Controls.Add(card);

                // 智能体颜色：名称前一个小圆点（不是色块条）
                var dot = new Panel();
                dot.Location = new Point(pad, nameY + U(12));
                dot.Size = new Size(U(14), U(14));
                dot.BackColor = Color.Transparent;
                Color dotColor = ParseBrainColor(b.ColorHex);
                dot.Paint += delegate(object sender, PaintEventArgs e)
                {
                    e.Graphics.SmoothingMode =
                        System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var brush = new SolidBrush(dotColor))
                        e.Graphics.FillEllipse(brush, 0, 0,
                            dot.Width - 1, dot.Height - 1);
                };
                card.Controls.Add(dot);

                var onlineTag = new TagLabel();
                onlineTag.LayoutScale = du;
                onlineTag.Height = U(34);
                onlineTag.ShowDot = true;
                onlineTag.Set(b.Online ? Lang.T("在线", "Online") : Lang.T("离线", "Offline"),
                    b.Online ? UiTheme.SuccessSoft : Color.FromArgb(240, 242, 246),
                    b.Online ? Color.FromArgb(22, 130, 84) : UiTheme.Muted);
                onlineTag.Location = new Point(cardW - pad - onlineTag.Width,
                    nameY + U(3));
                card.Controls.Add(onlineTag);
                brainOnlineTags[b.Id ?? ""] = onlineTag;

                // 名称行：平时只显示名称文本，点编辑图标/双击才变输入框，
                // 回车或失焦保存。右侧在线徽标是唯一状态表达。
                int nameX = pad + U(24);
                int nameW = Math.Max(U(90), onlineTag.Left - U(44) - nameX);
                var nameLabel = UiEllipsisLabel(b.Name ?? "", UiTheme.BodyBold,
                    UiTheme.Text, nameX, nameY + U(8), nameW);
                nameLabel.Ellipsis = true;
                setTipAuto(nameLabel, "双击改名");
                card.Controls.Add(nameLabel);
                var nameEditBtn = new ModernButton();
                nameEditBtn.Kind = ButtonKind.Ghost;
                nameEditBtn.Glyph = "";
                nameEditBtn.Location = new Point(nameX + nameW, nameY + U(2));
                nameEditBtn.Size = new Size(U(36), U(36));
                setTipAuto(nameEditBtn, "改名");
                card.Controls.Add(nameEditBtn);
                var nameBox = new InputBox();
                nameBox.Location = new Point(nameX, nameY);
                nameBox.Size = new Size(Math.Max(U(110),
                    onlineTag.Left - U(10) - nameX), U(40));
                nameBox.Text = b.Name ?? "";
                nameBox.Visible = false;
                setTipAuto(nameBox, "智能体名称，改完按回车或点别处保存");
                Action saveName = delegate
                {
                    string newName = nameBox.Text.Trim();
                    nameBox.Visible = false;
                    nameLabel.Visible = true;
                    nameEditBtn.Visible = true;
                    if (newName.Length == 0 || newName == (b.Name ?? ""))
                    { nameBox.Text = b.Name ?? ""; return; }
                    try
                    {
                        if (RenameBrain(b.Id, newName))
                            showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.F("已改名为「{0}」", "Renamed to “{0}”", newName), ToastKind.Success);
                    }
                    catch (Exception ex) { showToast(Lang.T("改名失败", "Rename failed"), ex.Message, ToastKind.Error); }
                    brainSignature = null;
                    if (refresh != null) refresh();
                };
                Action beginEditName = delegate
                {
                    nameBox.Text = b.Name ?? "";
                    nameLabel.Visible = false;
                    nameEditBtn.Visible = false;
                    nameBox.Visible = true;
                    nameBox.BringToFront();
                    nameBox.Inner.Focus();
                    nameBox.Inner.SelectAll();
                };
                nameEditBtn.Click += delegate { beginEditName(); };
                nameLabel.DoubleClick += delegate { beginEditName(); };
                nameBox.Inner.Leave += delegate { if (nameBox.Visible) saveName(); };
                nameBox.Inner.KeyDown += delegate(object sender, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Enter) { saveName(); brainScroll.Focus(); }
                    else if (e.KeyCode == Keys.Escape)
                    {
                        nameBox.Text = b.Name ?? "";
                        nameBox.Visible = false;
                        nameLabel.Visible = true;
                        nameEditBtn.Visible = true;
                        brainScroll.Focus();
                    }
                };
                card.Controls.Add(nameBox);

                // 标准化字段行：标签列定宽、值列左对齐，中英标签同步
                int fieldLabelW = Lang.IsEnglish ? U(104) : U(84);
                string[] fieldNames = new string[] {
                    Lang.T("编号：", "ID:"),
                    Lang.T("连接方式：", "Connection:"),
                    Lang.T("最近活跃：", "Last active:"),
                    Lang.T("累计指令：", "Commands:") };
                var fieldValues = new Label[fieldRows];
                for (int fi = 0; fi < fieldRows; fi++)
                {
                    int fy = fieldsY + fi * fieldRowH;
                    card.Controls.Add(UiLabel(fieldNames[fi], UiTheme.Small,
                        UiTheme.Muted, pad, fy + U(2), true));
                    var value = UiLabel("", UiTheme.Small, UiTheme.Text,
                        pad + fieldLabelW, fy + U(2), false);
                    value.Size = new Size(inner - fieldLabelW, fieldRowH);
                    value.AutoEllipsis = true;
                    card.Controls.Add(value);
                    fieldValues[fi] = value;
                }
                fieldValues[0].Text = ShortBrainId(b.Id);
                // 点指令数跳日志页并按该智能体筛选
                fieldValues[3].Cursor = Cursors.Hand;
                fieldValues[3].ForeColor = UiTheme.Info;
                setTipAuto(fieldValues[3], "查看这个智能体的日志");
                string jumpBrainId = b.Id ?? "";
                fieldValues[3].Click += delegate
                {
                    int idx = logBrainIds.IndexOf(jumpBrainId);
                    if (idx >= 0) logBrainCombo.SelectedIndex = idx + 1;
                    showPage(3);   // 日志页
                    if (refresh != null) refresh();
                };
                brainFieldLabels[b.Id ?? ""] = fieldValues;

                int permLabelW = Lang.IsEnglish ? U(104) : U(84);
                card.Controls.Add(UiLabel(Lang.T("权限：", "Permission:"), UiTheme.Small, UiTheme.Muted,
                    pad, permRowY + U(9), true));
                var permCombo = new ModernComboBox();
                permCombo.Font = UiTheme.InputFont;
                permCombo.Location = new Point(pad + permLabelW, permRowY);
                permCombo.Size = new Size(inner - permLabelW, U(38)); // 英文 Control (click & type) 整项可见
                permCombo.Items.AddRange(permNames);
                int permIndex = Array.IndexOf(permKeys, (b.Permission ?? "full").ToLowerInvariant());
                permCombo.SelectedIndex = permIndex >= 0 ? permIndex : 2;
                permCombo.SelectedIndexChanged += delegate
                {
                    if (permCombo.SelectedIndex < 0) return;
                    try { SetBrainPermission(b.Id, permKeys[permCombo.SelectedIndex]); }
                    catch (Exception ex) { showToast(Lang.T("改权限失败", "Could not change permission"), ex.Message, ToastKind.Error); }
                    brainSignature = null;
                };
                card.Controls.Add(permCombo);

                card.Controls.Add(UiLabel(Lang.T("允许通道：", "Allowed channels:"), UiTheme.LabelFont, UiTheme.SubText,
                    pad, allowLabelY, true));
                var allowChecks = new ModernCheckBox[4];
                string allowed = "," + (b.AllowedChannels ?? "") + ",";
                for (int ai = 0; ai < 4; ai++)
                {
                    var check = new ModernCheckBox();
                    check.Text = allowNames[ai];
                    check.Font = UiTheme.Small;
                    check.ForeColor = UiTheme.Text;
                    check.Height = U(30);
                    check.Width = check.NaturalWidth;
                    check.Checked = allowed.IndexOf("," + allowKeys[ai] + ",") >= 0;
                    allowChecks[ai] = check;
                    card.Controls.Add(check);
                }
                if (checksOneRow)
                {
                    int checkGap = (inner - checksSum) / 3;
                    if (checkGap > U(26)) checkGap = U(26);
                    if (checkGap < U(8)) checkGap = U(8);
                    int checkX = pad;
                    for (int ai = 0; ai < 4; ai++)
                    {
                        allowChecks[ai].Location = new Point(checkX, checksY);
                        checkX += allowChecks[ai].Width + checkGap;
                    }
                }
                else
                {
                    int colW0 = Math.Max(allowChecks[0].Width,
                        allowChecks[2].Width);
                    for (int ai = 0; ai < 4; ai++)
                    {
                        int cx = (ai % 2 == 0)
                            ? pad : pad + colW0 + U(16);
                        int cy = checksY + (ai / 2) * U(36);
                        allowChecks[ai].Location = new Point(cx, cy);
                    }
                }
                for (int ai = 0; ai < 4; ai++)
                {
                    allowChecks[ai].CheckedChanged += delegate
                    {
                        var parts = new List<string>();
                        for (int k = 0; k < 4; k++)
                            if (allowChecks[k].Checked) parts.Add(allowKeys[k]);
                        try { SetBrainAllowedChannels(b.Id, string.Join(",", parts.ToArray())); }
                        catch (Exception ex) { showToast(Lang.T("改允许通道失败", "Could not change allowed channels"), ex.Message, ToastKind.Error); }
                        brainSignature = null;
                    };
                }

                int revokeW = U(110);
                int refreshW = Math.Min(U(190), inner - revokeW - U(12));
                var refreshConnBtn = new ModernButton();
                refreshConnBtn.Kind = ButtonKind.Secondary;
                refreshConnBtn.Text = "刷新连接"; // 英文 Refresh connection
                refreshConnBtn.Location = new Point(
                    cardW - pad - revokeW - U(12) - refreshW, btnY);
                refreshConnBtn.Size = new Size(refreshW, btnH);
                setTipAuto(refreshConnBtn, "刷新后旧令牌立即失效，新令牌自动加密下发给它，不用转交连接卡");
                refreshConnBtn.Click += delegate
                {
                    confirmOverlay.ShowConfirm(Lang.T("刷新连接", "Refresh connection"),
                        Lang.F("刷新「{0}」的连接？\r\n刷新后旧令牌立即失效，不能再发指令。\r\n" +
                               "新令牌会自动加密下发给它，它下次运行时自己换新，不用你转交连接卡（名称和短编号保留）。",
                               "Refresh the connection for “{0}”?\r\nIts old token stops working " +
                               "immediately and can no longer send commands.\r\n" +
                               "The new token is sent to it encrypted automatically and adopted " +
                               "on its next run; no card to hand over (name and short id are kept).",
                               b.Name ?? ""),
                        delegate(bool yes)
                        {
                            if (!yes) return;
                            try
                            {
                                string msg = RefreshBrainConnection(b.Id) ?? "";
                                if (msg.Length > 0)
                                    showToast(Lang.T("刷新连接", "Refresh connection"), msg, ToastKind.Success);
                            }
                            catch (Exception ex) { showToast(Lang.T("刷新连接失败", "Refresh connection failed"), ex.Message, ToastKind.Error); }
                            brainSignature = null;
                            if (refresh != null) refresh();
                        });
                };
                card.Controls.Add(refreshConnBtn);

                var revokeBtn = new ModernButton();
                revokeBtn.Kind = ButtonKind.Danger;
                revokeBtn.Text = "吊销";
                revokeBtn.Location = new Point(cardW - pad - revokeW, btnY);
                revokeBtn.Size = new Size(revokeW, btnH);
                revokeBtn.Click += delegate
                {
                    confirmOverlay.ShowConfirm(Lang.T("吊销智能体", "Revoke agent"),
                        Lang.F("吊销「{0}」？\r\n它的令牌立即失效，之后要重新配对才能再连这台电脑。",
                               "Revoke “{0}”?\r\nIts token stops working immediately; it must pair again to reconnect.",
                               b.Name ?? ""),
                        delegate(bool yes)
                        {
                            if (!yes) return;
                            try
                            {
                                if (RevokeBrain(b.Id))
                                    showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.F("已吊销「{0}」", "Revoked “{0}”", b.Name ?? ""), ToastKind.Success);
                            }
                            catch (Exception ex) { showToast(Lang.T("吊销失败", "Revoke failed"), ex.Message, ToastKind.Error); }
                            brainSignature = null;
                            if (refresh != null) refresh();
                        });
                };
                card.Controls.Add(revokeBtn);

                // 卡片及内部控件上的滚轮转发给列表容器
                brainScroll.HookWheel(card);
            }
            int rows = brains.Count == 0 ? 0
                : (brains.Count + cols - 1) / cols;
            int contentH = rows == 0 ? 0
                : rows * cardH + (rows - 1) * gap + 2;
            brainScroll.AutoScrollMinSize = new Size(0, contentH);
            brainScroll.ResumeLayout(true);
            // 重建不丢滚动位置；鼠标还在列表上时把焦点还给容器，
            // 滚轮/PageDown 继续生效
            if (keepScrollY > 0)
                brainScroll.AutoScrollPosition = new Point(0, keepScrollY);
            try
            {
                if (pageAgents.Visible && brainScroll.Visible &&
                    brainScroll.ClientRectangle.Contains(
                        brainScroll.PointToClient(Cursor.Position)))
                    brainScroll.Focus();
            }
            catch { }
        };

        // ================= 日志页 =================
        var logFilterCard = new CardPanel();
        logFilterCard.Location = new Point(16, 0);
        logFilterCard.Size = new Size(innerW, 112);
        logBody.Controls.Add(logFilterCard);
        logFilterCard.Controls.Add(UiLabel("智能体", UiTheme.LabelFont, UiTheme.SubText, 22, 16, true));
        logBrainCombo = new ModernComboBox();
        logBrainCombo.Font = UiTheme.InputFont;
        logBrainCombo.Location = new Point(88, 10);
        logBrainCombo.Size = new Size(190, 38);
        regCombo(logBrainCombo, new string[] { "全部智能体" });
        logBrainCombo.SelectedIndex = 0;
        logFilterCard.Controls.Add(logBrainCombo);
        logFilterCard.Controls.Add(UiLabel("通道", UiTheme.LabelFont, UiTheme.SubText, 292, 16, true));
        var logChannelCombo = new ModernComboBox();
        logChannelCombo.Font = UiTheme.InputFont;
        logChannelCombo.Location = new Point(348, 10);
        logChannelCombo.Size = new Size(176, 38); // 英文 File compatibility 不截断
        regCombo(logChannelCombo, new string[] { "全部通道", "本地连接", "私有直连", "远程连接", "文件兼容" });
        logChannelCombo.SelectedIndex = 0;
        logFilterCard.Controls.Add(logChannelCombo);
        string[] logChannelKeys = new string[] { "", "local", "tailscale", "mqtt", "file" };
        logFilterCard.Controls.Add(UiLabel("只看失败", UiTheme.LabelFont, UiTheme.SubText, 538, 16, true));
        var logFailToggle = new ToggleSwitch();
        logFailToggle.Location = new Point(626, 16);
        logFilterCard.Controls.Add(logFailToggle);
        logFilterCard.Controls.Add(UiLabel("原始日志", UiTheme.LabelFont, UiTheme.SubText, 22, 72, true));
        var logRawToggle = new ToggleSwitch();
        logRawToggle.Location = new Point(88, 72);
        setTipAuto(logRawToggle, "看小助手原始日志文件（排障用），筛选不生效");
        logFilterCard.Controls.Add(logRawToggle);
        // 日志字号 A-/A+：实时生效、存配置 log_font_size、下次打开保持；
        // 等宽字体缩放整行，列对齐不乱。范围 9-16。
        int logFontSize = 10;
        int.TryParse(ReadConfigValue("log_font_size"), out logFontSize);
        if (logFontSize < 9 || logFontSize > 16) logFontSize = 10;
        logFilterCard.Controls.Add(UiLabel("字号", UiTheme.LabelFont, UiTheme.SubText, 690, 16, true));
        var logFontMinus = new ModernButton();
        logFontMinus.Kind = ButtonKind.Secondary;
        logFontMinus.Text = "A-";
        logFontMinus.Location = new Point(730, 10);
        logFontMinus.Size = new Size(56, 38);
        logFilterCard.Controls.Add(logFontMinus);
        var logFontLabel = UiLabel(logFontSize.ToString(), UiTheme.BodyBold, UiTheme.Text, 790, 16, false);
        logFontLabel.Size = new Size(34, 28);
        logFontLabel.TextAlign = ContentAlignment.MiddleCenter;
        logFilterCard.Controls.Add(logFontLabel);
        var logFontPlus = new ModernButton();
        logFontPlus.Kind = ButtonKind.Secondary;
        logFontPlus.Text = "A+";
        logFontPlus.Location = new Point(828, 10);
        logFontPlus.Size = new Size(56, 38);
        logFilterCard.Controls.Add(logFontPlus);
        var liveTag = new TagLabel();
        liveTag.ShowDot = true;
        liveTag.Set("实时刷新", UiTheme.SuccessSoft, Color.FromArgb(22, 130, 84));
        liveTag.Location = new Point(innerW - 22 - liveTag.Width, 10);
        logFilterCard.Controls.Add(liveTag);
        logFilterCard.Controls.Add(UiLabel("关键词", UiTheme.LabelFont, UiTheme.SubText, 150, 72, true));
        var logKeywordBox = new InputBox();
        logKeywordBox.Location = new Point(222, 64);
        logKeywordBox.Size = new Size(274, 42);
        logFilterCard.Controls.Add(logKeywordBox);
        var logExportBtn = new ModernButton();
        logExportBtn.Kind = ButtonKind.Secondary;
        logExportBtn.Glyph = "\uE8C8";
        logExportBtn.Text = "复制日志";
        logExportBtn.Location = new Point(508, 64);
        logExportBtn.Size = new Size(120, 42);
        logFilterCard.Controls.Add(logExportBtn);
        var logOpenBtn = new ModernButton();
        logOpenBtn.Kind = ButtonKind.Secondary;
        logOpenBtn.Glyph = "\uE838";
        logOpenBtn.Text = "打开日志文件";
        logOpenBtn.Location = new Point(innerW - 22 - 152, 64); // 802，右缘与卡片内边距对齐
        logOpenBtn.Size = new Size(152, 42);
        logOpenBtn.Click += delegate
        {
            try { Process.Start("notepad.exe", "\"" + LogFile + "\""); }
            catch (Exception ex) { showToast(Lang.T("打开失败", "Could not open"), ex.Message, ToastKind.Error); }
        };
        logFilterCard.Controls.Add(logOpenBtn);
        // 日志页只保留日志相关操作：筛选 / 复制（导出）/ 清空日志 /
        // 打开日志文件。清空队列在首页「当前执行指令序列」行右侧。
        var clearLogBtn = new ModernButton();
        clearLogBtn.Kind = ButtonKind.Secondary;
        clearLogBtn.Text = "清空日志";
        clearLogBtn.Glyph = "";
        clearLogBtn.GlyphGap = 2;
        clearLogBtn.Location = new Point(640, 64);
        clearLogBtn.Size = new Size(150, 42);
        setTipAuto(clearLogBtn, "清空活动记录（不删原始日志文件）");
        clearLogBtn.Click += delegate
        {
            confirmOverlay.ShowConfirm(Lang.T("清空日志", "Clear log"),
                Lang.T("清空活动记录？原始日志文件不会删除。",
                       "Clear the activity records? The raw log file is kept."),
                delegate(bool yes)
                {
                    if (!yes) return;
                    ClearActivity();
                    if (refresh != null) refresh();
                });
        };
        logFilterCard.Controls.Add(clearLogBtn);

        var logConsole = new LogConsole();
        logConsole.SetFontSize(logFontSize);
        Action<int> applyLogFont = delegate(int size)
        {
            if (size < 9) size = 9;
            if (size > 16) size = 16;
            logFontSize = size;
            logFontLabel.Text = size.ToString();
            logConsole.SetFontSize(size);          // 实时生效
            WriteConfigValue("log_font_size", size.ToString());   // 保存配置
        };
        logFontMinus.Click += delegate { applyLogFont(logFontSize - 1); };
        logFontPlus.Click += delegate { applyLogFont(logFontSize + 1); };
        logConsole.Location = new Point(16, 122);
        logConsole.Size = new Size(innerW, ch - 66 - 122 - 10);
        logBody.Controls.Add(logConsole);
        string logShownText = "";
        logExportBtn.Click += delegate { copyToClipboard(logShownText, Lang.T("已复制当前日志", "Current log copied")); };

        Action refreshLog = delegate
        {
            try
            {
                string text;
                if (logRawToggle.Checked)
                {
                    if (File.Exists(LogFile))
                    {
                        var fi = new FileInfo(LogFile);
                        if (!logKnown || fi.Length != logLength || fi.LastWriteTimeUtc != logStamp)
                        {
                            string all;
                            if (TryReadStableText(LogFile, out all))
                            {
                                text = all.Length > 6000 ? all.Substring(all.Length - 6000) : all;
                                logLength = fi.Length;
                                logStamp = fi.LastWriteTimeUtc;
                                logKnown = true;
                                logShownText = text;
                                logConsole.SetLog(text);
                            }
                        }
                    }
                    else if (logKnown)
                    {
                        logShownText = "";
                        logConsole.SetLog("");
                        logLength = -1;
                        logStamp = DateTime.MinValue;
                        logKnown = false;
                    }
                    return;
                }
                string brainId = logBrainCombo.SelectedIndex > 0 && logBrainCombo.SelectedIndex - 1 < logBrainIds.Count
                    ? logBrainIds[logBrainCombo.SelectedIndex - 1] : "";
                string channel = logChannelCombo.SelectedIndex >= 0
                    ? logChannelKeys[logChannelCombo.SelectedIndex] : "";
                List<string> lines = FilteredLog(brainId, channel, logFailToggle.Checked, logKeywordBox.Text.Trim());
                text = lines == null || lines.Count == 0
                    ? Lang.T("（暂无符合条件的日志）", "(No log entries match the filters)")
                    : string.Join("\r\n", lines.ToArray());
                if (text != logShownText)
                {
                    logShownText = text;
                    logConsole.SetLog(text);
                }
            }
            catch { }
        };
        logBrainCombo.SelectedIndexChanged += delegate { refreshLog(); };
        logChannelCombo.SelectedIndexChanged += delegate { refreshLog(); };
        logFailToggle.CheckedChanged += delegate { refreshLog(); };
        logRawToggle.CheckedChanged += delegate { logKnown = false; refreshLog(); };

        // ================= 设置页 =================
        addHeader(pageSettings, "设置", "Settings",
            "小助手的启动、更新、语言与版本信息。",
            "Startup, updates, language, and version information.");

        var startupCard = new CardPanel();
        startupCard.Location = new Point(16, 68);
        startupCard.Size = new Size(innerW, 96);
        pageSettings.Controls.Add(startupCard);
        startupCard.Controls.Add(UiLabel("开机自启", UiTheme.H3, UiTheme.Text, 22, 16, true));
        startupCard.Controls.Add(UiLabel("登录 Windows 后自动在后台运行（不弹出主窗口）。", UiTheme.Small, UiTheme.SubText, 22, 48, true));
        var setAutostartToggle = new ToggleSwitch();
        setAutostartToggle.Location = new Point(innerW - 22 - 46, 34);
        setAutostartToggle.Checked = AutostartCache;
        setAutostartToggle.CheckedChanged += delegate
        {
            AutostartGen++;
            bool turnOn = setAutostartToggle.Checked;
            AutostartCache = turnOn;
            var th = new Thread(new ThreadStart(delegate { SetAutostart(turnOn); RefreshAutostartCache(); }));
            th.IsBackground = true;
            th.Start();
        };
        startupCard.Controls.Add(setAutostartToggle);

        var updateCard = new CardPanel();
        updateCard.Location = new Point(16, 176);
        updateCard.Size = new Size(innerW, 164);
        pageSettings.Controls.Add(updateCard);
        updateCard.Controls.Add(UiLabel("自动更新", UiTheme.H3, UiTheme.Text, 22, 16, true));
        updateCard.Controls.Add(UiLabel("启动时与每 6 小时检查 GitHub 新版本，发现新版自动下载并重启。", UiTheme.Small, UiTheme.SubText, 22, 48, true));
        var setAutoUpdateToggle = new ToggleSwitch();
        setAutoUpdateToggle.Location = new Point(innerW - 22 - 46, 30);
        setAutoUpdateToggle.Checked = AutoUpdateEnabled();
        setAutoUpdateToggle.CheckedChanged += delegate
        {
            SetAutoUpdate(setAutoUpdateToggle.Checked);
            if (refresh != null) refresh();
        };
        updateCard.Controls.Add(setAutoUpdateToggle);
        var updateDivider = new Panel();
        updateDivider.BackColor = UiTheme.Border;
        updateDivider.Location = new Point(22, 82);
        updateDivider.Size = new Size(innerW - 44, 1);
        updateCard.Controls.Add(updateDivider);
        updateCard.Controls.Add(UiLabel("检查更新", UiTheme.BodyBold, UiTheme.Text, 22, 102, true));
        var lblUpdateState = UiLabel("", UiTheme.Small, UiTheme.SubText, 22, 130, true);
        updateCard.Controls.Add(lblUpdateState);
        var checkBtn = new ModernButton();
        checkBtn.Kind = ButtonKind.Primary;
        checkBtn.Glyph = "\uE895";
        checkBtn.Text = "检查更新";
        checkBtn.Location = new Point(innerW - 22 - 196, 104);
        checkBtn.Size = new Size(196, 38); // 英文 Check for updates + 图标整词可见
        checkBtn.Click += delegate { CheckForUpdate(true); };
        updateCard.Controls.Add(checkBtn);

        // 安装与数据目录只在设置页展示、各自带「打开目录」按钮，其他页面不放：
        // 安装目录 = exe 所在目录（Application.ExecutablePath 的目录），
        // 数据目录 = AppDir（正式版 %LOCALAPPDATA%\MuseHelper，测试实例为其 datadir）。
        // 两者是两个独立来源，不互相冒充；正式版自安装后 exe 就在 AppDir 里，两行相同是正常的。
        var dataCard = new CardPanel();
        dataCard.Location = new Point(16, 352);
        dataCard.Size = new Size(innerW, 142);
        pageSettings.Controls.Add(dataCard);
        var dataTitle = UiLabel("安装与数据", UiTheme.H3, UiTheme.Text, 22, 16, true);
        dataCard.Controls.Add(dataTitle);
        addTipAfter(dataCard, "配置与日志都保存在此目录；EMQX Platform API Key/Secret 只写入本机配置，不写日志。", dataTitle);
        Action<string, string, int> dirRow = delegate(string label, string dirPath, int y)
        {
            dataCard.Controls.Add(UiLabel(label, UiTheme.LabelFont, UiTheme.Muted, 22, y + 4, true));
            // 标签列留到 150：英文 Install folder / Data folder 不压路径
            var pathLabel = UiEllipsisLabel(dirPath, UiTheme.Body, UiTheme.Text, 150, y, innerW - 150 - 176);
            makeLink(pathLabel, "点击打开文件夹", delegate { openFolder(dirPath); });
            dataCard.Controls.Add(pathLabel);
            var openBtn = new ModernButton();
            openBtn.Kind = ButtonKind.Secondary;
            openBtn.Glyph = "\uE838";
            openBtn.Text = "打开目录";
            openBtn.Location = new Point(innerW - 22 - 150, y - 6);
            openBtn.Size = new Size(150, 36); // 英文 Open folder 不截断
            openBtn.Click += delegate { openFolder(dirPath); };
            dataCard.Controls.Add(openBtn);
        };
        dirRow("安装目录", Path.GetDirectoryName(Application.ExecutablePath), 54);
        dirRow("数据目录", AppDir, 100);

        // 用途标签：顶部栏和连接卡里用它区分这台电脑（如「家里机」「公司机」）
        var labelCard = new CardPanel();
        labelCard.Location = new Point(16, 506);
        labelCard.Size = new Size(innerW, 96);
        pageSettings.Controls.Add(labelCard);
        labelCard.Controls.Add(UiLabel("用途标签", UiTheme.H3, UiTheme.Text, 22, 16, true));
        var labelDesc = UiLabel("给这台电脑起个名字，顶部栏会显示「标签 · 主机名」，多台电脑时一眼分清。",
            UiTheme.Small, UiTheme.SubText, 22, 48, false);
        labelDesc.Size = new Size(516, 38); // 英文更长，限宽换行不压输入框
        labelCard.Controls.Add(labelDesc);
        var machineLabelBox = new InputBox();
        machineLabelBox.Location = new Point(innerW - 22 - 150 - 12 - 260, 28);
        machineLabelBox.Size = new Size(260, 42);
        machineLabelBox.Text = ReadConfigValue("machinelabel") ?? "";
        labelCard.Controls.Add(machineLabelBox);
        var machineLabelSaveBtn = new ModernButton();
        machineLabelSaveBtn.Kind = ButtonKind.Primary;
        machineLabelSaveBtn.Text = "保存标签";
        machineLabelSaveBtn.Location = new Point(innerW - 22 - 150, 28);
        machineLabelSaveBtn.Size = new Size(150, 42);
        machineLabelSaveBtn.Click += delegate
        {
            WriteConfigValue("machinelabel", machineLabelBox.Text.Trim());
            showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.T("用途标签已保存：", "Purpose label saved: ") + MachineIdentityText(), ToastKind.Success);
            if (refresh != null) refresh();
        };
        labelCard.Controls.Add(machineLabelSaveBtn);

        // 语言：auto 跟随系统（中文系统中文、其余英文），切换即时生效。
        var languageCard = new CardPanel();
        languageCard.Location = new Point(16, 614);
        languageCard.Size = new Size(innerW, 96);
        pageSettings.Controls.Add(languageCard);
        languageCard.Controls.Add(UiLabel("语言", UiTheme.H3, UiTheme.Text, 22, 16, true));
        languageCard.Controls.Add(UiLabel("界面语言，切换立即生效，不用重启。",
            UiTheme.Small, UiTheme.SubText, 22, 48, true));
        var languageCombo = new ModernComboBox();
        languageCombo.Font = UiTheme.InputFont;
        languageCombo.Location = new Point(innerW - 22 - 260, 28);
        languageCombo.Size = new Size(260, 42);
        languageCombo.Items.AddRange(new string[]
            { "跟随系统 · Auto", "中文", "English" });
        languageCombo.SelectedIndex =
            Lang.Mode == "zh" ? 1 : (Lang.Mode == "en" ? 2 : 0);
        languageCombo.SelectedIndexChanged += delegate
        {
            string mode = languageCombo.SelectedIndex == 1 ? "zh"
                        : languageCombo.SelectedIndex == 2 ? "en" : "auto";
            WriteConfigValue("language", mode);
            Lang.SetMode(mode); // Changed 订阅方刷新全部已打开页面
        };
        languageCard.Controls.Add(languageCombo);

        if (IsTestMode)
        {
            // 测试实例不自启、不自动更新：开关禁用并说明，免得误以为改了正式版设置。
            setAutostartToggle.Enabled = false;
            setAutoUpdateToggle.Enabled = false;
            setTipAuto(setAutostartToggle, "测试模式不设置开机自启");
            setTipAuto(setAutoUpdateToggle, "测试模式不自动更新");
        }

        // ================= 通道页 · 远程连接 MQTT 配置区 =================
        // 只在「远程连接 MQTT」标签页出现：预设栏（公共免费/EMQX
        // Cloud/自定义 + 复制连接卡）+ 对应表单面板（字段/测试连接/
        // 保存/随机生成）。状态胶囊与开关在同页状态行上，这里不重复。
        // 位置与弹性高度由 layoutChannels 按当前标签页排。
        MqttConfig cfg = LoadOrCreateMqttConfig();
        Action testMqtt = null; // 表单字段建好后赋值，测试按钮共用

        var channelCard = new CardPanel();
        channelCard.Location = new Point(16, 168);
        channelCard.Size = new Size(innerW, 52);
        channelsBody.Controls.Add(channelCard);
        var publicBtn = new ModernButton();
        publicBtn.Text = "公共免费";
        publicBtn.Glyph = "\uE774";
        publicBtn.GlyphGap = 2;
        publicBtn.Location = new Point(18, 7);
        publicBtn.Size = new Size(140, 38); // 英文 Public (free)
        channelCard.Controls.Add(publicBtn);
        var emqxBtn = new ModernButton();
        emqxBtn.Text = "EMQX Cloud";
        emqxBtn.Glyph = "\uE753";
        emqxBtn.GlyphGap = 2;
        emqxBtn.Location = new Point(166, 7);
        emqxBtn.Size = new Size(152, 38);
        channelCard.Controls.Add(emqxBtn);
        var customBtn = new ModernButton();
        customBtn.Text = "自定义";
        customBtn.Glyph = "\uE713";
        customBtn.GlyphGap = 2;
        customBtn.Location = new Point(326, 7);
        customBtn.Size = new Size(116, 38); // 英文 Custom
        channelCard.Controls.Add(customBtn);
        var presetHint = UiLabel("预设三选一：公共免费开箱即用，EMQX 用自己的部署，自定义填任意 broker。",
            UiTheme.Small, UiTheme.Muted, 458, 8, false);
        presetHint.Size = new Size(innerW - 458 - 24, 36); // 中英都两行内
        channelCard.Controls.Add(presetHint);
        // ---------- 公共 broker 面板（紧凑表单：三行字段铺满卡宽） ----------
        var pubLabelFont = UiTheme.LabelFont;
        var pubDescFont = UiTheme.DescFont;
        var pubInputFont = UiTheme.InputFont;
        var pubBtnFont = UiTheme.ButtonFont;
        var publicPanel = new Panel();
        publicPanel.Location = new Point(0, 226);
        publicPanel.Size = new Size(contentW, 324);
        publicPanel.BackColor = UiTheme.Bg;
        channelsBody.Controls.Add(publicPanel);

        var cardConn = new CardPanel();
        cardConn.Location = new Point(16, 0);
        cardConn.Size = new Size(innerW, 276);
        publicPanel.Controls.Add(cardConn);
        var connTitle = UiLabel("Broker 连接", UiTheme.H2, UiTheme.Text, 18, 12, true);
        cardConn.Controls.Add(connTitle);
        var connTip = addTipAfter(cardConn, "配置文件：%LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json。\r\n更换主题或密钥后旧配置立即失效，智能体需重新读取配置。", connTitle);
        var pubDesc = UiLabel("公共MQTT连接信息。", pubDescFont, UiTheme.SubText, 176, 16, false);
        pubDesc.Size = new Size(innerW - 176 - 18, 24); // 与标题同行，不单独占一排高度
        cardConn.Controls.Add(pubDesc);
        setTipAuto(pubDesc, "公共MQTT连接信息。主题前缀和密钥用于加密签名，智能体读取配置文件后才能发指令；更换后旧配置立即失效。");
        Func<string, int, int, Label> fieldLabel = delegate(string text, int x, int y)
        {
            var l = UiLabel(text, pubLabelFont, UiTheme.SubText, x, y, true);
            cardConn.Controls.Add(l);
            return l;
        };

        var pubBrokerLabel = fieldLabel("Broker 地址", 18, 46);
        var pubBrokerBox = new InputBox();
        pubBrokerBox.Location = new Point(18, 68);
        pubBrokerBox.Size = new Size(430, 42);
        pubBrokerBox.Inner.Font = pubInputFont;
        pubBrokerBox.Text = cfg.PublicBroker;
        cardConn.Controls.Add(pubBrokerBox);

        var pubPortLabel = fieldLabel("端口", 472, 46);
        var pubPortBox = new InputBox();
        pubPortBox.Location = new Point(472, 68);
        pubPortBox.Size = new Size(100, 42);
        pubPortBox.Inner.Font = pubInputFont;
        pubPortBox.Text = cfg.PublicPort.ToString();
        cardConn.Controls.Add(pubPortBox);

        var pubTlsLabel = fieldLabel("TLS 加密", 590, 46);
        var pubTlsToggle = new ToggleSwitch();
        pubTlsToggle.Location = new Point(590, 76);
        pubTlsToggle.Checked = cfg.PublicTls;
        cardConn.Controls.Add(pubTlsToggle);

        var pubUserLabel = fieldLabel("用户名", 18, 122);
        var pubUserBox = new InputBox();
        pubUserBox.Location = new Point(18, 144);
        pubUserBox.Size = new Size(310, 42);
        pubUserBox.Inner.Font = pubInputFont;
        pubUserBox.Text = cfg.PublicUsername;
        cardConn.Controls.Add(pubUserBox);

        var pubPassLabel = fieldLabel("密码", 352, 122);
        var pubPassBox = new InputBox();
        pubPassBox.Location = new Point(352, 144);
        pubPassBox.Size = new Size(310, 42);
        pubPassBox.Inner.Font = pubInputFont;
        pubPassBox.Text = cfg.PublicPassword;
        pubPassBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubPassBox);

        var pubTopicLabel = fieldLabel("主题前缀", 18, 198);
        var pubTopicBox = new InputBox();
        pubTopicBox.Location = new Point(18, 220);
        pubTopicBox.Size = new Size(310, 42);
        pubTopicBox.Inner.Font = pubInputFont;
        pubTopicBox.Text = cfg.Topic;
        cardConn.Controls.Add(pubTopicBox);

        var pubKeyLabel = fieldLabel("密钥", 352, 198);
        var pubKeyBox = new InputBox();
        pubKeyBox.Location = new Point(352, 220);
        pubKeyBox.Size = new Size(310, 42);
        pubKeyBox.Inner.Font = pubInputFont;
        pubKeyBox.Text = cfg.Key;
        pubKeyBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubKeyBox);

        var pubSaveBtn = new ModernButton();
        pubSaveBtn.Kind = ButtonKind.Primary;
        pubSaveBtn.Glyph = "\uE74E";
        pubSaveBtn.Text = "保存并重连";
        pubSaveBtn.Font = pubBtnFont;
        pubSaveBtn.Location = new Point(16, 286);
        pubSaveBtn.Size = new Size(180, 38);
        publicPanel.Controls.Add(pubSaveBtn);

        var pubRegenBtn = new ModernButton();
        pubRegenBtn.Kind = ButtonKind.Secondary;
        pubRegenBtn.Glyph = "\uE72C";
        pubRegenBtn.Text = "随机生成主题和密钥";
        pubRegenBtn.Font = pubBtnFont;
        pubRegenBtn.Location = new Point(392, 286);
        pubRegenBtn.Size = new Size(264, 38);
        publicPanel.Controls.Add(pubRegenBtn);
        var pubDirtyLabel = UiLabel("有未保存的修改", UiTheme.SmallBold, UiTheme.Warning, 668, 296, true);
        pubDirtyLabel.Visible = false;
        publicPanel.Controls.Add(pubDirtyLabel);
        var pubTestBtn = new ModernButton();
        pubTestBtn.Kind = ButtonKind.Secondary;
        pubTestBtn.Glyph = "\uE9D9";
        pubTestBtn.Text = "测试连接";
        pubTestBtn.Font = pubBtnFont;
        pubTestBtn.Location = new Point(208, 286);
        pubTestBtn.Size = new Size(172, 38); // 英文 Test connection
        pubTestBtn.Click += delegate { if (testMqtt != null) testMqtt(); };
        publicPanel.Controls.Add(pubTestBtn);
        var pubTestLabel = UiEllipsisLabel("", UiTheme.Small, UiTheme.SubText, 790, 296, innerW - 790);
        publicPanel.Controls.Add(pubTestLabel);

        // ---------- EMQX Cloud 面板 ----------
        // 子菜单拆分：平台配置 / 部署连接 两页签，紧凑表单与公共面板同规格。
        var emqxPanel = new Panel();
        emqxPanel.Location = new Point(0, 226);
        emqxPanel.Size = new Size(contentW, 370);
        emqxPanel.BackColor = UiTheme.Bg;
        emqxPanel.Visible = false;
        channelsBody.Controls.Add(emqxPanel);

        var emqxLabelFont = UiTheme.LabelFont;
        var emqxDescFont = UiTheme.DescFont;
        var emqxInputFont = UiTheme.InputFont;
        var emqxBtnFont = UiTheme.ButtonFont;
        // 默认落页：已配置部署（有 Broker 地址）落「部署连接」，未配置落「平台配置」。
        string emqxTab = (cfg.EmqxBroker != null && cfg.EmqxBroker.Trim().Length > 0) ? "conn" : "platform";
        Action emqxTabUi = null;
        var emqxPlatformTabBtn = new ModernButton();
        emqxPlatformTabBtn.Text = "平台配置";
        emqxPlatformTabBtn.Glyph = "\uE753";
        emqxPlatformTabBtn.Font = emqxBtnFont;
        emqxPlatformTabBtn.Location = new Point(16, 0);
        emqxPlatformTabBtn.Size = new Size(196, 38);
        emqxPanel.Controls.Add(emqxPlatformTabBtn);
        var emqxConnTabBtn = new ModernButton();
        emqxConnTabBtn.Text = "部署连接";
        emqxConnTabBtn.Glyph = "\uE774";
        emqxConnTabBtn.Font = emqxBtnFont;
        emqxConnTabBtn.Location = new Point(224, 0);
        emqxConnTabBtn.Size = new Size(196, 38);
        emqxPanel.Controls.Add(emqxConnTabBtn);
        emqxPlatformTabBtn.Click += delegate { emqxTab = "platform"; if (emqxTabUi != null) emqxTabUi(); };
        emqxConnTabBtn.Click += delegate { emqxTab = "conn"; if (emqxTabUi != null) emqxTabUi(); };

        var emqxCard = new CardPanel();
        emqxCard.Location = new Point(16, 46);
        emqxCard.Size = new Size(innerW, 328);
        emqxPanel.Controls.Add(emqxCard);
        var emqxTitle = UiLabel("EMQX Cloud Platform API", UiTheme.H2, UiTheme.Text, 18, 12, true);
        emqxCard.Controls.Add(emqxTitle);
        var emqxTip = addTipAfter(emqxCard, "在 EMQX Cloud 控制台 → Settings → Platform API Key 创建（需 Deployment 管理权限）。\r\n国际站与国内站域名不同，填错区域 Key 会验证失败；Key/Secret 只存本机配置，不写日志。\r\n点击「一键创建并启用」会自动复用已有 Serverless 部署，没有则新建（新建前会弹确认；建议先在控制台把消费限额设为 0）。", emqxTitle);

        var emqxPlatformDesc = UiLabel("填写 EMQX Cloud Platform API 凭据。", emqxDescFont, UiTheme.SubText, 330, 16, false);
        emqxPlatformDesc.Size = new Size(innerW - 330 - 18, 24);
        emqxCard.Controls.Add(emqxPlatformDesc);
        setTipAuto(emqxPlatformDesc, "填 EMQX Cloud 的 Platform API 凭据，一键复用或创建 Serverless 部署。Key/Secret 只存本机配置，不写日志。");
        var apiBaseLabel = UiLabel("API 基础地址", emqxLabelFont, UiTheme.SubText, 18, 46, true);
        emqxCard.Controls.Add(apiBaseLabel);
        var apiBaseBox = new InputBox();
        apiBaseBox.Location = new Point(18, 68);
        apiBaseBox.Size = new Size(innerW - 36, 42);
        apiBaseBox.Inner.Font = emqxInputFont;
        apiBaseBox.Text = EmqxNormalizeBase(cfg.EmqxApiBase);
        emqxCard.Controls.Add(apiBaseBox);

        var apiKeyLabel = UiLabel("Platform API Key", emqxLabelFont, UiTheme.SubText, 18, 122, true);
        emqxCard.Controls.Add(apiKeyLabel);
        var apiKeyBox = new InputBox();
        apiKeyBox.Location = new Point(18, 144);
        apiKeyBox.Size = new Size(310, 42);
        apiKeyBox.Inner.Font = emqxInputFont;
        apiKeyBox.Text = cfg.EmqxApiKey;
        apiKeyBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiKeyBox);

        var apiSecretLabel = UiLabel("API Secret", emqxLabelFont, UiTheme.SubText, 352, 122, true);
        emqxCard.Controls.Add(apiSecretLabel);
        var apiSecretBox = new InputBox();
        apiSecretBox.Location = new Point(352, 144);
        apiSecretBox.Size = new Size(310, 42);
        apiSecretBox.Inner.Font = emqxInputFont;
        apiSecretBox.Text = cfg.EmqxApiSecret;
        apiSecretBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiSecretBox);

        var platformLabel = UiLabel("云平台（新建部署时用）", emqxLabelFont, UiTheme.SubText, 18, 198, true);
        emqxCard.Controls.Add(platformLabel);
        var platformBox = new InputBox();
        platformBox.Location = new Point(18, 220);
        platformBox.Size = new Size(310, 42);
        platformBox.Inner.Font = emqxInputFont;
        platformBox.Text = cfg.EmqxPlatform;
        emqxCard.Controls.Add(platformBox);
        var regionLabel = UiLabel("区域（新建部署时用）", emqxLabelFont, UiTheme.SubText, 352, 198, true);
        emqxCard.Controls.Add(regionLabel);
        var regionBox = new InputBox();
        regionBox.Location = new Point(352, 220);
        regionBox.Size = new Size(310, 42);
        regionBox.Inner.Font = emqxInputFont;
        regionBox.Text = cfg.EmqxRegion;
        emqxCard.Controls.Add(regionBox);
        var platformTip = addTipAfter(emqxCard, "国际站默认 aws / us-east-1。国内站（cloud.emqx.com）的平台与区域取值请照控制台已有部署的 platform / region 填写，填错创建会报错；已有部署时这两个值不参与连接。", platformLabel);

        var createBtn = new ModernButton();
        createBtn.Kind = ButtonKind.Primary;
        createBtn.Glyph = "\uE753";
        createBtn.Text = "一键创建并启用";
        createBtn.Font = emqxBtnFont;
        createBtn.Location = new Point(18, 272);
        createBtn.Size = new Size(252, 40);
        emqxCard.Controls.Add(createBtn);
        // 状态文字放按钮右边同一行、垂直居中；宽度留足，长提示自动换行不被裁
        var emqxStatusLabel = UiLabel("尚未执行", emqxDescFont, UiTheme.SubText, 286, 272, false);
        emqxStatusLabel.Size = new Size(innerW - 286 - 18, 40);
        emqxStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
        emqxCard.Controls.Add(emqxStatusLabel);

        var emqxConnCard = new CardPanel();
        emqxConnCard.Location = new Point(16, 46);
        emqxConnCard.Size = new Size(innerW, 276);
        emqxPanel.Controls.Add(emqxConnCard);
        var emqxConnTitle = UiLabel("部署连接信息", UiTheme.H2, UiTheme.Text, 18, 12, true);
        emqxConnCard.Controls.Add(emqxConnTitle);
        var emqxConnTip = addTipAfter(emqxConnCard, "EMQX Serverless 不支持通过 Platform API 创建 MQTT 账号：请到控制台 → 访问控制 → 认证，添加该部署的 MQTT 用户名/密码后填到上面，再点「保存并重连」。\r\nBroker 地址请填域名不要填 IP：TLS 证书按域名校验（SNI），填 IP 会握手失败。status 回执里 mqtt=connected 即成功；长期无连接部署可能被系统暂停，连接失败时可在远程连接 MQTT 页看到状态，也可一键切回公共MQTT。", emqxConnTitle);
        var emqxConnDesc = UiLabel("填写部署的 Broker 连接信息。", emqxDescFont, UiTheme.SubText, 196, 16, false);
        emqxConnDesc.Size = new Size(innerW - 196 - 18, 24);
        emqxConnCard.Controls.Add(emqxConnDesc);
        setTipAuto(emqxConnDesc, "部署的 Broker 连接信息。Broker 地址填域名不要填 IP，TLS 证书按域名校验。用户名/密码在 EMQX 控制台「访问控制 → 认证」里添加。");
        Func<string, int, int, Label> emqxFieldLabel = delegate(string text, int x, int y)
        {
            var l = UiLabel(text, emqxLabelFont, UiTheme.SubText, x, y, true);
            emqxConnCard.Controls.Add(l);
            return l;
        };

        var emqxBrokerLabel = emqxFieldLabel("Broker 地址", 18, 46);
        var emqxBrokerBox = new InputBox();
        emqxBrokerBox.Location = new Point(18, 68);
        emqxBrokerBox.Size = new Size(430, 42);
        emqxBrokerBox.Inner.Font = emqxInputFont;
        emqxBrokerBox.Text = cfg.EmqxBroker;
        emqxConnCard.Controls.Add(emqxBrokerBox);

        var emqxPortLabel = emqxFieldLabel("端口", 472, 46);
        var emqxPortBox = new InputBox();
        emqxPortBox.Location = new Point(472, 68);
        emqxPortBox.Size = new Size(100, 42);
        emqxPortBox.Inner.Font = emqxInputFont;
        emqxPortBox.Text = cfg.EmqxPort.ToString();
        emqxConnCard.Controls.Add(emqxPortBox);

        var emqxTlsLabel = emqxFieldLabel("TLS 加密", 590, 46);
        var emqxTlsToggle = new ToggleSwitch();
        emqxTlsToggle.Location = new Point(590, 76);
        emqxTlsToggle.Checked = cfg.EmqxTls;
        emqxConnCard.Controls.Add(emqxTlsToggle);

        var emqxUserLabel = emqxFieldLabel("用户名", 18, 122);
        var emqxUserBox = new InputBox();
        emqxUserBox.Location = new Point(18, 144);
        emqxUserBox.Size = new Size(310, 42);
        emqxUserBox.Inner.Font = emqxInputFont;
        emqxUserBox.Text = cfg.EmqxUsername;
        emqxConnCard.Controls.Add(emqxUserBox);

        var emqxPassLabel = emqxFieldLabel("密码", 352, 122);
        var emqxPassBox = new InputBox();
        emqxPassBox.Location = new Point(352, 144);
        emqxPassBox.Size = new Size(310, 42);
        emqxPassBox.Inner.Font = emqxInputFont;
        emqxPassBox.Text = cfg.EmqxPassword;
        emqxPassBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxPassBox);

        var emqxTopicLabel = emqxFieldLabel("主题前缀", 18, 198);
        var emqxTopicBox = new InputBox();
        emqxTopicBox.Location = new Point(18, 220);
        emqxTopicBox.Size = new Size(310, 42);
        emqxTopicBox.Inner.Font = emqxInputFont;
        emqxTopicBox.Text = cfg.Topic;
        emqxConnCard.Controls.Add(emqxTopicBox);

        var emqxKeyLabel = emqxFieldLabel("密钥", 352, 198);
        var emqxKeyBox = new InputBox();
        emqxKeyBox.Location = new Point(352, 220);
        emqxKeyBox.Size = new Size(310, 42);
        emqxKeyBox.Inner.Font = emqxInputFont;
        emqxKeyBox.Text = cfg.Key;
        emqxKeyBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxKeyBox);

        var emqxSaveBtn = new ModernButton();
        emqxSaveBtn.Kind = ButtonKind.Primary;
        emqxSaveBtn.Glyph = "\uE74E";
        emqxSaveBtn.Text = "保存并重连";
        emqxSaveBtn.Font = emqxBtnFont;
        emqxSaveBtn.Location = new Point(16, 332);
        emqxSaveBtn.Size = new Size(180, 38);
        emqxPanel.Controls.Add(emqxSaveBtn);

        var emqxRegenBtn = new ModernButton();
        emqxRegenBtn.Kind = ButtonKind.Secondary;
        emqxRegenBtn.Glyph = "\uE72C";
        emqxRegenBtn.Text = "随机生成主题和密钥";
        emqxRegenBtn.Font = emqxBtnFont;
        emqxRegenBtn.Location = new Point(392, 332);
        emqxRegenBtn.Size = new Size(264, 38);
        emqxPanel.Controls.Add(emqxRegenBtn);
        var emqxDirtyLabel = UiLabel("有未保存的修改", UiTheme.SmallBold, UiTheme.Warning, 668, 342, true);
        emqxDirtyLabel.Visible = false;
        emqxPanel.Controls.Add(emqxDirtyLabel);
        var emqxTestBtn = new ModernButton();
        emqxTestBtn.Kind = ButtonKind.Secondary;
        emqxTestBtn.Glyph = "\uE9D9";
        emqxTestBtn.Text = "测试连接";
        emqxTestBtn.Font = emqxBtnFont;
        emqxTestBtn.Location = new Point(208, 332);
        emqxTestBtn.Size = new Size(172, 38);
        emqxTestBtn.Click += delegate { if (testMqtt != null) testMqtt(); };
        emqxPanel.Controls.Add(emqxTestBtn);
        var emqxTestLabel = UiEllipsisLabel("", UiTheme.Small, UiTheme.SubText, 790, 342, innerW - 790);
        emqxPanel.Controls.Add(emqxTestLabel);

        Action markPublicDirty = delegate { pubDirtyLabel.Visible = true; };
        Action markEmqxDirty = delegate { emqxDirtyLabel.Visible = true; };
        pubBrokerBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubPortBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubUserBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubPassBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubTopicBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubKeyBox.Inner.TextChanged += delegate { markPublicDirty(); };
        pubTlsToggle.CheckedChanged += delegate { markPublicDirty(); };
        apiBaseBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        apiKeyBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        apiSecretBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        platformBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        regionBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxBrokerBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxPortBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxUserBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxPassBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxTopicBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxKeyBox.Inner.TextChanged += delegate { markEmqxDirty(); };
        emqxTlsToggle.CheckedChanged += delegate { markEmqxDirty(); };

        // 子页切换只显隐，不丢已填内容；保存按钮只在部署连接子页出现。
        emqxTabUi = delegate
        {
            emqxCard.Visible = emqxTab == "platform";
            emqxConnCard.Visible = emqxTab == "conn";
            emqxSaveBtn.Visible = emqxTab == "conn";
            emqxRegenBtn.Visible = emqxTab == "conn";
            emqxTestBtn.Visible = emqxTab == "conn";
            emqxTestLabel.Visible = emqxTab == "conn";
            emqxPlatformTabBtn.Kind = emqxTab == "platform" ? ButtonKind.Primary : ButtonKind.Secondary;
            emqxConnTabBtn.Kind = emqxTab == "conn" ? ButtonKind.Primary : ButtonKind.Secondary;
            emqxPlatformTabBtn.Invalidate();
            emqxConnTabBtn.Invalidate();
        };

        // TLS 开关切换时端口跟随：当前是默认端口才切（1883<->8883），手填的非默认端口不覆盖。
        Action<ToggleSwitch, InputBox> wireTlsPort = delegate(ToggleSwitch toggle, InputBox portBox)
        {
            toggle.CheckedChanged += delegate
            {
                string p = portBox.Text.Trim();
                if (toggle.Checked && p == "1883") portBox.Text = "8883";
                else if (!toggle.Checked && p == "8883") portBox.Text = "1883";
            };
        };
        wireTlsPort(pubTlsToggle, pubPortBox);
        wireTlsPort(emqxTlsToggle, emqxPortBox);

        string selectedChannel = cfg.Channel == "emqx" ? "emqx" : "public";
        // 预设：public=公共免费（broker.emqx.io，字段锁定，只改 topic/密钥）、
        // emqx=EMQX Cloud、custom=自定义 broker（复用公共面板的全部字段）。
        string mqttPreset = cfg.Channel == "emqx" ? "emqx"
            : ((cfg.PublicBroker ?? "").Trim() == "broker.emqx.io" ? "public" : "custom");
        Action channelUi = delegate
        {
            publicPanel.Visible = chanTab == 0 && selectedChannel == "public";
            emqxPanel.Visible = chanTab == 0 && selectedChannel == "emqx";
            channelCard.Visible = chanTab == 0;
            publicBtn.Kind = mqttPreset == "public" ? ButtonKind.Primary : ButtonKind.Secondary;
            emqxBtn.Kind = mqttPreset == "emqx" ? ButtonKind.Primary : ButtonKind.Secondary;
            customBtn.Kind = mqttPreset == "custom" ? ButtonKind.Primary : ButtonKind.Secondary;
            publicBtn.Invalidate();
            emqxBtn.Invalidate();
            customBtn.Invalidate();
            // 公共免费预设锁定 broker 字段，防误改后连不上还不知道为什么；
            // topic/密钥仍可改、可重新生成。切到自定义即解锁。
            bool lockBroker = mqttPreset == "public";
            pubBrokerBox.Enabled = !lockBroker;
            pubPortBox.Enabled = !lockBroker;
            pubTlsToggle.Enabled = !lockBroker;
            pubUserBox.Enabled = !lockBroker;
            pubPassBox.Enabled = !lockBroker;
            if (layoutChannels != null) layoutChannels();
        };
        Action<string> selectChannel = delegate(string targetChannel)
        {
            if (targetChannel == selectedChannel) { channelUi(); return; }
            if (selectedChannel == "public")
            {
                emqxTopicBox.Text = pubTopicBox.Text;
                emqxKeyBox.Text = pubKeyBox.Text;
            }
            else
            {
                pubTopicBox.Text = emqxTopicBox.Text;
                pubKeyBox.Text = emqxKeyBox.Text;
            }
            selectedChannel = targetChannel;
            channelUi();
        };
        publicBtn.Click += delegate
        {
            mqttPreset = "public";
            selectChannel("public");
            // 公共免费预设值直接填进表单，保存后生效；不点保存不改现配置。
            pubBrokerBox.Text = "broker.emqx.io";
            pubPortBox.Text = "1883";
            pubTlsToggle.Checked = false;
            pubUserBox.Text = "";
            pubPassBox.Text = "";
            channelUi();
            showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.T("已切到公共免费预设，点「保存并重连」生效。公共 broker 有免费额度，消息经第三方转发，介意隐私请用 EMQX 或自定义。", "Switched to the public preset; click “Save & reconnect” to apply. The public broker has a free quota and relays messages through a third party; use EMQX or custom if privacy matters."), ToastKind.Info);
        };
        emqxBtn.Click += delegate { mqttPreset = "emqx"; selectChannel("emqx"); };
        customBtn.Click += delegate { mqttPreset = "custom"; selectChannel("public"); };

        Action regenTopicKey = delegate
        {
            var fresh = NewMqttConfig();
            pubTopicBox.Text = fresh.Topic;
            pubKeyBox.Text = fresh.Key;
            emqxTopicBox.Text = fresh.Topic;
            emqxKeyBox.Text = fresh.Key;
        };
        pubRegenBtn.Click += delegate { regenTopicKey(); };
        emqxRegenBtn.Click += delegate { regenTopicKey(); };

        // 用户主动操作（保存/切换/一键创建）后等连接结果，用托盘气泡提示一次；
        // 自动重连失败不弹，避免骚扰。界面只保留远程连接 MQTT 页状态胶囊。
        bool pendingResult = false;
        DateTime pendingSince = DateTime.MinValue;
        string pendingChannelName = "";
        Action<string, string, ToolTipIcon> toast = delegate(string title, string text, ToolTipIcon icon)
        {
            ToastKind kind = icon == ToolTipIcon.Error ? ToastKind.Error :
                             icon == ToolTipIcon.Warning ? ToastKind.Warning : ToastKind.Info;
            if (text != null && (text.IndexOf("已连接") >= 0 || text.IndexOf("Connected") >= 0)) kind = ToastKind.Success;
            showToast(title, text, kind);
        };

        Action saveConfig = delegate
        {
            MqttConfig next = EmqxCloneConfig(cfg);
            next.Enabled = true;  // 旧字段保留兼容，是否连接由工作模式决定
            if (selectedChannel == "public")
            {
                next.Channel = "public";
                next.Topic = pubTopicBox.Text.Trim();
                next.Key = pubKeyBox.Text.Trim();
                next.PublicBroker = pubBrokerBox.Text.Trim();
                int p;
                next.PublicPort = int.TryParse(pubPortBox.Text.Trim(), out p) ? p : 1883;
                next.PublicTls = pubTlsToggle.Checked;
                next.PublicUsername = pubUserBox.Text.Trim();
                next.PublicPassword = pubPassBox.Text;
                next.Broker = next.PublicBroker; next.Port = next.PublicPort; next.Tls = next.PublicTls;
                next.Username = next.PublicUsername; next.Password = next.PublicPassword;
            }
            else
            {
                next.Channel = "emqx";
                next.Topic = emqxTopicBox.Text.Trim();
                next.Key = emqxKeyBox.Text.Trim();
                next.EmqxBroker = emqxBrokerBox.Text.Trim();
                int p;
                next.EmqxPort = int.TryParse(emqxPortBox.Text.Trim(), out p) ? p : 8883;
                next.EmqxTls = emqxTlsToggle.Checked;
                next.EmqxUsername = emqxUserBox.Text.Trim();
                next.EmqxPassword = emqxPassBox.Text;
                next.Broker = next.EmqxBroker; next.Port = next.EmqxPort; next.Tls = next.EmqxTls;
                next.Username = next.EmqxUsername; next.Password = next.EmqxPassword;
            }
            next.EmqxApiBase = EmqxNormalizeBase(apiBaseBox.Text);
            next.EmqxApiKey = apiKeyBox.Text.Trim();
            next.EmqxApiSecret = apiSecretBox.Text;
            next.EmqxPlatform = platformBox.Text.Trim();
            next.EmqxRegion = regionBox.Text.Trim();
            apiBaseBox.Text = next.EmqxApiBase;

            // 保存后的即时反馈：先告诉用户点到了，再根据 MQTT 实际状态更新。
            string notice = Lang.T("已保存，正在重连…", "Saved, reconnecting…");
            Color noticeColor = UiTheme.Info;
            if (next.Channel == "public" && next.Broker.Length == 0)
            {
                notice = Lang.T("已保存；Broker 地址为空，无法连接。", "Saved; broker address is empty, cannot connect.");
                noticeColor = UiTheme.Warning;
            }
            else if (next.Channel == "emqx")
            {
                if (next.EmqxBroker.Length == 0)
                {
                    notice = Lang.T("已保存；请先点「一键创建并启用」或填写 Broker 地址。", "Saved; click “Create & enable” first or enter a broker address.");
                    noticeColor = UiTheme.Warning;
                }
                else if (next.EmqxUsername.Length == 0 || next.EmqxPassword.Length == 0)
                {
                    notice = Lang.T("已保存；MQTT 用户名/密码为空，EMQX 会拒绝连接。", "Saved; MQTT username/password is empty, EMQX will refuse the connection.");
                    noticeColor = UiTheme.Warning;
                }
            }
            try { AtomicWriteText(MqttConfigFile, MqttConfigToJson(next)); } catch { }
            cfg = next;
            pubDirtyLabel.Visible = false;
            emqxDirtyLabel.Visible = false;
            try { SetChannelEnabled("mqtt", true); } catch { }  // 「保存并重连」是明确重连意图，打开远程通道
            RequestMqttRestart();
            toast(Lang.T("Muse小助手", "Muse Helper"), notice,
                noticeColor == UiTheme.Danger ? ToolTipIcon.Error :
                noticeColor == UiTheme.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
            // 配置本身没问题时，等真实连接结果再提示一次成功/失败
            pendingResult = noticeColor == UiTheme.Info;
            pendingSince = DateTime.Now;
            pendingChannelName = next.Channel == "public" ? Lang.T("公共免费", "Public (free)") : "EMQX Cloud";
            if (refresh != null) refresh();
        };
        pubSaveBtn.Click += delegate { saveConfig(); };
        emqxSaveBtn.Click += delegate { saveConfig(); };

        createBtn.Click += delegate
        {
            if (!createBtn.Enabled) return;
            string apiBase = EmqxNormalizeBase(apiBaseBox.Text);
            string apiKey = apiKeyBox.Text.Trim();
            string apiSecret = apiSecretBox.Text;
            string platform = platformBox.Text.Trim();
            string region = regionBox.Text.Trim();
            apiBaseBox.Text = apiBase;
            if (apiKey.Length == 0 || apiSecret.Length == 0)
            {
                emqxStatusLabel.ForeColor = UiTheme.Warning;
                emqxStatusLabel.Text = Lang.T("请先填写 Platform API Key 和 API Secret。", "Enter the Platform API Key and API Secret first.");
                showToast(Lang.T("Muse小助手", "Muse Helper"), Lang.T("请先填写 Platform API Key 和 API Secret。", "Enter the Platform API Key and API Secret first."), ToastKind.Warning);
                return;
            }
            createBtn.Enabled = false;
            createBtn.Text = Lang.T("正在处理…", "Working…");
            createBtn.Invalidate();
            emqxStatusLabel.ForeColor = UiTheme.Info;
            emqxStatusLabel.Text = Lang.T("正在验证 Platform API Key…", "Verifying Platform API Key…");

            MqttConfig snapshot = EmqxCloneConfig(cfg);
            snapshot.Topic = emqxTopicBox.Text.Trim();
            snapshot.Key = emqxKeyBox.Text.Trim();
            snapshot.EmqxUsername = emqxUserBox.Text.Trim();
            snapshot.EmqxPassword = emqxPassBox.Text;
            snapshot.EmqxPlatform = platform;
            snapshot.EmqxRegion = region;
            Action<string, Color> progress = delegate(string msg, Color col)
            {
                if (form.IsDisposed) return;
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        if (!emqxStatusLabel.IsDisposed) { emqxStatusLabel.Text = msg; emqxStatusLabel.ForeColor = col; }
                    }));
                }
                catch { }
            };
            var th = new Thread(new ThreadStart(delegate
            {
                MqttConfig result;
                string message;
                Func<bool> confirmCreate = delegate
                {
                    bool yes = false;
                    try
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            form.BeginInvoke(new Action(delegate
                            {
                                confirmOverlay.ShowConfirm(Lang.T("创建 EMQX Cloud 部署", "Create EMQX Cloud deployment"),
                                    Lang.F("没有找到可复用的 Serverless 部署，将新建一个（平台 {0} / 区域 {1}）。\r\n\r\n" +
                                    "Serverless 有每月免费额度，超出后可能计费。建议先在 EMQX Cloud 控制台把消费限额设为 0，额度用完自动停、不会扣费。\r\n\r\n确定创建吗？",
                                    "No reusable Serverless deployment found; a new one will be created (platform {0} / region {1}).\r\n\r\n" +
                                    "Serverless has a monthly free quota; usage beyond it may be billed. Set the spending limit to 0 in the EMQX Cloud console first so it stops instead of charging.\r\n\r\nCreate it?",
                                    platform.Length > 0 ? platform : "aws",
                                    region.Length > 0 ? region : "us-east-1"),
                                    delegate(bool y) { yes = y; done.Set(); });
                            }));
                            done.WaitOne();
                        }
                    }
                    catch { yes = false; }
                    return yes;
                };
                bool ok = EmqxProvision(apiBase, apiKey, apiSecret, platform, region, snapshot, progress, confirmCreate, out result, out message);
                if (form.IsDisposed) return;
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        createBtn.Enabled = true;
                        createBtn.Text = "一键创建并启用";
                        createBtn.Invalidate();
                        if (!emqxStatusLabel.IsDisposed)
                        {
                            emqxStatusLabel.Text = message;
                            emqxStatusLabel.ForeColor = ok ? Color.FromArgb(22, 130, 84) : UiTheme.Danger;
                        }
                        if (ok)
                        {
                            cfg = result;
                            selectedChannel = "emqx";
                            mqttPreset = "emqx";
                            emqxTab = "conn";
                            if (emqxTabUi != null) emqxTabUi();
                            channelUi();
                            apiBaseBox.Text = result.EmqxApiBase;
                            apiKeyBox.Text = result.EmqxApiKey;
                            apiSecretBox.Text = result.EmqxApiSecret;
                            emqxBrokerBox.Text = result.EmqxBroker;
                            emqxPortBox.Text = result.EmqxPort.ToString();
                            emqxTlsToggle.Checked = result.EmqxTls;
                            emqxUserBox.Text = result.EmqxUsername;
                            emqxPassBox.Text = result.EmqxPassword;
                            emqxTopicBox.Text = result.Topic;
                            emqxKeyBox.Text = result.Key;
                            platformBox.Text = result.EmqxPlatform;
                            regionBox.Text = result.EmqxRegion;
                            try { AtomicWriteText(MqttConfigFile, MqttConfigToJson(result)); } catch { }
                            pubDirtyLabel.Visible = false;
                            emqxDirtyLabel.Visible = false;
                            try { SetChannelEnabled("mqtt", true); } catch { }
                            RequestMqttRestart();
                            toast(Lang.T("Muse小助手", "Muse Helper"), message + Lang.T("正在连接…", " Connecting…"), ToolTipIcon.Info);
                            pendingResult = true;
                            pendingSince = DateTime.Now;
                            pendingChannelName = "EMQX Cloud";
                            if (refresh != null) refresh();
                        }
                        else
                        {
                            toast(Lang.T("Muse小助手", "Muse Helper"), Lang.T("EMQX Cloud 操作未完成：", "EMQX Cloud operation incomplete: ") + message, ToolTipIcon.Warning);
                        }
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        // 通道页弹性布局：标签条固定在页眉下，内容区按当前标签页排。
        // MQTT 页：状态行 + 预设栏 + 表单面板，多余高度分给三者
        // （表单字段行距/输入框高有上限、整组在卡内居中）；
        // 其他页：本地/Tailscale/文件三行均分多余高度，行内内容按
        // 权重纵向展开。横向铺满（左右各 16 边距），内容超高时滚动。
        layoutChannels = delegate
        {
            double kx = layoutSx, ky = layoutSy;
            int pad = (int)Math.Round(16 * kx);
            int bodyW = channelsBody.ClientSize.Width;
            if (bodyW < 200) bodyW = (int)Math.Round(contentW * kx);
            int cardW = Math.Max(320, bodyW - pad * 2);
            int gap = (int)Math.Round(8 * ky);
            int bottomPad = (int)Math.Round(24 * ky); // 底部按钮行与页底留呼吸空间
            int bodyH = channelsBody.ClientSize.Height;
            if (bodyH < 200) bodyH = (int)Math.Round(704 * ky);
            // AutoScroll 下子控件 Location 含滚动偏移，逻辑 y 要加回
            // AutoScrollPosition（负值），否则每秒刷新会把列表拽回顶部。
            int scrollY = channelsBody.AutoScrollPosition.Y;
            int statusX = (int)Math.Round(470 * kx);
            int innerPad = (int)Math.Round(18 * kx);

            // ---- 标签条（固定，不随内容滚动）----
            int pageW = pageChannels.ClientSize.Width;
            if (pageW < 200) pageW = bodyW;
            chanTabCard.Location = new Point(pad, (int)Math.Round(66 * ky));
            chanTabCard.Size = new Size(Math.Max(320, pageW - pad * 2),
                (int)Math.Round(58 * ky));
            int tabInset = (int)Math.Round(8 * kx);
            int tabGap = (int)Math.Round(8 * kx);
            int tabBtnW = (chanTabCard.Width - tabInset * 2 - tabGap * 2) / 3;
            int tabBtnH = chanTabCard.Height - (int)Math.Round(16 * ky);
            for (int ti = 0; ti < 3; ti++)
            {
                int bw = ti == 2
                    ? chanTabCard.Width - tabInset * 2 - tabGap * 2 - tabBtnW * 2
                    : tabBtnW;
                chanTabBtns[ti].Location = new Point(
                    tabInset + ti * (tabBtnW + tabGap),
                    (int)Math.Round(8 * ky));
                chanTabBtns[ti].Size = new Size(bw, tabBtnH);
                ButtonKind kind = chanTab == ti
                    ? ButtonKind.Primary : ButtonKind.Secondary;
                if (chanTabBtns[ti].Kind != kind)
                { chanTabBtns[ti].Kind = kind; chanTabBtns[ti].Invalidate(); }
            }

            mqttCard.Visible = chanTab == 0;
            tsCard.Visible = chanTab == 1;
            localCard.Visible = chanTab == 2;
            fileCard.Visible = chanTab == 2;
            channelCard.Visible = chanTab == 0;
            publicPanel.Visible = chanTab == 0 && selectedChannel == "public";
            emqxPanel.Visible = chanTab == 0 && selectedChannel == "emqx";

            // 通道行排布：卡片位置/尺寸 + 行内控件按权重展开，
            // 开关/动作按钮/状态胶囊在行内垂直居中。
            Action<int, int, int> layoutRow = delegate(int idx, int y, int h)
            {
                CardPanel card = chanRowCards[idx];
                card.Location = new Point(pad, y + scrollY);
                card.Size = new Size(cardW, h);
                int baseHpx = (int)Math.Round(chanRowBaseH[idx] * ky);
                int extraH = Math.Max(0, h - baseHpx);
                for (int j = 0; j < chanRowInner[idx].Count; j++)
                {
                    Control c = chanRowInner[idx][j];
                    c.Top = (int)Math.Round(chanRowBaseY[idx][j] * ky) +
                        (int)Math.Round(extraH * chanRowWeight[idx][j]);
                    if ((c is ToggleSwitch || c is ModernButton ||
                        c is TagLabel) && idx == 1)
                        c.Top = Math.Max(0, (h - c.Height) / 2);
                }
                chanRowName[idx].Left = innerPad;
                chanRowTech[idx].Left = innerPad + chanRowName[idx].Width +
                    (int)Math.Round(10 * kx);
                chanRowDesc[idx].Left = innerPad;
                chanRowDesc[idx].Width = Math.Max(160, statusX - innerPad -
                    (int)Math.Round(16 * kx));
                foreach (Control c in chanRowInner[idx])
                    if (c == localInfo || c == tsInfo ||
                        c == localDetail || c == tsDetail || c == fileDetail)
                    {
                        c.Left = innerPad;
                        c.Width = Math.Max(240, cardW - innerPad * 2);
                    }
                chanRowDesc[idx].Height = Math.Max(
                    (int)Math.Round(30 * ky),
                    Math.Min((int)Math.Round(48 * ky),
                        h - chanRowDesc[idx].Top -
                        (int)Math.Round(10 * ky)));
            };

            // 表单卡纵向排布：标题/说明/提示图标 + 三行字段整组居中，
            // 行距与输入框高随卡高弹性增长但有上限，不堆大片空白。
            Action<Label, Label, Label, Label[][], Control[][], int, int, int>
                layoutForm = delegate(Label title, Label tip, Label desc,
                    Label[][] labelRows, Control[][] inputRows,
                    int cardH, int bottomReserve, int inputH)
            {
                int labelGap = (int)Math.Round(24 * ky);
                int minFirst = (int)Math.Round(50 * ky);
                int availBottom = cardH - bottomReserve;
                int pitch = (availBottom - inputH -
                    (minFirst + labelGap)) / 2;
                int maxPitch = (int)Math.Round(132 * ky);
                if (pitch > maxPitch) pitch = maxPitch;
                if (pitch < (int)Math.Round(64 * ky))
                    pitch = (int)Math.Round(64 * ky);
                int blockH = labelGap + inputH + pitch * 2;
                int firstLabel = minFirst + Math.Max(0,
                    (availBottom - minFirst - blockH) / 2);
                title.Left = innerPad;
                title.Top = Math.Max((int)Math.Round(12 * ky),
                    firstLabel - (int)Math.Round(38 * ky));
                tip.Top = title.Top + (int)Math.Round(3 * ky);
                tip.Left = title.Left +
                    TextRenderer.MeasureText(title.Text, title.Font).Width + 6;
                desc.Left = Math.Max(desc.Left,
                    tip.Left + tip.Width + (int)Math.Round(12 * kx));
                desc.Top = title.Top + (int)Math.Round(4 * ky);
                desc.Width = Math.Max(80, cardW - desc.Left - innerPad);
                for (int r = 0; r < labelRows.Length; r++)
                {
                    int labelY = firstLabel + r * pitch;
                    int inputY = labelY + labelGap;
                    foreach (Label l in labelRows[r]) l.Top = labelY;
                    foreach (Control c in inputRows[r])
                    {
                        if (c is ToggleSwitch)
                            c.Top = inputY + Math.Max(0,
                                (inputH - c.Height) / 2);
                        else
                        {
                            c.Top = inputY;
                            c.Height = inputH;
                        }
                    }
                }
            };

            int totalH;
            if (chanTab == 0)
            {
                int panelDesignH = selectedChannel == "emqx" ? 370 : 324;
                int designTotal = (int)Math.Round(
                    (84 + 8 + 56 + 6 + panelDesignH + 10) * ky);
                int extra = Math.Max(0, bodyH - designTotal);
                int mqttRowH = (int)Math.Round(84 * ky) + Math.Min(
                    (int)Math.Round(28 * ky), (int)Math.Round(extra * 0.12));
                int presetH = (int)Math.Round(56 * ky) + Math.Min(
                    (int)Math.Round(16 * ky), (int)Math.Round(extra * 0.07));
                int panelH = bodyH - bottomPad - mqttRowH - gap - presetH -
                    (int)Math.Round(6 * ky);
                if (panelH < (int)Math.Round(panelDesignH * ky))
                    panelH = (int)Math.Round(panelDesignH * ky);

                int y = 0;
                layoutRow(1, y, mqttRowH);
                y += mqttRowH + gap;

                // 预设栏：三预设钮 + 说明，垂直居中（复制连接卡已统一到接入弹窗）
                channelCard.Location = new Point(pad, y + scrollY);
                channelCard.Size = new Size(cardW, presetH);
                int presetBtnH = presetH - (int)Math.Round(16 * ky);
                int presetBtnY = (presetH - presetBtnH) / 2;
                publicBtn.Location = new Point(innerPad, presetBtnY);
                publicBtn.Size = new Size((int)Math.Round(140 * kx), presetBtnH);
                emqxBtn.Location = new Point(publicBtn.Right +
                    (int)Math.Round(8 * kx), presetBtnY);
                emqxBtn.Size = new Size((int)Math.Round(152 * kx), presetBtnH);
                customBtn.Location = new Point(emqxBtn.Right +
                    (int)Math.Round(8 * kx), presetBtnY);
                customBtn.Size = new Size((int)Math.Round(116 * kx), presetBtnH);
                presetHint.Left = customBtn.Right +
                    (int)Math.Round(16 * kx);
                presetHint.Width = Math.Max(80, cardW - innerPad -
                    presetHint.Left);
                presetHint.Height = Math.Min((int)Math.Round(36 * ky),
                    presetH - (int)Math.Round(12 * ky));
                presetHint.Top = Math.Max(0,
                    (presetH - presetHint.Height) / 2);
                y += presetH + (int)Math.Round(6 * ky);

                Panel panel = selectedChannel == "emqx"
                    ? emqxPanel : publicPanel;
                panel.Location = new Point(0, y + scrollY);
                panel.Size = new Size(bodyW, panelH);

                int panelExtra = Math.Max(0,
                    panelH - (int)Math.Round(panelDesignH * ky));
                int inputH = (int)Math.Round(42 * ky) + Math.Min(
                    (int)Math.Round(16 * ky),
                    (int)Math.Round(panelExtra * 0.07));
                int btnH = (int)Math.Round(42 * ky) + Math.Min(
                    (int)Math.Round(6 * ky),
                    (int)Math.Round(panelExtra * 0.03));
                int btnRowY = panelH - btnH;
                int btnGapX = (int)Math.Round(12 * kx);

                // 公共/自定义表单卡 + 底部按钮行
                cardConn.Location = new Point(pad, 0);
                cardConn.Size = new Size(cardW,
                    panelH - btnH - (int)Math.Round(10 * ky));
                layoutForm(connTitle, connTip, pubDesc,
                    new Label[][] {
                        new Label[] { pubBrokerLabel, pubPortLabel, pubTlsLabel },
                        new Label[] { pubUserLabel, pubPassLabel },
                        new Label[] { pubTopicLabel, pubKeyLabel } },
                    new Control[][] {
                        new Control[] { pubBrokerBox, pubPortBox, pubTlsToggle },
                        new Control[] { pubUserBox, pubPassBox },
                        new Control[] { pubTopicBox, pubKeyBox } },
                    cardConn.Height, (int)Math.Round(16 * ky), inputH);
                pubRegenBtn.Size = new Size((int)Math.Round(264 * kx), btnH);
                pubTestBtn.Size = new Size((int)Math.Round(172 * kx), btnH);
                pubSaveBtn.Size = new Size((int)Math.Round(180 * kx), btnH);
                pubRegenBtn.Location = new Point(bodyW - pad - pubRegenBtn.Width, btnRowY);
                pubTestBtn.Location = new Point(pubRegenBtn.Left - btnGapX - pubTestBtn.Width, btnRowY);
                pubSaveBtn.Location = new Point(pubTestBtn.Left - btnGapX - pubSaveBtn.Width, btnRowY);
                pubDirtyLabel.Left = pad;
                pubDirtyLabel.Top = btnRowY +
                    Math.Max(0, (btnH - pubDirtyLabel.Height) / 2);
                pubTestLabel.Left = (pubDirtyLabel.Visible
                    ? pubDirtyLabel.Right + (int)Math.Round(14 * kx) : pad);
                pubTestLabel.Width = Math.Max(60,
                    pubSaveBtn.Left - (int)Math.Round(14 * kx) - pubTestLabel.Left);
                pubTestLabel.Top = btnRowY +
                    Math.Max(0, (btnH - pubTestLabel.Height) / 2);

                // EMQX：子页签 + 平台卡/部署连接卡 + 底部按钮行
                int subTabH = (int)Math.Round(42 * ky);
                emqxPlatformTabBtn.Location = new Point(pad, 0);
                emqxPlatformTabBtn.Size = new Size(
                    (int)Math.Round(196 * kx), subTabH);
                emqxConnTabBtn.Location = new Point(
                    emqxPlatformTabBtn.Right + btnGapX, 0);
                emqxConnTabBtn.Size = new Size(
                    (int)Math.Round(196 * kx), subTabH);
                int emqxCardY = (int)Math.Round(50 * ky);
                emqxCard.Location = new Point(pad, emqxCardY);
                emqxCard.Size = new Size(cardW, panelH - emqxCardY);
                int createH = (int)Math.Round(44 * ky);
                createBtn.Size = new Size((int)Math.Round(252 * kx), createH);
                createBtn.Location = new Point(cardW - innerPad - createBtn.Width,
                    emqxCard.Height - (int)Math.Round(16 * ky) - createH);
                emqxStatusLabel.Left = innerPad;
                emqxStatusLabel.Width = Math.Max(80,
                    createBtn.Left - (int)Math.Round(16 * kx) - innerPad);
                emqxStatusLabel.Top = createBtn.Top;
                emqxStatusLabel.Height = createH;
                layoutForm(emqxTitle, emqxTip, emqxPlatformDesc,
                    new Label[][] {
                        new Label[] { apiBaseLabel },
                        new Label[] { apiKeyLabel, apiSecretLabel },
                        new Label[] { platformLabel, regionLabel } },
                    new Control[][] {
                        new Control[] { apiBaseBox },
                        new Control[] { apiKeyBox, apiSecretBox },
                        new Control[] { platformBox, regionBox } },
                    emqxCard.Height, (int)Math.Round(76 * ky), inputH);
                platformTip.Top = platformLabel.Top +
                    (int)Math.Round(3 * ky);
                platformTip.Left = platformLabel.Left +
                    TextRenderer.MeasureText(platformLabel.Text,
                        platformLabel.Font).Width + 6;

                emqxConnCard.Location = new Point(pad, emqxCardY);
                emqxConnCard.Size = new Size(cardW,
                    panelH - emqxCardY - btnH - (int)Math.Round(10 * ky));
                layoutForm(emqxConnTitle, emqxConnTip, emqxConnDesc,
                    new Label[][] {
                        new Label[] { emqxBrokerLabel, emqxPortLabel, emqxTlsLabel },
                        new Label[] { emqxUserLabel, emqxPassLabel },
                        new Label[] { emqxTopicLabel, emqxKeyLabel } },
                    new Control[][] {
                        new Control[] { emqxBrokerBox, emqxPortBox, emqxTlsToggle },
                        new Control[] { emqxUserBox, emqxPassBox },
                        new Control[] { emqxTopicBox, emqxKeyBox } },
                    emqxConnCard.Height, (int)Math.Round(16 * ky), inputH);
                emqxRegenBtn.Size = new Size((int)Math.Round(264 * kx), btnH);
                emqxTestBtn.Size = new Size((int)Math.Round(172 * kx), btnH);
                emqxSaveBtn.Size = new Size((int)Math.Round(180 * kx), btnH);
                emqxRegenBtn.Location = new Point(bodyW - pad - emqxRegenBtn.Width, btnRowY);
                emqxTestBtn.Location = new Point(emqxRegenBtn.Left - btnGapX - emqxTestBtn.Width, btnRowY);
                emqxSaveBtn.Location = new Point(emqxTestBtn.Left - btnGapX - emqxSaveBtn.Width, btnRowY);
                emqxDirtyLabel.Left = pad;
                emqxDirtyLabel.Top = btnRowY +
                    Math.Max(0, (btnH - emqxDirtyLabel.Height) / 2);
                emqxTestLabel.Left = (emqxDirtyLabel.Visible
                    ? emqxDirtyLabel.Right + (int)Math.Round(14 * kx) : pad);
                emqxTestLabel.Width = Math.Max(60,
                    emqxSaveBtn.Left - (int)Math.Round(14 * kx) - emqxTestLabel.Left);
                emqxTestLabel.Top = btnRowY +
                    Math.Max(0, (btnH - emqxTestLabel.Height) / 2);

                totalH = y + panelH + bottomPad;
            }
            else if (chanTab == 1)
            {
                // 私有直连：紧凑卡片，内容行排满卡内，不摊开留白
                int h = bodyH - bottomPad;
                layoutRow(2, 0, h);
                totalH = h + bottomPad;
            }
            else
            {
                // 本地直连：两张紧凑卡上下排，内容行紧凑，不摊开
                int localH = (int)Math.Round(308 * ky);
                int fileH = (int)Math.Round(196 * ky);
                layoutRow(0, 0, localH);
                layoutRow(3, localH + gap, fileH);
                totalH = localH + gap + fileH + bottomPad;
            }

            // 行内横向：开关贴右，动作按钮在开关左侧，状态列填中间剩余宽。
            ToggleSwitch[] toggles = new ToggleSwitch[]
                { localToggle, mqttToggle, tsToggle, fileToggle };
            for (int i = 0; i < 4; i++)
                toggles[i].Left = cardW - innerPad - toggles[i].Width;
            localStatusLabel.Left = statusX;
            localPipeLabel.Left = statusX;
            localStatusLabel.Width = Math.Max(120,
                localToggle.Left - statusX - (int)Math.Round(16 * kx));
            localPipeLabel.Width = localStatusLabel.Width;
            tsActionBtn.Left = tsToggle.Left - (int)Math.Round(12 * kx) -
                tsActionBtn.Width;
            tsStatusLabel.Left = statusX;
            tsSubLabel.Left = statusX;
            tsStatusLabel.Width = Math.Max(120,
                tsActionBtn.Left - statusX - (int)Math.Round(16 * kx));
            tsSubLabel.Width = tsStatusLabel.Width;
            fileStatusLabel.Left = statusX;
            fileSubLabel.Left = statusX;
            fileStatusLabel.Width = Math.Max(120,
                fileToggle.Left - statusX - (int)Math.Round(16 * kx));
            fileSubLabel.Width = fileStatusLabel.Width;
            filePathLabel.Left = innerPad;
            filePathLabel.Width = chanRowDesc[3].Width;
            mqttStateTag.Left = mqttToggle.Left -
                (int)Math.Round(12 * kx) - mqttStateTag.Width;
            chanRowDesc[1].Width = Math.Max(160,
                mqttStateTag.Left - innerPad - (int)Math.Round(16 * kx));

            if (channelsBody.AutoScrollMinSize.Height != totalH)
                channelsBody.AutoScrollMinSize = new Size(0, totalH);
        };
        relayoutActions.Add(delegate
        {
            if (layoutChannels != null) layoutChannels();
        });

        // 测试连接：按当前表单的 broker/端口/TLS 做 TCP（+TLS 握手）连通
        // 测试，不保存、不改现连接；结果写按钮右侧并弹 Toast。只证明
        // broker 可达，账号对不对要保存重连后看 MQTT 状态。
        testMqtt = delegate
        {
            bool isPublic = selectedChannel == "public";
            string host = (isPublic ? pubBrokerBox.Text : emqxBrokerBox.Text).Trim();
            int port;
            if (!int.TryParse((isPublic ? pubPortBox.Text : emqxPortBox.Text).Trim(), out port)
                || port <= 0 || port > 65535)
                port = isPublic ? 1883 : 8883;
            bool tls = isPublic ? pubTlsToggle.Checked : emqxTlsToggle.Checked;
            UiTextLabel label = isPublic ? pubTestLabel : emqxTestLabel;
            ModernButton btn = isPublic ? pubTestBtn : emqxTestBtn;
            if (host.Length == 0)
            {
                label.ForeColor = UiTheme.Warning;
                label.Text = Lang.T("Broker 地址为空，先填地址再测试。",
                    "Broker address is empty; enter one first.");
                return;
            }
            btn.Enabled = false;
            label.ForeColor = UiTheme.Info;
            label.Text = Lang.F("正在测试 {0}:{1}…", "Testing {0}:{1}…", host, port);
            var th = new Thread(new ThreadStart(delegate
            {
                string error = null;
                long ms = 0;
                var sw = Stopwatch.StartNew();
                try
                {
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(5000))
                            throw new TimeoutException(
                                Lang.T("连接超时（5 秒）", "Connection timed out (5s)"));
                        tcp.EndConnect(ar);
                        if (tls)
                        {
                            using (var ssl = new System.Net.Security.SslStream(
                                tcp.GetStream(), false))
                            {
                                ssl.ReadTimeout = 5000;
                                ssl.WriteTimeout = 5000;
                                ssl.AuthenticateAsClient(host, null,
                                    System.Security.Authentication.SslProtocols.Tls12,
                                    false);
                            }
                        }
                    }
                }
                catch (Exception ex) { error = ex.Message; }
                ms = sw.ElapsedMilliseconds;
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        btn.Enabled = true;
                        if (error == null)
                        {
                            label.ForeColor = Color.FromArgb(22, 130, 84);
                            label.Text = Lang.F("Broker 可达（{0}，{1}ms）",
                                "Broker reachable ({0}, {1}ms)",
                                tls ? "TCP+TLS" : "TCP", ms);
                            showToast(Lang.T("测试连接", "Test connection"),
                                Lang.F("{0}:{1} 可达（{2}，{3}ms）。账号是否正确保存重连后看 MQTT 状态。",
                                    "{0}:{1} is reachable ({2}, {3}ms). Save & reconnect to verify the account.",
                                    host, port, tls ? "TCP+TLS" : "TCP", ms),
                                ToastKind.Success);
                        }
                        else
                        {
                            label.ForeColor = UiTheme.Danger;
                            label.Text = Lang.T("连不上：", "Unreachable: ") + error;
                            showToast(Lang.T("测试连接", "Test connection"),
                                Lang.F("{0}:{1} 连不上：{2}",
                                    "{0}:{1} is unreachable: {2}", host, port, error),
                                ToastKind.Error);
                        }
                        uiTips.SetToolTip(label, label.Text);
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        emqxTabUi();
        channelUi();

        // ================= 关于页 =================
        addHeader(pageAbout, "关于", "About",
            "Muse 小助手 · 给 Muse 当手的 Windows 常驻助手。",
            "Muse Helper · the Windows resident helper that gives Muse hands.");

        var heroAbout = new CardPanel();
        heroAbout.Location = new Point(16, 68);
        heroAbout.Size = new Size(innerW, 168);
        pageAbout.Controls.Add(heroAbout);
        if (appBmp != null)
        {
            var pic2 = new PictureBox();
            pic2.Location = new Point(22, 18);
            pic2.Size = new Size(46, 46);
            pic2.SizeMode = PictureBoxSizeMode.Zoom;
            pic2.BackColor = Color.Transparent;
            pic2.Image = appBmp;
            heroAbout.Controls.Add(pic2);
        }
        heroAbout.Controls.Add(UiLabel("Muse 小助手", UiTheme.DisplayFont, UiTheme.Text, 84, 16, true));
        var verTag = new TagLabel();
        verTag.ShowDot = false;
        verTag.Set("v" + Version, UiTheme.AccentSoft, Color.FromArgb(18, 118, 138));
        verTag.Location = new Point(84, 48);
        heroAbout.Controls.Add(verTag);
        heroAbout.Controls.Add(UiLabel("Windows 常驻助手", UiTheme.Small, UiTheme.Muted, 84 + verTag.Width + 10, 55, true));
        var descLabel = UiLabel("帮 Muse 操作这台电脑的管理员常驻小助手。\r\n多通道同时在线（本地 / MQTT / Tailscale / 文件），每个智能体单独配对、单独授权。", UiTheme.Body, UiTheme.SubText, 84, 82, false);
        descLabel.Size = new Size(innerW - 108, 46);
        heroAbout.Controls.Add(descLabel);
        string[] chips = new string[] { "模拟点击", "键盘输入", "屏幕截图", "执行命令", "ESP32 连接", "手机投屏" };
        var chipLabels = new List<TagLabel>();
        for (int i = 0; i < chips.Length; i++)
        {
            var chip = new TagLabel();
            chip.ShowDot = false;
            chip.Set(chips[i], Color.FromArgb(241, 244, 249), UiTheme.SubText);
            chip.Height = 28; // 标签行 y=136，28 高底边 164，hero 168 内留 4
            heroAbout.Controls.Add(chip);
            chipLabels.Add(chip);
        }
        relayoutActions.Add(delegate
        {
            int chipX = (int)Math.Round(84 * layoutSx);
            foreach (TagLabel chip in chipLabels)
            {
                chip.RefreshCaption();
                chip.Location = new Point(chipX, (int)Math.Round(136 * layoutSy));
                chipX += chip.Width + (int)Math.Round(8 * layoutSx);
            }
        });

        var infoAbout = new CardPanel();
        infoAbout.Location = new Point(16, 248);
        infoAbout.Size = new Size(innerW, 190);
        pageAbout.Controls.Add(infoAbout);
        var aboutRowControls = new List<Control>();
        var aboutRowIndex = new List<int>();
        var aboutRowOffset = new List<int>();
        var aboutSepControls = new List<Control>();
        Func<int, string, string, UiTextLabel> aboutRow = delegate(int y, string label, string value)
        {
            int rowIdx = (y - 12) / 38;
            var nameLabel = UiLabel(label, UiTheme.LabelFont, UiTheme.Muted, 22, y + 2, true);
            infoAbout.Controls.Add(nameLabel);
            aboutRowControls.Add(nameLabel);
            aboutRowIndex.Add(rowIdx);
            aboutRowOffset.Add(2);
            var valueLabel = UiEllipsisLabel(value, UiTheme.Body, UiTheme.Text, 150, y, innerW - 150 - 110);
            infoAbout.Controls.Add(valueLabel);
            valueLabel.BringToFront();
            aboutRowControls.Add(valueLabel);
            aboutRowIndex.Add(rowIdx);
            aboutRowOffset.Add(0);
            return valueLabel;
        };
        aboutRow(12, "当前版本", "v" + Version);
        makeLink(aboutRow(50, "GitHub 仓库", "github.com/mobaiit/muse-helper"), "点击打开仓库",
            delegate { openUrl("https://github.com/mobaiit/muse-helper"); });
        makeLink(aboutRow(88, "GitHub 更新", "github.com/mobaiit/muse-helper/releases"), "点击打开更新页面",
            delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); });
        makeLink(aboutRow(126, "ESP32 仓库", "github.com/mobaiit/esp32-iphone-controller"), "点击打开 ESP32 板子硬件仓库",
            delegate { openUrl("https://github.com/mobaiit/esp32-iphone-controller"); });
        aboutRow(164, "功能介绍", "点击、打字、截图、执行命令、ESP32 连接、手机投屏");
        for (int i = 0; i < 4; i++)
        {
            var sep = new Panel();
            sep.BackColor = UiTheme.Border;
            sep.Location = new Point(22, 42 + i * 38);
            sep.Size = new Size(innerW - 44, 1);
            infoAbout.Controls.Add(sep);
            aboutSepControls.Add(sep);
        }
        var repoBtn = new ModernButton();
        repoBtn.Kind = ButtonKind.Secondary;
        repoBtn.Glyph = "\uE8A7";
        repoBtn.Text = "";
        repoBtn.Location = new Point(innerW - 22 - 40, 46);
        repoBtn.Size = new Size(40, 26);
        repoBtn.Click += delegate { openUrl("https://github.com/mobaiit/muse-helper"); };
        infoAbout.Controls.Add(repoBtn);
        aboutRowControls.Add(repoBtn);
        aboutRowIndex.Add(1);
        aboutRowOffset.Add(-4);
        var visitBtn = new ModernButton();
        visitBtn.Kind = ButtonKind.Secondary;
        visitBtn.Glyph = "\uE8A7";
        visitBtn.Text = "";
        visitBtn.Location = new Point(innerW - 22 - 40, 84);
        visitBtn.Size = new Size(40, 26);
        visitBtn.Click += delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); };
        infoAbout.Controls.Add(visitBtn);
        aboutRowControls.Add(visitBtn);
        aboutRowIndex.Add(2);
        aboutRowOffset.Add(-4);
        var esp32RepoBtn = new ModernButton();
        esp32RepoBtn.Kind = ButtonKind.Secondary;
        esp32RepoBtn.Glyph = "\uE8A7";
        esp32RepoBtn.Text = "";
        esp32RepoBtn.Location = new Point(innerW - 22 - 40, 122);
        esp32RepoBtn.Size = new Size(40, 26);
        esp32RepoBtn.Click += delegate { openUrl("https://github.com/mobaiit/esp32-iphone-controller"); };
        infoAbout.Controls.Add(esp32RepoBtn);
        aboutRowControls.Add(esp32RepoBtn);
        aboutRowIndex.Add(3);
        aboutRowOffset.Add(-4);

        var aboutHint = UiLabel("关闭窗口不会退出，小助手会继续在系统托盘运行。退出在托盘右键菜单。", UiTheme.Small, UiTheme.Muted, 16, 450, true);
        pageAbout.Controls.Add(aboutHint);


        // ================= ESP32 页 =================
        addHeader(pageEsp32, "ESP32 板子", "ESP32 Board",
            "电脑和板子的蓝牙连接。",
            "Bluetooth link between this PC and the board.");

        // 说明卡：这页干嘛的，大白话
        var esp32IntroCard = new CardPanel();
        esp32IntroCard.Location = new Point(16, 68);
        esp32IntroCard.Size = new Size(innerW, 124);
        pageEsp32.Controls.Add(esp32IntroCard);
        var esp32Intro = UiLabel("", UiTheme.Body, UiTheme.SubText, 22, 16, false);
        Lang.Bind(esp32Intro, delegate
        {
            return Lang.T(
                "• 板子是桥：指令经小助手 → 板子 → 蓝牙鼠标键盘操作手机（iPhone / 安卓均可）。\r\n" +
                "• 手机和板子的配对在板子屏幕上做，不在这页。\r\n" +
                "• 板子没连上就动不了手机；断线最多自动重连 3 次，失败可点「连接」手动重试。",
                "• The board is a bridge: commands go helper → board → Bluetooth mouse/keyboard to operate the phone (iPhone / Android).\r\n" +
                "• Pairing the phone with the board happens on the board screen, not on this page.\r\n" +
                "• If the board is not connected the phone cannot be operated; it auto-reconnects up to 3 times, then use Connect to retry.");
        });
        esp32Intro.Size = new Size(innerW - 44, 96);
        esp32IntroCard.Controls.Add(esp32Intro);

        // ---- 状态面板：只看，不操作 ----
        var esp32StatusCard = new CardPanel();
        esp32StatusCard.Location = new Point(16, 192);
        esp32StatusCard.Size = new Size(innerW, 168);
        pageEsp32.Controls.Add(esp32StatusCard);
        esp32StatusCard.Controls.Add(UiLabel("状态面板", UiTheme.H3, UiTheme.Muted, 22, 16, true));
        var lblEsp32State = UiEllipsisLabel(Esp32StatusLine(), UiTheme.H2, UiTheme.Text, 22, 42, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32State);
        var lblEsp32Detail = UiEllipsisLabel("",
            UiTheme.Body, UiTheme.SubText, 22, 84, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32Detail);
        esp32StatusCard.Controls.Add(UiLabel("最近结果", UiTheme.SmallBold, UiTheme.Muted, 22, 114, true));
        var lblEsp32Result = UiLabel("暂无", UiTheme.Body, UiTheme.SubText, 22, 134, false);
        lblEsp32Result.Size = new Size(innerW - 44, 28);
        esp32StatusCard.Controls.Add(lblEsp32Result);

        // ---- 控制面板：自动扫描 / 选择 / 操作 ----
        var esp32Card = new CardPanel();
        esp32Card.Location = new Point(16, 376);
        esp32Card.Size = new Size(innerW, 300);
        pageEsp32.Controls.Add(esp32Card);
        esp32Card.Controls.Add(UiLabel("控制面板", UiTheme.H3, UiTheme.Muted, 22, 16, true));
        var lblEsp32ListTitle = UiLabel("附近的板子（自动扫描），选中一块再操作",
            UiTheme.Small, UiTheme.Muted, 22, 42, true);
        esp32Card.Controls.Add(lblEsp32ListTitle);
        var esp32List = new ModernListBox();
        esp32List.Location = new Point(22, 68);
        esp32List.Size = new Size(innerW - 44, 140);
        esp32List.Font = UiTheme.ListFont;
        esp32List.BorderStyle = BorderStyle.FixedSingle;
        esp32Card.Controls.Add(esp32List);
        var esp32Boards = new List<Esp32BoardInfo>();
        var esp32Buttons = new List<ModernButton>();
        bool esp32Busy = false;
        string esp32BusyKind = "";   // connect/disconnect/forget/ping，按钮文字与禁用据此走
        bool esp32Cancelling = false;
        int esp32Tick = 0;           // 省略号动画计数（每秒刷新推进）
        bool esp32Scanning = false;
        Action esp32ApplyButtons = delegate { };  // 按钮建好后赋值，刷新/点击都走它
        DateTime esp32LastScanEnd = DateTime.MinValue;
        string esp32ShownResult = "";
        // 自动扫描规则：首次进页且未连接才自动扫，30 秒内没扫到就停，
        // 扫到也停；已连接不自动扫描。手动扫描任何状态可点：
        // 扫描只是扫描，跟连接没有任何关系，不拆会话、不改连接状态。
        bool esp32AutoScanActive = false;
        DateTime esp32AutoScanDeadline = DateTime.MinValue;

        Func<Esp32BoardInfo> esp32Selected = delegate
        {
            int i = esp32List.SelectedIndex;
            return (i >= 0 && i < esp32Boards.Count) ? esp32Boards[i] : null;
        };
        Func<Esp32BoardInfo, bool, string> esp32BoardItemText = delegate(Esp32BoardInfo b, bool connected)
        {
            return b.Name + Lang.T("（电脑入口）    ", " (PC entry)    ") +
                (b.Rssi != 0 ? Lang.F("信号 {0} dBm    ", "Signal {0} dBm    ", b.Rssi) : "") +
                (b.Paired ? Lang.T("已配对", "Paired") : Lang.T("未配对", "Not paired")) +
                (connected ? Lang.T("    已连接", "    Connected") : "");
        };
        Action esp32RefreshStatus = delegate
        {
            lblEsp32State.Text = Esp32StatusLine();
            var b = esp32Selected();
            lblEsp32Detail.Text = b == null
                ? Lang.T("板子：未选择    信号：-    配对：-    ", "Board: none selected    Signal: -    Pairing: -    ") + Esp32PhoneStatusText()
                : Lang.F("板子：{0}    信号：{1} dBm    配对：{2}    ",
                         "Board: {0}    Signal: {1} dBm    Pairing: {2}    ",
                         b.Name, b.Rssi,
                         b.Paired ? Lang.T("已配对", "Paired") : Lang.T("未配对", "Not paired"))
                  + Esp32PhoneStatusText();
            if (!esp32Busy && !esp32Cancelling && Esp32LastResult.Length > 0 && Esp32LastResult != esp32ShownResult)
            {
                esp32ShownResult = Esp32LastResult;
                lblEsp32Result.Text = Esp32LastResult;
            }
        };
        Action<string> esp32SetBusy = delegate(string kind)
        {
            esp32BusyKind = kind;
            esp32Busy = kind.Length > 0;
            if (!esp32Busy) esp32Cancelling = false;
            esp32ApplyButtons();
        };
        esp32List.SelectedIndexChanged += delegate { esp32RefreshStatus(); };

        Func<string, string> esp32FailHint = delegate(string msg)
        {
            if (msg.IndexOf("配对") >= 0 || msg.IndexOf("pair", StringComparison.OrdinalIgnoreCase) >= 0)
                return msg + Lang.T("。下一步：先在板子屏幕点「控制 → 配对电脑」开窗，再点连接。",
                    ". Next: on the board screen tap Control → Pair PC, then click Connect.");
            if (msg.IndexOf("超时") >= 0 || msg.IndexOf("没扫到") >= 0 ||
                msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                return msg + Lang.T("。下一步：确认板子供电、把板子靠近电脑，再等自动扫描刷新。",
                    ". Next: check board power, move it closer to the PC, and wait for auto-scan.");
            return msg + Lang.T("。下一步：确认板子供电、电脑蓝牙开着，板子屏幕点「控制 → 配对电脑」后再连。",
                ". Next: check board power and PC Bluetooth, tap Control → Pair PC on the board, then connect.");
        };

        Action<string, string, Func<string>, Action> esp32Run =
            delegate(string kind, string busy, Func<string> work, Action onDone)
        {
            if (esp32Busy) return;  // 防重复点击排队，旧操作没完不接新操作
            esp32SetBusy(kind);
            lblEsp32Result.Text = busy;
            var th = new Thread(new ThreadStart(delegate
            {
                string msg;
                bool cancelled = false;
                Log("esp32 ui: " + busy);
                try { msg = work(); }
                catch (Exception ex)
                {
                    if (Esp32IsCancel(ex))
                    {
                        cancelled = true;
                        msg = Lang.T("已取消连接，自动重连已停；点「连接选中板子」恢复", "Connection cancelled and auto-reconnect stopped; click Connect selected board to resume");
                    }
                    else msg = esp32FailHint(Lang.T("失败：", "Failed: ") + ex.Message);
                }
                Esp32LastResult = msg;
                Log("esp32 ui result: " + msg);
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        esp32ShownResult = msg;
                        lblEsp32Result.Text = msg;
                        esp32SetBusy("");
                        if (onDone != null && !cancelled && !msg.StartsWith("失败") && !msg.StartsWith("Failed")) onDone();
                        esp32RefreshStatus();
                        esp32ApplyButtons();
                        showToast(Lang.T("ESP32 板子", "ESP32 Board"), msg,
                            cancelled ? ToastKind.Info :
                            (msg.StartsWith("失败") || msg.StartsWith("Failed")) ? ToastKind.Error : ToastKind.Success);
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        // 扫描一轮（自动/手动共用）。自动扫描已连接时跳过；
        // 手动扫描任何状态都执行，与连接解耦。
        // 自动选中：已连接 > 上次使用 > 信号最强；刷新不跳已有选中。
        Action<bool> esp32ScanOnce = delegate(bool manual)
        {
            if (esp32Scanning || !pageEsp32.Visible) return;
            if (esp32BusyKind == "connect" || esp32BusyKind == "forget")
            {
                if (manual) lblEsp32Result.Text = esp32BusyKind == "connect"
                    ? Lang.T("正在连接，等它结束再扫描。", "Connecting; wait for it to finish before scanning.")
                    : Lang.T("正在清除配对记录，等它结束再扫描。", "Clearing pairing record; wait for it to finish before scanning.");
                return;
            }
            if (!manual && Esp32IsConnected())
            {
                esp32AutoScanActive = false;
                lblEsp32ListTitle.Text = Lang.T("已连接板子，不自动扫描；可点「扫描板子」手动扫描", "Board connected; auto-scan off. Use Scan boards to scan manually");
                return;
            }
            esp32Scanning = true;
            esp32ApplyButtons();
            if (manual) lblEsp32Result.Text = Lang.T("扫描中…", "Scanning…");
            lblEsp32ListTitle.Text = manual
                ? Lang.T("附近的板子（手动扫描中…），选中一块再操作", "Nearby boards (manual scan…), select one to operate")
                : Lang.T("附近的板子（自动扫描中，30 秒内没扫到自动停），选中一块再操作", "Nearby boards (auto-scan, stops after 30s), select one to operate");
            var th = new Thread(new ThreadStart(delegate
            {
                List<Esp32BoardInfo> boards = null;
                string err = null;
                try { boards = Esp32ScanBoards(4000); }
                catch (Exception ex) { err = ex.Message; }
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        esp32Scanning = false;
                        esp32LastScanEnd = DateTime.Now;
                        esp32ApplyButtons();
                        if (err != null)
                        {
                            if (!esp32Busy)
                            {
                                lblEsp32Result.Text = esp32FailHint(Lang.T("扫描失败：", "Scan failed: ") + err);
                                if (manual) showToast(Lang.T("ESP32 板子", "ESP32 Board"), lblEsp32Result.Text, ToastKind.Error);
                            }
                            return;
                        }
                        var prev = esp32Selected();
                        ulong prevAddr = prev != null ? prev.Addr : 0;
                        esp32Boards.Clear();
                        esp32List.Items.Clear();
                        string selKey = null;
                        try
                        {
                            var st = Esp32LoadState();
                            st.TryGetValue("selected", out selKey);
                        }
                        catch { }
                        // 已连接板子不广播 CLI、可能扫不到：合成保留它的已连接条目，
                        // 扫描结果不能把已连接条目清掉或把状态改成未连接。
                        if (Esp32IsConnected() && Esp32BoardName.Length > 0 &&
                            !boards.Exists(delegate(Esp32BoardInfo x) { return x.Name == Esp32BoardName; }))
                        {
                            ulong keepAddr = prevAddr;
                            if (keepAddr == 0 && selKey != null)
                                ulong.TryParse(selKey, System.Globalization.NumberStyles.HexNumber,
                                    null, out keepAddr);
                            var keep = new Esp32BoardInfo();
                            keep.Addr = keepAddr;
                            keep.CliAddr = keepAddr;
                            keep.AddrIsCli = true;
                            keep.Name = Esp32BoardName;
                            keep.Rssi = 0;
                            keep.Paired = true;
                            boards.Insert(0, keep);
                        }
                        int pick = -1;
                        for (int i = 0; i < boards.Count; i++)
                        {
                            var b = boards[i];
                            esp32Boards.Add(b);
                            bool isConnected = Esp32IsConnected() && b.Name == Esp32BoardName;
                            esp32List.Items.Add(esp32BoardItemText(b, isConnected));
                            if (prevAddr != 0 && b.Addr == prevAddr) pick = i;
                        }
                        if (pick < 0)
                        {
                            // 已连接优先，其次上次使用，再其次信号最强（列表已按信号排）
                            for (int i = 0; i < boards.Count && pick < 0; i++)
                                if (Esp32IsConnected() && boards[i].Name == Esp32BoardName) pick = i;
                            for (int i = 0; i < boards.Count && pick < 0; i++)
                                if (selKey != null && Esp32AddrKey(boards[i].Addr) == selKey) pick = i;
                            if (boards.Count > 0 && pick < 0) pick = 0;
                        }
                        if (pick >= 0) esp32List.SelectedIndex = pick;
                        if (boards.Count > 0)
                        {
                            esp32AutoScanActive = false;  // 扫到了就停自动扫
                            lblEsp32ListTitle.Text = Esp32IsConnected()
                                ? Lang.T("附近的板子（已连接板子保留在列表中），可点「扫描板子」手动刷新", "Nearby boards (connected board kept in list); use Scan boards to refresh")
                                : Lang.T("附近的板子（已停止自动扫描，可点「扫描板子」手动刷新），选中一块再操作", "Nearby boards (auto-scan stopped; use Scan boards to refresh), select one to operate");
                        }
                        else if (!esp32AutoScanActive || DateTime.Now >= esp32AutoScanDeadline)
                        {
                            esp32AutoScanActive = false;
                            lblEsp32ListTitle.Text = Lang.T("附近的板子（自动扫描已停止，可点「扫描板子」手动扫描），选中一块再操作", "Nearby boards (auto-scan stopped; use Scan boards), select one to operate");
                            lblEsp32Result.Text = Lang.T("没扫到板子。检查：板子有没有供电、板子屏幕点「控制 → 配对电脑」、把板子靠近电脑，然后点「扫描板子」。", "No boards found. Check board power, tap Control → Pair PC on the board screen, move it closer, then click Scan boards.");
                        }
                        if (manual && !esp32Busy)
                        {
                            if (boards.Count > 0)
                            {
                                lblEsp32Result.Text = Lang.F("扫描完成：扫到 {0} 块板子，选中一块再操作。", "Scan complete: {0} boards found; select one to operate.", boards.Count);
                                esp32ShownResult = lblEsp32Result.Text;
                            }
                            showToast(Lang.T("ESP32 板子", "ESP32 Board"),
                                boards.Count > 0 ? Lang.F("扫描完成：扫到 {0} 块板子", "Scan complete: {0} boards found", boards.Count) : Lang.T("没扫到板子", "No boards found"),
                                boards.Count > 0 ? ToastKind.Success : ToastKind.Warning);
                        }
                        esp32RefreshStatus();
                        esp32ApplyButtons();
                    }));
                }
                catch { esp32Scanning = false; }
            }));
            th.IsBackground = true;
            th.Start();
        };
        esp32PageShown = delegate
        {
            if (Esp32IsConnected())
            {
                esp32AutoScanActive = false;
                lblEsp32ListTitle.Text = Lang.T("已连接板子，不自动扫描；可点「扫描板子」手动扫描", "Board connected; auto-scan off. Use Scan boards to scan manually");
                esp32RefreshStatus();
                return;
            }
            // 首次进页自动扫描，30 秒窗口
            esp32AutoScanActive = true;
            esp32AutoScanDeadline = DateTime.Now.AddSeconds(30);
            esp32ScanOnce(false);
        };

        Func<string, ModernButton> esp32Btn = delegate(string text)
        {
            var btn = new ModernButton();
            btn.Text = text;
            esp32Buttons.Add(btn);
            esp32Card.Controls.Add(btn);
            return btn;
        };

        // 一个主按钮：已配对直接连，没配对/记录失效自动配对（板子开「配对电脑」窗）。
        var esp32ConnectBtn = esp32Btn("连接选中板子");
        esp32ConnectBtn.Kind = ButtonKind.Primary;
        esp32ConnectBtn.Location = new Point(22, 228);
        esp32ConnectBtn.Size = new Size(220, 42);
        esp32ConnectBtn.Click += delegate
        {
            var b = esp32Selected();
            if (b == null)
            {
                lblEsp32Result.Text = Lang.T("还没扫到板子，等自动扫描刷新，或点「扫描板子」。", "No boards yet; wait for auto-scan or click Scan boards.");
                showToast(Lang.T("ESP32 板子", "ESP32 Board"), lblEsp32Result.Text, ToastKind.Warning);
                return;
            }
            if (Esp32IsConnected() && b.Name == Esp32BoardName)
            {
                lblEsp32Result.Text = Lang.F("已连接 {0}，不用重复连接。", "Already connected to {0}.", b.Name);
                showToast(Lang.T("ESP32 板子", "ESP32 Board"), lblEsp32Result.Text, ToastKind.Info);
                return;
            }
            esp32Run("connect", Lang.F("连接 {0} 中…", "Connecting to {0}…", b.Name),
                delegate { return Esp32ConnectBoard(b); }, null);
        };

        var esp32DiscBtn = esp32Btn("断开");
        esp32DiscBtn.Kind = ButtonKind.Secondary;
        esp32DiscBtn.Location = new Point(256, 228);
        esp32DiscBtn.Size = new Size(110, 42);
        esp32DiscBtn.Click += delegate
        {
            // 连接进行中（手动/自动/指令）：这个按钮是「取消连接」，
            // 点了立即停尝试并停自动重连，不等超时。
            if (esp32BusyKind == "connect" || Esp32IsConnecting())
            {
                esp32Cancelling = true;
                Esp32CancelConnect();
                lblEsp32Result.Text = Lang.T("正在取消连接…", "Cancelling connection…");
                esp32ApplyButtons();
                return;
            }
            if (esp32Busy) return;
            if (!Esp32IsConnected())
            {
                // 自动重连等待中：取消重连，停自动重连等手动再连
                Esp32CancelConnect();
                esp32ShownResult = Esp32LastResult;
                lblEsp32Result.Text = Lang.T("已取消自动重连，点「连接选中板子」手动连接。", "Auto-reconnect cancelled; click Connect selected board to connect manually.");
                showToast(Lang.T("ESP32 板子", "ESP32 Board"), lblEsp32Result.Text, ToastKind.Info);
                esp32RefreshStatus();
                esp32ApplyButtons();
                return;
            }
            esp32Run("disconnect", Lang.T("断开中…", "Disconnecting…"), delegate
            {
                Esp32Disconnect();
                return Esp32LastResult;
            }, null);
        };

        var esp32PingBtn = esp32Btn("测试 ping");
        esp32PingBtn.Kind = ButtonKind.Secondary;
        esp32PingBtn.Location = new Point(380, 228);
        esp32PingBtn.Size = new Size(140, 42);
        esp32PingBtn.Click += delegate
        {
            esp32Run("ping", Lang.T("ping 中…", "Pinging…"), delegate
            {
                return "ping -> " + Esp32Ping(delegate(string msg)
                {
                    try { form.BeginInvoke(new Action(delegate { lblEsp32Result.Text = msg; })); } catch { }
                });
            }, null);
        };

        var esp32ForgetBtn = esp32Btn("清除配对记录");
        esp32ForgetBtn.Kind = ButtonKind.Secondary;
        esp32ForgetBtn.Location = new Point(534, 228);
        esp32ForgetBtn.Size = new Size(180, 42);
        esp32ForgetBtn.Click += delegate
        {
            var b = esp32Selected();
            if (b == null)
            {
                lblEsp32Result.Text = Lang.T("还没选中板子，等自动扫描刷新后再清除。", "No board selected yet; wait for auto-scan before clearing.");
                showToast(Lang.T("ESP32 板子", "ESP32 Board"), lblEsp32Result.Text, ToastKind.Warning);
                return;
            }
            confirmOverlay.ShowConfirm(Lang.T("清除配对记录", "Clear pairing record"),
                Lang.F("清除 {0} 的配对记录？\r\n清除后会断开连接，下次连接需要板子屏幕点「控制 → 配对电脑」重新配对。",
                       "Clear the pairing record for {0}?\r\nThis disconnects the board; next time, tap Control → Pair PC on the board screen to pair again.",
                       b.Name),
                delegate(bool yes)
                {
                    if (!yes)
                    {
                        lblEsp32Result.Text = Lang.T("已取消清除配对记录。", "Clearing pairing record cancelled.");
                        return;
                    }
                    esp32Run("forget", Lang.F("清除 {0} 配对记录中…", "Clearing pairing record for {0}…", b.Name),
                        delegate { return Esp32ForgetBoard(b); },
                        delegate
                        {
                            // 列表里这块板子立刻改未配对，状态同步刷新
                            b.Paired = false;
                            int idx = esp32Boards.IndexOf(b);
                            if (idx >= 0 && idx < esp32List.Items.Count)
                                esp32List.Items[idx] = esp32BoardItemText(b, false);
                        });
                });
        };

        var esp32ScanBtn = esp32Btn("扫描板子");
        esp32ScanBtn.Kind = ButtonKind.Secondary;
        esp32ScanBtn.Location = new Point(728, 228);
        esp32ScanBtn.Size = new Size(150, 42);
        esp32ScanBtn.Click += delegate
        {
            // 手动扫描任何状态可点，已连接也不禁用：扫描跟连接没关系。
            esp32AutoScanActive = false;
            esp32ScanOnce(true);
        };

        // 按钮文字/禁用统一按状态走：点击立刻变进行中（省略号随每秒刷新
        // 动画），相关按钮禁用防重复点，连接中「断开」变「取消连接」可点；
        // 每秒刷新只调用这里重算，不覆盖进行中状态。
        esp32ApplyButtons = delegate
        {
            bool connecting = esp32BusyKind == "connect" || Esp32IsConnecting();
            bool connected = Esp32IsConnected();
            string dots = new string('.', esp32Tick % 3 + 1);
            bool otherBusy = esp32Busy && esp32BusyKind != "connect";

            esp32ConnectBtn.Text = connecting ? Lang.T("连接中", "Connecting") + dots
                : connected ? Lang.T("已连接", "Connected") : Lang.T("连接选中板子", "Connect selected board");
            esp32ConnectBtn.Enabled = !connecting && !connected && !otherBusy;

            if (esp32Cancelling)
            {
                esp32DiscBtn.Text = Lang.T("取消中", "Cancelling") + dots;
                esp32DiscBtn.Enabled = false;
            }
            else if (connecting)
            {
                esp32DiscBtn.Text = Lang.T("取消连接", "Cancel connect");
                esp32DiscBtn.Enabled = true;
            }
            else if (esp32BusyKind == "disconnect")
            {
                esp32DiscBtn.Text = Lang.T("断开中", "Disconnecting") + dots;
                esp32DiscBtn.Enabled = false;
            }
            else if (connected)
            {
                esp32DiscBtn.Text = Lang.T("断开", "Disconnect");
                esp32DiscBtn.Enabled = !otherBusy;
            }
            else if (Esp32StateText == "重连中" || Esp32StateText == "重连失败")
            {
                esp32DiscBtn.Text = Lang.T("取消重连", "Cancel reconnect");
                esp32DiscBtn.Enabled = !otherBusy;
            }
            else
            {
                esp32DiscBtn.Text = Lang.T("断开", "Disconnect");
                esp32DiscBtn.Enabled = false;
            }

            esp32PingBtn.Text = esp32BusyKind == "ping" ? Lang.T("ping 中", "Pinging") + dots : Lang.T("测试 ping", "Test ping");
            esp32PingBtn.Enabled = !esp32Busy && !connecting;

            esp32ForgetBtn.Text = esp32BusyKind == "forget" ? Lang.T("清除中", "Clearing") + dots : Lang.T("清除配对记录", "Clear pairing record");
            esp32ForgetBtn.Enabled = !esp32Busy && !connecting;

            esp32ScanBtn.Text = esp32Scanning ? Lang.T("扫描中", "Scanning") + dots : Lang.T("扫描板子", "Scan boards");
            esp32ScanBtn.Enabled = !esp32Scanning &&
                esp32BusyKind != "connect" && esp32BusyKind != "forget" && !connecting;

            esp32List.Enabled = esp32BusyKind != "forget";
            foreach (var btn in esp32Buttons) btn.Invalidate();
        };
        esp32ApplyButtons();

        esp32List.DoubleClick += delegate
        {
            var b = esp32Selected();
            if (b == null || esp32Busy) return;
            if (Esp32IsConnected() && b.Name == Esp32BoardName)
            {
                lblEsp32Result.Text = Lang.F("已连接 {0}，不用重复连接。", "Already connected to {0}.", b.Name);
                return;
            }
            esp32Run("connect", Lang.F("连接 {0} 中…（没配对会自动配对，先开板子「配对电脑」窗）", "Connecting to {0}… (pairs automatically if needed; open Pair PC on the board first)", b.Name),
                delegate { return Esp32ConnectBoard(b); }, null);
        };

        // ================= 投屏页 =================
        addHeader(pageAirPlay, "UxPlay投屏", "UxPlay Mirroring",
            "手机 AirPlay 镜像到电脑。组件单独下载，小助手负责检测和启停。",
            "Mirror your phone via AirPlay; the helper detects and controls the component.");
        var airCard = new CardPanel();
        airCard.Location = new Point(16, 68);
        airCard.Size = new Size(innerW, 116);
        pageAirPlay.Controls.Add(airCard);
        var lblAirState = UiEllipsisLabel(AirPlayStateShort(), UiTheme.H2, UiTheme.Text, 22, 18, 250);
        airCard.Controls.Add(lblAirState);
        var lblAirResult = UiEllipsisLabel(AirPlayDefaultHint(), UiTheme.Body, UiTheme.SubText, 292, 20, innerW - 314);
        airCard.Controls.Add(lblAirResult);

        ModernButton airStartBtn = null, airStopBtn = null, airUninstallBtn = null, airDlBtn = null, airResetBtn = null, airDiagBtn = null;

        Action<string, Func<string>> airRun = delegate(string busy, Func<string> work)
        {
            UiInteraction.SetEnabled(false, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airResetBtn, airDiagBtn);
            lblAirResult.Text = busy;
            UiInteraction.Run(form, null, work, delegate(string msg)
            {
                lblAirResult.Text = msg;
                lblAirState.Text = AirPlayStateShort();
                UiInteraction.SetEnabled(true, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airResetBtn, airDiagBtn);
                refresh();
            });
        };

        airStartBtn = new ModernButton();
        airStartBtn.Kind = ButtonKind.Primary;
        airStartBtn.Text = "启动/重启";
        airStartBtn.Location = new Point(22, 56);
        airStartBtn.Size = new Size(156, 42); // Start / Restart
        airStartBtn.Click += delegate { airRun(Lang.T("启动/重启中…", "Starting / restarting…"), delegate { return AirPlayRestart(); }); };
        airCard.Controls.Add(airStartBtn);

        airStopBtn = new ModernButton();
        airStopBtn.Kind = ButtonKind.Secondary;
        airStopBtn.Text = "停止投屏";
        airStopBtn.Location = new Point(174, 56);
        airStopBtn.Size = new Size(148, 42); // Stop mirroring
        airStopBtn.Click += delegate { airRun(Lang.T("停止中…", "Stopping…"), delegate { return AirPlayStop(); }); };
        airCard.Controls.Add(airStopBtn);

        airUninstallBtn = new ModernButton();
        airUninstallBtn.Kind = ButtonKind.Secondary;
        airUninstallBtn.Text = "卸载投屏";
        airUninstallBtn.Location = new Point(306, 56);
        airUninstallBtn.Size = new Size(128, 42);
        airUninstallBtn.Click += delegate
        {
            confirmOverlay.ShowConfirm(Lang.T("卸载投屏组件", "Uninstall mirroring component"),
                Lang.T("卸载投屏组件（UxPlay）？\r\n会停止投屏并删除 %LOCALAPPDATA%\\MuseHelper\\uxplay 目录，下次使用需重新一键安装。",
                       "Uninstall the mirroring component (UxPlay)?\r\nMirroring stops and %LOCALAPPDATA%\\MuseHelper\\uxplay is deleted; reinstall it next time you need it."),
                delegate(bool yes)
                {
                    if (!yes) return;
                    airRun(Lang.T("卸载中…", "Uninstalling…"), delegate { return AirPlayUninstall(); });
                });
        };
        airCard.Controls.Add(airUninstallBtn);

        airDlBtn = new ModernButton();
        airDlBtn.Kind = ButtonKind.Secondary;
        airDlBtn.Text = "一键安装UxPlay";
        airDlBtn.Location = new Point(22, 56);
        airDlBtn.Size = new Size(190, 42);
        airDlBtn.Click += delegate
        {
            airDlBtn.Enabled = false;
            airRun(Lang.T("下载投屏组件中… 0%", "Downloading mirroring component… 0%"), delegate
            {
                return AirPlayInstall(delegate(int pct)
                {
                    try { form.BeginInvoke(new Action(delegate {
                        lblAirResult.Text = pct < 0 ? Lang.T("解压安装中…", "Extracting and installing…") : Lang.F("下载投屏组件中… {0}%", "Downloading mirroring component… {0}%", pct);
                        if (pct >= 100 || pct < 0) airDlBtn.Enabled = true;
                    })); } catch { }
                });
            });
        };
        airCard.Controls.Add(airDlBtn);

        airResetBtn = new ModernButton();
        airResetBtn.Kind = ButtonKind.Secondary;
        airResetBtn.Text = "复位窗口";
        airResetBtn.Location = new Point(438, 56);
        airResetBtn.Size = new Size(136, 42); // Reset window
        airResetBtn.Click += delegate { lblAirResult.Text = AirPlayResetWindow(); };
        airCard.Controls.Add(airResetBtn);

        airDiagBtn = new ModernButton();
        airDiagBtn.Kind = ButtonKind.Secondary;
        airDiagBtn.Text = "投屏检测";
        airDiagBtn.Location = new Point(560, 56);
        airDiagBtn.Size = new Size(132, 42); // Diagnostics
        airDiagBtn.Click += delegate
        {
            UiInteraction.SetEnabled(false, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airResetBtn, airDiagBtn);
            lblAirResult.Text = Lang.T("检测中…", "Running diagnostics…");
            UiInteraction.Run(form, null, delegate { return AirPlayDiagnose(); }, delegate(string report)
            {
                UiInteraction.SetEnabled(true, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airResetBtn, airDiagBtn);
                lblAirResult.Text = Lang.T("检测完成，可复制诊断报告", "Diagnostics complete; the report can be copied");
                UiInteraction.ShowReport(form, Lang.T("投屏检测", "Mirroring diagnostics"), report);
            });
        };
        airCard.Controls.Add(airDiagBtn);

        // 投屏配置（UxPlay 本身没有界面，只有命令行参数；这里可调并保存，下次启动生效）
        var airCfgCard = new CardPanel();
        airCfgCard.Location = new Point(16, 202);
        airCfgCard.Size = new Size(innerW, 310);
        pageAirPlay.Controls.Add(airCfgCard);
        airCfgCard.Controls.Add(UiLabel("投屏设置", UiTheme.H3, UiTheme.Text, 22, 20, true));

        var airCfgLabels = new List<Label>();
        var airCfgCombos = new List<ModernComboBox>();
        var airCfgCols = new List<int>();
        Func<string, string[], string, int, int, ModernComboBox> airCfgCombo = delegate(string label, string[] items, string key, int x, int y)
        {
            var lab = UiLabel(label, UiTheme.LabelFont, UiTheme.SubText, x, y, true);
            airCfgCard.Controls.Add(lab);
            lab.Location = new Point(x, y + (32 - lab.Height) / 2);   // 名称与下拉框垂直居中
            var cb = new ModernComboBox();
            cb.Font = UiTheme.InputFont;
            cb.Location = new Point(x + 92, y);
            cb.Size = new Size(214, 34); // 英文长项尽量整行可见，弹出列表另行加宽
            foreach (string it in items) cb.Items.Add(it);
            regCombo(cb, items);
            cb.SelectedIndex = 0;
            airCfgCard.Controls.Add(cb);
            airCfgLabels.Add(lab);
            airCfgCombos.Add(cb);
            airCfgCols.Add(x < 100 ? 0 : (x < 500 ? 1 : 2));
            return cb;
        };
        // 投屏设置三列按卡片实际宽度均分铺满，右列右缘与卡内边距对齐，
        // 窗口拉宽时下拉框跟着变宽，英文长项不截断。
        relayoutActions.Add(delegate
        {
            int pad = (int)Math.Round(18 * layoutSx);
            int gap = (int)Math.Round(14 * layoutSx);
            int colW = (airCfgCard.Width - pad * 2 - gap * 2) / 3;
            int labelW = (int)Math.Round(88 * layoutSx);
            for (int i = 0; i < airCfgCombos.Count; i++)
            {
                int colX = pad + airCfgCols[i] * (colW + gap);
                airCfgLabels[i].Left = colX;
                airCfgLabels[i].AutoSize = false;
                airCfgLabels[i].Width = labelW - (int)Math.Round(6 * layoutSx);
                airCfgLabels[i].AutoEllipsis = true;
                airCfgCombos[i].Left = colX + labelW;
                airCfgCombos[i].Width = Math.Max(120, colW - labelW);
            }
        });

        // 画质预设：最低 / 拉满（一键写一组配置）；手动微调任意一项 → 自动回到「自定义」
        bool presetSyncing = false;
        var cbPreset = airCfgCombo("画质预设", new string[] { "自定义", "最低（流畅省流）", "拉满（最高画质）", "高质低负载（保时长）" }, "airplay_preset", 22, 50);
        Action markChanged = null;

        airCfgCard.Controls.Add(UiLabel("重启投屏生效", UiTheme.SmallBold, UiTheme.Text, 22, 102, true));
        var cbDecode = airCfgCombo("解码方式", new string[] { "自动（推荐）", "硬件解码", "软件解码" }, "airplay_decode", 22, 132);
        string decCfg = AirPlayCfg("airplay_decode", "auto");
        cbDecode.SelectedIndex = decCfg == "hw" ? 1 : (decCfg == "sw" ? 2 : 0);
        cbDecode.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_decode", cbDecode.SelectedIndex == 1 ? "hw" : (cbDecode.SelectedIndex == 2 ? "sw" : "auto"));
            lblAirResult.Text = Lang.T("解码方式已保存，下次启动投屏生效", "Decoding saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        var cbSync = airCfgCombo("延迟模式", new string[] { "低延迟流畅（推荐）", "音画同步（时间戳）" }, "airplay_sync", 342, 132);
        cbSync.SelectedIndex = AirPlayCfg("airplay_sync", "low") == "sync" ? 1 : 0;
        cbSync.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_sync", cbSync.SelectedIndex == 1 ? "sync" : "low");
            lblAirResult.Text = Lang.T("延迟模式已保存，下次启动投屏生效", "Latency mode saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        var cbFps = airCfgCombo("帧率", new string[] { "5 fps（保时长）", "10 fps", "15 fps", "30 fps（流畅推荐）", "60 fps" }, "airplay_fps", 662, 132);
        string[] fpsKeys = new string[] { "5", "10", "15", "30", "60" };
        int fpsIdx = Array.IndexOf(fpsKeys, AirPlayCfg("airplay_fps", "30"));
        cbFps.SelectedIndex = fpsIdx < 0 ? 3 : fpsIdx;
        cbFps.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_fps", fpsKeys[cbFps.SelectedIndex]);
            lblAirResult.Text = Lang.T("帧率已保存，下次启动投屏生效", "Frame rate saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        var cbSize = airCfgCombo("画面模式", new string[] { "竖屏 720p（推荐）", "竖屏填满 1080p", "横屏 1080p" }, "airplay_size", 22, 184);
        string sizeCfg = AirPlayCfg("airplay_size", "portrait720");
        cbSize.SelectedIndex = sizeCfg == "landscape" ? 2 : (sizeCfg == "portrait" ? 1 : 0);
        cbSize.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_size", cbSize.SelectedIndex == 2 ? "landscape" : (cbSize.SelectedIndex == 1 ? "portrait" : "portrait720"));
            lblAirResult.Text = Lang.T("画面模式已保存，下次启动投屏生效", "Picture mode saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        // 投屏音频：第二行，跟其它设置一样的下拉框。默认关（-as 0 只留视频流，也避免音画不同步）；想听声音再开。
        var cbAudio = airCfgCombo("投屏音频", new string[] { "关闭（推荐）", "开启" }, "airplay_audio", 342, 184);
        cbAudio.SelectedIndex = AirPlayCfg("airplay_audio", "off") == "on" ? 1 : 0;
        cbAudio.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_audio", cbAudio.SelectedIndex == 1 ? "on" : "off");
            lblAirResult.Text = Lang.T("投屏音频已保存，下次启动投屏生效", "Mirroring audio saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        // 窗口置顶：第二行（投屏音频右边）。跟其它命令行参数不同，这个是窗口属性，
        // 切换时立即对正在投屏的窗口生效（SetWindowPos），不重启投屏。
        airCfgCard.Controls.Add(UiLabel("立即生效", UiTheme.SmallBold, UiTheme.Text, 22, 228, true));
        var cbTopmost = airCfgCombo("窗口置顶", new string[] { "关闭（推荐）", "开启" }, "airplay_topmost", 22, 258);
        cbTopmost.SelectedIndex = AirPlayCfg("airplay_topmost", "off") == "on" ? 1 : 0;
        bool topmostSyncing = false;   // refresh 同步托盘改动时置位，避免回写
        cbTopmost.SelectedIndexChanged += delegate
        {
            if (topmostSyncing) return;
            bool on = cbTopmost.SelectedIndex == 1;
            WriteConfigValue("airplay_topmost", on ? "on" : "off");
            bool applied = AirPlayApplyTopmost(on);
            lblAirResult.Text = on
                ? (applied ? Lang.T("投屏窗口已置顶", "Mirroring window is now on top")
                           : Lang.T("已开启窗口置顶，投屏窗口出现后生效", "Always-on-top enabled; applies when the mirroring window appears"))
                : (applied ? Lang.T("投屏窗口已取消置顶", "Mirroring window is no longer on top")
                           : Lang.T("已关闭窗口置顶", "Always-on-top disabled"));
        };

        // 自适应屏幕：第二行（窗口置顶右边）。开启时后台 watcher 每 3 秒按画面内容方向
        // 自动把窗口切成横屏 800×420 / 竖屏 420×800（不改窗口位置）。
        var cbAutoOrient = airCfgCombo("自适应屏幕", new string[] { "开启（推荐）", "关闭" }, "airplay_auto_orient", 342, 258);
        cbAutoOrient.SelectedIndex = AirPlayCfg("airplay_auto_orient", "on") == "on" ? 0 : 1;
        cbAutoOrient.SelectedIndexChanged += delegate
        {
            bool on = cbAutoOrient.SelectedIndex == 0;
            WriteConfigValue("airplay_auto_orient", on ? "on" : "off");
            if (on)
            {
                try { IntPtr wh = FindUxPlayWindow(); if (wh != IntPtr.Zero) AirPlayAdaptOrientation(wh); } catch { }
                lblAirResult.Text = Lang.T("已开启自适应屏幕：窗口随画面方向切换", "Adaptive screen on: window follows picture orientation");
            }
            else lblAirResult.Text = Lang.T("已关闭自适应屏幕", "Adaptive screen off");
        };

        // 窗口尺寸：第二行第四格。切换立即改当前投屏窗口大小（按窗口现有方向，位置不动）。
        string[] winSizeKeys = new string[] { "small", "medium", "large", "xlarge", "huge" };
        var cbWinSize = airCfgCombo("窗口尺寸", new string[] { "小 420×800", "中 480×854（默认）", "大 540×960", "特大 560×996", "超大 600×1067" }, "airplay_winsize", 662, 258);
        int wsIdx = Array.IndexOf(winSizeKeys, AirPlayCfg("airplay_winsize", "medium"));
        cbWinSize.SelectedIndex = wsIdx < 0 ? 1 : wsIdx;
        cbWinSize.SelectedIndexChanged += delegate
        {
            string v = winSizeKeys[cbWinSize.SelectedIndex];
            WriteConfigValue("airplay_winsize", v);
            try { AirPlayApplyWindowSize(); } catch { }
            lblAirResult.Text = Lang.T("窗口尺寸已保存并立即生效：", "Window size saved and applied: ") + cbWinSize.SelectedItem.ToString();
            if (markChanged != null) markChanged();
        };

        // H.265 编码：第三行。UxPlay -h265（ScreenMultiCodec，HEVC 最高 4K）；改完下次启动投屏生效。
        var cbH265 = airCfgCombo("H.265 编码", new string[] { "关闭（H.264）", "开启（HEVC，默认）" }, "airplay_h265", 662, 184);
        cbH265.SelectedIndex = AirPlayCfg("airplay_h265", "on") == "on" ? 1 : 0;
        cbH265.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_h265", cbH265.SelectedIndex == 1 ? "on" : "off");
            lblAirResult.Text = Lang.T("H.265 已保存，下次启动投屏生效", "H.265 saved; applies next time mirroring starts");
            if (markChanged != null) markChanged();
        };

        markChanged = delegate
        {
            if (presetSyncing) return;
            bool matchMin = cbDecode.SelectedIndex == 0 && cbSync.SelectedIndex == 0 && cbFps.SelectedIndex == 3 && cbSize.SelectedIndex == 0
                && cbAudio.SelectedIndex == 0 && cbH265.SelectedIndex == 1 && cbWinSize.SelectedIndex == 1;
            bool matchMax = cbDecode.SelectedIndex == 0 && cbSync.SelectedIndex == 1 && cbFps.SelectedIndex == 4 && cbSize.SelectedIndex == 1
                && cbAudio.SelectedIndex == 1 && cbH265.SelectedIndex == 1 && cbWinSize.SelectedIndex == 1;
            // 高质低负载：1080p 保画质、5fps 砍编码量，H.265 + 自动解码 + 低延迟 + 关音频，保投屏时长
            bool matchLowLoad = cbDecode.SelectedIndex == 0 && cbSync.SelectedIndex == 0 && cbFps.SelectedIndex == 0 && cbSize.SelectedIndex == 1
                && cbAudio.SelectedIndex == 0 && cbH265.SelectedIndex == 1 && cbWinSize.SelectedIndex == 1;
            int idx = matchMin ? 1 : (matchMax ? 2 : (matchLowLoad ? 3 : 0));
            if (cbPreset.SelectedIndex != idx)
            {
                presetSyncing = true;
                cbPreset.SelectedIndex = idx;
                presetSyncing = false;
            }
        };
        cbPreset.SelectedIndexChanged += delegate
        {
            if (presetSyncing) return;
            int pi = cbPreset.SelectedIndex;
            if (pi == 0) return;
            presetSyncing = true;
            try
            {
                if (pi == 1)
                {
                    cbDecode.SelectedIndex = 0; cbSync.SelectedIndex = 0; cbFps.SelectedIndex = 3; cbSize.SelectedIndex = 0;
                    cbAudio.SelectedIndex = 0; cbH265.SelectedIndex = 1; cbWinSize.SelectedIndex = 1;
                }
                else if (pi == 2)
                {
                    cbDecode.SelectedIndex = 0; cbSync.SelectedIndex = 1; cbFps.SelectedIndex = 4; cbSize.SelectedIndex = 1;
                    cbAudio.SelectedIndex = 1; cbH265.SelectedIndex = 1; cbWinSize.SelectedIndex = 1;
                }
                else
                {
                    cbDecode.SelectedIndex = 0; cbSync.SelectedIndex = 0; cbFps.SelectedIndex = 0; cbSize.SelectedIndex = 1;
                    cbAudio.SelectedIndex = 0; cbH265.SelectedIndex = 1; cbWinSize.SelectedIndex = 1;
                }
            }
            finally { presetSyncing = false; }
            lblAirResult.Text = pi == 1
                ? Lang.T("已套用「最低」预设：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）",
                         "“Lowest” preset applied: stop then start mirroring to apply (window size applies now)")
                : (pi == 2
                    ? Lang.T("已套用「拉满」预设：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）",
                             "“Max” preset applied: stop then start mirroring to apply (window size applies now)")
                    : Lang.T("已套用「高质低负载」预设（1080p@5）：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）",
                             "“High quality / low load” preset applied (1080p@5): stop then start mirroring to apply (window size applies now)"));
        };
        markChanged();   // 启动时按当前配置显示对应预设（最低 / 拉满 / 自定义）

        // 提示卡：浅色底 + 深色文字，比原来灰色小字醒目
        var guideCard = new Panel();
        guideCard.BackColor = UiTheme.AccentSoft;
        guideCard.Location = new Point(16, 528);
        guideCard.Size = new Size(innerW, 240);
        pageAirPlay.Controls.Add(guideCard);
        guideCard.Controls.Add(UiLabel("提示", UiTheme.SmallBold, UiTheme.AccentLo, 18, 12, true));
        var lblAirGuide = UiLabel(AirPlayGuideText(), UiTheme.Body, UiTheme.Text, 18, 38, false);
        lblAirGuide.Size = new Size(innerW - 36, 190);
        guideCard.Controls.Add(lblAirGuide);
        var airHint = UiLabel(
            "指令通道也能发：airplay start / stop / status，结果写 muse-helper-out.txt。",
            UiTheme.Small, UiTheme.Muted, 16, 776, true);
        pageAirPlay.Controls.Add(airHint);

        string airLastState = "";

        // ================= 每秒刷新 =================
        refresh = delegate
        {
            foreach (Action relayout in relayoutActions)
            {
                try { relayout(); } catch { }
            }
            esp32RefreshStatus();
            // 自动扫描：仅进页后 30 秒窗口内、未连接时；扫到/超时/已连接都停
            if (pageEsp32.Visible && esp32AutoScanActive)
            {
                if (Esp32IsConnected() || DateTime.Now >= esp32AutoScanDeadline)
                {
                    esp32AutoScanActive = false;
                    lblEsp32ListTitle.Text = Esp32IsConnected()
                        ? Lang.T("已连接板子，不自动扫描；可点「扫描板子」手动扫描", "Board connected; auto-scan off. Use Scan boards to scan manually")
                        : Lang.T("附近的板子（自动扫描已停止，可点「扫描板子」手动扫描），选中一块再操作", "Nearby boards (auto-scan stopped; use Scan boards), select one to operate");
                }
                else if (!esp32Scanning && !esp32Busy &&
                         (DateTime.Now - esp32LastScanEnd).TotalSeconds >= 2)
                    esp32ScanOnce(false);
            }
            if (!pageEsp32.Visible) esp32AutoScanActive = false;  // 离开页面停扫
            esp32Tick++;
            if (!Esp32IsConnecting() && esp32BusyKind != "connect") esp32Cancelling = false;
            esp32ApplyButtons();
            string airStateNow = AirPlayStateShort();
            lblAirState.Text = airStateNow;
            if (airStateNow != airLastState)
            {
                airLastState = airStateNow;
                lblAirResult.Text = AirPlayDefaultHint();   // 状态变了 → 提示文字跟着同步
            }
            // 状态/操作随安装状态变：未安装 → 状态「未安装」+ 一键安装UxPlay；已安装 → 状态「未运行/运行中」+ 启动/重启、停止投屏、卸载投屏、复位窗口、投屏检测
            bool uxInstalled = UxPlayInstalled();
            bool uxRunning = uxInstalled && AirPlayRunning();
            lblAirState.ForeColor = !uxInstalled ? UiTheme.Muted : (uxRunning ? UiTheme.Success : UiTheme.Danger);
            lblAirResult.ForeColor = lblAirResult.Text.StartsWith("失败") || lblAirResult.Text.StartsWith("卸载失败") || lblAirResult.Text.StartsWith("Failed") || lblAirResult.Text.StartsWith("Uninstall failed") ? UiTheme.Danger : UiTheme.AccentLo;
            airDlBtn.Visible = !uxInstalled;
            airStartBtn.Visible = uxInstalled;
            airStopBtn.Visible = uxInstalled;
            airUninstallBtn.Visible = uxInstalled;
            airResetBtn.Visible = uxInstalled;
            int airBtnY = (int)Math.Round(56 * layoutSy);
            if (uxInstalled)
            {
                // 五个按钮按实际卡宽均分间距铺满整行，窗口越宽间距越舒展
                Control[] airBs = { airStartBtn, airStopBtn, airUninstallBtn, airResetBtn, airDiagBtn };
                int airPad = (int)Math.Round(22 * layoutSx);
                int airTotal = 0;
                foreach (Control b in airBs) airTotal += b.Width;
                int airGap = Math.Max((int)Math.Round(10 * layoutSx),
                    (airCard.Width - airPad * 2 - airTotal) / (airBs.Length - 1));
                int airX = airPad;
                for (int bi = 0; bi < airBs.Length; bi++)
                {
                    Point loc = new Point(airX, airBtnY);
                    if (airBs[bi].Location != loc) airBs[bi].Location = loc;
                    airX += airBs[bi].Width + airGap;
                }
            }
            else
            {
                Point dlLoc = new Point((int)Math.Round(22 * layoutSx), airBtnY);
                if (airDlBtn.Location != dlLoc) airDlBtn.Location = dlLoc;
            }
            // 托盘菜单也能改「窗口置顶」，这里把下拉框同步成配置里的值（改值时不再回写）
            bool topCfg = AirPlayCfg("airplay_topmost", "off") == "on";
            if ((cbTopmost.SelectedIndex == 1) != topCfg)
            {
                topmostSyncing = true;
                cbTopmost.SelectedIndex = topCfg ? 1 : 0;
                topmostSyncing = false;
            }
            RefreshQueueHealth();
            int queue = QueueCount;

            // ---- 首页运行状态：一个状态表达 + 暂停按钮 + 机器身份 ----
            string operatorText = "";
            try { operatorText = CurrentOperatorText() ?? ""; } catch { }
            bool operatorIdle = operatorText.Length == 0 ||
                operatorText == "空闲" || operatorText == "Idle";
            lblHeroIdentity.Text = MachineIdentityText() + "  ·  v" + Version;
            if (IsQueueStuck())
            {
                lblHeroTitle.Text = Lang.F("队列堵住 {0}s", "Queue stuck {0}s", QueueWaitSec);
                lblHeroTitle.ForeColor = UiTheme.Danger;
            }
            else if (Paused)
            {
                lblHeroTitle.Text = Lang.T("已暂停", "Paused");
                lblHeroTitle.ForeColor = UiTheme.Warning;
            }
            else
            {
                lblHeroTitle.Text = Lang.T("运行中", "Running");
                lblHeroTitle.ForeColor = Color.FromArgb(22, 130, 84);
            }
            pauseBtn.Text = Paused ? Lang.T("已暂停 · 点击恢复", "Paused · Resume")
                                   : Lang.T("暂停执行", "Pause");
            pauseBtn.Glyph = Paused ? "" : "";
            pauseBtn.Kind = Paused ? ButtonKind.Danger : ButtonKind.Secondary;
            // 暂停按钮紧跟运行状态右边，测试模式标再往右
            // 按钮收窄到内容适配宽度（图标+文字+内边距），不占满一截
            pauseBtn.Width = TextRenderer.MeasureText(pauseBtn.Text,
                pauseBtn.Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width +
                (int)Math.Round(58 * layoutSx);
            copyCardBtn.Width = TextRenderer.MeasureText(copyCardBtn.Text,
                copyCardBtn.Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width +
                (int)Math.Round(58 * layoutSx);
            copyCardBtn.Left = hero.Width - copyCardBtn.Width -
                (int)Math.Round(22 * layoutSx);
            pauseBtn.Left = lblHeroTitle.Left + lblHeroTitle.Width +
                (int)Math.Round(18 * layoutSx);
            pauseBtn.Top = Math.Max(0, lblHeroTitle.Top -
                (int)Math.Round(2 * layoutSy));
            pauseBtn.Invalidate();
            if (heroTestTag.Visible)
            {
                heroTestTag.Left = pauseBtn.Left + pauseBtn.Width +
                    (int)Math.Round(14 * layoutSx);
                heroTestTag.Top = pauseBtn.Top +
                    Math.Max(0, (pauseBtn.Height - heroTestTag.Height) / 2);
            }
            int heroTextW = Math.Max(200, copyCardBtn.Left - lblHeroIdentity.Left -
                (int)Math.Round(16 * layoutSx));
            if (lblHeroIdentity.Width != heroTextW) lblHeroIdentity.Width = heroTextW;

            // ---- 首页当前执行指令序列：一行说清执行什么、队列几个 ----
            string execText;
            if (Paused)
                execText = Lang.T("已暂停 · 全部指令拒绝执行",
                                  "Paused · all commands rejected");
            else if (operatorIdle)
                execText = queue > 0
                    ? Lang.F("空闲 · 队列 {0} 条", "Idle · queue {0}", queue)
                    : Lang.T("空闲 · 队列 0 条", "Idle · queue empty");
            else
                execText = Lang.F("正在执行：{0} · 队列 {1} 条",
                                  "Running: {0} · queue {1}", operatorText, queue);
            if (QueueBlockedReason.Length > 0)
                execText += Lang.F(" · 队头 {0} 已等 {1}s",
                                   " · head {0} waited {1}s", QueueHead, QueueWaitSec);
            execValueLabel.Text = execText;
            execValueLabel.Left = execTitle.Left + execTitle.Width +
                (int)Math.Round(20 * layoutSx);
            execValueLabel.Width = Math.Max(120,
                clearQueueBtn.Left - execValueLabel.Left -
                (int)Math.Round(16 * layoutSx));
            execValueLabel.Top = execTitle.Top +
                (int)Math.Round(2 * layoutSy);

            // ---- 智能体数据（首页列表 / 智能体页 / 日志筛选共用一次取数） ----
            List<BrainInfo> brainsNow = safeBrains();
            int onlineCount = 0;
            foreach (BrainInfo b in brainsNow) if (b.Online) onlineCount++;
            // 首页只显示最近活跃的 5 个（按最近活跃降序）
            var homeBrains = new List<BrainInfo>(brainsNow);
            homeBrains.Sort(delegate(BrainInfo a, BrainInfo b)
            {
                return b.LastActiveUnix.CompareTo(a.LastActiveUnix);
            });
            if (homeBrains.Count > 5) homeBrains.RemoveRange(5, homeBrains.Count - 5);
            if (homeBrainVisible != homeBrains.Count)
            {
                homeBrainVisible = homeBrains.Count;
                if (applyLayoutRef != null) applyLayoutRef();
            }
            ovBrainCount.Text = Lang.F("共 {0} 个 · {1} 个在线",
                "{0} agents · {1} online", brainsNow.Count, onlineCount);
            ovBrainManage.Left = ovBrainCard.Width -
                (int)Math.Round(22 * layoutSx) - ovBrainManage.Width;
            ovBrainCount.Left = ovBrainManage.Left -
                (int)Math.Round(18 * layoutSx) - ovBrainCount.Width;
            for (int bi = 0; bi < 5; bi++)
            {
                if (bi < homeBrains.Count)
                {
                    BrainInfo b = homeBrains[bi];
                    ovBrainDots[bi].Visible = true;
                    ovBrainDots[bi].BackColor = ParseBrainColor(b.ColorHex);
                    ovBrainDots[bi].Region = new Region(new System.Drawing.Drawing2D.GraphicsPath());
                    using (var gp = new System.Drawing.Drawing2D.GraphicsPath())
                    {
                        gp.AddEllipse(0, 0, ovBrainDots[bi].Width, ovBrainDots[bi].Height);
                        ovBrainDots[bi].Region = new Region(gp);
                    }
                    ovBrainRows[bi].Text = b.Name ?? "";
                    ovBrainCols[bi, 0].Text = ChannelDisplayName(b.Channel);
                    ovBrainCols[bi, 1].Text = b.Online ? Lang.T("在线", "Online") : Lang.T("离线", "Offline");
                    ovBrainCols[bi, 2].Text = b.LastActiveUnix > 0
                        ? Lang.F("最近活跃 {0}", "Last active {0}", UnixLocalText(b.LastActiveUnix)) : "—";
                    ovBrainCols[bi, 3].Text = Lang.F("累计指令 {0} 条", "{0} commands", b.CommandCount);
                    ovBrainRows[bi].ForeColor = b.Online ? UiTheme.Text : UiTheme.Muted;
                    for (int ci = 0; ci < 4; ci++)
                    {
                        ovBrainCols[bi, ci].Visible = true;
                        ovBrainCols[bi, ci].ForeColor = b.Online ? UiTheme.SubText : UiTheme.Muted;
                    }
                }
                else
                {
                    ovBrainDots[bi].Visible = false;
                    for (int ci = 0; ci < 4; ci++) ovBrainCols[bi, ci].Visible = false;
                    ovBrainRows[bi].Text = bi == 0 && homeBrains.Count == 0
                        ? Lang.T("还没有智能体接入，点「接入智能体」把配对码给它即可", "No agents yet; use Connect Agent to give it the pairing code") : "";
                }
            }

            // ---- 首页最近活动（最底 5 条） ----
            if (clearQueueBtn.Enabled != (queue > 0))
            {
                clearQueueBtn.Enabled = queue > 0;
                clearQueueBtn.Invalidate();
            }
            List<string> recent = RecentActivity(24);
            for (int ai = 0; ai < 24; ai++)
            {
                activityRows[ai].Text = ai < recent.Count ? recent[ai]
                    : (ai == 0 ? Lang.T("还没有活动记录", "No activity yet") : "");
                // 与日志页同色系（浅底版）：失败红/管理紫/警告橙/成功绿
                string line = activityRows[ai].Text;
                activityRows[ai].ForeColor =
                    line.IndexOf("[ERROR]") >= 0
                        ? Color.FromArgb(200, 60, 60)
                    : line.IndexOf("[WARN]") >= 0
                        ? UiTheme.Warning
                    : line.IndexOf("[ADMIN]") >= 0
                        ? Color.FromArgb(124, 93, 220)
                    : line.IndexOf(" OK") >= 0
                        ? Color.FromArgb(22, 130, 84)
                        : UiTheme.SubText;
            }

            // ---- 设置页同步 ----
            if (setAutostartToggle.Checked != AutostartCache) setAutostartToggle.Checked = AutostartCache;
            bool autoUpdateNow = AutoUpdateEnabled();
            if (setAutoUpdateToggle.Checked != autoUpdateNow) setAutoUpdateToggle.Checked = autoUpdateNow;
            lblUpdateState.Text = Lang.T("当前版本 v", "Version v") + Version + (LatestVersion != null ? Lang.T(" · 发现新版本 v", " · New version v") + LatestVersion : Lang.T(" · 已是最新", " · Up to date"));

            // ---- 通道页：两标签页状态（其他连接三行 + MQTT 状态胶囊） ----
            localStatusLabel.Text = safeChanStatus("local");
            uiTips.SetToolTip(localStatusLabel, localStatusLabel.Text);
            string pipeName = "";
            try { pipeName = PipeName ?? ""; } catch { }
            localPipeLabel.Text = pipeName.Length > 0
                ? Lang.F("管道名 {0}，关掉后本地智能体连不进来",
                         "Pipe {0}; turning it off blocks local agents", pipeName)
                : Lang.T("关掉后本地智能体连不进来", "Turning it off blocks local agents");
            uiTips.SetToolTip(localPipeLabel, localPipeLabel.Text);
            localToggle.Checked = safeChanEnabled("local");
            // Tailscale 行内按钮按状态走：未安装→一键安装（打开下载页），
            // 已安装未登录→去登录（拉起托盘程序），已登录→打开 Tailscale，
            // 状态下行显示 100.x 地址与监听端口 15299。
            string tsState = "";
            try { tsState = TailscaleStateText() ?? ""; } catch { }
            var tsAddrMatch = System.Text.RegularExpressions.Regex.Match(
                tsState, @"100\.\d+\.\d+\.\d+");
            bool tsLoggedIn = tsAddrMatch.Success;
            bool tsInstalled = false;
            try { tsInstalled = TailscaleInstalled(); } catch { }
            tsStatusLabel.Text = tsState.Length > 0
                ? tsState : safeChanStatus("tailscale");
            uiTips.SetToolTip(tsStatusLabel, tsStatusLabel.Text);
            tsSubLabel.Text = tsLoggedIn
                ? Lang.F("地址 {0} · 端口 15299{1}",
                         "Address {0} · port 15299{1}", tsAddrMatch.Value,
                         safeChanEnabled("tailscale") ? ""
                             : Lang.T("（通道已关）", " (channel off)"))
                : (tsInstalled
                    ? Lang.T("登录后智能体可用 100.x 地址直连这台电脑。",
                             "After signing in, agents can reach this PC at its 100.x address.")
                    : Lang.T("装好并登录后，这里会显示 100.x 地址。",
                             "Install and sign in; the 100.x address will show here."));
            uiTips.SetToolTip(tsSubLabel, tsSubLabel.Text);
            tsActionBtn.Text = !tsInstalled
                ? Lang.T("一键安装", "Install")
                : (tsLoggedIn ? Lang.T("打开 Tailscale", "Open Tailscale")
                              : Lang.T("去登录", "Sign in"));
            tsToggle.Checked = safeChanEnabled("tailscale");
            fileStatusLabel.Text = safeChanStatus("file");
            uiTips.SetToolTip(fileStatusLabel, fileStatusLabel.Text);
            // 文件兼容只显示指令文件路径文本，不放打开目录按钮。
            filePathLabel.Text = Lang.T("指令文件 ", "Command file ") + CmdFile;
            uiTips.SetToolTip(filePathLabel, CmdFile);
            fileToggle.Checked = safeChanEnabled("file");

            // ---- 通道页：远程连接 MQTT 状态胶囊 ----
            mqttToggle.Checked = safeChanEnabled("mqtt");
            string mqttStatus = safeChanStatus("mqtt");
            bool mqttOk = MqttState == "connected";
            bool mqttBad = MqttState == "bad-key" || MqttState == "disconnected";
            mqttStateTag.Set(mqttStatus,
                mqttOk ? UiTheme.SuccessSoft : (mqttBad ? UiTheme.DangerSoft : UiTheme.WarningSoft),
                mqttOk ? Color.FromArgb(22, 130, 84) : (mqttBad ? UiTheme.Danger : UiTheme.Warning));
            // 胶囊宽度随状态文案变，摆位交给 layoutChannels 按实际宽度重排。
            if (layoutChannels != null) layoutChannels();

            // 用户主动操作后的连接结果：提示一次（成功/失败），之后不再弹。
            if (pendingResult)
            {
                double waited = (DateTime.Now - pendingSince).TotalSeconds;
                if (mqttOk && waited > 1)
                {
                    pendingResult = false;
                    toast(Lang.T("Muse小助手", "Muse Helper"), Lang.F("MQTT 已连接（{0}）", "MQTT connected ({0})", pendingChannelName), ToolTipIcon.Info);
                }
                else if (mqttBad && waited > 3)
                {
                    pendingResult = false;
                    toast(Lang.T("Muse小助手", "Muse Helper"),
                        Lang.F("MQTT 连接异常（{0}）：{1}。检查 broker 配置，或换个预设试试。",
                               "MQTT connection error ({0}): {1}. Check the broker config or try another preset.",
                               pendingChannelName, mqttStatus),
                        ToolTipIcon.Error);
                }
                else if (waited > 30)
                {
                    pendingResult = false;
                    toast(Lang.T("Muse小助手", "Muse Helper"), Lang.F("MQTT 仍在尝试连接（{0}），状态看左侧「连接」页。", "MQTT is still connecting ({0}); see the Connections page for status.", pendingChannelName), ToolTipIcon.Warning);
                }
            }

            // ---- 智能体页：结构变化才重建卡片，活跃数据原地更新 ----
            // 签名只含结构字段（增删/改名/权限/通道/在线），指令数和最近活跃
            // 每秒都在变，进签名会让卡片不停重建、正在编辑的名字被冲掉。
            var sig = new System.Text.StringBuilder();
            foreach (BrainInfo b in brainsNow)
            {
                sig.Append(b.Id).Append('|').Append(b.Name).Append('|')
                   .Append(b.Permission).Append('|').Append(b.AllowedChannels).Append('|')
                   .Append(b.Channel).Append('|').Append(b.Online ? "1" : "0").Append(';');
            }
            string sigText = sig.ToString();
            // 容器宽变了重排网格列数（宽 3 列 / 窄 2 列）
            if (lastBrainGridW > 0 &&
                Math.Abs(brainScroll.ClientSize.Width - lastBrainGridW) > 8)
                brainSignature = null;
            // 只有正在改名/选权限时才推迟重建；鼠标悬停聚焦容器
            // （滚轮/PageDown 需要）不能把重建一直挡住
            Control brainFoc = form.ActiveControl;
            bool brainEditing = brainScroll.ContainsFocus &&
                (brainFoc is TextBox || brainFoc is ComboBox);
            if (sigText != brainSignature && !brainEditing)
            {
                brainSignature = sigText;
                rebuildBrains();
            }
            foreach (BrainInfo b in brainsNow)
            {
                Label[] fields;
                if (brainFieldLabels.TryGetValue(b.Id ?? "", out fields))
                {
                    fields[1].Text = ChannelDisplayName(b.Channel);
                    fields[2].Text = UnixLocalText(b.LastActiveUnix);
                    fields[3].Text = Lang.F("{0} 条（点击看日志）", "{0} (click for log)", b.CommandCount);
                }
                TagLabel tag;
                if (brainOnlineTags.TryGetValue(b.Id ?? "", out tag))
                {
                    tag.Set(b.Online ? Lang.T("在线", "Online") : Lang.T("离线", "Offline"),
                        b.Online ? UiTheme.SuccessSoft : Color.FromArgb(240, 242, 246),
                        b.Online ? Color.FromArgb(22, 130, 84) : UiTheme.Muted);
                }
            }
            brainCountLabel.Text = Lang.F("已配对智能体（{0}，在线 {1}）", "Paired agents ({0}, {1} online)", brainsNow.Count, onlineCount);
            brainEmptyCard.Visible = brainsNow.Count == 0;

            // ---- 日志页：智能体筛选下拉跟随智能体列表 ----
            bool comboStale = logBrainIds.Count != brainsNow.Count;
            if (!comboStale)
            {
                for (int bi = 0; bi < brainsNow.Count; bi++)
                    if (logBrainIds[bi] != (brainsNow[bi].Id ?? "")) { comboStale = true; break; }
            }
            if (comboStale && !logBrainCombo.Focused)
            {
                string keepId = logBrainCombo.SelectedIndex > 0 && logBrainCombo.SelectedIndex - 1 < logBrainIds.Count
                    ? logBrainIds[logBrainCombo.SelectedIndex - 1] : "";
                logBrainCombo.Items.Clear();
                logBrainCombo.Items.Add(Lang.T("全部智能体", "All agents"));
                logBrainIds.Clear();
                int keepIndex = 0;
                foreach (BrainInfo b in brainsNow)
                {
                    logBrainCombo.Items.Add(b.Name ?? "");
                    logBrainIds.Add(b.Id ?? "");
                    if ((b.Id ?? "") == keepId) keepIndex = logBrainIds.Count;
                }
                logBrainCombo.SelectedIndex = keepIndex;
            }
            if (pageLog.Visible) refreshLog();

            // ---- 配对浮层：倒计时；接入完成自动关闭，不再刷码 ----
            if (pairOverlay.Visible && pairCard.Visible && !pairAutoClosing)
            {
                int successSeq; string successName;
                lock (PairingLock) { successSeq = PairSuccessSeq; successName = PairSuccessName; }
                if (pairSuccessSeqAtOpen >= 0 && successSeq > pairSuccessSeqAtOpen)
                {
                    // 接入完成：短暂显示成功后自动关弹窗。配对码已被
                    // 消费、倒计时归零，这里绝不能再刷新码/复制新卡。
                    pairAutoClosing = true;
                    pairStatusLabel.Text = Lang.F("「{0}」已接入", "“{0}” connected", successName ?? "");
                    pairStatusLabel.ForeColor = Color.FromArgb(22, 130, 84);
                    pairCountLabel.Text = "";
                    pairAutoCloseTimer.Start();
                }
                else
                {
                    int left = 0;
                    try { left = PairingSecondsLeft(); } catch { }
                    if (pairKind == "local")
                    {
                        pairCountLabel.Text = "";
                    }
                    else if (left > 0)
                    {
                        pairCountLabel.Text = Lang.F("配对码 {0}:{1} 后过期", "Pairing code expires in {0}:{1}", left / 60, (left % 60).ToString("00"));
                        pairCountLabel.ForeColor = UiTheme.Warning;
                    }
                    else
                    {
                        // 过期自动换新码，免得主人对着死码等
                        try
                        {
                            showPairCode(RefreshPairingCode());
                            copyPairCard(pairKind, true);
                        }
                        catch { }
                        pairCountLabel.Text = Lang.T("配对码已刷新", "Pairing code refreshed");
                    }
                }
            }
        };

        // 语言切换即时生效：注册动作（组合框/提示/页眉几何）+ 动态文案
        // （refresh 每秒那套）+ 列表重建，全部已打开页面一起刷新，不重启。
        Action applyLanguage = delegate
        {
            form.Text = IsTestMode ? Lang.T("Muse小助手（测试）", "Muse Helper (Test)")
                                   : Lang.T("Muse小助手", "Muse Helper");
            foreach (Action a in i18nActions)
            {
                try { a(); } catch { }
            }
            brainSignature = null; // 智能体卡片按新语言重建
            int espSel = esp32List.SelectedIndex;
            for (int i = 0; i < esp32Boards.Count && i < esp32List.Items.Count; i++)
                esp32List.Items[i] = esp32BoardItemText(esp32Boards[i],
                    Esp32IsConnected() && esp32Boards[i].Name == Esp32BoardName);
            if (espSel >= 0 && espSel < esp32List.Items.Count)
                esp32List.SelectedIndex = espSel;
            lblEsp32ListTitle.Text = Lang.TranslateKnown(lblEsp32ListTitle.Text);
            lblEsp32Result.Text = Lang.TranslateKnown(lblEsp32Result.Text);
            lblAirState.Text = Lang.TranslateKnown(lblAirState.Text);
            lblAirResult.Text = Lang.TranslateKnown(lblAirResult.Text);
            lblAirGuide.Text = AirPlayGuideText();
            emqxStatusLabel.Text = Lang.TranslateKnown(emqxStatusLabel.Text);
            refresh();
            if (pageLog.Visible) refreshLog();
        };
        Lang.Changed += applyLanguage;
        form.FormClosed += delegate { Lang.Changed -= applyLanguage; };

        // 不用锚定：构造时父容器宽度未定，锚定距离算错会把卡片拉贴右边缘；
        // 统一由 applyLayout 按快照坐标重算，个别区域（MQTT 表单等）再按实际宽度细排。
        Func<Control, string, Control> findLabel = delegate(Control parent, string text)
        {
            foreach (Control c in parent.Controls)
                if (c is Label && (c.Text == text || c.Text == Lang.EnglishOf(text))) return c;
            return null;
        };
        // MQTT 表单两列按卡片实际宽度铺满：窗口拉宽时字段跟着变宽，
        // 不留右侧大片空白；标签与第二列左缘同步移动。
        Action layoutMqtt = delegate
        {
            int padX = (int)Math.Round(18 * layoutSx);
            int gapX = (int)Math.Round(20 * layoutSx);
            int cardW = Math.Max(400, cardConn.Width);
            int colW = (cardW - padX * 2 - gapX) / 2;
            int col2X = padX + colW + gapX;
            // Broker 行：Broker 框占满剩余宽，端口/TLS 靠右排
            int portW = (int)Math.Round(130 * layoutSx);
            int tlsW = (int)Math.Round(90 * layoutSx);
            int brokerW = Math.Max((int)Math.Round(260 * layoutSx),
                cardW - padX * 2 - portW - tlsW - gapX * 2);
            int portX = padX + brokerW + gapX;
            int tlsX = portX + portW + gapX;
            pubBrokerBox.Width = brokerW;
            pubPortBox.Left = portX; pubPortBox.Width = portW; pubTlsToggle.Left = tlsX;
            Control l;
            l = findLabel(cardConn, "端口"); if (l != null) l.Left = portX;
            l = findLabel(cardConn, "TLS 加密"); if (l != null) l.Left = tlsX;
            pubUserBox.Width = colW; pubTopicBox.Width = colW;
            pubPassBox.Left = col2X; pubPassBox.Width = colW;
            pubKeyBox.Left = col2X; pubKeyBox.Width = colW;
            l = findLabel(cardConn, "密码"); if (l != null) l.Left = col2X;
            l = findLabel(cardConn, "密钥"); if (l != null) l.Left = col2X;
            // EMQX 页（卡宽与公共页一致）
            apiBaseBox.Width = cardW - padX * 2;
            apiKeyBox.Width = colW; platformBox.Width = colW;
            apiSecretBox.Left = col2X; apiSecretBox.Width = colW;
            regionBox.Left = col2X; regionBox.Width = colW;
            l = findLabel(emqxCard, "API Secret"); if (l != null) l.Left = col2X;
            foreach (Control c in emqxCard.Controls)
                if (c is Label && (c.Text.StartsWith("区域") || c.Text.StartsWith("Region"))) c.Left = col2X;
            emqxBrokerBox.Width = brokerW;
            emqxPortBox.Left = portX; emqxPortBox.Width = portW; emqxTlsToggle.Left = tlsX;
            l = findLabel(emqxConnCard, "端口"); if (l != null) l.Left = portX;
            l = findLabel(emqxConnCard, "TLS 加密"); if (l != null) l.Left = tlsX;
            emqxUserBox.Width = colW; emqxTopicBox.Width = colW;
            emqxPassBox.Left = col2X; emqxPassBox.Width = colW;
            emqxKeyBox.Left = col2X; emqxKeyBox.Width = colW;
            l = findLabel(emqxConnCard, "密码"); if (l != null) l.Left = col2X;
            l = findLabel(emqxConnCard, "密钥"); if (l != null) l.Left = col2X;
        };

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += delegate { if (form.Visible) refresh(); };
        timer.Start();
        showPage(0);
        refresh();
        // ---------- 响应式布局：内容铺满可用空间 ----------
        // 控件按设计坐标（内容宽 1032）排好后快照原始位置/尺寸/字号；
        // 窗口变化时横向按可用宽拉伸、纵向按可用高伸展（见 applyLayout），
        // 从原始值重算不累积误差；矮窗口各页内部滚动，不裁切。
        var origBounds = new Dictionary<Control, float[]>();
        var inSidebar = new HashSet<Control>();
        Action<Control, bool> snapLayout = null;
        snapLayout = delegate(Control parent, bool sidebar)
        {
            foreach (Control c in parent.Controls)
            {
                if (c == toastBanner || c == confirmOverlay ||
                    c == pairOverlay) continue;
                bool sb = sidebar || c == side;
                if (sb) inSidebar.Add(c);
                origBounds[c] = new float[] { c.Left, c.Top, c.Width, c.Height,
                    c.Font != null ? c.Font.Size : UiTheme.Body.Size };
                if (c != brainScroll) snapLayout(c, sb);
            }
        };
        snapLayout(form, false);

        bool applyingLayout = false;
        Action applyLayout = delegate
        {
            if (applyingLayout) return;
            applyingLayout = true;
            try
            {
                int clientW = form.ClientSize.Width;
                int clientH = form.ClientSize.Height;
                double dpi = layoutDpi;
                // 侧栏固定逻辑宽 248（物理随 DPI），内容区占满剩余宽度：
                // 横向倍率 kx = 可用宽 / 设计内容宽 1032，卡片/列表随窗口拉伸铺满，
                // 不再等比缩小居中留两边空白（旧版界面小、内容挤中间的根源）。
                int sidebarW = (int)Math.Round(248 * dpi);
                if (sidebarW > clientW - 480) sidebarW = Math.Max(160, clientW - 480);
                side.Width = sidebarW;
                double avail = Math.Max(320, clientW - sidebarW);
                double kx = avail / 1032.0;
                int topH = 0;   // 无界面顶栏，内容区占满全高
                // 纵向倍率 ky：按可用高度伸展（设计内容高约 820 一屏装下），
                // 下限 0.92*DPI 保字高不被压扁（矮窗口改走各页内部滚动），
                // 上限 1.28*DPI 且不超 kx 的 1.15 倍，高窗口不把卡片拉变形。
                double ky = clientH / 884.0;
                double kyMin = 0.92 * dpi;
                double kyMax = Math.Min(1.28 * dpi, Math.Max(kyMin, kx * 1.15));
                if (ky < kyMin) ky = kyMin;
                if (ky > kyMax) ky = kyMax;
                // 字号倍率：只放大不缩小。默认窗口字号 = 设计字号（旧版被缩到约 0.8 倍），
                // 大窗口最多 +12%，125%/150% DPI 下 pt 本身已随系统放大，不再叠加缩小。
                double fontScale = Math.Min(kx, ky) / dpi;
                if (fontScale < 1.0) fontScale = 1.0;
                if (fontScale > 1.12) fontScale = 1.12;
                // 侧栏纵向单独算：矮窗口导航项压紧不溢出，底部提示另行贴底
                double sideKy = clientH / 896.0;
                if (sideKy < 0.80 * dpi) sideKy = 0.80 * dpi;
                if (sideKy > 1.08 * dpi) sideKy = 1.08 * dpi;
                layoutSx = kx; layoutSy = ky;
                form.SuspendLayout();
                foreach (var kv in origBounds)
                {
                    Control c = kv.Key;
                    float[] o = kv.Value;
                    if (c.Dock != DockStyle.None) continue;  // content/页面靠 Dock 铺满
                    bool sb = inSidebar.Contains(c);
                    double cx = sb ? dpi : kx;
                    double cy = sb ? sideKy : ky;
                    if (c is TagLabel) ((TagLabel)c).LayoutScale = cx;
                    if (c is ModernButton) ((ModernButton)c).LayoutScale = cx;
                    c.Location = new Point((int)Math.Round(o[0] * cx),
                                           (int)Math.Round(o[1] * cy));
                    bool autoSize = (c is Label) && ((Label)c).AutoSize;
                    if (!autoSize)
                        c.Size = new Size(Math.Max(1, (int)Math.Round(o[2] * cx)),
                                          Math.Max(1, (int)Math.Round(o[3] * cy)));
                    // 字号按 fontScale（只放大不缩小），四舍五入到整数 pt 不发虚
                    try
                    {
                        if (c.Font != null)
                        {
                            float newSize = (float)Math.Max(7.0, Math.Round(o[4] * fontScale));
                            if (Math.Abs(c.Font.Size - newSize) > 0.01f)
                            {
                                Font oldFont = c.Font;
                                c.Font = new Font(oldFont.FontFamily, newSize, oldFont.Style);
                                if (!UiTheme.IsSharedFont(oldFont) &&
                                    (c.Parent == null || !object.ReferenceEquals(oldFont, c.Parent.Font)))
                                    oldFont.Dispose();
                            }
                        }
                    }
                    catch { }
                }
                // 侧栏底部提示贴底（不随设计坐标飘到窗口外）
                sideVersionLabel.Location = new Point((int)Math.Round(24 * dpi),
                    clientH - (int)Math.Round(62 * dpi));
                sideHintLabel.Location = new Point((int)Math.Round(24 * dpi),
                    clientH - (int)Math.Round(38 * dpi));
                // 四个滚动内容区：高度 = 页眉之下剩余高度，铺满不溢出页底
                Panel[] bodies = new Panel[] { overviewBody, channelsBody, agentsBody, logBody };
                foreach (Panel body in bodies)
                {
                    int bodyTop = (int)Math.Round(66 * ky);
                    body.Location = new Point(0, bodyTop);
                    int pageH = body.Parent != null && body.Parent.ClientSize.Height > 100
                        ? body.Parent.ClientSize.Height : clientH - topH;
                    body.Size = new Size((int)Math.Round(avail),
                        Math.Max(160, pageH - bodyTop));
                }
                // 通道页标签条固定在页眉与内容区之间（66..124），
                // 内容区从标签条下方开始，滚动时标签不跟着走
                {
                    int chanTop = (int)Math.Round(132 * ky);
                    int pageH = pageChannels.ClientSize.Height > 100
                        ? pageChannels.ClientSize.Height : clientH - topH;
                    channelsBody.Location = new Point(0, chanTop);
                    channelsBody.Size = new Size((int)Math.Round(avail),
                        Math.Max(160, pageH - chanTop));
                }
                // 首页：智能体紧凑行（固定行高，最多最近活跃 5 个，
                // 不均分拉高）；最近活动占满剩余高度，能显示多少条
                // 显示多少，不留空白也不挤压上面。
                {
                    execCard.Top = (int)Math.Round(116 * ky);
                    ovBrainCard.Top = (int)Math.Round(192 * ky);
                    int visRows = Math.Max(1, homeBrainVisible);
                    int pitch = (int)Math.Round(34 * ky);
                    int rowsTop = (int)Math.Round(52 * ky);
                    ovBrainCard.Height = rowsTop + visRows * pitch +
                        (int)Math.Round(10 * ky);
                    for (int bi = 0; bi < 5; bi++)
                    {
                        int rowY = rowsTop + bi * pitch;
                        ovBrainRows[bi].Top = rowY;
                        {
                            int cardW = ovBrainCard.Width;
                            int[] colW = new int[] { 150, 80, 330, 170 };
                            int colsW = 0; foreach (int w in colW) colsW += (int)Math.Round(w * layoutSx);
                            int nameX = (int)Math.Round(48 * layoutSx);
                            ovBrainRows[bi].Left = nameX;
                            ovBrainRows[bi].Width = Math.Max(80, cardW - nameX - colsW - (int)Math.Round(22 * layoutSx));
                            int cx = cardW - (int)Math.Round(22 * layoutSx) - colsW;
                            for (int ci = 0; ci < 4; ci++)
                            {
                                ovBrainCols[bi, ci].Top = rowY;
                                ovBrainCols[bi, ci].Left = cx;
                                ovBrainCols[bi, ci].Width = (int)Math.Round(colW[ci] * layoutSx);
                                cx += ovBrainCols[bi, ci].Width;
                            }
                        }
                        ovBrainDots[bi].Top = rowY + (int)Math.Round(5 * ky);
                        if (bi < 4)
                        {
                            ovBrainSeps[bi].Visible = bi < visRows - 1;
                            ovBrainSeps[bi].Top = rowY + pitch -
                                (int)Math.Round(6 * ky);
                        }
                    }
                    activityCard.Top = ovBrainCard.Bottom +
                        (int)Math.Round(12 * ky);
                    activityCard.Height = Math.Max(
                        (int)Math.Round(90 * ky),
                        overviewBody.ClientSize.Height - activityCard.Top -
                        (int)Math.Round(10 * ky));
                    int actPitch = (int)Math.Round(26 * ky);
                    int actTop = (int)Math.Round(50 * ky);
                    int actFit = Math.Max(1,
                        (activityCard.Height - actTop -
                         (int)Math.Round(8 * ky)) / actPitch);
                    for (int ai = 0; ai < activityRows.Length; ai++)
                    {
                        activityRows[ai].Top = actTop + ai * actPitch;
                        activityRows[ai].Visible = ai < actFit;
                    }
                }
                // 智能体网格铺满剩余高度（列数/卡宽由 rebuildBrains 按实际宽度排）
                brainScroll.Height = Math.Max(160,
                    agentsBody.ClientSize.Height - brainScroll.Top -
                    (int)Math.Round(10 * dpi));
                // 空状态卡与列表同 bounds，铺满剩余高度，文字垂直居中
                brainEmptyCard.Location = brainScroll.Location;
                brainEmptyCard.Size = brainScroll.Size;
                brainEmptyLabel.Location = new Point(
                    (int)Math.Round(24 * kx),
                    Math.Max(0, (brainEmptyCard.Height -
                        brainEmptyLabel.Height) / 2));
                brainEmptyLabel.Width = Math.Max(200,
                    brainEmptyCard.Width - (int)Math.Round(48 * kx));
                // 日志控制台铺满筛选卡之下全部空间（全屏日志）
                logConsole.Height = Math.Max(160,
                    logBody.ClientSize.Height - logConsole.Top -
                    (int)Math.Round(10 * dpi));
                // 设置页纵向铺满：多余高度均分到五张卡间距
                {
                    int extra = pageSettings.ClientSize.Height -
                        (int)Math.Round((710 + 10) * ky);
                    int g = extra > 0 ? extra / 4 : 0;
                    updateCard.Top = (int)Math.Round(176 * ky) + g;
                    dataCard.Top = (int)Math.Round(352 * ky) + g * 2;
                    labelCard.Top = (int)Math.Round(506 * ky) + g * 3;
                    languageCard.Top = (int)Math.Round(614 * ky) + g * 4;
                }
                // 关于页紧凑：固定行高，不把多余高度摊进卡片拉伸，
                // 内容靠上、提示贴近信息卡下方。
                {
                    heroAbout.Height = (int)Math.Round(168 * ky);
                    infoAbout.Top = heroAbout.Bottom + (int)Math.Round(12 * ky);
                    infoAbout.Height = (int)Math.Round(190 * ky);
                    aboutHint.Top = infoAbout.Bottom + (int)Math.Round(12 * ky);
                    int firstY = (int)Math.Round(12 * ky);
                    double pitch = 38 * ky;
                    for (int i = 0; i < aboutRowControls.Count; i++)
                        aboutRowControls[i].Top = firstY +
                            (int)Math.Round(aboutRowIndex[i] * pitch) +
                            (int)Math.Round(aboutRowOffset[i] * ky);
                    for (int i = 0; i < aboutSepControls.Count; i++)
                        aboutSepControls[i].Top = firstY +
                            (int)Math.Round((i + 1) * pitch) -
                            (int)Math.Round(8 * ky);
                }
                // ESP32 页：控制卡与板子列表拉高填满，按钮行贴卡底并横向均分
                {
                    int extra = pageEsp32.ClientSize.Height -
                        (int)Math.Round((676 + 10) * ky);
                    if (extra > 0) esp32Card.Height = (int)Math.Round(300 * ky) + extra;
                    Control[] espBs = new Control[]
                        { esp32ConnectBtn, esp32DiscBtn, esp32PingBtn, esp32ForgetBtn, esp32ScanBtn };
                    int espPad = (int)Math.Round(22 * kx);
                    int espTotal = 0;
                    foreach (Control b in espBs) espTotal += b.Width;
                    int espGap = Math.Max((int)Math.Round(10 * kx),
                        (esp32Card.Width - espPad * 2 - espTotal) / (espBs.Length - 1));
                    int espX = espPad;
                    int espY = esp32Card.Height - (int)Math.Round(58 * ky);
                    foreach (Control b in espBs)
                    {
                        b.Location = new Point(espX, espY);
                        espX += b.Width + espGap;
                    }
                    esp32List.Height = Math.Max(80,
                        espY - esp32List.Top - (int)Math.Round(12 * ky));
                }
                // 投屏页：提示卡拉高填满剩余高度，指令提示贴提示卡底内侧
                {
                    int extra = pageAirPlay.ClientSize.Height -
                        (int)Math.Round((768 + 36) * ky);
                    if (extra > 0)
                    {
                        guideCard.Height = (int)Math.Round(240 * ky) + extra;
                        lblAirGuide.Height = guideCard.Height - (int)Math.Round(56 * ky);
                        airHint.Top = guideCard.Bottom + (int)Math.Round(8 * ky);
                    }
                }
                // 通道页按当前标签与实际宽高重排（弹性铺满）
                if (layoutChannels != null) layoutChannels();
                // MQTT 表单按实际卡宽两列铺满
                try { layoutMqtt(); } catch { }
                // 依赖实测文字宽的几何（页眉/侧栏副标题/提示图标等）
                // 在缩放后立即重对齐，不等下一秒刷新（首帧不截断）
                foreach (Action relayout in relayoutActions)
                {
                    try { relayout(); } catch { }
                }
                form.ResumeLayout(true);
            }
            finally { applyingLayout = false; }
        };

        applyLayoutRef = applyLayout;
        applyLayout();
        form.Resize += delegate
        {
            if (form.WindowState == FormWindowState.Minimized) return;
            applyLayout();
            refresh();  // 尺寸变了当帧就重排，不等下一秒
            SaveWindowBounds(form);
        };
        form.Move += delegate { if (form.WindowState == FormWindowState.Normal) SaveWindowBounds(form); };
        if (savedX != int.MinValue && savedY != int.MinValue)
        {
            form.Location = new Point(savedX, savedY);
        }
        form.Show();
        if (startFull) form.WindowState = FormWindowState.Maximized;
        form.Activate();
        form.BringToFront();
        if (PendingStartupToast != null)
        {
            string startupToast = PendingStartupToast;
            PendingStartupToast = null;
            showToast(Lang.T("Muse小助手", "Muse Helper"), startupToast, ToastKind.Success);
        }
    }

    // 把 release notes 的简单 Markdown（# 标题 / **粗体** / - 列表）排成 RichTextBox 可读内容
    static void FillReleaseNotes(RichTextBox box, string notes)
    {
        box.Clear();
        if (string.IsNullOrEmpty(notes) || notes.Trim().Length == 0)
        {
            box.SelectionFont = UiTheme.Body;
            box.SelectionColor = UiTheme.SubText;
            box.AppendText(Lang.T("（该版本没有填写更新说明）", "(No release notes for this version)"));
            return;
        }
        string[] lines = notes.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool first = true;
        foreach (string rawLine in lines)
        {
            string s = rawLine.Trim();
            if (s.Length == 0) continue;
            if (s.StartsWith("```")) continue;
            if (s.StartsWith("---") || s.StartsWith("***")) continue;
            bool heading = s.StartsWith("#");
            if (heading) s = s.TrimStart('#').Trim();
            else if (s.Length > 4 && s.StartsWith("**") && s.EndsWith("**") && s.IndexOf("**", 2) == s.Length - 2)
            { heading = true; s = s.Substring(2, s.Length - 4).Trim(); }
            bool bullet = !heading && (s.StartsWith("- ") || s.StartsWith("* ") || s.StartsWith("• "));
            if (bullet) s = s.Substring(2).Trim();
            if (s.Length == 0) continue;
            s = System.Text.RegularExpressions.Regex.Replace(s, "\\[([^\\]]+)\\]\\([^)]+\\)", "$1");
            s = s.Replace("`", "");
            if (!first && heading) box.AppendText("\n");  // 只在标题前留空行，条目之间不加间隔
            first = false;
            if (heading)
            {
                box.SelectionFont = UiTheme.H3;
                box.SelectionColor = UiTheme.AccentLo;
                box.SelectionIndent = 0;
                box.SelectionHangingIndent = 0;
                box.AppendText(s + "\n");
                continue;
            }
            box.SelectionIndent = bullet ? 16 : 0;
            box.SelectionHangingIndent = bullet ? -16 : 0;
            string prefix = bullet ? "•  " : "";
            string[] parts = s.Split(new string[] { "**" }, StringSplitOptions.None);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                box.SelectionFont = (i % 2 == 1) ? UiTheme.BodyBold : UiTheme.Body;
                box.SelectionColor = UiTheme.Text;
                box.AppendText((i == 0 ? prefix : "") + parts[i]);
            }
            box.AppendText("\n");
        }
        // 滚动条回到初始位置：填充时光标在文末，不重置弹窗打开就是滚到底的
        box.SelectionStart = 0;
        box.SelectionLength = 0;
        box.ScrollToCaret();
    }

    // 细细的半透明浮动滚动条：原生滚动条隐藏，右边缘叠一条 4px 圆角
    // 半透明滑块，常显不隐藏；滚轮/键盘滚动时跟随位置，也可拖动滑块滚动。
    // 内容不超出一屏时不显示（没什么可滚的）。
    static void AttachThinScrollbar(RichTextBox box, Control parent)
    {
        Func<int> getScrollY = delegate
        {
            IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(8);
            try
            {
                SendMessage(box.Handle, 0x04DD /*EM_GETSCROLLPOS*/, IntPtr.Zero, buf);
                return System.Runtime.InteropServices.Marshal.ReadInt32(buf, 4);
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
        };
        Action<int> setScrollY = delegate(int y)
        {
            IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(8);
            try
            {
                System.Runtime.InteropServices.Marshal.WriteInt32(buf, 0, 0);
                System.Runtime.InteropServices.Marshal.WriteInt32(buf, 4, y);
                SendMessage(box.Handle, 0x04DE /*EM_SETSCROLLPOS*/, IntPtr.Zero, buf);
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
        };

        var thumb = new Panel();
        try
        {
            typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(thumb, true, null);
        }
        catch { }
        thumb.Width = 4;
        thumb.BackColor = Color.Transparent;
        thumb.Cursor = Cursors.Hand;
        parent.Controls.Add(thumb);
        thumb.BringToFront();

        Func<int> contentHeight = delegate
        {
            if (box.TextLength == 0) return box.ClientSize.Height;
            Point last = box.GetPositionFromCharIndex(box.TextLength - 1);
            // GetPositionFromCharIndex 给的是相对可视区的坐标，加上当前滚动偏移
            return last.Y + getScrollY() + box.Font.Height + 8;
        };

        Action layout = delegate
        {
            try
            {
                int viewH = box.ClientSize.Height;
                int contentH = contentHeight();
                if (contentH <= viewH + 4) { thumb.Visible = false; return; }
                int scrollY = getScrollY();
                int thumbH = Math.Max(28, viewH * viewH / contentH);
                int maxScroll = contentH - viewH;
                int thumbY = box.Top + (maxScroll > 0
                    ? (viewH - thumbH) * Math.Min(scrollY, maxScroll) / maxScroll : 0);
                // 只在位置/大小真变化时才更新重绘，避免常驻闪烁
                var loc = new Point(box.Left + box.Width - 6, thumbY);
                if (!thumb.Visible || thumb.Height != thumbH || thumb.Location != loc)
                {
                    thumb.Visible = true;
                    thumb.Height = thumbH;
                    thumb.Location = loc;
                    thumb.Invalidate();
                }
            }
            catch { }
        };

        thumb.Paint += delegate(object sender, PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                int w = thumb.Width, h = thumb.Height, r = w;
                path.AddArc(0, 0, r, r, 180, 90);
                path.AddArc(0, h - r - 1, r, r, 90, 90);
                path.CloseFigure();
                using (var brush = new SolidBrush(Color.FromArgb(110, 120, 130, 145)))
                    e.Graphics.FillPath(brush, path);
            }
        };

        bool dragging = false;
        int dragStartY = 0, dragStartScroll = 0;
        thumb.MouseDown += delegate(object sender, MouseEventArgs e)
        {
            dragging = true;
            dragStartY = Cursor.Position.Y;
            dragStartScroll = getScrollY();
            thumb.Capture = true;
        };
        thumb.MouseMove += delegate(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            int viewH = box.ClientSize.Height;
            int contentH = contentHeight();
            int maxScroll = Math.Max(1, contentH - viewH);
            int thumbH = Math.Max(28, viewH * viewH / Math.Max(contentH, 1));
            int track = Math.Max(1, viewH - thumbH);
            int dy = Cursor.Position.Y - dragStartY;
            int target = dragStartScroll + dy * maxScroll / track;
            target = Math.Max(0, Math.Min(maxScroll, target));
            setScrollY(target);
            layout();
        };
        thumb.MouseUp += delegate { dragging = false; thumb.Capture = false; };

        box.VScroll += delegate { layout(); };
        // 无原生滚动条时滚轮默认不滚（尤其没焦点时），手动按行滚动
        box.MouseEnter += delegate { if (!box.Focused) box.Focus(); };
        box.MouseWheel += delegate(object sender, MouseEventArgs e)
        {
            int viewH = box.ClientSize.Height;
            int contentH = contentHeight();
            int maxScroll = Math.Max(0, contentH - viewH);
            if (maxScroll <= 0) return;
            int lines = -e.Delta / 120 * 3;
            if (lines == 0) lines = e.Delta > 0 ? -1 : 1;
            int target = getScrollY() + lines * box.Font.Height;
            target = Math.Max(0, Math.Min(maxScroll, target));
            setScrollY(target);
            layout();
        };
        box.KeyUp += delegate { layout(); };
        box.Resize += delegate { layout(); };
        layout();
    }

    // 检查更新弹窗：先显示加载状态，查到结果再填充最新版本与更新内容，
    // 不等网络请求完才弹（慢的时候像没反应）。弹窗居中在主窗口右侧
    // 内容区（非左侧菜单区域）的中心。
    static Form UpdateDlgForm;
    static Action<string, string, string, bool, string> UpdateDlgFillAction;
    static volatile bool UpdateDlgChoice;
    static readonly System.Threading.ManualResetEvent UpdateDlgDone =
        new System.Threading.ManualResetEvent(true);

    // 手动检查开始时调用：立即弹窗显示「正在检查更新…」
    static void ShowUpdateDialogLoading()
    {
        UpdateDlgChoice = false;
        UpdateDlgPending = null;
        UpdateDlgDone.Reset();
        Action show = delegate
        {
            var th = new Thread(new ThreadStart(delegate { ShowUpdateDialogCore(); }));
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        };
        if (MainFormRef != null && MainFormRef.IsHandleCreated && MainFormRef.InvokeRequired)
            MainFormRef.BeginInvoke(show);
        else show();
    }

    // 查到结果后填充弹窗；error 非空时显示失败信息
    static string[] UpdateDlgPending;  // 弹窗还没建好时先存结果，建好后补填
    static void FillUpdateDialog(string latest, string notes, string url, bool hasNew, string error)
    {
        var fill = UpdateDlgFillAction;
        if (fill != null) fill(latest, notes, url, hasNew, error);
        else UpdateDlgPending = new string[] { latest, notes, url, hasNew ? "1" : "0", error };
    }

    // 等弹窗关闭，返回用户是否点了立即更新
    static bool WaitUpdateDialog()
    {
        UpdateDlgDone.WaitOne();
        return UpdateDlgChoice;
    }

    static void ShowUpdateDialogCore()
    {
        using (var form = new Form())
        {
            UpdateDlgForm = form;
            form.Text = Lang.T("检查更新", "Check for updates");
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.ClientSize = new Size(520, 560);
            form.StartPosition = FormStartPosition.Manual;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.BackColor = UiTheme.Bg;
            form.Font = UiTheme.Body;
            form.TopMost = true;
            try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            var card = new CardPanel();
            card.Location = new Point(16, 16);
            card.Size = new Size(488, 528);
            form.Controls.Add(card);
            var lblTitle = UiLabel(Lang.T("正在检查更新…", "Checking for updates…"), UiTheme.H3, UiTheme.Text, 22, 18, true);
            card.Controls.Add(lblTitle);
            card.Controls.Add(UiLabel(Lang.T("当前版本：v", "Current version: v") + Version, UiTheme.Body, UiTheme.SubText, 22, 52, true));
            var lblLatest = UiLabel(Lang.T("最新版本：查询中…", "Latest version: checking…"), UiTheme.Body, UiTheme.Text, 22, 78, true);
            card.Controls.Add(lblLatest);
            card.Controls.Add(UiLabel(Lang.T("最新版本更新内容", "Latest release notes"), UiTheme.SmallBold, UiTheme.Text, 22, 112, true));
            var box = new RichTextBox();
            box.ReadOnly = true;
            box.ScrollBars = RichTextBoxScrollBars.None;
            box.BorderStyle = BorderStyle.None;
            box.Font = UiTheme.Body;
            box.BackColor = Color.White;
            box.ForeColor = UiTheme.SubText;
            box.Location = new Point(22, 138);
            box.Size = new Size(444, 300);
            box.DetectUrls = false;
            box.Text = Lang.T("正在连接 GitHub 查询最新版本…", "Connecting to GitHub to check the latest version…");
            card.Controls.Add(box);
            AttachThinScrollbar(box, card);
            string detailUrl = null;
            var detail = new ModernButton();
            detail.Kind = ButtonKind.Secondary;
            detail.Text = Lang.T("查看详情", "View details");
            detail.Location = new Point(22, 468);
            detail.Size = new Size(120, 38);
            detail.Enabled = false;
            detail.Click += delegate { if (detailUrl != null) try { Process.Start(detailUrl); } catch { } };
            card.Controls.Add(detail);
            var ok = new ModernButton();
            ok.Kind = ButtonKind.Primary;
            ok.Text = Lang.T("立即更新", "Update now");
            ok.Location = new Point(270, 468);
            ok.Size = new Size(100, 38);
            ok.Visible = false;
            ok.Click += delegate { UpdateDlgChoice = true; form.Close(); };
            card.Controls.Add(ok);
            var close = new ModernButton();
            close.Kind = ButtonKind.Secondary;
            close.Text = Lang.T("关闭", "Close");
            close.Location = new Point(390, 468);
            close.Size = new Size(86, 38);
            close.Click += delegate { form.Close(); };
            card.Controls.Add(close);

            UpdateDlgFillAction = delegate(string latest, string notes, string url, bool hasNew, string error)
            {
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        if (error != null)
                        {
                            lblTitle.Text = Lang.T("检查更新失败", "Update check failed");
                            lblLatest.Text = Lang.T("最新版本：未知", "Latest version: unknown");
                            box.ForeColor = UiTheme.Text;
                            box.Text = error;
                            return;
                        }
                        lblTitle.Text = hasNew ? Lang.T("发现新版本", "New version available") : Lang.T("已是最新版本", "Already up to date");
                        lblLatest.Text = Lang.T("最新版本：v", "Latest version: v") + latest;
                        detailUrl = url;
                        detail.Enabled = url != null;
                        ok.Visible = hasNew;
                        FillReleaseNotes(box, notes);
                        box.SelectionStart = 0;
                        box.SelectionLength = 0;
                        box.ScrollToCaret();
                    }));
                }
                catch { }
            };

            if (UpdateDlgPending != null)
            {
                var pd = UpdateDlgPending;
                UpdateDlgPending = null;
                UpdateDlgFillAction(pd[0], pd[1], pd[2], pd[3] == "1", pd[4]);
            }

            // 居中在主窗口右侧内容区（左侧菜单以外）的中心；无主窗口时屏幕居中
            try
            {
                if (MainFormRef != null && MainFormRef.IsHandleCreated && MainFormRef.Visible)
                {
                    int sidebarW = MainFormRef.ClientSize.Width >= 1500 ? 256 : 200;
                    Point contentTopLeft = MainFormRef.PointToScreen(new Point(sidebarW, 0));
                    int contentW = MainFormRef.ClientSize.Width - sidebarW;
                    int contentH = MainFormRef.ClientSize.Height;
                    form.Location = new Point(
                        contentTopLeft.X + Math.Max(0, (contentW - form.Width) / 2),
                        contentTopLeft.Y + Math.Max(0, (contentH - form.Height) / 2));
                }
                else
                {
                    Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                    form.Location = new Point(
                        wa.Left + Math.Max(0, (wa.Width - form.Width) / 2),
                        wa.Top + Math.Max(0, (wa.Height - form.Height) / 2));
                }
            }
            catch { }
            try { form.ShowDialog(); }
            finally
            {
                UpdateDlgFillAction = null;
                UpdateDlgForm = null;
                UpdateDlgDone.Set();
            }
        }
    }
}
