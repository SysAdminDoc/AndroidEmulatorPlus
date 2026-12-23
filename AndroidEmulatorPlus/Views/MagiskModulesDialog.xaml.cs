using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AndroidEmulatorPlus.Services;

namespace AndroidEmulatorPlus.Views;

public partial class MagiskModulesDialog : Window
{
    private readonly MagiskService _svc;
    private readonly string _serial;
    private readonly AppLifetime _lifetime;
    private MagiskModuleCatalogEntry? _selected;
    private bool _busy;

    public MagiskModulesDialog(MagiskService svc, string serial, AppLifetime lifetime)
    {
        _svc = svc;
        _serial = serial;
        _lifetime = lifetime;
        InitializeComponent();
        TargetText.Text = $"Connected to {serial}. Module changes need a cold-boot of the emulator to take effect.";
        CatalogList.ItemsSource = _svc.Catalog;
        Loaded += (_, _) => _lifetime.Track(RefreshInstalledAsync());
    }

    private async Task RefreshInstalledAsync()
    {
        StatusText.Text = "Querying magisk module list…";
        try
        {
            var list = await _svc.ListInstalledAsync(_serial, _lifetime.Stopping);
            InstalledList.ItemsSource = list;
            StatusText.Text = list.Count == 0
                ? "No modules installed."
                : $"{list.Count} module(s) installed.";
        }
        catch (System.Exception ex) { StatusText.Text = "Error: " + ex.Message; }
    }

    private void CatalogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _selected = CatalogList.SelectedItem as MagiskModuleCatalogEntry;

    private void OpenHomepage_Click(object sender, RoutedEventArgs e)
    {
        if (_selected?.Homepage is null) { StatusText.Text = "Select a module first."; return; }
        try { Process.Start(new ProcessStartInfo(_selected.Homepage) { UseShellExecute = true }); }
        catch (System.Exception ex) { StatusText.Text = "Open failed: " + ex.Message; }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        InstallCatalogBtn.IsEnabled = !busy;
        InstallZipBtn.IsEnabled = !busy;
        ToggleBtn.IsEnabled = !busy;
        RemoveBtn.IsEnabled = !busy;
    }

    private void InstallCatalog_Click(object sender, RoutedEventArgs e) => _lifetime.Track(InstallCatalogAsync());

    private async Task InstallCatalogAsync()
    {
        if (_busy) return;
        if (_selected is null) { StatusText.Text = "Select a module first."; return; }
        SetBusy(true);
        StatusText.Text = $"Installing {_selected.Name}…";
        try
        {
            var ok = await _svc.InstallCatalogEntryAsync(_serial, _selected, _lifetime.Stopping);
            StatusText.Text = ok ? $"{_selected.Name} installed. Cold-boot the emulator." : "Install failed - see log.";
            if (ok) await RefreshInstalledAsync();
        }
        finally { SetBusy(false); }
    }

    private void InstallFromZip_Click(object sender, RoutedEventArgs e) => _lifetime.Track(InstallFromZipAsync());

    private async Task InstallFromZipAsync()
    {
        if (_busy) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Magisk module (*.zip)|*.zip|All files|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        SetBusy(true);
        StatusText.Text = $"Installing {Path.GetFileName(dlg.FileName)}…";
        try
        {
            var ok = await _svc.InstallFromZipAsync(_serial, dlg.FileName, _lifetime.Stopping);
            StatusText.Text = ok ? "Installed. Cold-boot the emulator." : "Install failed - see log.";
            if (ok) await RefreshInstalledAsync();
        }
        finally { SetBusy(false); }
    }

    private void RefreshInstalled_Click(object sender, RoutedEventArgs e) => _lifetime.Track(RefreshInstalledAsync());

    private void Toggle_Click(object sender, RoutedEventArgs e) => _lifetime.Track(ToggleAsync());

    private async Task ToggleAsync()
    {
        if (_busy) return;
        if (InstalledList.SelectedItem is not InstalledMagiskModule m) { StatusText.Text = "Select an installed module first."; return; }
        SetBusy(true);
        StatusText.Text = $"{(m.Enabled ? "Disabling" : "Enabling")} {m.Id}…";
        try
        {
            var ok = await _svc.SetEnabledAsync(_serial, m.Id, !m.Enabled, _lifetime.Stopping);
            StatusText.Text = ok ? "Toggled. Cold-boot to apply." : "Toggle failed - see log.";
            if (ok) await RefreshInstalledAsync();
        }
        finally { SetBusy(false); }
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => _lifetime.Track(RemoveAsync());

    private async Task RemoveAsync()
    {
        if (_busy) return;
        if (InstalledList.SelectedItem is not InstalledMagiskModule m) { StatusText.Text = "Select an installed module first."; return; }
        var ok = ConfirmDialog.Show(this,
            header: $"Remove module '{m.Name}'?",
            body: "Marks the module for removal. The actual delete happens on the next cold-boot of the emulator.",
            detail: $"id:      {m.Id}\nversion: {m.Version}",
            confirmButtonText: "Mark for removal");
        if (!ok) return;
        SetBusy(true);
        try
        {
            await _svc.RemoveAsync(_serial, m.Id, _lifetime.Stopping);
            await RefreshInstalledAsync();
        }
        finally { SetBusy(false); }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
