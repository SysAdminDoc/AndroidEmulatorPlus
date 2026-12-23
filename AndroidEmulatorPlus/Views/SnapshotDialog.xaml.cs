using System.Windows;
using AndroidEmulatorPlus.Services;

namespace AndroidEmulatorPlus.Views;

public partial class SnapshotDialog : Window
{
    private readonly SnapshotService _svc;
    private readonly string _avdName;
    private readonly string? _serial;
    private readonly AppLifetime _lifetime;
    private bool _busy;

    public SnapshotDialog(SnapshotService svc, string avdName, string? runningSerial, AppLifetime lifetime)
    {
        _svc = svc;
        _avdName = avdName;
        _serial = runningSerial;
        _lifetime = lifetime;
        InitializeComponent();
        HeaderText.Text = $"Snapshots for '{avdName}'";
        Refresh();
        UpdateStatus();
        SetBusy(false);
    }

    private void Refresh()
    {
        List.ItemsSource = _svc.List(_avdName);
    }

    private void UpdateStatus()
    {
        if (_serial is null) StatusText.Text = "Save and Load need this AVD to be running.";
        else StatusText.Text = $"Connected via {_serial}.";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SaveBtn.IsEnabled = LoadBtn.IsEnabled = !busy && _serial is not null;
        DeleteBtn.IsEnabled = !busy;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _lifetime.Track(SaveAsync());

    private async Task SaveAsync()
    {
        if (_busy || _serial is null) return;
        var name = (SaveNameBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(name)) { StatusText.Text = "Enter a snapshot name."; return; }
        if (!SnapshotService.IsSafeSnapshotName(name))
        {
            StatusText.Text = "Snapshot names can have letters, digits, spaces, '.', '_' and '-', and can't start or end with a dot.";
            return;
        }
        SetBusy(true);
        StatusText.Text = $"Saving snapshot '{name}'…";
        try
        {
            var problem = await _svc.SaveAsync(_avdName, _serial, name);
            StatusText.Text = problem is null ? $"Snapshot '{name}' saved." : $"'{name}' wasn't saved. {problem}";
            Refresh();
        }
        finally { SetBusy(false); }
    }

    private void Load_Click(object sender, RoutedEventArgs e) => _lifetime.Track(LoadAsync());

    private async Task LoadAsync()
    {
        if (_busy || _serial is null) return;
        if (List.SelectedItem is not Snapshot snap) { StatusText.Text = "Select a snapshot first."; return; }
        SetBusy(true);
        StatusText.Text = $"Loading '{snap.Name}'…";
        try
        {
            var problem = await _svc.LoadAsync(_serial, snap.Name);
            StatusText.Text = problem is null ? $"Loaded '{snap.Name}'." : $"'{snap.Name}' wasn't loaded. {problem}";
        }
        finally { SetBusy(false); }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (List.SelectedItem is not Snapshot snap) { StatusText.Text = "Select a snapshot first."; return; }
        var ok = ConfirmDialog.Show(
            owner: this,
            header: $"Delete snapshot '{snap.Name}'?",
            body: "This deletes the snapshot folder. The AVD continues running; only the saved state is removed.",
            detail: $"Folder: {snap.Folder}\nSize:   {snap.SizeBytes / 1024 / 1024} MB",
            confirmButtonText: "Delete snapshot");
        if (!ok) return;
        StatusText.Text = _svc.Delete(_avdName, snap.Name) ? $"'{snap.Name}' deleted." : $"'{snap.Name}' couldn't be deleted.";
        Refresh();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
