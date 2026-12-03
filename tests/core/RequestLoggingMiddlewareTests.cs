using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WebAssistant.Http;
using Xunit;

namespace WebAssistant.CoreTests;

public sealed class RequestLoggingMiddlewareTests
{
    [Fact]
    public async Task RequestsReceiveSeparateOperationIdsEvenWithinOneActivity()
    {
        var ids = new List<string>();
        var middleware = new RequestLoggingMiddleware(
            context =>
            {
                ids.Add(Assert.IsType<string>(context.Items[RequestLoggingMiddleware.OperationIdKey]));
                return Task.CompletedTask;
            }, new CaptureLogger<RequestLoggingMiddleware>());
        using var activity = new System.Diagnostics.Activity("shared-trace").Start();
        await middleware.InvokeAsync(CreateApiContext());
        await middleware.InvokeAsync(CreateApiContext());
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task RequestAbortedCancellation_IsNotLoggedAsErrorOrSuccessful200()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            _ => Task.FromCanceled(cancellation.Token),
            logger);
        var context = CreateApiContext();
        context.RequestAborted = cancellation.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => middleware.InvokeAsync(context));

        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Level == LogLevel.Error);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Information &&
                     entry.Message.Contains("отмен", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("status=200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RequestAborted_IsLoggedWhileDownstreamRemainsActive()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            async _ =>
            {
                entered.TrySetResult(true);
                await release.Task;
            },
            logger);
        var context = CreateApiContext();
        context.RequestAborted = cancellation.Token;

        var request = middleware.InvokeAsync(context);
        await entered.Task;
        cancellation.Cancel();

        await Task.Yield();

        Assert.Contains(
            logger.Entries,
            entry =>
                entry.Level == LogLevel.Information &&
                entry.Message.Contains(
                    "cancellation=clientRequested",
                    StringComparison.Ordinal) &&
                entry.Message.Contains(
                    "requestState=active",
                    StringComparison.Ordinal));
        Assert.False(request.IsCompleted);

        release.TrySetResult(true);
        await request;
    }

    [Fact]
    public async Task ScannerSettingsRoute_LogsScannerIdFromPath()
    {
        const string scannerId = "wa2-twain-0123456789abcdef";
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logger);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/v1/scanners/{scannerId}/settings";

        await middleware.InvokeAsync(context);

        Assert.Contains(
            logger.Entries,
            entry => entry.Message.Contains(
                $"scannerId={scannerId}",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnexpectedException_IsLoggedAsErrorWithoutSuccessfulCompletion()
    {
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            _ => Task.FromException(new InvalidOperationException("boom")),
            logger);
        var context = CreateApiContext();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => middleware.InvokeAsync(context));

        var error = Assert.Single(
            logger.Entries,
            entry => entry.Level == LogLevel.Error);
        Assert.Null(error.Exception);
        Assert.Contains(
            "exceptionType=InvalidOperationException",
            error.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("boom", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("status=200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompletedRequest_LogsActualStatus()
    {
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            context =>
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            },
            logger);
        var context = CreateApiContext();

        await middleware.InvokeAsync(context);

        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Information &&
                     entry.Message.Contains("status=409", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UntrustedQueryScannerId_IsNotLogged()
    {
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logger);
        var context = CreateApiContext("scanner\r\nforged-entry");

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("\r", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("scannerforged-entry", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("scannerId=", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidScannerRoute_IsRedactedBeforeLogging()
    {
        var logger = new CaptureLogger<RequestLoggingMiddleware>();
        var middleware = new RequestLoggingMiddleware(
            _ => Task.CompletedTask, logger);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/v1/scanners/WA_PRIVATE_ROUTE/settings";

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("GET /v1/scanners/{scannerId}", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("WA_PRIVATE_ROUTE", entry.Message, StringComparison.Ordinal);
    }

    private static DefaultHttpContext CreateApiContext(string scannerId = "scanner-1")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/v1/scan";
        context.Request.QueryString = new QueryString(
            $"?scannerId={Uri.EscapeDataString(scannerId)}");
        return context;
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return EmptyScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        Exception? Exception);

    private sealed class EmptyScope : IDisposable
    {
        internal static EmptyScope Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
