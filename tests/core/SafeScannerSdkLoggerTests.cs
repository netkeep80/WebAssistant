using Microsoft.Extensions.Logging;
using WebAssistant.Logging;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class SafeScannerSdkLoggerTests
{
    private const string WorkerDiagnostic =
        "naps2.worker.diagnostic workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} {WorkerDiagnostic}";

    [Fact]
    public void DailyLogKeepsCausalMetadataButDropsPathsAndArbitrarySdkData()
    {
        var root = Path.Combine(Path.GetTempPath(), "webassistant-sdk-log", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new DailyFileLoggerProvider(root);
            var target = provider.CreateLogger("WebAssistant.Scanning.WindowsScanAdapter");
            const string operationId = "0123456789abcdef0123456789abcdef";
            using var scope = target.BeginScope(new Dictionary<string, object?> { ["operationId"] = operationId });
            var sdk = new SafeScannerSdkLogger(target);
            sdk.LogDebug("worker.acquire event=end workerType={WorkerType} workerPid={WorkerPid} parentPid={ParentPid} workerArchitecture={WorkerArchitecture}",
                "WinX86", 123, 456, "x86");
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86",
                "twain.getCaps stage=dsOpen event=begin");
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86",
                "twain.getCaps stage=dsOpen event=end outcome=failure durationMs=10 exceptionType=InvalidOperationException hresult=0x80131500");
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86",
                @"twain.dsm event=effective requestedDsm=New resolvedDsm=new effectiveDsm=new resolvedPath=C:\WA_PRIVATE_PATH\twaindsm.dll");
            var hash = new string('A', 64);
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86",
                @"twain.module phase=dsOpen observation=loaded moduleName=twaindsm.dll modulePath=C:\WA_PRIVATE_PATH\twaindsm.dll fileVersion=1.2.3.4 sha256=" + hash);
            sdk.LogDebug("worker.exit event=end outcome=forcedKill reason={Reason} workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
                "deadline", 123, 456, "WinX86", 1);

            sdk.LogError(new InvalidOperationException("WA_RAW_EXCEPTION",
                new InvalidOperationException("WA_RAW_INNER")), "Неизвестное событие {Value}", "WA_RAW_VALUE");
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86", "twain.getCaps stage=WA_BAD_STAGE event=begin");
            sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86", "twain.getCaps stage=dsOpen event=begin\r\nWA_CONTROL");
            sdk.LogDebug("worker.acquire event=begin workerType={WorkerType}", "WA_BAD_WORKER");
            sdk.LogDebug("worker.release event=begin workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
                "WA_BAD_PID", 456, "WinX86");
            using (sdk.BeginScope(new Dictionary<string, object?> { ["operationId"] = "WA_SCOPE" }))
                sdk.LogDebug("worker.acquire event=begin workerType={WorkerType}", "WinX86");

            var log = File.ReadAllText(Assert.Single(Directory.GetFiles(root)));
            Assert.Contains("operationId=" + operationId, log);
            Assert.Contains("worker.acquire event=end workerType=WinX86 workerPid=123 parentPid=456 workerArchitecture=x86", log);
            var workerOnlyLines = log.Split('\n').Where(line =>
                line.Contains("naps2.worker.diagnostic ", StringComparison.Ordinal) ||
                line.Contains("worker.exit ", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(workerOnlyLines);
            Assert.All(workerOnlyLines, line => Assert.DoesNotContain("operationId=", line));
            Assert.Contains("twain.getCaps stage=dsOpen event=begin", log);
            Assert.Contains("twain.getCaps stage=dsOpen event=end outcome=failure durationMs=10 exceptionType=InvalidOperationException hresult=0x80131500", log);
            Assert.Contains("twain.dsm event=effective requestedDsm=New resolvedDsm=new effectiveDsm=new", log);
            Assert.Contains("moduleName=twaindsm.dll fileVersion=1.2.3.4 sha256=" + hash, log);
            Assert.Contains("worker.exit event=end outcome=forcedKill reason=deadline", log);
            Assert.DoesNotContain("resolvedPath=", log);
            Assert.DoesNotContain("modulePath=", log);
            Assert.DoesNotContain("WA_", log);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SpareWorkerReportDoesNotInheritCreatingOperationOrGuessLease()
    {
        var root = Path.Combine(Path.GetTempPath(), "webassistant-sdk-log", Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = new DailyFileLoggerProvider(root);
            using var factory = LoggerFactory.Create(builder =>
                builder.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
            var target = factory.CreateLogger("WebAssistant.Scanning.WindowsScanAdapter");
            var sdk = new SafeScannerSdkLogger(target);
            const string creator = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string borrower = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var report = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task reader;
            using (target.BeginScope(new Dictionary<string, object?> { ["operationId"] = creator }))
            {
                // Моделируем длительную задачу чтения stderr, созданную до выдачи worker.
                reader = Task.Run(async () =>
                {
                    target.LogDebug("reader-context-before");
                    started.TrySetResult(true);
                    await report.Task;
                    target.LogDebug("reader-context-after");
                    sdk.LogDebug(WorkerDiagnostic, 123, 456, "WinX86",
                        "twain.getCaps stage=dsOpen event=begin");
                    sdk.LogDebug("worker.release event=begin workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
                        123, 456, "WinX86");
                    sdk.LogDebug("worker.exit event=end outcome=success workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
                        123, 456, "WinX86", 0);
                });
                await started.Task;
            }

            using (target.BeginScope(new Dictionary<string, object?> { ["operationId"] = borrower }))
            {
                sdk.LogDebug("worker.acquire event=end workerType={WorkerType} workerPid={WorkerPid} parentPid={ParentPid} workerArchitecture={WorkerArchitecture}",
                    "WinX86", 123, 456, "x86");
                report.TrySetResult(true);
                await reader;
                target.LogDebug("borrower-context-after");
            }

            var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(root)));
            // Положительный контроль: контекст A действительно пережил смену операции.
            Assert.Contains("operationId=" + creator, Assert.Single(lines, x => x.Contains("reader-context-before", StringComparison.Ordinal)));
            Assert.Contains("operationId=" + creator, Assert.Single(lines, x => x.Contains("reader-context-after", StringComparison.Ordinal)));
            Assert.Contains("operationId=" + borrower, Assert.Single(lines, x => x.Contains("borrower-context-after", StringComparison.Ordinal)));
            var acquire = Assert.Single(lines, x => x.Contains("worker.acquire event=end", StringComparison.Ordinal));
            Assert.Contains("operationId=" + borrower, acquire);
            Assert.Contains("workerPid=123 parentPid=456", acquire);
            var observations = lines.Where(x => x.Contains("naps2.worker.diagnostic ") ||
                x.Contains("worker.release ") || x.Contains("worker.exit ")).ToArray();
            Assert.Equal(3, observations.Length);
            Assert.All(observations, line =>
            {
                Assert.Contains("workerPid=123 parentPid=456", line);
                Assert.DoesNotContain("operationId=", line);
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UnknownFormatterIsNeverInvokedAndSinkFailureDoesNotEscape()
    {
        var sdk = new SafeScannerSdkLogger(new ThrowingLogger());
        var called = false;
        sdk.Log(LogLevel.Error, default, "WA_PRIVATE", null, (state, exception) =>
        {
            called = true;
            return state;
        });
        Assert.False(called);
        sdk.LogDebug("worker.acquire event=begin workerType={WorkerType}", "WinX86");
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new IOException("WA_SINK_FAILURE");
    }
}
