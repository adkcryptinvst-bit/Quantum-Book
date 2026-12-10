using System.Globalization;
using System.Text.Json;

namespace QuantumBook.Recorder;

/// <summary>
/// Новый бюджет из окна «Данные» и что ADK подтвердил к удалению (<paramref name="Paths"/>, пути каталога).
/// <paramref name="SetUtc"/> — когда бюджет поставлен.
/// </summary>
internal sealed record BudgetGuard(long BudgetBytes, IReadOnlySet<string> Paths, DateTime SetUtc);

/// <summary>
/// Подтверждение нового бюджета из окна «Данные» на диске: <c>data\budget-confirmed.json</c>. Пока оно есть, из-за
/// бюджета удаляется только подтверждённое; его снимает проверка каталога, применившая этот бюджет (часы в порядке),
/// после которой бюджету больше ничего не нужно. Файл переживает перезапуск записи: бюджет, который окно сохранило в
/// настройки, не удалит после перезапуска непоказанного. Пишется атомарно (временный файл и замена).
/// </summary>
internal static class BudgetConfirmation
{
    public const string FileName = "budget-confirmed.json";
    private const int Version = 1;

    public static string PathOf(string dataRoot) => Path.Combine(dataRoot, FileName);

    /// <summary>
    /// Подтверждение с диска. Нет файла — <see langword="null"/>. Файл испорчен — откладывается как <c>.bad</c>, а
    /// подтверждённым считается «ничего» для <paramref name="currentBudgetBytes"/> (что было подтверждено, неизвестно):
    /// из-за бюджета не удалится ничего непоказанного, пока ADK не посмотрит в окне. Не прочитан (занят) — так же, но
    /// файл остаётся.
    /// </summary>
    public static BudgetGuard? Read(string dataRoot, long currentBudgetBytes, DateTime utcNow)
    {
        var path = PathOf(dataRoot);
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            var paths = root.GetProperty("paths").EnumerateArray().Select(p => p.GetString() ?? throw new FormatException("пустой путь")).ToHashSet(StringComparer.Ordinal);
            return new BudgetGuard(
                root.GetProperty("budget_bytes").GetInt64(),
                paths,
                DateTime.Parse(root.GetProperty("set_utc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Файл занят (антивирус) — не испорчен: остаётся на месте до следующего запуска, а пока подтверждено «ничего».
            return new BudgetGuard(currentBudgetBytes, new HashSet<string>(StringComparer.Ordinal), utcNow);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
        {
            try
            {
                File.Move(path, path + ".bad", overwrite: true);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
            }

            return new BudgetGuard(currentBudgetBytes, new HashSet<string>(StringComparer.Ordinal), utcNow);
        }
    }

    public static void Save(string dataRoot, BudgetGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        var path = PathOf(dataRoot);
        Directory.CreateDirectory(dataRoot);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var w = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("version", Version);
                w.WriteNumber("budget_bytes", guard.BudgetBytes);
                w.WriteString("set_utc", guard.SetUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                w.WriteStartArray("paths");
                foreach (var p in guard.Paths.Order(StringComparer.Ordinal)) w.WriteStringValue(p);
                w.WriteEndArray();
                w.WriteEndObject();
            }

            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Снять подтверждение. Не удалось — <see langword="false"/> (файл останется до следующей проверки).</summary>
    public static bool Delete(string dataRoot)
    {
        try
        {
            File.Delete(PathOf(dataRoot));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
