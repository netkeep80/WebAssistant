using WebAssistant.UpgradePreflight;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class NsisUpgradeTests : IDisposable
{
    [Theory]
    [InlineData(false, false, false, null, "0.3.122", (int)NsisInstallMode.Clean)]
    [InlineData(false, true, false, null, "0.3.122", (int)NsisInstallMode.RemoveMsi)]
    [InlineData(false, true, true, null, "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "0.3.99", "0.3.100", (int)NsisInstallMode.Upgrade)]
    [InlineData(true, false, true, "0.3.121.0", "0.3.121", (int)NsisInstallMode.Upgrade)]
    [InlineData(true, false, true, "0.3.122", "0.3.121", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "0.3.121.1", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, true, "unknown", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, true, true, "0.3.121", "0.3.122", (int)NsisInstallMode.Blocked)]
    [InlineData(true, false, false, "0.3.121", "0.3.122", (int)NsisInstallMode.Upgrade)]
    [InlineData(false, false, true, null, "0.3.122", (int)NsisInstallMode.Blocked)]
    public void OwnerDecision(bool nsis, bool msi, bool hasService, string? installed, string incoming, int expected)
    {
        // Third flag means service exists: for NSIS it is confirmed, otherwise it is foreign.
        Assert.Equal((NsisInstallMode)expected, NsisUpgradeDecision.Decide(nsis, msi, hasService && !nsis, installed, incoming));
    }

    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "wa-nsis-swap-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)] // before the first rename (stop/file lock failure)
    [InlineData(1)] // interrupted between renames
    [InlineData(2)] // new payload active, service start/registration failed
    [InlineData(3)] // interrupted rollback after new payload moved back
    public void RecoveryRestoresExactPreviousTree(int phase)
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(root, "managed.dll"), "old");
        File.WriteAllText(Path.Combine(root, "unknown.bin"), "user bytes");
        File.WriteAllText(Path.Combine(staged, "managed.dll"), "new");
        if (phase == 1) Directory.Move(root, previous);
        if (phase >= 2) NsisPayloadSwap.Activate(root, staged, previous);
        if (phase == 3) Directory.Move(root, staged);
        NsisPayloadSwap.Restore(root, staged, previous);
        NsisPayloadSwap.Restore(root, staged, previous); // interruption during rollback is retryable
        Assert.Equal("old", File.ReadAllText(Path.Combine(root, "managed.dll")));
        Assert.Equal("user bytes", File.ReadAllText(Path.Combine(root, "unknown.bin")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(staged, "managed.dll")));
        Assert.False(Directory.Exists(previous));
    }

    [Fact]
    public void AmbiguousRecoveryDoesNotRemoveAnything()
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        foreach (var dir in new[] { root, staged, previous }) Directory.CreateDirectory(dir);
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.Restore(root, staged, previous));
        Assert.Equal(3, Directory.GetDirectories(sandbox).Length);
    }

    [Fact]
    public void MissingStagedAndRootMustNotMovePreviousTree()
    {
        var root = Path.Combine(sandbox, "root");
        var staged = Path.Combine(sandbox, "staged");
        var previous = Path.Combine(sandbox, "previous");
        Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(previous, "old.dll"), "old bytes");
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.Restore(root, staged, previous));
        Assert.False(Directory.Exists(root));
        Assert.Equal("old bytes", File.ReadAllText(Path.Combine(previous, "old.dll")));
    }

    [Fact]
    public void RestoringEqualExampleDoesNotReplaceIt()
    {
        Directory.CreateDirectory(sandbox);
        var source = Path.Combine(sandbox, "previous-example");
        var destination = Path.Combine(sandbox, "appsettings.example.json");
        File.WriteAllText(source, "same bytes");
        File.WriteAllText(destination, "same bytes");
        File.SetLastWriteTimeUtc(source, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(destination, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = File.GetLastWriteTimeUtc(destination);
        // RED: the current recovery calls PublishFile even if the old example is already present.
        var publish = typeof(NsisUpgrade).GetMethod("PublishFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        publish.Invoke(null, new object[] { source, destination, true });
        Assert.Equal(before, File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public void ObsoleteExactFilesAreRemovedButUnknownAndModifiedBytesSurvive()
    {
        Directory.CreateDirectory(sandbox);
        var exact = Path.Combine(sandbox, "obsolete.dll");
        var modified = Path.Combine(sandbox, "modified.dll");
        var unknown = Path.Combine(sandbox, "user.bin");
        File.WriteAllText(exact, "managed");
        File.WriteAllText(modified, "user modified");
        File.WriteAllText(unknown, "user unknown");
        Directory.CreateDirectory(Path.Combine(sandbox, "user-empty"));
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("managed"u8));
        File.WriteAllLines(Path.Combine(sandbox, "manifest"), [$"{hash} obsolete.dll", $"{hash} modified.dll"]);
        NsisPayloadSwap.PruneUnchanged(sandbox, NsisPayloadSwap.ReadInventory(sandbox, "manifest"));
        Assert.False(File.Exists(exact));
        Assert.Equal("user modified", File.ReadAllText(modified));
        Assert.Equal("user unknown", File.ReadAllText(unknown));
        Assert.True(Directory.Exists(Path.Combine(sandbox, "user-empty")));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("C:/outside")]
    [InlineData("a/../outside")]
    [InlineData("file.")]
    [InlineData("uninstall.exe")]
    [InlineData("CON.dll")]
    public void InvalidInventoryCannotEscapeTree(string relative)
    {
        Directory.CreateDirectory(sandbox);
        File.WriteAllText(Path.Combine(sandbox, "manifest"), new string('a', 64) + " " + relative);
        Assert.Throws<UpgradePreflightException>(() => NsisPayloadSwap.ReadInventory(sandbox, "manifest"));
    }

    public void Dispose() { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); }

    [Fact]
    public void ContradictoryIdentityAlwaysBlocks()
    {
        Assert.Equal(NsisInstallMode.Blocked, NsisUpgradeDecision.Decide(true, false, true, "0.3.121", "0.3.122"));
    }
}
