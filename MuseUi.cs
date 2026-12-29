using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

// Muse小助手 · 主界面（v1.3.0 界面优化版）
// 左侧深色导航 + 右侧浅色内容区：状态 / MQTT 设置 / 关于
partial class MuseHelper
{
    static string UiMqttText(string state)
    {
        switch (state)
        {
            case "connected": return "已连接";
            case "disabled": return "已关闭";
            case "restarting": return "重连中";
            case "bad-key": return "密钥异常";
            case "disconnected": return "未连接";
            case "manual-off": return "已断开";
            default: return string.IsNullOrEmpty(state) ? "未知" : state;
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

    static Label UiLabel(string text, Font font, Color fore, int x, int y, bool autoSize)
    {
        Label l = new Label();
        l.Text = text;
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
        l.Text = text;
        l.Font = font;
        l.ForeColor = fore;
        l.Ellipsis = true;
        l.Location = new Point(x, y);
        l.Size = new Size(width, 26); // Body 字高约 20，18 会把文字上下裁掉
        return l;
    }

    // 窗口只有两态：小窗口固定尺寸 / 最大化全屏。只记位置和哪一态，
    // 不记任意尺寸（旧 win_w/win_h 不再产生任意尺寸）。
    const int SmallWinW = 1120;
    const int SmallWinH = 784;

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

        var form = new Form();
        MainFormRef = form;
        form.Text = "Muse小助手";
        // 普通可调整窗口：默认 1120x784 客户区，可拖拽改大小 / 最大化 / 吸附；
        // 布局按设计坐标（1280x896）等比缩放到当前客户区（见 applyLayout），字号固定不缩放。
        int savedX = int.MinValue, savedY = int.MinValue;
        int.TryParse(ReadConfigValue("win_x"), out savedX);
        int.TryParse(ReadConfigValue("win_y"), out savedY);
        int savedW = SmallWinW, savedH = SmallWinH;
        int.TryParse(ReadConfigValue("win_w"), out savedW);
        int.TryParse(ReadConfigValue("win_h"), out savedH);
        if (savedW < SmallWinW) savedW = SmallWinW;
        if (savedH < SmallWinH) savedH = SmallWinH;
        bool startFull = ReadConfigValue("win_state") == "full";
        form.ClientSize = new Size(savedW, savedH);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.Sizable;
        form.MinimumSize = new Size(1136, 823);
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

        int cw = 1280;   // 设计宽
        int ch = 896;    // 设计高
        int sideW = 248;
        int contentW = cw - sideW;        // 1032
        int innerW = contentW - 56;       // 976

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
        var sideVerLink = UiLabel("v" + Version + " · 检查更新", UiTheme.BrandSub, UiTheme.SidebarMuted, 77, 54, true);
        sideVerLink.Cursor = Cursors.Hand;
        sideVerLink.Click += delegate { CheckForUpdate(true); };
        sideVerLink.MouseEnter += delegate { sideVerLink.ForeColor = Color.White; };
        sideVerLink.MouseLeave += delegate { sideVerLink.ForeColor = UiTheme.SidebarMuted; };
        side.Controls.Add(sideVerLink);
        var sideDivider = new Panel();
        sideDivider.BackColor = Color.FromArgb(45, 51, 66);
        sideDivider.Location = new Point(24, 94);
        sideDivider.Size = new Size(200, 1);
        side.Controls.Add(sideDivider);

        var navStatus = new NavItem();
        navStatus.Caption = "运行状态";
        navStatus.Glyph = "\uE9D9";
        navStatus.Width = 216;
        navStatus.Location = new Point(16, 114);
        side.Controls.Add(navStatus);
        var navMqtt = new NavItem();
        navMqtt.Caption = "MQTT 设置";
        navMqtt.Glyph = "\uE774";
        navMqtt.Width = 216;
        navMqtt.Location = new Point(16, 168);
        side.Controls.Add(navMqtt);
        var navEsp32 = new NavItem();
        navEsp32.Caption = "ESP32 板子";
        navEsp32.Glyph = "\uE702";
        navEsp32.Width = 216;
        navEsp32.Location = new Point(16, 222);
        side.Controls.Add(navEsp32);
        var navAirPlay = new NavItem();
        navAirPlay.Caption = "UxPlay投屏";
        navAirPlay.Glyph = "\uE7F4";
        navAirPlay.Width = 216;
        navAirPlay.Location = new Point(16, 276);
        side.Controls.Add(navAirPlay);
        var navSettings = new NavItem();
        navSettings.Caption = "设置";
        navSettings.Glyph = "\uE713";
        navSettings.Width = 216;
        navSettings.Location = new Point(16, 330);
        side.Controls.Add(navSettings);
        var navAbout = new NavItem();
        navAbout.Caption = "关于";
        navAbout.Glyph = "\uE946";
        navAbout.Width = 216;
        navAbout.Location = new Point(16, 384);
        side.Controls.Add(navAbout);

        var sideVersionLabel = UiLabel("Windows常驻", UiTheme.SmallBold, Color.FromArgb(166, 176, 196), 24, ch - 62, true);
        side.Controls.Add(sideVersionLabel);
        var sideHintLabel = UiLabel("关闭窗口后在托盘运行", UiTheme.Small, UiTheme.SidebarMuted, 24, ch - 38, true);
        side.Controls.Add(sideHintLabel);

        // ---------------- 页面容器 ----------------
        var pageStatus = new Panel();
        pageStatus.Dock = DockStyle.Fill;
        pageStatus.AutoScroll = false;
        pageStatus.BackColor = UiTheme.Bg;
        content.Controls.Add(pageStatus);
        var pageMqtt = new Panel();
        pageMqtt.Dock = DockStyle.Fill;
        pageMqtt.AutoScroll = true;
        pageMqtt.BackColor = UiTheme.Bg;
        pageMqtt.Visible = false;
        content.Controls.Add(pageMqtt);
        var pageEsp32 = new Panel();
        pageEsp32.Dock = DockStyle.Fill;
        pageEsp32.AutoScroll = true;
        pageEsp32.BackColor = UiTheme.Bg;
        pageEsp32.Visible = false;
        content.Controls.Add(pageEsp32);
        var pageAirPlay = new Panel();
        pageAirPlay.Dock = DockStyle.Fill;
        pageAirPlay.AutoScroll = true;
        pageAirPlay.BackColor = UiTheme.Bg;
        pageAirPlay.Visible = false;
        content.Controls.Add(pageAirPlay);
        var pageSettings = new Panel();
        pageSettings.Dock = DockStyle.Fill;
        pageSettings.AutoScroll = false;
        pageSettings.BackColor = UiTheme.Bg;
        pageSettings.Visible = false;
        content.Controls.Add(pageSettings);
        var pageAbout = new Panel();
        pageAbout.Dock = DockStyle.Fill;
        pageAbout.AutoScroll = false;
        pageAbout.BackColor = UiTheme.Bg;
        pageAbout.Visible = false;
        content.Controls.Add(pageAbout);

        Action esp32PageShown = null;
        Action<int> showPage = delegate(int index)
        {
            pageStatus.Visible = index == 0;
            pageMqtt.Visible = index == 1;
            pageEsp32.Visible = index == 2;
            pageAirPlay.Visible = index == 3;
            pageSettings.Visible = index == 4;
            pageAbout.Visible = index == 5;
            navStatus.Selected = index == 0;
            navMqtt.Selected = index == 1;
            navEsp32.Selected = index == 2;
            navAirPlay.Selected = index == 3;
            navSettings.Selected = index == 4;
            navAbout.Selected = index == 5;
            if (index == 2 && esp32PageShown != null) esp32PageShown();
        };
        navStatus.Click += delegate { showPage(0); };
        navMqtt.Click += delegate { showPage(1); };
        navEsp32.Click += delegate { showPage(2); };
        navAirPlay.Click += delegate { showPage(3); };
        navSettings.Click += delegate { showPage(4); };
        navAbout.Click += delegate { showPage(5); };

        Action<Panel, string, string> addHeader = delegate(Panel page, string title, string subtitle)
        {
            // 副标题放主标题右边同一行（主人定）：按标题实际文字宽度定位，
            // 与标题留 20px 间距，基线对齐（副标题底与标题字底齐平），
            // 整行完整不被挡。标题标签宽度收紧到文字宽，不盖副标题。
            int titleW = TextRenderer.MeasureText(title, UiTheme.H1).Width;
            var titleLabel = UiLabel(title, UiTheme.H1, UiTheme.Text, 28, 14, false);
            titleLabel.Size = new Size(titleW + 8, 42);
            page.Controls.Add(titleLabel);
            var titleAccent = new Panel();
            titleAccent.BackColor = UiTheme.Accent;
            titleAccent.Location = new Point(28, 58);
            titleAccent.Size = new Size(72, 3);
            page.Controls.Add(titleAccent);
            var subLabel = new UiTextLabel();
            subLabel.Text = subtitle;
            subLabel.Font = UiTheme.Body; // 页副标题=正文类
            subLabel.ForeColor = Color.FromArgb(66, 77, 99);
            subLabel.Location = new Point(28 + titleW + 20, 28);
            subLabel.Size = new Size(760, 26);
            page.Controls.Add(subLabel);
            subLabel.BringToFront();
        };

        // 提示类文案统一收进“i”小图标：悬停或点击显示 Tip，不再铺在界面上。
        var uiTips = new ToolTip();
        uiTips.AutoPopDelay = 20000;
        uiTips.InitialDelay = 200;
        uiTips.ReshowDelay = 100;
        uiTips.ShowAlways = true;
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
            uiTips.SetToolTip(tip, text);
            tip.Click += delegate { try { uiTips.Show(text, tip, 0, tip.Height + 4, 15000); } catch { } };
            return tip;
        };
        // 提示图标贴在标签文字右侧：按标签实际文字宽度定位，不写死坐标，避免压住文字末尾。
        Func<Control, string, Label, Label> addTipAfter = delegate(Control parent, string text, Label anchor)
        {
            int w = TextRenderer.MeasureText(anchor.Text, anchor.Font).Width;
            return addTip(parent, text, anchor.Left + w + 6, anchor.Top + 3);
        };

        Action refresh = null;
        DateTime logStamp = DateTime.MinValue;
        long logLength = -1;
        bool logKnown = false;

        // 应用内 Toast 与模态确认（替代系统气泡/MessageBox）；窗口隐藏时才用托盘气泡兜底。
        var toastBanner = new ToastBanner();
        form.Controls.Add(toastBanner);
        var confirmOverlay = new ConfirmOverlay();
        confirmOverlay.Dock = DockStyle.Fill;
        form.Controls.Add(confirmOverlay);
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
            catch (Exception ex) { showToast("打开失败", "无法打开文件夹：" + ex.Message, ToastKind.Error); }
        };
        Action<string> openUrl = delegate(string url)
        {
            try { Process.Start(url); }
            catch (Exception ex) { showToast("打开失败", "无法打开链接：" + ex.Message, ToastKind.Error); }
        };
        Action<Control, string, Action> makeLink = delegate(Control l, string tooltip, Action onClick)
        {
            l.ForeColor = UiTheme.AccentLo;
            l.Font = new Font(l.Font, FontStyle.Underline);
            l.Cursor = Cursors.Hand;
            uiTips.SetToolTip(l, tooltip);
            l.MouseEnter += delegate { l.ForeColor = UiTheme.Accent; };
            l.MouseLeave += delegate { l.ForeColor = UiTheme.AccentLo; };
            l.Click += delegate { onClick(); };
        };

        // ================= 状态页 =================
        addHeader(pageStatus, "运行状态", "查看小助手当前状态、执行操作与活动日志。");

        // 工作模式二选一：MQTT 模式 / 文件模式，切换必弹窗确认
        var modeCard = new CardPanel();
        modeCard.Location = new Point(28, 68);
        modeCard.Size = new Size(innerW, 92);
        pageStatus.Controls.Add(modeCard);
        var modeRail = new Panel();
        modeRail.BackColor = UiTheme.Accent;
        modeRail.Location = new Point(0, 14);
        modeRail.Size = new Size(4, 64);
        modeCard.Controls.Add(modeRail);
        modeCard.Controls.Add(UiLabel("工作模式", UiTheme.H3, UiTheme.Text, 22, 14, true));
        var lblModeDesc = UiEllipsisLabel("", UiTheme.Small, UiTheme.SubText, 22, 60, innerW - 44);
        modeCard.Controls.Add(lblModeDesc);
        var mqttModeBtn = new ModernButton();
        mqttModeBtn.Text = "MQTT 模式";
        mqttModeBtn.Location = new Point(130, 10);
        mqttModeBtn.Size = new Size(170, 40);
        modeCard.Controls.Add(mqttModeBtn);
        var fileModeBtn = new ModernButton();
        fileModeBtn.Text = "文件模式";
        fileModeBtn.Location = new Point(312, 10);
        fileModeBtn.Size = new Size(170, 40);
        modeCard.Controls.Add(fileModeBtn);
        Action<string> requestModeSwitch = delegate(string target)
        {
            if (target == WorkMode) return;
            if (target == "mqtt")
            {
                string why;
                if (!MqttConfigured(out why))
                {
                    showToast("Muse小助手", "MQTT 还没配置好（" + why + "），先在「MQTT 设置」页填好再切。", ToastKind.Warning);
                    showPage(1);
                    return;
                }
            }
            string targetName = target == "mqtt" ? "MQTT 模式" : "文件模式";
            string other = target == "mqtt" ? "文件通道" : "MQTT 连接";
            string detail = target == "mqtt"
                ? "指令与回执全走 MQTT，除日志外不写文件。"
                : "按文件通道逻辑收指令，MQTT 完全断开。";
            confirmOverlay.ShowConfirm("切换工作模式",
                "切换到" + targetName + "？\r\n" + detail + "\r\n正在执行的指令会先跑完，之后" + other + "立即关闭，两种模式只能选一种。",
                delegate(bool yes)
                {
                    if (!yes) return;
                    DoModeSwitchAsync(target, delegate(string msg)
                    {
                        try
                        {
                            form.BeginInvoke(new Action(delegate
                            {
                                showToast("Muse小助手", msg, ToastKind.Success);
                                if (refresh != null) refresh();
                            }));
                        }
                        catch { }
                    });
                });
        };
        mqttModeBtn.Click += delegate { requestModeSwitch("mqtt"); };
        fileModeBtn.Click += delegate { requestModeSwitch("file"); };

        var hero = new CardPanel();
        hero.Location = new Point(28, 172);
        hero.Size = new Size(innerW, 108);
        hero.FillColor = Color.FromArgb(251, 254, 255);
        hero.BorderColor = Color.FromArgb(190, 229, 237);
        pageStatus.Controls.Add(hero);
        var heroRail = new Panel();
        heroRail.BackColor = UiTheme.Accent;
        heroRail.Location = new Point(0, 16);
        heroRail.Size = new Size(5, 76);
        hero.Controls.Add(heroRail);
        if (appBmp != null)
        {
            var pic = new PictureBox();
            pic.Location = new Point(20, 28);
            pic.Size = new Size(48, 48);
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.Transparent;
            pic.Image = appBmp;
            hero.Controls.Add(pic);
        }
        var lblHeroTitle = UiLabel("运行正常", UiTheme.H2, UiTheme.Text, 84, 20, true);
        hero.Controls.Add(lblHeroTitle);
        var heroTag = new TagLabel();
        heroTag.ShowDot = true;
        heroTag.Set("运行中", UiTheme.SuccessSoft, Color.FromArgb(22, 130, 84));
        heroTag.Location = new Point(hero.Width - heroTag.Width - 20, 18);
        hero.Controls.Add(heroTag);
        var lblHeroSub = UiLabel("", UiTheme.Body, UiTheme.SubText, 84, 52, true);
        hero.Controls.Add(lblHeroSub);
        var lblLast = UiEllipsisLabel("", UiTheme.Small, UiTheme.Muted, 84, 78, hero.Width - 84 - 24);
        hero.Controls.Add(lblLast);

        var pauseBtn = new ModernButton();
        pauseBtn.Kind = ButtonKind.Primary;
        pauseBtn.Text = "暂停执行";
        pauseBtn.Glyph = "\uE769";
        pauseBtn.Location = new Point(28, 296);
        pauseBtn.Size = new Size(140, 42);
        pauseBtn.Click += delegate
        {
            Paused = !Paused;
            SetState(Paused ? "已暂停" : "空闲");
            if (refresh != null) refresh();
        };
        pageStatus.Controls.Add(pauseBtn);

        var dirBtn = new ModernButton();
        dirBtn.Kind = ButtonKind.Secondary;
        dirBtn.Text = "打开目录";
        dirBtn.Glyph = "\uE838";
        dirBtn.Location = new Point(178, 296);
        dirBtn.Size = new Size(126, 42);
        dirBtn.Click += delegate { openFolder(AppDir); };
        pageStatus.Controls.Add(dirBtn);

        pageStatus.Controls.Add(UiLabel("暂停后指令会排队等待，不会丢失。", UiTheme.Small, UiTheme.Muted, 320, 309, true));
        // 三张指标卡
        var metric1 = new CardPanel();
        metric1.Location = new Point(28, 354);
        metric1.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric1);
        var metric1Rail = new Panel();
        metric1Rail.BackColor = UiTheme.Accent;
        metric1Rail.Location = new Point(0, 12);
        metric1Rail.Size = new Size(4, 62);
        metric1.Controls.Add(metric1Rail);
        var metric1Title = UiLabel("MQTT 通道", UiTheme.SmallBold, UiTheme.Muted, 18, 12, true);
        metric1.Controls.Add(metric1Title);
        // 标题图标紧贴标题文字右侧（refresh 按当前标题宽度定位），不放右上角
        var metric1Icon = UiLabel("\uE774", UiTheme.IconSmall, UiTheme.AccentLo, 92, 12, true);
        metric1.Controls.Add(metric1Icon);
        // 只显示一行：状态 + 连接信息，不上下两行重复状态
        var mqttSubLabel = UiEllipsisLabel("", UiTheme.BodyBold, UiTheme.SubText, 16, 42, 185);
        metric1.Controls.Add(mqttSubLabel);

        var metric2 = new CardPanel();
        metric2.Location = new Point(261, 354);
        metric2.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric2);
        var metric2Rail = new Panel();
        metric2Rail.BackColor = UiTheme.Info;
        metric2Rail.Location = new Point(0, 12);
        metric2Rail.Size = new Size(4, 62);
        metric2.Controls.Add(metric2Rail);
        var metric2Title = UiLabel("指令队列", UiTheme.SmallBold, UiTheme.Muted, 18, 12, true);
        metric2.Controls.Add(metric2Title);
        var metric2Icon = UiLabel("\uE8A7", UiTheme.IconSmall, UiTheme.Info, 76, 12, true);
        metric2.Controls.Add(metric2Icon);
        // 清理按钮放卡片右上角（layoutMetrics 按卡宽右对齐），与标题图标不冲突；
        // 点击立即清理等待执行的指令，不弹确认，正在执行的不受影响。
        var clearQueueBtn = new ModernButton();
        clearQueueBtn.Kind = ButtonKind.Ghost;
        clearQueueBtn.Text = "清理";
        clearQueueBtn.Glyph = "\uE74D";
        clearQueueBtn.GlyphGap = 2;
        clearQueueBtn.Location = new Point(239, 8);
        clearQueueBtn.Size = new Size(66, 28);
        clearQueueBtn.Enabled = false;
        uiTips.SetToolTip(clearQueueBtn, "清理等待执行的指令（不影响正在执行的）");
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
                            showToast("Muse小助手", "已清理 " + n + " 条等待执行的指令", ToastKind.Info);
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };
        metric2.Controls.Add(clearQueueBtn);
        var queueValueLabel = UiLabel("0 条", UiTheme.H3, UiTheme.Text, 18, 34, true);
        metric2.Controls.Add(queueValueLabel);
        var metric2Sub = UiLabel("等待执行的指令", UiTheme.Small, UiTheme.SubText, 18, 58, true);
        metric2.Controls.Add(metric2Sub);

        var metric3 = new CardPanel();
        metric3.Location = new Point(494, 354);
        metric3.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric3);
        var metric3Rail = new Panel();
        metric3Rail.BackColor = UiTheme.Success;
        metric3Rail.Location = new Point(0, 12);
        metric3Rail.Size = new Size(4, 62);
        metric3.Controls.Add(metric3Rail);
        var metric3Title = UiLabel("上次指令", UiTheme.SmallBold, UiTheme.Muted, 18, 12, true);
        metric3.Controls.Add(metric3Title);
        var metric3Icon = UiLabel("\uE81C", UiTheme.IconSmall, UiTheme.Success, 76, 12, true);
        metric3.Controls.Add(metric3Icon);
        var lastTimeLabel = UiLabel("—", UiTheme.H3, UiTheme.Text, 18, 34, true);
        metric3.Controls.Add(lastTimeLabel);
        var lastDescLabel = UiEllipsisLabel("还没有执行过指令", UiTheme.Small, UiTheme.SubText, 18, 58, 185);
        metric3.Controls.Add(lastDescLabel);

        // 日志区
        pageStatus.Controls.Add(UiLabel("活动日志", UiTheme.H3, UiTheme.Text, 28, 462, true));
        var liveTag = new TagLabel();
        liveTag.ShowDot = true;
        liveTag.Set("实时刷新", UiTheme.SuccessSoft, Color.FromArgb(22, 130, 84));
        liveTag.Location = new Point(28 + innerW - liveTag.Width, 454);
        pageStatus.Controls.Add(liveTag);
        var logConsole = new LogConsole();
        logConsole.Location = new Point(28, 488);
        logConsole.Size = new Size(innerW, ch - 24 - 488);
        pageStatus.Controls.Add(logConsole);

        // ================= 设置页 =================
        addHeader(pageSettings, "设置", "小助手的启动、更新与版本信息。");

        var startupCard = new CardPanel();
        startupCard.Location = new Point(28, 68);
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
        updateCard.Location = new Point(28, 176);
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
        var lblUpdateState = UiLabel("当前版本 v" + Version + " · 已是最新", UiTheme.Small, UiTheme.SubText, 22, 130, true);
        updateCard.Controls.Add(lblUpdateState);
        var checkBtn = new ModernButton();
        checkBtn.Kind = ButtonKind.Primary;
        checkBtn.Glyph = "\uE895";
        checkBtn.Text = "检查更新";
        checkBtn.Location = new Point(innerW - 22 - 132, 104);
        checkBtn.Size = new Size(132, 38);
        checkBtn.Click += delegate { CheckForUpdate(true); };
        updateCard.Controls.Add(checkBtn);

        var dataCard = new CardPanel();
        dataCard.Location = new Point(28, 352);
        dataCard.Size = new Size(innerW, 96);
        pageSettings.Controls.Add(dataCard);
        var dataTitle = UiLabel("安装与数据", UiTheme.H3, UiTheme.Text, 22, 16, true);
        dataCard.Controls.Add(dataTitle);
        addTipAfter(dataCard, "配置与日志都保存在此目录；EMQX Platform API Key/Secret 只写入本机配置，不写日志。", dataTitle);
        dataCard.Controls.Add(UiLabel("安装目录", UiTheme.LabelFont, UiTheme.Muted, 22, 54, true));
        var dataDirLabel = UiEllipsisLabel(AppDir, UiTheme.Body, UiTheme.Text, 130, 50, innerW - 130 - 160);
        makeLink(dataDirLabel, "点击打开文件夹", delegate { openFolder(AppDir); });
        dataCard.Controls.Add(dataDirLabel);
        var openDirBtn2 = new ModernButton();
        openDirBtn2.Kind = ButtonKind.Secondary;
        openDirBtn2.Glyph = "\uE838";
        openDirBtn2.Text = "打开目录";
        openDirBtn2.Location = new Point(innerW - 22 - 124, 44);
        openDirBtn2.Size = new Size(124, 32);
        openDirBtn2.Click += delegate { openFolder(AppDir); };
        dataCard.Controls.Add(openDirBtn2);

        // ================= MQTT 设置页 =================
        addHeader(pageMqtt, "MQTT 设置", "MQTT 模式下在这里配置 broker 连接；文件模式下本页不可用。");
        var mqttFileModeLabel = UiLabel("当前为文件模式，MQTT 已断开，本页配置不可用。切回 MQTT 模式在「运行状态」页。",
            UiTheme.BodyBold, UiTheme.Warning, 28, 52, true);
        mqttFileModeLabel.Visible = false;
        pageMqtt.Controls.Add(mqttFileModeLabel);
        MqttConfig cfg = LoadOrCreateMqttConfig();

        // 通道选择
        var channelCard = new CardPanel();
        channelCard.Location = new Point(28, 84);
        channelCard.Size = new Size(innerW, 78);
        pageMqtt.Controls.Add(channelCard);
        // 通道卡顶部一栏从左到右：渠道切换（公共MQTT / EMQX Cloud）、
        // 连接状态、连接开关、复制链接、文件位置。
        // 右侧组整体右对齐（refresh 按缩放后宽度重摆），间距拉开不重叠。
        var publicBtn = new ModernButton();
        publicBtn.Text = "公共MQTT";
        publicBtn.Glyph = "\uE774";
        publicBtn.GlyphGap = 2;
        publicBtn.Location = new Point(20, 20);
        publicBtn.Size = new Size(124, 38);
        channelCard.Controls.Add(publicBtn);
        var emqxBtn = new ModernButton();
        emqxBtn.Text = "EMQX Cloud";
        emqxBtn.Glyph = "\uE753";
        emqxBtn.GlyphGap = 2;
        emqxBtn.Location = new Point(156, 20);
        emqxBtn.Size = new Size(140, 38);
        channelCard.Controls.Add(emqxBtn);
        // 连接状态 pill：如实显示已连接/未连接/重连中/已断开等
        var mqttStateTag = new TagLabel();
        mqttStateTag.ShowDot = true;
        mqttStateTag.Set(UiMqttText(MqttState), UiMqttBack(MqttState), UiMqttColor(MqttState));
        mqttStateTag.Location = new Point(470, 22);
        channelCard.Controls.Add(mqttStateTag);
        // 连接开关（Toggle）：开=启用（状态同步已连接/重连中），
        // 关=手动断开（状态已断开，不自动重连，跨重启保持关）。
        // 与工作模式切换区分：关开关不等于切文件模式。
        var mqttToggle = new ToggleSwitch();
        mqttToggle.Checked = !MqttManualOff;
        mqttToggle.Location = new Point(574, 23);
        mqttToggle.Size = new Size(56, 32);
        uiTips.SetToolTip(mqttToggle, "MQTT 连接开关：关=手动断开，不自动重连");
        mqttToggle.CheckedChanged += delegate
        {
            SetMqttManualOff(!mqttToggle.Checked);
            if (refresh != null) refresh();
        };
        channelCard.Controls.Add(mqttToggle);
        // 复制链接：复制已保存生效的配置（点击处理在下方表单建好后挂，
        // 要先核对界面有没有未保存改动），格式与配置文件一致，发给 AI 可自动连接。
        var copyConnBtn = new ModernButton();
        copyConnBtn.Kind = ButtonKind.Secondary;
        copyConnBtn.Glyph = "\uE8C8";
        copyConnBtn.GlyphGap = 2;
        copyConnBtn.Text = "复制链接";
        copyConnBtn.Location = new Point(648, 20);
        copyConnBtn.Size = new Size(110, 38);
        uiTips.SetToolTip(copyConnBtn,
            "复制已保存生效的连接信息（与配置文件格式一致），发给AI可自动连接。有未保存改动时请先保存再复制。");
        channelCard.Controls.Add(copyConnBtn);
        // 文件位置：原 Broker 卡片里的「配置文件位置」移到顶部栏，行为不变
        var cfgPathBtn = new ModernButton();
        cfgPathBtn.Kind = ButtonKind.Secondary;
        cfgPathBtn.Glyph = "\uE838";
        cfgPathBtn.GlyphGap = 2;
        cfgPathBtn.Text = "文件位置";
        cfgPathBtn.Location = new Point(858, 20);
        cfgPathBtn.Size = new Size(110, 38);
        uiTips.SetToolTip(cfgPathBtn, "点击打开配置文件所在文件夹");
        cfgPathBtn.Click += delegate
        {
            try { Process.Start("explorer.exe", "/select,\"" + MqttConfigFile + "\""); }
            catch (Exception ex) { showToast("打开失败", "无法打开配置文件位置：" + ex.Message, ToastKind.Error); }
        };
        channelCard.Controls.Add(cfgPathBtn);

        // ---------- 公共 broker 面板 ----------
        // 与 EMQX 子页同规格放大：标签 11pt 加粗、说明 10.5pt、输入框 11pt 高 50。
        var pubLabelFont = UiTheme.LabelFont;
        var pubDescFont = UiTheme.DescFont;
        var pubInputFont = UiTheme.InputFont;
        var pubBtnFont = UiTheme.ButtonFont;
        var publicPanel = new Panel();
        publicPanel.Location = new Point(0, 174);
        publicPanel.Size = new Size(contentW, 706);
        publicPanel.BackColor = UiTheme.Bg;
        pageMqtt.Controls.Add(publicPanel);

        var cardConn = new CardPanel();
        cardConn.Location = new Point(28, 0);
        cardConn.Size = new Size(innerW, 552);
        publicPanel.Controls.Add(cardConn);
        var connTitle = UiLabel("Broker 连接", UiTheme.H2, UiTheme.Text, 22, 16, true);
        cardConn.Controls.Add(connTitle);
        addTipAfter(cardConn, "配置文件：%LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json。\r\n更换主题或密钥后旧配置立即失效，智能体需重新读取配置。", connTitle);
        var pubDesc = UiLabel("公共MQTT连接信息。主题前缀和密钥用于加密签名，智能体读取配置文件后才能发指令；更换后旧配置立即失效。", pubDescFont, UiTheme.SubText, 22, 52, false);
        pubDesc.Size = new Size(innerW - 44, 48);
        cardConn.Controls.Add(pubDesc);
        uiTips.SetToolTip(pubDesc, pubDesc.Text);
        pubDesc.Text = "公共MQTT连接信息。";
        Action<string, int, int> fieldLabel = delegate(string text, int x, int y)
        {
            cardConn.Controls.Add(UiLabel(text, pubLabelFont, UiTheme.SubText, x, y, true));
        };

        fieldLabel("Broker 地址", 22, 124);
        var pubBrokerBox = new InputBox();
        pubBrokerBox.Location = new Point(22, 156);
        pubBrokerBox.Size = new Size(430, 50);
        pubBrokerBox.Inner.Font = pubInputFont;
        pubBrokerBox.Text = cfg.PublicBroker;
        cardConn.Controls.Add(pubBrokerBox);

        fieldLabel("端口", 472, 124);
        var pubPortBox = new InputBox();
        pubPortBox.Location = new Point(472, 156);
        pubPortBox.Size = new Size(100, 50);
        pubPortBox.Inner.Font = pubInputFont;
        pubPortBox.Text = cfg.PublicPort.ToString();
        cardConn.Controls.Add(pubPortBox);

        fieldLabel("TLS 加密", 590, 124);
        var pubTlsToggle = new ToggleSwitch();
        pubTlsToggle.Location = new Point(590, 168);
        pubTlsToggle.Checked = cfg.PublicTls;
        cardConn.Controls.Add(pubTlsToggle);

        fieldLabel("用户名", 22, 240);
        var pubUserBox = new InputBox();
        pubUserBox.Location = new Point(22, 272);
        pubUserBox.Size = new Size(310, 50);
        pubUserBox.Inner.Font = pubInputFont;
        pubUserBox.Text = cfg.PublicUsername;
        cardConn.Controls.Add(pubUserBox);

        fieldLabel("密码", 352, 240);
        var pubPassBox = new InputBox();
        pubPassBox.Location = new Point(352, 272);
        pubPassBox.Size = new Size(310, 50);
        pubPassBox.Inner.Font = pubInputFont;
        pubPassBox.Text = cfg.PublicPassword;
        pubPassBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubPassBox);

        fieldLabel("主题前缀", 22, 356);
        var pubTopicBox = new InputBox();
        pubTopicBox.Location = new Point(22, 388);
        pubTopicBox.Size = new Size(310, 50);
        pubTopicBox.Inner.Font = pubInputFont;
        pubTopicBox.Text = cfg.Topic;
        cardConn.Controls.Add(pubTopicBox);

        fieldLabel("密钥", 352, 356);
        var pubKeyBox = new InputBox();
        pubKeyBox.Location = new Point(352, 388);
        pubKeyBox.Size = new Size(310, 50);
        pubKeyBox.Inner.Font = pubInputFont;
        pubKeyBox.Text = cfg.Key;
        pubKeyBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubKeyBox);

        var pubSaveBtn = new ModernButton();
        pubSaveBtn.Kind = ButtonKind.Primary;
        pubSaveBtn.Glyph = "\uE74E";
        pubSaveBtn.Text = "保存并重连";
        pubSaveBtn.Font = pubBtnFont;
        pubSaveBtn.Location = new Point(28, 568);
        pubSaveBtn.Size = new Size(180, 50);
        publicPanel.Controls.Add(pubSaveBtn);

        var pubRegenBtn = new ModernButton();
        pubRegenBtn.Kind = ButtonKind.Secondary;
        pubRegenBtn.Glyph = "\uE72C";
        pubRegenBtn.Text = "随机生成主题和密钥";
        pubRegenBtn.Font = pubBtnFont;
        pubRegenBtn.Location = new Point(220, 568);
        pubRegenBtn.Size = new Size(260, 50);
        publicPanel.Controls.Add(pubRegenBtn);
        var pubDirtyLabel = UiLabel("有未保存的修改", UiTheme.SmallBold, UiTheme.Warning, 500, 584, true);
        pubDirtyLabel.Visible = false;
        publicPanel.Controls.Add(pubDirtyLabel);

        // ---------- EMQX Cloud 面板 ----------
        // 子菜单拆分：平台配置 / 部署连接 各独占一屏，字号放大、间距松开。
        var emqxPanel = new Panel();
        emqxPanel.Location = new Point(0, 174);
        emqxPanel.Size = new Size(contentW, 706);
        emqxPanel.BackColor = UiTheme.Bg;
        emqxPanel.Visible = false;
        pageMqtt.Controls.Add(emqxPanel);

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
        emqxPlatformTabBtn.Location = new Point(28, 0);
        emqxPlatformTabBtn.Size = new Size(190, 46);
        emqxPanel.Controls.Add(emqxPlatformTabBtn);
        var emqxConnTabBtn = new ModernButton();
        emqxConnTabBtn.Text = "部署连接";
        emqxConnTabBtn.Glyph = "\uE774";
        emqxConnTabBtn.Font = emqxBtnFont;
        emqxConnTabBtn.Location = new Point(230, 0);
        emqxConnTabBtn.Size = new Size(190, 46);
        emqxPanel.Controls.Add(emqxConnTabBtn);
        emqxPlatformTabBtn.Click += delegate { emqxTab = "platform"; if (emqxTabUi != null) emqxTabUi(); };
        emqxConnTabBtn.Click += delegate { emqxTab = "conn"; if (emqxTabUi != null) emqxTabUi(); };

        var emqxCard = new CardPanel();
        emqxCard.Location = new Point(28, 62);
        emqxCard.Size = new Size(innerW, 552);
        emqxPanel.Controls.Add(emqxCard);
        var emqxTitle = UiLabel("EMQX Cloud Platform API", UiTheme.H2, UiTheme.Text, 22, 16, true);
        emqxCard.Controls.Add(emqxTitle);
        addTipAfter(emqxCard, "在 EMQX Cloud 控制台 → Settings → Platform API Key 创建（需 Deployment 管理权限）。\r\n国际站与国内站域名不同，填错区域 Key 会验证失败；Key/Secret 只存本机配置，不写日志。\r\n点击「一键创建并启用」会自动复用已有 Serverless 部署，没有则新建（新建前会弹确认；建议先在控制台把消费限额设为 0）。", emqxTitle);

        var emqxPlatformDesc = UiLabel("填 EMQX Cloud 的 Platform API 凭据，一键复用或创建 Serverless 部署。Key/Secret 只存本机配置，不写日志。", emqxDescFont, UiTheme.SubText, 22, 52, false);
        emqxPlatformDesc.Size = new Size(innerW - 44, 48);
        emqxCard.Controls.Add(emqxPlatformDesc);
        uiTips.SetToolTip(emqxPlatformDesc, emqxPlatformDesc.Text);
        emqxPlatformDesc.Text = "填写 EMQX Cloud Platform API 凭据。";
        emqxCard.Controls.Add(UiLabel("API 基础地址", emqxLabelFont, UiTheme.SubText, 22, 124, true));
        var apiBaseBox = new InputBox();
        apiBaseBox.Location = new Point(22, 156);
        apiBaseBox.Size = new Size(innerW - 44, 50);
        apiBaseBox.Inner.Font = emqxInputFont;
        apiBaseBox.Text = EmqxNormalizeBase(cfg.EmqxApiBase);
        emqxCard.Controls.Add(apiBaseBox);

        emqxCard.Controls.Add(UiLabel("Platform API Key", emqxLabelFont, UiTheme.SubText, 22, 240, true));
        var apiKeyBox = new InputBox();
        apiKeyBox.Location = new Point(22, 272);
        apiKeyBox.Size = new Size(310, 50);
        apiKeyBox.Inner.Font = emqxInputFont;
        apiKeyBox.Text = cfg.EmqxApiKey;
        apiKeyBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiKeyBox);

        emqxCard.Controls.Add(UiLabel("API Secret", emqxLabelFont, UiTheme.SubText, 352, 240, true));
        var apiSecretBox = new InputBox();
        apiSecretBox.Location = new Point(352, 272);
        apiSecretBox.Size = new Size(310, 50);
        apiSecretBox.Inner.Font = emqxInputFont;
        apiSecretBox.Text = cfg.EmqxApiSecret;
        apiSecretBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiSecretBox);

        var platformLabel = UiLabel("云平台（新建部署时用）", emqxLabelFont, UiTheme.SubText, 22, 356, true);
        emqxCard.Controls.Add(platformLabel);
        var platformBox = new InputBox();
        platformBox.Location = new Point(22, 388);
        platformBox.Size = new Size(310, 50);
        platformBox.Inner.Font = emqxInputFont;
        platformBox.Text = cfg.EmqxPlatform;
        emqxCard.Controls.Add(platformBox);
        emqxCard.Controls.Add(UiLabel("区域（新建部署时用）", emqxLabelFont, UiTheme.SubText, 352, 356, true));
        var regionBox = new InputBox();
        regionBox.Location = new Point(352, 388);
        regionBox.Size = new Size(310, 50);
        regionBox.Inner.Font = emqxInputFont;
        regionBox.Text = cfg.EmqxRegion;
        emqxCard.Controls.Add(regionBox);
        addTipAfter(emqxCard, "国际站默认 aws / us-east-1。国内站（cloud.emqx.com）的平台与区域取值请照控制台已有部署的 platform / region 填写，填错创建会报错；已有部署时这两个值不参与连接。", platformLabel);

        var createBtn = new ModernButton();
        createBtn.Kind = ButtonKind.Primary;
        createBtn.Glyph = "\uE753";
        createBtn.Text = "一键创建并启用";
        createBtn.Font = emqxBtnFont;
        createBtn.Location = new Point(22, 468);
        createBtn.Size = new Size(240, 54);
        emqxCard.Controls.Add(createBtn);
        // 状态文字放按钮右边同一行、垂直居中；宽度留足，长提示自动换行不被裁
        var emqxStatusLabel = UiLabel("尚未执行", emqxDescFont, UiTheme.SubText, 282, 468, false);
        emqxStatusLabel.Size = new Size(innerW - 282 - 22, 54);
        emqxStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
        emqxCard.Controls.Add(emqxStatusLabel);

        var emqxConnCard = new CardPanel();
        emqxConnCard.Location = new Point(28, 62);
        emqxConnCard.Size = new Size(innerW, 552);
        emqxPanel.Controls.Add(emqxConnCard);
        var emqxConnTitle = UiLabel("部署连接信息", UiTheme.H2, UiTheme.Text, 22, 16, true);
        emqxConnCard.Controls.Add(emqxConnTitle);
        addTipAfter(emqxConnCard, "EMQX Serverless 不支持通过 Platform API 创建 MQTT 账号：请到控制台 → 访问控制 → 认证，添加该部署的 MQTT 用户名/密码后填到上面，再点「保存并重连」。\r\nBroker 地址请填域名不要填 IP：TLS 证书按域名校验（SNI），填 IP 会握手失败。status 回执里 mqtt=connected 即成功；长期无连接部署可能被系统暂停，连接失败时可在页面右上角看到状态，也可一键切回公共MQTT。", emqxConnTitle);
        var emqxConnDesc = UiLabel("部署的 Broker 连接信息。Broker 地址填域名不要填 IP，TLS 证书按域名校验。用户名/密码在 EMQX 控制台「访问控制 → 认证」里添加。", emqxDescFont, UiTheme.SubText, 22, 52, false);
        emqxConnDesc.Size = new Size(innerW - 44, 48);
        emqxConnCard.Controls.Add(emqxConnDesc);
        uiTips.SetToolTip(emqxConnDesc, emqxConnDesc.Text);
        emqxConnDesc.Text = "填写部署的 Broker 连接信息。";
        Action<string, int, int> emqxFieldLabel = delegate(string text, int x, int y)
        {
            emqxConnCard.Controls.Add(UiLabel(text, emqxLabelFont, UiTheme.SubText, x, y, true));
        };

        emqxFieldLabel("Broker 地址", 22, 124);
        var emqxBrokerBox = new InputBox();
        emqxBrokerBox.Location = new Point(22, 156);
        emqxBrokerBox.Size = new Size(430, 50);
        emqxBrokerBox.Inner.Font = emqxInputFont;
        emqxBrokerBox.Text = cfg.EmqxBroker;
        emqxConnCard.Controls.Add(emqxBrokerBox);

        emqxFieldLabel("端口", 472, 124);
        var emqxPortBox = new InputBox();
        emqxPortBox.Location = new Point(472, 156);
        emqxPortBox.Size = new Size(100, 50);
        emqxPortBox.Inner.Font = emqxInputFont;
        emqxPortBox.Text = cfg.EmqxPort.ToString();
        emqxConnCard.Controls.Add(emqxPortBox);

        emqxFieldLabel("TLS 加密", 590, 124);
        var emqxTlsToggle = new ToggleSwitch();
        emqxTlsToggle.Location = new Point(590, 168);
        emqxTlsToggle.Checked = cfg.EmqxTls;
        emqxConnCard.Controls.Add(emqxTlsToggle);

        emqxFieldLabel("用户名", 22, 240);
        var emqxUserBox = new InputBox();
        emqxUserBox.Location = new Point(22, 272);
        emqxUserBox.Size = new Size(310, 50);
        emqxUserBox.Inner.Font = emqxInputFont;
        emqxUserBox.Text = cfg.EmqxUsername;
        emqxConnCard.Controls.Add(emqxUserBox);

        emqxFieldLabel("密码", 352, 240);
        var emqxPassBox = new InputBox();
        emqxPassBox.Location = new Point(352, 272);
        emqxPassBox.Size = new Size(310, 50);
        emqxPassBox.Inner.Font = emqxInputFont;
        emqxPassBox.Text = cfg.EmqxPassword;
        emqxPassBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxPassBox);

        emqxFieldLabel("主题前缀", 22, 356);
        var emqxTopicBox = new InputBox();
        emqxTopicBox.Location = new Point(22, 388);
        emqxTopicBox.Size = new Size(310, 50);
        emqxTopicBox.Inner.Font = emqxInputFont;
        emqxTopicBox.Text = cfg.Topic;
        emqxConnCard.Controls.Add(emqxTopicBox);

        emqxFieldLabel("密钥", 352, 356);
        var emqxKeyBox = new InputBox();
        emqxKeyBox.Location = new Point(352, 388);
        emqxKeyBox.Size = new Size(310, 50);
        emqxKeyBox.Inner.Font = emqxInputFont;
        emqxKeyBox.Text = cfg.Key;
        emqxKeyBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxKeyBox);

        var emqxSaveBtn = new ModernButton();
        emqxSaveBtn.Kind = ButtonKind.Primary;
        emqxSaveBtn.Glyph = "\uE74E";
        emqxSaveBtn.Text = "保存并重连";
        emqxSaveBtn.Font = emqxBtnFont;
        emqxSaveBtn.Location = new Point(28, 630);
        emqxSaveBtn.Size = new Size(180, 50);
        emqxPanel.Controls.Add(emqxSaveBtn);

        var emqxRegenBtn = new ModernButton();
        emqxRegenBtn.Kind = ButtonKind.Secondary;
        emqxRegenBtn.Glyph = "\uE72C";
        emqxRegenBtn.Text = "随机生成主题和密钥";
        emqxRegenBtn.Font = emqxBtnFont;
        emqxRegenBtn.Location = new Point(220, 630);
        emqxRegenBtn.Size = new Size(260, 50);
        emqxPanel.Controls.Add(emqxRegenBtn);
        var emqxDirtyLabel = UiLabel("有未保存的修改", UiTheme.SmallBold, UiTheme.Warning, 500, 646, true);
        emqxDirtyLabel.Visible = false;
        emqxPanel.Controls.Add(emqxDirtyLabel);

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
        Action channelUi = delegate
        {
            publicPanel.Visible = selectedChannel == "public";
            emqxPanel.Visible = selectedChannel == "emqx";
            publicBtn.Kind = selectedChannel == "public" ? ButtonKind.Primary : ButtonKind.Secondary;
            emqxBtn.Kind = selectedChannel == "emqx" ? ButtonKind.Primary : ButtonKind.Secondary;
            publicBtn.Invalidate();
            emqxBtn.Invalidate();
        };
        Action<string> selectChannel = delegate(string targetChannel)
        {
            if (targetChannel == selectedChannel) return;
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
        publicBtn.Click += delegate { selectChannel("public"); };
        emqxBtn.Click += delegate { selectChannel("emqx"); };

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
        // 自动重连失败不弹，避免骚扰。界面只保留右上角状态标签。
        bool pendingResult = false;
        DateTime pendingSince = DateTime.MinValue;
        string pendingChannelName = "";
        Action<string, string, ToolTipIcon> toast = delegate(string title, string text, ToolTipIcon icon)
        {
            ToastKind kind = icon == ToolTipIcon.Error ? ToastKind.Error :
                             icon == ToolTipIcon.Warning ? ToastKind.Warning : ToastKind.Info;
            if (text != null && (text.IndexOf("已连接") >= 0)) kind = ToastKind.Success;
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
            string notice = WorkMode == "mqtt" ? "已保存，正在重连…" : "已保存；当前是文件模式，切回 MQTT 模式后生效。";
            Color noticeColor = UiTheme.Info;
            if (next.Channel == "public" && next.Broker.Length == 0)
            {
                notice = "已保存；Broker 地址为空，无法连接。";
                noticeColor = UiTheme.Warning;
            }
            else if (next.Channel == "emqx")
            {
                if (next.EmqxBroker.Length == 0)
                {
                    notice = "已保存；请先点「一键创建并启用」或填写 Broker 地址。";
                    noticeColor = UiTheme.Warning;
                }
                else if (next.EmqxUsername.Length == 0 || next.EmqxPassword.Length == 0)
                {
                    notice = "已保存；MQTT 用户名/密码为空，EMQX 会拒绝连接。";
                    noticeColor = UiTheme.Warning;
                }
            }
            try { AtomicWriteText(MqttConfigFile, MqttConfigToJson(next)); } catch { }
            cfg = next;
            pubDirtyLabel.Visible = false;
            emqxDirtyLabel.Visible = false;
            SetMqttManualOff(false);  // 「保存并重连」是明确重连意图，解除手动断开
            RequestMqttRestart();
            toast("Muse小助手", notice,
                noticeColor == UiTheme.Danger ? ToolTipIcon.Error :
                noticeColor == UiTheme.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
            // 配置本身没问题时，等真实连接结果再提示一次成功/失败
            pendingResult = WorkMode == "mqtt" && noticeColor == UiTheme.Info;
            pendingSince = DateTime.Now;
            pendingChannelName = next.Channel == "public" ? "公共MQTT" : "EMQX Cloud";
            if (refresh != null) refresh();
        };
        pubSaveBtn.Click += delegate { saveConfig(); };
        emqxSaveBtn.Click += delegate { saveConfig(); };

        // 复制链接：只复制已保存生效的配置。界面上有未保存改动
        // （含切了渠道还没保存）时先提示保存，避免把半成品发出去。
        // 复制内容只进本机剪贴板，绝不写日志。
        copyConnBtn.Click += delegate
        {
            bool unsaved = selectedChannel != cfg.Channel;
            if (!unsaved && selectedChannel == "public")
            {
                int p;
                int port = int.TryParse(pubPortBox.Text.Trim(), out p) ? p : 1883;
                unsaved = pubBrokerBox.Text.Trim() != cfg.PublicBroker ||
                    port != cfg.PublicPort || pubTlsToggle.Checked != cfg.PublicTls ||
                    pubUserBox.Text.Trim() != cfg.PublicUsername ||
                    pubPassBox.Text != cfg.PublicPassword ||
                    pubTopicBox.Text.Trim() != cfg.Topic ||
                    pubKeyBox.Text.Trim() != cfg.Key;
            }
            else if (!unsaved)
            {
                int p;
                int port = int.TryParse(emqxPortBox.Text.Trim(), out p) ? p : 8883;
                unsaved = emqxBrokerBox.Text.Trim() != cfg.EmqxBroker ||
                    port != cfg.EmqxPort || emqxTlsToggle.Checked != cfg.EmqxTls ||
                    emqxUserBox.Text.Trim() != cfg.EmqxUsername ||
                    emqxPassBox.Text != cfg.EmqxPassword ||
                    emqxTopicBox.Text.Trim() != cfg.Topic ||
                    emqxKeyBox.Text.Trim() != cfg.Key;
            }
            if (unsaved)
            {
                showToast("Muse小助手", "有未保存的修改，请先点「保存并重连」再复制连接信息。", ToastKind.Warning);
                return;
            }
            try
            {
                Clipboard.SetText(MqttConnectionInfoJson(cfg));
                showToast("Muse小助手", "已复制连接信息，发给AI可自动连接电脑", ToastKind.Success);
            }
            catch (Exception ex)
            {
                showToast("复制失败", "无法写入剪贴板：" + ex.Message, ToastKind.Error);
            }
        };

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
                emqxStatusLabel.Text = "请先填写 Platform API Key 和 API Secret。";
                showToast("Muse小助手", "请先填写 Platform API Key 和 API Secret。", ToastKind.Warning);
                return;
            }
            createBtn.Enabled = false;
            createBtn.Text = "正在处理…";
            createBtn.Invalidate();
            emqxStatusLabel.ForeColor = UiTheme.Info;
            emqxStatusLabel.Text = "正在验证 Platform API Key…";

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
                                confirmOverlay.ShowConfirm("创建 EMQX Cloud 部署",
                                    "没有找到可复用的 Serverless 部署，将新建一个（平台 " +
                                    (platform.Length > 0 ? platform : "aws") + " / 区域 " +
                                    (region.Length > 0 ? region : "us-east-1") + "）。\r\n\r\n" +
                                    "Serverless 有每月免费额度，超出后可能计费。建议先在 EMQX Cloud 控制台把消费限额设为 0，额度用完自动停、不会扣费。\r\n\r\n确定创建吗？",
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
                            emqxStatusLabel.ForeColor = ok ? Color.FromArgb(22, 130, 84) : (message.IndexOf("尚未") >= 0 ? UiTheme.Warning : UiTheme.Danger);
                        }
                        if (ok)
                        {
                            cfg = result;
                            selectedChannel = "emqx";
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
                            SetMqttManualOff(false);
                            RequestMqttRestart();
                            toast("Muse小助手", message + "正在连接…", ToolTipIcon.Info);
                            pendingResult = true;
                            pendingSince = DateTime.Now;
                            pendingChannelName = "EMQX Cloud";
                            if (refresh != null) refresh();
                        }
                        else
                        {
                            toast("Muse小助手", "EMQX Cloud 操作未完成：" + message, ToolTipIcon.Warning);
                        }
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
        addHeader(pageAbout, "关于", "Muse 小助手 · 给 Muse 当手的 Windows 常驻助手。");

        var heroAbout = new CardPanel();
        heroAbout.Location = new Point(28, 68);
        heroAbout.Size = new Size(innerW, 196);
        pageAbout.Controls.Add(heroAbout);
        if (appBmp != null)
        {
            var pic2 = new PictureBox();
            pic2.Location = new Point(24, 28);
            pic2.Size = new Size(56, 56);
            pic2.SizeMode = PictureBoxSizeMode.Zoom;
            pic2.BackColor = Color.Transparent;
            pic2.Image = appBmp;
            heroAbout.Controls.Add(pic2);
        }
        heroAbout.Controls.Add(UiLabel("Muse 小助手", UiTheme.DisplayFont, UiTheme.Text, 100, 24, true));
        var verTag = new TagLabel();
        verTag.ShowDot = false;
        verTag.Set("v" + Version, UiTheme.AccentSoft, Color.FromArgb(18, 118, 138));
        verTag.Location = new Point(100, 60);
        heroAbout.Controls.Add(verTag);
        heroAbout.Controls.Add(UiLabel("Windows 常驻助手", UiTheme.Small, UiTheme.Muted, 100 + verTag.Width + 10, 68, true));
        var descLabel = UiLabel("帮 Muse 操作这台电脑的管理员常驻小助手。\r\n工作模式两种二选一：MQTT 模式或文件模式，在「运行状态」页切换。", UiTheme.Body, UiTheme.SubText, 100, 102, false);
        descLabel.Size = new Size(innerW - 124, 46);
        heroAbout.Controls.Add(descLabel);
        string[] chips = new string[] { "模拟点击", "键盘输入", "屏幕截图", "执行命令", "ESP32 连接", "手机投屏" };
        int chipX = 100;
        for (int i = 0; i < chips.Length; i++)
        {
            var chip = new TagLabel();
            chip.ShowDot = false;
            chip.Set(chips[i], Color.FromArgb(241, 244, 249), UiTheme.SubText);
            chip.Location = new Point(chipX, 154);
            heroAbout.Controls.Add(chip);
            chipX += chip.Width + 8;
        }

        var infoAbout = new CardPanel();
        infoAbout.Location = new Point(28, 278);
        infoAbout.Size = new Size(innerW, 234);
        pageAbout.Controls.Add(infoAbout);
        Func<int, string, string, UiTextLabel> aboutRow = delegate(int y, string label, string value)
        {
            infoAbout.Controls.Add(UiLabel(label, UiTheme.LabelFont, UiTheme.Muted, 22, y + 2, true));
            var valueLabel = UiEllipsisLabel(value, UiTheme.Body, UiTheme.Text, 138, y, innerW - 138 - 110);
            infoAbout.Controls.Add(valueLabel);
            valueLabel.BringToFront();
            return valueLabel;
        };
        aboutRow(12, "当前版本", "v" + Version);
        makeLink(aboutRow(58, "GitHub 仓库", "github.com/mobaiit/muse-helper"), "点击打开仓库",
            delegate { openUrl("https://github.com/mobaiit/muse-helper"); });
        makeLink(aboutRow(104, "GitHub 更新", "github.com/mobaiit/muse-helper/releases"), "点击打开更新页面",
            delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); });
        makeLink(aboutRow(150, "ESP32 仓库", "github.com/mobaiit/esp32-iphone-controller"), "点击打开 ESP32 板子硬件仓库",
            delegate { openUrl("https://github.com/mobaiit/esp32-iphone-controller"); });
        aboutRow(196, "功能介绍", "点击、打字、截图、执行命令、ESP32 连接、手机投屏");
        for (int i = 0; i < 4; i++)
        {
            var sep = new Panel();
            sep.BackColor = UiTheme.Border;
            sep.Location = new Point(22, 50 + i * 46);
            sep.Size = new Size(innerW - 44, 1);
            infoAbout.Controls.Add(sep);
        }
        var repoBtn = new ModernButton();
        repoBtn.Kind = ButtonKind.Secondary;
        repoBtn.Glyph = "\uE8A7";
        repoBtn.Text = "";
        repoBtn.Location = new Point(innerW - 22 - 44, 53);
        repoBtn.Size = new Size(44, 30);
        repoBtn.Click += delegate { openUrl("https://github.com/mobaiit/muse-helper"); };
        infoAbout.Controls.Add(repoBtn);
        var visitBtn = new ModernButton();
        visitBtn.Kind = ButtonKind.Secondary;
        visitBtn.Glyph = "\uE8A7";
        visitBtn.Text = "";
        visitBtn.Location = new Point(innerW - 22 - 44, 99);
        visitBtn.Size = new Size(44, 30);
        visitBtn.Click += delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); };
        infoAbout.Controls.Add(visitBtn);
        var esp32RepoBtn = new ModernButton();
        esp32RepoBtn.Kind = ButtonKind.Secondary;
        esp32RepoBtn.Glyph = "\uE8A7";
        esp32RepoBtn.Text = "";
        esp32RepoBtn.Location = new Point(innerW - 22 - 44, 145);
        esp32RepoBtn.Size = new Size(44, 30);
        esp32RepoBtn.Click += delegate { openUrl("https://github.com/mobaiit/esp32-iphone-controller"); };
        infoAbout.Controls.Add(esp32RepoBtn);

        pageAbout.Controls.Add(UiLabel("关闭窗口不会退出，小助手会继续在系统托盘运行。退出在托盘右键菜单。", UiTheme.Small, UiTheme.Muted, 28, 532, true));


        // ================= ESP32 页 =================
        addHeader(pageEsp32, "ESP32 板子", "电脑和板子的蓝牙连接。");

        // 说明卡：这页干嘛的，大白话
        var esp32IntroCard = new CardPanel();
        esp32IntroCard.Location = new Point(28, 68);
        esp32IntroCard.Size = new Size(innerW, 100);
        pageEsp32.Controls.Add(esp32IntroCard);
        var esp32Intro = UiLabel(
            "• 板子是桥：指令经小助手 → 板子 → 蓝牙鼠标键盘操作手机（iPhone / 安卓均可）。\r\n" +
            "• 手机和板子的配对在板子屏幕上做，不在这页。\r\n" +
            "• 板子没连上就动不了手机；断线最多自动重连 3 次，失败可点「连接」手动重试。",
            UiTheme.Body, UiTheme.SubText, 22, 16, false);
        esp32Intro.Size = new Size(innerW - 44, 72);
        esp32IntroCard.Controls.Add(esp32Intro);

        // ---- 状态面板：只看，不操作 ----
        var esp32StatusCard = new CardPanel();
        esp32StatusCard.Location = new Point(28, 180);
        esp32StatusCard.Size = new Size(innerW, 168);
        pageEsp32.Controls.Add(esp32StatusCard);
        esp32StatusCard.Controls.Add(UiLabel("状态面板", UiTheme.H3, UiTheme.Muted, 22, 16, true));
        var lblEsp32State = UiEllipsisLabel(Esp32StatusLine(), UiTheme.H2, UiTheme.Text, 22, 42, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32State);
        var lblEsp32Detail = UiEllipsisLabel("板子：未选择    信号：-    配对：-    手机端：未知",
            UiTheme.Body, UiTheme.SubText, 22, 84, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32Detail);
        esp32StatusCard.Controls.Add(UiLabel("最近结果", UiTheme.SmallBold, UiTheme.Muted, 22, 114, true));
        var lblEsp32Result = UiLabel("暂无", UiTheme.Body, UiTheme.SubText, 22, 134, false);
        lblEsp32Result.Size = new Size(innerW - 44, 28);
        esp32StatusCard.Controls.Add(lblEsp32Result);

        // ---- 控制面板：自动扫描 / 选择 / 操作 ----
        var esp32Card = new CardPanel();
        esp32Card.Location = new Point(28, 364);
        esp32Card.Size = new Size(innerW, 300);
        pageEsp32.Controls.Add(esp32Card);
        esp32Card.Controls.Add(UiLabel("控制面板", UiTheme.H3, UiTheme.Muted, 22, 16, true));
        var lblEsp32ListTitle = UiLabel("附近的板子（自动扫描），选中一块再操作",
            UiTheme.Small, UiTheme.Muted, 22, 42, true);
        esp32Card.Controls.Add(lblEsp32ListTitle);
        var esp32List = new ListBox();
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
        Action esp32RefreshStatus = delegate
        {
            lblEsp32State.Text = Esp32StatusLine();
            var b = esp32Selected();
            lblEsp32Detail.Text = b == null
                ? "板子：未选择    信号：-    配对：-    " + Esp32PhoneStatusText()
                : "板子：" + b.Name + "    信号：" + b.Rssi + " dBm    配对：" +
                  (b.Paired ? "已配对" : "未配对") + "    " + Esp32PhoneStatusText();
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
            if (msg.IndexOf("配对") >= 0)
                return msg + "。下一步：先在板子屏幕点「控制 → 配对电脑」开窗，再点连接。";
            if (msg.IndexOf("超时") >= 0 || msg.IndexOf("没扫到") >= 0)
                return msg + "。下一步：确认板子供电、把板子靠近电脑，再等自动扫描刷新。";
            return msg + "。下一步：确认板子供电、电脑蓝牙开着，板子屏幕点「控制 → 配对电脑」后再连。";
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
                        msg = "已取消连接，自动重连已停；点「连接选中板子」恢复";
                    }
                    else msg = esp32FailHint("失败：" + ex.Message);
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
                        if (onDone != null && !cancelled && !msg.StartsWith("失败")) onDone();
                        esp32RefreshStatus();
                        esp32ApplyButtons();
                        showToast("ESP32 板子", msg,
                            cancelled ? ToastKind.Info :
                            msg.StartsWith("失败") ? ToastKind.Error : ToastKind.Success);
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
                if (manual) lblEsp32Result.Text = "正在" +
                    (esp32BusyKind == "connect" ? "连接" : "清除配对记录") + "，等它结束再扫描。";
                return;
            }
            if (!manual && Esp32IsConnected())
            {
                esp32AutoScanActive = false;
                lblEsp32ListTitle.Text = "已连接板子，不自动扫描；可点「扫描板子」手动扫描";
                return;
            }
            esp32Scanning = true;
            esp32ApplyButtons();
            if (manual) lblEsp32Result.Text = "扫描中…";
            lblEsp32ListTitle.Text = manual
                ? "附近的板子（手动扫描中…），选中一块再操作"
                : "附近的板子（自动扫描中，30 秒内没扫到自动停），选中一块再操作";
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
                                lblEsp32Result.Text = esp32FailHint("扫描失败：" + err);
                                if (manual) showToast("ESP32 板子", lblEsp32Result.Text, ToastKind.Error);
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
                            esp32List.Items.Add(b.Name + "（电脑入口）    " +
                                (b.Rssi != 0 ? "信号 " + b.Rssi + " dBm    " : "") +
                                (b.Paired ? "已配对" : "未配对") + (isConnected ? "    已连接" : ""));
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
                                ? "附近的板子（已连接板子保留在列表中），可点「扫描板子」手动刷新"
                                : "附近的板子（已停止自动扫描，可点「扫描板子」手动刷新），选中一块再操作";
                        }
                        else if (!esp32AutoScanActive || DateTime.Now >= esp32AutoScanDeadline)
                        {
                            esp32AutoScanActive = false;
                            lblEsp32ListTitle.Text = "附近的板子（自动扫描已停止，可点「扫描板子」手动扫描），选中一块再操作";
                            lblEsp32Result.Text = "没扫到板子。检查：板子有没有供电、板子屏幕点「控制 → 配对电脑」、把板子靠近电脑，然后点「扫描板子」。";
                        }
                        if (manual && !esp32Busy)
                        {
                            if (boards.Count > 0)
                            {
                                lblEsp32Result.Text = "扫描完成：扫到 " + boards.Count + " 块板子，选中一块再操作。";
                                esp32ShownResult = lblEsp32Result.Text;
                            }
                            showToast("ESP32 板子",
                                boards.Count > 0 ? "扫描完成：扫到 " + boards.Count + " 块板子" : "没扫到板子",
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
                lblEsp32ListTitle.Text = "已连接板子，不自动扫描；可点「扫描板子」手动扫描";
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
                lblEsp32Result.Text = "还没扫到板子，等自动扫描刷新，或点「扫描板子」。";
                showToast("ESP32 板子", lblEsp32Result.Text, ToastKind.Warning);
                return;
            }
            if (Esp32IsConnected() && b.Name == Esp32BoardName)
            {
                lblEsp32Result.Text = "已连接 " + b.Name + "，不用重复连接。";
                showToast("ESP32 板子", lblEsp32Result.Text, ToastKind.Info);
                return;
            }
            esp32Run("connect", "连接 " + b.Name + " 中…",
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
                lblEsp32Result.Text = "正在取消连接…";
                esp32ApplyButtons();
                return;
            }
            if (esp32Busy) return;
            if (!Esp32IsConnected())
            {
                // 自动重连等待中：取消重连，停自动重连等手动再连
                Esp32CancelConnect();
                esp32ShownResult = Esp32LastResult;
                lblEsp32Result.Text = "已取消自动重连，点「连接选中板子」手动连接。";
                showToast("ESP32 板子", lblEsp32Result.Text, ToastKind.Info);
                esp32RefreshStatus();
                esp32ApplyButtons();
                return;
            }
            esp32Run("disconnect", "断开中…", delegate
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
            esp32Run("ping", "ping 中…", delegate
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
                lblEsp32Result.Text = "还没选中板子，等自动扫描刷新后再清除。";
                showToast("ESP32 板子", lblEsp32Result.Text, ToastKind.Warning);
                return;
            }
            confirmOverlay.ShowConfirm("清除配对记录",
                "清除 " + b.Name + " 的配对记录？\r\n清除后会断开连接，下次连接需要板子屏幕点「控制 → 配对电脑」重新配对。",
                delegate(bool yes)
                {
                    if (!yes)
                    {
                        lblEsp32Result.Text = "已取消清除配对记录。";
                        return;
                    }
                    esp32Run("forget", "清除 " + b.Name + " 配对记录中…",
                        delegate { return Esp32ForgetBoard(b); },
                        delegate
                        {
                            // 列表里这块板子立刻改未配对，状态同步刷新
                            b.Paired = false;
                            int idx = esp32Boards.IndexOf(b);
                            if (idx >= 0 && idx < esp32List.Items.Count)
                                esp32List.Items[idx] = b.Name + "（电脑入口）    " +
                                    (b.Rssi != 0 ? "信号 " + b.Rssi + " dBm    " : "") + "未配对";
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

            esp32ConnectBtn.Text = connecting ? "连接中" + dots
                : connected ? "已连接" : "连接选中板子";
            esp32ConnectBtn.Enabled = !connecting && !connected && !otherBusy;

            if (esp32Cancelling)
            {
                esp32DiscBtn.Text = "取消中" + dots;
                esp32DiscBtn.Enabled = false;
            }
            else if (connecting)
            {
                esp32DiscBtn.Text = "取消连接";
                esp32DiscBtn.Enabled = true;
            }
            else if (esp32BusyKind == "disconnect")
            {
                esp32DiscBtn.Text = "断开中" + dots;
                esp32DiscBtn.Enabled = false;
            }
            else if (connected)
            {
                esp32DiscBtn.Text = "断开";
                esp32DiscBtn.Enabled = !otherBusy;
            }
            else if (Esp32StateText == "重连中" || Esp32StateText == "重连失败")
            {
                esp32DiscBtn.Text = "取消重连";
                esp32DiscBtn.Enabled = !otherBusy;
            }
            else
            {
                esp32DiscBtn.Text = "断开";
                esp32DiscBtn.Enabled = false;
            }

            esp32PingBtn.Text = esp32BusyKind == "ping" ? "ping 中" + dots : "测试 ping";
            esp32PingBtn.Enabled = !esp32Busy && !connecting;

            esp32ForgetBtn.Text = esp32BusyKind == "forget" ? "清除中" + dots : "清除配对记录";
            esp32ForgetBtn.Enabled = !esp32Busy && !connecting;

            esp32ScanBtn.Text = esp32Scanning ? "扫描中" + dots : "扫描板子";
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
                lblEsp32Result.Text = "已连接 " + b.Name + "，不用重复连接。";
                return;
            }
            esp32Run("connect", "连接 " + b.Name + " 中…（没配对会自动配对，先开板子「配对电脑」窗）",
                delegate { return Esp32ConnectBoard(b); }, null);
        };

        // ================= 投屏页 =================
        addHeader(pageAirPlay, "UxPlay投屏", "手机 AirPlay 镜像到电脑。组件单独下载，小助手负责检测和启停。");
        var airCard = new CardPanel();
        airCard.Location = new Point(28, 68);
        airCard.Size = new Size(innerW, 116);
        pageAirPlay.Controls.Add(airCard);
        var lblAirState = UiEllipsisLabel(AirPlayStateShort(), UiTheme.H2, UiTheme.Text, 22, 18, 250);
        airCard.Controls.Add(lblAirState);
        var lblAirResult = UiEllipsisLabel(AirPlayDefaultHint(), UiTheme.Body, UiTheme.SubText, 292, 20, innerW - 314);
        airCard.Controls.Add(lblAirResult);

        ModernButton airStartBtn = null, airStopBtn = null, airUninstallBtn = null, airDlBtn = null, airFolderBtn = null, airResetBtn = null, airDiagBtn = null;

        Action<string, Func<string>> airRun = delegate(string busy, Func<string> work)
        {
            UiInteraction.SetEnabled(false, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airFolderBtn, airResetBtn, airDiagBtn);
            lblAirResult.Text = busy;
            UiInteraction.Run(form, null, work, delegate(string msg)
            {
                lblAirResult.Text = msg;
                lblAirState.Text = AirPlayStateShort();
                UiInteraction.SetEnabled(true, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airFolderBtn, airResetBtn, airDiagBtn);
                refresh();
            });
        };

        airStartBtn = new ModernButton();
        airStartBtn.Kind = ButtonKind.Primary;
        airStartBtn.Text = "启动/重启";
        airStartBtn.Location = new Point(22, 56);
        airStartBtn.Size = new Size(140, 42);
        airStartBtn.Click += delegate { airRun("启动/重启中…", delegate { return AirPlayRestart(); }); };
        airCard.Controls.Add(airStartBtn);

        airStopBtn = new ModernButton();
        airStopBtn.Kind = ButtonKind.Secondary;
        airStopBtn.Text = "停止投屏";
        airStopBtn.Location = new Point(174, 56);
        airStopBtn.Size = new Size(120, 42);
        airStopBtn.Click += delegate { airRun("停止中…", delegate { return AirPlayStop(); }); };
        airCard.Controls.Add(airStopBtn);

        airUninstallBtn = new ModernButton();
        airUninstallBtn.Kind = ButtonKind.Secondary;
        airUninstallBtn.Text = "卸载投屏";
        airUninstallBtn.Location = new Point(306, 56);
        airUninstallBtn.Size = new Size(120, 42);
        airUninstallBtn.Click += delegate
        {
            confirmOverlay.ShowConfirm("卸载投屏组件",
                "卸载投屏组件（UxPlay）？\r\n会停止投屏并删除 %LOCALAPPDATA%\\MuseHelper\\uxplay 目录，下次使用需重新一键安装。",
                delegate(bool yes)
                {
                    if (!yes) return;
                    airRun("卸载中…", delegate { return AirPlayUninstall(); });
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
            airRun("下载投屏组件中… 0%", delegate
            {
                return AirPlayInstall(delegate(int pct)
                {
                    try { form.BeginInvoke(new Action(delegate {
                        lblAirResult.Text = pct < 0 ? "解压安装中…" : "下载投屏组件中… " + pct + "%";
                        if (pct >= 100 || pct < 0) airDlBtn.Enabled = true;
                    })); } catch { }
                });
            });
        };
        airCard.Controls.Add(airDlBtn);

        airFolderBtn = new ModernButton();
        airFolderBtn.Kind = ButtonKind.Secondary;
        airFolderBtn.Text = "打开目录";
        airFolderBtn.Location = new Point(438, 56);
        airFolderBtn.Size = new Size(110, 42);
        airFolderBtn.Click += delegate { AirPlayOpenFolder(); };
        airCard.Controls.Add(airFolderBtn);

        airResetBtn = new ModernButton();
        airResetBtn.Kind = ButtonKind.Secondary;
        airResetBtn.Text = "复位窗口";
        airResetBtn.Location = new Point(560, 56);
        airResetBtn.Size = new Size(110, 42);
        airResetBtn.Click += delegate { lblAirResult.Text = AirPlayResetWindow(); };
        airCard.Controls.Add(airResetBtn);

        airDiagBtn = new ModernButton();
        airDiagBtn.Kind = ButtonKind.Secondary;
        airDiagBtn.Text = "投屏检测";
        airDiagBtn.Location = new Point(682, 56);
        airDiagBtn.Size = new Size(110, 42);
        airDiagBtn.Click += delegate
        {
            UiInteraction.SetEnabled(false, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airFolderBtn, airResetBtn, airDiagBtn);
            lblAirResult.Text = "检测中…";
            UiInteraction.Run(form, null, delegate { return AirPlayDiagnose(); }, delegate(string report)
            {
                UiInteraction.SetEnabled(true, airStartBtn, airStopBtn, airUninstallBtn, airDlBtn, airFolderBtn, airResetBtn, airDiagBtn);
                lblAirResult.Text = "检测完成，可复制诊断报告";
                UiInteraction.ShowReport(form, "投屏检测", report);
            });
        };
        airCard.Controls.Add(airDiagBtn);

        // 投屏配置（UxPlay 本身没有界面，只有命令行参数；这里可调并保存，下次启动生效）
        var airCfgCard = new CardPanel();
        airCfgCard.Location = new Point(28, 202);
        airCfgCard.Size = new Size(innerW, 310);
        pageAirPlay.Controls.Add(airCfgCard);
        airCfgCard.Controls.Add(UiLabel("投屏设置", UiTheme.H3, UiTheme.Text, 22, 20, true));

        Func<string, string[], string, int, int, ComboBox> airCfgCombo = delegate(string label, string[] items, string key, int x, int y)
        {
            var lab = UiLabel(label, UiTheme.LabelFont, UiTheme.SubText, x, y, true);
            airCfgCard.Controls.Add(lab);
            lab.Location = new Point(x, y + (32 - lab.Height) / 2);   // 名称与下拉框垂直居中
            var cb = new ComboBox();
            cb.DropDownStyle = ComboBoxStyle.DropDownList;
            cb.Font = UiTheme.InputFont;
            cb.Location = new Point(x + 100, y);
            cb.Size = new Size(206, 32);
            foreach (string it in items) cb.Items.Add(it);
            cb.SelectedIndex = 0;
            airCfgCard.Controls.Add(cb);
            return cb;
        };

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
            lblAirResult.Text = "解码方式已保存，下次启动投屏生效";
            if (markChanged != null) markChanged();
        };

        var cbSync = airCfgCombo("延迟模式", new string[] { "低延迟流畅（推荐）", "音画同步（时间戳）" }, "airplay_sync", 342, 132);
        cbSync.SelectedIndex = AirPlayCfg("airplay_sync", "low") == "sync" ? 1 : 0;
        cbSync.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_sync", cbSync.SelectedIndex == 1 ? "sync" : "low");
            lblAirResult.Text = "延迟模式已保存，下次启动投屏生效";
            if (markChanged != null) markChanged();
        };

        var cbFps = airCfgCombo("帧率", new string[] { "5 fps（保时长）", "10 fps", "15 fps", "30 fps（流畅推荐）", "60 fps" }, "airplay_fps", 662, 132);
        string[] fpsKeys = new string[] { "5", "10", "15", "30", "60" };
        int fpsIdx = Array.IndexOf(fpsKeys, AirPlayCfg("airplay_fps", "30"));
        cbFps.SelectedIndex = fpsIdx < 0 ? 3 : fpsIdx;
        cbFps.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_fps", fpsKeys[cbFps.SelectedIndex]);
            lblAirResult.Text = "帧率已保存，下次启动投屏生效";
            if (markChanged != null) markChanged();
        };

        var cbSize = airCfgCombo("画面模式", new string[] { "竖屏流畅 720p（推荐）", "竖屏填满 1080p", "横屏 1080p" }, "airplay_size", 22, 184);
        string sizeCfg = AirPlayCfg("airplay_size", "portrait720");
        cbSize.SelectedIndex = sizeCfg == "landscape" ? 2 : (sizeCfg == "portrait" ? 1 : 0);
        cbSize.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_size", cbSize.SelectedIndex == 2 ? "landscape" : (cbSize.SelectedIndex == 1 ? "portrait" : "portrait720"));
            lblAirResult.Text = "画面模式已保存，下次启动投屏生效";
            if (markChanged != null) markChanged();
        };

        // 投屏音频：第二行，跟其它设置一样的下拉框。默认关（-as 0 只留视频流，也避免音画不同步）；想听声音再开。
        var cbAudio = airCfgCombo("投屏音频", new string[] { "关闭（推荐）", "开启" }, "airplay_audio", 342, 184);
        cbAudio.SelectedIndex = AirPlayCfg("airplay_audio", "off") == "on" ? 1 : 0;
        cbAudio.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_audio", cbAudio.SelectedIndex == 1 ? "on" : "off");
            lblAirResult.Text = "投屏音频已保存，下次启动投屏生效";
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
                ? (applied ? "投屏窗口已置顶" : "已开启窗口置顶，投屏窗口出现后生效")
                : (applied ? "投屏窗口已取消置顶" : "已关闭窗口置顶");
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
                lblAirResult.Text = "已开启自适应屏幕：窗口随画面方向切换";
            }
            else lblAirResult.Text = "已关闭自适应屏幕";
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
            lblAirResult.Text = "窗口尺寸已保存并立即生效：" + cbWinSize.SelectedItem.ToString();
            if (markChanged != null) markChanged();
        };

        // H.265 编码：第三行。UxPlay -h265（ScreenMultiCodec，HEVC 最高 4K）；改完下次启动投屏生效。
        var cbH265 = airCfgCombo("H.265 编码", new string[] { "关闭（H.264）", "开启（HEVC，默认）" }, "airplay_h265", 662, 184);
        cbH265.SelectedIndex = AirPlayCfg("airplay_h265", "on") == "on" ? 1 : 0;
        cbH265.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_h265", cbH265.SelectedIndex == 1 ? "on" : "off");
            lblAirResult.Text = "H.265 已保存，下次启动投屏生效";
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
                ? "已套用「最低」预设：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）"
                : (pi == 2
                    ? "已套用「拉满」预设：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）"
                    : "已套用「高质低负载」预设（1080p@5）：停止投屏 → 启动投屏 后生效（窗口尺寸立即生效）");
        };
        markChanged();   // 启动时按当前配置显示对应预设（最低 / 拉满 / 自定义）

        // 提示卡：浅色底 + 深色文字，比原来灰色小字醒目
        var guideCard = new Panel();
        guideCard.BackColor = UiTheme.AccentSoft;
        guideCard.Location = new Point(28, 528);
        guideCard.Size = new Size(innerW, 240);
        pageAirPlay.Controls.Add(guideCard);
        guideCard.Controls.Add(UiLabel("提示", UiTheme.SmallBold, UiTheme.AccentLo, 18, 12, true));
        var lblAirGuide = UiLabel(AirPlayGuideText(), UiTheme.Body, UiTheme.Text, 18, 38, false);
        lblAirGuide.Size = new Size(innerW - 36, 190);
        guideCard.Controls.Add(lblAirGuide);
        pageAirPlay.Controls.Add(UiLabel(
            "指令通道也能发：airplay start / stop / status，结果写 muse-helper-out.txt。",
            UiTheme.Small, UiTheme.Muted, 28, 776, true));

        // 当前双界面缩放倍率（applyLayout 更新）；刷新里重摆控件必须按
        // 缩放后坐标算，否则窗口恢复时先按缩放位置渲染、刷新又按设计
        // 坐标摆回去，开关/标签会跳一下。
        double layoutSx = 1.0, layoutSy = 1.0;
        string airLastState = "";

        // ================= 每秒刷新 =================
        refresh = delegate
        {
            esp32RefreshStatus();
            // 自动扫描：仅进页后 30 秒窗口内、未连接时；扫到/超时/已连接都停
            if (pageEsp32.Visible && esp32AutoScanActive)
            {
                if (Esp32IsConnected() || DateTime.Now >= esp32AutoScanDeadline)
                {
                    esp32AutoScanActive = false;
                    lblEsp32ListTitle.Text = Esp32IsConnected()
                        ? "已连接板子，不自动扫描；可点「扫描板子」手动扫描"
                        : "附近的板子（自动扫描已停止，可点「扫描板子」手动扫描），选中一块再操作";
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
            // 状态/操作随安装状态变：未安装 → 状态「未安装」+ 一键安装UxPlay；已安装 → 状态「未运行/运行中」+ 启动/重启、停止投屏、卸载投屏、打开目录、复位窗口
            bool uxInstalled = UxPlayInstalled();
            bool uxRunning = uxInstalled && AirPlayRunning();
            lblAirState.ForeColor = !uxInstalled ? UiTheme.Muted : (uxRunning ? UiTheme.Success : UiTheme.Danger);
            lblAirResult.ForeColor = lblAirResult.Text.StartsWith("失败") || lblAirResult.Text.StartsWith("卸载失败") ? UiTheme.Danger : UiTheme.AccentLo;
            airDlBtn.Visible = !uxInstalled;
            airStartBtn.Visible = uxInstalled;
            airStopBtn.Visible = uxInstalled;
            airUninstallBtn.Visible = uxInstalled;
            airFolderBtn.Visible = uxInstalled;
            airResetBtn.Visible = uxInstalled;
            int airBtnY = (int)Math.Round(56 * layoutSy);
            if (uxInstalled)
            {
                int[] airXs = { 22, 174, 306, 438, 560 };
                Control[] airBs = { airStartBtn, airStopBtn, airUninstallBtn, airFolderBtn, airResetBtn };
                for (int bi = 0; bi < airBs.Length; bi++)
                {
                    Point loc = new Point((int)Math.Round(airXs[bi] * layoutSx), airBtnY);
                    if (airBs[bi].Location != loc) airBs[bi].Location = loc;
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

            // 工作模式卡与指标卡随模式变
            bool mqttMode = WorkMode == "mqtt";
            mqttModeBtn.Kind = mqttMode ? ButtonKind.Primary : ButtonKind.Secondary;
            fileModeBtn.Kind = mqttMode ? ButtonKind.Secondary : ButtonKind.Primary;
            mqttModeBtn.Invalidate();
            fileModeBtn.Invalidate();
            lblModeDesc.Text = mqttMode
                ? (MqttManualOff
                    ? "当前：MQTT 模式 · MQTT 已手动断开，不会自动重连。在「MQTT 设置」页打开 MQTT 连接开关恢复。"
                    : "当前：MQTT 模式 · 指令与回执全走 MQTT，除日志外不写文件。文件通道已关闭。")
                : "当前：文件模式 · 按文件通道收指令（签名 cmd / 队列 / 回执文件）。MQTT 已断开。";
            // 开关与真实状态同步：手动断开=关；意外断线开关保持开、状态显示重连中。
            // Checked setter 不触发 CheckedChanged，同步不会反向误触发。
            mqttToggle.Checked = !MqttManualOff;
            metric1Title.Text = mqttMode ? "MQTT 通道" : "指令文件";
            metric2Title.Text = mqttMode ? "内存队列" : "队列文件";
            // 标题图标紧贴标题文字右侧：按缩放后的标题实际宽度定位，
            // 标题随模式变长短、窗口缩放时都跟随，不裁切不重叠。
            metric1Icon.Left = metric1Title.Left +
                TextRenderer.MeasureText(metric1Title.Text, metric1Title.Font).Width + 6;
            metric1Icon.Top = metric1Title.Top;
            metric2Icon.Left = metric2Title.Left +
                TextRenderer.MeasureText(metric2Title.Text, metric2Title.Font).Width + 6;
            metric2Icon.Top = metric2Title.Top;
            metric3Icon.Left = metric3Title.Left +
                TextRenderer.MeasureText(metric3Title.Text, metric3Title.Font).Width + 6;
            metric3Icon.Top = metric3Title.Top;
            metric2Sub.Text = mqttMode ? "等待执行的指令（内存）" : "等待执行的指令文件";
            mqttFileModeLabel.Visible = !mqttMode;
            channelCard.Enabled = mqttMode;
            publicPanel.Enabled = mqttMode;
            emqxPanel.Enabled = mqttMode;

            bool idle = CurrentState == "空闲";
            if (IsQueueStuck())
            {
                lblHeroTitle.Text = "队列堵住";
                lblHeroTitle.ForeColor = UiTheme.Danger;
                heroTag.Set("堵住 " + QueueWaitSec + "s", UiTheme.WarningSoft, UiTheme.Danger);
            }
            else if (Paused)
            {
                lblHeroTitle.Text = "已暂停";
                lblHeroTitle.ForeColor = UiTheme.Warning;
                heroTag.Set("已暂停", UiTheme.WarningSoft, UiTheme.Warning);
            }
            else if (idle)
            {
                lblHeroTitle.Text = "运行正常";
                lblHeroTitle.ForeColor = UiTheme.Text;
                heroTag.Set("运行中", UiTheme.SuccessSoft, Color.FromArgb(22, 130, 84));
            }
            else
            {
                lblHeroTitle.Text = CurrentState.StartsWith("执行中") ? "正在执行指令" : CurrentState;
                lblHeroTitle.ForeColor = UiTheme.Info;
                heroTag.Set("执行中", UiTheme.InfoSoft, UiTheme.Info);
            }
            heroTag.DotColor = Color.Empty;
            heroTag.Location = new Point(hero.Width - heroTag.Width - (int)Math.Round(20 * layoutSx),
                (int)Math.Round(18 * layoutSy));
            lblHeroSub.Text = WorkModeText() + (mqttMode
                ? " · MQTT " + UiMqttText(MqttState) + "  ·  内存队列 " + queue + " 条"
                : " · 队列文件 " + queue + " 条") +
                (QueueBlockedReason.Length > 0
                    ? " · 队头 " + QueueHead + " 已等 " + QueueWaitSec + "s" : "");
            lblLast.Text = "上次指令：" + (LastCommandDesc.Length > 0 ? LastCommandTime + "  " + LastCommandDesc : "暂无");

            pauseBtn.Text = Paused ? "恢复执行" : "暂停执行";
            pauseBtn.Glyph = Paused ? "\uE768" : "\uE769";
            pauseBtn.Invalidate();

            if (setAutostartToggle.Checked != AutostartCache) setAutostartToggle.Checked = AutostartCache;
            bool autoUpdateNow = AutoUpdateEnabled();
            if (setAutoUpdateToggle.Checked != autoUpdateNow) setAutoUpdateToggle.Checked = autoUpdateNow;
            lblUpdateState.Text = "当前版本 v" + Version + (LatestVersion != null ? " · 发现新版本 v" + LatestVersion : " · 已是最新");

            mqttSubLabel.Text = mqttMode
                ? UiMqttText(MqttState) + " · " + (cfg.Channel == "emqx" ? "EMQX Cloud" : "公共MQTT")
                    + " :" + cfg.Port + (cfg.Tls ? " · TLS" : "")
                : "muse-helper-cmd.txt / 队列目录";
            mqttSubLabel.ForeColor = mqttMode ? UiMqttColor(MqttState) : UiTheme.SubText;
            queueValueLabel.Text = queue + " 条";
            queueValueLabel.ForeColor = queue > 0 ? UiTheme.Info : UiTheme.Text;
            // 队列为 0 时清理按钮置灰禁用，有排队时可用
            if (clearQueueBtn.Enabled != (queue > 0))
            {
                clearQueueBtn.Enabled = queue > 0;
                clearQueueBtn.Invalidate();
            }
            lastTimeLabel.Text = LastCommandDesc.Length > 0 ? LastCommandTime : "—";
            lastDescLabel.Text = LastCommandDesc.Length > 0 ? LastCommandDesc : "还没有执行过指令";

            mqttStateTag.Set(UiMqttText(MqttState), UiMqttBack(MqttState), UiMqttColor(MqttState));
            // 顶部栏右侧组整体右对齐：连接状态 → 连接开关 → 复制链接 → 文件位置，
            // 按缩放后实际宽度从右往左摆，窗口缩小时不重叠不裁切、不跳。
            int barRight = channelCard.Width - (int)Math.Round(14 * layoutSx);
            int barGap = (int)Math.Round(14 * layoutSx);
            int barY = (int)Math.Round(20 * layoutSy);
            cfgPathBtn.Location = new Point(barRight - cfgPathBtn.Width, barY);
            copyConnBtn.Location = new Point(cfgPathBtn.Left - barGap - copyConnBtn.Width, barY);
            mqttToggle.Location = new Point(copyConnBtn.Left - barGap - mqttToggle.Width,
                (int)Math.Round(23 * layoutSy));
            mqttStateTag.Location = new Point(mqttToggle.Left - barGap - mqttStateTag.Width,
                (int)Math.Round(22 * layoutSy));

            // 用户主动操作后的连接结果：气泡提示一次（成功/失败），之后不再弹。
            if (pendingResult)
            {
                double waited = (DateTime.Now - pendingSince).TotalSeconds;
                if (MqttState == "connected" && waited > 1)
                {
                    pendingResult = false;
                    toast("Muse小助手", "MQTT 已连接（" + pendingChannelName + "）", ToolTipIcon.Info);
                }
                else if ((MqttState == "disconnected" || MqttState == "bad-key") && waited > 3)
                {
                    pendingResult = false;
                    string le = MqttState == "bad-key" ? "密钥格式无效，请重新生成" : (MqttLastError ?? "");
                    if (le.Length > 80) le = le.Substring(0, 80) + "…";
                    toast("Muse小助手", "MQTT 连接失败（" + pendingChannelName + "）" + (le.Length > 0 ? "：" + le : "") + "。检查 broker 配置，或在运行状态页切文件模式。", ToolTipIcon.Error);
                }
                else if (waited > 30)
                {
                    pendingResult = false;
                    toast("Muse小助手", "MQTT 仍在尝试连接（" + pendingChannelName + "），状态看页面右上角。", ToolTipIcon.Warning);
                }
            }

            try
            {
                if (File.Exists(LogFile))
                {
                    var fi = new FileInfo(LogFile);
                    if (!logKnown || fi.Length != logLength || fi.LastWriteTimeUtc != logStamp)
                    {
                        string all;
                        if (TryReadStableText(LogFile, out all))
                        {
                            string tail = all.Length > 6000 ? all.Substring(all.Length - 6000) : all;
                            logConsole.SetLog(tail);
                            logLength = fi.Length;
                            logStamp = fi.LastWriteTimeUtc;
                            logKnown = true;
                        }
                    }
                }
                else if (logKnown)
                {
                    logConsole.SetLog("");
                    logLength = -1;
                    logStamp = DateTime.MinValue;
                    logKnown = false;
                }
            }
            catch { }
        };

        // ---------- 固定窗口布局：按 1280x896 一次排好，不随窗口缩放 ----------
        // 不用锚定：构造时父容器宽度未定，锚定距离算错会把卡片拉贴右边缘。
        // 两列字段与指标卡按固定宽度显式排布。
        // 按固定卡片宽度显式排两列。
        Func<Control, string, Control> findLabel = delegate(Control parent, string text)
        {
            foreach (Control c in parent.Controls)
                if (c is Label && c.Text == text) return c;
            return null;
        };
        Action layoutMqtt = delegate
        {
            int cardW = innerW; // 固定窗口：按设计宽度排，不读未完成布局的页面实际宽度
            int colW = (cardW - 22 - 20 - 22) / 2;
            int col2X = 22 + colW + 20;
            // 公共页：Broker 框在原宽度（720）基础上缩短 30% 到 504，
            // 端口/TLS 左移跟上，间距拉到 72 舒展排布，右边不留大片空也不溢出
            int brokerW = 720 * 70 / 100;
            int portX = 22 + brokerW + 72;
            int tlsX = portX + 130 + 72;
            pubBrokerBox.Width = brokerW;
            pubPortBox.Left = portX; pubPortBox.Width = 130; pubTlsToggle.Left = tlsX;
            Control l;
            l = findLabel(cardConn, "端口"); if (l != null) l.Left = portX;
            l = findLabel(cardConn, "TLS 加密"); if (l != null) l.Left = tlsX;
            pubUserBox.Width = colW; pubTopicBox.Width = colW;
            pubPassBox.Left = col2X; pubPassBox.Width = colW;
            pubKeyBox.Left = col2X; pubKeyBox.Width = colW;
            l = findLabel(cardConn, "密码"); if (l != null) l.Left = col2X;
            l = findLabel(cardConn, "密钥"); if (l != null) l.Left = col2X;
            // EMQX 页
            apiBaseBox.Width = cardW - 44;
            apiKeyBox.Width = colW; platformBox.Width = colW;
            apiSecretBox.Left = col2X; apiSecretBox.Width = colW;
            regionBox.Left = col2X; regionBox.Width = colW;
            l = findLabel(emqxCard, "API Secret"); if (l != null) l.Left = col2X;
            foreach (Control c in emqxCard.Controls)
                if (c is Label && c.Text.StartsWith("区域")) c.Left = col2X;
            emqxBrokerBox.Width = brokerW;
            emqxPortBox.Left = portX; emqxPortBox.Width = 130; emqxTlsToggle.Left = tlsX;
            l = findLabel(emqxConnCard, "端口"); if (l != null) l.Left = portX;
            l = findLabel(emqxConnCard, "TLS 加密"); if (l != null) l.Left = tlsX;
            emqxUserBox.Width = colW; emqxTopicBox.Width = colW;
            emqxPassBox.Left = col2X; emqxPassBox.Width = colW;
            emqxKeyBox.Left = col2X; emqxKeyBox.Width = colW;
            l = findLabel(emqxConnCard, "密码"); if (l != null) l.Left = col2X;
            l = findLabel(emqxConnCard, "密钥"); if (l != null) l.Left = col2X;
        };

        Action layoutMetrics = delegate
        {
            int avail = innerW; // 固定窗口同上
            if (avail < 300) return;
            int w = (avail - 24) / 3;
            metric1.Width = w;
            metric2.Left = 28 + w + 12; metric2.Width = w;
            metric3.Left = 28 + (w + 12) * 2; metric3.Width = avail - (w + 12) * 2;
            mqttSubLabel.Width = Math.Max(60, w - 36);
            lastDescLabel.Width = Math.Max(60, metric3.Width - 36);
            // 清理按钮贴内存队列卡右上角，不挤压标题/数值文字
            clearQueueBtn.Left = Math.Max(120, w - clearQueueBtn.Width - 12);
        };
        layoutMetrics();
        layoutMqtt();

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += delegate { if (form.Visible) refresh(); };
        timer.Start();
        showPage(0);
        refresh();
        // ---------- 双界面布局：小窗口固定 / 最大化全屏 ----------
        // 控件按设计坐标（1280x896）排好后快照原始位置/尺寸/字号；
        // 两态切换时按目标尺寸从原始值重算，不累积缩放误差。
        // 每页内容在设计高度内一屏装下，两态都无滚动条、无裁切。
        var origBounds = new Dictionary<Control, float[]>();
        var inSidebar = new HashSet<Control>();
        var pageChildren = new HashSet<Control>();
        Action<Control, bool> snapLayout = null;
        snapLayout = delegate(Control parent, bool sidebar)
        {
            foreach (Control c in parent.Controls)
            {
                if (c == toastBanner || c == confirmOverlay) continue;
                bool sb = sidebar || c == side;
                if (sb) inSidebar.Add(c);
                if (parent == pageStatus || parent == pageMqtt || parent == pageEsp32 ||
                    parent == pageAirPlay || parent == pageSettings || parent == pageAbout)
                    pageChildren.Add(c);
                origBounds[c] = new float[] { c.Left, c.Top, c.Width, c.Height,
                    c.Font != null ? c.Font.Size : UiTheme.Body.Size };
                snapLayout(c, sb);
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
                int sidebarW = clientW >= 1500 ? 256 : 200;
                side.Width = sidebarW;
                double sideScale = sidebarW / 248.0;
                double avail = clientW - sidebarW;
                double sx = avail / 1032.0;
                double sy = clientH / 896.0;
                double s = Math.Min(sx, sy);             // 等比缩放，横纵不变形
                if (s > 1.30) s = 1.30;                 // 内容限宽居中，不无限拉宽
                double offsetX = (avail - 1032.0 * s) / 2.0;
                double offsetY = (clientH - 896.0 * s) / 2.0;
                layoutSx = s; layoutSy = s;
                form.SuspendLayout();
                foreach (var kv in origBounds)
                {
                    Control c = kv.Key;
                    float[] o = kv.Value;
                    if (c.Dock != DockStyle.None) continue;  // content/页面/log 内框靠 Dock
                    bool sb = inSidebar.Contains(c);
                    double cx = sb ? sideScale : s;
                    if (c is TagLabel) ((TagLabel)c).LayoutScale = cx;
                    if (c is ModernButton) ((ModernButton)c).LayoutScale = cx;
                    double x = o[0] * cx + (!sb && pageChildren.Contains(c) ? offsetX : 0);
                    double y = o[1] * s + (!sb && pageChildren.Contains(c) ? offsetY : 0);
                    c.Location = new Point((int)Math.Round(x), (int)Math.Round(y));
                    bool autoSize = (c is Label) && ((Label)c).AutoSize;
                    if (!autoSize)
                        c.Size = new Size(Math.Max(1, (int)Math.Round(o[2] * cx)),
                                          Math.Max(1, (int)Math.Round(o[3] * s)));
                    // 字号跟着布局等比缩放，但四舍五入到整数 pt（避免 12.8pt 这种发虚字号）
                    try
                    {
                        if (c.Font != null)
                        {
                            double fs = sb ? Math.Min(sideScale, s) : s;
                            float newSize = (float)Math.Max(7.0, Math.Round(o[4] * fs));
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
                form.ResumeLayout(true);
                // 日志字号两档：小窗口大字、大窗口小字多行
                logConsole.SetFontSize(s >= 1.0 ? 10f : 12f);
            }
            finally { applyingLayout = false; }
        };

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
            showToast("Muse小助手", startupToast, ToastKind.Success);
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
            box.AppendText("（该版本没有填写更新说明）");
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
            form.Text = "检查更新";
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
            var lblTitle = UiLabel("正在检查更新…", UiTheme.H3, UiTheme.Text, 22, 18, true);
            card.Controls.Add(lblTitle);
            card.Controls.Add(UiLabel("当前版本：v" + Version, UiTheme.Body, UiTheme.SubText, 22, 52, true));
            var lblLatest = UiLabel("最新版本：查询中…", UiTheme.Body, UiTheme.Text, 22, 78, true);
            card.Controls.Add(lblLatest);
            card.Controls.Add(UiLabel("最新版本更新内容", UiTheme.SmallBold, UiTheme.Text, 22, 112, true));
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
            box.Text = "正在连接 GitHub 查询最新版本…";
            card.Controls.Add(box);
            AttachThinScrollbar(box, card);
            string detailUrl = null;
            var detail = new ModernButton();
            detail.Kind = ButtonKind.Secondary;
            detail.Text = "查看详情";
            detail.Location = new Point(22, 468);
            detail.Size = new Size(120, 38);
            detail.Enabled = false;
            detail.Click += delegate { if (detailUrl != null) try { Process.Start(detailUrl); } catch { } };
            card.Controls.Add(detail);
            var ok = new ModernButton();
            ok.Kind = ButtonKind.Primary;
            ok.Text = "立即更新";
            ok.Location = new Point(270, 468);
            ok.Size = new Size(100, 38);
            ok.Visible = false;
            ok.Click += delegate { UpdateDlgChoice = true; form.Close(); };
            card.Controls.Add(ok);
            var close = new ModernButton();
            close.Kind = ButtonKind.Secondary;
            close.Text = "关闭";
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
                            lblTitle.Text = "检查更新失败";
                            lblLatest.Text = "最新版本：未知";
                            box.ForeColor = UiTheme.Text;
                            box.Text = error;
                            return;
                        }
                        lblTitle.Text = hasNew ? "发现新版本" : "已是最新版本";
                        lblLatest.Text = "最新版本：v" + latest;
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
