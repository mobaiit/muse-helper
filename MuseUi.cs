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
        // GDI TextRenderer 绘制时首字左轴承会落在标签边界外被裁
        // （副标题「配」、状态「已」左端被切）；全标签改 GDI+ 兼容绘制根治。
        l.UseCompatibleTextRendering = true;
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
        // 固定窗口尺寸：1280x896 宽敞装下 MQTT 页（EMQX 面板底部 880 + 边距），不缩放、不滚动、不挤压。
        form.ClientSize = new Size(1280, 896);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.FixedSingle;
        form.MaximizeBox = false;
        form.BackColor = UiTheme.Bg;
        form.Font = UiTheme.Body;
        try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        form.FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            form.Hide();
        };

        Bitmap appBmp = null;
        try
        {
            using (Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                if (ic != null) appBmp = ic.ToBitmap();
        }
        catch { }

        int cw = form.ClientSize.Width;   // 1280
        int ch = form.ClientSize.Height;  // 896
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
        side.Controls.Add(UiLabel("Windows 常驻助手", UiTheme.BrandSub, UiTheme.SidebarMuted, 77, 54, true));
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
        navAirPlay.Caption = "投屏";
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

        var sideVersionLabel = UiLabel("Muse小助手 v" + Version, UiTheme.SmallBold, Color.FromArgb(166, 176, 196), 24, ch - 62, true);
        side.Controls.Add(sideVersionLabel);
        var sideHintLabel = UiLabel("关闭窗口后继续在托盘运行", UiTheme.Small, UiTheme.SidebarMuted, 24, ch - 38, true);
        side.Controls.Add(sideHintLabel);

        // ---------------- 页面容器 ----------------
        var pageStatus = new Panel();
        pageStatus.Dock = DockStyle.Fill;
        pageStatus.AutoScroll = true;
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
        pageSettings.AutoScroll = true;
        pageSettings.BackColor = UiTheme.Bg;
        pageSettings.Visible = false;
        content.Controls.Add(pageSettings);
        var pageAbout = new Panel();
        pageAbout.Dock = DockStyle.Fill;
        pageAbout.AutoScroll = true;
        pageAbout.BackColor = UiTheme.Bg;
        pageAbout.Visible = false;
        content.Controls.Add(pageAbout);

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
            var subLabel = new UiTextLabel();
            subLabel.Text = subtitle;
            subLabel.Font = new Font("Microsoft YaHei UI", 10.25f);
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

        var hero = new CardPanel();
        hero.Location = new Point(28, 68);
        hero.Size = new Size(innerW, 108);
        pageStatus.Controls.Add(hero);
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
        heroTag.Location = new Point(hero.Width - heroTag.Width - 20, 22);
        hero.Controls.Add(heroTag);
        var lblHeroSub = UiLabel("", UiTheme.Body, UiTheme.SubText, 84, 52, true);
        hero.Controls.Add(lblHeroSub);
        var lblLast = UiEllipsisLabel("", UiTheme.Small, UiTheme.Muted, 84, 78, hero.Width - 84 - 24);
        hero.Controls.Add(lblLast);

        var pauseBtn = new ModernButton();
        pauseBtn.Kind = ButtonKind.Primary;
        pauseBtn.Text = "暂停执行";
        pauseBtn.Glyph = "\uE769";
        pauseBtn.Location = new Point(28, 192);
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
        dirBtn.Location = new Point(178, 192);
        dirBtn.Size = new Size(126, 42);
        dirBtn.Click += delegate { openFolder(AppDir); };
        pageStatus.Controls.Add(dirBtn);

        pageStatus.Controls.Add(UiLabel("暂停后指令会排队等待，不会丢失。", UiTheme.Small, UiTheme.Muted, 320, 205, true));
        // 三张指标卡
        var metric1 = new CardPanel();
        metric1.Location = new Point(28, 250);
        metric1.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric1);
        metric1.Controls.Add(UiLabel("MQTT 通道", UiTheme.Small, UiTheme.Muted, 18, 12, true));
        // 只显示一行：状态 + 连接信息，不上下两行重复状态
        var mqttSubLabel = UiEllipsisLabel("", UiTheme.BodyBold, UiTheme.SubText, 16, 42, 185);
        metric1.Controls.Add(mqttSubLabel);

        var metric2 = new CardPanel();
        metric2.Location = new Point(261, 250);
        metric2.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric2);
        metric2.Controls.Add(UiLabel("指令队列", UiTheme.Small, UiTheme.Muted, 18, 12, true));
        var queueValueLabel = UiLabel("0 条", UiTheme.H3, UiTheme.Text, 18, 34, true);
        metric2.Controls.Add(queueValueLabel);
        metric2.Controls.Add(UiLabel("等待执行的指令", UiTheme.Small, UiTheme.SubText, 18, 58, true));

        var metric3 = new CardPanel();
        metric3.Location = new Point(494, 250);
        metric3.Size = new Size(221, 86);
        pageStatus.Controls.Add(metric3);
        metric3.Controls.Add(UiLabel("上次指令", UiTheme.Small, UiTheme.Muted, 18, 12, true));
        var lastTimeLabel = UiLabel("—", UiTheme.H3, UiTheme.Text, 18, 34, true);
        metric3.Controls.Add(lastTimeLabel);
        var lastDescLabel = UiEllipsisLabel("还没有执行过指令", UiTheme.Small, UiTheme.SubText, 18, 58, 185);
        metric3.Controls.Add(lastDescLabel);

        // 日志区
        pageStatus.Controls.Add(UiLabel("活动日志", UiTheme.H3, UiTheme.Text, 28, 358, true));
        var liveTag = new TagLabel();
        liveTag.ShowDot = true;
        liveTag.Set("实时刷新", UiTheme.SuccessSoft, Color.FromArgb(22, 130, 84));
        liveTag.Location = new Point(28 + innerW - liveTag.Width, 354);
        pageStatus.Controls.Add(liveTag);
        var logConsole = new LogConsole();
        logConsole.Location = new Point(28, 384);
        logConsole.Size = new Size(innerW, ch - 24 - 384);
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
        dataCard.Controls.Add(UiLabel("安装目录", UiTheme.Small, UiTheme.Muted, 22, 54, true));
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
        addHeader(pageMqtt, "MQTT 设置", "配置快通道连接；文件通道始终保留作为兜底。");
        MqttConfig cfg = LoadOrCreateMqttConfig();

        // 通道选择
        var channelCard = new CardPanel();
        channelCard.Location = new Point(28, 64);
        channelCard.Size = new Size(innerW, 78);
        pageMqtt.Controls.Add(channelCard);
        var channelTitle = UiLabel("MQTT 通道", UiTheme.H3, UiTheme.Text, 20, 12, true);
        channelCard.Controls.Add(channelTitle);
        addTipAfter(channelCard, "公共 broker：无需注册，默认连接 broker.emqx.io:1883，主题与 AES 密钥自动随机生成，两个通道共用，指令和回执均加密签名。\r\nEMQX Cloud：填 Platform API Key/Secret 可一键复用或创建 Serverless 部署；Serverless 长期无连接可能被暂停。", channelTitle);
        var publicBtn = new ModernButton();
        publicBtn.Text = "公共 broker";
        publicBtn.Glyph = "\uE774";
        publicBtn.Location = new Point(20, 40);
        publicBtn.Size = new Size(160, 32);
        channelCard.Controls.Add(publicBtn);
        var emqxBtn = new ModernButton();
        emqxBtn.Text = "EMQX Cloud";
        emqxBtn.Glyph = "\uE753";
        emqxBtn.Location = new Point(190, 40);
        emqxBtn.Size = new Size(160, 32);
        channelCard.Controls.Add(emqxBtn);
        // 文字按实际宽度右对齐到开关左侧，留 16px 明确空隙，不贴开关
        var enabledLabel = UiLabel("启用 MQTT", UiTheme.Small, UiTheme.SubText, 0, 46, true);
        enabledLabel.Location = new Point(innerW - 20 - 46 - 16 - enabledLabel.PreferredWidth, 46);
        channelCard.Controls.Add(enabledLabel);
        var enabledToggle = new ToggleSwitch();
        enabledToggle.Location = new Point(innerW - 20 - 46, 42);
        enabledToggle.Checked = cfg.Enabled;
        channelCard.Controls.Add(enabledToggle);
        var mqttStateTag = new TagLabel();
        mqttStateTag.ShowDot = true;
        mqttStateTag.Set(UiMqttText(MqttState), UiMqttBack(MqttState), UiMqttColor(MqttState));
        mqttStateTag.Location = new Point(innerW - 20 - mqttStateTag.Width, 12);
        channelCard.Controls.Add(mqttStateTag);

        // ---------- 公共 broker 面板 ----------
        var publicPanel = new Panel();
        publicPanel.Location = new Point(0, 154);
        publicPanel.Size = new Size(contentW, 360);
        publicPanel.BackColor = UiTheme.Bg;
        pageMqtt.Controls.Add(publicPanel);

        var cardConn = new CardPanel();
        cardConn.Location = new Point(28, 0);
        cardConn.Size = new Size(innerW, 292);
        publicPanel.Controls.Add(cardConn);
        var connTitle = UiLabel("Broker 连接", UiTheme.H3, UiTheme.Text, 22, 16, true);
        cardConn.Controls.Add(connTitle);
        var cfgPathLabel = UiLabel("配置文件位置", UiTheme.Small, UiTheme.Text, 150, 19, true);
        makeLink(cfgPathLabel, "点击打开配置文件所在文件夹", delegate
        {
            try { Process.Start("explorer.exe", "/select,\"" + MqttConfigFile + "\""); }
            catch (Exception ex) { showToast("打开失败", "无法打开配置文件位置：" + ex.Message, ToastKind.Error); }
        });
        cardConn.Controls.Add(cfgPathLabel);
        addTipAfter(cardConn, "配置文件：%LOCALAPPDATA%\\MuseHelper\\muse-helper-mqtt.json。\r\n更换主题或密钥后旧配置立即失效，智能体需重新读取配置；主题与密钥两个通道共用。", connTitle);
        Action<string, int, int> fieldLabel = delegate(string text, int x, int y)
        {
            cardConn.Controls.Add(UiLabel(text, UiTheme.Small, UiTheme.SubText, x, y, true));
        };

        fieldLabel("Broker 地址", 22, 50);
        var pubBrokerBox = new InputBox();
        pubBrokerBox.Location = new Point(22, 76);
        pubBrokerBox.Size = new Size(430, 40);
        pubBrokerBox.Text = cfg.PublicBroker;
        cardConn.Controls.Add(pubBrokerBox);

        fieldLabel("端口", 472, 50);
        var pubPortBox = new InputBox();
        pubPortBox.Location = new Point(472, 76);
        pubPortBox.Size = new Size(100, 40);
        pubPortBox.Text = cfg.PublicPort.ToString();
        cardConn.Controls.Add(pubPortBox);

        fieldLabel("TLS 加密", 590, 50);
        var pubTlsToggle = new ToggleSwitch();
        pubTlsToggle.Location = new Point(590, 83);
        pubTlsToggle.Checked = cfg.PublicTls;
        cardConn.Controls.Add(pubTlsToggle);

        fieldLabel("用户名", 22, 130);
        var pubUserBox = new InputBox();
        pubUserBox.Location = new Point(22, 156);
        pubUserBox.Size = new Size(310, 40);
        pubUserBox.Text = cfg.PublicUsername;
        cardConn.Controls.Add(pubUserBox);

        fieldLabel("密码", 352, 130);
        var pubPassBox = new InputBox();
        pubPassBox.Location = new Point(352, 156);
        pubPassBox.Size = new Size(310, 40);
        pubPassBox.Text = cfg.PublicPassword;
        pubPassBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubPassBox);

        fieldLabel("主题前缀", 22, 210);
        var pubTopicBox = new InputBox();
        pubTopicBox.Location = new Point(22, 236);
        pubTopicBox.Size = new Size(310, 40);
        pubTopicBox.Text = cfg.Topic;
        cardConn.Controls.Add(pubTopicBox);

        fieldLabel("密钥", 352, 210);
        var pubKeyBox = new InputBox();
        pubKeyBox.Location = new Point(352, 236);
        pubKeyBox.Size = new Size(310, 40);
        pubKeyBox.Text = cfg.Key;
        pubKeyBox.UseSystemPasswordChar = true;
        cardConn.Controls.Add(pubKeyBox);

        var pubSaveBtn = new ModernButton();
        pubSaveBtn.Kind = ButtonKind.Primary;
        pubSaveBtn.Glyph = "\uE74E";
        pubSaveBtn.Text = "保存并重连";
        pubSaveBtn.Location = new Point(28, 306);
        pubSaveBtn.Size = new Size(148, 42);
        publicPanel.Controls.Add(pubSaveBtn);

        var pubRegenBtn = new ModernButton();
        pubRegenBtn.Kind = ButtonKind.Secondary;
        pubRegenBtn.Glyph = "\uE72C";
        pubRegenBtn.Text = "随机生成主题和密钥";
        pubRegenBtn.Location = new Point(188, 306);
        pubRegenBtn.Size = new Size(224, 42);
        publicPanel.Controls.Add(pubRegenBtn);

        // ---------- EMQX Cloud 面板 ----------
        var emqxPanel = new Panel();
        emqxPanel.Location = new Point(0, 154);
        emqxPanel.Size = new Size(contentW, 668);
        emqxPanel.BackColor = UiTheme.Bg;
        emqxPanel.Visible = false;
        pageMqtt.Controls.Add(emqxPanel);

        var emqxCard = new CardPanel();
        emqxCard.Location = new Point(28, 0);
        emqxCard.Size = new Size(innerW, 310);
        emqxPanel.Controls.Add(emqxCard);
        var emqxTitle = UiLabel("EMQX Cloud Platform API", UiTheme.H3, UiTheme.Text, 22, 12, true);
        emqxCard.Controls.Add(emqxTitle);
        addTipAfter(emqxCard, "在 EMQX Cloud 控制台 → Settings → Platform API Key 创建（需 Deployment 管理权限）。\r\n国际站与国内站域名不同，填错区域 Key 会验证失败；Key/Secret 只存本机配置，不写日志。\r\n点击「一键创建并启用」会自动复用已有 Serverless 部署，没有则新建（新建前会弹确认；建议先在控制台把消费限额设为 0）。", emqxTitle);

        emqxCard.Controls.Add(UiLabel("API 基础地址", UiTheme.Small, UiTheme.SubText, 22, 42, true));
        var apiBaseBox = new InputBox();
        apiBaseBox.Location = new Point(22, 70);
        apiBaseBox.Size = new Size(innerW - 44, 36);
        apiBaseBox.Text = EmqxNormalizeBase(cfg.EmqxApiBase);
        emqxCard.Controls.Add(apiBaseBox);

        emqxCard.Controls.Add(UiLabel("Platform API Key", UiTheme.Small, UiTheme.SubText, 22, 110, true));
        var apiKeyBox = new InputBox();
        apiKeyBox.Location = new Point(22, 138);
        apiKeyBox.Size = new Size(310, 38);
        apiKeyBox.Text = cfg.EmqxApiKey;
        apiKeyBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiKeyBox);

        emqxCard.Controls.Add(UiLabel("API Secret", UiTheme.Small, UiTheme.SubText, 352, 110, true));
        var apiSecretBox = new InputBox();
        apiSecretBox.Location = new Point(352, 138);
        apiSecretBox.Size = new Size(310, 38);
        apiSecretBox.Text = cfg.EmqxApiSecret;
        apiSecretBox.UseSystemPasswordChar = true;
        emqxCard.Controls.Add(apiSecretBox);

        var platformLabel = UiLabel("云平台（新建部署时用）", UiTheme.Small, UiTheme.SubText, 22, 178, true);
        emqxCard.Controls.Add(platformLabel);
        var platformBox = new InputBox();
        platformBox.Location = new Point(22, 206);
        platformBox.Size = new Size(310, 38);
        platformBox.Text = cfg.EmqxPlatform;
        emqxCard.Controls.Add(platformBox);
        emqxCard.Controls.Add(UiLabel("区域（新建部署时用）", UiTheme.Small, UiTheme.SubText, 352, 178, true));
        var regionBox = new InputBox();
        regionBox.Location = new Point(352, 206);
        regionBox.Size = new Size(310, 38);
        regionBox.Text = cfg.EmqxRegion;
        emqxCard.Controls.Add(regionBox);
        addTipAfter(emqxCard, "国际站默认 aws / us-east-1。国内站（cloud.emqx.com）的平台与区域取值请照控制台已有部署的 platform / region 填写，填错创建会报错；已有部署时这两个值不参与连接。", platformLabel);

        var createBtn = new ModernButton();
        createBtn.Kind = ButtonKind.Primary;
        createBtn.Glyph = "\uE753";
        createBtn.Text = "一键创建并启用";
        createBtn.Location = new Point(22, 254);
        createBtn.Size = new Size(190, 38);
        emqxCard.Controls.Add(createBtn);
        // 状态文字放按钮右边同一行、垂直居中；宽度留足，长提示自动换行不被裁
        var emqxStatusLabel = UiLabel("尚未执行", UiTheme.Small, UiTheme.SubText, 228, 254, false);
        emqxStatusLabel.Size = new Size(innerW - 228 - 22, 38);
        emqxStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
        emqxCard.Controls.Add(emqxStatusLabel);

        var emqxConnCard = new CardPanel();
        emqxConnCard.Location = new Point(28, 322);
        emqxConnCard.Size = new Size(innerW, 260);
        emqxPanel.Controls.Add(emqxConnCard);
        var emqxConnTitle = UiLabel("部署连接信息", UiTheme.H3, UiTheme.Text, 22, 12, true);
        emqxConnCard.Controls.Add(emqxConnTitle);
        addTipAfter(emqxConnCard, "EMQX Serverless 不支持通过 Platform API 创建 MQTT 账号：请到控制台 → 访问控制 → 认证，添加该部署的 MQTT 用户名/密码后填到上面，再点「保存并重连」。\r\nBroker 地址请填域名不要填 IP：TLS 证书按域名校验（SNI），填 IP 会握手失败。status 回执里 mqtt=connected 即成功；长期无连接部署可能被系统暂停，连接失败时可在页面右上角看到状态，也可一键切回公共 broker。", emqxConnTitle);
        Action<string, int, int> emqxFieldLabel = delegate(string text, int x, int y)
        {
            emqxConnCard.Controls.Add(UiLabel(text, UiTheme.Small, UiTheme.SubText, x, y, true));
        };

        emqxFieldLabel("Broker 地址", 22, 42);
        var emqxBrokerBox = new InputBox();
        emqxBrokerBox.Location = new Point(22, 70);
        emqxBrokerBox.Size = new Size(430, 38);
        emqxBrokerBox.Text = cfg.EmqxBroker;
        emqxConnCard.Controls.Add(emqxBrokerBox);

        emqxFieldLabel("端口", 472, 42);
        var emqxPortBox = new InputBox();
        emqxPortBox.Location = new Point(472, 70);
        emqxPortBox.Size = new Size(100, 38);
        emqxPortBox.Text = cfg.EmqxPort.ToString();
        emqxConnCard.Controls.Add(emqxPortBox);

        emqxFieldLabel("TLS 加密", 590, 42);
        var emqxTlsToggle = new ToggleSwitch();
        emqxTlsToggle.Location = new Point(590, 76);
        emqxTlsToggle.Checked = cfg.EmqxTls;
        emqxConnCard.Controls.Add(emqxTlsToggle);

        emqxFieldLabel("用户名", 22, 112);
        var emqxUserBox = new InputBox();
        emqxUserBox.Location = new Point(22, 140);
        emqxUserBox.Size = new Size(310, 38);
        emqxUserBox.Text = cfg.EmqxUsername;
        emqxConnCard.Controls.Add(emqxUserBox);

        emqxFieldLabel("密码", 352, 112);
        var emqxPassBox = new InputBox();
        emqxPassBox.Location = new Point(352, 140);
        emqxPassBox.Size = new Size(310, 38);
        emqxPassBox.Text = cfg.EmqxPassword;
        emqxPassBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxPassBox);

        emqxFieldLabel("主题前缀", 22, 182);
        var emqxTopicBox = new InputBox();
        emqxTopicBox.Location = new Point(22, 210);
        emqxTopicBox.Size = new Size(310, 38);
        emqxTopicBox.Text = cfg.Topic;
        emqxConnCard.Controls.Add(emqxTopicBox);

        emqxFieldLabel("密钥", 352, 182);
        var emqxKeyBox = new InputBox();
        emqxKeyBox.Location = new Point(352, 210);
        emqxKeyBox.Size = new Size(310, 38);
        emqxKeyBox.Text = cfg.Key;
        emqxKeyBox.UseSystemPasswordChar = true;
        emqxConnCard.Controls.Add(emqxKeyBox);

        var emqxSaveBtn = new ModernButton();
        emqxSaveBtn.Kind = ButtonKind.Primary;
        emqxSaveBtn.Glyph = "\uE74E";
        emqxSaveBtn.Text = "保存并重连";
        emqxSaveBtn.Location = new Point(28, 594);
        emqxSaveBtn.Size = new Size(148, 42);
        emqxPanel.Controls.Add(emqxSaveBtn);

        var emqxRegenBtn = new ModernButton();
        emqxRegenBtn.Kind = ButtonKind.Secondary;
        emqxRegenBtn.Glyph = "\uE72C";
        emqxRegenBtn.Text = "随机生成主题和密钥";
        emqxRegenBtn.Location = new Point(188, 594);
        emqxRegenBtn.Size = new Size(224, 42);
        emqxPanel.Controls.Add(emqxRegenBtn);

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
            pageMqtt.AutoScrollMinSize = new Size(0, 182 + (selectedChannel == "emqx" ? 668 : 360) + 16);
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
            next.Enabled = enabledToggle.Checked;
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
            string notice = "已保存，正在重连…";
            Color noticeColor = UiTheme.Info;
            if (!next.Enabled)
            {
                notice = "已保存；MQTT 已关闭，文件通道继续工作。";
                noticeColor = UiTheme.SubText;
            }
            else if (next.Channel == "public" && next.Broker.Length == 0)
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
            try { File.WriteAllText(MqttConfigFile, MqttConfigToJson(next)); } catch { }
            cfg = next;
            RequestMqttRestart();
            toast("Muse小助手", notice,
                noticeColor == UiTheme.Danger ? ToolTipIcon.Error :
                noticeColor == UiTheme.Warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
            // 配置本身没问题时，等真实连接结果再提示一次成功/失败
            pendingResult = next.Enabled && noticeColor == UiTheme.Info;
            pendingSince = DateTime.Now;
            pendingChannelName = next.Channel == "public" ? "公共 broker" : "EMQX Cloud";
            if (refresh != null) refresh();
        };
        pubSaveBtn.Click += delegate { saveConfig(); };
        emqxSaveBtn.Click += delegate { saveConfig(); };

        // 「启用 MQTT」开关拨动立即生效：只改现有配置的 enabled 字段，
        // 其他配置值原样保留（从配置文件重读，避免把未保存的界面编辑写进去），
        // 立刻触发 MQTT 重连/断开。Checked 的程序赋值不触发 CheckedChanged
        // （只有点击/空格拨动才触发），初始化和一键创建时赋值不会误触发。
        enabledToggle.CheckedChanged += delegate
        {
            bool on = enabledToggle.Checked;
            try
            {
                MqttConfig cur = LoadOrCreateMqttConfig();
                cur.Enabled = on;
                File.WriteAllText(MqttConfigFile, MqttConfigToJson(cur));
            }
            catch { }
            cfg.Enabled = on;
            RequestMqttRestart();
            if (on)
            {
                toast("Muse小助手", "MQTT 已启用，正在重连…", ToolTipIcon.Info);
                pendingResult = true;
                pendingSince = DateTime.Now;
                pendingChannelName = cfg.Channel == "public" ? "公共 broker" : "EMQX Cloud";
            }
            else
            {
                pendingResult = false;
                toast("Muse小助手", "MQTT 已关闭，文件通道继续工作。", ToolTipIcon.Info);
            }
            if (refresh != null) refresh();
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
                            enabledToggle.Checked = true;
                            platformBox.Text = result.EmqxPlatform;
                            regionBox.Text = result.EmqxRegion;
                            try { File.WriteAllText(MqttConfigFile, MqttConfigToJson(result)); } catch { }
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
        heroAbout.Controls.Add(UiLabel("Muse 小助手", new Font("Microsoft YaHei UI", 17f, FontStyle.Bold), UiTheme.Text, 100, 24, true));
        var verTag = new TagLabel();
        verTag.ShowDot = false;
        verTag.Set("v" + Version, UiTheme.AccentSoft, Color.FromArgb(18, 118, 138));
        verTag.Location = new Point(100, 64);
        heroAbout.Controls.Add(verTag);
        heroAbout.Controls.Add(UiLabel("Windows 常驻助手", UiTheme.Small, UiTheme.Muted, 100 + verTag.Width + 10, 68, true));
        var descLabel = UiLabel("帮 Muse 操作这台电脑的管理员常驻小助手：点击、打字、截图、执行命令。\r\n指令经 MQTT（加密签名）或文件通道到达，文件通道作兜底。", UiTheme.Body, UiTheme.SubText, 100, 102, false);
        descLabel.Size = new Size(innerW - 124, 46);
        heroAbout.Controls.Add(descLabel);
        string[] chips = new string[] { "模拟点击", "键盘输入", "屏幕截图", "PowerShell 命令" };
        int chipX = 100;
        for (int i = 0; i < chips.Length; i++)
        {
            var chip = new TagLabel();
            chip.ShowDot = false;
            chip.Set(chips[i], Color.FromArgb(241, 244, 249), UiTheme.SubText);
            chip.Location = new Point(chipX, 158);
            heroAbout.Controls.Add(chip);
            chipX += chip.Width + 8;
        }

        var infoAbout = new CardPanel();
        infoAbout.Location = new Point(28, 278);
        infoAbout.Size = new Size(innerW, 188);
        pageAbout.Controls.Add(infoAbout);
        Func<int, string, string, UiTextLabel> aboutRow = delegate(int y, string label, string value)
        {
            infoAbout.Controls.Add(UiLabel(label, UiTheme.Small, UiTheme.Muted, 22, y + 2, true));
            var valueLabel = UiEllipsisLabel(value, UiTheme.Body, UiTheme.Text, 138, y, innerW - 138 - 110);
            infoAbout.Controls.Add(valueLabel);
            valueLabel.BringToFront();
            return valueLabel;
        };
        makeLink(aboutRow(12, "安装目录", AppDir), "点击打开文件夹", delegate { openFolder(AppDir); });
        makeLink(aboutRow(58, "更新来源", "github.com/mobaiit/muse-helper/releases"), "点击打开更新页面",
            delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); });
        aboutRow(104, "当前版本", "v" + Version + " · 界面优化 + EMQX Cloud");
        aboutRow(150, "运行方式", "系统托盘常驻 · 关闭窗口后继续运行");
        for (int i = 0; i < 3; i++)
        {
            var sep = new Panel();
            sep.BackColor = UiTheme.Border;
            sep.Location = new Point(22, 50 + i * 46);
            sep.Size = new Size(innerW - 44, 1);
            infoAbout.Controls.Add(sep);
        }
        var openDirBtn = new ModernButton();
        openDirBtn.Kind = ButtonKind.Secondary;
        openDirBtn.Glyph = "\uE838";
        openDirBtn.Text = "打开";
        openDirBtn.Location = new Point(innerW - 22 - 88, 7);
        openDirBtn.Size = new Size(88, 30);
        openDirBtn.Click += delegate { openFolder(AppDir); };
        infoAbout.Controls.Add(openDirBtn);
        var visitBtn = new ModernButton();
        visitBtn.Kind = ButtonKind.Secondary;
        visitBtn.Glyph = "\uE8A7";
        visitBtn.Text = "访问";
        visitBtn.Location = new Point(innerW - 22 - 88, 53);
        visitBtn.Size = new Size(88, 30);
        visitBtn.Click += delegate { openUrl("https://github.com/mobaiit/muse-helper/releases"); };
        infoAbout.Controls.Add(visitBtn);

        var exitBtn = new ModernButton();
        exitBtn.Kind = ButtonKind.Danger;
        exitBtn.Glyph = "\uE7E8";
        exitBtn.Text = "退出小助手";
        exitBtn.Location = new Point(28, 486);
        exitBtn.Size = new Size(140, 42);
        exitBtn.Click += delegate
        {
            if (TrayRef != null) TrayRef.Visible = false;
            Environment.Exit(0);
        };
        pageAbout.Controls.Add(exitBtn);
        pageAbout.Controls.Add(UiLabel("退出后将停止后台监听与 MQTT 连接。", UiTheme.Small, UiTheme.Muted, 184, 499, true));
        pageAbout.Controls.Add(UiLabel("关闭窗口不会退出，小助手会继续在系统托盘运行。", UiTheme.Small, UiTheme.Muted, 28, 542, true));


        // ================= ESP32 页（状态面板 / 控制面板分开） =================
        addHeader(pageEsp32, "ESP32 板子", "电脑连 CLI 入口。先点板子屏幕「配对电脑」开窗，再在控制面板扫描选中配对。");

        // ---- 状态面板：只看，不操作 ----
        var esp32StatusCard = new CardPanel();
        esp32StatusCard.Location = new Point(28, 68);
        esp32StatusCard.Size = new Size(innerW, 168);
        pageEsp32.Controls.Add(esp32StatusCard);
        esp32StatusCard.Controls.Add(UiLabel("状态面板", UiTheme.SmallBold, UiTheme.Muted, 22, 16, true));
        var lblEsp32State = UiEllipsisLabel(Esp32StatusLine(), UiTheme.H2, UiTheme.Text, 22, 42, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32State);
        var lblEsp32Detail = UiEllipsisLabel("板子：未选择    信号：-    配对：-    MTU：-",
            UiTheme.Body, UiTheme.SubText, 22, 84, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32Detail);
        esp32StatusCard.Controls.Add(UiLabel("最近结果", UiTheme.Small, UiTheme.Muted, 22, 114, true));
        var lblEsp32Result = UiEllipsisLabel("暂无", UiTheme.Body, UiTheme.SubText, 22, 134, innerW - 44);
        esp32StatusCard.Controls.Add(lblEsp32Result);

        // ---- 控制面板：扫描 / 选择 / 操作 ----
        var esp32Card = new CardPanel();
        esp32Card.Location = new Point(28, 252);
        esp32Card.Size = new Size(innerW, 320);
        pageEsp32.Controls.Add(esp32Card);
        esp32Card.Controls.Add(UiLabel("控制面板", UiTheme.SmallBold, UiTheme.Muted, 22, 16, true));
        esp32Card.Controls.Add(UiLabel("附近的板子（CLI 名字 · 信号 · 是否已配对），选中一块再操作",
            UiTheme.Small, UiTheme.Muted, 22, 42, true));
        var esp32List = new ListBox();
        esp32List.Location = new Point(22, 68);
        esp32List.Size = new Size(innerW - 44, 140);
        esp32List.Font = UiTheme.Body;
        esp32List.BorderStyle = BorderStyle.FixedSingle;
        esp32Card.Controls.Add(esp32List);
        var esp32Boards = new List<Esp32BoardInfo>();
        var esp32Buttons = new List<ModernButton>();
        bool esp32Busy = false;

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
                ? "板子：未选择    信号：-    配对：-    MTU：" + (Esp32Mtu > 0 ? Esp32Mtu.ToString() : "-")
                : "板子：" + b.Name + "    信号：" + b.Rssi + " dBm    配对：" +
                  (b.Paired ? "已配对" : "未配对") + "    MTU：" + (Esp32Mtu > 0 ? Esp32Mtu.ToString() : "-");
        };
        Action<bool> esp32SetBusy = delegate(bool busy)
        {
            esp32Busy = busy;
            foreach (var btn in esp32Buttons) btn.Enabled = !busy;
            esp32List.Enabled = !busy;
        };
        esp32List.SelectedIndexChanged += delegate { esp32RefreshStatus(); };

        Action<string, Func<string>> esp32Run = delegate(string busy, Func<string> work)
        {
            if (esp32Busy) return;  // 防重复点击排队，旧操作没完不接新操作
            esp32SetBusy(true);
            lblEsp32Result.Text = busy;
            var th = new Thread(new ThreadStart(delegate
            {
                string msg;
                Log("esp32 ui: " + busy);
                try { msg = work(); }
                catch (Exception ex) { msg = "失败：" + ex.Message; }
                Log("esp32 ui result: " + msg);
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        lblEsp32Result.Text = msg;
                        esp32SetBusy(false);
                        esp32RefreshStatus();
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        Action esp32ScanUi = delegate
        {
            if (esp32Busy) return;
            esp32SetBusy(true);
            lblEsp32Result.Text = "扫描中…";
            var th = new Thread(new ThreadStart(delegate
            {
                List<Esp32BoardInfo> boards = null;
                string err = null;
                try { boards = Esp32ScanBoards(10000); }
                catch (Exception ex) { err = ex.Message; }
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        esp32Boards.Clear();
                        esp32List.Items.Clear();
                        if (err != null)
                        {
                            lblEsp32Result.Text = "扫描失败：" + err;
                        }
                        else
                        {
                            foreach (var b in boards)
                            {
                                esp32Boards.Add(b);
                                esp32List.Items.Add(b.Name + "（电脑入口）    信号 " + b.Rssi + " dBm    " +
                                    (b.Paired ? "已配对" : "未配对"));
                            }
                            if (esp32List.Items.Count > 0) esp32List.SelectedIndex = 0;
                            lblEsp32Result.Text = boards.Count == 0
                                ? "没扫到板子（确认板子通电、电脑蓝牙开着）"
                                : "扫到 " + boards.Count + " 块，选中一块再配对连接";
                        }
                        esp32SetBusy(false);
                        esp32RefreshStatus();
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        Func<string, ModernButton> esp32Btn = delegate(string text)
        {
            var btn = new ModernButton();
            btn.Text = text;
            esp32Buttons.Add(btn);
            esp32Card.Controls.Add(btn);
            return btn;
        };

        var esp32ScanBtn = esp32Btn("扫描板子");
        esp32ScanBtn.Kind = ButtonKind.Secondary;
        esp32ScanBtn.Location = new Point(22, 228);
        esp32ScanBtn.Size = new Size(150, 42);
        esp32ScanBtn.Click += delegate { esp32ScanUi(); };

        var esp32PairBtn = esp32Btn("配对连接选中板子");
        esp32PairBtn.Kind = ButtonKind.Primary;
        esp32PairBtn.Location = new Point(186, 228);
        esp32PairBtn.Size = new Size(220, 42);
        esp32PairBtn.Click += delegate
        {
            var b = esp32Selected();
            if (b == null) { lblEsp32Result.Text = "先点「扫描板子」，选中一块再配对"; return; }
            esp32Run("配对连接 " + b.Name + " 中…（先点它屏幕「配对电脑」开窗）",
                delegate { return Esp32PairAndConnectBoard(b); });
        };

        var esp32ConnectBtn = esp32Btn("连接选中板子");
        esp32ConnectBtn.Kind = ButtonKind.Secondary;
        esp32ConnectBtn.Location = new Point(420, 228);
        esp32ConnectBtn.Size = new Size(180, 42);
        esp32ConnectBtn.Click += delegate
        {
            var b = esp32Selected();
            if (b == null) { lblEsp32Result.Text = "先点「扫描板子」，选中一块再连接"; return; }
            esp32Run("连接 " + b.Name + " 中…",
                delegate { return Esp32ConnectBoard(b); });
        };

        var esp32PingBtn = esp32Btn("测试 ping");
        esp32PingBtn.Kind = ButtonKind.Secondary;
        esp32PingBtn.Location = new Point(22, 258);
        esp32PingBtn.Size = new Size(150, 42);
        esp32PingBtn.Click += delegate
        {
            esp32Run("ping 中…", delegate { return "ping -> " + Esp32Command("ping"); });
        };

        var esp32DiscBtn = esp32Btn("断开");
        esp32DiscBtn.Kind = ButtonKind.Secondary;
        esp32DiscBtn.Location = new Point(186, 258);
        esp32DiscBtn.Size = new Size(150, 42);
        esp32DiscBtn.Click += delegate
        {
            if (esp32Busy) return;
            Esp32Disconnect();
            lblEsp32Result.Text = "已断开";
            esp32RefreshStatus();
        };

        esp32List.DoubleClick += delegate
        {
            var b = esp32Selected();
            if (b == null || esp32Busy) return;
            if (b.Paired)
                esp32Run("连接 " + b.Name + " 中…", delegate { return Esp32ConnectBoard(b); });
            else
                esp32Run("配对连接 " + b.Name + " 中…（先点它屏幕「配对电脑」开窗）",
                    delegate { return Esp32PairAndConnectBoard(b); });
        };

        pageEsp32.Controls.Add(UiLabel(
            "指令通道也能发：esp32 scan / pair <名字片段> / connect <名字片段> / ping / home / move 200 0 / click，结果写 muse-helper-out.txt。",
            UiTheme.Small, UiTheme.Muted, 28, 588, true));

        // ================= 投屏页 =================
        addHeader(pageAirPlay, "投屏", "手机 AirPlay 镜像到电脑。组件单独下载，小助手负责检测和启停。");
        var airCard = new CardPanel();
        airCard.Location = new Point(28, 68);
        airCard.Size = new Size(innerW, 220);
        pageAirPlay.Controls.Add(airCard);
        airCard.Controls.Add(UiLabel("投屏状态", UiTheme.Small, UiTheme.Muted, 22, 20, true));
        var lblAirState = UiEllipsisLabel(AirPlayStatusLine(), UiTheme.H2, UiTheme.Text, 22, 46, innerW - 44);
        airCard.Controls.Add(lblAirState);
        var lblAirResult = UiEllipsisLabel("", UiTheme.Body, UiTheme.SubText, 22, 92, innerW - 44);
        airCard.Controls.Add(lblAirResult);

        Action<string, Func<string>> airRun = delegate(string busy, Func<string> work)
        {
            lblAirResult.Text = busy;
            var th = new Thread(new ThreadStart(delegate
            {
                string msg;
                try { msg = work(); }
                catch (Exception ex) { msg = "失败：" + ex.Message; }
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        lblAirResult.Text = msg;
                        lblAirState.Text = AirPlayStatusLine();
                    }));
                }
                catch { }
            }));
            th.IsBackground = true;
            th.Start();
        };

        var airStartBtn = new ModernButton();
        airStartBtn.Kind = ButtonKind.Primary;
        airStartBtn.Text = "启动投屏";
        airStartBtn.Location = new Point(22, 140);
        airStartBtn.Size = new Size(150, 42);
        airStartBtn.Click += delegate { airRun("启动中…", delegate { return AirPlayStart(); }); };
        airCard.Controls.Add(airStartBtn);

        var airStopBtn = new ModernButton();
        airStopBtn.Kind = ButtonKind.Secondary;
        airStopBtn.Text = "停止";
        airStopBtn.Location = new Point(186, 140);
        airStopBtn.Size = new Size(110, 42);
        airStopBtn.Click += delegate { airRun("停止中…", delegate { return AirPlayStop(); }); };
        airCard.Controls.Add(airStopBtn);

        var airDlBtn = new ModernButton();
        airDlBtn.Kind = ButtonKind.Secondary;
        airDlBtn.Text = "一键安装投屏组件";
        airDlBtn.Location = new Point(310, 140);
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

        var airFolderBtn = new ModernButton();
        airFolderBtn.Kind = ButtonKind.Secondary;
        airFolderBtn.Text = "打开组件目录";
        airFolderBtn.Location = new Point(514, 140);
        airFolderBtn.Size = new Size(160, 42);
        airFolderBtn.Click += delegate { AirPlayOpenFolder(); };
        airCard.Controls.Add(airFolderBtn);

        // 投屏配置（UxPlay 本身没有界面，只有命令行参数；这里可调并保存，下次启动生效）
        var airCfgCard = new CardPanel();
        airCfgCard.Location = new Point(28, 308);
        airCfgCard.Size = new Size(innerW, 150);
        pageAirPlay.Controls.Add(airCfgCard);
        airCfgCard.Controls.Add(UiLabel("投屏设置（改完下次启动生效）", UiTheme.Small, UiTheme.Muted, 22, 18, true));

        Func<string, string[], string, int, ComboBox> airCfgCombo = delegate(string label, string[] items, string key, int x)
        {
            airCfgCard.Controls.Add(UiLabel(label, UiTheme.Body, UiTheme.SubText, x, 52, true));
            var cb = new ComboBox();
            cb.DropDownStyle = ComboBoxStyle.DropDownList;
            cb.Font = UiTheme.Body;
            cb.Location = new Point(x, 82);
            cb.Size = new Size(210, 32);
            foreach (string it in items) cb.Items.Add(it);
            cb.SelectedIndex = 0;
            airCfgCard.Controls.Add(cb);
            return cb;
        };

        var cbDecode = airCfgCombo("解码方式", new string[] { "自动（推荐）", "硬件解码", "软件解码" }, "airplay_decode", 22);
        string decCfg = AirPlayCfg("airplay_decode", "auto");
        cbDecode.SelectedIndex = decCfg == "hw" ? 1 : (decCfg == "sw" ? 2 : 0);
        cbDecode.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_decode", cbDecode.SelectedIndex == 1 ? "hw" : (cbDecode.SelectedIndex == 2 ? "sw" : "auto"));
            lblAirResult.Text = "解码方式已保存，下次启动投屏生效";
        };

        var cbSync = airCfgCombo("延迟模式", new string[] { "低延迟（推荐）", "音画同步" }, "airplay_sync", 262);
        cbSync.SelectedIndex = AirPlayCfg("airplay_sync", "low") == "sync" ? 1 : 0;
        cbSync.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_sync", cbSync.SelectedIndex == 1 ? "sync" : "low");
            lblAirResult.Text = "延迟模式已保存，下次启动投屏生效";
        };

        var cbFps = airCfgCombo("帧率", new string[] { "60 fps（流畅）", "30 fps（省资源）" }, "airplay_fps", 502);
        cbFps.SelectedIndex = AirPlayCfg("airplay_fps", "60") == "30" ? 1 : 0;
        cbFps.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_fps", cbFps.SelectedIndex == 1 ? "30" : "60");
            lblAirResult.Text = "帧率已保存，下次启动投屏生效";
        };

        var cbSize = airCfgCombo("画面模式", new string[] { "竖屏填满（推荐）", "竖屏流畅 720p", "横屏 1080p" }, "airplay_size", 742);
        string sizeCfg = AirPlayCfg("airplay_size", "portrait");
        cbSize.SelectedIndex = sizeCfg == "landscape" ? 2 : (sizeCfg == "portrait720" ? 1 : 0);
        cbSize.SelectedIndexChanged += delegate
        {
            WriteConfigValue("airplay_size", cbSize.SelectedIndex == 2 ? "landscape" : (cbSize.SelectedIndex == 1 ? "portrait720" : "portrait"));
            lblAirResult.Text = "画面模式已保存，下次启动投屏生效";
        };

        var lblAirGuide = UiLabel(AirPlayGuideText(), UiTheme.Body, UiTheme.SubText, 28, 478, false);
        lblAirGuide.Size = new Size(innerW, 110);
        pageAirPlay.Controls.Add(lblAirGuide);
        pageAirPlay.Controls.Add(UiLabel(
            "指令通道也能发：airplay start / stop / status，结果写 muse-helper-out.txt。",
            UiTheme.Small, UiTheme.Muted, 28, 596, true));

        // ================= 每秒刷新 =================
        refresh = delegate
        {
            lblEsp32State.Text = Esp32StatusLine();
            lblAirState.Text = AirPlayStatusLine();
            int queue = 0;
            try { queue = Directory.GetFiles(QueueDir, "*.cmd").Length; } catch { }

            bool idle = CurrentState == "空闲";
            if (Paused)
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
            heroTag.Location = new Point(hero.Width - heroTag.Width - 20, 22);
            lblHeroSub.Text = "MQTT " + UiMqttText(MqttState) + "  ·  指令队列 " + queue + " 条";
            lblLast.Text = "上次指令：" + (LastCommandDesc.Length > 0 ? LastCommandTime + "  " + LastCommandDesc : "暂无");

            pauseBtn.Text = Paused ? "恢复执行" : "暂停执行";
            pauseBtn.Glyph = Paused ? "\uE768" : "\uE769";
            pauseBtn.Invalidate();

            if (setAutostartToggle.Checked != AutostartCache) setAutostartToggle.Checked = AutostartCache;
            bool autoUpdateNow = AutoUpdateEnabled();
            if (setAutoUpdateToggle.Checked != autoUpdateNow) setAutoUpdateToggle.Checked = autoUpdateNow;
            lblUpdateState.Text = "当前版本 v" + Version + (LatestVersion != null ? " · 发现新版本 v" + LatestVersion : " · 已是最新");

            mqttSubLabel.Text = !cfg.Enabled ? "已关闭 · 仅文件通道"
                : UiMqttText(MqttState) + " · " + (cfg.Channel == "emqx" ? "EMQX Cloud" : "公共 broker")
                    + " :" + cfg.Port + (cfg.Tls ? " · TLS" : "");
            mqttSubLabel.ForeColor = UiMqttColor(MqttState);
            queueValueLabel.Text = queue + " 条";
            queueValueLabel.ForeColor = queue > 0 ? UiTheme.Info : UiTheme.Text;
            lastTimeLabel.Text = LastCommandDesc.Length > 0 ? LastCommandTime : "—";
            lastDescLabel.Text = LastCommandDesc.Length > 0 ? LastCommandDesc : "还没有执行过指令";

            mqttStateTag.Set(UiMqttText(MqttState), UiMqttBack(MqttState), UiMqttColor(MqttState));
            mqttStateTag.Location = new Point(innerW - 20 - mqttStateTag.Width, 12);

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
                    toast("Muse小助手", "MQTT 连接失败（" + pendingChannelName + "）" + (le.Length > 0 ? "：" + le : "") + "。文件通道仍可用。", ToolTipIcon.Error);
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
                    string all = File.ReadAllText(LogFile);
                    string tail = all.Length > 6000 ? all.Substring(all.Length - 6000) : all;
                    logConsole.SetLog(tail);
                }
                else logConsole.SetLog("");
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
        };
        layoutMetrics();
        layoutMqtt();

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += delegate { if (form.Visible) refresh(); };
        timer.Start();
        showPage(0);
        refresh();
        form.Show();
        form.Activate();
        form.BringToFront();
        if (PendingStartupToast != null)
        {
            string startupToast = PendingStartupToast;
            PendingStartupToast = null;
            showToast("Muse小助手", startupToast, ToastKind.Success);
        }
    }

    static bool ConfirmUpdate(string latest)
    {
        bool yes = false;
        using (var form = new Form())
        {
            form.Text = "Muse小助手更新";
            form.ClientSize = new Size(420, 196);
            form.StartPosition = FormStartPosition.CenterScreen;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.BackColor = UiTheme.Bg;
            form.Font = UiTheme.Body;
            try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            var card = new CardPanel();
            card.Location = new Point(16, 16);
            card.Size = new Size(388, 164);
            form.Controls.Add(card);
            card.Controls.Add(UiLabel("发现新版本", UiTheme.H3, UiTheme.Text, 22, 18, true));
            var label = UiLabel("有新版 v" + latest + "（当前 v" + Version + "），现在更新吗？\r\n更新后小助手会自动重启。", UiTheme.Body, UiTheme.SubText, 22, 48, false);
            label.Size = new Size(344, 48);
            card.Controls.Add(label);
            var ok = new ModernButton();
            ok.Kind = ButtonKind.Primary;
            ok.Text = "立即更新";
            ok.Location = new Point(164, 104);
            ok.Size = new Size(104, 38);
            ok.Click += delegate { yes = true; form.Close(); };
            card.Controls.Add(ok);
            var cancel = new ModernButton();
            cancel.Kind = ButtonKind.Secondary;
            cancel.Text = "取消";
            cancel.Location = new Point(278, 104);
            cancel.Size = new Size(88, 38);
            cancel.Click += delegate { form.Close(); };
            card.Controls.Add(cancel);
            form.ShowDialog();
        }
        return yes;
    }
}
