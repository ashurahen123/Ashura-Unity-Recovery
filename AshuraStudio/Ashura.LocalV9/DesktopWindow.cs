using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Drawing;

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

    internal static void Run(List<string> paths, Func<string, Action<string>, ConversionResult> convert)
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

    private static readonly Color Ink = Color.FromArgb(27, 40, 57);
    private static readonly Color Muted = Color.FromArgb(84, 102, 122);
    private static readonly Color Accent = Color.FromArgb(0, 105, 100);
    private readonly Func<string, Action<string>, ConversionResult> convert;
    private readonly Label name = Line("选择或拖入安装包", 18, Ink);
    private readonly Label stage = Line("支持 APK、APKS 和 XAPK，可一次选择多个文件。", 10, Muted);
    private readonly Label detail = Line("", 10, Muted);
    private readonly Label elapsed = Line("", 10, Muted);
    private readonly Button select = ActionButton("选择安装包", Accent);
    private readonly Button open = ActionButton("打开工程目录", Ink);
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Maximum = 100 };
    private readonly ListBox results = new() { Dock = DockStyle.Fill, IntegralHeight = false,
        BorderStyle = BorderStyle.FixedSingle, HorizontalScrollbar = true, AccessibleName = "转换记录" };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 180 };
    private readonly Stopwatch clock = new();
    private readonly List<string?> outputs = new();
    private string lastStage = "", lastAsset = "";
    private bool busy;

    private DesktopWindow(Func<string, Action<string>, ConversionResult> convert)
    {
        this.convert = convert;
        Text = "Ashura · Unity 工程恢复";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        Font = new Font("Microsoft YaHei UI", 10);
        BackColor = Color.FromArgb(241, 246, 247);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 550);
        MinimumSize = new Size(640, 540);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9,
            Padding = new Padding(30, 18, 30, 22) };
        foreach (int h in new[] { 56, 52, 34, 12, 34, 27, 54, 32 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var brand = Line("ASHURA    /    Unity 工程恢复", 14, Color.White);
        brand.BackColor = Ink;
        brand.Padding = new Padding(15, 0, 0, 0);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        actions.Controls.AddRange([select, open]);
        open.Enabled = false;
        Control[] rows = [brand, name, stage, progress, detail, elapsed, actions, Line("转换记录", 11, Ink), results];
        for (int i = 0; i < rows.Length; i++) layout.Controls.Add(rows[i], 0, i);
        Controls.Add(layout);

        select.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog { Multiselect = true,
                Filter = "Unity 安装包|*.apk;*.apks;*.xapk", Title = "选择安装包" };
            if (dialog.ShowDialog(this) == DialogResult.OK) await ConvertFiles(dialog.FileNames);
        };
        DragEnter += (_, e) => e.Effect = !busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files) await ConvertFiles(files);
        };
        results.SelectedIndexChanged += (_, _) => open.Enabled = SelectedOutput() != null;
        open.Click += (_, _) =>
        {
            if (SelectedOutput() is string path && Directory.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        };
        timer.Tick += (_, _) => RefreshProgress();
        FormClosing += (_, e) =>
        {
            if (!busy) return;
            e.Cancel = true;
            MessageBox.Show(this, "转换仍在运行，请在完成后关闭窗口。", Text);
        };
        FormClosed += (_, _) => timer.Dispose();
    }

    private string? SelectedOutput() => results.SelectedIndex >= 0 ? outputs[results.SelectedIndex] : null;

    private async Task ConvertFiles(string[] files)
    {
        if (busy || files.Length == 0) return;
        busy = true;
        select.Enabled = false;
        int failures = 0;
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                name.Text = Path.GetFileName(file);
                stage.Text = $"准备转换 · 文件 {i + 1} / {files.Length}";
                Text = $"Ashura · 正在转换 {i + 1} / {files.Length}";
                Volatile.Write(ref lastStage, stage.Text);
                Volatile.Write(ref lastAsset, "");
                clock.Restart();
                timer.Start();
                RefreshProgress();
                string? output = null;
                string record;
                try
                {
                    var result = await Task.Run(() => convert(file, Report));
                    output = result.Directory;
                    record = $"已完成 · {result.AuditSummary}";
                }
                catch (Exception ex)
                {
                    failures++;
                    record = $"失败 · {ex.Message}";
                }
                timer.Stop();
                clock.Stop();
                outputs.Add(output);
                results.Items.Add($"{Path.GetFileName(file)}   ·   {record}");
                results.SelectedIndex = results.Items.Count - 1;
                detail.Text = output ?? record;
                elapsed.Text = $"耗时 {clock.Elapsed:hh\\:mm\\:ss}";
            }
            progress.Style = ProgressBarStyle.Continuous;
            progress.Value = failures == 0 ? 100 : 0;
            name.Text = failures == 0 ? "转换完成" : "转换结束";
            stage.Text = $"成功 {files.Length - failures} 个，失败 {failures} 个";
        }
        finally
        {
            timer.Stop();
            Text = "Ashura · Unity 工程恢复";
            select.Enabled = true;
            busy = false;
        }
    }

    private void Report(string message)
    {
        if (message.StartsWith('(')) Volatile.Write(ref lastAsset, message);
        else
        {
            Volatile.Write(ref lastAsset, "");
            Volatile.Write(ref lastStage, message);
        }
    }

    private void RefreshProgress()
    {
        stage.Text = Volatile.Read(ref lastStage);
        string asset = Volatile.Read(ref lastAsset);
        int slash = asset.IndexOf('/'), end = asset.IndexOf(')');
        if (slash > 1 && end > slash && int.TryParse(asset[1..slash], out int index)
            && int.TryParse(asset[(slash + 1)..end], out int count) && count > 0)
        {
            progress.Style = ProgressBarStyle.Continuous;
            progress.Value = Math.Clamp((int)(100L * (index - 1) / count), 0, 100);
            detail.Text = $"资源组 {index:N0} / {count:N0}   {asset[(end + 1)..].Trim()}";
        }
        else
        {
            progress.Style = ProgressBarStyle.Marquee;
            detail.Text = "";
        }
        elapsed.Text = $"已用时 {clock.Elapsed:hh\\:mm\\:ss}";
    }

    private static Label Line(string text, int size, Color color) => new() { Text = text,
        Font = new Font("Microsoft YaHei UI", size), ForeColor = color, Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };

    private static Button ActionButton(string text, Color color)
    {
        var button = new Button { Text = text, BackColor = color, ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat, Size = new Size(144, 38), Cursor = Cursors.Hand };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
}
