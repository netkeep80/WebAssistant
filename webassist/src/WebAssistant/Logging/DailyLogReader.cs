using System.Globalization;

namespace WebAssistant.Logging;

internal sealed class DailyLogReader(string logDirectory)
{
    // Новое поколение файлов отделено от произвольного исторического текста.
    // Writer и browser reader используют один формат; перехода к старому имени нет.
    internal static string CurrentFilePath(string directory, DateOnly date) =>
        Path.Combine(directory, "webassistant-safe-v1-" +
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");

    internal async Task<string?> ReadAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var file = CurrentFilePath(logDirectory, date);
        if (!File.Exists(file))
        {
            return null;
        }

        return await File.ReadAllTextAsync(file, cancellationToken);
    }
}
