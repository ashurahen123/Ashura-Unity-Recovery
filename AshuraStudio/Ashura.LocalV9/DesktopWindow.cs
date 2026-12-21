using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Ashura.LocalV9;

internal sealed record GuiConversionOptions(string? OutputParentDirectory, bool MakeZip, bool StripSdks);

internal sealed class DesktopWindow : Form
{
    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] list, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    private static bool OwnConsole() => GetConsoleProcessList(new uint[2], 2) == 1;

    public static bool Requested(string[] args) =>
        args.Any(a => a.Equals("--gui", StringComparison.OrdinalIgnoreCase)) ||
        (!Console.IsInputRedirected && args.All(a => !a.StartsWith('-')) &&
         (args.Length == 0 || OwnConsole()));

    internal static void Run(
        List<string> paths,
        Func<string, GuiConversionOptions, Action<string>, Action<string>, ConversionResult> convert)
    {
        if (OwnConsole()) FreeConsole();
        var thread = new Thread(() =>
        {
            ApplicationConfiguration.Initialize();
            using var window = new DesktopWindow(convert);
            if (paths.Count > 0) window.Shown += async (_, _) => await window.ConvertFiles(paths.ToArray());
            Application.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private sealed record HistoryEntry(
        string FileName,
        bool Success,
        string? OutputDirectory,
        string? ZipPath,
        string UnityVersion,
        TimeSpan Elapsed,
        string MetricsLine,
        string StatusDetail,
        ConversionResult? Result);

    private readonly Func<string, GuiConversionOptions, Action<string>, Action<string>, ConversionResult> _convert;
    private readonly List<HistoryEntry> _entries = new();
    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 36 };
    private readonly Stopwatch _clock = new();
    private readonly string _versionText;

    // UI Controls
    private readonly Panel _headerPanel;
    private readonly DropZonePanel _dropZone;
    private readonly PipelinePanel _pipelinePanel;
    private readonly Panel _logDrawerPanel;
    private readonly TextBox _logBox;
    private readonly Panel _historyHeaderPanel;
    private readonly HistoryListPanel _historyList;

    private readonly ModernButton _selectBtn;
    private readonly ModernButton _outputDirBtn;
    private readonly ModernButton _clearOutBtn;
    private readonly ModernToggle _zipToggle;
    private readonly ModernToggle _stripToggle;
    private readonly ModernButton _logToggleBtn;
    private readonly ModernButton _openBtn;
    private readonly ModernButton _auditBtn;
    private readonly ModernButton _copyPathBtn;
    private readonly ModernButton _repoBtn;

    // Live State
    private string? _customOutputDir;
    private string _lastStage = "";
    private string _lastAsset = "";
    private bool _busy;
    private bool _logExpanded;
    private int _selectedIndex = -1;
    private float _shimmerPhase;
    private float _pulsePhase;

    private DesktopWindow(Func<string, GuiConversionOptions, Action<string>, Action<string>, ConversionResult> convert)
    {
        _convert = convert;
        _versionText = "v" + (Assembly.GetExecutingAssembly().GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}" : "9.1.9");

        Text = "Ashura Unity Recovery · 本地离线工程重建";
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        Font = DesktopTheme.UiFont(9.5f);
        BackColor = DesktopTheme.BgCanvas;
        ForeColor = DesktopTheme.TextPrimary;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(940, 690);
        MinimumSize = new Size(820, 610);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        HandleCreated += (_, _) => DesktopTheme.ApplyDarkTitleBar(this);

        // 1. Header Bar
        _headerPanel = new DoubleBufferedPanel
        {
            Dock = DockStyle.Top,
            Height = 64,
            BackColor = DesktopTheme.BgHeader
        };
        _repoBtn = new ModernButton("GitHub ↗", ModernButtonStyle.Ghost)
        {
            Size = new Size(88, 30),
            Font = DesktopTheme.UiFont(8.5f, FontStyle.Bold),
            CornerRadius = 7f
        };
        _repoBtn.Click += (_, _) => OpenUrl("https://github.com/ashurahen123/Ashura-Unity-Recovery");
        _headerPanel.Controls.Add(_repoBtn);
        _headerPanel.Resize += (_, _) => LayoutHeaderControls();
        _headerPanel.Paint += PaintHeader;

        // 2. Main Body Container
        var body = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22, 16, 22, 18),
            BackColor = DesktopTheme.BgCanvas
        };

        // 2a. Hero Drop Zone Card + Integrated Options Deck
        _selectBtn = new ModernButton("选择安装包", ModernButtonStyle.PrimaryGradient)
        {
            Size = new Size(134, 36),
            Font = DesktopTheme.UiFont(9.5f, FontStyle.Bold)
        };
        _outputDirBtn = new ModernButton("输出：安装包同级目录", ModernButtonStyle.Glass)
        {
            Size = new Size(188, 36),
            Font = DesktopTheme.UiFont(8.8f)
        };
        _clearOutBtn = new ModernButton("×", ModernButtonStyle.Ghost)
        {
            Size = new Size(28, 30),
            Font = DesktopTheme.UiFont(10f, FontStyle.Bold),
            Visible = false
        };
        _zipToggle = new ModernToggle("同时打包 ZIP", false) { Size = new Size(132, 30) };
        _stripToggle = new ModernToggle("剥离外围 SDK", false) { Size = new Size(138, 30) };

        _dropZone = new DropZonePanel
        {
            Dock = DockStyle.Top,
            Height = 192
        };
        _dropZone.Controls.AddRange([_selectBtn, _outputDirBtn, _clearOutBtn, _zipToggle, _stripToggle]);
        _dropZone.Resize += (_, _) => LayoutDropZoneControls();
        _dropZone.DropAreaClicked += async (_, _) => await BrowseAndConvert();
        _dropZone.FilesDropped += async (_, files) => await ConvertFiles(files);

        // 2b. Spacer
        var gap1 = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = Color.Transparent };

        // 2c. 5-Stage Pipeline Progress Card
        _logToggleBtn = new ModernButton("实时日志 ▾", ModernButtonStyle.Ghost)
        {
            Size = new Size(88, 26),
            Font = DesktopTheme.UiFont(8.5f),
            CornerRadius = 6f
        };
        _logToggleBtn.Click += (_, _) => ToggleLogDrawer();

        _pipelinePanel = new PipelinePanel
        {
            Dock = DockStyle.Top,
            Height = 130
        };
        _pipelinePanel.Controls.Add(_logToggleBtn);
        _pipelinePanel.Resize += (_, _) =>
        {
            _logToggleBtn.Location = new Point(_pipelinePanel.Width - _logToggleBtn.Width - 14, 12);
        };

        // 2d. Collapsible Telemetry Log Drawer
        _logDrawerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 0,
            Visible = false,
            Padding = new Padding(0, 8, 0, 0),
            BackColor = Color.Transparent
        };
        _logBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = DesktopTheme.BgTerminal,
            ForeColor = Color.FromArgb(170, 212, 232),
            Font = DesktopTheme.MonoFont(8.5f)
        };
        _logDrawerPanel.Controls.Add(_logBox);

        // 2e. History Header Row
        _historyHeaderPanel = new DoubleBufferedPanel
        {
            Dock = DockStyle.Top,
            Height = 46,
            BackColor = Color.Transparent
        };
        _openBtn = new ModernButton("打开工程目录", ModernButtonStyle.SuccessGradient)
        {
            Size = new Size(124, 32),
            Font = DesktopTheme.UiFont(9f, FontStyle.Bold),
            Enabled = false
        };
        _auditBtn = new ModernButton("审计报告", ModernButtonStyle.Glass)
        {
            Size = new Size(92, 32),
            Font = DesktopTheme.UiFont(8.8f),
            Enabled = false
        };
        _copyPathBtn = new ModernButton("复制路径", ModernButtonStyle.Glass)
        {
            Size = new Size(86, 32),
            Font = DesktopTheme.UiFont(8.8f),
            Enabled = false
        };
        _historyHeaderPanel.Controls.AddRange([_openBtn, _auditBtn, _copyPathBtn]);
        _historyHeaderPanel.Resize += (_, _) => LayoutHistoryHeader();
        _historyHeaderPanel.Paint += PaintHistoryHeader;

        // 2f. History List Card View
        _historyList = new HistoryListPanel
        {
            Dock = DockStyle.Fill
        };
        _historyList.SelectedIndexChanged += (_, idx) =>
        {
            _selectedIndex = idx;
            UpdateHistoryActionButtons();
        };
        _historyList.ItemDoubleClicked += (_, _) => OpenSelectedOutput();

        // Dock order matters (bottom-most Fill added first, then Top items in reverse visual order)
        body.Controls.Add(_historyList);
        body.Controls.Add(_historyHeaderPanel);
        body.Controls.Add(_logDrawerPanel);
        body.Controls.Add(_pipelinePanel);
        body.Controls.Add(gap1);
        body.Controls.Add(_dropZone);

        Controls.Add(body);
        Controls.Add(_headerPanel);

        // Wire Actions
        _selectBtn.Click += async (_, _) => await BrowseAndConvert();
        _outputDirBtn.Click += (_, _) => ChooseOutputDirectory();
        _clearOutBtn.Click += (_, _) =>
        {
            _customOutputDir = null;
            _outputDirBtn.Text = "输出：安装包同级目录";
            _clearOutBtn.Visible = false;
            LayoutDropZoneControls();
        };
        _openBtn.Click += (_, _) => OpenSelectedOutput();
        _auditBtn.Click += (_, _) => ShowSelectedAudit();
        _copyPathBtn.Click += (_, _) => CopySelectedPath();

        // Form-level Drag & Drop fallback
        DragEnter += (_, e) =>
        {
            if (!_busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            {
                e.Effect = DragDropEffects.Copy;
                _dropZone.SetDragActive(true);
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        };
        DragLeave += (_, _) => _dropZone.SetDragActive(false);
        DragDrop += async (_, e) =>
        {
            _dropZone.SetDragActive(false);
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
                await ConvertFiles(files);
        };

        _animTimer.Tick += (_, _) => OnAnimationTick();
        FormClosing += (_, e) =>
        {
            if (!_busy) return;
            e.Cancel = true;
            MessageBox.Show(this, "转换仍在运行中，请等待当前任务完成后再关闭窗口。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        FormClosed += (_, _) => _animTimer.Dispose();

        Shown += (_, _) =>
        {
            LayoutHeaderControls();
            LayoutDropZoneControls();
            LayoutHistoryHeader();
            _pipelinePanel.Invalidate();
            _dropZone.Invalidate();
        };
    }

    private void LayoutHeaderControls()
    {
        _repoBtn.Location = new Point(_headerPanel.Width - _repoBtn.Width - 20, (_headerPanel.Height - _repoBtn.Height) / 2);
    }

    private void LayoutDropZoneControls()
    {
        int y = _dropZone.Height - 48;
        int x = 22;
        _selectBtn.Location = new Point(x, y);
        x += _selectBtn.Width + 10;

        _outputDirBtn.Location = new Point(x, y);
        x += _outputDirBtn.Width + 4;

        if (_clearOutBtn.Visible)
        {
            _clearOutBtn.Location = new Point(x, y + 3);
        }

        // Right-aligned toggles
        int right = _dropZone.Width - 22;
        _stripToggle.Location = new Point(right - _stripToggle.Width, y + 3);
        _zipToggle.Location = new Point(_stripToggle.Left - _zipToggle.Width - 10, y + 3);
    }

    private void LayoutHistoryHeader()
    {
        int y = 10;
        int right = _historyHeaderPanel.Width;
        _openBtn.Location = new Point(right - _openBtn.Width, y);
        _auditBtn.Location = new Point(_openBtn.Left - _auditBtn.Width - 8, y);
        _copyPathBtn.Location = new Point(_auditBtn.Left - _copyPathBtn.Width - 8, y);
    }

    private void PaintHeader(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        DesktopTheme.ConfigureQuality(g);
        var w = _headerPanel.Width;
        var h = _headerPanel.Height;

        using var bg = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, w), Math.Max(1, h)),
            Color.FromArgb(12, 18, 34), Color.FromArgb(9, 14, 26), 0f);
        g.FillRectangle(bg, 0, 0, w, h);

        // Subtle cyan accent line at very top
        using var topGlow = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(1, w), 2),
            Color.FromArgb(0, DesktopTheme.Cyan), Color.FromArgb(170, DesktopTheme.Cyan), 0f);
        g.FillRectangle(topGlow, 0, 0, w / 2, 2);
        using var topGlow2 = new LinearGradientBrush(new Rectangle(w / 2, 0, Math.Max(1, w - w / 2), 2),
            Color.FromArgb(170, DesktopTheme.Violet), Color.FromArgb(0, DesktopTheme.Violet), 0f);
        g.FillRectangle(topGlow2, w / 2, 0, w - w / 2, 2);

        // Bottom hairline
        using var hairline = new Pen(DesktopTheme.BorderSubtle, 1f);
        g.DrawLine(hairline, 0, h - 1, w, h - 1);

        // Emblem
        DesktopTheme.DrawAshuraEmblem(g, new RectangleF(22, 14, 36, 36));

        // Brand title & subtitle
        using var titleFont = DesktopTheme.UiFont(12f, FontStyle.Bold);
        using var subFont = DesktopTheme.UiFont(8.3f);
        TextRenderer.DrawText(g, "ASHURA  UNITY  RECOVERY", titleFont, new Rectangle(68, 12, 300, 22), DesktopTheme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "本地离线 IL2CPP 深度工程重建与语义恢复工作台", subFont, new Rectangle(68, 35, 340, 18), DesktopTheme.TextMuted, TextFormatFlags.Left | TextFormatFlags.NoPadding);

        // Right-side capability pills (left of GitHub button)
        using var pillFont = DesktopTheme.MonoFont(8.3f, FontStyle.Bold);
        float cursor = _repoBtn.Left - 10;

        string p3 = "ARM64 · x64";
        float w3 = DesktopTheme.MeasurePillWidth(g, p3, pillFont);
        cursor -= w3;
        DesktopTheme.DrawPillBadge(g, p3, pillFont, cursor, 21, DesktopTheme.Indigo);

        cursor -= 8;
        float w2 = DesktopTheme.MeasurePillWidth(g, _versionText, pillFont);
        cursor -= w2;
        DesktopTheme.DrawPillBadge(g, _versionText, pillFont, cursor, 21, DesktopTheme.Cyan);

        cursor -= 8;
        string p1 = "100% 本地离线";
        using var cnPillFont = DesktopTheme.UiFont(8.2f, FontStyle.Bold);
        float w1 = DesktopTheme.MeasurePillWidth(g, p1, cnPillFont, withDot: true);
        cursor -= w1;
        DesktopTheme.DrawPillBadge(g, p1, cnPillFont, cursor, 21, DesktopTheme.Emerald, withDot: true);
    }

    private void PaintHistoryHeader(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        DesktopTheme.ConfigureQuality(g);
        using var titleFont = DesktopTheme.UiFont(10.5f, FontStyle.Bold);
        using var countFont = DesktopTheme.UiFont(8.2f, FontStyle.Bold);
        TextRenderer.DrawText(g, "转换记录", titleFont, new Rectangle(2, 14, 90, 24), DesktopTheme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        DesktopTheme.DrawPillBadge(g, $"{_entries.Count} 项", countFont, 88, 13, _entries.Count > 0 ? DesktopTheme.Cyan : DesktopTheme.TextMuted);
    }

    private void ToggleLogDrawer()
    {
        _logExpanded = !_logExpanded;
        _logDrawerPanel.Visible = _logExpanded;
        _logDrawerPanel.Height = _logExpanded ? 128 : 0;
        _logToggleBtn.Text = _logExpanded ? "实时日志 ▴" : "实时日志 ▾";
    }

    private void ChooseOutputDirectory()
    {
        if (_busy) return;
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择工程输出父目录（取消或点 × 恢复默认同级目录）",
            UseDescriptionForTitle = true,
            SelectedPath = _customOutputDir ?? ""
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _customOutputDir = dlg.SelectedPath;
            string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(_customOutputDir));
            if (string.IsNullOrEmpty(leaf)) leaf = _customOutputDir;
            _outputDirBtn.Text = $"输出：{leaf}";
            _clearOutBtn.Visible = true;
            LayoutDropZoneControls();
        }
    }

    private async Task BrowseAndConvert()
    {
        if (_busy) return;
        using var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Unity 安装包 (*.apk;*.apks;*.xapk;*.apkm;*.zip)|*.apk;*.apks;*.xapk;*.apkm;*.zip|所有文件 (*.*)|*.*",
            Title = "Ashura · 选择一个或多个 Unity 安装包"
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            await ConvertFiles(dialog.FileNames);
    }

    private HistoryEntry? SelectedEntry() =>
        _selectedIndex >= 0 && _selectedIndex < _entries.Count ? _entries[_selectedIndex] : null;

    private void UpdateHistoryActionButtons()
    {
        var entry = SelectedEntry();
        bool hasDir = entry?.OutputDirectory != null && Directory.Exists(entry.OutputDirectory);
        _openBtn.Enabled = hasDir;
        _copyPathBtn.Enabled = hasDir;
        _auditBtn.Enabled = entry?.Result != null;
    }

    private void OpenSelectedOutput()
    {
        if (SelectedEntry()?.OutputDirectory is string path && Directory.Exists(path))
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }
    }

    private void ShowSelectedAudit()
    {
        var entry = SelectedEntry();
        if (entry?.Result == null) return;
        using var dlg = new AuditReportDialog(entry.FileName, entry.Result);
        dlg.ShowDialog(this);
    }

    private async void CopySelectedPath()
    {
        if (SelectedEntry()?.OutputDirectory is not string path) return;
        try
        {
            Clipboard.SetText(path);
            _copyPathBtn.Text = "已复制 ✓";
            await Task.Delay(1400);
            if (!IsDisposed) _copyPathBtn.Text = "复制路径";
        }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async Task ConvertFiles(string[] files)
    {
        if (_busy || files.Length == 0) return;
        _busy = true;
        SetInputsEnabled(false);

        int failures = 0;
        var options = new GuiConversionOptions(_customOutputDir, _zipToggle.Checked, _stripToggle.Checked);
        _logBox.Clear();
        AppendLogLine($"=== 开始本地转换任务：共 {files.Length} 个目标（ZIP={options.MakeZip}，剥离SDK={options.StripSdks}） ===");

        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                string fileName = Path.GetFileName(file);
                if (string.IsNullOrEmpty(fileName)) fileName = file;

                Text = $"Ashura · 正在转换 [{i + 1}/{files.Length}] {fileName}";
                Volatile.Write(ref _lastStage, $"[1/5] 准备转换 · 文件 {i + 1} / {files.Length}");
                Volatile.Write(ref _lastAsset, "");
                _pipelinePanel.BeginTask(fileName, i + 1, files.Length);

                _clock.Restart();
                _animTimer.Start();
                RefreshTelemetry();

                ConversionResult? result = null;
                string? errorMsg = null;
                try
                {
                    result = await Task.Run(() => _convert(file, options, ReportProgress, ReportTelemetry));
                }
                catch (Exception ex)
                {
                    failures++;
                    errorMsg = ex.Message;
                    ReportTelemetry($"[错误] {ex.Message}");
                }

                _animTimer.Stop();
                _clock.Stop();
                DrainPendingLogs();

                if (result != null)
                {
                    string metrics = $"{result.TotalScripts} 脚本 · {result.TotalScenes} 场景 · {result.TotalPrefabs} 预制体 · {result.TotalShaders} Shader   |   {result.Audit.Members} 成员 / {result.Audit.Marked} 未解析标记 / {result.Audit.FilesWithSyntaxErrors} 语法错";
                    _entries.Insert(0, new HistoryEntry(
                        fileName,
                        true,
                        result.Directory,
                        result.ZipPath,
                        result.UnityVersion,
                        result.Elapsed,
                        metrics,
                        result.AuditSummary,
                        result));
                }
                else
                {
                    _entries.Insert(0, new HistoryEntry(
                        fileName,
                        false,
                        null,
                        null,
                        "—",
                        _clock.Elapsed,
                        $"转换失败：{errorMsg}",
                        errorMsg ?? "未知错误",
                        null));
                }

                _selectedIndex = 0;
                _historyList.SetEntries(_entries, _selectedIndex);
                _historyHeaderPanel.Invalidate();
                UpdateHistoryActionButtons();
            }

            _pipelinePanel.FinishBatch(files.Length - failures, failures, _clock.Elapsed);
        }
        finally
        {
            _animTimer.Stop();
            DrainPendingLogs();
            Text = "Ashura Unity Recovery · 本地离线工程重建";
            SetInputsEnabled(true);
            _busy = false;
        }
    }

    private void SetInputsEnabled(bool enabled)
    {
        _selectBtn.Enabled = enabled;
        _outputDirBtn.Enabled = enabled;
        _clearOutBtn.Enabled = enabled;
        _zipToggle.Enabled = enabled;
        _stripToggle.Enabled = enabled;
        _dropZone.SetBusy(!enabled);
    }

    private void ReportProgress(string message)
    {
        if (message.StartsWith('(')) Volatile.Write(ref _lastAsset, message);
        else
        {
            Volatile.Write(ref _lastAsset, "");
            Volatile.Write(ref _lastStage, message);
            ReportTelemetry(message);
        }
    }

    private void ReportTelemetry(string line)
    {
        if (!string.IsNullOrWhiteSpace(line))
            _pendingLogs.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line.TrimEnd()}");
    }

    private void OnAnimationTick()
    {
        _shimmerPhase = (_shimmerPhase + 0.045f) % 1f;
        _pulsePhase = (_pulsePhase + 0.08f) % (float)(Math.PI * 2);
        RefreshTelemetry();
        DrainPendingLogs();
    }

    private void RefreshTelemetry()
    {
        string stage = Volatile.Read(ref _lastStage);
        string asset = Volatile.Read(ref _lastAsset);

        int activeStep = ParseStepIndex(stage);
        float? pct = null;
        string detail = "";

        int slash = asset.IndexOf('/'), end = asset.IndexOf(')');
        if (slash > 1 && end > slash && int.TryParse(asset[1..slash], out int index)
            && int.TryParse(asset[(slash + 1)..end], out int count) && count > 0)
        {
            pct = Math.Clamp((float)(index - 1) / count, 0f, 1f);
            detail = $"资源组 {index:N0} / {count:N0}   ·   {asset[(end + 1)..].Trim()}";
        }
        else if (activeStep >= 5)
        {
            pct = 0.96f;
        }

        _pipelinePanel.UpdateProgress(activeStep, CleanStageText(stage), detail, pct, _clock.Elapsed, _shimmerPhase, _pulsePhase);
    }

    private static int ParseStepIndex(string stage)
    {
        if (stage.Contains("[1/5]")) return 1;
        if (stage.Contains("[2/5]")) return 2;
        if (stage.Contains("[3/5]")) return 3;
        if (stage.Contains("[4/5]")) return 4;
        if (stage.Contains("[5/5]") || stage.Contains("[ZIP]")) return 5;
        return 1;
    }

    private static string CleanStageText(string stage)
    {
        int idx = stage.IndexOf(']');
        return idx >= 0 && idx + 1 < stage.Length ? stage[(idx + 1)..].Trim() : stage;
    }

    private void DrainPendingLogs()
    {
        if (_pendingLogs.IsEmpty) return;
        var sb = new StringBuilder();
        int count = 0;
        while (count < 60 && _pendingLogs.TryDequeue(out string? line))
        {
            sb.AppendLine(line);
            count++;
        }
        if (sb.Length > 0) AppendLogLine(sb.ToString().TrimEnd());
    }

    private void AppendLogLine(string text)
    {
        if (_logBox.TextLength > 48_000)
            _logBox.Text = _logBox.Text[^24_000..];
        _logBox.AppendText(text + Environment.NewLine);
    }

    // ==================== Custom Visual Controls ====================

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
    }

    private sealed class DropZonePanel : Panel
    {
        private bool _hovered;
        private bool _dragActive;
        private bool _busy;

        public event EventHandler? DropAreaClicked;
        public event EventHandler<string[]>? FilesDropped;

        public DropZonePanel()
        {
            AllowDrop = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = DesktopTheme.BgCanvas;

            DragEnter += (_, e) =>
            {
                if (!_busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                {
                    e.Effect = DragDropEffects.Copy;
                    SetDragActive(true);
                }
                else e.Effect = DragDropEffects.None;
            };
            DragLeave += (_, _) => SetDragActive(false);
            DragDrop += (_, e) =>
            {
                SetDragActive(false);
                if (!_busy && e.Data?.GetData(DataFormats.FileDrop) is string[] files)
                    FilesDropped?.Invoke(this, files);
            };
            MouseMove += (_, e) =>
            {
                bool inDrop = !_busy && e.Y < Height - 58;
                Cursor = inDrop ? Cursors.Hand : Cursors.Default;
                if (_hovered != inDrop) { _hovered = inDrop; Invalidate(); }
            };
            MouseLeave += (_, _) => { _hovered = false; Cursor = Cursors.Default; Invalidate(); };
            MouseClick += (_, e) =>
            {
                if (!_busy && e.Button == MouseButtons.Left && e.Y < Height - 58)
                    DropAreaClicked?.Invoke(this, EventArgs.Empty);
            };
        }

        public void SetDragActive(bool active) { if (_dragActive != active) { _dragActive = active; Invalidate(); } }
        public void SetBusy(bool busy) { if (_busy != busy) { _busy = busy; if (busy) { _hovered = false; _dragActive = false; } Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DesktopTheme.ConfigureQuality(g);
            var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);

            // Base elevated card
            using var cardBrush = new LinearGradientBrush(outer, Color.FromArgb(14, 21, 39), Color.FromArgb(11, 17, 32), 20f);
            DesktopTheme.FillRoundedRect(g, cardBrush, outer, 16f);

            // Soft cyan + violet ambient highlights
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(new RectangleF(-60, -70, 340, 210));
                using var pgb = new PathGradientBrush(gp)
                {
                    CenterColor = Color.FromArgb(_dragActive ? 56 : (_hovered ? 34 : 22), DesktopTheme.Cyan),
                    SurroundColors = [Color.Transparent]
                };
                using var clipPath = DesktopTheme.RoundedRect(outer, 16f);
                g.SetClip(clipPath);
                g.FillPath(pgb, gp);

                using var gp2 = new GraphicsPath();
                gp2.AddEllipse(new RectangleF(Width - 300, -60, 360, 220));
                using var pgb2 = new PathGradientBrush(gp2)
                {
                    CenterColor = Color.FromArgb(_dragActive ? 44 : 24, DesktopTheme.Violet),
                    SurroundColors = [Color.Transparent]
                };
                g.FillPath(pgb2, gp2);
                g.ResetClip();
            }

            // Outer border
            Color borderColor = _dragActive ? DesktopTheme.Cyan : (_hovered ? Color.FromArgb(120, DesktopTheme.Cyan) : DesktopTheme.BorderSubtle);
            using var borderPen = new Pen(borderColor, _dragActive ? 1.8f : 1.1f);
            DesktopTheme.DrawRoundedRect(g, borderPen, outer, 16f);

            // Inner dashed target drop frame
            var targetRect = new RectangleF(16f, 14f, Width - 32f, Height - 78f);
            if (_dragActive)
            {
                using var activeBg = new SolidBrush(Color.FromArgb(20, DesktopTheme.Cyan));
                DesktopTheme.FillRoundedRect(g, activeBg, targetRect, 12f);
            }
            using var dashPen = new Pen(_dragActive ? DesktopTheme.Cyan : (_hovered ? Color.FromArgb(110, DesktopTheme.Cyan) : Color.FromArgb(42, 62, 98)), 1.2f)
            {
                DashStyle = DashStyle.Dash,
                DashPattern = [5f, 5f]
            };
            DesktopTheme.DrawRoundedRect(g, dashPen, targetRect, 12f);

            // Left glowing vector cube/package icon
            var orbRect = new RectangleF(targetRect.X + 24f, targetRect.Y + (targetRect.Height - 58f) * 0.5f, 58f, 58f);
            using var orbBg = new LinearGradientBrush(orbRect, Color.FromArgb(38, DesktopTheme.Cyan), Color.FromArgb(46, DesktopTheme.Violet), 45f);
            using var orbBorder = new Pen(Color.FromArgb(_dragActive ? 220 : 120, DesktopTheme.Cyan), 1.2f);
            DesktopTheme.FillRoundedRect(g, orbBg, orbRect, 15f);
            DesktopTheme.DrawRoundedRect(g, orbBorder, orbRect, 15f);
            DrawPackageVector(g, orbRect);

            // Headline & subtext
            int textX = (int)(orbRect.Right + 20);
            int textW = Math.Max(200, (int)(targetRect.Right - textX - 20));
            using var headFont = DesktopTheme.UiFont(13f, FontStyle.Bold);
            using var descFont = DesktopTheme.UiFont(9f);

            string headline = _dragActive
                ? "松开鼠标，立即开始本地离线工程重建"
                : (_busy ? "正在本地执行转换队列，请查看下方实时管线进度" : "拖入 APK / APKS / XAPK / APKM / ZIP 安装包，或点击选择文件");
            TextRenderer.DrawText(g, headline, headFont, new Rectangle(textX, (int)targetRect.Y + 18, textW, 28),
                _dragActive ? DesktopTheme.Cyan : DesktopTheme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            string sub = "支持 Unity 2021 / 2022 / 6000（IL2CPP ARM64 / x64）· 自动配对 Split-APK · 零上传零限制";
            TextRenderer.DrawText(g, sub, descFont, new Rectangle(textX, (int)targetRect.Y + 48, textW, 22),
                DesktopTheme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            // Format chips
            using var chipFont = DesktopTheme.MonoFont(8.2f, FontStyle.Bold);
            float cx = textX;
            float cy = targetRect.Y + 76f;
            var chips = new (string Label, Color Accent)[]
            {
                (".APK", DesktopTheme.Cyan),
                (".APKS", DesktopTheme.Indigo),
                (".XAPK", DesktopTheme.Emerald),
                ("解包目录", DesktopTheme.Amber)
            };
            foreach (var (label, accent) in chips)
            {
                float cw = DesktopTheme.MeasurePillWidth(g, label, chipFont);
                DesktopTheme.DrawPillBadge(g, label, chipFont, cx, cy, accent);
                cx += cw + 8f;
            }

            // Divider line above action deck
            using var divPen = new Pen(Color.FromArgb(26, 39, 64), 1f);
            g.DrawLine(divPen, 18f, Height - 56f, Width - 18f, Height - 56f);
        }

        private static void DrawPackageVector(Graphics g, RectangleF box)
        {
            float cx = box.X + box.Width * 0.5f;
            float cy = box.Y + box.Height * 0.5f;
            float r = 15f;
            using var pen = new Pen(DesktopTheme.Cyan, 2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            // Isometric 3D Unity-style cube outline
            var top = new PointF(cx, cy - r);
            var topRight = new PointF(cx + r * 0.88f, cy - r * 0.45f);
            var botRight = new PointF(cx + r * 0.88f, cy + r * 0.52f);
            var bot = new PointF(cx, cy + r);
            var botLeft = new PointF(cx - r * 0.88f, cy + r * 0.52f);
            var topLeft = new PointF(cx - r * 0.88f, cy - r * 0.45f);
            var center = new PointF(cx, cy + 1f);

            g.DrawPolygon(pen, [top, topRight, botRight, bot, botLeft, topLeft]);
            using var innerPen = new Pen(Color.FromArgb(190, DesktopTheme.Indigo), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(innerPen, topLeft, center);
            g.DrawLine(innerPen, topRight, center);
            g.DrawLine(innerPen, center, bot);
        }
    }

    private sealed class PipelinePanel : Panel
    {
        private static readonly string[] StageNames = ["解包校验", "IL2CPP 还原", "语义与场景", "工程导出", "Shader 与清洗"];

        private string _title = "引擎就绪 · 等待输入安装包";
        private string _stageText = "支持单包与多包队列，完成后自动审计全部导出脚本";
        private string _detailText = "";
        private int _activeStep; // 0 = idle, 1..5 = running, 6 = completed
        private bool _failed;
        private float? _progress;
        private TimeSpan _elapsed;
        private float _shimmer;
        private float _pulse;

        public PipelinePanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = DesktopTheme.BgCanvas;
        }

        public void BeginTask(string fileName, int index, int total)
        {
            _title = total > 1 ? $"[{index}/{total}]  {fileName}" : fileName;
            _stageText = "准备启动本地转换流水线...";
            _detailText = "";
            _activeStep = 1;
            _failed = false;
            _progress = null;
            _elapsed = TimeSpan.Zero;
            Invalidate();
        }

        public void UpdateProgress(int step, string stageText, string detailText, float? pct, TimeSpan elapsed, float shimmer, float pulse)
        {
            _activeStep = Math.Clamp(step, 1, 5);
            if (!string.IsNullOrWhiteSpace(stageText)) _stageText = stageText;
            _detailText = detailText;
            _progress = pct;
            _elapsed = elapsed;
            _shimmer = shimmer;
            _pulse = pulse;
            Invalidate();
        }

        public void FinishBatch(int succeeded, int failed, TimeSpan lastElapsed)
        {
            _failed = failed > 0 && succeeded == 0;
            _activeStep = _failed ? _activeStep : 6;
            _progress = _failed ? 0f : 1f;
            _elapsed = lastElapsed;
            _title = failed == 0 ? "转换完成 · 离线工程已就绪" : $"队列结束 · 成功 {succeeded} 个，失败 {failed} 个";
            _stageText = failed == 0
                ? "在下方记录中选择工程，点击「打开工程目录」并用匹配版本的 Unity Hub 打开"
                : "可展开「实时日志」或选中下方失败记录查看具体原因";
            _detailText = "";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DesktopTheme.ConfigureQuality(g);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);

            using var bg = new SolidBrush(DesktopTheme.BgCard);
            using var border = new Pen(DesktopTheme.BorderSubtle, 1.1f);
            DesktopTheme.FillRoundedRect(g, bg, rect, 14f);
            DesktopTheme.DrawRoundedRect(g, border, rect, 14f);

            // Top Row: Title + Monospace Clock/Percent
            using var titleFont = DesktopTheme.UiFont(10.5f, FontStyle.Bold);
            using var monoFont = DesktopTheme.MonoFont(9.5f, FontStyle.Bold);
            using var smallFont = DesktopTheme.UiFont(8.5f);

            string rightStats = _activeStep == 0
                ? "IDLE"
                : (_progress.HasValue ? $"{(int)Math.Round(_progress.Value * 100)}%  ·  {_elapsed:mm\\:ss}" : $"运行中  ·  {_elapsed:mm\\:ss}");
            int statsWidth = 175;
            int logBtnReserve = 114;

            TextRenderer.DrawText(g, _title, titleFont,
                new Rectangle(18, 13, Math.Max(120, Width - statsWidth - logBtnReserve - 30), 24),
                DesktopTheme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            TextRenderer.DrawText(g, rightStats, monoFont,
                new Rectangle(Width - logBtnReserve - statsWidth - 6, 15, statsWidth, 22),
                _activeStep == 6 ? DesktopTheme.Emerald : (_failed ? DesktopTheme.Rose : (_activeStep > 0 ? DesktopTheme.Cyan : DesktopTheme.TextMuted)),
                TextFormatFlags.Right | TextFormatFlags.NoPadding);

            // Middle Row: 5-Stage Connected Stepper
            float stepLeft = 58f;
            float stepRight = Width - 58f;
            float stepY = 56f;
            float span = (stepRight - stepLeft) / (StageNames.Length - 1);
            float nodeR = 10f;

            // Connector lines first
            for (int i = 0; i < StageNames.Length - 1; i++)
            {
                float x1 = stepLeft + i * span + nodeR + 2;
                float x2 = stepLeft + (i + 1) * span - nodeR - 2;
                bool completed = _activeStep > i + 1;
                using var linePen = new Pen(completed ? DesktopTheme.Emerald : Color.FromArgb(32, 47, 78), completed ? 2f : 1.4f);
                g.DrawLine(linePen, x1, stepY, x2, stepY);
            }

            // Nodes & labels
            using var stepNumFont = DesktopTheme.MonoFont(8f, FontStyle.Bold);
            using var stepLblFont = DesktopTheme.UiFont(8.2f);
            for (int i = 0; i < StageNames.Length; i++)
            {
                int idx = i + 1;
                float cx = stepLeft + i * span;
                var circle = new RectangleF(cx - nodeR, stepY - nodeR, nodeR * 2, nodeR * 2);

                bool done = _activeStep > idx;
                bool active = _activeStep == idx && !_failed;
                bool error = _activeStep == idx && _failed;

                if (active)
                {
                    float glowAlpha = 45f + 45f * (float)Math.Sin(_pulse);
                    using var halo = new SolidBrush(Color.FromArgb((int)glowAlpha, DesktopTheme.Cyan));
                    g.FillEllipse(halo, RectangleF.Inflate(circle, 5f, 5f));
                }

                if (done)
                {
                    using var fill = new SolidBrush(DesktopTheme.Emerald);
                    g.FillEllipse(fill, circle);
                    DesktopTheme.DrawCheckmark(g, circle, DesktopTheme.TextOnAccent);
                }
                else if (error)
                {
                    using var fill = new SolidBrush(DesktopTheme.Rose);
                    g.FillEllipse(fill, circle);
                    TextRenderer.DrawText(g, "!", stepNumFont, Rectangle.Round(circle), DesktopTheme.TextOnAccent,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                else if (active)
                {
                    using var fill = new SolidBrush(Color.FromArgb(20, 44, 68));
                    using var ring = new Pen(DesktopTheme.Cyan, 2f);
                    g.FillEllipse(fill, circle);
                    g.DrawEllipse(ring, circle);
                    TextRenderer.DrawText(g, idx.ToString(), stepNumFont, Rectangle.Round(circle), DesktopTheme.Cyan,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                else
                {
                    using var fill = new SolidBrush(Color.FromArgb(18, 27, 46));
                    using var ring = new Pen(DesktopTheme.BorderSubtle, 1.2f);
                    g.FillEllipse(fill, circle);
                    g.DrawEllipse(ring, circle);
                    TextRenderer.DrawText(g, idx.ToString(), stepNumFont, Rectangle.Round(circle), DesktopTheme.TextMuted,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }

                Color lblColor = done ? DesktopTheme.TextPrimary : (active ? DesktopTheme.Cyan : (error ? DesktopTheme.Rose : DesktopTheme.TextMuted));
                TextRenderer.DrawText(g, StageNames[i], stepLblFont,
                    new Rectangle((int)(cx - 56), (int)(stepY + nodeR + 4), 112, 18),
                    lblColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }

            // Progress bar
            var barRect = new RectangleF(18f, 92f, Width - 36f, 7f);
            using (var track = new SolidBrush(Color.FromArgb(22, 33, 56)))
                DesktopTheme.FillRoundedRect(g, track, barRect, 3.5f);

            if (_activeStep > 0 && !_failed)
            {
                if (_progress.HasValue)
                {
                    float fillW = Math.Max(10f, barRect.Width * _progress.Value);
                    var fillRect = new RectangleF(barRect.X, barRect.Y, fillW, barRect.Height);
                    using var grad = new LinearGradientBrush(barRect,
                        _activeStep == 6 ? DesktopTheme.Emerald : DesktopTheme.Cyan,
                        _activeStep == 6 ? Color.FromArgb(6, 182, 212) : DesktopTheme.Violet, 0f);
                    DesktopTheme.FillRoundedRect(g, grad, fillRect, 3.5f);
                }
                else
                {
                    // Smooth indeterminate neon sweep
                    float segW = barRect.Width * 0.28f;
                    float x = barRect.X - segW + (barRect.Width + segW) * _shimmer;
                    using var clip = DesktopTheme.RoundedRect(barRect, 3.5f);
                    g.SetClip(clip);
                    var segRect = new RectangleF(x, barRect.Y, segW, barRect.Height);
                    using var segGrad = new LinearGradientBrush(segRect, Color.Transparent, DesktopTheme.Cyan, 0f);
                    var cb = new ColorBlend
                    {
                        Positions = [0f, 0.45f, 0.75f, 1f],
                        Colors = [Color.Transparent, DesktopTheme.Cyan, DesktopTheme.Violet, Color.Transparent]
                    };
                    segGrad.InterpolationColors = cb;
                    g.FillRectangle(segGrad, segRect);
                    g.ResetClip();
                }
            }
            else if (_failed)
            {
                using var errBrush = new SolidBrush(DesktopTheme.Rose);
                DesktopTheme.FillRoundedRect(g, errBrush, barRect, 3.5f);
            }

            // Bottom telemetry line
            int detailW = string.IsNullOrEmpty(_detailText) ? 0 : Math.Min(360, Width / 2);
            TextRenderer.DrawText(g, _stageText, smallFont,
                new Rectangle(18, 105, Math.Max(120, Width - 36 - detailW), 18),
                DesktopTheme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            if (!string.IsNullOrEmpty(_detailText))
            {
                TextRenderer.DrawText(g, _detailText, smallFont,
                    new Rectangle(Width - 18 - detailW, 105, detailW, 18),
                    DesktopTheme.Cyan, TextFormatFlags.Right | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
    }

    private sealed class HistoryListPanel : Panel
    {
        private const int CardHeight = 82;
        private const int CardGap = 8;

        private List<HistoryEntry> _items = new();
        private int _selectedIndex = -1;
        private int _hoverIndex = -1;

        public event EventHandler<int>? SelectedIndexChanged;
        public event EventHandler? ItemDoubleClicked;

        public HistoryListPanel()
        {
            AutoScroll = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = DesktopTheme.BgCanvas;

            MouseMove += (_, e) =>
            {
                int idx = HitTest(e.Location);
                if (_hoverIndex != idx) { _hoverIndex = idx; Invalidate(); }
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            };
            MouseLeave += (_, _) => { if (_hoverIndex != -1) { _hoverIndex = -1; Invalidate(); } Cursor = Cursors.Default; };
            MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                int idx = HitTest(e.Location);
                if (idx >= 0 && idx != _selectedIndex)
                {
                    _selectedIndex = idx;
                    SelectedIndexChanged?.Invoke(this, idx);
                    Invalidate();
                }
            };
            MouseDoubleClick += (_, e) =>
            {
                int idx = HitTest(e.Location);
                if (idx >= 0)
                {
                    _selectedIndex = idx;
                    SelectedIndexChanged?.Invoke(this, idx);
                    ItemDoubleClicked?.Invoke(this, EventArgs.Empty);
                }
            };
            Scroll += (_, _) => Invalidate();
            MouseWheel += (_, _) => Invalidate();
        }

        public void SetEntries(List<HistoryEntry> entries, int selectedIndex)
        {
            _items = entries;
            _selectedIndex = selectedIndex;
            int totalH = entries.Count == 0 ? 0 : entries.Count * (CardHeight + CardGap) + 4;
            AutoScrollMinSize = new Size(0, totalH);
            Invalidate();
        }

        private int HitTest(Point pt)
        {
            int y = pt.Y - AutoScrollPosition.Y;
            if (y < 0 || _items.Count == 0) return -1;
            int slot = CardHeight + CardGap;
            int idx = y / slot;
            if (idx >= _items.Count) return -1;
            return (y % slot) <= CardHeight ? idx : -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            DesktopTheme.ConfigureQuality(g);
            g.Clear(DesktopTheme.BgCanvas);

            if (_items.Count == 0)
            {
                var emptyRect = new RectangleF(0.5f, 2f, Width - 1.5f, Math.Max(80f, Height - 4f));
                using var bg = new SolidBrush(Color.FromArgb(11, 17, 30));
                using var pen = new Pen(Color.FromArgb(24, 36, 58), 1f);
                DesktopTheme.FillRoundedRect(g, bg, emptyRect, 12f);
                DesktopTheme.DrawRoundedRect(g, pen, emptyRect, 12f);

                using var f1 = DesktopTheme.UiFont(9.5f, FontStyle.Bold);
                using var f2 = DesktopTheme.UiFont(8.5f);
                int midY = (int)(emptyRect.Y + emptyRect.Height * 0.5f);
                TextRenderer.DrawText(g, "暂无转换记录", f1, new Rectangle(0, midY - 22, Width, 22), DesktopTheme.TextSecondary, TextFormatFlags.HorizontalCenter);
                TextRenderer.DrawText(g, "拖入 APK / APKS / XAPK / APKM / ZIP 至上方舱口即可开始离线重建，双击记录可快速打开工程目录", f2, new Rectangle(20, midY + 4, Width - 40, 22), DesktopTheme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                return;
            }

            int scrollY = AutoScrollPosition.Y;
            int scrollW = VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth + 6 : 2;
            float cardW = Math.Max(200f, Width - scrollW);

            using var nameFont = DesktopTheme.UiFont(10f, FontStyle.Bold);
            using var pillFont = DesktopTheme.UiFont(8f, FontStyle.Bold);
            using var monoFont = DesktopTheme.MonoFont(8.2f);
            using var metricFont = DesktopTheme.UiFont(8.5f);

            for (int i = 0; i < _items.Count; i++)
            {
                float y = scrollY + i * (CardHeight + CardGap);
                if (y + CardHeight < 0 || y > Height) continue;

                var item = _items[i];
                bool selected = i == _selectedIndex;
                bool hovered = i == _hoverIndex;
                var rect = new RectangleF(0.5f, y + 0.5f, cardW - 1.5f, CardHeight - 1f);

                Color fill = selected ? DesktopTheme.BgCardHover : (hovered ? DesktopTheme.BgCardElev : DesktopTheme.BgCard);
                Color border = selected ? Color.FromArgb(150, DesktopTheme.Cyan) : (hovered ? DesktopTheme.BorderBright : DesktopTheme.BorderSubtle);
                using (var bgBrush = new SolidBrush(fill))
                using (var borderPen = new Pen(border, selected ? 1.3f : 1f))
                {
                    DesktopTheme.FillRoundedRect(g, bgBrush, rect, 11f);
                    DesktopTheme.DrawRoundedRect(g, borderPen, rect, 11f);
                }

                // Selected left neon bar
                if (selected)
                {
                    using var barBrush = new SolidBrush(item.Success ? DesktopTheme.Cyan : DesktopTheme.Rose);
                    DesktopTheme.FillRoundedRect(g, barBrush, new RectangleF(rect.X + 4f, rect.Y + 12f, 3.5f, rect.Height - 24f), 2f);
                }

                // Row 1: Status pill + FileName + Unity badge + Right elapsed
                float rx = rect.X + 16f;
                float ry = rect.Y + 10f;
                string statusText = item.Success ? "已完成" : "失败";
                Color statusColor = item.Success ? DesktopTheme.Emerald : DesktopTheme.Rose;
                float sw = DesktopTheme.MeasurePillWidth(g, statusText, pillFont);
                DesktopTheme.DrawPillBadge(g, statusText, pillFont, rx, ry, statusColor);

                string timeText = $"耗时 {item.Elapsed:mm\\:ss}";
                TextRenderer.DrawText(g, timeText, monoFont,
                    new Rectangle((int)(rect.Right - 110), (int)ry + 3, 96, 18),
                    DesktopTheme.TextMuted, TextFormatFlags.Right | TextFormatFlags.NoPadding);

                string verBadge = item.Success ? $"Unity {item.UnityVersion}" : "";
                float vw = item.Success ? DesktopTheme.MeasurePillWidth(g, verBadge, monoFont) : 0f;
                if (item.Success)
                    DesktopTheme.DrawPillBadge(g, verBadge, monoFont, rect.Right - 116 - vw, ry, DesktopTheme.Indigo);

                int nameLeft = (int)(rx + sw + 10);
                int nameW = Math.Max(80, (int)(rect.Right - 124 - vw - nameLeft));
                TextRenderer.DrawText(g, item.FileName, nameFont,
                    new Rectangle(nameLeft, (int)ry + 1, nameW, 22),
                    DesktopTheme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                // Row 2: Metrics or error
                TextRenderer.DrawText(g, item.MetricsLine, metricFont,
                    new Rectangle((int)rx, (int)(rect.Y + 37), (int)(rect.Width - 32), 18),
                    item.Success ? DesktopTheme.TextSecondary : DesktopTheme.Rose,
                    TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                // Row 3: Output path
                string pathLine = item.OutputDirectory ?? item.StatusDetail;
                if (item.ZipPath != null) pathLine += "   (+ .zip)";
                TextRenderer.DrawText(g, pathLine, monoFont,
                    new Rectangle((int)rx, (int)(rect.Y + 58), (int)(rect.Width - 32), 17),
                    DesktopTheme.TextMuted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }
    }
}
