using System.Drawing.Drawing2D;

namespace FctAggregator;

/// <summary>
/// v3.60.0 工业风主题（特斯拉式）：浅灰画布 + 纯白面板 + 细分隔线，靠留白和字号分层级，不靠描边和色块。
/// 颜色只有三种有含义：蓝 = 可操作，红 = FAIL / 掉线 / 需要人处理，绿 = 在线 / 正常运行；其余一律灰阶。
/// 大数字用 Bahnschrift（Windows 10 起自带的 DIN 风格字体），中文正文仍用微软雅黑 UI（字号不变，避免老布局截断）。
/// </summary>
public static class Theme
{
    // ── 灰阶 ──
    /// <summary>画布 #F4F4F4：页面底色，白面板浮在上面。</summary>
    public static Color Bg => Color.FromArgb(244, 244, 244);
    public static Color Surface => Color.FromArgb(255, 255, 255);
    /// <summary>悬停 / 表头 / 按下 #EEEEEE。</summary>
    public static Color SurfaceHi => Color.FromArgb(238, 238, 238);
    /// <summary>细分隔线 #E2E3E3。</summary>
    public static Color Border => Color.FromArgb(226, 227, 227);
    /// <summary>强分隔线 / 按钮描边 / 悬停描边 #D0D1D2。</summary>
    public static Color BorderHi => Color.FromArgb(208, 209, 210);
    /// <summary>正文 #171A20（特斯拉黑，带一点蓝调的近黑）。</summary>
    public static Color TextMain => Color.FromArgb(23, 26, 32);
    /// <summary>次级文字 #393C41。</summary>
    public static Color TextSub => Color.FromArgb(57, 60, 65);
    /// <summary>说明 / 坐标轴 / 标签 #5C5E62（白底 6.4:1）。</summary>
    public static Color TextFaint => Color.FromArgb(92, 94, 98);
    /// <summary>次要灰字，与 TextFaint 同值（白底对比度 ≥4.5:1，产线灯光下可读）。</summary>
    public static Color TextMuted => TextFaint;

    // ── 语义色 ──
    /// <summary>可操作：主按钮 / 选中 / 良率折线 #3E6AE1。</summary>
    public static Color Primary => Color.FromArgb(62, 106, 225);
    public static Color PrimaryDim => Primary;
    /// <summary>在线 / 正常运行 #18804A（白底 4.9:1，可作文字色）。</summary>
    public static Color Success => Color.FromArgb(24, 128, 74);
    /// <summary>注意 / 中断 #9A6200（白底 ≥4.5:1）。</summary>
    public static Color Warning => Color.FromArgb(154, 98, 0);
    /// <summary>FAIL / 掉线 #E31937。</summary>
    public static Color Danger => Color.FromArgb(227, 25, 55);
    public static Color Info => TextSub;
    public static Color Neutral => TextFaint;

    /// <summary>表格不再斑马纹：靠横线分行。</summary>
    public static Color AltRowA => Surface;
    public static Color AltRowB => Surface;
    public static Color RowHover => SurfaceHi;
    public static Color GridHeaderBg => Surface;
    /// <summary>表格选中行底：主蓝 10% 浅底，文字保持正文色。</summary>
    public static Color GridSelection => Color.FromArgb(232, 238, 252);
    public static Color CardBorder => BorderHi;

    public static Color ToolDarkBg      => Color.FromArgb(38, 38, 38);
    public static Color ToolDarkFg      => SystemColors.Window;
    public static Color ToolSummary     => Color.FromArgb(200, 16, 46);
    public static Color ToolHighlight   => Color.FromArgb(250, 235, 238);
    public static Color ToolFixed      => Color.FromArgb(26, 26, 26);
    public static Color ToolDim         => TextMuted;
    public static Color ToolNodeDir     => Color.FromArgb(200, 16, 46);
    public static Color ToolNodeFile    => Color.FromArgb(60, 60, 60);
    public static Color ToolGray        => Color.Gray;
    public static Color ToolAltRow      => Color.FromArgb(247, 247, 247);
    public static Color ToolLogBg       => Color.FromArgb(20, 20, 20);
    public static Color ToolLogFg       => Color.FromArgb(230, 230, 230);

    // ── 主页图表：PASS 中性灰、FAIL 红、良率蓝线——红色只留给要看的东西 ──
    /// <summary>良率折线。</summary>
    public static Color ChartAccent     => Primary;
    /// <summary>PASS 柱：中性灰 #B4B6B9（不抢 FAIL 的注意力）。</summary>
    public static Color ChartPass       => Color.FromArgb(180, 182, 185);
    public static Color ChartFail       => Danger;
    /// <summary>坐标网格线。</summary>
    public static Color ChartGrid       => Color.FromArgb(236, 236, 237);
    /// <summary>限值刻度条的合格区间底色（主蓝浅底）。</summary>
    public static Color GaugeBand       => Color.FromArgb(220, 227, 247);

    /// <summary>问题卡左侧色条：紧急红、注意琥珀、其余正文黑。</summary>
    public static Color SeverityColor(IssueSeverity s) => s switch
    {
        IssueSeverity.Critical => Danger,
        IssueSeverity.Warning => Warning,
        _ => TextMain,
    };
    /// <summary>FAIL 红的低透明度变体（保留给旧调用方）。</summary>
    public static Color ChartFailSoft   => Color.FromArgb(18, 227, 25, 55);
    public static Color ChartFailBorder => Color.FromArgb(60, 227, 25, 55);
    public static Color ChartFailText   => Danger;
    /// <summary>悬停列底色。</summary>
    public static Color ChartHover      => Color.FromArgb(246, 246, 247);
    public static Color ChartPointFill  => Surface;
    /// <summary>悬停提示：白底细边黑字。</summary>
    public static Color ChartTooltipBg  => Surface;
    public static Color ChartTooltipFg  => TextSub;
    /// <summary>Top 故障条：第一名红，其余灰。</summary>
    public static Color ChartBarOrange  => Color.FromArgb(142, 144, 147);
    public static Color ChartBarRed     => Danger;
    public static Color ChartBarYellow  => Color.FromArgb(142, 144, 147);
    public static Color ChartBarGray    => Color.FromArgb(198, 199, 200);

    // ── 状态/待办语义色（原先散落在 MaintenanceBoard/Panel/Status、ResolverManager、TodoCard/TodoGrouping、
    //    FailItemPicker、CardPreview、DeviceStatusPanel 的硬编码，值原样搬迁；178/179 相差 1 的笔误统一为 178）──
    /// <summary>品牌主红：v3.60.0 起与 <see cref="Danger"/> 统一为 #E31937（全界面只有一种红）。</summary>
    public static Color BrandRed    => Danger;
    /// <summary>深灰（次要文字 / 中等优先级 / 默认严重度）。</summary>
    public static Color GrayDark    => Color.FromArgb(89, 89, 89);
    /// <summary>中灰（未知状态 / 兜底状态点）。</summary>
    public static Color GrayMid     => Color.FromArgb(140, 140, 140);
    /// <summary>浅灰（轻微严重度 / 低优先级）。</summary>
    public static Color GrayLight   => Color.FromArgb(178, 178, 178);
    /// <summary>更浅灰（已完成状态点）。</summary>
    public static Color GrayPale    => Color.FromArgb(191, 191, 191);
    /// <summary>近黑（深色按钮 / 持续跟踪状态点），与正文同值。</summary>
    public static Color NearBlack   => TextMain;
    /// <summary>彩色抬头上的副标题灰（深底浅字）。</summary>
    public static Color GrayOnDark  => Color.FromArgb(242, 242, 242);
    /// <summary>USB 已登记状态灯（只登记、不探在线）：中性灰，不和「在线绿 / 掉线红」混淆。</summary>
    public static Color LampUsb     => Color.FromArgb(142, 144, 147);

    public const int InputLabelWidth = 96;
    public const int InputFieldWidth = 800;
    public const int BrowseWidth    = 40;
    public const int BrowseHeight  = 24;
    public const int SmallBtnWidth  = 100;
    public const int MediumBtnWidth = 128;
    public const int ActionBtnHeight= 32;
    public const int InputHeight    = 24;
    public const int InputGap       = 32;

    private const string Family = "Microsoft YaHei UI";
    /// <summary>数字字体：Bahnschrift（DIN 风格，Win10 1709 起系统自带）；缺失时依次回退 Segoe UI / 雅黑。</summary>
    public static readonly string NumberFamily = PickFamily("Bahnschrift", "Segoe UI", Family);
    /// <summary>细体数字（大号显示用）：Bahnschrift Light → Segoe UI Light → 数字字体本身。</summary>
    public static readonly string NumberLightFamily = PickFamily("Bahnschrift Light", "Segoe UI Light", NumberFamily);
    /// <summary>半细数字：Bahnschrift SemiLight → Segoe UI Semilight → 数字字体本身。</summary>
    public static readonly string NumberSemiLightFamily = PickFamily("Bahnschrift SemiLight", "Segoe UI Semilight", NumberFamily);

    /// <summary>页面 / 区块标题不加粗，靠字号分层级。</summary>
    public static readonly Font PageTitle = new(Family, 14F);
    public static readonly Font SectionTitle = new(Family, 10.5F);
    public static readonly Font Body = new(Family, 9F);
    public static readonly Font BodyBold = new(Family, 9F, FontStyle.Bold);
    public static readonly Font Small = new(Family, 8.25F);
    /// <summary>最小号字体：8pt 常规体（坐标轴 / 次要标注），产线灯光下不再小于 8pt。</summary>
    public static readonly Font Tiny = new(Family, 8F);
    /// <summary>总览主数字（今日良率）。</summary>
    public static readonly Font Display = new(NumberLightFamily, 40F);
    public static readonly Font Number = new(NumberSemiLightFamily, 22F);
    public static readonly Font NumberSmall = new(NumberSemiLightFamily, 15F);
    /// <summary>导航 / 品牌字：数字字体常规体。</summary>
    public static readonly Font Brand = new(NumberFamily, 13F, FontStyle.Bold);
    public static readonly Font Nav = new(Family, 10F);
    /// <summary>卡片标题（问题卡 / 失败项卡）：11pt 常规体。</summary>
    public static readonly Font CardTitle = new(Family, 11F);
    /// <summary>状态栏主数字（今日良率）：细体 44pt。</summary>
    public static readonly Font RailYield = new(NumberLightFamily, 44F);
    /// <summary>报告窗结论（PASS / FAIL）：细体 36pt。</summary>
    public static readonly Font Verdict = new(NumberLightFamily, 36F);
    public static readonly Font Mono = new("Consolas", 9F);

    public const int TopBarHeight = 52;
    public const int StatusBarHeight = 26;
    public const int Gap = 12;

    /// <summary>候选字体按顺序取第一个已安装的；都没有返回最后一个（GDI 会替换成默认字体，不抛）。</summary>
    public static string PickFamily(params string[] candidates)
    {
        try
        {
            var installed = new HashSet<string>(
                new System.Drawing.Text.InstalledFontCollection().Families.Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
                if (installed.Contains(c)) return c;
        }
        catch { }
        return candidates[^1];
    }

    /// <summary>白面板 + 细分隔线（不再有彩色竖条 / 粗描边）。hover 时描边加深一级。</summary>
    public static void DrawCard(Graphics g, Rectangle r, Color? accent = null, bool hover = false)
    {
        if (r.Width <= 2 || r.Height <= 2) return;
        // 描边要像素对齐（关抗锯齿），画完恢复调用方的设置——否则后面的圆点 / 折线全变锯齿
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.Default;
        var rect = new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1);
        using (var b = new SolidBrush(Surface)) g.FillRectangle(b, rect);
        using (var p = new Pen(hover ? BorderHi : Border)) g.DrawRectangle(p, rect);
        g.SmoothingMode = old;
    }

    /// <summary>状态小圆点 + 文字。文字统一用次级灰，只有圆点带语义色——一排状态不再五颜六色。</summary>
    public static int DrawChip(Graphics g, Point at, string text, Color color, Font? font = null)
    {
        font ??= Small;
        var w = TextRenderer.MeasureText(text, font).Width + 22;
        var r = new Rectangle(at.X, at.Y, w, 22);
        var oldMode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var dot = new SolidBrush(color))
            g.FillEllipse(dot, r.X + 3, r.Y + 8, 6, 6);
        g.SmoothingMode = oldMode;
        TextRenderer.DrawText(g, text, font,
            new Rectangle(r.X + 15, r.Y, r.Width - 17, r.Height), TextSub,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        return w;
    }

    /// <summary>区块标题：常规体 + 右侧灰色提示，左对齐在 x。</summary>
    public static void DrawHeading(Graphics g, string title, string? hint, Rectangle area)
    {
        TextRenderer.DrawText(g, title, SectionTitle, area, TextMain,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (string.IsNullOrEmpty(hint)) return;
        TextRenderer.DrawText(g, hint, Small, area, TextFaint,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    public const string PrimaryTag = "primary";

    /// <summary>窗体统一 DPI 基准（各 Form 构造函数里调一次）。
    /// 不设的话 AutoScaleMode 默认 Inherit → 非 100% 缩放下行高不足、文字被截断；96dpi 基准在 100% 缩放下缩放系数为 1，机台零视觉变化。</summary>
    public static void ApplyDpi(Form f)
    {
        f.AutoScaleDimensions = new SizeF(96F, 96F);
        f.AutoScaleMode = AutoScaleMode.Dpi;
    }

    /// <summary>主操作/高亮态按钮上色。`FlatStyle.System` 下 `BackColor` 被系统主题吞掉（primary 与普通按钮长得一样），
    /// 必须切 Flat + 关掉 `UseVisualStyleBackColor` 才生效；`Tag=PrimaryTag` 标记"自管底色"，让 `Apply` 不把它改回 System。</summary>
    public static void SetButtonPrimary(Button b, bool primary, int width = -1)
    {
        b.Tag = PrimaryTag;
        b.FlatStyle = FlatStyle.Flat;
        b.UseVisualStyleBackColor = false;
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = BorderHi;
        b.FlatAppearance.MouseOverBackColor = primary ? PrimaryHover : SurfaceHi;
        b.FlatAppearance.MouseDownBackColor = primary ? PrimaryHover : BorderHi;
        b.BackColor = primary ? PrimaryDim : Surface;
        b.ForeColor = primary ? Color.White : TextMain;
        b.Cursor = Cursors.Hand;
        if (width > 0) b.Width = width;
    }

    /// <summary>主按钮悬停 / 按下：主蓝加深一级。</summary>
    public static Color PrimaryHover => Color.FromArgb(52, 89, 189);

    /// <summary>普通按钮：白底细边扁平（不用系统原生的灰渐变 / Win11 圆角，各机台系统版本外观一致）。</summary>
    public static Button MakeButton(string text, int width = 88, bool primary = false)
    {
        var b = new Button
        {
            Text = text, Width = width, Height = 30,
            Font = Body, Cursor = Cursors.Hand, Margin = new Padding(0, 3, 6, 3),
            BackColor = primary ? PrimaryDim : Surface,
            ForeColor = primary ? Color.White : TextMain,
        };
        if (primary) SetButtonPrimary(b, true);
        else StyleFlatButton(b);
        return b;
    }

    /// <summary>普通扁平按钮外观（不打 PrimaryTag，Apply 仍可按需改色）。</summary>
    public static void StyleFlatButton(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.UseVisualStyleBackColor = false;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = BorderHi;
        b.FlatAppearance.MouseOverBackColor = SurfaceHi;
        b.FlatAppearance.MouseDownBackColor = BorderHi;
        if (IsDefaultish(b.BackColor)) b.BackColor = Surface;
        if (IsDefaultish(b.ForeColor)) b.ForeColor = TextMain;
    }

    public const string SkipTag = "no-theme";

    public static void Apply(Control root, bool isPageRoot = true)
    {
        if (root == null || IsSkipped(root)) return;

        switch (root)
        {
            case Form f when isPageRoot:
                f.BackColor = Bg;
                f.ForeColor = TextMain;
                f.Font = Body;
                break;
            case GroupBox gb:
                gb.BackColor = Surface;
                gb.ForeColor = TextMain;
                break;
            case Button b:
                StyleButton(b);
                // UI-9：无障碍名（读屏/辅助技术），缺省用按钮文本
                if (string.IsNullOrEmpty(b.AccessibleName)) b.AccessibleName = b.Text;
                break;
            case TextBox tb:
                tb.BorderStyle = BorderStyle.FixedSingle;
                if (!tb.ReadOnly) tb.BackColor = Surface;
                tb.ForeColor = TextMain;
                if (string.IsNullOrEmpty(tb.AccessibleName)) tb.AccessibleName = tb.PlaceholderText;
                break;
            case ComboBox cb:
                cb.FlatStyle = FlatStyle.System;
                cb.BackColor = Surface;
                cb.ForeColor = TextMain;
                break;
            case CheckBox or RadioButton:
                root.ForeColor = TextMain;
                root.BackColor = Color.Transparent;
                break;
            case Label lb:
                if (IsDefaultish(lb.ForeColor)) lb.ForeColor = TextMain;
                lb.BackColor = Color.Transparent;
                lb.AutoEllipsis = true;   // UI-10：截断处给"…"，而不是硬切
                if (string.IsNullOrEmpty(lb.AccessibleName)) lb.AccessibleName = lb.Text;
                break;
            case ListView lv:
                lv.BorderStyle = BorderStyle.FixedSingle;
                lv.BackColor = Surface;
                lv.ForeColor = TextMain;
                break;
            case DataGridView dg:
                StyleGrid(dg);
                break;
            case Panel p:
                if (IsDefaultish(p.BackColor)) p.BackColor = isPageRoot ? Bg : Surface;
                break;
            case TabControl or TabPage:
                root.BackColor = Surface;
                root.ForeColor = TextMain;
                break;
        }

        foreach (Control c in root.Controls) Apply(c, isPageRoot: false);
    }

    private static void StyleButton(Button b)
    {
        b.Cursor = Cursors.Hand;
        // 自管底色的按钮（primary / 状态高亮 / 语义色）保留自己的底色，只补扁平外观
        bool selfPainted = (b.Tag as string) == PrimaryTag || !IsDefaultish(b.BackColor);
        if (!selfPainted)
        {
            StyleFlatButton(b);
            return;
        }
        b.FlatStyle = FlatStyle.Flat;
        b.UseVisualStyleBackColor = false;
        if ((b.Tag as string) != PrimaryTag)
        {
            b.FlatAppearance.BorderColor = BorderHi;
            b.FlatAppearance.BorderSize = 1;
        }
    }

    /// <summary>表格：无外框、只留横线、表头白底灰字常规体、行高放宽到 30。</summary>
    private static void StyleGrid(DataGridView dg)
    {
        dg.BorderStyle = BorderStyle.None;
        dg.BackgroundColor = Surface;
        dg.GridColor = Border;
        dg.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        dg.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        dg.EnableHeadersVisualStyles = false;
        dg.ColumnHeadersDefaultCellStyle.BackColor = GridHeaderBg;
        dg.ColumnHeadersDefaultCellStyle.ForeColor = TextFaint;
        dg.ColumnHeadersDefaultCellStyle.Font = Small;
        dg.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        dg.ColumnHeadersDefaultCellStyle.SelectionBackColor = GridHeaderBg;
        dg.ColumnHeadersDefaultCellStyle.SelectionForeColor = TextFaint;
        if (dg.ColumnHeadersHeightSizeMode != DataGridViewColumnHeadersHeightSizeMode.AutoSize)
            dg.ColumnHeadersHeight = Math.Max(dg.ColumnHeadersHeight, 32);
        dg.RowTemplate.Height = Math.Max(dg.RowTemplate.Height, 30);
        dg.DefaultCellStyle.BackColor = Surface;
        dg.DefaultCellStyle.ForeColor = TextMain;
        dg.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        dg.DefaultCellStyle.SelectionBackColor = GridSelection;
        dg.DefaultCellStyle.SelectionForeColor = TextMain;
        dg.AlternatingRowsDefaultCellStyle.BackColor = AltRowA;
        dg.RowHeadersDefaultCellStyle.BackColor = GridHeaderBg;
        dg.RowHeadersDefaultCellStyle.ForeColor = TextFaint;
        dg.RowHeadersDefaultCellStyle.SelectionBackColor = GridSelection;
        EnableGridDoubleBuffer(dg);
    }

    /// <summary>WinForms 的 DoubleBuffered 是 protected，只能反射开；公开属性不够。</summary>
    private static void EnableGridDoubleBuffer(DataGridView dg)
    {
        typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(dg, true);
    }

    private static bool IsSkipped(Control c) =>
        (c.Tag as string) == SkipTag
        || c is KpiCard or ChipBar or SectionPanel or ToolHost
        || c is BoardCardBase or MaintenanceBoard
        || c is RichTextBox
        || c is ProgressBar
        || c.GetType().Name == "WaveformPanel";

    private static bool IsDefaultish(Color c) =>
        c == SystemColors.Control || c == SystemColors.ControlText ||
        c == SystemColors.Window || c == SystemColors.WindowText ||
        c == Color.Empty || c == Color.Transparent ||
        c == Color.Black || c == Color.White ||
        c.ToArgb() == Bg.ToArgb() || c.ToArgb() == Surface.ToArgb();

    // ── D11：Font 单一缓存入口 ──
    // Control.Font 不释放被赋值的 Font：构造路径每次 new Font(...) 都泄漏一个 HFONT
    // （卡片预览每次打开 8 个、 RichTextBox 每次追加 1 个，长期不重启的机台会耗尽 GDI 句柄）。
    // 所有「赋给控件/窗体」的 Font 一律走 CachedFont/BoldOf，按 (family,size,style) 去重共享；
    // Paint 路径内 using 的临时 Font 不在此列（保持即用即弃）。
    private static readonly Dictionary<(string Family, float Size, FontStyle Style), Font> _fontCache = new();

    public static Font CachedFont(string family, float size, FontStyle style = FontStyle.Regular)
    {
        lock (_fontCache)
        {
            var key = (family, size, style);
            if (!_fontCache.TryGetValue(key, out var f))
                _fontCache[key] = f = new Font(family, size, style);
            return f;
        }
    }

    /// <summary>派生加粗字体（等价 new Font(baseFont, FontStyle.Bold)），同样走缓存不泄漏。</summary>
    public static Font BoldOf(Font baseFont) =>
        CachedFont(baseFont.FontFamily.Name, baseFont.Size, FontStyle.Bold);

    /// <summary>工具条 / 状态条统一外观：白底、底部一条细线、细竖分隔、悬停浅灰底（替代系统渐变 + 粗边框）。</summary>
    public static void StyleStrip(ToolStrip strip, bool topLine = false)
    {
        strip.RenderMode = ToolStripRenderMode.Professional;
        strip.Renderer = new FlatStripRenderer(topLine);
        strip.BackColor = Surface;
        strip.ForeColor = TextMain;
        strip.GripStyle = ToolStripGripStyle.Hidden;
        strip.Padding = topLine ? new Padding(16, 2, 16, 2) : new Padding(12, 6, 12, 6);
        foreach (ToolStripItem it in strip.Items)
        {
            it.ForeColor = it is ToolStripLabel ? TextFaint : TextMain;
            it.Margin = new Padding(2, 0, 2, 0);
            if (it is ToolStripButton b) b.Padding = new Padding(8, 4, 8, 4);
        }
    }

    public sealed class FlatStripRenderer : ToolStripProfessionalRenderer
    {
        private readonly bool _topLine;
        public FlatStripRenderer(bool topLine) : base(new FlatColors()) { _topLine = topLine; RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(Surface);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var p = new Pen(Border);
            var r = e.AffectedBounds;
            if (_topLine) e.Graphics.DrawLine(p, r.Left, r.Top, r.Right, r.Top);
            else e.Graphics.DrawLine(p, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var p = new Pen(Border);
            int x = e.Item.Width / 2;
            e.Graphics.DrawLine(p, x, 6, x, e.Item.Height - 6);
        }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected && !e.Item.Pressed) return;
            using var b = new SolidBrush(e.Item.Pressed ? BorderHi : SurfaceHi);
            e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled) e.TextColor = BorderHi;
            base.OnRenderItemText(e);
        }
    }

    private sealed class FlatColors : ProfessionalColorTable
    {
        public override Color ToolStripBorder => Border;
        public override Color ButtonSelectedBorder => SurfaceHi;
        public override Color ButtonSelectedHighlight => SurfaceHi;
        public override Color ButtonPressedHighlight => BorderHi;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => SurfaceHi;
        public override Color ToolStripDropDownBackground => Surface;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color StatusStripGradientBegin => Surface;
        public override Color StatusStripGradientEnd => Surface;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Surface;
    }
}
