using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>Сколько занято от бюджета: до 80 % — норма, 80–95 % — предупреждение, от 95 % — удаление.</summary>
public enum BudgetLevel
{
    Normal = 0,
    Warning,
    Critical,
}

/// <summary>
/// Временный файл программы вне таблицы файлов рынка (<see cref="DiskBudget.IsOwnedTemp"/>): <c>tmp\</c>, остаток
/// прерванной пересборки в <c>.rebuild\</c>, <c>*.tmp</c> и забытый <c>*.merge</c> в папках инструментов.
/// <paramref name="Path"/> — от папки данных, разделитель <c>/</c>.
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

/// <summary>Итог удаления; <paramref name="Cancelled"/> — остановлено между днями, удалённое до этого в <paramref name="Removed"/>.</summary>
public sealed record BudgetRun(IReadOnlyList<BudgetItem> Removed, IReadOnlyList<BudgetKept> Kept, bool Cancelled = false)
{
    public long Bytes => Removed.Sum(r => r.Bytes);
}

/// <summary>
/// Бюджет диска (план 4А.7, утверждён ADK 2026-12-10; DATABASE_DESIGN.md §4.5). С 80 % — предупреждение. С 95 % удаляется
/// самое старое из разрешённого, пока занятое не станет ≤ 90 %: временные файлы программы (старше суток) → сырой журнал
/// (кроме последних 3 дней; только дни, которые хранилище уже содержит целиком) → события стакана целыми днями (кроме
/// последних 30 дней). Сделки, крипто-события, спецификации, отметки удалений, каталог, свечи истории, эталоны и
/// отложенные <c>.bad</c> не удаляются никогда. Сегодняшний день UTC и файлы, менявшиеся последние 10 минут, не
/// трогаются. Свободно на диске меньше 20 ГБ — только предупреждение. <see cref="Plan"/> — чистое решение без диска;
/// <see cref="Apply"/> ещё раз проверяет каждый путь и удаляет, сначала записав отметку (<see cref="RemovalHistory"/>) и
/// строку журнала <c>logs\storage-ГГГГ-ММ.jsonl</c>.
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
    /// Путь <paramref name="full"/> лежит внутри папки <paramref name="root"/> (оба полные). Корень диска (<c>D:\</c>) уже
    /// кончается разделителем — второй не добавляется.
    /// </summary>
    public static bool IsInside(string root, string full)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(full);
        var prefix = System.IO.Path.EndsInDirectorySeparator(root) ? root : root + System.IO.Path.DirectorySeparatorChar;
        return full.Length > prefix.Length && full.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>Папка данных — корень диска: временные файлы там не только наши, их бюджет не трогает.</summary>
    public static bool IsDriveRoot(string dataRoot)
    {
        var full = System.IO.Path.GetFullPath(dataRoot);
        return string.Equals(System.IO.Path.TrimEndingDirectorySeparator(full), System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetPathRoot(full) ?? string.Empty), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Временный файл программы: всё в <c>tmp\</c> и <c>.rebuild\</c> папки данных, <c>*.tmp</c> и <c>*.merge</c> только в
    /// папках инструментов (<c>{биржа}\{рынок}\{символ}\…</c>, <c>raw\{биржа}\{рынок}\{символ}\…</c>). Чужие файлы с
    /// таким именем где-то ещё, свечи истории, эталоны и <c>.bad</c> — нет.
    /// </summary>
    public static bool IsOwnedTemp(string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        var parts = relative.Split('/');
        var name = parts[^1];
        if (parts.Any(p => p.Length == 0 || p == "." || p == "..") || name.Contains(".bad", StringComparison.Ordinal)) return false;
        if (parts.Length >= 2 && parts[0] is "tmp" or ".rebuild") return true;
        if (!name.EndsWith(".tmp", StringComparison.Ordinal) && !name.EndsWith(SegmentMerge.MergedSuffix, StringComparison.Ordinal)) return false;
        if (parts.Length >= 4 && InstrumentId.TryParse($"{parts[0]}:{parts[1]}:{parts[2]}", out _)) return true;
        return parts.Length >= 5 && parts[0] == "raw" && InstrumentId.TryParse($"{parts[1]}:{parts[2]}:{parts[3]}", out _);
    }

    /// <summary>
    /// Решение по файлам каталога. <paramref name="journalDone"/> — дни журнала, которые хранилище уже содержит целиком
    /// (только их можно удалить); <see langword="null"/> (узнать не удалось) — сырой журнал не удаляется вовсе.
    /// </summary>
    public static BudgetPlan Plan(
        IReadOnlyList<CatalogFile> files,
        IReadOnlyList<CatalogLoose> loose,
        long usedBytes,
        long budgetBytes,
        long? freeBytes,
        DateTime utcNow,
        IReadOnlySet<(InstrumentId Instrument, DateOnly Day)>? journalDone)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(loose);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budgetBytes);
        var groups = Candidates(files, loose, utcNow, journalDone).ToList();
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
        IReadOnlySet<(InstrumentId Instrument, DateOnly Day)>? journalDone)
    {
        var today = DateOnly.FromDateTime(utcNow);
        var settled = utcNow - MarketCatalog.CloseAfter;

        foreach (var file in loose.Where(f => IsRemovableTemp(f, utcNow)).OrderBy(f => f.ModifiedUtc).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            yield return [new BudgetItem(file.Path, CatalogCategory.Temp, null, null, file.Bytes, null)];
        }

        if (journalDone is not null)
        {
            var journalLast = today.AddDays(-JournalKeepDays);
            var journal = files
                .Where(f => f.Kind == CatalogKind.Journal && f.Day <= journalLast && f.Closed && f.ModifiedUtc <= settled)
                .Where(f => journalDone.Contains((f.Instrument, f.Day)))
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

    /// <summary>Временный файл программы, не менявшийся сутки.</summary>
    private static bool IsRemovableTemp(CatalogLoose file, DateTime utcNow) => IsOwnedTemp(file.Path) && utcNow - file.ModifiedUtc >= TempMinAge;

    /// <summary>
    /// Удаляет <see cref="BudgetPlan.Remove"/> по группам (день стакана — все его файлы вместе). Каждый путь проверяется
    /// ещё раз: удалить можно только сырой журнал, файл стакана и временный файл программы, только внутри папки данных и
    /// только не менявшийся последние 10 минут. Файлы группы сначала открываются без права чтения для других
    /// (<see cref="FileShare.Delete"/>): занят хоть один (окно читает, антивирус) — группа остаётся целиком и без
    /// отметок. Потом — отметки в <c>removed.jsonl</c> (не записались — группа остаётся), строки журнала удалений и
    /// удаление. Остановка проверяется между группами: удалённое до неё возвращается в итоге.
    /// </summary>
    public static BudgetRun Apply(string dataRoot, string logsDirectory, BudgetPlan plan, DateTime utcNow, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(dataRoot));
        var driveRoot = IsDriveRoot(root);
        var removed = new List<BudgetItem>();
        var kept = new List<BudgetKept>();
        var used = plan.UsedBytes;
        foreach (var group in Groups(plan.Remove))
        {
            if (cancel.IsCancellationRequested) return new BudgetRun(removed, kept, Cancelled: true);
            var open = new List<(BudgetItem Item, string Full, FileStream Probe)>();
            try
            {
                var refused = Open(root, driveRoot, group, utcNow, open);
                if (refused is null)
                {
                    // Отметки группы (день стакана — один инструмент) — одной записью: либо все, либо ни одной.
                    try
                    {
                        foreach (var marks in open.Where(o => o.Item.Instrument is not null).GroupBy(o => o.Item.Instrument!.Value))
                        {
                            RemovalHistory.Append(root, marks.Key, [.. marks.Select(o => new RemovedFile(utcNow, o.Item.Path, o.Item.Category, o.Item.Day, o.Probe.Length, o.Item.Sha256, RemovalHistory.Budget))]);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        refused = "не записана отметка удаления: " + e.Message;
                    }
                }

                if (refused is not null)
                {
                    kept.AddRange(group.Select(item => new BudgetKept(item, refused)));
                    continue;
                }

                foreach (var (item, full, probe) in open)
                {
                    var bytes = probe.Length;
                    Log(logsDirectory, utcNow, "remove", item, bytes, used, plan.BudgetBytes, null);
                    try
                    {
                        File.Delete(full);
                        used -= bytes;
                        removed.Add(item with { Bytes = bytes });
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        kept.Add(new BudgetKept(item, e.Message));
                        Log(logsDirectory, utcNow, "kept", item, bytes, used, plan.BudgetBytes, e.Message);
                    }
                }
            }
            finally
            {
                foreach (var (_, _, probe) in open) probe.Dispose();
            }
        }

        return new BudgetRun(removed, kept);
    }

    /// <summary>День стакана — одна группа; остальное — по файлу.</summary>
    private static IEnumerable<List<BudgetItem>> Groups(IReadOnlyList<BudgetItem> items)
    {
        List<BudgetItem>? book = null;
        foreach (var item in items)
        {
            if (item.Category == CatalogCategory.Book && book is { Count: > 0 } && book[0].Instrument == item.Instrument && book[0].Day == item.Day)
            {
                book.Add(item);
                continue;
            }

            if (book is not null) yield return book;
            book = null;
            if (item.Category == CatalogCategory.Book) book = [item];
            else yield return [item];
        }

        if (book is not null) yield return book;
    }

    /// <summary>
    /// Проверяет и открывает файлы группы. <see langword="null"/> — всё открыто (пропавшие файлы пропущены), иначе — почему
    /// группа остаётся.
    /// </summary>
    private static string? Open(string root, bool driveRoot, List<BudgetItem> group, DateTime utcNow, List<(BudgetItem Item, string Full, FileStream Probe)> open)
    {
        foreach (var item in group)
        {
            if (Refuse(item, driveRoot, DateOnly.FromDateTime(utcNow)) is { } reason) return reason;
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, item.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!IsInside(root, full)) return "путь вне папки данных";
            var info = new FileInfo(full);
            if (!info.Exists) continue; // уже удалён (повтор после сбоя, срок журнала)
            if (info.LastWriteTimeUtc > utcNow - MarketCatalog.CloseAfter) return "файл менялся последние 10 минут";
            if (item.Category == CatalogCategory.Temp && utcNow - info.LastWriteTimeUtc < TempMinAge) return "временный файл моложе суток";
            if (info.Attributes.HasFlag(FileAttributes.ReadOnly)) return "файл только для чтения";
            try
            {
                open.Add((item, full, new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Delete)));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // удалён между проверкой и открытием
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return "файл занят: " + e.Message;
            }
        }

        return null;
    }

    /// <summary>Вторая проверка пути: план — открытый тип, удаляется только то, что разрешают правила, что бы в нём ни было.</summary>
    private static string? Refuse(BudgetItem item, bool driveRoot, DateOnly today)
    {
        if (item.Category == CatalogCategory.Temp)
        {
            if (driveRoot) return "папка данных — корень диска: временные файлы не трогаем";
            return IsOwnedTemp(item.Path) ? null : "не временный файл программы";
        }

        var expected = item.Category switch
        {
            CatalogCategory.Journal => CatalogKind.Journal,
            CatalogCategory.Book => CatalogKind.Book,
            _ => (CatalogKind?)null,
        };
        if (expected is null) return "такие файлы бюджет не удаляет";
        if (!MarketCatalog.TryClassify(item.Path, out var kind, out var instrument, out var day) || kind != expected || instrument != item.Instrument || day != item.Day)
        {
            return "путь не совпадает с видом файла";
        }

        var last = today.AddDays(-(kind == CatalogKind.Journal ? JournalKeepDays : BookKeepDays));
        return day <= last ? null : "день под защитой";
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
