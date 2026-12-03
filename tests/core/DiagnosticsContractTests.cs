using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NAPS2.Scan.Exceptions;
using WebAssistant.Scanning;
using Xunit;

#pragma warning disable CA2252

namespace WebAssistant.CoreTests;

public sealed class DiagnosticsContractTests
{
    private static readonly byte[] DocumentPdfBytes =
        "%PDF-1.7\nDOCUMENT-CONTENT-MARKER\n%%EOF"u8.ToArray();


    [Fact]
    public void DiagnosticsPage_ProvidesCopyAndDownloadActionsForLoadedDailyLog()
    {
        var root = FindRepositoryRoot();
        var page = File.ReadAllText(Path.Combine(
            root,
            "webassist",
            "src",
            "WebAssistant",
            "wwwroot",
            "index.html"));

        Assert.Contains("id=\"copy-log\"", page, StringComparison.Ordinal);
        Assert.Contains("Скопировать в буфер", page, StringComparison.Ordinal);
        Assert.Contains("id=\"download-log\"", page, StringComparison.Ordinal);
        Assert.Contains(">Скачать</button>", page, StringComparison.Ordinal);
        Assert.Contains("navigator.clipboard?.writeText", page, StringComparison.Ordinal);
        Assert.Contains("document.execCommand(\"copy\")", page, StringComparison.Ordinal);
        Assert.Contains("webassistant-${loadedLogDate}.log", page, StringComparison.Ordinal);
        Assert.Contains("function resetLogActions()", page, StringComparison.Ordinal);
        Assert.Contains("logDate.addEventListener(\"change\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagnosticsInfo_ReturnsCurrentSafeRuntimeState()
    {
        using var fixture = CreateFixture();
        using var client = fixture.Factory.CreateClient();

        using var response = await client.GetAsync("/v1/diag/info");
        var json = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"apiVersion\":\"v1\"", json);
        Assert.Contains("http://127.0.0.1:17654", json);
        Assert.Contains("\"scanState\":\"idle\"", json);
        Assert.Contains("\"fileSystemState\":\"available\"", json);
    }

    [Fact]
    public async Task DiagnosticsLogs_RejectsInvalidDateInsteadOfAcceptingPath()
    {
        using var fixture = CreateFixture();
        using var client = fixture.Factory.CreateClient();

        using var response = await client.GetAsync(
            "/v1/diag/logs?date=../../etc/passwd");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DiagnosticsLogs_ReturnsOnlyOwnDailyLog()
    {
        using var fixture = CreateFixture();
        var date = DateOnly.FromDateTime(DateTime.Now);
        var expected = "2026-09-01T12:00:00+00:00 [Information] WebAssistant.Test Проверка журнала\n";
        var file = Path.Combine(
            fixture.LogDirectory,
            $"webassistant-safe-v1-{date:yyyy-MM-dd}.log");
        await File.WriteAllTextAsync(file, expected);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.GetAsync(
            $"/v1/diag/logs?date={date:yyyy-MM-dd}");
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task DiagnosticsLogs_DoesNotReadLegacyOnlyDate()
    {
        using var fixture = CreateFixture();
        var date = DateOnly.FromDateTime(DateTime.Now).AddDays(-1);
        var legacy = Path.Combine(fixture.LogDirectory, $"webassistant-{date:yyyy-MM-dd}.log");
        var original = "WA_LEGACY_PRIVATE\r\n"u8.ToArray();
        await File.WriteAllBytesAsync(legacy, original);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.GetAsync($"/v1/diag/logs?date={date:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("WA_LEGACY_PRIVATE", await response.Content.ReadAsStringAsync());
        Assert.Equal(original, await File.ReadAllBytesAsync(legacy));
        Assert.False(File.Exists(Path.Combine(fixture.LogDirectory,
            $"webassistant-safe-v1-{date:yyyy-MM-dd}.log")));
    }

    [Fact]
    public async Task DiagnosticsLogs_SameDayUpgradeSeparatesNewEventsWithoutChangingLegacyBytes()
    {
        using var fixture = CreateFixture();
        var date = DateOnly.FromDateTime(DateTime.Now);
        var legacy = Path.Combine(fixture.LogDirectory, $"webassistant-{date:yyyy-MM-dd}.log");
        var original = "WA_OLD_SDK_RAW_MESSAGE\r\nWA_OLD_PRIVATE_PATH\n"u8.ToArray();
        await File.WriteAllBytesAsync(legacy, original);
        using var client = fixture.Factory.CreateClient();

        using var health = await client.GetAsync("/v1/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var response = await client.GetAsync($"/v1/diag/logs?date={date:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Contains("GET /v1/health", text);
        Assert.Contains("operationId=", text);
        Assert.DoesNotContain("WA_OLD_", text);
        Assert.Equal(original, await File.ReadAllBytesAsync(legacy));
        var current = Path.Combine(fixture.LogDirectory, $"webassistant-safe-v1-{date:yyyy-MM-dd}.log");
        Assert.Contains("GET /v1/health", await File.ReadAllTextAsync(current));
    }

    [Fact]
    public async Task Scan_WritesDailyTechnicalLogWithoutDocumentContent()
    {
        var scannerId = ScannerIdentity.Create(ScannerBackend.Sane, "diagnostics-scanner-1");
        var adapter = FakeScanAdapter.WithPdf(
            [new ScannerDevice(scannerId, "Сканер")],
            DocumentPdfBytes);
        using var fixture = CreateFixture(adapter);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/scan",
            new { scannerId, source = "flatbed" });
        _ = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var log = await ReadTodayLogAsync(fixture.LogDirectory);
        Assert.Contains("POST /v1/scan", log);
        Assert.Contains(scannerId, log);
        Assert.DoesNotContain("DOCUMENT-CONTENT-MARKER", log);
        Assert.DoesNotContain(Convert.ToBase64String(DocumentPdfBytes), log);
    }

    [Fact]
    public async Task FileSystem_LogsLogicalAuthorityWithoutPhysicalPathOrContent()
    {
        using var fixture = CreateFixture();
        using var client = fixture.Factory.CreateClient();
        var marker = $"private-{Guid.NewGuid():N}.bin";
        var moved = $"moved-{Guid.NewGuid():N}.bin";
        var content = $"secret-{Guid.NewGuid():N}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var source = $"archive/{marker}";
        var destination = $"archive/{moved}";

        using (var upload = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/filesystem/file?path={Uri.EscapeDataString(source)}")
        {
            Content = new ByteArrayContent(bytes)
        })
        {
            upload.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue(
                    "application/octet-stream");
            Assert.Equal(
                HttpStatusCode.NoContent,
                (await client.SendAsync(upload)).StatusCode);
        }

        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync(
                "/v1/filesystem/rename",
                new { path = source, newName = moved })).StatusCode);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.PostAsync(
                $"/v1/filesystem/file/delete?path={Uri.EscapeDataString(destination)}",
                content: null)).StatusCode);

        var log = await ReadTodayLogAsync(fixture.LogDirectory);
        Assert.Contains("logicalRoot=archive", log);
        Assert.Contains($"relativePath={marker}", log);
        Assert.Contains($"relativePath={moved}", log);
        Assert.DoesNotContain(content, log);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), log);
        Assert.DoesNotContain(fixture.FileSystemRoot, log);
    }

    [Fact]
    public async Task ScannerFailure_WritesSafeExceptionMetadataWithoutRawMessageOrStack()
    {
        var scannerId = ScannerIdentity.Create(ScannerBackend.Sane, "diagnostics-scanner-1");
        var adapter = new FakeScanAdapter(
            [new ScannerDevice(scannerId, "Сканер")],
            (_, _) => Task.FromException<Stream>(
                new InvalidOperationException("scanner failure", new InvalidOperationException("WA_PRIVATE_INNER\r\nsecret"))));
        using var fixture = CreateFixture(adapter);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/scan",
            new { scannerId, source = "flatbed" });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var log = await ReadTodayLogAsync(fixture.LogDirectory);
        Assert.Contains("exceptionType=InvalidOperationException", log);
        Assert.Contains("hresult=0x", log);
        Assert.Contains(scannerId, log);
        Assert.DoesNotContain("scanner failure", log);
        Assert.DoesNotContain("System.InvalidOperationException:", log);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var operationId = problem.RootElement.GetProperty("operationId").GetString();
        Assert.Matches("^[0-9a-f]{32}$", operationId!);
        var matching = log.Split('\n').Where(line => line.Contains("operationId=" + operationId, StringComparison.Ordinal)).ToArray();
        Assert.Contains(matching, line => line.Contains("code=scanner_unknown_failure", StringComparison.Ordinal));
        Assert.Contains(matching, line => line.Contains("POST /v1/scan", StringComparison.Ordinal) && line.Contains("status=502", StringComparison.Ordinal));
        Assert.DoesNotContain("WA_PRIVATE_INNER", log);
        using var logResponse = await client.GetAsync($"/v1/diag/logs?date={DateTimeOffset.Now:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, logResponse.StatusCode);
        var browserLog = await logResponse.Content.ReadAsStringAsync();
        Assert.Contains("operationId=" + operationId, browserLog);
        Assert.DoesNotContain("WA_PRIVATE_INNER", browserLog);
        Assert.DoesNotContain("scanner failure", browserLog);
    }


    [Theory]
    [InlineData("communication", false, "scanner_device_communication_failed")]
    [InlineData("communication", true, "scanner_device_communication_failed")]
    [InlineData("jam", false, "scanner_paper_jam")]
    [InlineData("empty", false, "scanner_feeder_empty")]
    public async Task AutoFallbackPreservesPrimaryFailureAndBothAttemptsInBrowserLog(
        string failure, bool glassFails, string primaryCode)
    {
        var scanner = new ScannerDevice(
            ScannerIdentity.Create(ScannerBackend.Sane, "r6-log-fixture"), "Сканер",
            ScannerBackend.Sane, SupportsFlatbed: true, SupportsFeeder: true,
            FeederPaperState: FeederPaperState.Unknown);
        Exception cause = failure switch
        {
            "empty" => new DeviceFeederEmptyException(),
            "jam" => new DevicePaperJamException(),
            _ => new DeviceCommunicationException()
        };
        var adapter = new FallbackLogAdapter(scanner, cause, glassFails);
        using var fixture = CreateFixture(adapter);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/scan",
            new { scannerId = scanner.Id, source = "auto" });
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(glassFails ? HttpStatusCode.BadGateway : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { ScanSource.Feeder, ScanSource.Glass }, adapter.Sources);
        if (!glassFails)
        {
            Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(DocumentPdfBytes, body);
        }

        using var logResponse = await client.GetAsync(
            $"/v1/diag/logs?date={DateTimeOffset.Now:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, logResponse.StatusCode);
        var log = await logResponse.Content.ReadAsStringAsync();
        var lines = log.Split('\n');
        var primary = Assert.Single(lines, line => line.Contains("event=attempt_end") &&
            line.Contains("attempt=1") && line.Contains(scanner.Id));
        Assert.Contains("outcome=failure", primary);
        Assert.Contains("code=" + primaryCode, primary);
        Assert.Contains(failure == "empty" ? "[Information]" : "[Error]", primary);
        Assert.Contains("stage=acquisition", primary);
        Assert.Contains("pageCount=0", primary);
        Assert.Contains("exceptionType=" + cause.GetType().Name, primary);
        Assert.Contains("hresult=0x", primary);
        var match = System.Text.RegularExpressions.Regex.Match(primary, "operationId=([0-9a-f]{32})");
        Assert.True(match.Success);
        var operationId = match.Groups[1].Value;

        var transition = Assert.Single(lines, line => line.Contains("event=fallback") &&
            line.Contains(scanner.Id));
        var alternative = Assert.Single(lines, line => line.Contains("event=attempt_end") &&
            line.Contains("attempt=2") && line.Contains(scanner.Id));
        var complete = Assert.Single(lines, line => line.Contains("event=complete") &&
            line.Contains(scanner.Id));
        Assert.Contains("[Information]", transition);
        Assert.Contains("code=" + primaryCode, transition);
        Assert.Contains(glassFails ? "outcome=failure" : "outcome=success", alternative);
        Assert.Contains(glassFails ? "[Error]" : "[Information]", alternative);
        Assert.Contains(glassFails ? "outcome=failure" : "outcome=success", complete);
        Assert.Contains(glassFails ? "[Error]" : "[Information]", complete);
        Assert.All(new[] { primary, transition, alternative, complete }, line =>
        {
            Assert.Contains("operationId=" + operationId, line);
            Assert.Contains("backend=sane", line);
            Assert.Contains("requestedSource=auto", line);
            Assert.Contains("elapsedMs=", line);
        });
        Assert.Contains("resolvedSource=Feeder", primary);
        Assert.Contains("resolvedSource=Glass", alternative);
        Assert.Contains(glassFails ? "pageCount=0" : "pageCount=1", alternative);
        Assert.True(Array.IndexOf(lines, primary) < Array.IndexOf(lines, transition));
        Assert.True(Array.IndexOf(lines, transition) < Array.IndexOf(lines, alternative));
        Assert.True(Array.IndexOf(lines, alternative) < Array.IndexOf(lines, complete));
        Assert.DoesNotContain("WA_R6_PRIVATE", log);
        Assert.DoesNotContain("DOCUMENT-CONTENT-MARKER", log);
        Assert.DoesNotContain(Convert.ToBase64String(DocumentPdfBytes), log);

        if (glassFails)
        {
            using var problem = JsonDocument.Parse(body);
            Assert.Equal("scanner_unknown_failure", problem.RootElement.GetProperty("code").GetString());
            Assert.Equal(operationId, problem.RootElement.GetProperty("operationId").GetString());
            Assert.Equal("glass", problem.RootElement.GetProperty("resolvedSource").GetString());
            Assert.Equal(2, problem.RootElement.GetProperty("attempt").GetInt32());
            Assert.Contains("code=scanner_unknown_failure", alternative);
            Assert.DoesNotContain("WA_R6_PRIVATE", System.Text.Encoding.UTF8.GetString(body));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoFirstSuccessDoesNotStartAlternativeAndPreservesPageCount(bool feederAbsent)
    {
        var expectedSource = feederAbsent ? ScanSource.Glass : ScanSource.Feeder;
        var scanner = new ScannerDevice(
            ScannerIdentity.Create(ScannerBackend.Sane, "r6-success-fixture"), "Сканер",
            ScannerBackend.Sane, SupportsFlatbed: true, SupportsFeeder: true,
            FeederPaperState: feederAbsent ? FeederPaperState.Absent : FeederPaperState.Present);
        var adapter = new FallbackLogAdapter(scanner, null, false);
        using var fixture = CreateFixture(adapter);
        using var client = fixture.Factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/scan",
            new { scannerId = scanner.Id, source = "auto" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(DocumentPdfBytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(expectedSource, Assert.Single(adapter.Sources));
        using var logResponse = await client.GetAsync(
            $"/v1/diag/logs?date={DateTimeOffset.Now:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, logResponse.StatusCode);
        var lines = (await logResponse.Content.ReadAsStringAsync()).Split('\n');
        var end = Assert.Single(lines, line => line.Contains("event=attempt_end") &&
            line.Contains(scanner.Id));
        Assert.Contains("attempt=1", end);
        Assert.Contains("outcome=success", end);
        Assert.Contains("pageCount=1", end);
        Assert.Contains("[Information]", end);
        Assert.Contains("resolvedSource=" + expectedSource, end);
        Assert.DoesNotContain(lines, line => line.Contains("event=fallback") && line.Contains(scanner.Id));
        var complete = Assert.Single(lines, line => line.Contains("event=complete") && line.Contains(scanner.Id));
        Assert.Contains("outcome=success", complete);
        Assert.Contains("pageCount=1", complete);
        if (feederAbsent)
        {
            var selection = Assert.Single(lines, line => line.Contains("reason=feeder_absent") &&
                line.Contains(scanner.Id));
            Assert.Contains("[Information]", selection);
        }
    }

    private sealed class FallbackLogAdapter(ScannerDevice scanner, Exception? failure, bool glassFails) : IScanAdapter
    {
        internal List<ScanSource> Sources { get; } = [];

        public Task<ScannerDiscoveryResult> GetScannersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ScannerDiscoveryResult([scanner]));

        public Task<ScannerDevice?> GetScannerCapabilitiesAsync(
            string scannerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ScannerDevice?>(scanner);

        public Task<Stream> ScanAsync(string scannerId, CancellationToken cancellationToken = default) =>
            ScanAsync(scannerId, ScanSource.Glass, cancellationToken);

        public Task<Stream> ScanAsync(string scannerId, ScanSource source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Sources.Add(source);
            if (source == ScanSource.Feeder && failure is not null)
                return Task.FromException<Stream>(new ScannerStageException("acquisition", failure, 0));
            if (glassFails)
                return Task.FromException<Stream>(new ScannerStageException("acquisition",
                    new InvalidOperationException("WA_R6_PRIVATE", new InvalidOperationException("WA_R6_PRIVATE_INNER")), 0));
            var pdf = new ScannerPdfStream(1);
            pdf.Write(DocumentPdfBytes);
            pdf.Position = 0;
            return Task.FromResult<Stream>(pdf);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "webassist")) &&
                Directory.Exists(Path.Combine(directory.FullName, "tests")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Не найден repository root WebAssistant.");
    }

    private static async Task<string> ReadTodayLogAsync(string logDirectory)
    {
        var file = Path.Combine(
            logDirectory,
            $"webassistant-safe-v1-{DateTimeOffset.Now:yyyy-MM-dd}.log");

        Assert.True(File.Exists(file), $"Ожидался файл журнала {file}");
        return await File.ReadAllTextAsync(file);
    }

    private static TestFixture CreateFixture(IScanAdapter? adapter = null)
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            "webassistant-tests",
            Guid.NewGuid().ToString("N"));
        var logDirectory = Path.Combine(testRoot, "logs");
        var fileSystemRoot = Path.Combine(testRoot, "data");
        Directory.CreateDirectory(logDirectory);
        Directory.CreateDirectory(fileSystemRoot);

        var settings = new Dictionary<string, string?>
        {
            ["WebAssistant:LogDirectory"] = logDirectory,
            ["WebAssistant:FileSystem:archive"] = fileSystemRoot
        };

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(settings);
            });

            if (adapter is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IScanAdapter>();
                    services.AddSingleton(adapter);
                });
            }
        });

        return new TestFixture(factory, testRoot, logDirectory);
    }

    private sealed class TestFixture(
        WebApplicationFactory<Program> factory,
        string testRoot,
        string logDirectory) : IDisposable
    {
        public WebApplicationFactory<Program> Factory { get; } = factory;

        public string LogDirectory { get; } = logDirectory;
        public string FileSystemRoot => Path.Combine(testRoot, "data");

        public void Dispose()
        {
            Factory.Dispose();
            try
            {
                Directory.Delete(testRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeScanAdapter(
        IReadOnlyList<ScannerDevice> scanners,
        Func<string, CancellationToken, Task<Stream>> scanAsync) : IScanAdapter
    {
        public static FakeScanAdapter WithPdf(
            IReadOnlyList<ScannerDevice> scanners,
            byte[] pdfBytes)
        {
            return new FakeScanAdapter(
                scanners,
                (_, _) => Task.FromResult<Stream>(
                    new MemoryStream(pdfBytes, writable: false)));
        }

        public Task<ScannerDiscoveryResult> GetScannersAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ScannerDiscoveryResult(scanners));
        }

        public Task<ScannerDevice?> GetScannerCapabilitiesAsync(
            string scannerId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ScannerDevice?>(scanners.FirstOrDefault(scanner =>
                string.Equals(scanner.Id, scannerId, StringComparison.Ordinal)));
        }

        public Task<Stream> ScanAsync(
            string scannerId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return scanAsync(scannerId, cancellationToken);
        }
    }
}

#pragma warning restore CA2252
