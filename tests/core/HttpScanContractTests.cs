using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NAPS2.Scan.Exceptions;
using WebAssistant.Http;
using WebAssistant.Scanning;
using Xunit;

#pragma warning disable CA2252

namespace WebAssistant.CoreTests;

public sealed class HttpScanContractTests
{
    private static readonly byte[] PdfBytes = "%PDF-1.7\n%%EOF"u8.ToArray();

    [Fact]
    public async Task VersionedHealth_WorksAndUnversionedRoutesDoNotExist()
    {
        using var factory = CreateFactory(FakeScanAdapter.WithPdf([], PdfBytes));
        using var client = factory.CreateClient();

        using var health = await client.GetAsync("/v1/health");
        using var oldHealth = await client.GetAsync("/health");
        using var oldScan = await client.PostAsync("/scan", null);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oldHealth.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, oldScan.StatusCode);
    }

    [Fact]
    public async Task Scanners_ReturnsNormalizedIdentityEnvelopeAndWarnings()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Первый",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: true,
            FeederPaperState.Present);
        var adapter = FakeScanAdapter.WithDiscovery(
            new ScannerDiscoveryResult(
                [scanner],
                [new ScannerDiscoveryWarning(ScannerBackend.Twain, "enumerationFailed")]),
            PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/v1/scanners");
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var scanners = document.RootElement.GetProperty("scanners");
        var item = Assert.Single(scanners.EnumerateArray().ToArray());
        Assert.Equal(scanner.Id, item.GetProperty("scannerId").GetString());
        Assert.Equal("Первый", item.GetProperty("name").GetString());
        Assert.Equal("wia", item.GetProperty("backend").GetString());
        Assert.False(item.TryGetProperty("sources", out _));

        var warning = Assert.Single(document.RootElement.GetProperty("warnings").EnumerateArray().ToArray());
        Assert.Equal("twain", warning.GetProperty("backend").GetString());
        Assert.Equal("enumerationFailed", warning.GetProperty("code").GetString());
        Assert.DoesNotContain("native", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("feederPaperState", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Scanners_UnavailableDiscovery_ReturnsServiceUnavailable()
    {
        var adapter = FakeScanAdapter.WithDiscovery(
            new ScannerDiscoveryResult(
                [],
                [
                    new ScannerDiscoveryWarning(ScannerBackend.Wia, "enumerationFailed"),
                    new ScannerDiscoveryWarning(ScannerBackend.Twain, "enumerationFailed")
                ],
                isAvailable: false),
            PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/v1/scanners");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Scan_RequiresJsonBodyAndScannerId()
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var noBody = await client.PostAsync("/v1/scan", null);
        using var noScannerId = await client.PostAsJsonAsync("/v1/scan", new { source = "auto" });
        using var blankScannerId = await client.PostAsJsonAsync("/v1/scan", new { scannerId = "   " });

        Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noScannerId.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, blankScannerId.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_MinimalRequest_DefaultsToAutoAndSimplex()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: true,
            FeederPaperState.Present);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(scanner.Id, adapter.LastScannerId);
        Assert.Equal(ScanSource.Feeder, adapter.LastSource);
        Assert.Equal(1, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_AutoWithAbsentPaperInDualSource_UsesFlatbed()
    {
        var paperState = FeederPaperState.Absent;
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            paperState);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "auto"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScanSource.Glass, adapter.LastSource);
    }

    [Fact]
    public async Task Scan_AutoWithUnknownPaperInDualSource_TriesFeeder()
    {
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "airscan-network-scanner",
            "Samsung M2070 Series",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "auto"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScanSource.Feeder, adapter.LastSource);
    }

    [Fact]
    public async Task Scan_AutoSaneUnknownPaper_OfflineFeederFallsBackToFlatbed()
    {
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "airscan-network-scanner",
            "Samsung M2070 Series",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var attemptedSources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                attemptedSources.Add(source);
                return source == ScanSource.Feeder
                    ? Task.FromException<Stream>(new ScannerStageException("acquisition", new DeviceOfflineException(), 0))
                    : Task.FromResult<Stream>(new MemoryStream(PdfBytes, writable: false));
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "auto"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { ScanSource.Feeder, ScanSource.Glass }, attemptedSources);
        Assert.Equal(2, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_AutoSaneUnknownPaper_NormalizedEmptyFeederFallsBackToFlatbed()
    {
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "airscan-network-scanner",
            "Samsung M2070 Series",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var attemptedSources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                attemptedSources.Add(source);
                return source == ScanSource.Feeder
                    ? Task.FromException<Stream>(new ScannerStageException("acquisition", new ScannerFeederEmptyException(), 0))
                    : Task.FromResult<Stream>(new MemoryStream(PdfBytes, writable: false));
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "auto"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { ScanSource.Feeder, ScanSource.Glass }, attemptedSources);
        Assert.Equal(2, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_ExplicitSaneFeeder_NormalizedEmptyDoesNotFallBackToFlatbed()
    {
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "airscan-network-scanner",
            "Samsung M2070 Series",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var attemptedSources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                attemptedSources.Add(source);
                return Task.FromException<Stream>(new ScannerFeederEmptyException());
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder"
        });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(new[] { ScanSource.Feeder }, attemptedSources);
        Assert.Equal(1, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_ExplicitSaneFeederOffline_DoesNotFallBackToFlatbed()
    {
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "airscan-network-scanner",
            "Samsung M2070 Series",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var attemptedSources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                attemptedSources.Add(source);
                return Task.FromException<Stream>(new DeviceOfflineException());
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder"
        });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(new[] { ScanSource.Feeder }, attemptedSources);
        Assert.Equal(1, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_ExplicitFlatbedAndFeederMapToExactConcreteSources()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: true,
            FeederPaperState.Present);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var flatbed = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "flatbed"
        });
        Assert.Equal(HttpStatusCode.OK, flatbed.StatusCode);
        Assert.Equal(ScanSource.Glass, adapter.LastSource);

        using var feeder = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder"
        });
        Assert.Equal(HttpStatusCode.OK, feeder.StatusCode);
        Assert.Equal(ScanSource.Feeder, adapter.LastSource);
    }

    [Fact]
    public async Task Scan_FeederDuplexMapsToConcreteDuplexSource()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: true,
            FeederPaperState.Unknown);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder",
            settings = new { duplex = true }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScanSource.Duplex, adapter.LastSource);
    }

    [Theory]
    [InlineData("AUTO")]
    [InlineData("Flatbed")]
    [InlineData("FEEDER")]
    [InlineData("glass")]
    [InlineData("")]
    public async Task Scan_SourceMustBeExactLowercasePublicValue(string source)
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("flatbed")]
    public async Task Scan_DuplexWithNonFeederSource_IsBadRequest(string source)
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: true,
            FeederPaperState.Present);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source,
            settings = new { duplex = true }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_UnsupportedExplicitSource_IsUnprocessableBeforeAcquisition()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: false,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder"
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_UnsupportedDuplex_IsUnprocessableBeforeAcquisition()
    {
        var scanner = CreateScanner(
            ScannerBackend.Wia,
            "wia-native-1",
            "Сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "feeder",
            settings = new { duplex = true }
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_MalformedScannerId_IsBadRequestBeforeDiscoveryOrAcquisition()
    {
        var adapter = FakeScanAdapter.WithPdf([], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = "scanner-1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, adapter.DiscoveryCalls);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_ValidScannerIdAbsentFromAvailableBackend_IsNotFound()
    {
        var existing = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var missingId = ScannerIdentity.Create(ScannerBackend.Wia, "wia-native-missing");
        var adapter = FakeScanAdapter.WithPdf([existing], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = missingId });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_IndicatedBackendUnavailable_IsServiceUnavailable()
    {
        var twain = CreateScanner(ScannerBackend.Twain, "twain-native-1", "TWAIN");
        var requestedWiaId = ScannerIdentity.Create(ScannerBackend.Wia, "wia-native-missing");
        var adapter = FakeScanAdapter.WithDiscovery(
            new ScannerDiscoveryResult(
                [twain],
                [new ScannerDiscoveryWarning(ScannerBackend.Wia, "enumerationFailed")]),
            PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = requestedWiaId });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
    }

    [Fact]
    public async Task ConcurrentScan_ReturnsBusyWithoutSecondAcquisition()
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            async (_, _, cancellationToken) =>
            {
                started.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
                return new MemoryStream(PdfBytes, writable: false);
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        var firstRequest = PostScanAsync(client, new { scannerId = scanner.Id, source = "flatbed" });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            using var secondResponse = await PostScanAsync(client, new
            {
                scannerId = scanner.Id,
                source = "flatbed"
            });

            Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
            Assert.Equal(1, adapter.ScanCalls);
        }
        finally
        {
            release.TrySetResult(true);
        }

        using var firstResponse = await firstRequest;
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(1, adapter.ScanCalls);
    }

    [Fact]
    public async Task Scan_SuccessReturnsRawPdf()
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var adapter = FakeScanAdapter.WithPdf([scanner], PdfBytes);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "flatbed"
        });
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PdfBytes, body);
    }

    [Theory]
    [InlineData("/v1/scan/feeder")]
    [InlineData("/v1/scan/duplex")]
    public async Task SupersededSourceSpecificRoutes_DoNotExist(string route)
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        using var factory = CreateFactory(FakeScanAdapter.WithPdf([scanner], PdfBytes));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync(route, new { scannerId = scanner.Id });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AdapterFailure_DoesNotBecomeSuccessfulPdf()
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, _, _) => Task.FromException<Stream>(
                new InvalidOperationException("scanner failure")));
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "flatbed"
        });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.NotEqual("application/pdf", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("auto", "communication", "scanner_device_communication_failed")]
    [InlineData("feeder", "communication", "scanner_device_communication_failed")]
    [InlineData("feeder", "jam", "scanner_paper_jam")]
    [InlineData("feeder", "empty", "scanner_feeder_empty")]
    [InlineData("feeder", "unknown", "scanner_unknown_failure")]
    public async Task Scan_Failure_ReturnsSafeProblemWithoutHiddenFallback(
        string requestedSource,
        string failure,
        string expectedCode)
    {
        const string sentinel = "WA_DIAG_PRIVATE_SENTINEL";
        var scanner = CreateScanner(
            ScannerBackend.Sane,
            "synthetic-network-scanner",
            "Тестовый сканер",
            supportsFlatbed: true,
            supportsFeeder: true,
            supportsDuplex: false,
            FeederPaperState.Unknown);
        Exception exception = failure switch
        {
            "communication" => new DeviceCommunicationException(),
            "jam" => new DevicePaperJamException(),
            "empty" => new ScannerFeederEmptyException(),
            "unknown" => new InvalidOperationException(
                sentinel + "\nouter",
                new InvalidOperationException(sentinel + "\r\ninner")),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var attemptedSources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(
            new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                attemptedSources.Add(source);
                return Task.FromException<Stream>(exception);
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = requestedSource
        });
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var problem = document.RootElement;

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new[] { ScanSource.Feeder }, attemptedSources);
        Assert.Equal(1, adapter.ScanCalls);
        Assert.DoesNotContain(sentinel, json, StringComparison.Ordinal);
        Assert.True(problem.TryGetProperty("code", out var code),
            "В проблемном ответе отсутствует стабильный код диагностики.");
        Assert.Equal(expectedCode, code.GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
        Assert.Matches("^[0-9a-f]{32}$", problem.GetProperty("operationId").GetString()!);
    }

    [Theory]
    [InlineData("acquisition", 1, "scanner_partial_acquisition_failed")]
    [InlineData("capabilities", 0, "scanner_feeder_empty")]
    [InlineData("pdf_generation", 1, "scanner_pdf_failed")]
    public async Task Scan_AutoDoesNotRetryNonemptyOrNonAcquisitionFailure(
        string stage, int pages, string expectedCode)
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "stage-fixture", "Сканер",
            supportsFlatbed: true, supportsFeeder: true, paperState: FeederPaperState.Unknown);
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, _, _) => Task.FromException<Stream>(new ScannerStageException(
                stage, new DeviceFeederEmptyException(), pages)));
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();
        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(1, adapter.ScanCalls);
        Assert.Equal(stage, json.RootElement.GetProperty("stage").GetString());
        Assert.Equal(expectedCode, json.RootElement.GetProperty("code").GetString());
        Assert.Equal(pages, json.RootElement.GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task Scan_AutoSecondFailureIdentifiesActualAttempt()
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "attempt-fixture", "Сканер",
            supportsFlatbed: true, supportsFeeder: true, paperState: FeederPaperState.Unknown);
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, source, _) => Task.FromException<Stream>(new ScannerStageException("acquisition",
                source == ScanSource.Feeder ? new DeviceFeederEmptyException() : new DeviceCommunicationException(), 0)));
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();
        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(2, adapter.ScanCalls);
        Assert.Equal("glass", json.RootElement.GetProperty("resolvedSource").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal("scanner_device_communication_failed", json.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("communication")]
    [InlineData("jam")]
    [InlineData("cover")]
    [InlineData("no_feeder")]
    public async Task Scan_AutoCompletedZeroPageFailureRetriesGlassOnce(string failure)
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "r6-dual-source", "Сканер",
            supportsFlatbed: true, supportsFeeder: true, paperState: FeederPaperState.Unknown);
        var sources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                sources.Add(source);
                return source == ScanSource.Feeder
                    ? Task.FromException<Stream>(new ScannerStageException("acquisition", R6Failure(failure), 0))
                    : Task.FromResult<Stream>(new MemoryStream(PdfBytes, writable: false));
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PdfBytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(new[] { ScanSource.Feeder, ScanSource.Glass }, sources);
        Assert.Equal(2, adapter.ScanCalls);
    }

    [Theory]
    [InlineData("auto", false, true, "acquisition", 1, "communication", "scanner_device_communication_failed")]
    [InlineData("auto", false, true, "acquisition", null, "communication", "scanner_device_communication_failed")]
    [InlineData("auto", false, true, "raw", null, "empty", "scanner_feeder_empty")]
    [InlineData("auto", false, true, "raw", null, "offline", "scanner_device_unavailable")]
    [InlineData("auto", false, true, "acquisition", null, "empty", "scanner_feeder_empty")]
    [InlineData("auto", false, true, "acquisition", 1, "jam", "scanner_paper_jam")]
    [InlineData("auto", false, true, "discovery", null, "communication", "scanner_device_communication_failed")]
    [InlineData("auto", false, true, "capabilities", null, "communication", "scanner_device_communication_failed")]
    [InlineData("auto", false, true, "pdf_generation", 1, "communication", "scanner_pdf_failed")]
    [InlineData("auto", false, true, "acquisition", 0, "busy", "scanner_device_busy")]
    [InlineData("auto", false, true, "acquisition", 0, "warming", "scanner_device_warming_up")]
    [InlineData("auto", false, true, "acquisition", 0, "unknown", "scanner_unknown_failure")]
    [InlineData("auto", false, false, "acquisition", 0, "communication", "scanner_device_communication_failed")]
    [InlineData("feeder", false, true, "acquisition", 0, "communication", "scanner_device_communication_failed")]
    [InlineData("feeder", true, true, "acquisition", 0, "communication", "scanner_device_communication_failed")]
    [InlineData("flatbed", false, true, "acquisition", 0, "communication", "scanner_device_communication_failed")]
    public async Task Scan_R6ForbiddenFallbackPreservesFailure(
        string requestedSource, bool duplex, bool supportsFlatbed,
        string stage, int? pages, string failure, string expectedCode)
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "r6-forbidden", "Сканер",
            supportsFlatbed: supportsFlatbed, supportsFeeder: true, supportsDuplex: true,
            paperState: FeederPaperState.Unknown);
        var sources = new List<ScanSource>();
        var cause = R6Failure(failure);
        Exception exception = stage == "raw" ? cause : new ScannerStageException(stage, cause, pages);
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                sources.Add(source);
                return Task.FromException<Stream>(exception);
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id, source = requestedSource, settings = new { duplex }
        });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(1, adapter.ScanCalls);
        Assert.Equal(requestedSource == "flatbed" ? ScanSource.Glass :
            duplex ? ScanSource.Duplex : ScanSource.Feeder, Assert.Single(sources));
        Assert.Equal(expectedCode, json.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal(stage == "raw" ? "scan_adapter" : stage, json.RootElement.GetProperty("stage").GetString());
        if (pages.HasValue)
            Assert.Equal(pages.Value, json.RootElement.GetProperty("pageCount").GetInt32());
        else
            Assert.False(json.RootElement.TryGetProperty("pageCount", out _));
    }

    [Theory]
    [InlineData("twain", "communication", "scanner_device_communication_failed")]
    [InlineData("twain", "jam", "scanner_paper_jam")]
    [InlineData("twain", "cover", "scanner_cover_open")]
    [InlineData("twain", "no_feeder", "scanner_mode_unsupported")]
    [InlineData("sane", "communication", "scanner_device_communication_failed")]
    [InlineData("wia", "communication", "scanner_device_communication_failed")]
    public async Task Scan_AutoUsesBackendSpecificZeroPageEvidence(
        string backendName, string failure, string expectedCode)
    {
        var backend = Enum.Parse<ScannerBackend>(backendName, ignoreCase: true);
        var scanner = CreateScanner(backend, "r61-delivery-gap", "Сканер",
            supportsFlatbed: true, supportsFeeder: true, paperState: FeederPaperState.Unknown);
        var sources = new List<ScanSource>();
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, source, _) =>
            {
                sources.Add(source);
                return source == ScanSource.Feeder
                    ? Task.FromException<Stream>(ScannerStageException.FromCompletedAcquisition(
                        R6Failure(failure), 0, false, backend))
                    : Task.FromResult<Stream>(new MemoryStream(PdfBytes, writable: false));
            });
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });
        if (backend == ScannerBackend.Twain)
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal(ScanSource.Feeder, Assert.Single(sources));
            Assert.Equal(1, adapter.ScanCalls);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(expectedCode, json.RootElement.GetProperty("code").GetString());
            Assert.Equal("acquisition", json.RootElement.GetProperty("stage").GetString());
            Assert.Equal("feeder", json.RootElement.GetProperty("resolvedSource").GetString());
            Assert.Equal(1, json.RootElement.GetProperty("attempt").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("pageCount", out _));
            Assert.Matches("^[0-9a-f]{32}$", json.RootElement.GetProperty("operationId").GetString()!);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(PdfBytes, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(new[] { ScanSource.Feeder, ScanSource.Glass }, sources);
            Assert.Equal(2, adapter.ScanCalls);
        }
    }

    [Theory]
    [InlineData("recovery", 503, "scanner_worker_recovery_failed")]
    [InlineData("timeout", 504, "scanner_operation_timeout")]
    public async Task Scan_AutoDoesNotRetryUnconfirmedWorkerCompletion(
        string failure, int status, string expectedCode)
    {
        var scanner = CreateScanner(ScannerBackend.Twain, "r6-worker", "Сканер",
            supportsFlatbed: true, supportsFeeder: true, paperState: FeederPaperState.Unknown);
        Exception exception = failure == "recovery"
            ? new ScannerWorkerRecoveryException(ScannerOperationKind.Acquisition, ScannerBackend.Twain, 123)
            : new ScannerOperationTimeoutException(ScannerOperationKind.Acquisition, ScannerBackend.Twain,
                TimeSpan.FromSeconds(1));
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, _, _) => Task.FromException<Stream>(exception));
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(1, adapter.ScanCalls);
        Assert.Equal(ScanSource.Feeder, adapter.LastSource);
        Assert.Equal(expectedCode, json.RootElement.GetProperty("code").GetString());
        Assert.Equal("acquisition", json.RootElement.GetProperty("operation").GetString());
    }

    [Theory]
    [InlineData("discovery")]
    [InlineData("capabilities")]
    public async Task Scan_AutoPreselectionFailureDoesNotAttributeAcquisition(string stage)
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "r6-preselection", "Сканер",
            supportsFlatbed: true, supportsFeeder: true);
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, _, _) => throw new InvalidOperationException("Не должно быть сканирования."),
            new ScannerStageException(stage, new DeviceCommunicationException()));
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new { scannerId = scanner.Id, source = "auto" });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(0, adapter.ScanCalls);
        Assert.Equal(stage, json.RootElement.GetProperty("stage").GetString());
        Assert.False(json.RootElement.TryGetProperty("attempt", out _));
        Assert.False(json.RootElement.TryGetProperty("resolvedSource", out _));
    }

    [Fact]
    public async Task Scan_AutoCancellationAfterPrimaryFailureDoesNotStartGlass()
    {
        var scanner = CreateScanner(ScannerBackend.Sane, "r6-cancellation", "Сканер",
            supportsFlatbed: true, supportsFeeder: true);
        using var cancellation = new CancellationTokenSource();
        var adapter = new FakeScanAdapter(new ScannerDiscoveryResult([scanner]),
            (_, _, _) =>
            {
                cancellation.Cancel();
                return Task.FromException<Stream>(new ScannerStageException(
                    "acquisition", new DeviceCommunicationException(), 0));
            });
        var coordinator = new ScanCoordinator(NullLogger<ScanCoordinator>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.ExecuteAsync(
            adapter, new ScanRequest { ScannerId = scanner.Id, Source = "auto" }, cancellation.Token));

        Assert.Equal(1, adapter.ScanCalls);
        Assert.Equal(ScanSource.Feeder, adapter.LastSource);
        Assert.False(coordinator.IsBusy);
    }

    private static Exception R6Failure(string name) => name switch
    {
        "communication" => new DeviceCommunicationException(),
        "jam" => new DevicePaperJamException(),
        "cover" => new DeviceCoverOpenException(),
        "no_feeder" => new NoFeederSupportException(),
        "empty" => new DeviceFeederEmptyException(),
        "offline" => new DeviceOfflineException(),
        "busy" => new DeviceBusyException(),
        "warming" => new DeviceWarmingUpException(),
        _ => new InvalidOperationException("WA_R6_UNKNOWN")
    };

    [Fact]
    public async Task Scan_InvalidJsonHasSafeCorrelatableProblem()
    {
        using var factory = CreateFactory(FakeScanAdapter.WithPdf([], PdfBytes));
        using var client = factory.CreateClient();
        using var content = new StringContent("{invalid-WA_PRIVATE_JSON", System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/v1/scan", content);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("scanner_request_invalid", json.RootElement.GetProperty("code").GetString());
        Assert.Equal("validation", json.RootElement.GetProperty("stage").GetString());
        Assert.Matches("^[0-9a-f]{32}$", json.RootElement.GetProperty("operationId").GetString()!);
        Assert.DoesNotContain("WA_PRIVATE_JSON", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyPdf_DoesNotBecomeSuccessfulDocument()
    {
        var scanner = CreateScanner(ScannerBackend.Wia, "wia-native-1", "Сканер");
        var adapter = FakeScanAdapter.WithPdf([scanner], []);
        using var factory = CreateFactory(adapter);
        using var client = factory.CreateClient();

        using var response = await PostScanAsync(client, new
        {
            scannerId = scanner.Id,
            source = "flatbed"
        });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.NotEqual("application/pdf", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task FilesystemRoutes_AreNotExposedYet()
    {
        using var factory = CreateFactory(FakeScanAdapter.WithPdf([], PdfBytes));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/files");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static ScannerDevice CreateScanner(
        ScannerBackend backend,
        string nativeId,
        string name,
        bool supportsFlatbed = true,
        bool supportsFeeder = false,
        bool supportsDuplex = false,
        FeederPaperState paperState = FeederPaperState.Unknown) =>
        new(
            ScannerIdentity.Create(backend, nativeId),
            name,
            backend,
            supportsFlatbed,
            supportsFeeder,
            supportsDuplex,
            paperState);

    private static Task<HttpResponseMessage> PostScanAsync(HttpClient client, object request) =>
        client.PostAsJsonAsync("/v1/scan", request);

    private static WebApplicationFactory<Program> CreateFactory(IScanAdapter adapter)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IScanAdapter>();
                services.AddSingleton(adapter);
            });
        });
    }

    private sealed class FakeScanAdapter(
        ScannerDiscoveryResult discovery,
        Func<string, ScanSource, CancellationToken, Task<Stream>> scanAsync,
        Exception? capabilityFailure = null) : IScanAdapter
    {
        private int discoveryCalls;
        private int scanCalls;

        public string? LastScannerId { get; private set; }
        public ScanSource? LastSource { get; private set; }
        public int DiscoveryCalls => Volatile.Read(ref discoveryCalls);
        public int ScanCalls => Volatile.Read(ref scanCalls);

        public static FakeScanAdapter WithPdf(
            IReadOnlyList<ScannerDevice> scanners,
            byte[] pdfBytes) =>
            WithDiscovery(new ScannerDiscoveryResult(scanners), pdfBytes);

        public static FakeScanAdapter WithDiscovery(
            ScannerDiscoveryResult discovery,
            byte[] pdfBytes) =>
            new(
                discovery,
                (_, _, _) => Task.FromResult<Stream>(
                    new MemoryStream(pdfBytes, writable: false)));

        public Task<ScannerDiscoveryResult> GetScannersAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref discoveryCalls);
            return Task.FromResult(discovery);
        }

        public Task<ScannerDevice?> GetScannerCapabilitiesAsync(
            string scannerId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capabilityFailure is not null)
                return Task.FromException<ScannerDevice?>(capabilityFailure);

            var scanner = discovery.Scanners.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, scannerId, StringComparison.Ordinal));
            if (scanner is not null)
            {
                return Task.FromResult<ScannerDevice?>(scanner);
            }

            if (ScannerIdentity.TryParse(scannerId, out var backend) &&
                discovery.Warnings.Any(warning =>
                    warning.Backend == backend &&
                    string.Equals(warning.Code, "enumerationFailed", StringComparison.Ordinal)))
            {
                return Task.FromException<ScannerDevice?>(new ScannerBackendUnavailableException(backend));
            }

            return Task.FromResult<ScannerDevice?>(null);
        }

        public Task<Stream> ScanAsync(
            string scannerId,
            CancellationToken cancellationToken = default) =>
            ScanAsync(scannerId, ScanSource.Glass, cancellationToken);

        public Task<Stream> ScanAsync(
            string scannerId,
            ScanSource source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastScannerId = scannerId;
            LastSource = source;
            Interlocked.Increment(ref scanCalls);
            return scanAsync(scannerId, source, cancellationToken);
        }
    }
}

#pragma warning restore CA2252
