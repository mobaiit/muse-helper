using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using System.Threading;

// Muse小助手 · 界面基础件（纯 GDI+ 自绘，无第三方依赖，.NET Framework 4.x / C# 5）

// 自绘单行文字标签：标准 Label 绘制时首字左轴承落在控件左边缘外被裁
// （副标题「配」、状态「已」左端被切，右移坐标和 Padding 都治不好，
// Padding 在兼容绘制下不生效）。这里文字从内缩 4px 处画起，首字完整。
internal class UiTextLabel : Control
{
    public bool Ellipsis;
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
        if (Ellipsis)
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
            object.ReferenceEquals(font, Mono);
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

// 侧栏导航项：圆角高亮 + 左侧强调条 + 图标
internal class NavItem : Control
{
    private bool hover;
    private bool selected;
    public string Glyph = "";
    public string Caption = "";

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
        Color fg = selected ? Color.White : (hover ? Color.FromArgb(222, 228, 238) : UiTheme.SidebarText);
        Color gg = selected ? UiTheme.Accent : fg;
        TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        if (!string.IsNullOrEmpty(Glyph))
            TextRenderer.DrawText(g, Glyph, UiTheme.Icon,
                new Rectangle(16, 0, 28, Height), gg, flags);
        // 用控件自身 Font（applyLayout 已按双界面缩放），选中只切加粗不改字号
        using (Font nf = new Font(Font.FontFamily, Font.Size,
                   selected ? FontStyle.Bold : FontStyle.Regular))
            TextRenderer.DrawText(g, Caption, nf,
                new Rectangle(48, 0, Width - 58, Height), fg, flags);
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

        TextFormatFlags mf = TextFormatFlags.NoPadding;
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
    }

    public void Set(string text, Color back, Color fore)
    {
        string cap = text ?? "";
        Size sz = TextRenderer.MeasureText(cap, UiTheme.TagFont, new Size(int.MaxValue, int.MaxValue), MF);
        int w = (int)Math.Round((16 + (ShowDot ? 13 : 0) + sz.Width + 16) * LayoutScale);
        // 无变化不重设尺寸/不重绘：每秒刷新调用时保持静止
        if (cap == Caption && back == backColor && fore == foreColor && w == Width) return;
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

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool over = passwordMode && EyeRect.Contains(e.Location);
        if (over != eyeHover) { eyeHover = over; Invalidate(EyeRect); }
        Cursor = over ? Cursors.Hand : Cursors.IBeam;
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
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
        UiDraw.FillRound(g, Color.White, r, 9f);
        if (box.Focused)
        {
            UiDraw.DrawRound(g, UiTheme.Accent, r, 9f, 1.6f);
            UiDraw.DrawRound(g, Color.FromArgb(60, 59, 183, 207), new RectangleF(2f, 2f, Width - 4f, Height - 4f), 7.5f, 1f);
        }
        else UiDraw.DrawRound(g, Color.FromArgb(214, 220, 231), r, 9f, 1f);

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
        Color track = isChecked ? (hover ? UiTheme.AccentHi : UiTheme.Accent) : (hover ? Color.FromArgb(188, 197, 212) : Color.FromArgb(201, 209, 222));
        UiDraw.FillRound(g, track, new RectangleF(0, 0, Width, Height), Height / 2f);
        float d = Height - 6f;
        float x = isChecked ? Width - d - 3f : 3f;
        using (SolidBrush sh = new SolidBrush(Color.FromArgb(36, 0, 0, 0)))
            g.FillEllipse(sh, x, 4f, d, d);
        using (SolidBrush b = new SolidBrush(Color.White))
            g.FillEllipse(b, x, 3f, d, d);
        if (Focused && ShowFocusCues)
            UiDraw.DrawRound(g, Color.FromArgb(140, 100, 116, 140), new RectangleF(-2f, -2f, Width + 4f, Height + 4f), Height / 2f + 2f, 1f);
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
        Padding = new Padding(14, 12, 6, 12);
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

    private static Color ColorForLine(string line)
    {
        if (line.IndexOf("FAIL", StringComparison.Ordinal) >= 0) return Color.FromArgb(255, 138, 138);
        if (line.IndexOf("disconnected", StringComparison.OrdinalIgnoreCase) >= 0) return Color.FromArgb(245, 190, 120);
        if (line.IndexOf("BATCH start", StringComparison.Ordinal) >= 0 || line.IndexOf("START v", StringComparison.Ordinal) >= 0)
            return Color.FromArgb(125, 211, 252);
        if (line.IndexOf("connected", StringComparison.OrdinalIgnoreCase) >= 0) return Color.FromArgb(125, 226, 168);
        if (line.IndexOf(" OK", StringComparison.Ordinal) >= 0) return Color.FromArgb(125, 226, 168);
        return UiTheme.LogText;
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
            rtb.AppendText("暂无活动日志");
        }
        else
        {
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0 && i == lines.Length - 1) continue;
                rtb.SelectionColor = ColorForLine(line);
                rtb.AppendText(line);
                if (i < lines.Length - 1) rtb.AppendText("\n");
            }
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
        titleLabel.Font = UiTheme.BodyBold;
        titleLabel.ForeColor = UiTheme.Text;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.AutoSize = false;
        titleLabel.Location = new Point(18, 10);
        Controls.Add(titleLabel);
        textLabel = new Label();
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
internal class ConfirmOverlay : Panel
{
    private readonly CardPanel card;
    private readonly Label titleLabel;
    private readonly Label bodyLabel;
    private readonly ModernButton okBtn;
    private readonly ModernButton cancelBtn;
    private Action<bool> callback;

    public ConfirmOverlay()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = true;
        Visible = false;
        card = new CardPanel();
        card.Size = new Size(440, 232);
        Controls.Add(card);
        titleLabel = new Label();
        titleLabel.Font = UiTheme.H3;
        titleLabel.ForeColor = UiTheme.Text;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.AutoSize = true;
        titleLabel.Location = new Point(24, 20);
        card.Controls.Add(titleLabel);
        bodyLabel = new Label();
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
        okBtn.Click += delegate { Finish(true); };
        card.Controls.Add(okBtn);
        cancelBtn = new ModernButton();
        cancelBtn.Kind = ButtonKind.Secondary;
        cancelBtn.Text = "取消";
        cancelBtn.Size = new Size(88, 38);
        cancelBtn.Click += delegate { Finish(false); };
        card.Controls.Add(cancelBtn);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using (var brush = new SolidBrush(Color.FromArgb(132, 12, 16, 24)))
            e.Graphics.FillRectangle(brush, ClientRectangle);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (Visible)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Escape) { Finish(false); return true; }
            if (key == Keys.Enter) { Finish(true); return true; }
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
        card.Left = Math.Max(12, (Width - card.Width) / 2);
        card.Top = Math.Max(12, (Height - card.Height) / 2);
        cancelBtn.Location = new Point(card.Width - 24 - 88, card.Height - 24 - 38);
        okBtn.Location = new Point(card.Width - 24 - 88 - 12 - 104, card.Height - 24 - 38);
    }

    public void ShowConfirm(string title, string body, Action<bool> cb)
    {
        titleLabel.Text = title ?? "";
        bodyLabel.Text = body ?? "";
        callback = cb;
        LayoutCard();
        Visible = true;
        BringToFront();
        okBtn.Focus();
    }

    private void Finish(bool yes)
    {
        Visible = false;
        Action<bool> cb = callback;
        callback = null;
        if (cb != null) cb(yes);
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

        var box = new TextBox();
        box.Multiline = true;
        box.ReadOnly = true;
        box.ScrollBars = ScrollBars.Both;
        box.WordWrap = false;
        box.Font = UiTheme.Mono;
        box.BackColor = UiTheme.LogBg;
        box.ForeColor = UiTheme.LogText;
        box.Text = report ?? "";
        box.Dock = DockStyle.Fill;
        dlg.Controls.Add(box);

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
