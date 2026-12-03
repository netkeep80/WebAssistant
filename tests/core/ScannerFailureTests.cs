using NAPS2.Scan.Exceptions;
using WebAssistant.Scanning;
using Xunit;

#pragma warning disable CA2252

namespace WebAssistant.CoreTests;

public sealed class ScannerFailureTests
{
    [Theory]
    [InlineData("busy", "scanner_device_busy")]
    [InlineData("cover", "scanner_cover_open")]
    [InlineData("warming", "scanner_device_warming_up")]
    [InlineData("offline", "scanner_device_unavailable")]
    [InlineData("not_found", "scanner_device_not_found")]
    [InlineData("unsupported", "scanner_mode_unsupported")]
    [InlineData("unknown", "scanner_unknown_failure")]
    public void ClassifierUsesTypedEvidenceNotMessage(string failure, string code)
    {
        Exception exception = failure switch
        {
            "busy" => new DeviceBusyException(),
            "cover" => new DeviceCoverOpenException(),
            "warming" => new DeviceWarmingUpException(),
            "offline" => new DeviceOfflineException(),
            "not_found" => new DeviceNotFoundException(),
            "unsupported" => new NoFeederSupportException(),
            _ => new InvalidOperationException("IO_ERROR NO_DOCS WA_PRIVATE")
        };
        var outcome = ScannerFailure.Classify(exception);
        Assert.Equal(code, outcome.Code);
        Assert.DoesNotContain("WA_PRIVATE", outcome.Detail);
    }

    [Theory]
    [InlineData("communication", 0, false, 0, true)]
    [InlineData("communication", 0, true, null, false)]
    [InlineData("communication", 1, true, 1, false)]
    [InlineData("jam", 0, true, null, false)]
    [InlineData("jam", 0, false, 0, true)]
    [InlineData("empty", 0, true, 0, true)]
    [InlineData("empty", 1, true, 1, false)]
    public void AcquisitionEvidenceDoesNotConfuseBufferedOrStartedPageWithZero(
        string failure, int yieldedPages, bool pageStarted, int? expectedCount, bool fallback)
    {
        Exception cause = failure switch
        {
            "empty" => new DeviceFeederEmptyException(),
            "jam" => new DevicePaperJamException(),
            _ => new DeviceCommunicationException()
        };
        var scanner = new ScannerDevice(
            ScannerIdentity.Create(ScannerBackend.Sane, "r6-page-evidence"), "Сканер",
            SupportsFeeder: true, FeederPaperState: FeederPaperState.Unknown);
        var staged = ScannerStageException.FromCompletedAcquisition(cause, yieldedPages, pageStarted);
        Assert.Equal("acquisition", staged.Stage);
        Assert.Same(cause, staged.Cause);
        Assert.Equal(expectedCount, staged.PageCount);
        Assert.Equal(fallback, ScannerFailure.AllowsFallback(staged, scanner));
    }

    [Fact]
    public void SaneFallbackRequiresCompletedZeroPageAcquisition()
    {
        var scanner = new ScannerDevice(
            ScannerIdentity.Create(ScannerBackend.Sane, "fixture"), "Сканер",
            SupportsFeeder: true, FeederPaperState: FeederPaperState.Unknown);
        Assert.True(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceFeederEmptyException(), 0), scanner));
        Assert.True(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceOfflineException(), 0), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceOfflineException(), 1), scanner));
        Assert.True(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceCommunicationException(), 0), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceCommunicationException(), 1), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new ScannerStageException(
            "acquisition", new DeviceCommunicationException()), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new DeviceCommunicationException(), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new ScannerStageException(
            "capabilities", new DeviceOfflineException()), scanner));
        Assert.False(ScannerFailure.AllowsFallback(new ScannerStageException(
            "pdf_generation", new DeviceFeederEmptyException(), 1), scanner));
    }
}

#pragma warning restore CA2252
