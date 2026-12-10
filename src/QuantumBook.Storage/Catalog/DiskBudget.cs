using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.Storage.Catalog;

/// <summary>Сколько занято от бюджета: до 80 % — норма, 80–95 % — предупреждение, от 95 % — удаление.</summary>
public enum BudgetLevel
{
    Normal = 0,
    Warning,
    Critical,
}

/// <summary>
/// Файл папки данных вне таблицы файлов рынка, который можно убрать первым: временный (<c>tmp\</c>, <c>*.tmp</c>,
/// забытый <c>*.merge</c>) или остаток прерванной пересборки (<c>.rebuild\</c>). <paramref name="Path"/> — от папки
/// данных, разделитель <c>/</c>.
/// </summary>
public sealed record CatalogLoose(string Path, string Category, long Bytes, DateTime ModifiedUtc);

/// <summary>Файл, который удаляется (или удалится первым при нехватке места).</summary>
public sealed record BudgetItem(string Path, string Category, InstrumentId? Instrument, DateOnly? Day, long Bytes, string? Sha256);

/// <summary>Файл, который удалить не удалось, и почему.</summary>
public sealed record BudgetKept(BudgetItem Item, string Error);

/// <summary>
/// Решение бюджета: занято (<paramref name="UsedBytes"/>, по каталогу — вся папка данных), уровень, мало ли места на
/// диске, что удалить сейчас (<paramref name="Remove"/>, пусто ниже 95 %) и что уйдёт первым, если место кончится
/// (<paramref name="Next"/>, видно в «Диагностике» заранее).
/// </summary>
public sealed record BudgetPlan(
    long UsedBytes,
    long BudgetBytes,
    long? FreeBytes,
    BudgetLevel Level,
    bool LowDisk,
    IReadOnlyList<BudgetItem> Remove,
    IReadOnlyList<BudgetItem> Next)
{
    /// <summary>Сколько останется после удаления <see cref="Remove"/>.</summary>
    public long UsedAfter => UsedBytes - Remove.Sum(r => r.Bytes);

    /// <summary>Занято ≥ 95 %, а удалить по правилам столько, чтобы стало ≤ 90 %, нечего.</summary>
    public bool Exceeded => Level == BudgetLevel.Critical && !DiskBudget.AtOrBelow(UsedAfter, BudgetBytes, DiskBudget.TargetPercent);
}

/// <summary>Итог удаления.</summary>
public sealed record BudgetRun(IReadOnlyList<BudgetItem> Removed, IReadOnlyList<BudgetKept> Kept)
{
    public long Bytes => Removed.Sum(r => r.Bytes);
}

/// <summary>
/// Бюджет диска (план 4А.7, утверждён ADK 2026-12-10; DATABASE_DESIGN.md §4.5). С 80 % — предупреждение. С 95 % удаляется
/// самое старое из разрешённого, пока занятое не станет ≤ 90 %: временные файлы (старше суток) → сырой журнал (кроме
/// последних 3 дней и дней, которые ждут пересборки) → события стакана целыми днями (кроме последних 30 дней). Сделки,
/// крипто-события, спецификации, отметки удалений, каталог, свечи истории, эталоны и отложенные <c>.bad</c> не удаляются
/// никогда. Сегодняшний день UTC и файлы, менявшиеся последние 10 минут, не трогаются. Свободно на диске меньше 20 ГБ —
/// только предупреждение. <see cref="Plan"/> — чистое решение без диска; <see cref="Apply"/> удаляет, сначала записав
/// отметку (<see cref="RemovalHistory"/>) и строку журнала <c>logs\storage-ГГГГ-ММ.jsonl</c>.
/// </summary>
public static class DiskBudget
{
    public const int WarnPercent = 80;
    public const int ActPercent = 95;
    public const int TargetPercent = 90;

    /// <summary>Сырой журнал: сегодня и два прошлых дня остаются при любой нехватке места.</summary>
    public const int JournalKeepDays = 3;

    /// <summary>События стакана: последние 30 дней (с сегодняшним) остаются при любой нехватке места.</summary>
    public const int BookKeepDays = 30;

    /// <summary>Временный файл удаляется, только если не менялся сутки.</summary>
    public static readonly TimeSpan TempMinAge = TimeSpan.FromDays(1);

    /// <summary>Меньше этого свободно на диске — красное предупреждение.</summary>
    public const long LowDiskBytes = 20L << 30;

    /// <summary>Сколько файлов «уйдёт первым» показывать.</summary>
    public const int NextShown = 5;

    public const string LogPrefix = "storage-";

    public static bool AtOrAbove(long used, long budget, int percent) => (Int128)used * 100 >= (Int128)budget * percent;

    public static bool AtOrBelow(long used, long budget, int percent) => (Int128)used * 100 <= (Int128)budget * percent;

    public static BudgetLevel LevelOf(long used, long budget)
        => AtOrAbove(used, budget, ActPercent) ? BudgetLevel.Critical
            : AtOrAbove(used, budget, WarnPercent) ? BudgetLevel.Warning
            : BudgetLevel.Normal;

    /// <summary>Процент занятого, вниз до целого (для текста).</summary>
    public static int Percent(long used, long budget) => budget <= 0 ? 0 : (int)Int128.Min(999, (Int128)used * 100 / budget);

    /// <summary>Свободно на диске с папкой данных; <see langword="null"/> — узнать не удалось.</summary>
    public static long? FreeBytes(string dataRoot)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(dataRoot));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Решение по файлам каталога. <paramref name="awaitingRebuild"/> — дни журнала, которые ещё ждут пересборки;
    /// <see langword="null"/> (узнать не удалось) — сырой журнал не удаляется вовсе.
    /// </summary>
    public static BudgetPlan Plan(
        IReadOnlyList<CatalogFile> files,
        IReadOnlyList<CatalogLoose> loose,
        long usedBytes,
        long budgetBytes,
        long? freeBytes,
        DateTime utcNow,
        IReadOnlySet<(InstrumentId Instrument, DateOnly Day)>? awaitingRebuild)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(loose);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budgetBytes);
        var groups = Candidates(files, loose, utcNow, awaitingRebuild).ToList();
        var level = LevelOf(usedBytes, budgetBytes);
        var remove = new List<BudgetItem>();
        if (level == BudgetLevel.Critical)
        {
            var after = usedBytes;
            foreach (var group in groups)
            {
                if (AtOrBelow(after, budgetBytes, TargetPercent)) break;
                remove.AddRange(group);
                after -= group.Sum(g => g.Bytes);
            }
        }

        return new BudgetPlan(
            usedBytes,
            budgetBytes,
            freeBytes,
            level,
            freeBytes is { } free && free < LowDiskBytes,
            remove,
            [.. groups.SelectMany(g => g).Take(NextShown)]);
    }

    /// <summary>Кандидаты по порядку удаления; группа удаляется целиком (день стакана — все его файлы).</summary>
    private static IEnumerable<IReadOnlyList<BudgetItem>> Candidates(
        IReadOnlyList<CatalogFile> files,
        IReadOnlyList<CatalogLoose> loose,
        DateTime utcNow,
        IReadOnlySet<(InstrumentId Instrument, DateOnly Day)>? awaitingRebuild)
    {
        var today = DateOnly.FromDateTime(utcNow);
        var settled = utcNow - MarketCatalog.CloseAfter;

        foreach (var file in loose.Where(f => IsRemovableTemp(f, utcNow)).OrderBy(f => f.ModifiedUtc).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            yield return [new BudgetItem(file.Path, CatalogCategory.Temp, null, null, file.Bytes, null)];
        }

        if (awaitingRebuild is not null)
        {
            var journalLast = today.AddDays(-JournalKeepDays);
            var journal = files
                .Where(f => f.Kind == CatalogKind.Journal && f.Day <= journalLast && f.Closed && f.ModifiedUtc <= settled)
                .Where(f => !awaitingRebuild.Contains((f.Instrument, f.Day)))
                .OrderBy(f => f.Day)
                .ThenBy(f => f.Path, StringComparer.Ordinal);
            foreach (var file in journal) yield return [Item(file)];
        }

        var bookLast = today.AddDays(-BookKeepDays);
        var days = files
            .Where(f => f.Kind == CatalogKind.Book && f.Day <= bookLast)
            .GroupBy(f => (f.Instrument, f.Day))
            .OrderBy(g => g.Key.Day)
            .ThenBy(g => g.Key.Instrument.ToString(), StringComparer.Ordinal);
        foreach (var day in days)
        {
            // День стакана уходит только целиком: если какой-то его файл ещё не закрыт, ждём следующей проверки.
            if (day.Any(f => !f.Closed || f.ModifiedUtc > settled)) continue;
            yield return [.. day.OrderBy(f => f.Path, StringComparer.Ordinal).Select(Item)];
        }
    }

    private static BudgetItem Item(CatalogFile file) => new(file.Path, CatalogCategory.Of(file.Kind), file.Instrument, file.Day, file.Bytes, file.Sha256);

    /// <summary>Временный файл, не менявшийся сутки; в свечах истории и эталонах ничего не удаляется даже с таким именем.</summary>
    private static bool IsRemovableTemp(CatalogLoose file, DateTime utcNow)
    {
        var top = file.Path.Split('/')[0];
        if (top is "history" or "fixtures") return false;
        var temp = file.Category == CatalogCategory.Temp
                   || (file.Category == CatalogCategory.Rebuild && file.Path.StartsWith(".rebuild/", StringComparison.Ordinal));
        return temp && utcNow - file.ModifiedUtc >= TempMinAge;
    }

    /// <summary>
    /// Удаляет <see cref="BudgetPlan.Remove"/>. Перед каждым файлом рынка — отметка в <c>removed.jsonl</c> инструмента
    /// (не записалась — файл остаётся) и строка журнала удалений. Занятый файл или изменившийся за последние 10 минут
    /// остаётся, удаление идёт дальше; следующая проверка попробует снова.
    /// </summary>
    public static BudgetRun Apply(string dataRoot, string logsDirectory, BudgetPlan plan, DateTime utcNow, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var root = System.IO.Path.GetFullPath(dataRoot);
        var removed = new List<BudgetItem>();
        var kept = new List<BudgetKept>();
        var used = plan.UsedBytes;
        foreach (var item in plan.Remove)
        {
            cancel.ThrowIfCancellationRequested();
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, item.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                kept.Add(new BudgetKept(item, "путь вне папки данных"));
                continue;
            }

            var info = new FileInfo(full);
            if (!info.Exists) continue; // уже удалён (повтор после сбоя, срок журнала)
            if (info.LastWriteTimeUtc > utcNow - MarketCatalog.CloseAfter)
            {
                kept.Add(new BudgetKept(item, "файл менялся последние 10 минут"));
                continue;
            }

            try
            {
                if (item.Instrument is { } id)
                {
                    RemovalHistory.Append(root, id, new RemovedFile(utcNow, item.Path, item.Category, item.Day, info.Length, item.Sha256, RemovalHistory.Budget));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                kept.Add(new BudgetKept(item, "не записана отметка удаления: " + e.Message));
                continue;
            }

            Log(logsDirectory, utcNow, "remove", item, info.Length, used, plan.BudgetBytes, null);
            try
            {
                File.Delete(full);
                used -= info.Length;
                removed.Add(item with { Bytes = info.Length });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                kept.Add(new BudgetKept(item, e.Message));
                Log(logsDirectory, utcNow, "kept", item, info.Length, used, plan.BudgetBytes, e.Message);
            }
        }

        return new BudgetRun(removed, kept);
    }

    /// <summary>Журнал удалений для человека. Не записался (нет папки, диск занят) — удаление не останавливается: отметка уже в данных.</summary>
    private static void Log(string logsDirectory, DateTime utcNow, string action, BudgetItem item, long bytes, long used, long budget, string? error)
    {
        try
        {
            Directory.CreateDirectory(logsDirectory);
            var path = System.IO.Path.Combine(logsDirectory, LogPrefix + utcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl");
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("at", utcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                w.WriteString("action", action);
                w.WriteString("path", item.Path);
                w.WriteString("category", item.Category);
                w.WriteNumber("bytes", bytes);
                if (item.Sha256 is { } sha) w.WriteString("sha256", sha);
                w.WriteString("reason", RemovalHistory.Budget);
                w.WriteNumber("used", used);
                w.WriteNumber("budget", budget);
                w.WriteNumber("percent", Percent(used, budget));
                if (error is not null) w.WriteString("error", error);
                w.WriteEndObject();
            }

            buffer.WriteByte((byte)'\n');
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            file.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Отметка в removed.jsonl уже есть; журнал для человека — второстепенный.
        }
    }

    /// <summary>Как назвать файл в окне: «сырой журнал Binance BTCUSDT 12.11.2026 (2,3 ГБ)» без объёма.</summary>
    public static string Describe(BudgetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var what = new StringBuilder(CatalogCategory.Describe(item.Category));
        if (item.Instrument is { } id) what.Append(' ').Append(id.Venue).Append(' ').Append(id.Symbol);
        if (item.Day is { } day) what.Append(' ').Append(day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
        if (item.Instrument is null) what.Append(' ').Append(item.Path);
        else if (item.Category == CatalogCategory.Book) what.Append(' ').Append(System.IO.Path.GetFileName(item.Path));
        return what.ToString();
    }
}
