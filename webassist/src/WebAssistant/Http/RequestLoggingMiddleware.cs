using System.Diagnostics;
using WebAssistant.Logging;
using WebAssistant.Scanning;

namespace WebAssistant.Http;

internal sealed class RequestLoggingMiddleware
{
    internal static readonly object OperationIdKey = new();
    private readonly RequestDelegate next;
    private readonly ILogger logger;

    public RequestLoggingMiddleware(
        RequestDelegate next,
        ILogger<RequestLoggingMiddleware> logger,
        DailyFileLoggerProvider? dailyLoggerProvider = null)
    {
        this.next = next;
        this.logger = dailyLoggerProvider is null
            ? logger
            : new ResilientLogger(
                logger,
                dailyLoggerProvider.CreateLogger(
                    "WebAssistant.Http.RequestLoggingMiddleware"));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(ApiVersion.CurrentPrefix))
        {
            await next(context);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var scannerId = TryGetSafeScannerId(context);
        var loggedPath = SafeRequestPath(context, scannerId);
        // Идентификатор относится к одному запросу, а не к клиентской распределённой трассе.
        var operationId = Guid.NewGuid().ToString("N");
        context.Items[OperationIdKey] = operationId;
        using var scope = logger.BeginScope(
            new Dictionary<string, object?>
            {
                ["operationId"] = operationId
            });
        var requestCompleted = false;
        var clientCancellationLogged = 0;

        void LogClientCancellation()
        {
            if (Interlocked.Exchange(ref clientCancellationLogged, 1) != 0)
            {
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(started);
            if (scannerId is null)
            {
                logger.LogInformation(
                    "HTTP-запрос отменён клиентом {Method} {Path} cancellation=clientRequested requestState=active elapsedMs={ElapsedMs:F1}",
                    context.Request.Method,
                    loggedPath,
                    elapsed.TotalMilliseconds);
            }
            else
            {
                logger.LogInformation(
                    "HTTP-запрос отменён клиентом {Method} {Path} scannerId={ScannerId} cancellation=clientRequested requestState=active elapsedMs={ElapsedMs:F1}",
                    context.Request.Method,
                    loggedPath,
                    scannerId,
                    elapsed.TotalMilliseconds);
            }
        }

        using var requestCancellationRegistration =
            context.RequestAborted.Register(LogClientCancellation);

        try
        {
            await next(context);
            requestCompleted = true;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            LogClientCancellation();
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Ошибка HTTP-запроса {Method} {Path} scannerId={ScannerId} exceptionType={ExceptionType} hresult={HResult}",
                context.Request.Method,
                loggedPath,
                scannerId,
                exception.GetType().Name,
                FormatHResult(exception));
            throw;
        }
        finally
        {
            if (requestCompleted)
            {
                var elapsed = Stopwatch.GetElapsedTime(started);

                if (scannerId is null)
                {
                    logger.LogInformation(
                        "{Method} {Path} status={StatusCode} elapsedMs={ElapsedMs:F1}",
                        context.Request.Method,
                        loggedPath,
                        context.Response.StatusCode,
                        elapsed.TotalMilliseconds);
                }
                else
                {
                    logger.LogInformation(
                        "{Method} {Path} scannerId={ScannerId} status={StatusCode} elapsedMs={ElapsedMs:F1}",
                        context.Request.Method,
                        loggedPath,
                        scannerId,
                        context.Response.StatusCode,
                        elapsed.TotalMilliseconds);
                }
            }
        }
    }

    private static string? TryGetSafeScannerId(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var settingsPrefix = $"{ApiVersion.CurrentPrefix}/scanners/";
        const string settingsSuffix = "/settings";

        // POST /scan принимает идентификатор в JSON; query не является выбором устройства.
        if (!path.StartsWith(settingsPrefix, StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(settingsSuffix, StringComparison.OrdinalIgnoreCase) ||
            path.Length <= settingsPrefix.Length + settingsSuffix.Length)
        {
            return null;
        }

        var scannerId = path[settingsPrefix.Length..^settingsSuffix.Length];
        try
        {
            var decoded = Uri.UnescapeDataString(scannerId);
            return ScannerIdentity.TryParse(decoded, out _) ? decoded : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string SafeRequestPath(HttpContext context, string? scannerId)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var prefix = $"{ApiVersion.CurrentPrefix}/scanners/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        // Не журналировать непроверенные сегменты scanner namespace.
        return scannerId is null
            ? prefix + "{scannerId}"
            : prefix + scannerId + "/settings";
    }

    private static string FormatHResult(Exception exception) =>
        $"0x{unchecked((uint)exception.HResult):X8}";

}
