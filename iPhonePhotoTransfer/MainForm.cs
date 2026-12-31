namespace iPhonePhotoTransfer;

public sealed class MainForm : Form
{
    [STAThread]
    private static void Main() { ApplicationConfiguration.Initialize(); Application.Run(new MainForm()); }

    private readonly ComboBox _devices = new() { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly TextBox _dest = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPhone Imports") };
    private readonly Button _browse = new() { Text = "Browse...", AutoSize = true };
    private readonly Button _transfer = new() { Text = "Transfer", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, Enabled = false };
    private readonly CheckBox _convertHeic = new() { Text = "Convert HEIC to JPG", Checked = true, AutoSize = true, Margin = new Padding(12, 5, 0, 0) };
    private readonly ProgressBar _progress = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 24 };
    private readonly Label _status = new() { AutoSize = true, Text = "Connect an unlocked iPhone via USB and click Refresh." };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, MaxLength = 0, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
    private CancellationTokenSource? _cts;

    public MainForm()
    {
        Text = "iPhone Photo Transfer";
        MinimumSize = new Size(560, 380);
        Size = new Size(640, 440);
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 3, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        for (var i = 0; i < 5; i++) layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));

        var actions = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 4) };
        actions.Controls.AddRange([_transfer, _cancel, _convertHeic]);

        layout.Controls.Add(new Label { Text = "Device:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(_devices, 1, 0);
        layout.Controls.Add(_refresh, 2, 0);
        layout.Controls.Add(new Label { Text = "Destination:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        layout.Controls.Add(_dest, 1, 1);
        layout.Controls.Add(_browse, 2, 1);
        layout.Controls.Add(actions, 1, 2);
        layout.Controls.Add(_progress, 0, 3); layout.SetColumnSpan(_progress, 3);
        layout.Controls.Add(_status, 0, 4); layout.SetColumnSpan(_status, 3);
        layout.Controls.Add(_log, 0, 5); layout.SetColumnSpan(_log, 3);
        Controls.Add(layout);

        _refresh.Click += (_, _) => RefreshDevices();
        _browse.Click += (_, _) => { using var d = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = "Select destination folder", InitialDirectory = Directory.Exists(_dest.Text) ? _dest.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) }; if (d.ShowDialog(this) == DialogResult.OK) _dest.Text = d.SelectedPath; };
        _transfer.Click += async (_, _) => await StartTransferAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();
        Load += (_, _) => RefreshDevices();
        FormClosing += (_, _) => _cts?.Cancel();
    }

    private void RefreshDevices()
    {
        try
        {
            var list = PhotoTransferService.ListDevices();
            _devices.Items.Clear();
            _devices.Items.AddRange([.. list]);
            var idx = list.FindIndex(d => d.DisplayName.Contains("iPhone", StringComparison.OrdinalIgnoreCase));
            if (list.Count > 0) { _devices.SelectedIndex = idx >= 0 ? idx : 0; _status.Text = $"Found {list.Count} device(s). Ready to transfer."; }
            else _status.Text = "No USB devices found. Unlock iPhone, trust this PC, and click Refresh.";
        }
        catch (Exception ex) { Log($"ERROR listing devices: {ex.Message}"); }
    }

    private async Task StartTransferAsync()
    {
        if (_devices.SelectedItem is not DeviceItem device) { MessageBox.Show(this, "Please select a connected device first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var destRoot = _dest.Text.Trim();
        if (string.IsNullOrWhiteSpace(destRoot)) { MessageBox.Show(this, "Please choose a destination folder.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        try { Directory.CreateDirectory(destRoot); }
        catch (Exception ex) { MessageBox.Show(this, $"Invalid destination folder: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

        SetBusy(true);
        _log.Clear();
        _progress.Style = ProgressBarStyle.Marquee;
        _cts = new CancellationTokenSource();

        var progress = new Progress<TransferProgress>(p =>
        {
            if (IsDisposed) return;
            if (p.Total > 0) { _progress.Style = ProgressBarStyle.Continuous; _progress.Maximum = p.Total; _progress.Value = Math.Min(p.Processed, p.Total); _status.Text = $"{p.StatusText}  (Copied: {p.Copied} | Skipped: {p.Skipped} | Failed: {p.Failed})"; }
            else _status.Text = p.StatusText;
            if (!string.IsNullOrWhiteSpace(p.LogMessage)) Log(p.LogMessage);
        });

        try { await PhotoTransferService.TransferAsync(device.DeviceId, destRoot, _convertHeic.Checked, progress, _cts.Token); }
        catch (OperationCanceledException) { if (!IsDisposed) { _status.Text = "Transfer cancelled."; Log("Transfer cancelled by user."); } }
        catch (Exception ex) { if (!IsDisposed) { _status.Text = "Transfer failed."; Log($"ERROR: {ex.Message}"); MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); } }
        finally { _cts?.Dispose(); _cts = null; if (!IsDisposed) { _progress.Style = ProgressBarStyle.Continuous; SetBusy(false); } }
    }

    private void SetBusy(bool busy)
    {
        foreach (Control c in new Control[] { _devices, _refresh, _dest, _browse, _transfer, _convertHeic }) c.Enabled = !busy;
        _cancel.Enabled = busy;
    }

    private void Log(string msg) => _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
}
