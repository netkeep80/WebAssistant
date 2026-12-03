using NAPS2.Scan.Exceptions;

#pragma warning disable CA2252

namespace WebAssistant.Scanning;

// Стадия и число полученных страниц — сведения адаптера, а не вывод из текста исключения.
internal sealed class ScannerStageException(
    string stage, Exception cause, int? pageCount = null)
    : Exception("Ошибка на границе операции сканирования.", cause)
{
    internal string Stage { get; } = stage is "validation" or "discovery" or "capabilities" or
        "acquisition" or "pdf_generation" or "pdf_handoff" ? stage : "scan_adapter";
    internal int? PageCount { get; } = pageCount is >= 0 ? pageCount : null;
    internal Exception Cause => InnerException!;

    internal static bool CanWrap(Exception exception) =>
        exception is not (OperationCanceledException or ScannerOperationTimeoutException
            or ScannerWorkerRecoveryException or ScannerBackendUnavailableException or ScannerStageException);

    // PageStart исключает доказанный ноль при техническом отказе.
    // В закреплённом TWAIN SDK событие TransferReady может потеряться
    // без прекращения передачи, поэтому отсутствие PageStart не доказывает ноль.
    // Явный типизированный empty сохраняет прежнюю семантику.
    internal static ScannerStageException FromCompletedAcquisition(
        Exception cause, int yieldedPages, bool pageStarted, ScannerBackend backend) =>
        new("acquisition", cause,
            yieldedPages == 0 && (pageStarted || backend == ScannerBackend.Twain) &&
            cause is not (DeviceFeederEmptyException or ScannerFeederEmptyException)
                ? null : yieldedPages);

    internal static async Task<T> RunAsync<T>(string stage, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception exception) when (CanWrap(exception))
        {
            throw new ScannerStageException(stage, exception);
        }
    }
}

internal sealed record ScannerFailure(string Code, string Title, string Detail)
{
    internal static ScannerFailure Classify(Exception exception)
    {
        if (exception is ScannerStageException { Stage: "pdf_generation" })
        {
            return new("scanner_pdf_failed", "Не удалось сформировать PDF",
                "Документ не сформирован. Повторите операцию и при повторении ошибки передайте идентификатор операции специалисту.");
        }

        var cause = exception is ScannerStageException staged ? staged.Cause : exception;
        if (cause is ScannerFeederEmptyException or DeviceFeederEmptyException &&
            exception is ScannerStageException { PageCount: > 0 })
        {
            return new("scanner_partial_acquisition_failed", "Получение страниц прервано",
                "После получения страниц операция завершилась ошибкой, документ не передан. Проверьте податчик и повторите операцию.");
        }

        return cause switch
        {
            ScannerFeederEmptyException or DeviceFeederEmptyException => new(
                "scanner_feeder_empty", "Подсистема сообщила об отсутствии страниц в податчике",
                "Проверьте наличие бумаги в податчике или явно выберите сканирование со стекла."),
            DevicePaperJamException => new("scanner_paper_jam", "Сообщено о замятии бумаги",
                "Проверьте податчик и устраните замятие по инструкции устройства."),
            DeviceCoverOpenException => new("scanner_cover_open", "Сообщено об открытой крышке",
                "Проверьте крышку устройства."),
            DeviceBusyException => new("scanner_device_busy", "Устройство занято",
                "Дождитесь завершения другой операции и повторите запрос."),
            DeviceWarmingUpException => new("scanner_device_warming_up", "Устройство прогревается",
                "Дождитесь готовности устройства и повторите запрос."),
            DeviceCommunicationException => new("scanner_device_communication_failed",
                "Ошибка обмена со сканером",
                "Причина сбоя не установлена. Проверьте готовность устройства, соединение и выбранный источник. При пустом податчике можно явно выбрать стекло."),
            DeviceOfflineException => new("scanner_device_unavailable", "Устройство недоступно или отклонило операцию",
                "Точная причина не установлена. Проверьте готовность, соединение и выбранные параметры."),
            DeviceNotFoundException => new("scanner_device_not_found", "Устройство не найдено подсистемой",
                "Проверьте подключение и обновите список сканеров."),
            NoFeederSupportException or NoDuplexSupportException => new(
                "scanner_mode_unsupported", "Режим не поддерживается",
                "Выберите поддерживаемый источник и режим сканирования."),
            _ => new("scanner_unknown_failure", "Ошибка сканирования",
                "Причина не установлена. Повторите запрос или передайте идентификатор операции специалисту.")
        };
    }

    // Только завершившаяся граница acquisition с доказанным нулём страниц.
    // Причина отказа и разрешение альтернативного источника — разные решения.
    internal static bool AllowsFallback(Exception exception, ScannerDevice scanner)
    {
        if (exception is not ScannerStageException { Stage: "acquisition", PageCount: 0 } staged)
            return false;

        return staged.Cause switch
        {
            ScannerFeederEmptyException => scanner.Backend == ScannerBackend.Sane,
            DeviceFeederEmptyException or DeviceCommunicationException or
                DevicePaperJamException or DeviceCoverOpenException or NoFeederSupportException => true,
            DeviceOfflineException => scanner.Backend == ScannerBackend.Sane &&
                scanner.FeederPaperState == FeederPaperState.Unknown,
            _ => false
        };
    }
}

#pragma warning restore CA2252
