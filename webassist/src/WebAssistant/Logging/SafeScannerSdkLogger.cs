using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace WebAssistant.Logging;

// В журнал, доступный браузеру, переносим только известные события закреплённого SDK.
// Не вызываем предоставленный SDK formatter и не передаём его exception или scope.
internal sealed class SafeScannerSdkLogger(ILogger target) : ILogger
{
    private const string DiagnosticFormat =
        "naps2.worker.diagnostic workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} {WorkerDiagnostic}";

    private static readonly HashSet<string> LifecycleFormats = new(StringComparer.Ordinal)
    {
        "worker.acquire event=begin workerType={WorkerType}",
        "worker.acquire event=end workerType={WorkerType} workerPid={WorkerPid} parentPid={ParentPid} workerArchitecture={WorkerArchitecture}",
        "worker.release event=begin workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.release event=end outcome=failure workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.release event=end outcome=forcedKill workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.release event=end outcome=success workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.exit event=end outcome=timeout workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.exit event=end outcome=forcedKill workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
        "worker.exit event=end outcome=success workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
        "worker.exit event=end outcome=alreadyExited workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
        "worker.termination event=requested mode=forcedKill workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.termination event=requested mode=forcedKill reason={Reason} workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.exit event=end outcome=timeout reason={Reason} workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType}",
        "worker.exit event=end outcome=forcedKill reason={Reason} workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} exitCode={ExitCode}",
        "naps2.worker.diagnostic workerPid={WorkerPid} parentPid={ParentPid} workerType={WorkerType} observation=notObservable exceptionType={ExceptionType} hresult={HResult}",
        DiagnosticFormat
    };

    private const string Stage = "(?:sessionOpen|dsOpen|feederSetFalse|feederGetFalse|flatbedCaps|feederSetTrue|feederGetTrue|feederCaps|duplex|metadata)";
    private const string Phase = "(?:sessionOpen|dsOpen)";
    private const string Dsm = "(?:New|NewX64|Old)";
    private const string ExceptionName = @"[A-Za-z_][A-Za-z0-9_]{0,95}";
    private const string HResult = @"0x[0-9A-Fa-f]{8}";

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel)
    {
        try { return target.IsEnabled(logLevel); }
        catch { return false; }
    }

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        try
        {
            if (!IsEnabled(logLevel) ||
                state is not IReadOnlyList<KeyValuePair<string, object?>> fields)
                return;
            var format = fields.FirstOrDefault(x => x.Key == "{OriginalFormat}").Value as string;
            if (format is null || !LifecycleFormats.Contains(format))
                return;

            var projected = format;
            foreach (Match placeholder in Regex.Matches(format, @"\{([A-Za-z]+)\}"))
            {
                var key = placeholder.Groups[1].Value;
                var field = fields.FirstOrDefault(x => x.Key == key).Value;
                var value = SafeField(key, field);
                if (value is null)
                    return;
                projected = projected.Replace(placeholder.Value, value, StringComparison.Ordinal);
            }

            // Create сообщает фактическую выдачу worker в контексте вызывающей операции.
            // Чтение stderr и завершение могут выполняться в унаследованном контексте
            // другой операции. Не переносим его operationId даже при наличии PID.
            if (format.StartsWith("worker.acquire ", StringComparison.Ordinal))
            {
                target.Log(logLevel, eventId, "{ScannerSdkEvent}", projected);
            }
            else
            {
                target.Log(logLevel, eventId, new WorkerOnlyEvent(projected), null,
                    static (entry, _) => entry.Message);
            }
        }
        catch
        {
            // Отказ диагностики не должен прерывать работу или восстановление worker.
        }
    }

    // Явное безопасное состояние для суточного журнала: не брать ambient operationId.
    internal readonly record struct WorkerOnlyEvent(string Message);

    private static string? SafeField(string key, object? value) => key switch
    {
        "WorkerPid" or "ParentPid" when value is int pid && pid > 0 =>
            pid.ToString(CultureInfo.InvariantCulture),
        "ExitCode" when value is int code => code.ToString(CultureInfo.InvariantCulture),
        "WorkerType" => WorkerTypeName(value),
        "WorkerArchitecture" when value is "x86" or "x64" => (string)value,
        "Reason" when value is "deadline" or "clientCancellation" or "workerInitializationFailure" => (string)value,
        "ExceptionType" when value is string name && name.Length <= 96 &&
            Regex.IsMatch(name, @"\A" + ExceptionName + @"\z") => name,
        "HResult" when value is string result && result.Length == 10 &&
            Regex.IsMatch(result, @"\A" + HResult + @"\z") => result,
        "WorkerDiagnostic" when value is string diagnostic => ProjectWorkerDiagnostic(diagnostic),
        _ => null
    };

    private static string? WorkerTypeName(object? value)
    {
        // WorkerType — внутренний enum NAPS2; имя проверяем без вызова произвольного ToString.
        var name = value as string;
        if (value is Enum enumeration &&
            enumeration.GetType().FullName == "NAPS2.Remoting.Worker.WorkerType")
            name = Enum.GetName(enumeration.GetType(), enumeration);
        return name is "Native" or "WinX86" ? name : null;
    }

    private static string? ProjectWorkerDiagnostic(string value)
    {
        if (value.Length > 2048 || value.Any(char.IsControl))
            return null;

        // Эти формы полностью состоят из фиксированных токенов, чисел и имён стадий.
        if (Regex.IsMatch(value, @"\Atwain\.getCaps stage=" + Stage + @" event=begin\z") ||
            Regex.IsMatch(value, @"\Atwain\.getCaps stage=" + Stage + @" event=end outcome=success durationMs=[0-9]{1,18}\z") ||
            Regex.IsMatch(value, @"\Atwain\.getCaps stage=" + Stage + @" event=end outcome=failure durationMs=[0-9]{1,18} exceptionType=" + ExceptionName + @" hresult=" + HResult + @"\z") ||
            Regex.IsMatch(value, @"\Atwain\.dsm event=request requestedDsm=" + Dsm + @"\z") ||
            Regex.IsMatch(value, @"\Atwain\.module phase=" + Phase + @" observation=notLoaded\z") ||
            Regex.IsMatch(value, @"\Atwain\.module phase=" + Phase + @" observation=notObservable exceptionType=" + ExceptionName + @" hresult=" + HResult + @"\z"))
            return value;

        // Пути никогда не переносятся в результат. Допускаются только известные DSM.
        var dsm = Regex.Match(value, @"\A(?<safe>twain\.dsm event=effective requestedDsm=" + Dsm +
            @" resolvedDsm=(?:new|old) effectiveDsm=(?:new|old)) resolvedPath=.*\z");
        if (dsm.Success)
            return dsm.Groups["safe"].Value;

        var module = Regex.Match(value, @"\Atwain\.module phase=(?<phase>" + Phase +
            @") observation=loaded moduleName=(?<name>.*?) modulePath=.*? fileVersion=(?<version>.*?) sha256=(?<hash>[0-9A-Fa-f]{64})\z");
        if (!module.Success)
            return null;
        var name = module.Groups["name"].Value;
        var version = module.Groups["version"].Value;
        var safe = "twain.module phase=" + module.Groups["phase"].Value + " observation=loaded";
        // Допустимое имя файла, но не путь и не произвольное описание модуля.
        if (name.Length <= 128 && Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\.(?:[dD][lL][lL]|[dD][sS]|[eE][xX][eE])\z"))
            safe += " moduleName=" + name;
        if (version.Length <= 48 && Regex.IsMatch(version, @"\A[0-9]{1,8}(?:\.[0-9]{1,8}){0,7}\z"))
            safe += " fileVersion=" + version;
        return safe + " sha256=" + module.Groups["hash"].Value;
    }
}
