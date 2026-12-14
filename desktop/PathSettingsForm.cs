using System.Drawing;

namespace Si.ModInspector;

/// <summary>Edits the optional search paths. Empty fields and lists leave discovery automatic.</summary>
internal sealed class PathSettingsForm : Form
{
    private const string Automatic = "Automatic";
    private const string Manual = "Manual";
    private const string SetByColumn = "setBy";
    private const string SideColumn = "side";
    private const string FolderColumn = "folder";
    private const string StatusColumn = "status";

    private static readonly Color Ink = Color.FromArgb(29, 42, 56);
    private static readonly Color Muted = Color.FromArgb(94, 109, 124);
    private static readonly Color Warning = Color.FromArgb(147, 91, 13);
    private static readonly Color Background = Color.FromArgb(245, 248, 250);

    private readonly string _dataRoot;
    private readonly GameObservation[] _automaticGames;
    private readonly TextBox _client = new() { Name = "clientFolder" };
    private readonly TextBox _server = new() { Name = "serverFolder" };
    private readonly Label _clientStatus = new() { Name = "clientStatus" };
    private readonly Label _serverStatus = new() { Name = "serverStatus" };
    private readonly Label _notice = new() { Name = "notice" };
    private readonly DataGridView _locations;
    private readonly DataGridView _sources;
    private readonly DataGridView _outputs;

    internal PathSettingsForm(string dataRoot, IReadOnlyList<CompiledOutputRoot> automaticOutputs)
    {
        _dataRoot = dataRoot;
        var (settings, problem) = SettingsStore.Load(dataRoot);
        var findings = new List<EvidenceFinding>();
        var libraries = DesktopDiscovery.SteamLibraries(findings);
        _automaticGames = [.. SteamReader.Read(libraries, []).Items];
        var effectiveGames = GameLocator.Locate(new ScanConfiguration
        {
            SchemaVersion = 1,
            SteamLibraries = settings.Locations,
            ClientInstallPath = settings.ClientInstallPath,
            DedicatedServerInstallPath = settings.DedicatedServerInstallPath
        }, libraries).Games;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Configure paths";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(860, 720);
        MinimumSize = new Size(720, 600);
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Background;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 9.5f);

        _locations = BuildGrid("locationsGrid", withSide: false);
        _sources = BuildGrid("sourcesGrid", withSide: false);
        _outputs = BuildGrid("outputsGrid", withSide: true);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(14, 10, 14, 10) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in new[] { 0, 0, 0, 33, 33, 34, 0 })
        {
            root.RowStyles.Add(height == 0 ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Percent, height));
        }

        _notice.Text = problem is null
            ? "All paths are optional. Leave them empty to use automatic discovery. Folders you add are searched as well as the automatic ones."
            : $"The saved settings could not be read: {problem} Saving replaces them and keeps a copy as {SettingsStore.BackupName}.";
        _notice.ForeColor = problem is null ? Muted : Warning;
        _notice.AutoSize = true;
        _notice.Dock = DockStyle.Fill;
        root.Controls.Add(_notice, 0, 0);
        root.Controls.Add(BuildInstallation("Silica client folder", SilicaSide.Client, _client, _clientStatus), 0, 1);
        root.Controls.Add(BuildInstallation("Dedicated server folder", SilicaSide.DedicatedServer, _server, _serverStatus), 0, 2);
        root.Controls.Add(BuildList("Steam libraries and other Silica locations", "locations", _locations,
            "Select a Steam library or a folder that holds Silica"), 0, 3);
        root.Controls.Add(BuildList("Mod source folders (optional)", "sources", _sources,
            "Select a folder that holds mod source code"), 0, 4);
        root.Controls.Add(BuildList("Compiled mod output folders (optional)", "outputs", _outputs,
            "Select a folder that holds compiled mod DLLs"), 0, 5);
        root.Controls.Add(BuildFooter(), 0, 6);
        Controls.Add(root);

        foreach (var library in libraries)
        {
            AddRow(_locations, false, library, null);
        }
        foreach (var source in DesktopDiscovery.SourceRoots(effectiveGames, dataRoot, findings))
        {
            AddRow(_sources, false, source, null);
        }
        foreach (var output in automaticOutputs)
        {
            AddRow(_outputs, false, output.Path, output.Side);
        }
        foreach (var location in settings.Locations)
        {
            AddRow(_locations, true, location, null);
        }
        foreach (var source in settings.SourceRoots)
        {
            AddRow(_sources, true, source, null);
        }
        foreach (var output in settings.CompiledOutputRoots)
        {
            AddRow(_outputs, true, output.Path, output.Side);
        }

        _client.Text = settings.ClientInstallPath ?? "";
        _server.Text = settings.DedicatedServerInstallPath ?? "";
        UpdateInstallation(SilicaSide.Client, _client, _clientStatus);
        UpdateInstallation(SilicaSide.DedicatedServer, _server, _serverStatus);
        ResumeLayout(false);
        PerformLayout();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        foreach (var grid in new[] { _locations, _sources, _outputs })
        {
            grid.CurrentCell = null;
            if (grid.Rows.Count > 0)
            {
                grid.FirstDisplayedScrollingRowIndex = 0;
            }
        }
        _client.Focus();
    }

    private Control BuildInstallation(string heading, SilicaSide side, TextBox box, Label status)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 3, Margin = new Padding(0, 8, 0, 0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (var i = 0; i < 3; i++)
        {
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        var title = Heading(heading);
        panel.Controls.Add(title, 0, 0);
        panel.SetColumnSpan(title, 2);

        box.Dock = DockStyle.Fill;
        box.PlaceholderText = "Automatic";
        box.AccessibleName = heading;
        box.TextChanged += (_, _) => UpdateInstallation(side, box, status);
        panel.Controls.Add(box, 0, 1);

        var browse = Button("Browse…", side == SilicaSide.Client ? "browseClient" : "browseServer");
        browse.Click += (_, _) =>
        {
            if (PickFolder($"Select the Silica {SteamReader.Label(side)} folder", box.Text) is { } folder)
            {
                box.Text = folder;
            }
        };
        panel.Controls.Add(browse, 1, 1);

        status.AutoSize = true;
        status.Dock = DockStyle.Fill;
        panel.Controls.Add(status, 0, 2);
        panel.SetColumnSpan(status, 2);
        return panel;
    }

    private void UpdateInstallation(SilicaSide side, TextBox box, Label status)
    {
        var path = PathChecks.Clean(box.Text);
        if (path.Length == 0)
        {
            var game = _automaticGames.First(item => item.Side == side);
            status.Text = game.InstallationPath is null
                ? "Automatic: not found."
                : $"Automatic: {game.InstallationPath} (build {game.BuildId ?? "unknown"})";
            status.ForeColor = Muted;
            return;
        }

        var check = PathChecks.Installation(side, path);
        status.Text = $"Manual: {check.Text}";
        status.ForeColor = check.Warning ? Warning : Muted;
    }

    private Control BuildList(string heading, string name, DataGridView grid, string prompt)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2, Margin = new Padding(0, 8, 0, 0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 3; i++)
        {
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        panel.Controls.Add(Heading(heading), 0, 0);
        var add = Button("Add…", name + "Add");
        var change = Button("Change…", name + "Change");
        var remove = Button("Remove", name + "Remove");
        panel.Controls.Add(add, 1, 0);
        panel.Controls.Add(change, 2, 0);
        panel.Controls.Add(remove, 3, 0);
        panel.Controls.Add(grid, 0, 1);
        panel.SetColumnSpan(grid, 4);

        void EnableRowButtons() => change.Enabled = remove.Enabled = grid.CurrentRow is { } row && IsManual(row);
        grid.CurrentCellChanged += (_, _) => EnableRowButtons();
        grid.RowsRemoved += (_, _) => EnableRowButtons();
        EnableRowButtons();

        add.Click += (_, _) =>
        {
            if (PickFolder(prompt, "") is { } folder)
            {
                var index = AddRow(grid, true, folder, grid.Columns.Contains(SideColumn) ? SilicaSide.DedicatedServer : null);
                grid.CurrentCell = grid.Rows[index].Cells[FolderColumn];
            }
        };
        change.Click += (_, _) =>
        {
            if (grid.CurrentRow is { } row && IsManual(row)
                && PickFolder(prompt, row.Cells[FolderColumn].Value as string ?? "") is { } folder)
            {
                row.Cells[FolderColumn].Value = folder;
            }
        };
        remove.Click += (_, _) =>
        {
            if (grid.CurrentRow is { } row && IsManual(row))
            {
                grid.Rows.Remove(row);
            }
        };
        return panel;
    }

    private DataGridView BuildGrid(string name, bool withSide)
    {
        var grid = new DataGridView
        {
            Name = name,
            AccessibleName = name,
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            EnableHeadersVisualStyles = false
        };
        grid.ColumnHeadersDefaultCellStyle.BackColor = grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(234, 241, 245);
        grid.ColumnHeadersDefaultCellStyle.ForeColor = grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Ink;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(221, 239, 247);
        grid.DefaultCellStyle.SelectionForeColor = Ink;

        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = SetByColumn, HeaderText = "Set by", ReadOnly = true, FillWeight = 13 });
        if (withSide)
        {
            var side = new DataGridViewComboBoxColumn { Name = SideColumn, HeaderText = "Side", FillWeight = 11, FlatStyle = FlatStyle.Flat };
            side.Items.AddRange("Client", "Server");
            grid.Columns.Add(side);
        }
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = FolderColumn, HeaderText = "Folder", FillWeight = 82 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = StatusColumn, HeaderText = "Status", ReadOnly = true, FillWeight = 24 });
        grid.ShowCellToolTips = true;
        foreach (DataGridViewColumn column in grid.Columns)
        {
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
        }

        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.CurrentCell is DataGridViewComboBoxCell)
            {
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
        grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && grid.Columns[e.ColumnIndex].Name == FolderColumn && IsManual(grid.Rows[e.RowIndex]))
            {
                UpdateRowStatus(grid, grid.Rows[e.RowIndex]);
            }
        };
        return grid;
    }

    private int AddRow(DataGridView grid, bool manual, string folder, SilicaSide? side)
    {
        // The user's own folders stay above the automatic ones, which can be a long list.
        var index = manual ? grid.Rows.Cast<DataGridViewRow>().Count(IsManual) : grid.Rows.Count;
        grid.Rows.Insert(index, 1);
        var row = grid.Rows[index];
        row.Cells[SetByColumn].Value = manual ? Manual : Automatic;
        if (grid.Columns.Contains(SideColumn))
        {
            row.Cells[SideColumn].Value = side == SilicaSide.Client ? "Client" : "Server";
        }
        row.Cells[FolderColumn].Value = folder;

        if (manual)
        {
            UpdateRowStatus(grid, row);
        }
        else
        {
            row.ReadOnly = true;
            row.DefaultCellStyle.ForeColor = Muted;
            row.DefaultCellStyle.SelectionForeColor = Muted;
            row.Cells[StatusColumn].Value = "Found";
            if (grid.Columns.Contains(SideColumn))
            {
                ((DataGridViewComboBoxCell)row.Cells[SideColumn]).DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing;
            }
        }
        row.Cells[FolderColumn].ToolTipText = folder;
        return index;
    }

    private void UpdateRowStatus(DataGridView grid, DataGridViewRow row)
    {
        var path = PathChecks.Clean(row.Cells[FolderColumn].Value as string);
        var check = path.Length == 0 ? new PathStatus(false, "Empty, not saved")
            : grid == _locations ? PathChecks.Location(path)
            : grid == _sources ? PathChecks.SourceFolder(path)
            : PathChecks.OutputFolder(path);
        var status = row.Cells[StatusColumn];
        status.Value = check.Text;
        status.ToolTipText = check.Text;
        status.Style.ForeColor = status.Style.SelectionForeColor = check.Warning ? Warning : Ink;
        row.Cells[FolderColumn].ToolTipText = path;
    }

    private Control BuildFooter()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 10, 0, 0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var reset = Button("Use automatic discovery", "useAutomatic");
        reset.Click += (_, _) => UseAutomaticDiscovery();
        var save = Button("Save and rescan", "save");
        save.Click += (_, _) => Save();
        var cancel = Button("Cancel", "cancel");
        cancel.DialogResult = DialogResult.Cancel;
        panel.Controls.Add(reset, 0, 0);
        panel.Controls.Add(save, 2, 0);
        panel.Controls.Add(cancel, 3, 0);
        AcceptButton = save;
        CancelButton = cancel;
        return panel;
    }

    private void UseAutomaticDiscovery()
    {
        _client.Text = "";
        _server.Text = "";
        foreach (var grid in new[] { _locations, _sources, _outputs })
        {
            grid.CancelEdit();
            foreach (var row in grid.Rows.Cast<DataGridViewRow>().Where(IsManual).ToArray())
            {
                grid.Rows.Remove(row);
            }
        }
        _notice.ForeColor = Warning;
        _notice.Text = "Custom paths cleared. Select Save and rescan to apply, or Cancel to keep your saved paths.";
    }

    private void Save()
    {
        foreach (var grid in new[] { _locations, _sources, _outputs })
        {
            grid.EndEdit();
        }

        var problems = new List<string>();
        var client = Checked("Silica client folder", _client.Text);
        var server = Checked("Dedicated server folder", _server.Text);
        var locations = Folders(_locations, "Steam libraries and other Silica locations");
        var sources = Folders(_sources, "Mod source folders");
        var outputs = _outputs.Rows.Cast<DataGridViewRow>().Where(IsManual)
            .Select(row => (Side: row.Cells[SideColumn].Value as string == "Client" ? SilicaSide.Client : SilicaSide.DedicatedServer,
                Path: Checked("Compiled mod output folders", row.Cells[FolderColumn].Value as string)))
            .Where(item => item.Path is not null)
            .Select(item => new CompiledOutputRoot { Side = item.Side, Path = item.Path! })
            .Distinct().ToArray();

        if (problems.Count > 0)
        {
            MessageBox.Show(this, "Correct these paths before saving.\r\n\r\n" + string.Join("\r\n", problems),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            SettingsStore.Save(_dataRoot, new(client, server, locations, sources, outputs));
        }
        catch (Exception ex) when (ScanFiles.IsAccessError(ex))
        {
            MessageBox.Show(this, $"The settings could not be saved. {ex.Message}\r\n\r\nMove the application to a folder you can write to.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        DialogResult = DialogResult.OK;

        string? Checked(string field, string? text)
        {
            var path = PathChecks.Clean(text);
            if (path.Length == 0)
            {
                return null;
            }
            if (PathChecks.Syntax(path) is { } problem)
            {
                problems.Add($"{field}: {path}\r\n    {problem}");
            }
            return path;
        }

        string[] Folders(DataGridView grid, string field) => [.. grid.Rows.Cast<DataGridViewRow>().Where(IsManual)
            .Select(row => Checked(field, row.Cells[FolderColumn].Value as string))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool IsManual(DataGridViewRow row) => row.Cells[SetByColumn].Value as string == Manual;

    private string? PickFolder(string prompt, string current)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = prompt,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        var start = PathChecks.Clean(current);
        if (start.Length > 0 && Directory.Exists(start))
        {
            dialog.InitialDirectory = start;
        }
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    private static Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold)
    };

    private static Button Button(string text, string name)
    {
        var button = new Button
        {
            Text = text,
            Name = name,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Ink,
            Padding = new Padding(6, 0, 6, 0),
            Margin = new Padding(5, 0, 0, 3)
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(194, 207, 216);
        return button;
    }
}
