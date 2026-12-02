using System.Diagnostics;
using WebAssistant.Logging;
using WebAssistant.Scanning;

#pragma warning disable CA2252

namespace WebAssistant.Http;

internal sealed class ScanCoordinator(
    ILogger<ScanCoordinator> primaryLogger,
    DailyFileLoggerProvider? dailyLoggerProvider = null)
{
    private readonly ILogger logger = dailyLoggerProvider is null
        ? primaryLogger
        : new ResilientLogger(primaryLogger, dailyLoggerProvider.CreateLogger("WebAssistant.Http.ScanCoordinator"));
    private readonly SemaphoreSlim acquisitionGate = new(1, 1);
    private int busy;

    internal bool IsBusy => Volatile.Read(ref busy) == 1;

    internal async Task<IResult> ExecuteAsync(
        IScanAdapter? adapter,
        ScanRequest? request,
        CancellationToken cancellationToken,
        string? operationId = null)
    {
        var started = Stopwatch.GetTimestamp();
        string stage = "validation";
        string? publicScannerId = null;
        string? backendName = null;
        string? requestedSourceName = null;
        ScanSource? resolvedSource = null;
        int? attempt = null;
        int? pageCount = null;
        ScannerDevice? selected = null;

        IResult Fail(int status, string code, string title, string detail, string? operation = null)
        {
            logger.LogWarning(
                "scanner.scan outcome=failure code={Code} status={Status} stage={Stage} backend={Backend} scannerId={ScannerId} requestedSource={RequestedSource} resolvedSource={ResolvedSource} attempt={Attempt} elapsedMs={ElapsedMs:F1}",
                code, status, stage, backendName, publicScannerId, requestedSourceName,
                resolvedSource, attempt, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var fields = new Dictionary<string, object?> { ["code"] = code, ["stage"] = stage };
            if (operationId is not null) fields["operationId"] = operationId;
            if (operation is not null) fields["operation"] = operation;
            if (publicScannerId is not null) fields["scannerId"] = publicScannerId;
            if (backendName is not null) fields["backend"] = backendName;
            if (requestedSourceName is not null) fields["requestedSource"] = requestedSourceName;
            if (resolvedSource.HasValue) fields["resolvedSource"] = resolvedSource.Value.ToString().ToLowerInvariant();
            if (attempt.HasValue) fields["attempt"] = attempt.Value;
            if (pageCount.HasValue) fields["pageCount"] = pageCount.Value;
            return Results.Problem(statusCode: status, title: title, detail: detail, extensions: fields);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.ScannerId))
        {
            logger.LogWarning("Не указан scannerId");
            return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Не указан scannerId",
                "Выберите сканер и повторите запрос.");
        }

        var scannerId = request.ScannerId;
        if (!ScannerIdentity.TryParse(scannerId, out var backend))
        {
            logger.LogWarning("Получен некорректный scannerId");
            return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректный scannerId",
                "Обновите список сканеров и выберите устройство.");
        }

        publicScannerId = scannerId;
        backendName = backend.ToString().ToLowerInvariant();
        if (!TryParseRequestedSource(request.Source, out var requestedSource))
        {
            logger.LogWarning("Получен некорректный source");
            return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректный source",
                "Выберите допустимый источник сканирования.");
        }

        requestedSourceName = requestedSource.ToString().ToLowerInvariant();
        var duplex = request.Settings?.Duplex ?? false;
        if (duplex && requestedSource is not RequestedScanSource.Feeder)
        {
            logger.LogWarning("Двустороннее сканирование запрошено не для source=feeder");
            return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректное сочетание source и duplex",
                "Двусторонний режим требует явно выбранного податчика.");
        }

        if (!TryParseRequestedSettings(request.Settings, out var requestedSettings))
        {
            logger.LogWarning("Получены некорректные scanner settings");
            return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректные параметры сканирования",
                "Проверьте параметры сканирования.");
        }

        if (adapter is null)
        {
            logger.LogError("Модуль сканирования недоступен для текущей платформы");
            return Fail(StatusCodes.Status503ServiceUnavailable, "scanner_backend_unavailable", "Модуль сканирования недоступен",
                "Проверьте доступность модуля сканирования.");
        }

        if (!await acquisitionGate.WaitAsync(0, cancellationToken))
        {
            logger.LogWarning("Операция сканирования отклонена: scanner resource занят");
            return Fail(StatusCodes.Status409Conflict, "scanner_busy", "Сканер занят",
                "Другая операция сканирования уже выполняется.");
        }

        Volatile.Write(ref busy, 1);
        try
        {
            stage = "scan_adapter";
            var requiresCapabilities = requestedSource == RequestedScanSource.Auto;
            selected = requiresCapabilities
                ? await adapter.GetScannerCapabilitiesAsync(scannerId, cancellationToken)
                : await adapter.GetScannerAsync(scannerId, cancellationToken);

            if (selected is null)
            {
                logger.LogWarning(
                    "Запрошенный scannerId не найден: {ScannerId}",
                    SafeLogText(scannerId));
                return Fail(StatusCodes.Status404NotFound, "scanner_device_not_found", "Сканер не найден",
                    "Обновите список сканеров и выберите устройство.");
            }

            if (requiresCapabilities &&
                selected.CapabilityState == ScannerCapabilityState.Unavailable)
            {
                stage = "capabilities";
                logger.LogWarning(
                    "Автовыбор источника невозможен: capabilities недоступны scannerId={ScannerId}",
                    SafeLogText(selected.Id));
                return Fail(StatusCodes.Status503ServiceUnavailable, "scanner_capabilities_unavailable", "Возможности сканера недоступны",
                    "Повторите получение возможностей сканера.");
            }

            stage = "validation";
            ScanSource source;
            ScannerEffectiveSettings effectiveSettings;
            var hasKnownCapabilities =
                selected.CapabilityState != ScannerCapabilityState.Unavailable;

            if (hasKnownCapabilities)
            {
                try
                {
                    source = ScanSourcePolicy.Resolve(
                        requestedSource,
                        duplex,
                        selected.SupportsFlatbed,
                        selected.SupportsFeeder,
                        selected.SupportsDuplex,
                        selected.FeederPaperState);
                }
                catch (ArgumentException exception)
                {
                    logger.LogWarning(
                        "Некорректный запрос источника сканирования exceptionType={ExceptionType} hresult={HResult}",
                        exception.GetType().Name,
                        FormatHResult(exception));
                    return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректные параметры сканирования",
                        "Проверьте параметры сканирования.");
                }
                catch (NotSupportedException exception)
                {
                    logger.LogWarning(
                        "Запрошенный режим сканирования не поддерживается exceptionType={ExceptionType} hresult={HResult}",
                        exception.GetType().Name,
                        FormatHResult(exception));
                    return Fail(StatusCodes.Status422UnprocessableEntity, "scanner_mode_unsupported", "Режим сканирования не поддерживается",
                        "Выберите поддерживаемый режим.");
                }

                try
                {
                    var requestMode = ScannerCapabilityProjection.ResolveMode(requestedSource, duplex);
                    effectiveSettings = ScannerCapabilityProjection.ResolveEffectiveSettings(
                        selected,
                        requestMode,
                        requestedSettings);
                }
                catch (ArgumentException exception)
                {
                    logger.LogWarning(
                        "Некорректные normalized scanner settings exceptionType={ExceptionType} hresult={HResult}",
                        exception.GetType().Name,
                        FormatHResult(exception));
                    return Fail(StatusCodes.Status400BadRequest, "scanner_request_invalid", "Некорректные параметры сканирования",
                        "Проверьте параметры сканирования.");
                }
                catch (NotSupportedException exception)
                {
                    logger.LogWarning(
                        "Scanner settings не поддерживаются выбранным режимом exceptionType={ExceptionType} hresult={HResult}",
                        exception.GetType().Name,
                        FormatHResult(exception));
                    return Fail(StatusCodes.Status422UnprocessableEntity, "scanner_settings_unsupported", "Настройки сканирования не поддерживаются",
                        "Выберите поддерживаемые параметры.");
                }
            }
            else
            {
                source = ResolveExplicitSourceWithoutCapabilities(requestedSource, duplex);
                effectiveSettings = new ScannerEffectiveSettings(
                    requestedSettings.Dpi,
                    requestedSettings.ColorMode,
                    requestedSettings.PaperSize);
            }

            var safeScannerId = publicScannerId;
            resolvedSource = source;
            attempt = 1;
            stage = "scan_adapter";
            void LogAttempt()
            {
                logger.LogInformation(
                    "Начало сканирования scannerId={ScannerId} backend={Backend} requestedSource={RequestedSource} source={ScanSource} attempt={Attempt} capabilityState={CapabilityState} dpi={Dpi} colorMode={ColorMode} paperSize={PaperSize}",
                    safeScannerId, backendName, requestedSourceName, resolvedSource, attempt,
                    selected.CapabilityState.ToString().ToLowerInvariant(),
                    effectiveSettings.Dpi, effectiveSettings.ColorMode, effectiveSettings.PaperSize);
            }

            LogAttempt();
            Stream pdf;
            try
            {
                pdf = await adapter.ScanAsync(
                    selected.Id, source, effectiveSettings, cancellationToken);
            }
            catch (Exception exception) when (
                requestedSource == RequestedScanSource.Auto &&
                source == ScanSource.Feeder &&
                selected.SupportsFlatbed &&
                ScannerFailure.AllowsFallback(exception, selected))
            {
                var cause = exception is ScannerStageException staged ? staged.Cause : exception;
                logger.LogInformation(
                    "scanner.scan outcome=fallback scannerId={ScannerId} backend={Backend} attempt=1 source=Feeder exceptionType={ExceptionType} hresult={HResult}",
                    safeScannerId, backendName, cause.GetType().Name, FormatHResult(cause));
                resolvedSource = ScanSource.Glass;
                attempt = 2;
                cancellationToken.ThrowIfCancellationRequested();
                LogAttempt();
                pdf = await adapter.ScanAsync(
                    selected.Id, ScanSource.Glass, effectiveSettings, cancellationToken);
            }

            stage = "pdf_handoff";
            if (!pdf.CanRead || (pdf.CanSeek && pdf.Length == 0))
            {
                await pdf.DisposeAsync();
                logger.LogError("Сканер не вернул PDF scannerId={ScannerId}", safeScannerId);
                return Fail(StatusCodes.Status502BadGateway, "scanner_pdf_failed", "Сканер не вернул PDF",
                    "Не получен читаемый PDF. Повторите операцию.");
            }

            logger.LogInformation("Сканирование успешно завершено scannerId={ScannerId} source={Source} attempt={Attempt} elapsedMs={ElapsedMs:F1}",
                safeScannerId, resolvedSource, attempt, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Results.Stream(pdf, contentType: "application/pdf");
        }
        catch (ScannerOperationTimeoutException exception)
        {
            logger.LogWarning(
                "Превышен deadline scanner operation operation={Operation} backend={Backend} scannerId={ScannerId} timeoutMs={TimeoutMs}",
                OperationName(exception.Operation),
                exception.Backend,
                SafeLogText(scannerId),
                (long)exception.Timeout.TotalMilliseconds);
            stage = OperationName(exception.Operation);
            return Fail(StatusCodes.Status504GatewayTimeout, "scanner_operation_timeout",
                "Превышено время ожидания операции со сканером",
                "Дождитесь готовности устройства и повторите запрос.", stage);
        }
        catch (ScannerWorkerRecoveryException exception)
        {
            logger.LogError(
                "Не удалось восстановить scanner worker operation={Operation} backend={Backend} scannerId={ScannerId} workerPid={WorkerPid}",
                OperationName(exception.Operation),
                exception.Backend,
                SafeLogText(scannerId),
                exception.WorkerProcessId);
            stage = OperationName(exception.Operation);
            return Fail(StatusCodes.Status503ServiceUnavailable, "scanner_worker_recovery_failed",
                "Не удалось восстановить подсистему сканирования",
                "Передайте идентификатор операции специалисту.", stage);
        }

        catch (ScannerBackendUnavailableException exception)
        {
            var diagnosticException = exception.InnerException ?? exception;
            logger.LogWarning(
                "Backend выбранного сканера недоступен backend={Backend} scannerId={ScannerId} exceptionType={ExceptionType} hresult={HResult}",
                exception.Backend,
                SafeLogText(scannerId),
                diagnosticException.GetType().Name,
                FormatHResult(diagnosticException));
            stage = "discovery";
            return Fail(StatusCodes.Status503ServiceUnavailable, "scanner_backend_unavailable",
                "Подсистема сканера недоступна", "Проверьте доступность устройства и его подсистемы.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Сканирование отменено scannerId={ScannerId}",
                selected is null ? null : SafeLogText(selected.Id));
            throw;
        }
        catch (Exception exception)
        {
            var cause = exception;
            if (exception is ScannerStageException staged)
            {
                stage = staged.Stage;
                pageCount = staged.PageCount;
                cause = staged.Cause;
                logger.LogWarning("scanner.scan stage={Stage} pageCount={PageCount}", stage, pageCount);
            }
            // Не использовать Message, StackTrace или произвольные поля исключения.
            Exception? diagnostic = cause;
            for (var depth = 0; diagnostic is not null && depth < 4; depth++)
            {
                logger.LogError(
                    "Ошибка сканирования scannerId={ScannerId} exceptionType={ExceptionType} hresult={HResult} depth={Depth}",
                    publicScannerId, SafeLogText(diagnostic.GetType().Name), FormatHResult(diagnostic), depth);
                diagnostic = diagnostic.InnerException;
            }
            var failure = ScannerFailure.Classify(exception);
            return Fail(StatusCodes.Status502BadGateway, failure.Code, failure.Title, failure.Detail);
        }
        finally
        {
            Volatile.Write(ref busy, 0);
            acquisitionGate.Release();
        }
    }

    internal static IResult InvalidJsonProblem(string? operationId, string title)
    {
        var fields = new Dictionary<string, object?> { ["code"] = "scanner_request_invalid", ["stage"] = "validation" };
        if (operationId is not null) fields["operationId"] = operationId;
        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title,
            detail: "Передайте корректный JSON-запрос сканирования.", extensions: fields);
    }

    private static string OperationName(ScannerOperationKind operation) => operation switch
    {
        ScannerOperationKind.Discovery => "discovery",
        ScannerOperationKind.Capabilities => "capabilities",
        ScannerOperationKind.Acquisition => "acquisition",
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
    };

    private static ScanSource ResolveExplicitSourceWithoutCapabilities(
        RequestedScanSource source,
        bool duplex) => source switch
    {
        RequestedScanSource.Flatbed when !duplex => ScanSource.Glass,
        RequestedScanSource.Feeder when !duplex => ScanSource.Feeder,
        RequestedScanSource.Feeder when duplex => ScanSource.Duplex,
        _ => throw new ArgumentException("Для source=auto требуется capability probe.")
    };

    private static bool TryParseRequestedSource(
        string? value,
        out RequestedScanSource source)
    {
        switch (value)
        {
            case null:
            case "auto":
                source = RequestedScanSource.Auto;
                return true;
            case "flatbed":
                source = RequestedScanSource.Flatbed;
                return true;
            case "feeder":
                source = RequestedScanSource.Feeder;
                return true;
            default:
                source = default;
                return false;
        }
    }

    private static bool TryParseRequestedSettings(
        ScanSettings? settings,
        out ScannerRequestedSettings requested)
    {
        if (settings?.Dpi is int dpi && dpi <= 0)
        {
            requested = default;
            return false;
        }

        if (!ScannerSettingNames.TryParseColorMode(settings?.ColorMode, out var colorMode) ||
            !ScannerSettingNames.TryParsePaperSize(settings?.PaperSize, out var paperSize))
        {
            requested = default;
            return false;
        }

        requested = new ScannerRequestedSettings(settings?.Dpi, colorMode, paperSize);
        return true;
    }

    private static string SafeLogText(string value)
    {
        return new string(
            value.Where(character => !char.IsControl(character)).Take(200).ToArray());
    }

    private static string FormatHResult(Exception exception) =>
        $"0x{unchecked((uint)exception.HResult):X8}";
}

#pragma warning restore CA2252
