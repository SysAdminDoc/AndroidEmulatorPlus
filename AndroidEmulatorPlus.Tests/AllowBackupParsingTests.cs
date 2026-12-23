using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

/// <summary>
/// Verifies the parsing logic MigrationService uses against several known
/// shapes of <c>pm dump</c> output. An unreadable dump remains unknown so
/// migration never silently treats it as permission.
/// </summary>
public class AllowBackupParsingTests
{
    private static BackupPolicyStatus Parse(string pmDump) => MigrationService.ParseBackupPolicy(pmDump);

    [Fact]
    public void Flags_line_with_ALLOW_BACKUP_returns_allowed()
    {
        var dump = @"
Packages:
  Package [com.example.app] (1234):
    userId=10100
    flags=[ ALLOW_BACKUP ALLOW_CLEAR_USER_DATA HAS_CODE ]
";
        Assert.Equal(BackupPolicyStatus.Allowed, Parse(dump));
    }

    [Fact]
    public void Flags_line_without_ALLOW_BACKUP_returns_disabled_when_followed_by_allowBackup_equals()
    {
        var dump = @"
Packages:
  Package [com.example.banking] (1234):
    flags=[ HAS_CODE ]
    allowBackup=false
";
        Assert.Equal(BackupPolicyStatus.Disabled, Parse(dump));
    }

    [Fact]
    public void Flags_line_without_ALLOW_BACKUP_returns_disabled_standalone()
    {
        var dump = @"
Packages:
  Package [com.example.banking] (1234):
    flags=[ HAS_CODE ALLOW_CLEAR_USER_DATA ]
";
        Assert.Equal(BackupPolicyStatus.Disabled, Parse(dump));
    }

    [Fact]
    public void Newer_aosp_allowBackup_true_explicit()
    {
        var dump = "allowBackup=true";
        Assert.Equal(BackupPolicyStatus.Allowed, Parse(dump));
    }

    [Fact]
    public void Empty_dump_is_unknown_and_not_allowed()
    {
        Assert.Equal(BackupPolicyStatus.Unknown, Parse(""));
    }
}
