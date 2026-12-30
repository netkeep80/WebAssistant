using WebAssistant.UpgradePreflight;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class NsisResidualInstallTests : IDisposable
{
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "wa-nsis-residual-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(sandbox, "WebAssistant");
    private string State => Path.Combine(sandbox, "config");

    public NsisResidualInstallTests()
    {
        Directory.CreateDirectory(sandbox);
        Directory.CreateDirectory(State);
    }

    [Fact]
    public void MissingRoot_DoesNotCreateBackup()
    {
        Assert.Null(NsisResidualInstall.PreserveRoot(Root, State));
        Assert.Single(Directory.GetFileSystemEntries(sandbox));
    }

    [Fact]
    public void ObservedAndUnknownResiduals_ArePreservedWithoutReuse()
    {
        Directory.CreateDirectory(Path.Combine(Root, "_win32"));
        var files = new Dictionary<string, byte[]>
        {
            ["_win32/twaindsm.dll"] = [0x4D, 0x5A, 0x01],
            ["err.txt"] = [0x01, 0x02, 0x03],
            ["unknown.bin"] = [0xFF, 0x00, 0xAB]
        };
        foreach (var pair in files)
            File.WriteAllBytes(Path.Combine(Root, pair.Key), pair.Value);
        var active = Path.Combine(State, "appsettings.json");
        File.WriteAllText(active, "preserved");
        var backup = Assert.IsType<string>(NsisResidualInstall.PreserveRoot(Root, State));
        Assert.StartsWith(Root + ".residual-", backup);
        Assert.False(Directory.Exists(Root));
        foreach (var pair in files)
            Assert.Equal(pair.Value, File.ReadAllBytes(Path.Combine(backup, pair.Key)));
        Assert.Equal("preserved", File.ReadAllText(active));
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "err.txt"), "second");
        var second = NsisResidualInstall.PreserveRoot(Root, State);
        Assert.NotEqual(backup, second);
        Assert.Equal(files["err.txt"], File.ReadAllBytes(Path.Combine(backup, "err.txt")));
    }

    [Fact]
    public void LegacyActiveConfigWithoutPreservedCopy_BlocksBeforeMove()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "appsettings.json"), "legacy");
        Assert.Throws<UpgradePreflightException>(() => NsisResidualInstall.PreserveRoot(Root, State));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(Root, "appsettings.json")));
        Assert.False(File.Exists(Path.Combine(State, "appsettings.json")));
    }

    [Fact]
    public void RootFile_BlocksWithoutMutation()
    {
        File.WriteAllText(Root, "not a directory");
        Assert.Throws<UpgradePreflightException>(() => NsisResidualInstall.PreserveRoot(Root, State));
        Assert.Equal("not a directory", File.ReadAllText(Root));
    }

    [Fact]
    public void ReparseRootAndChild_AreRejectedWithoutTouchingTarget()
    {
        if (OperatingSystem.IsWindows()) return; // Windows junction witness is in native lifecycle.
        var outside = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "sentinel"), "outside");
        Directory.CreateSymbolicLink(Root, outside);
        Assert.Throws<UpgradePreflightException>(() => NsisResidualInstall.PreserveRoot(Root, State));
        Directory.Delete(Root);
        Directory.CreateDirectory(Root);
        Directory.CreateSymbolicLink(Path.Combine(Root, "link"), outside);
        Assert.Throws<UpgradePreflightException>(() => NsisResidualInstall.PreserveRoot(Root, State));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "sentinel")));
        Directory.Delete(Path.Combine(Root, "link"));
    }

    [Fact]
    public void RemovalHintUsesOnlyOneVisibleRegisteredName()
    {
        Assert.Equal("Old name", NsisResidualInstall.RemovalName(["Old name", "OLD NAME"]));
        Assert.Null(NsisResidualInstall.RemovalName([]));
        Assert.Null(NsisResidualInstall.RemovalName(["First", "Second"]));
        Assert.Null(NsisResidualInstall.RemovalName(["\r\nNext line"]));
        Assert.Null(NsisResidualInstall.RemovalName([new string('x', 201)]));
    }

    [Fact]
    public void BundleOwnership_IsTechnicalIdentityNotDisplayName()
    {
        Assert.True(NsisResidualInstall.IsBundleOwner(new[] { "{00000000-0000-0000-0000-000000000000}", NsisResidualInstall.BundleUpgradeCode }));
        Assert.True(NsisResidualInstall.IsBundleOwner(NsisResidualInstall.BundleUpgradeCode.ToLowerInvariant()));
        Assert.False(NsisResidualInstall.IsBundleOwner("WebAssistant"));
        Assert.False(NsisResidualInstall.IsBundleOwner(null));
    }

    public void Dispose() => Directory.Delete(sandbox, recursive: true);
}
