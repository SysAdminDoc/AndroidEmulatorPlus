using AndroidEmulatorPlus.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AndroidEmulatorPlus.Models;

public sealed partial class AndroidApp : ObservableObject
{
    public required string Package { get; init; }
    public string? Label { get; init; }
    public string? VersionName { get; init; }
    public long VersionCode { get; init; }
    public bool IsSystem { get; init; }
    public bool IsDisabled { get; init; }

    [ObservableProperty] private long _dataSizeBytes;
    [ObservableProperty] private bool _isSelected;
    /// <summary>C-05: whether the source app allows backups; null until it's been read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackupNote), nameof(BackupNote), nameof(BackupNoteTip))]
    private BackupPolicyStatus? _backupPolicy;
    [ObservableProperty] private bool _migrateApk = true;
    [ObservableProperty] private bool _migrateInternal = true;
    [ObservableProperty] private bool _migrateExternal = true;
    [ObservableProperty] private bool _migrateObb = true;

    public bool HasBackupNote => BackupPolicy is BackupPolicyStatus.Disabled or BackupPolicyStatus.Unknown;
    public string BackupNote => BackupPolicy == BackupPolicyStatus.Disabled ? "No backup" : "Backup unknown";
    public string BackupNoteTip => BackupPolicy == BackupPolicyStatus.Disabled
        ? "android:allowBackup=\"false\"; restored data is usually rejected by the app"
        : "Couldn't read whether this app allows backups. Its internal data won't be copied unless you force it.";

    public string Display => string.IsNullOrEmpty(Label) ? Package : $"{Label} ({Package})";

    /// <summary>Tag rendered next to the package name (system / disabled / user).</summary>
    public string SourceTag => IsDisabled ? "disabled" : (IsSystem ? "system" : "user");

    public string SizeText => DataSizeBytes switch
    {
        <= 0 => "—",
        < 1024 => $"{DataSizeBytes} B",
        < 1024L * 1024 => $"{DataSizeBytes / 1024} KB",
        < 1024L * 1024 * 1024 => $"{DataSizeBytes / (1024 * 1024)} MB",
        _ => $"{DataSizeBytes / (1024L * 1024 * 1024)} GB",
    };

    partial void OnDataSizeBytesChanged(long value) => OnPropertyChanged(nameof(SizeText));
}
