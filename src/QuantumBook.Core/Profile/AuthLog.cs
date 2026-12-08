using System.Globalization;
using QuantumBook.Core.Common;

namespace QuantumBook.Core.Profile;

/// <summary>
/// Журнал входов <c>logs\auth-ГГГГММ.log</c>: время, способ, результат. Пароль и его производные не пишутся никогда.
/// Сбой записи журнала не мешает входу.
/// </summary>
public sealed class AuthLog(QuantumPaths paths, TimeProvider time)
{
    private readonly Lock _gate = new();

    public void Write(string method, string result)
    {
        var now = time.GetUtcNow();
        var line = string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-ddTHH:mm:ssZ}\t{method}\t{result}{Environment.NewLine}");
        var file = Path.Combine(paths.LogsDirectory, $"auth-{now:yyyyMM}.log");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(paths.LogsDirectory);
                File.AppendAllText(file, line);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Журнал вторичен: вход не должен ломаться из-за занятого или недоступного файла.
            }
        }
    }
}
