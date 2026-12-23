using System.IO;
using AndroidEmulatorPlus.Services;
using Xunit;

namespace AndroidEmulatorPlus.Tests;

public class AvdNameSafetyTests
{
    [Theory]
    [InlineData("Pixel_8_API_35")]
    [InlineData("test.avd-copy_1")]
    public void IsSafeAvdName_accepts_supported_names(string value)
    {
        Assert.True(AvdService.IsSafeAvdName(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Pixel 8")]
    [InlineData("../Pixel")]
    [InlineData("Pixel\\8")]
    [InlineData("Pixel;del")]
    public void IsSafeAvdName_rejects_path_and_shell_syntax(string value)
    {
        Assert.False(AvdService.IsSafeAvdName(value));
    }

    [Fact]
    public async Task Creating_an_AVD_never_forces_and_refuses_a_name_in_use()
    {
        var root = Directory.CreateTempSubdirectory("aep-create-").FullName;
        try
        {
            string bin = Path.Combine(root, "cmdline-tools", "latest", "bin"), home = Path.Combine(root, "avd"), seen = Path.Combine(bin, "seen.txt");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "avdmanager.bat"), "@>\"%~dp0seen.txt\" echo %*\r\n");
            Directory.CreateDirectory(Path.Combine(home, "Pixel.avd"));
            var data = Path.Combine(home, "Pixel.avd", "userdata-qemu.img");
            File.WriteAllText(data, "my apps");
            File.WriteAllText(Path.Combine(home, "Listed.ini"), "path=elsewhere");
            var log = new LogService();
            var avds = new AvdService(new SdkLocator(root, home), log);

            foreach (var taken in new[] { "Pixel", "pixel", "Listed" })
            {
                var refused = await avds.CreateAsync(taken, "system-images;android-35;google_apis;x86_64");
                Assert.False(refused.Success);
                Assert.Contains("already in use", refused.Combined);
            }
            var template = new AvdTemplate { Name = "t", SystemImage = "system-images;android-35;google_apis;x86_64" };
            Assert.False(await new AvdTemplateService(avds, log).ApplyTemplateAsync("Pixel", template));
            Assert.False(File.Exists(seen));
            Assert.Equal("my apps", File.ReadAllText(data));

            Assert.True((await avds.CreateAsync("Fresh", "system-images;android-35;google_apis;x86_64")).Success);
            Assert.Equal("create avd -n Fresh -k system-images;android-35;google_apis;x86_64 -d pixel_7", File.ReadAllText(seen).Trim());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("default_boot")]
    [InlineData("Before install")]
    [InlineData("release-2026.05")]
    public void IsSafeSnapshotName_accepts_supported_names(string value)
    {
        Assert.True(SnapshotService.IsSafeSnapshotName(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../snap")]
    [InlineData("snap\\name")]
    [InlineData("snap;rm")]
    public void IsSafeSnapshotName_rejects_path_and_shell_syntax(string value)
    {
        Assert.False(SnapshotService.IsSafeSnapshotName(value));
    }
}
