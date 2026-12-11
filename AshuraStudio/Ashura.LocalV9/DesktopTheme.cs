using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

namespace Ashura.LocalV9;

internal static class DesktopTheme
{
    // Obsidian Tech Palette
    public static readonly Color BgCanvas = Color.FromArgb(7, 11, 20);       // #070B14
    public static readonly Color BgHeader = Color.FromArgb(11, 17, 30);      // #0B111E
    public static readonly Color BgCard = Color.FromArgb(15, 23, 42);        // #0F172A
    public static readonly Color BgCardElev = Color.FromArgb(20, 30, 52);    // #141E34
    public static readonly Color BgCardHover = Color.FromArgb(24, 37, 64);   // #182540
    public static readonly Color BgTerminal = Color.FromArgb(5, 8, 16);      // #050810

    public static readonly Color BorderSubtle = Color.FromArgb(30, 44, 71);  // #1E2C47
    public static readonly Color BorderBright = Color.FromArgb(56, 82, 126); // #38527E

    public static readonly Color Cyan = Color.FromArgb(56, 232, 255);        // #38E8FF
    public static readonly Color Sky = Color.FromArgb(14, 165, 233);         // #0EA5E9
    public static readonly Color Violet = Color.FromArgb(139, 92, 246);      // #8B5CF6
    public static readonly Color Indigo = Color.FromArgb(129, 140, 248);     // #818CF8
    public static readonly Color Emerald = Color.FromArgb(52, 211, 153);     // #34D399
    public static readonly Color EmeraldDark = Color.FromArgb(16, 185, 129); // #10B981
    public static readonly Color Amber = Color.FromArgb(251, 191, 36);       // #FBBF24
    public static readonly Color Rose = Color.FromArgb(251, 113, 133);       // #FB7185

    public static readonly Color TextPrimary = Color.FromArgb(241, 245, 249); // #F1F5F9
    public static readonly Color TextSecondary = Color.FromArgb(148, 163, 184); // #94A3B8
    public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);   // #64748B
    public static readonly Color TextOnAccent = Color.FromArgb(5, 10, 20);

    public static Font UiFont(float size, FontStyle style = FontStyle.Regular) =>
        new("Microsoft YaHei UI", size, style, GraphicsUnit.Point);

    public static Font MonoFont(float size, FontStyle style = FontStyle.Regular) =>
        new("Consolas", size, style, GraphicsUnit.Point);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkTitleBar(Form form)
    {
        try
        {
            int dark = 1;
            if (DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));

            // COLORREF is 0x00BBGGRR
            int captionColor = (BgHeader.B << 16) | (BgHeader.G << 8) | BgHeader.R;
            DwmSetWindowAttribute(form.Handle, 35, ref captionColor, sizeof(int));

            int borderColor = (BorderSubtle.B << 16) | (BorderSubtle.G << 8) | BorderSubtle.R;
            DwmSetWindowAttribute(form.Handle, 34, ref borderColor, sizeof(int));
        }
        catch { }
    }

    public static void ConfigureQuality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    }

    public static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRoundedRect(Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = RoundedRect(rect, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRect(Graphics g, Pen pen, RectangleF rect, float radius)
    {
        using var path = RoundedRect(rect, radius);
        g.DrawPath(pen, path);
    }

    public static void DrawAshuraEmblem(Graphics g, RectangleF rect)
    {
        using var grad = new LinearGradientBrush(rect, Cyan, Violet, 45f);
        FillRoundedRect(g, grad, rect, rect.Height * 0.28f);

        using var innerShade = new SolidBrush(Color.FromArgb(46, 5, 10, 22));
        var inner = RectangleF.Inflate(rect, -2f, -2f);
        FillRoundedRect(g, innerShade, inner, inner.Height * 0.24f);

        // Crisp geometric 'A' vector glyph
        float cx = rect.X + rect.Width * 0.5f;
        float top = rect.Y + rect.Height * 0.23f;
        float bot = rect.Bottom - rect.Height * 0.24f;
        float halfW = rect.Width * 0.24f;
        float barY = rect.Y + rect.Height * 0.61f;

        using var pen = new Pen(TextOnAccent, Math.Max(2.2f, rect.Width * 0.085f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(pen, [
            new PointF(cx - halfW, bot),
            new PointF(cx, top),
            new PointF(cx + halfW, bot)
        ]);
        g.DrawLine(pen, cx - halfW * 0.56f, barY, cx + halfW * 0.56f, barY);
    }

    public static void DrawPillBadge(Graphics g, string text, Font font, float x, float y, Color accent, bool withDot = false)
    {
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        Size textSz = TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), flags);
        float dotW = withDot ? 11f : 0f;
        float padX = 9f;
        float h = Math.Max(22f, textSz.Height + 7f);
        float w = textSz.Width + padX * 2f + dotW;
        var rect = new RectangleF(x, y, w, h);

        using var bg = new SolidBrush(Color.FromArgb(26, accent));
        using var border = new Pen(Color.FromArgb(95, accent), 1f);
        FillRoundedRect(g, bg, rect, h * 0.5f);
        DrawRoundedRect(g, border, rect, h * 0.5f);

        float textX = x + padX;
        if (withDot)
        {
            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, x + padX, y + (h - 6f) * 0.5f, 6f, 6f);
            textX += dotW;
        }
        TextRenderer.DrawText(g, text, font,
            new Rectangle((int)Math.Round(textX), (int)Math.Round(y + (h - textSz.Height) * 0.5f), textSz.Width + 4, textSz.Height + 2),
            accent, flags);
    }

    public static float MeasurePillWidth(Graphics g, string text, Font font, bool withDot = false)
    {
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        Size textSz = TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), flags);
        return textSz.Width + 18f + (withDot ? 11f : 0f);
    }

    public static void DrawCheckmark(Graphics g, RectangleF circle, Color color)
    {
        float x = circle.X, y = circle.Y, w = circle.Width, h = circle.Height;
        using var pen = new Pen(color, Math.Max(1.8f, w * 0.11f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(pen, [
            new PointF(x + w * 0.27f, y + h * 0.52f),
            new PointF(x + w * 0.44f, y + h * 0.69f),
            new PointF(x + w * 0.74f, y + h * 0.34f)
        ]);
    }
}

internal enum ModernButtonStyle
{
    PrimaryGradient,
    SuccessGradient,
    Glass,
    Ghost
}

internal sealed class ModernButton : Control
{
    private bool _hovered;
    private bool _pressed;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ModernButtonStyle Style { get; set; } = ModernButtonStyle.Glass;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float CornerRadius { get; set; } = 9f;

    public ModernButton(string text, ModernButtonStyle style = ModernButtonStyle.Glass)
    {
        Text = text;
        Style = style;
        Font = DesktopTheme.UiFont(9.5f, FontStyle.Bold);
        Cursor = Cursors.Hand;
        Size = new Size(132, 36);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DesktopTheme.ConfigureQuality(g);
        var rect = new RectangleF(1f, 1f, Width - 2.5f, Height - 2.5f);
        float r = Math.Min(CornerRadius, rect.Height * 0.5f);

        Color textColor;
        if (!Enabled)
        {
            using var bg = new SolidBrush(Color.FromArgb(18, 26, 44));
            using var pen = new Pen(Color.FromArgb(26, 38, 62), 1f);
            DesktopTheme.FillRoundedRect(g, bg, rect, r);
            DesktopTheme.DrawRoundedRect(g, pen, rect, r);
            textColor = DesktopTheme.TextMuted;
        }
        else if (Style == ModernButtonStyle.PrimaryGradient)
        {
            var c1 = _pressed ? DesktopTheme.Sky : (_hovered ? Color.FromArgb(96, 240, 255) : DesktopTheme.Cyan);
            var c2 = _pressed ? Color.FromArgb(109, 68, 214) : (_hovered ? Color.FromArgb(156, 114, 252) : DesktopTheme.Violet);
            using var grad = new LinearGradientBrush(rect, c1, c2, 18f);
            DesktopTheme.FillRoundedRect(g, grad, rect, r);
            if (_hovered)
            {
                using var hi = new Pen(Color.FromArgb(110, 255, 255, 255), 1f);
                DesktopTheme.DrawRoundedRect(g, hi, rect, r);
            }
            textColor = DesktopTheme.TextOnAccent;
        }
        else if (Style == ModernButtonStyle.SuccessGradient)
        {
            var c1 = _pressed ? DesktopTheme.EmeraldDark : (_hovered ? Color.FromArgb(84, 228, 174) : DesktopTheme.Emerald);
            var c2 = _pressed ? Color.FromArgb(8, 145, 178) : (_hovered ? Color.FromArgb(40, 210, 232) : Color.FromArgb(6, 182, 212));
            using var grad = new LinearGradientBrush(rect, c1, c2, 18f);
            DesktopTheme.FillRoundedRect(g, grad, rect, r);
            textColor = DesktopTheme.TextOnAccent;
        }
        else if (Style == ModernButtonStyle.Glass)
        {
            var fill = _pressed ? Color.FromArgb(28, 42, 72) : (_hovered ? Color.FromArgb(26, 39, 68) : Color.FromArgb(18, 28, 49));
            var border = _hovered ? Color.FromArgb(130, DesktopTheme.Cyan) : DesktopTheme.BorderSubtle;
            using var bg = new SolidBrush(fill);
            using var pen = new Pen(border, 1f);
            DesktopTheme.FillRoundedRect(g, bg, rect, r);
            DesktopTheme.DrawRoundedRect(g, pen, rect, r);
            textColor = DesktopTheme.TextPrimary;
        }
        else // Ghost
        {
            if (_hovered || _pressed)
            {
                using var bg = new SolidBrush(_pressed ? Color.FromArgb(30, 44, 74) : Color.FromArgb(22, 33, 56));
                DesktopTheme.FillRoundedRect(g, bg, rect, r);
            }
            textColor = _hovered ? DesktopTheme.Cyan : DesktopTheme.TextSecondary;
        }

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

internal sealed class ModernToggle : Control
{
    private bool _checked;
    private bool _hovered;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? CheckedChanged;

    public ModernToggle(string label, bool initial = false)
    {
        Text = label;
        _checked = initial;
        Font = DesktopTheme.UiFont(9f);
        Cursor = Cursors.Hand;
        Size = new Size(156, 30);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnClick(EventArgs e) { if (Enabled) Checked = !Checked; base.OnClick(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DesktopTheme.ConfigureQuality(g);

        float trackW = 34f, trackH = 18f;
        float trackY = (Height - trackH) * 0.5f;
        var trackRect = new RectangleF(2f, trackY, trackW, trackH);

        if (_checked)
        {
            using var grad = new LinearGradientBrush(trackRect, DesktopTheme.Cyan, DesktopTheme.Violet, 0f);
            DesktopTheme.FillRoundedRect(g, grad, trackRect, trackH * 0.5f);
        }
        else
        {
            using var bg = new SolidBrush(_hovered ? Color.FromArgb(35, 50, 82) : Color.FromArgb(24, 35, 58));
            using var pen = new Pen(_hovered ? DesktopTheme.BorderBright : DesktopTheme.BorderSubtle, 1f);
            DesktopTheme.FillRoundedRect(g, bg, trackRect, trackH * 0.5f);
            DesktopTheme.DrawRoundedRect(g, pen, trackRect, trackH * 0.5f);
        }

        float thumbD = 12f;
        float thumbX = _checked ? (trackRect.Right - thumbD - 3f) : (trackRect.X + 3f);
        float thumbY = trackRect.Y + (trackH - thumbD) * 0.5f;
        using var thumbBrush = new SolidBrush(_checked ? Color.White : Color.FromArgb(165, 180, 204));
        g.FillEllipse(thumbBrush, thumbX, thumbY, thumbD, thumbD);

        Color labelColor = !Enabled ? DesktopTheme.TextMuted : (_checked || _hovered ? DesktopTheme.TextPrimary : DesktopTheme.TextSecondary);
        TextRenderer.DrawText(g, Text, Font,
            new Rectangle((int)(trackRect.Right + 8), 0, Width - (int)(trackRect.Right + 10), Height),
            labelColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class AuditReportDialog : Form
{
    public AuditReportDialog(string packageName, ConversionResult result)
    {
        Text = $"审计报告 · {packageName}";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 560);
        MinimumSize = new Size(640, 460);
        BackColor = DesktopTheme.BgCanvas;
        ForeColor = DesktopTheme.TextPrimary;
        Font = DesktopTheme.UiFont(9.5f);
        HandleCreated += (_, _) => DesktopTheme.ApplyDarkTitleBar(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(20, 16, 20, 16),
            BackColor = DesktopTheme.BgCanvas
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 114));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

        // Title block
        var header = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        var titleLbl = new Label
        {
            Text = packageName,
            Font = DesktopTheme.UiFont(13f, FontStyle.Bold),
            ForeColor = DesktopTheme.TextPrimary,
            Dock = DockStyle.Top,
            Height = 28,
            AutoEllipsis = true
        };
        var subLbl = new Label
        {
            Text = $"Unity {result.UnityVersion}   ·   耗时 {result.Elapsed:mm\\:ss\\.f}   ·   {result.Directory}",
            Font = DesktopTheme.MonoFont(8.5f),
            ForeColor = DesktopTheme.TextSecondary,
            Dock = DockStyle.Fill,
            AutoEllipsis = true
        };
        header.Controls.Add(subLbl);
        header.Controls.Add(titleLbl);
        root.Controls.Add(header, 0, 0);

        // Metric summary cards panel
        var metrics = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        metrics.Paint += (_, e) =>
        {
            var g = e.Graphics;
            DesktopTheme.ConfigureQuality(g);
            var cards = new (string Label, string Value, string Sub, Color Accent)[]
            {
                ("工程资产", $"{result.TotalScripts} 脚本", $"{result.TotalScenes} 场景 · {result.TotalPrefabs} 预制体", DesktopTheme.Cyan),
                ("Shader 重构", $"{result.TotalShaders} 个", $"双管线 {result.ReconstructedShaders} · 裸 Dummy {result.BareDummyShaders}", DesktopTheme.Violet),
                ("脚本成员", $"{result.Audit.Members:N0}", $"语法错 {result.Audit.FilesWithSyntaxErrors} · 空体 {result.Audit.Empty}", DesktopTheme.Emerald),
                ("未解析标记", $"{result.Audit.Marked}", $"ref按值错 {result.Audit.ByValueReturnInRefMembers.Count} · 仅抛异常 {result.Audit.ThrowOnly}", result.Audit.Marked == 0 ? DesktopTheme.Emerald : DesktopTheme.Amber)
            };
            float gap = 10f;
            float cardW = (metrics.Width - gap * (cards.Length - 1)) / cards.Length;
            float cardH = metrics.Height - 12f;
            using var labelFont = DesktopTheme.UiFont(8.5f);
            using var valueFont = DesktopTheme.UiFont(14f, FontStyle.Bold);
            using var subFont = DesktopTheme.UiFont(8f);
            for (int i = 0; i < cards.Length; i++)
            {
                var c = cards[i];
                var r = new RectangleF(i * (cardW + gap), 4f, cardW, cardH);
                using var bg = new SolidBrush(DesktopTheme.BgCard);
                using var border = new Pen(Color.FromArgb(65, c.Accent), 1f);
                DesktopTheme.FillRoundedRect(g, bg, r, 10f);
                DesktopTheme.DrawRoundedRect(g, border, r, 10f);

                TextRenderer.DrawText(g, c.Label, labelFont, new Rectangle((int)r.X + 12, (int)r.Y + 10, (int)r.Width - 20, 20), DesktopTheme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, c.Value, valueFont, new Rectangle((int)r.X + 12, (int)r.Y + 32, (int)r.Width - 20, 30), c.Accent, TextFormatFlags.Left | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, c.Sub, subFont, new Rectangle((int)r.X + 12, (int)r.Y + 68, (int)r.Width - 20, 20), DesktopTheme.TextMuted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        };
        root.Controls.Add(metrics, 0, 1);

        // JSON & diagnostics viewer
        string json = JsonSerializer.Serialize(result.Audit, new JsonSerializerOptions { WriteIndented = true });
        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = DesktopTheme.BgTerminal,
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = DesktopTheme.MonoFont(9f),
            Text = json
        };
        root.Controls.Add(box, 0, 2);

        // Footer actions
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0),
            BackColor = Color.Transparent
        };
        var closeBtn = new ModernButton("关闭", ModernButtonStyle.Glass) { Size = new Size(92, 34) };
        closeBtn.Click += (_, _) => Close();
        var copyBtn = new ModernButton("复制 JSON 报告", ModernButtonStyle.PrimaryGradient) { Size = new Size(146, 34) };
        copyBtn.Click += (_, _) =>
        {
            try { Clipboard.SetText(json); copyBtn.Text = "已复制 ✓"; } catch { }
        };
        footer.Controls.Add(closeBtn);
        footer.Controls.Add(copyBtn);
        root.Controls.Add(footer, 0, 3);

        Controls.Add(root);
    }
}
