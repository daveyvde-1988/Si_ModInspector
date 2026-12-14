using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Si.ModInspector;

internal sealed class InspectorForm : Form
{
    private static readonly Color Ink = Color.FromArgb(29, 42, 56);
    private static readonly Color Muted = Color.FromArgb(94, 109, 124);
    private static readonly Color Accent = Color.FromArgb(32, 112, 145);
    private static readonly Color Background = Color.FromArgb(245, 248, 250);

    private readonly string _dataRoot;
    private readonly Label _clientBuild = new();
    private readonly Label _serverBuild = new();
    private readonly Label _updateState = new();
    private readonly Label _modCount = new();
    private readonly Label _issueCount = new();
    private readonly Label _scanState = new();
    private readonly ProgressBar _progress = new();
    private readonly DataGridView _grid = new();
    private readonly RichTextBox _log = new();
    private readonly Button _rescan = new();
    private readonly Button _copy = new();
    private readonly Button _openArchive = new();
    private readonly Button _configure = new();
    private DesktopResult? _lastResult;
    private bool _scanning;

    internal InspectorForm(string dataRoot)
    {
        _dataRoot = dataRoot;
        Text = "Silica Mod Inspector";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(920, 660);
        Size = new Size(1160, 800);
        BackColor = Background;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 9.5f);
        BuildLayout();
        Shown += async (_, _) => await ScanAsync();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(18, 14, 18, 14),
            BackColor = Background
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 142));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 64));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 36));
        Controls.Add(root);

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildSummary(), 0, 1);
        root.Controls.Add(BuildResults(), 0, 2);
        root.Controls.Add(BuildLog(), 0, 3);
    }

    private Control BuildHeader()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var title = new Label
        {
            Text = "Silica Mod Inspector",
            Font = new Font("Segoe UI Semibold", 21, FontStyle.Bold),
            ForeColor = Ink,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        panel.Controls.Add(title, 0, 0);

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _rescan.Text = "Rescan";
        _rescan.Click += async (_, _) => await ScanAsync();
        _copy.Text = "Copy results";
        _copy.Enabled = false;
        _copy.Click += (_, _) => CopyResults();
        _openArchive.Text = "Open archive";
        _openArchive.Enabled = false;
        _openArchive.Click += (_, _) => OpenArchive();
        _configure.Text = "Configure paths";
        _configure.Click += async (_, _) => await ConfigurePathsAsync();
        foreach (var button in new[] { _rescan, _copy, _openArchive, _configure })
        {
            button.AutoSize = true;
            button.Height = 34;
            button.Margin = new Padding(5, 5, 0, 0);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(194, 207, 216);
            button.BackColor = Color.White;
            button.ForeColor = Ink;
            button.Padding = new Padding(8, 2, 8, 2);
            buttons.Controls.Add(button);
        }
        panel.Controls.Add(buttons, 1, 0);

        _scanState.Text = "Starting first scan…";
        _scanState.ForeColor = Muted;
        _scanState.Dock = DockStyle.Fill;
        _scanState.TextAlign = ContentAlignment.MiddleLeft;
        panel.Controls.Add(_scanState, 0, 1);
        _progress.Dock = DockStyle.Fill;
        _progress.Visible = true;
        _progress.Style = ProgressBarStyle.Marquee;
        _progress.MarqueeAnimationSpeed = 30;
        _progress.MarqueeAnimationSpeed = 24;
        _progress.Width = 190;
        panel.Controls.Add(_progress, 1, 1);
        return panel;
    }

    private Control BuildSummary()
    {
        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = new Padding(0, 2, 0, 10) };
        for (var i = 0; i < 5; i++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        cards.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        cards.Controls.Add(SummaryCard("CLIENT BUILD", _clientBuild, "Checking installation"), 0, 0);
        cards.Controls.Add(SummaryCard("SERVER BUILD", _serverBuild, "Checking installation"), 1, 0);
        cards.Controls.Add(SummaryCard("GAME UPDATE", _updateState, "Comparing scan history"), 2, 0);
        cards.Controls.Add(SummaryCard("MODS INSPECTED", _modCount, "Waiting for scan"), 3, 0);
        cards.Controls.Add(SummaryCard("NEED ATTENTION", _issueCount, "Static findings"), 4, 0);
        return cards;
    }

    private static Control SummaryCard(string heading, Label value, string initial)
    {
        var card = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 0, 9, 0), Padding = new Padding(12, 8, 8, 6) };
        var title = new Label { Text = heading, Dock = DockStyle.Top, Height = 22, ForeColor = Muted, Font = new Font("Segoe UI", 8.3f, FontStyle.Bold) };
        value.Text = initial;
        value.Dock = DockStyle.Fill;
        value.ForeColor = Ink;
        value.Font = new Font("Segoe UI Semibold", 12, FontStyle.Bold);
        value.AutoEllipsis = true;
        value.TextAlign = ContentAlignment.MiddleLeft;
        card.Controls.Add(value);
        card.Controls.Add(title);
        return card;
    }

    private Control BuildResults()
    {
        var group = new GroupBox { Text = "Mod results  ·  select a row and double-click for findings", Dock = DockStyle.Fill, ForeColor = Ink, Padding = new Padding(10, 12, 10, 8) };
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.AutoGenerateColumns = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.BackgroundColor = Color.White;
        _grid.BorderStyle = BorderStyle.None;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(234, 241, 245), ForeColor = Ink, Font = new Font("Segoe UI", 9, FontStyle.Bold), Padding = new Padding(5, 2, 5, 2) };
        _grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.White, ForeColor = Ink, SelectionBackColor = Color.FromArgb(221, 239, 247), SelectionForeColor = Ink, Padding = new Padding(5, 4, 5, 4), WrapMode = DataGridViewTriState.True };
        _grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(249, 251, 252) };
        _grid.RowTemplate.Height = 46;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;
        AddColumn("Name", nameof(DesktopMod.Name), 1.1f);
        AddColumn("Side", nameof(DesktopMod.Side), 0.75f);
        AddColumn("Source / build", nameof(DesktopMod.SourceBuild), 1.1f);
        AddColumn("Deployment", nameof(DesktopMod.Deployment), 0.9f);
        AddColumn("Game API", nameof(DesktopMod.Api), 0.9f);
        _grid.Columns[4].DefaultCellStyle.Font = new Font(_grid.Font, FontStyle.Bold);
        AddColumn("Issues", nameof(DesktopMod.Issues), 1.3f);
        AddColumn("Recommended action", nameof(DesktopMod.Action), 1.35f);
        _grid.CellFormatting += FormatSeverity;
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) ShowSelectedDetails(); };
        _grid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; ShowSelectedDetails(); } };
        group.Controls.Add(_grid);
        return group;
    }

    private void AddColumn(string heading, string property, float weight)
    {
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = heading, DataPropertyName = property, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
    }

    private static void FormatSeverity(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (sender is not DataGridView grid || e.RowIndex < 0 || grid.Rows[e.RowIndex].DataBoundItem is not DesktopMod mod) return;
        e.CellStyle!.ForeColor = mod.Severity switch
        {
            DesktopSeverity.Incompatible => Color.FromArgb(162, 46, 42),
            DesktopSeverity.Warning => Color.FromArgb(147, 91, 13),
            DesktopSeverity.Unavailable => Muted,
            _ => Ink
        };
        if (e.ColumnIndex == 4 && mod.Severity == DesktopSeverity.Clear) e.CellStyle.ForeColor = Color.FromArgb(37, 112, 76);

    }

    private Control BuildLog()
    {
        var group = new GroupBox { Text = "Scan log", Dock = DockStyle.Fill, ForeColor = Ink, Padding = new Padding(10, 12, 10, 8), Margin = new Padding(0, 10, 0, 0) };
        _log.Dock = DockStyle.Fill;
        _log.ReadOnly = true;
        _log.BorderStyle = BorderStyle.None;
        _log.BackColor = Color.White;
        _log.ForeColor = Color.FromArgb(55, 69, 82);
        _log.Font = new Font("Consolas", 9);
        _log.DetectUrls = false;
        _log.WordWrap = false;
        group.Controls.Add(_log);
        return group;
    }

    private async Task ScanAsync()
    {
        if (_scanning) return;
        _scanning = true;
        SetControlsBusy(true);
        _lastResult = null;
        _grid.DataSource = null;
        _log.Clear();
        SetLog("Starting read-only scan…");
        _scanState.Text = "Scanning local sources, builds and installed mods…";
        _progress.Visible = true;
        _progress.Style = ProgressBarStyle.Marquee;
        _progress.MarqueeAnimationSpeed = 30;
        try
        {
            var result = await Task.Run(() => DesktopScan.Run(_dataRoot, message =>
                BeginInvoke(new Action(() => SetLog(message)))));
            _lastResult = result;
            _grid.DataSource = result.Mods.ToList();
            _clientBuild.Text = DisplayBuild(result.ClientBuild);
            _serverBuild.Text = DisplayBuild(result.ServerBuild);
            _updateState.Text = result.GameUpdates;
            _modCount.Text = result.Mods.Count.ToString();
            _issueCount.Text = result.Mods.Count(m => m.Severity is DesktopSeverity.Warning or DesktopSeverity.Incompatible).ToString();
            _scanState.Text = result.NoInstallation ? "No Silica installation was found. Use Configure paths to select its folder."
                : result.Failed ? "Scan finished with errors. Review findings and log."
                : result.PathWarnings > 0 ? $"Scan complete with {result.PathWarnings} path warning(s). See the scan log or Configure paths."
                : "Scan complete. Static results do not prove runtime compatibility.";

            _openArchive.Enabled = !string.IsNullOrWhiteSpace(result.ArchivePath) && Directory.Exists(result.ArchivePath);
            _copy.Enabled = !string.IsNullOrWhiteSpace(result.Report);
        }
        catch (Exception ex)
        {
            _scanState.Text = $"Scan failed: {ex.Message}";
            SetLog($"ERROR: {ex.Message}");
            _updateState.Text = "Scan failed";
        }
        finally
        {
            _progress.Style = ProgressBarStyle.Blocks;
            _progress.MarqueeAnimationSpeed = 0;
            _progress.Visible = false;
            SetControlsBusy(false);
            _scanning = false;
        }
    }

    private async Task ConfigurePathsAsync()
    {
        if (_scanning) return;
        try
        {
            using var dialog = new PathSettingsForm(_dataRoot, _lastResult?.AutomaticOutputs ?? []);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            SetLog($"Could not open path settings: {ex.Message}");
            return;
        }

        await ScanAsync();
    }

    private void SetControlsBusy(bool busy)
    {
        _rescan.Enabled = !busy;
        _configure.Enabled = !busy;
        _copy.Enabled = !busy && _lastResult is not null && !string.IsNullOrWhiteSpace(_lastResult.Report);
        _openArchive.Enabled = !busy && _lastResult is not null && Directory.Exists(_lastResult.ArchivePath);
    }

    private static string DisplayBuild(string value) => string.IsNullOrWhiteSpace(value) ? "Not detected" : value;

    private void SetLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private void CopyResults()
    {
        if (_lastResult is null || string.IsNullOrWhiteSpace(_lastResult.Report)) return;
        try
        {
            Clipboard.SetText(_lastResult.Report);
            SetLog("Results copied to clipboard.");
        }
        catch (Exception ex) when (ex is ExternalException or ThreadStateException)
        {
            SetLog($"Could not copy results: {ex.Message}");
        }
    }

    private void OpenArchive()
    {
        if (_lastResult is null || string.IsNullOrWhiteSpace(_lastResult.ArchivePath)) return;
        try
        {
            var folder = Directory.Exists(_lastResult.ArchivePath)
                ? _lastResult.ArchivePath
                : Path.GetDirectoryName(_lastResult.ArchivePath);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) throw new DirectoryNotFoundException("Archive folder is not available.");
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetLog($"Could not open archive folder: {ex.Message}");
        }
    }

    private void ShowSelectedDetails()
    {
        if (_grid.CurrentRow?.DataBoundItem is not DesktopMod mod) return;
        using var dialog = new Form
        {
            Text = $"{mod.Name} — details",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(760, 520),
            MinimumSize = new Size(600, 400),
            BackColor = Color.White,
            Font = Font
        };
        var text = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = Color.White,
            ForeColor = Ink,
            Font = new Font("Consolas", 9.5f),
            WordWrap = true,
            Text = $"{mod.Name} — {mod.Side}\r\n\r\n" +
                   $"Static severity: {mod.Severity}\r\n" +
                   $"Source / build: {mod.SourceBuild}\r\n" +
                   $"Deployment: {mod.Deployment}\r\n" +
                   $"Game API: {mod.Api}\r\n" +
                   $"Issues: {mod.Issues}\r\n" +
                   $"Recommended action: {mod.Action}\r\n\r\n" +
                   $"Details\r\n{mod.Details}"
        };
        var close = new Button { Text = "Close", DialogResult = DialogResult.OK, AutoSize = true, Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(8) };
        footer.Controls.Add(close);
        close.Location = new Point(footer.Width - close.Width - 10, 8);
        close.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        dialog.AcceptButton = close;
        dialog.CancelButton = close;
        dialog.Controls.Add(text);
        dialog.Controls.Add(footer);
        dialog.ShowDialog(this);
    }
}
