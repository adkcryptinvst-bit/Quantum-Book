using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Serialization;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>Что за файл в каталоге.</summary>
public enum CatalogKind
{
    Trades = 1,
    Book,
    Events,
    /// <summary>Сырой журнал кадров бирж (<c>raw\…\yyyy-MM-dd.qraw</c>).</summary>
    Journal,
}

/// <summary>Откуда данные файла.</summary>
public enum CatalogSource
{
    /// <summary>Наша запись (вживую или пересборка из журнала).</summary>
    Recorded = 1,

    /// <summary>Дневной архив биржи (дозаполнение, 4А.8).</summary>
    Archive,
}

/// <summary>
/// Файл рынка в каталоге. <paramref name="Path"/> — от папки данных, разделитель <c>/</c>. <paramref name="Head"/> —
/// SHA-256 первых 64 КБ: если начало файла другое (файл заменён, например пересборкой спереди), прошлый итог
/// не продолжается, файл проверяется заново целиком. <paramref name="ShaBytes"/> — размер, на котором снят образец
/// <paramref name="Sha256"/> закрытого дня. <paramref name="MissingSinceUtc"/> — файл закрытого дня пропал с диска без
/// отметки удаления (с этого времени): строка и образец SHA-256 остаются, вернувшийся файл сверяется с образцом (TD31).
/// <paramref name="HolesKnown"/> — дыры в данных файла посчитаны (у файлов каталога версии 2 — после первой проверки).
/// </summary>
public sealed record CatalogFile(
    string Path,
    CatalogKind Kind,
    InstrumentId Instrument,
    DateOnly Day,
    string Variant,
    CatalogSource Source,
    long Bytes,
    DateTime ModifiedUtc,
    int Blocks,
    long Records,
    long ValidLength,
    long? FirstTimeUs,
    long? LastTimeUs,
    string? Problem,
    bool Closed,
    string? Sha256,
    DateTime CheckedUtc,
    string? Head,
    long? ShaBytes = null,
    DateTime? MissingSinceUtc = null,
    bool HolesKnown = true);

/// <summary>
/// Интервал из отметки качества (<c>events.qbm</c>): пропуск, обрыв, синхронизация и т. п. <paramref name="AtUs"/> — когда
/// отметка поставлена (у обрыва — когда его заметили; начало <paramref name="FromUs"/> — последние данные потока).
/// </summary>
public sealed record CatalogGap(InstrumentId Instrument, DateOnly Day, string Stream, StreamState State, long FromUs, long? ToUs, string Reason, bool? Recovered, long? AtUs = null);

/// <summary>Всё о днях инструмента из каталога одним снимком (окно «Данные»).</summary>
public sealed record CatalogDays(
    IReadOnlyList<CatalogFile> Files,
    IReadOnlyDictionary<string, IReadOnlyList<DataHole>> Holes,
    IReadOnlyList<CatalogGap> Marks,
    IReadOnlyList<CompletenessMark> Completeness,
    IReadOnlyList<RemovedFile> Removed);

/// <summary>Сколько занимает категория файлов (<see cref="CatalogCategory"/>).</summary>
public sealed record CatalogUsage(string Category, long Files, long Bytes);

/// <summary>Итог каталога для окна: объём, дни, проблемы, когда проверено.</summary>
public sealed record CatalogSummary(
    long TotalBytes,
    IReadOnlyList<CatalogUsage> Usage,
    int Files,
    int Days,
    DateOnly? FirstDay,
    DateOnly? LastDay,
    int Problems,
    int Gaps,
    DateTime? RefreshedUtc,
    DateTime? FullCheckUtc);

/// <summary>
/// Итог одной проверки. <paramref name="Loose"/> — временные файлы и остатки пересборки, найденные при обходе (в таблицу
/// файлов не входят; их первыми убирает бюджет диска, <see cref="DiskBudget"/>).
/// </summary>
public sealed record CatalogRefresh(bool Full, int Files, int Scanned, int Hashed, int Removed, IReadOnlyList<string> Problems, TimeSpan Took, CatalogSummary Summary, IReadOnlyList<CatalogLoose>? Loose = null);

/// <summary>Категории файлов папки данных.</summary>
public static class CatalogCategory
{
    public const string Trades = "trades";
    public const string Book = "book";
    public const string Events = "events";
    public const string Journal = "journal";
    public const string History = "history";
    public const string Fixtures = "fixtures";
    public const string Temp = "temp";
    public const string Rebuild = "rebuild";
    public const string Catalog = "catalog";
    public const string Instruments = "instruments";
    public const string SetAside = "bad";
    public const string Other = "other";

    public static string Of(CatalogKind kind) => kind switch
    {
        CatalogKind.Trades => Trades,
        CatalogKind.Book => Book,
        CatalogKind.Events => Events,
        _ => Journal,
    };

    public static string Describe(string category) => category switch
    {
        Trades => "сделки",
        Book => "стакан",
        Events => "события",
        Journal => "сырой журнал",
        History => "история свечей",
        Fixtures => "эталоны",
        Temp => "временные",
        Rebuild => "пересборка",
        Catalog => "каталог",
        Instruments => "справочник",
        SetAside => "отложенные .bad",
        _ => "прочее",
    };
}

/// <summary>
/// Каталог <c>data\market.db</c> (SQLite, WAL; DATABASE_DESIGN.md §1, §7; STAGE_04.md, 4А.6): какие файлы рынка лежат на
/// диске, что в них (вид, инструмент, день, записи, время), целы ли они и не изменились ли после закрытия дня (SHA-256),
/// интервалы пропусков из отметок качества, все версии спецификаций инструментов, объём прочих папок.
/// Рыночные файлы только читаются; пишется только <c>market.db</c>. Каталог — проекция файлов: испорченный
/// <c>market.db</c> откладывается как <c>.bad</c> и собирается заново. Не потокобезопасен снаружи: методы
/// выполняются по одному (внутренний замок), итог для окна (<see cref="Summary"/>) читается без ожидания.
/// </summary>
public sealed class MarketCatalog : IDisposable
{
    public const string FileName = "market.db";
    public const int SchemaVersion = 3;

    /// <summary>День закрыт, когда он прошёл (UTC) и файл не менялся столько: поздние события после полуночи уже записаны.</summary>
    public static readonly TimeSpan CloseAfter = TimeSpan.FromMinutes(10);

    private readonly string _dataRoot;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly object _readGate = new();
    private SqliteConnection _connection;
    private SqliteConnection? _reader; // только под _readGate
    private bool _disposed; // только под _readGate
    private SqliteTransaction? _readTransaction; // снимок окна (Days); только под _readGate
    private CatalogSummary _summary;

    private MarketCatalog(string dataRoot, string path, SqliteConnection connection, TimeProvider time, string? recovered)
    {
        _dataRoot = dataRoot;
        _path = path;
        _connection = connection;
        _time = time;
        Recovered = recovered;
        _summary = ComputeSummary();
    }

    /// <summary>Что пришлось исправить при открытии или проверке (испорченный каталог отложен и собирается заново).</summary>
    public string? Recovered { get; private set; }

    /// <summary>Каталог испортился во время проверки и собирается заново по файлам: до конца проверки он неполон.</summary>
    public bool Rebuilding => Volatile.Read(ref _rebuilding);

    private bool _rebuilding;

    /// <summary>Итог на момент последней проверки.</summary>
    public CatalogSummary Summary => Volatile.Read(ref _summary);

    public static string PathOf(string dataRoot) => System.IO.Path.Combine(dataRoot, FileName);

    public static MarketCatalog Open(string dataRoot, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        Directory.CreateDirectory(dataRoot);
        var path = PathOf(dataRoot);
        string? recovered = null;
        SqliteConnection connection;
        try
        {
            connection = Connect(path);
        }
        catch (Exception e) when (IsDamaged(e))
        {
            recovered = SetAside(path, e.Message);
            try
            {
                connection = Connect(path);
            }
            catch (SqliteException again)
            {
                throw new IOException($"каталог {FileName}: {again.Message}", again);
            }
        }
        catch (SqliteException e)
        {
            throw new IOException($"каталог {FileName}: {e.Message}", e);
        }

        try
        {
            return new MarketCatalog(dataRoot, path, connection, time ?? TimeProvider.System, recovered);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA journal_mode=WAL;");
            Execute(connection, "PRAGMA synchronous=NORMAL;");
            var check = Scalar(connection, "PRAGMA quick_check;") as string;
            if (check != "ok") throw new InvalidDataException($"проверка SQLite: {check}");
            var version = Convert.ToInt64(Scalar(connection, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
            if (version == 0) CreateSchema(connection);
            else if (version == 2) MigrateFrom2(connection);
            else if (version != SchemaVersion) throw new InvalidDataException($"версия каталога {version}, программа знает {SchemaVersion}");
            else AddMissingColumns(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS files(
                path TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                instrument TEXT NOT NULL,
                day TEXT NOT NULL,
                variant TEXT NOT NULL,
                source INTEGER NOT NULL,
                bytes INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                blocks INTEGER NOT NULL,
                records INTEGER NOT NULL,
                valid_length INTEGER NOT NULL,
                first_us INTEGER,
                last_us INTEGER,
                problem TEXT,
                closed INTEGER NOT NULL,
                sha256 TEXT,
                checked INTEGER NOT NULL,
                head TEXT,
                sha_bytes INTEGER,
                missing INTEGER,
                holes_known INTEGER);
            CREATE INDEX IF NOT EXISTS files_day ON files(instrument, day);
            CREATE TABLE IF NOT EXISTS gaps(
                path TEXT NOT NULL,
                instrument TEXT NOT NULL,
                day TEXT NOT NULL,
                stream TEXT NOT NULL,
                state INTEGER NOT NULL,
                from_us INTEGER NOT NULL,
                to_us INTEGER,
                reason TEXT NOT NULL,
                recovered INTEGER,
                at_us INTEGER,
                PRIMARY KEY(path, stream, state, from_us)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS gaps_day ON gaps(instrument, day);
            CREATE TABLE IF NOT EXISTS specs(
                path TEXT NOT NULL,
                line INTEGER NOT NULL,
                instrument TEXT NOT NULL,
                version INTEGER NOT NULL,
                valid_from_us INTEGER NOT NULL,
                json TEXT NOT NULL,
                PRIMARY KEY(path, line)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS specs_instrument ON specs(instrument, version);
            CREATE TABLE IF NOT EXISTS usage(category TEXT PRIMARY KEY, files INTEGER NOT NULL, bytes INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            """ + Version3Tables, transaction);
        Execute(connection, $"PRAGMA user_version={SchemaVersion};", transaction);
        transaction.Commit();
    }

    /// <summary>
    /// Таблицы версии 3 (план 4А.9): дыры в данных файлов, итоги сверки с архивом (проекция <c>completeness.jsonl</c>,
    /// TD34), удаления (проекция <c>removed.jsonl</c>, TD33).
    /// </summary>
    private const string Version3Tables = """

        CREATE TABLE IF NOT EXISTS holes(
            path TEXT NOT NULL,
            from_us INTEGER NOT NULL,
            to_us INTEGER NOT NULL,
            PRIMARY KEY(path, from_us)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS completeness(
            instrument TEXT NOT NULL,
            day TEXT NOT NULL,
            variant TEXT NOT NULL,
            at INTEGER NOT NULL,
            json TEXT NOT NULL,
            PRIMARY KEY(instrument, day, variant)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS removed(
            path TEXT NOT NULL,
            at INTEGER NOT NULL,
            instrument TEXT NOT NULL,
            day TEXT,
            category TEXT NOT NULL,
            bytes INTEGER NOT NULL,
            reason TEXT NOT NULL,
            PRIMARY KEY(path, at)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS removed_day ON removed(instrument, day);
        """;

    /// <summary>
    /// Переход с версии 2: столбцы «пропал» и «дыры посчитаны» у файлов, «когда поставлена» у отметок и новые таблицы. Строки файлов и образцы SHA-256
    /// остаются; дыры, итоги сверки и удаления заполняются при ближайшей проверке (дыры старых файлов — по заголовкам
    /// блоков, без распаковки).
    /// </summary>
    private static void MigrateFrom2(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, "ALTER TABLE files ADD COLUMN missing INTEGER; ALTER TABLE files ADD COLUMN holes_known INTEGER; ALTER TABLE gaps ADD COLUMN at_us INTEGER;" + Version3Tables, transaction);
        Execute(connection, $"PRAGMA user_version={SchemaVersion};", transaction);
        transaction.Commit();
    }

    /// <summary>
    /// Версия 3 у пробной сборки PR 4А.9а была без столбца <c>gaps.at_us</c>: недостающие столбцы версии 3 добавляются на
    /// месте (повторный запуск ничего не меняет).
    /// </summary>
    private static void AddMissingColumns(SqliteConnection connection)
    {
        (string Table, string Column)[] columns = [("files", "missing"), ("files", "holes_known"), ("gaps", "at_us")];
        foreach (var (table, column) in columns)
        {
            using var command = Command(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c;", null, ("$c", column));
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) Execute(connection, $"ALTER TABLE {table} ADD COLUMN {column} INTEGER;", null);
        }
    }

    /// <summary>Каталог не читается как база этой версии — его можно только отложить и собрать заново.</summary>
    private static bool IsDamaged(Exception e)
        => e is InvalidDataException || e is SqliteException { SqliteErrorCode: 11 or 26 };

    private static string SetAside(string path, string reason)
    {
        SqliteConnection.ClearAllPools();
        // Прежний отложенный каталог не затирается: новый получает время в имени.
        var bad = File.Exists(path + ".bad")
            ? $"{path}.bad-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}"
            : path + ".bad";
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            if (File.Exists(path + suffix)) File.Move(path + suffix, bad + suffix, overwrite: true);
        }

        return $"{FileName} не читается ({reason}), отложен как {System.IO.Path.GetFileName(bad)}; каталог собирается заново по файлам";
    }

    /// <summary>
    /// Проверка: обходит папку данных. Обычная (<paramref name="full"/> = <see langword="false"/>) читает только новые и
    /// изменившиеся файлы и только новые блоки после прошлой проверки; полная («Проверить хранилище») проверяет CRC
    /// всех блоков и SHA-256 всех закрытых дней. Пропавшие файлы убираются из каталога.
    /// </summary>
    public CatalogRefresh Refresh(bool full, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        lock (_gate)
        {
            try
            {
                return RefreshCore(full, progress, cancel);
            }
            catch (SqliteException e) when (IsDamaged(e))
            {
                // Каталог испортился во время работы: откладываем и собираем заново по файлам.
                Volatile.Write(ref _rebuilding, true);
                try
                {
                    Reopen(e.Message);
                    return RefreshCore(full: true, progress, cancel);
                }
                finally
                {
                    Volatile.Write(ref _rebuilding, false);
                }
            }
            catch (SqliteException e)
            {
                throw new IOException($"каталог {FileName}: {e.Message}", e);
            }
        }
    }

    private void Reopen(string reason)
    {
        CloseReader(); // открытый файл каталога не даст его отложить
        _connection.Dispose();
        Recovered = SetAside(_path, reason);
        _connection = Connect(_path);
    }

    private CatalogRefresh RefreshCore(bool full, IProgress<string>? progress, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var now = _time.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);
        var known = LoadFiles(_connection);
        var holesKnown = LoadHolesKnown();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var usage = new Dictionary<string, (long Files, long Bytes)>(StringComparer.Ordinal);
        var problems = new List<string>();
        var specFiles = new List<(string Relative, FileInfo Info)>();
        var logFiles = new List<(InstrumentId Instrument, string Name, string Relative, FileInfo Info)>();
        var loose = new List<CatalogLoose>();
        int scanned = 0, hashed = 0, files = 0;

        foreach (var info in Walk())
        {
            cancel.ThrowIfCancellationRequested();
            var relative = System.IO.Path.GetRelativePath(_dataRoot, info.FullName).Replace('\\', '/');
            if (Classify(relative) is not { } place)
            {
                if (IsSpecHistory(relative)) specFiles.Add((relative, info));
                if (InstrumentLog(relative) is { } log) logFiles.Add((log.Instrument, log.Name, relative, info));
                var category = OtherCategory(relative);
                var (count, bytes) = usage.GetValueOrDefault(category);
                usage[category] = (count + 1, bytes + info.Length);
                if (DiskBudget.IsOwnedTemp(relative))
                {
                    loose.Add(new CatalogLoose(relative, category, info.Length, info.LastWriteTimeUtc));
                }

                continue;
            }

            files++;
            known.TryGetValue(relative, out var old);
            CatalogFile? entry;
            try
            {
                entry = Check(info, relative, place, old, holesKnown.Contains(relative), full, now, today, progress, ref scanned, ref hashed, cancel);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                files--;
                continue; // удалён во время обхода (срок журнала, перенос пересборки) — следующая проверка не увидит
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not SqliteException)
            {
                // Файл занят, недоступен или не разбирается: прежняя запись каталога остаётся, остальные файлы
                // проверяются дальше, следующая проверка попробует снова.
                seen.Add(relative);
                problems.Add($"{relative}: не прочитан ({e.Message})");
                continue;
            }

            seen.Add(relative);
            if (entry is null) entry = old!;
            if (entry.Problem is { } problem) problems.Add($"{relative}: {problem}");
        }

        LoadSpecs(specFiles, full, problems, cancel);
        LoadInstrumentLogs(logFiles, full, problems, cancel);

        // Пропавшие файлы: удалённые по бюджету или сроку (есть в removed.jsonl) и файлы незакрытых дней каталог забывает;
        // файл закрытого дня без отметки удаления остаётся «пропал» с образцом SHA-256 (TD31) — это проблема, пока он не
        // вернётся (тогда сверяется с образцом) или не появится отметка удаления.
        var removed = 0;
        var removedAt = RemovedAt();
        foreach (var (path, old) in known.Where(p => !seen.Contains(p.Key)).ToList())
        {
            // Отметка удаления позже последней проверки файла: удалён после того, как каталог его видел.
            var deliberate = removedAt.TryGetValue(path, out var at) && at >= old.CheckedUtc;
            if (old.Closed && !deliberate)
            {
                if (old.MissingSinceUtc is null) Execute(_connection, "UPDATE files SET missing = $m WHERE path = $p;", null, ("$m", now.Ticks), ("$p", path));
                problems.Add($"{path}: пропал с диска без отметки удаления (образец SHA-256 сохранён)");
                continue;
            }

            Forget(path);
            removed++;
        }

        using (var transaction = _connection.BeginTransaction())
        {
            Execute(_connection, "DELETE FROM usage;", transaction);
            foreach (var (category, (count, bytes)) in usage)
            {
                Execute(_connection, "INSERT INTO usage(category, files, bytes) VALUES($c, $f, $b);", transaction, ("$c", category), ("$f", count), ("$b", bytes));
            }

            SetMeta("refreshed", now, transaction);
            if (full) SetMeta("full_check", now, transaction);
            transaction.Commit();
        }

        var summary = ComputeSummary();
        Volatile.Write(ref _summary, summary);
        return new CatalogRefresh(full, files, scanned, hashed, removed, problems, Stopwatch.GetElapsedTime(started), summary, loose);
    }

    private IEnumerable<FileInfo> Walk()
    {
        // Папки данных нет (диск отключён, папка переименована) — это не «файлов 0»: прошлый итог каталога остаётся.
        if (!Directory.Exists(_dataRoot)) throw new DirectoryNotFoundException("папка данных не найдена: " + _dataRoot);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return new DirectoryInfo(_dataRoot).EnumerateFiles("*", options);
    }

    /// <summary>
    /// Проверка одного файла. <see langword="null"/> — ничего не изменилось. Закрытый день получает SHA-256 один раз, это
    /// образец. Файлы рынка только растут (поздние события, пересборка спереди), поэтому рост закрытого дня принимается
    /// и образец обновляется; файл того же размера с другим SHA-256 или ставший короче — проблема, образец остаётся
    /// прежним, и проблема видна, пока файл не станет прежним.
    /// </summary>
    private CatalogFile? Check(
        FileInfo info,
        string relative,
        Place place,
        CatalogFile? old,
        bool holesKnown,
        bool full,
        DateTime now,
        DateOnly today,
        IProgress<string>? progress,
        ref int scanned,
        ref int hashed,
        CancellationToken cancel)
    {
        // Размер и время — с диска, а не из обхода папки: у файла, в который пишут, Windows отдаёт в списке папки старые.
        info.Refresh();
        var bytes = info.Length;
        var modified = info.LastWriteTimeUtc;
        // Вернувшийся пропавший файл проверяется всегда, даже если размер и время прежние (восстановлен из копии).
        var changed = old is null || old.MissingSinceUtc is not null || old.Bytes != bytes || old.ModifiedUtc != modified;
        var closed = place.Day < today && now - modified >= CloseAfter;
        var baseline = old?.Sha256;
        var tolerance = DataHoles.ToleranceFor(place.Kind);
        if (!changed && !full && !(closed && baseline is null) && old!.Closed == closed && (tolerance is null || holesKnown)) return null;

        progress?.Report($"проверяю {relative}…");
        var head = changed || full ? Head(info.FullName) : old!.Head;
        // Вернувшийся пропавший файл проверяется с начала: его прежний итог не продолжается.
        var resume = !full && old is not null && old.MissingSinceUtc is null && old.Bytes <= bytes && old.Head is not null && old.Head == head ? old : null;

        // Дыры в данных: при продолжении — от прошлых краёв и дыр, иначе с нуля по каждому блоку проверки. Номер блока 0 при
        // продолжении значит, что файл проверяется заново целиком. Дыры файла, проверенного до версии 3, — по заголовкам.
        DataHoles? holes = null;
        var walkHoles = false;
        if (tolerance is { } tol)
        {
            if (resume is null) holes = new DataHoles(tol);
            else if (holesKnown) holes = new DataHoles(tol, old!.FirstTimeUs, old.LastTimeUs, LoadHoles(relative));
            else walkHoles = true;
        }

        Action<int, long, long>? onBlock = holes is null ? null : (index, from, to) =>
        {
            if (index == 0) holes.Reset();
            holes.Add(from, to);
        };
        var (blocks, records, valid, length, first, last, problem) = Scan(info.FullName, place, resume, onBlock, cancel);
        scanned++;
        if (walkHoles)
        {
            holes = new DataHoles(tolerance!.Value);
            SegmentReader.WalkBlocks(info.FullName, valid, (_, from, to) => holes.Add(from, to), cancel);
        }
        if (problem is not null && SegmentReader.IsUnfinished(problem))
        {
            // Последний блок ещё в пути на диск — у файла, в который пишут, это не ошибка.
            problem = closed ? $"повреждённый хвост {length - valid} байт ({problem})" : null;
        }
        else if (problem is not null && valid == 0 && !closed && bytes < 4096)
        {
            problem = null; // файл только что создан, заголовок ещё в пути на диск
        }

        // Образец SHA-256 закрытого дня и размер, на котором он снят: рост принимается (новый образец, когда файл остынет),
        // а файл короче образца или того же размера с другим хэшем — проблема, пока файл не станет прежним.
        var sha = baseline;
        long? shaBytes = baseline is null ? null : old!.ShaBytes ?? old.Bytes;
        string? hashProblem = null;
        // Вернувшийся пропавший файл сверяется с образцом, пока не совпадёт: «вернулся» держится в проблеме файла.
        var returned = baseline is not null && (old!.MissingSinceUtc is not null || old.Problem is { } was && (was.Contains(ReturnedPending, StringComparison.Ordinal) || was.Contains(ReturnedMismatch, StringComparison.Ordinal)));
        if (shaBytes is { } sampled && bytes < sampled)
        {
            hashProblem = $"закрытый день стал короче: {sampled} → {bytes} байт (SHA-256 закрытия сохранён)";
        }
        else if (closed && (baseline is null || changed || full || !old!.Closed || returned))
        {
            progress?.Report($"считаю SHA-256 {relative}…");
            var (actual, prefix) = HashWithPrefix(info.FullName, full ? 0 : RegularHashBytesPerSecond, returned && bytes > shaBytes ? shaBytes!.Value : null, cancel);
            hashed++;
            if (prefix is not null && prefix != baseline)
            {
                // Вернулся больше образца: начало файла (размер образца) должно совпасть с образцом.
                hashProblem = ReturnedMismatch;
            }
            else if (baseline is null || bytes > shaBytes)
            {
                sha = actual;
                shaBytes = bytes;
            }
            else if (actual != baseline)
            {
                hashProblem = "содержимое закрытого дня изменилось (SHA-256 не совпал)";
            }
        }
        else if (returned)
        {
            hashProblem = ReturnedPending; // файл ещё «свежий»: сверка с образцом — когда остынет
        }
        else if (baseline is not null && bytes == shaBytes && old!.Problem is { } previous && previous.Contains("SHA-256 не совпал", StringComparison.Ordinal))
        {
            hashProblem = "содержимое закрытого дня изменилось (SHA-256 не совпал)"; // файл ещё «свежий», но тот же размер
        }

        if (hashProblem is not null) problem = problem is null ? hashProblem : $"{hashProblem}; {problem}";
        List<CatalogGap>? gaps = null;
        if (place.Kind == CatalogKind.Events && (changed || full))
        {
            (gaps, var gapProblem) = ReadGaps(info.FullName, place, cancel);
            if (gapProblem is not null) problem = problem is null ? gapProblem : $"{problem}; {gapProblem}";
        }

        // Дозаполнение из архива биржи (trade-agg.archive.qbt): вариант потока тот же, источник — архив.
        var source = SegmentFormat.IsArchiveVariant(place.Variant, out var variant) ? CatalogSource.Archive : CatalogSource.Recorded;
        var entry = new CatalogFile(
            relative, place.Kind, place.Instrument, place.Day, variant, source,
            bytes, modified, blocks, records, valid, first, last, problem, closed, sha, now, head, shaBytes);
        Save(entry, gaps, holes?.Holes ?? (tolerance is null ? [] : null));
        return entry;
    }

    private static (int Blocks, long Records, long Valid, long Length, long? First, long? Last, string? Problem) Scan(string path, Place place, CatalogFile? resume, Action<int, long, long>? onBlock, CancellationToken cancel)
    {
        if (place.Kind == CatalogKind.Journal)
        {
            var previous = resume is null ? null : new JournalScan(path, place.Instrument, place.Day, resume.Blocks, resume.Records, resume.ValidLength, resume.Bytes, resume.FirstTimeUs, resume.LastTimeUs, null);
            var scan = RawJournalReader.Scan(path, previous, cancel);
            var problem = scan.Problem;
            if (scan.ValidLength > 0 && (scan.Instrument != place.Instrument || scan.Day != place.Day)) problem = $"заголовок ({scan.Instrument}, {scan.Day:yyyy-MM-dd}) не совпадает с местом файла";
            return (scan.Blocks, scan.Records, scan.ValidLength, scan.FileLength, scan.FirstTimeUs, scan.LastTimeUs, problem);
        }
        else
        {
            var header = new SegmentHeader(ToSegmentKind(place.Kind), place.Instrument, place.Day, place.Variant);
            var previous = resume is null ? null : new SegmentScan(path, header, resume.Blocks, resume.Records, resume.ValidLength, resume.Bytes, resume.FirstTimeUs, resume.LastTimeUs, null);
            var scan = SegmentReader.Scan(path, previous, onBlock, cancel);
            var problem = scan.Problem;
            if (scan.ValidLength > 0 && scan.Header != header) problem = $"заголовок ({scan.Header.Kind}, {scan.Header.Instrument}, {scan.Header.Day:yyyy-MM-dd}, «{scan.Header.Variant}») не совпадает с местом файла";
            return (scan.Blocks, scan.Records, scan.ValidLength, scan.FileLength, scan.FirstTimeUs, scan.LastTimeUs, problem);
        }
    }

    private static SegmentKind ToSegmentKind(CatalogKind kind) => kind switch
    {
        CatalogKind.Trades => SegmentKind.Trades,
        CatalogKind.Book => SegmentKind.Book,
        _ => SegmentKind.Events,
    };

    private const int HeadBytes = 64 * 1024;

    /// <summary>SHA-256 первых 64 КБ файла (или всего файла, если он меньше).</summary>
    private static string Head(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        var buffer = new byte[(int)Math.Min(stream.Length, HeadBytes)];
        stream.ReadExactly(buffer);
        return Convert.ToHexStringLower(SHA256.HashData(buffer));
    }

    /// <summary>Обычная проверка читает для SHA-256 не быстрее этого: диск остаётся живой записи (вчерашний журнал — гигабайт).</summary>
    public const long RegularHashBytesPerSecond = 64L << 20;

    /// <summary>
    /// SHA-256 файла кусками по 1 МБ: остановка записи не ждёт конца большого файла. <paramref name="bytesPerSecond"/> &gt; 0 —
    /// не быстрее этого.
    /// </summary>
    private const string ReturnedPending = "вернулся после пропажи: сверка с образцом SHA-256 — когда файл 10 мин не будет меняться";
    private const string ReturnedMismatch = "вернувшийся файл закрытого дня не совпал с образцом SHA-256 (начало файла другое)";

    private static string Hash(string path, long bytesPerSecond, CancellationToken cancel) => HashWithPrefix(path, bytesPerSecond, null, cancel).Full;

    /// <summary>SHA-256 файла и, за тот же проход, его первых <paramref name="prefix"/> байт (сверка начала с образцом).</summary>
    private static (string Full, string? Prefix) HashWithPrefix(string path, long bytesPerSecond, long? prefix, CancellationToken cancel)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var head = prefix is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string? prefixHash = null;
        var buffer = new byte[1 << 20];
        var started = Stopwatch.GetTimestamp();
        long total = 0;
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            if (head is not null && prefixHash is null)
            {
                var take = (int)Math.Min(read, prefix!.Value - total);
                head.AppendData(buffer, 0, take);
                if (total + take == prefix.Value) prefixHash = Convert.ToHexStringLower(head.GetHashAndReset());
            }

            total += read;
            if (bytesPerSecond > 0)
            {
                var ahead = TimeSpan.FromSeconds((double)total / bytesPerSecond) - Stopwatch.GetElapsedTime(started);
                if (ahead > TimeSpan.Zero && cancel.WaitHandle.WaitOne(ahead)) cancel.ThrowIfCancellationRequested();
            }
        }

        return (Convert.ToHexStringLower(hash.GetHashAndReset()), prefixHash);
    }

    /// <summary>
    /// Интервалы из отметок качества файла событий (кроме «норма» и ошибок разбора). Открытая и закрытая отметка одного
    /// интервала (тот же поток, состояние и начало) склеиваются: остаётся закрытая.
    /// </summary>
    private static (List<CatalogGap> Gaps, string? Problem) ReadGaps(string path, Place place, CancellationToken cancel)
    {
        var gaps = new Dictionary<(string, StreamState, long), CatalogGap>();
        string? problem = null;
        try
        {
            foreach (var e in SegmentReader.ReadEvents(path))
            {
                cancel.ThrowIfCancellationRequested();
                if (e is not QualityEvent q || q.State == StreamState.Normal || (q.Meta.Flags & EventFlags.ParseError) != 0) continue;
                var key = (q.Stream.ToString(), q.State, q.FromUs);
                if (gaps.TryGetValue(key, out var known) && known.ToUs is not null && q.ToUs is null) continue;
                gaps[key] = new CatalogGap(place.Instrument, place.Day, key.Item1, q.State, q.FromUs, q.ToUs, q.Reason, q.Recovered, q.Meta.EventTimeUs);
            }
        }
        catch (InvalidDataException)
        {
            // Испорченный блок — это уже проблема файла (Scan); интервалы до него прочитаны.
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not IOException and not UnauthorizedAccessException)
        {
            // Блок цел (CRC), но запись не разбирается: файл другой версии программы или ошибка разбора. Интервалы до неё есть.
            problem = $"отметки качества не разбираются ({e.GetType().Name}: {e.Message})";
        }

        return ([.. gaps.Values], problem);
    }

    /// <param name="holes">Дыры файла (все, заменяют прежние); <see langword="null"/> — не считались, прежних нет.</param>
    private void Save(CatalogFile entry, List<CatalogGap>? gaps, IReadOnlyList<DataHole>? holes)
    {
        using var transaction = _connection.BeginTransaction();
        Execute(_connection, """
            INSERT INTO files(path, kind, instrument, day, variant, source, bytes, modified, blocks, records, valid_length, first_us, last_us, problem, closed, sha256, checked, head, sha_bytes, missing, holes_known)
            VALUES($path, $kind, $instrument, $day, $variant, $source, $bytes, $modified, $blocks, $records, $valid, $first, $last, $problem, $closed, $sha, $checked, $head, $sha_bytes, NULL, $holes_known)
            ON CONFLICT(path) DO UPDATE SET kind = excluded.kind, instrument = excluded.instrument, day = excluded.day, variant = excluded.variant,
                source = excluded.source, bytes = excluded.bytes, modified = excluded.modified, blocks = excluded.blocks, records = excluded.records,
                valid_length = excluded.valid_length, first_us = excluded.first_us, last_us = excluded.last_us, problem = excluded.problem,
                closed = excluded.closed, sha256 = excluded.sha256, checked = excluded.checked, head = excluded.head, sha_bytes = excluded.sha_bytes,
                missing = NULL, holes_known = excluded.holes_known;
            """,
            transaction,
            ("$path", entry.Path),
            ("$kind", (int)entry.Kind),
            ("$instrument", entry.Instrument.ToString()),
            ("$day", Day(entry.Day)),
            ("$variant", entry.Variant),
            ("$source", (int)entry.Source),
            ("$bytes", entry.Bytes),
            ("$modified", entry.ModifiedUtc.Ticks),
            ("$blocks", entry.Blocks),
            ("$records", entry.Records),
            ("$valid", entry.ValidLength),
            ("$first", entry.FirstTimeUs),
            ("$last", entry.LastTimeUs),
            ("$problem", entry.Problem),
            ("$closed", entry.Closed ? 1 : 0),
            ("$sha", entry.Sha256),
            ("$checked", entry.CheckedUtc.Ticks),
            ("$head", entry.Head),
            ("$sha_bytes", entry.ShaBytes),
            ("$holes_known", holes is null ? 0 : 1));
        Execute(_connection, "DELETE FROM holes WHERE path = $p;", transaction, ("$p", entry.Path));
        foreach (var hole in holes ?? [])
        {
            Execute(_connection, "INSERT INTO holes(path, from_us, to_us) VALUES($p, $f, $t);", transaction, ("$p", entry.Path), ("$f", hole.FromUs), ("$t", hole.ToUs));
        }

        if (gaps is not null)
        {
            Execute(_connection, "DELETE FROM gaps WHERE path = $p;", transaction, ("$p", entry.Path));
            foreach (var g in gaps)
            {
                Execute(_connection, """
                    INSERT INTO gaps(path, instrument, day, stream, state, from_us, to_us, reason, recovered, at_us)
                    VALUES($path, $instrument, $day, $stream, $state, $from, $to, $reason, $recovered, $at);
                    """,
                    transaction,
                    ("$path", entry.Path),
                    ("$instrument", g.Instrument.ToString()),
                    ("$day", Day(g.Day)),
                    ("$stream", g.Stream),
                    ("$state", (int)g.State),
                    ("$from", g.FromUs),
                    ("$to", g.ToUs),
                    ("$reason", g.Reason),
                    ("$recovered", g.Recovered is { } r ? (r ? 1 : 0) : null),
                    ("$at", g.AtUs));
            }
        }

        transaction.Commit();
    }

    // ---------- Запросы ----------

    /// <summary>
    /// Запрос окна через соединение только для чтения (<see cref="Reader"/>) под <c>_readGate</c>. Сбой SQLite закрывает
    /// соединение: следующий запрос откроет его заново.
    /// </summary>
    private T Read<T>(Func<SqliteConnection, SqliteTransaction?, T> query)
    {
        lock (_readGate)
        {
            var connection = Reader();
            try
            {
                return query(connection, _readTransaction);
            }
            catch (SqliteException)
            {
                if (_readTransaction is null)
                {
                    _reader?.Dispose();
                    _reader = null;
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Всё о днях инструмента одним снимком (одна транзакция чтения): файлы с пропавшими, дыры, отметки качества (с
    /// <paramref name="marksFrom"/>: интервал мог начаться раньше), итоги сверки, удаления. Проверка каталога пишет по
    /// файлу, а снимок видит каталог на один момент.
    /// </summary>
    public CatalogDays Days(InstrumentId instrument, DateOnly from, DateOnly to, DateOnly marksFrom)
    {
        lock (_readGate)
        {
            var connection = Reader();
            try
            {
                using var transaction = connection.BeginTransaction(deferred: true);
                _readTransaction = transaction;
                var days = new CatalogDays(
                    Files(instrument, from, to, withMissing: true),
                    Holes(instrument, from, to),
                    Gaps(instrument, marksFrom, to.AddDays(1)), // отметка, закрытая после полуночи, лежит в файле следующего дня
                    Completeness(instrument, from, to),
                    Removed(instrument, from, to));
                transaction.Commit();
                return days;
            }
            catch (SqliteException)
            {
                _readTransaction = null;
                _reader?.Dispose();
                _reader = null;
                throw;
            }
            finally
            {
                _readTransaction = null;
            }
        }
    }

    /// <summary>
    /// Файлы каталога, которые есть на диске (все или инструмента за дни), по пути. <paramref name="withMissing"/> —
    /// вместе с пропавшими файлами закрытых дней (<see cref="CatalogFile.MissingSinceUtc"/>).
    /// </summary>
    public IReadOnlyList<CatalogFile> Files(InstrumentId? instrument = null, DateOnly? from = null, DateOnly? to = null, bool withMissing = false)
        => Read((connection, transaction) => (IReadOnlyList<CatalogFile>)[.. LoadFiles(connection, transaction).Values
            .Where(f => (withMissing || f.MissingSinceUtc is null) && (instrument is null || f.Instrument == instrument) && (from is null || f.Day >= from) && (to is null || f.Day <= to))
            .OrderBy(f => f.Path, StringComparer.Ordinal)]);

    /// <summary>Дыры в данных файлов инструмента за дни (сделки и стакан): путь файла → дыры по времени.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DataHole>> Holes(InstrumentId instrument, DateOnly from, DateOnly to) => Read((connection, transaction) =>
    {
        using var command = Command(connection, """
            SELECT h.path, h.from_us, h.to_us FROM holes h JOIN files f ON f.path = h.path
            WHERE f.instrument = $i AND f.day >= $from AND f.day <= $to ORDER BY h.path, h.from_us;
            """, transaction, ("$i", instrument.ToString()), ("$from", Day(from)), ("$to", Day(to)));
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, IReadOnlyList<DataHole>>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var path = reader.GetString(0);
            if (!result.TryGetValue(path, out var list)) result[path] = list = new List<DataHole>();
            ((List<DataHole>)list).Add(new DataHole(reader.GetInt64(1), reader.GetInt64(2)));
        }

        return (IReadOnlyDictionary<string, IReadOnlyList<DataHole>>)result;
    });

    /// <summary>Последние итоги сверки с архивом за дни (проекция <c>completeness.jsonl</c>).</summary>
    public IReadOnlyList<CompletenessMark> Completeness(InstrumentId instrument, DateOnly from, DateOnly to) => Read((connection, transaction) =>
    {
        using var command = Command(connection, "SELECT json FROM completeness WHERE instrument = $i AND day >= $from AND day <= $to ORDER BY day, variant;", transaction,
            ("$i", instrument.ToString()), ("$from", Day(from)), ("$to", Day(to)));
        using var reader = command.ExecuteReader();
        var result = new List<CompletenessMark>();
        while (reader.Read())
        {
            if (CompletenessLog.TryParse(reader.GetString(0), out var mark)) result.Add(mark);
        }

        return (IReadOnlyList<CompletenessMark>)result;
    });

    /// <summary>Удаления по бюджету и сроку за дни (проекция <c>removed.jsonl</c>), по времени.</summary>
    public IReadOnlyList<RemovedFile> Removed(InstrumentId instrument, DateOnly from, DateOnly to) => Read((connection, transaction) =>
    {
        using var command = Command(connection, "SELECT path, at, day, category, bytes, reason FROM removed WHERE instrument = $i AND day >= $from AND day <= $to ORDER BY at, path;", transaction,
            ("$i", instrument.ToString()), ("$from", Day(from)), ("$to", Day(to)));
        return ReadRemoved(command);
    });

    /// <summary>Последние удаления по всем инструментам (для окна «Данные»), новые первыми.</summary>
    public IReadOnlyList<RemovedFile> RecentRemovals(int count) => Read((connection, transaction) =>
    {
        using var command = Command(connection, "SELECT path, at, day, category, bytes, reason FROM removed ORDER BY at DESC, path LIMIT $n;", transaction, ("$n", count));
        return ReadRemoved(command);
    });

    private static List<RemovedFile> ReadRemoved(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var result = new List<RemovedFile>();
        while (reader.Read())
        {
            result.Add(new RemovedFile(new DateTime(reader.GetInt64(1), DateTimeKind.Utc), reader.GetString(0), reader.GetString(3),
                reader.IsDBNull(2) ? null : ParseDay(reader.GetString(2)), reader.GetInt64(4), null, reader.GetString(5)));
        }

        return result;
    }

    /// <summary>
    /// Интервалы инструмента за дни. Интервал, открытый в одном файле и закрытый в файле следующего дня, — один:
    /// остаётся запись с концом.
    /// </summary>
    public IReadOnlyList<CatalogGap> Gaps(InstrumentId instrument, DateOnly from, DateOnly to) => Read((connection, transaction) =>
    {
        using var command = Command(connection, """
            SELECT day, stream, state, from_us, to_us, reason, recovered, at_us FROM gaps
            WHERE instrument = $i AND day >= $from AND day <= $to
            ORDER BY stream, state, from_us, to_us IS NULL, to_us DESC, day;
            """, transaction, ("$i", instrument.ToString()), ("$from", Day(from)), ("$to", Day(to)));
        using var reader = command.ExecuteReader();
        var result = new List<CatalogGap>();
        (string, int, long)? previous = null;
        while (reader.Read())
        {
            var key = (reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3));
            if (previous == key) continue;
            previous = key;
            result.Add(new CatalogGap(
                instrument,
                ParseDay(reader.GetString(0)),
                key.Item1,
                (StreamState)key.Item2,
                key.Item3,
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6) != 0,
                reader.IsDBNull(7) ? null : reader.GetInt64(7)));
        }

        return (IReadOnlyList<CatalogGap>)[.. result.OrderBy(g => g.FromUs).ThenBy(g => g.Stream, StringComparer.Ordinal)];
    });

    /// <summary>Все известные версии спецификации инструмента (из <see cref="SpecHistory"/>), по возрастанию версии.</summary>
    public IReadOnlyList<InstrumentSpec> Specs(InstrumentId instrument) => Read((connection, transaction) =>
    {
        using var command = Command(connection, "SELECT json FROM specs WHERE instrument = $i ORDER BY version, valid_from_us, path, line;", transaction, ("$i", instrument.ToString()));
        using var reader = command.ExecuteReader();
        var specs = new List<InstrumentSpec>();
        while (reader.Read()) specs.Add(CanonicalJson.DeserializeInstrument(reader.GetString(0)));
        return (IReadOnlyList<InstrumentSpec>)specs;
    });

    /// <summary><c>{биржа}/{рынок}/{символ}/completeness.jsonl</c> или <c>removed.jsonl</c>.</summary>
    private static (InstrumentId Instrument, string Name)? InstrumentLog(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length != 4 || parts[0].StartsWith('.') || parts[3] is not (CompletenessLog.FileName or RemovalHistory.FileName)) return null;
        return InstrumentId.TryParse($"{parts[0]}:{parts[1]}:{parts[2]}", out var id) ? (id, parts[3]) : null;
    }

    /// <summary>
    /// Таблицы <c>completeness</c> (последняя отметка дня, TD34) и <c>removed</c> (TD33) — проекции файлов инструментов
    /// <see cref="CompletenessLog"/> и <see cref="RemovalHistory"/>: файл перечитывается целиком, когда изменился (или при
    /// полной проверке); строки пропавшего файла уходят.
    /// </summary>
    private void LoadInstrumentLogs(List<(InstrumentId Instrument, string Name, string Relative, FileInfo Info)> logFiles, bool full, List<string> problems, CancellationToken cancel)
    {
        const string Prefix = "log:";
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, name, relative, info) in logFiles)
        {
            cancel.ThrowIfCancellationRequested();
            var key = Prefix + relative;
            string stamp;
            int bad;
            IReadOnlyList<CompletenessMark>? marks = null;
            IReadOnlyList<RemovedFile>? removed = null;
            try
            {
                info.Refresh();
                stamp = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                present.Add(relative);
                if (!full && Scalar(_connection, "SELECT value FROM meta WHERE key = $k;", null, ("$k", key)) is string known && known.StartsWith(stamp + "|", StringComparison.Ordinal))
                {
                    if (int.TryParse(known[(stamp.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var knownBad) && knownBad > 0) problems.Add($"{relative}: строк не разобрано {knownBad}");
                    continue;
                }

                if (name == CompletenessLog.FileName) (marks, bad) = CompletenessLog.Read(_dataRoot, id);
                else (removed, bad) = RemovalHistory.Read(_dataRoot, id);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                present.Remove(relative);
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                present.Add(relative); // прежние строки каталога остаются
                problems.Add($"{relative}: не прочитан ({e.Message})");
                continue;
            }

            if (bad > 0) problems.Add($"{relative}: строк не разобрано {bad}");
            using var transaction = _connection.BeginTransaction();
            ReplaceLog(id, name, marks, removed, transaction);
            Execute(_connection, "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", transaction, ("$k", key), ("$v", $"{stamp}|{bad.ToString(CultureInfo.InvariantCulture)}"));
            transaction.Commit();
        }

        var gone = new List<string>();
        using (var command = Command(_connection, "SELECT key FROM meta WHERE key LIKE 'log:%';", null))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var relative = reader.GetString(0)[Prefix.Length..];
                if (!present.Contains(relative)) gone.Add(relative);
            }
        }

        foreach (var relative in gone)
        {
            using var transaction = _connection.BeginTransaction();
            if (InstrumentLog(relative) is { } log) ReplaceLog(log.Instrument, log.Name, [], [], transaction);
            Execute(_connection, "DELETE FROM meta WHERE key = $k;", transaction, ("$k", Prefix + relative));
            transaction.Commit();
        }
    }

    private void ReplaceLog(InstrumentId id, string name, IReadOnlyList<CompletenessMark>? marks, IReadOnlyList<RemovedFile>? removed, SqliteTransaction transaction)
    {
        var instrument = id.ToString();
        if (name == CompletenessLog.FileName)
        {
            Execute(_connection, "DELETE FROM completeness WHERE instrument = $i;", transaction, ("$i", instrument));
            var latest = new Dictionary<(DateOnly, string), CompletenessMark>();
            foreach (var mark in marks ?? []) latest[(mark.Day, mark.Variant)] = mark; // последняя строка дня главная
            foreach (var mark in latest.Values)
            {
                Execute(_connection, "INSERT INTO completeness(instrument, day, variant, at, json) VALUES($i, $d, $v, $at, $json);", transaction,
                    ("$i", instrument), ("$d", Day(mark.Day)), ("$v", mark.Variant), ("$at", mark.AtUtc.Ticks), ("$json", CompletenessLog.Serialize(mark)));
            }
        }
        else
        {
            Execute(_connection, "DELETE FROM removed WHERE instrument = $i;", transaction, ("$i", instrument));
            foreach (var file in removed ?? [])
            {
                Execute(_connection, """
                    INSERT INTO removed(path, at, instrument, day, category, bytes, reason) VALUES($p, $at, $i, $d, $c, $b, $r)
                    ON CONFLICT(path, at) DO UPDATE SET instrument = excluded.instrument, day = excluded.day, category = excluded.category, bytes = excluded.bytes, reason = excluded.reason;
                    """, transaction,
                    ("$p", file.Path), ("$at", file.AtUtc.Ticks), ("$i", instrument), ("$d", file.Day is { } d ? Day(d) : null), ("$c", file.Category), ("$b", file.Bytes), ("$r", file.Reason));
            }
        }
    }

    /// <summary>Последняя отметка удаления каждого пути.</summary>
    private Dictionary<string, DateTime> RemovedAt()
    {
        using var command = Command(_connection, "SELECT path, MAX(at) FROM removed GROUP BY path;", null);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        while (reader.Read()) result[reader.GetString(0)] = new DateTime(reader.GetInt64(1), DateTimeKind.Utc);
        return result;
    }

    private static bool IsSpecHistory(string relative)
    {
        var parts = relative.Split('/');
        return parts.Length == 4 && parts[3] == SpecHistory.FileName && !parts[0].StartsWith('.');
    }

    /// <summary>
    /// Таблица <c>specs</c> — проекция файлов <see cref="SpecHistory"/>: файл перечитывается, когда изменился (или при
    /// полной проверке); версии пропавшего файла уходят.
    /// </summary>
    private void LoadSpecs(List<(string Relative, FileInfo Info)> specFiles, bool full, List<string> problems, CancellationToken cancel)
    {
        const string Prefix = "specs:";
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (relative, info) in specFiles)
        {
            cancel.ThrowIfCancellationRequested();
            var key = Prefix + relative;
            IReadOnlyList<InstrumentSpec> specs;
            int bad;
            string stamp;
            try
            {
                info.Refresh();
                stamp = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
                present.Add(relative);
                // Значение в meta: «размер:время|строк не разобрано» — проблема видна и между перечитываниями файла.
                if (!full && Scalar(_connection, "SELECT value FROM meta WHERE key = $k;", null, ("$k", key)) is string known && known.StartsWith(stamp + "|", StringComparison.Ordinal))
                {
                    if (int.TryParse(known[(stamp.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var knownBad) && knownBad > 0) problems.Add($"{relative}: строк не разобрано {knownBad}");
                    continue;
                }

                (specs, bad) = SpecHistory.Read(info.FullName);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                present.Remove(relative);
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                present.Add(relative); // прежние версии из каталога остаются
                problems.Add($"{relative}: не прочитан ({e.Message})");
                continue;
            }

            if (bad > 0) problems.Add($"{relative}: строк не разобрано {bad}");
            using var transaction = _connection.BeginTransaction();
            Execute(_connection, "DELETE FROM specs WHERE path = $p;", transaction, ("$p", relative));
            for (var i = 0; i < specs.Count; i++)
            {
                Execute(_connection, """
                    INSERT INTO specs(path, line, instrument, version, valid_from_us, json) VALUES($p, $l, $i, $v, $from, $json);
                    """,
                    transaction,
                    ("$p", relative),
                    ("$l", i),
                    ("$i", specs[i].Id.ToString()),
                    ("$v", specs[i].SpecVersion),
                    ("$from", specs[i].ValidFromUs),
                    ("$json", CanonicalJson.SerializeInstrument(specs[i])));
            }

            Execute(_connection, "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", transaction, ("$k", key), ("$v", $"{stamp}|{bad.ToString(CultureInfo.InvariantCulture)}"));
            transaction.Commit();
        }

        // Пропавшие файлы истории: их версии и отметки уходят (в том числе у файла без единой целой строки).
        var gone = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(_connection, "SELECT DISTINCT path FROM specs;", null))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) gone.Add(reader.GetString(0));
        }

        using (var command = Command(_connection, "SELECT key FROM meta WHERE key LIKE 'specs:%';", null))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) gone.Add(reader.GetString(0)[Prefix.Length..]);
        }

        gone.ExceptWith(present);
        foreach (var path in gone)
        {
            using var transaction = _connection.BeginTransaction();
            Execute(_connection, "DELETE FROM specs WHERE path = $p;", transaction, ("$p", path));
            Execute(_connection, "DELETE FROM meta WHERE key = $k;", transaction, ("$k", Prefix + path));
            transaction.Commit();
        }
    }

    private HashSet<string> LoadHolesKnown()
    {
        using var command = Command(_connection, "SELECT path FROM files WHERE holes_known = 1;", null);
        using var reader = command.ExecuteReader();
        var known = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) known.Add(reader.GetString(0));
        return known;
    }

    private List<DataHole> LoadHoles(string path)
    {
        using var command = Command(_connection, "SELECT from_us, to_us FROM holes WHERE path = $p ORDER BY from_us;", null, ("$p", path));
        using var reader = command.ExecuteReader();
        var holes = new List<DataHole>();
        while (reader.Read()) holes.Add(new DataHole(reader.GetInt64(0), reader.GetInt64(1)));
        return holes;
    }

    private static bool ToleranceKind(CatalogKind kind) => DataHoles.ToleranceFor(kind) is not null;

    private static Dictionary<string, CatalogFile> LoadFiles(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, """
            SELECT path, kind, instrument, day, variant, source, bytes, modified, blocks, records, valid_length, first_us, last_us, problem, closed, sha256, checked, head, sha_bytes, missing, holes_known FROM files;
            """, transaction);
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, CatalogFile>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (!InstrumentId.TryParse(reader.GetString(2), out var id)) continue;
            var file = new CatalogFile(
                reader.GetString(0),
                (CatalogKind)reader.GetInt32(1),
                id,
                ParseDay(reader.GetString(3)),
                reader.GetString(4),
                (CatalogSource)reader.GetInt32(5),
                reader.GetInt64(6),
                new DateTime(reader.GetInt64(7), DateTimeKind.Utc),
                reader.GetInt32(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetInt64(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.GetInt64(14) != 0,
                reader.IsDBNull(15) ? null : reader.GetString(15),
                new DateTime(reader.GetInt64(16), DateTimeKind.Utc),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetInt64(18),
                reader.IsDBNull(19) ? null : new DateTime(reader.GetInt64(19), DateTimeKind.Utc),
                ToleranceKind((CatalogKind)reader.GetInt32(1)) ? !reader.IsDBNull(20) && reader.GetInt64(20) != 0 : true);
            files[file.Path] = file;
        }

        return files;
    }

    private CatalogSummary ComputeSummary()
    {
        var usage = new List<CatalogUsage>();
        using (var command = Command(_connection, "SELECT kind, COUNT(*), COALESCE(SUM(bytes), 0) FROM files WHERE missing IS NULL GROUP BY kind ORDER BY kind;", null))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) usage.Add(new CatalogUsage(CatalogCategory.Of((CatalogKind)reader.GetInt32(0)), reader.GetInt64(1), reader.GetInt64(2)));
        }

        using (var command = Command(_connection, "SELECT category, files, bytes FROM usage ORDER BY bytes DESC;", null))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) usage.Add(new CatalogUsage(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        var files = Convert.ToInt32(Scalar(_connection, "SELECT COUNT(*) FROM files WHERE missing IS NULL;"), CultureInfo.InvariantCulture);
        var days = Convert.ToInt32(Scalar(_connection, "SELECT COUNT(*) FROM (SELECT DISTINCT instrument, day FROM files WHERE kind <> 4 AND missing IS NULL);"), CultureInfo.InvariantCulture);
        var first = Scalar(_connection, "SELECT MIN(day) FROM files WHERE kind <> 4 AND missing IS NULL;") as string;
        var last = Scalar(_connection, "SELECT MAX(day) FROM files WHERE kind <> 4 AND missing IS NULL;") as string;
        // Проблемы: файл с проблемой или пропавший, нечитаемые строки истории спецификаций, итогов сверки и удалений.
        var problems = Convert.ToInt32(Scalar(_connection, "SELECT COUNT(*) FROM files WHERE problem IS NOT NULL OR missing IS NOT NULL;"), CultureInfo.InvariantCulture)
                       + Convert.ToInt32(Scalar(_connection, "SELECT COUNT(*) FROM meta WHERE (key LIKE 'specs:%' OR key LIKE 'log:%') AND value NOT LIKE '%|0';"), CultureInfo.InvariantCulture);
        var gaps = Convert.ToInt32(Scalar(_connection, $"SELECT COUNT(*) FROM (SELECT DISTINCT instrument, stream, from_us FROM gaps WHERE state = {(int)StreamState.Gap});"), CultureInfo.InvariantCulture);
        return new CatalogSummary(
            usage.Sum(u => u.Bytes),
            usage,
            files,
            days,
            first is null ? null : ParseDay(first),
            last is null ? null : ParseDay(last),
            problems,
            gaps,
            GetMeta("refreshed"),
            GetMeta("full_check"));
    }

    private void SetMeta(string key, DateTime value, SqliteTransaction transaction)
        => Execute(_connection, "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", transaction, ("$k", key), ("$v", value.Ticks.ToString(CultureInfo.InvariantCulture)));

    private DateTime? GetMeta(string key)
        => Scalar(_connection, "SELECT value FROM meta WHERE key = $k;", null, ("$k", key)) is string text && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTime(ticks, DateTimeKind.Utc)
            : null;

    // ---------- Места файлов ----------

    private readonly record struct Place(CatalogKind Kind, InstrumentId Instrument, DateOnly Day, string Variant);

    /// <summary>
    /// Файл рынка по пути: <c>{биржа}/{рынок}/{символ}/{yyyy}/{MM}/{dd}/trade-*.qbt|book-*.qbb|events.qbm</c> или
    /// <c>raw/{биржа}/{рынок}/{символ}/{yyyy-MM-dd}.qraw</c>. Остальное — прочие категории.
    /// </summary>
    private static Place? Classify(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length == 5 && parts[0] == "raw" && parts[4].EndsWith(RawJournalFormat.Extension, StringComparison.Ordinal))
        {
            if (!InstrumentId.TryParse($"{parts[1]}:{parts[2]}:{parts[3]}", out var id)) return null;
            if (!RawJournalFormat.TryParseDay(parts[4], out var day)) return null;
            return new Place(CatalogKind.Journal, id, day, string.Empty);
        }

        if (parts.Length != 7 || parts[0].StartsWith('.')) return null;
        if (!InstrumentId.TryParse($"{parts[0]}:{parts[1]}:{parts[2]}", out var instrument)) return null;
        if (!DateOnly.TryParseExact($"{parts[3]}-{parts[4]}-{parts[5]}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
        var name = parts[6];
        if (name == SegmentFormat.EventsFile) return new Place(CatalogKind.Events, instrument, date, string.Empty);
        if (name.StartsWith("trade-", StringComparison.Ordinal) && name.EndsWith(".qbt", StringComparison.Ordinal) && name.Length > 10)
        {
            return new Place(CatalogKind.Trades, instrument, date, name[6..^4]);
        }

        if (name.StartsWith("book-", StringComparison.Ordinal) && name.EndsWith(".qbb", StringComparison.Ordinal) && name.Length > 9)
        {
            return new Place(CatalogKind.Book, instrument, date, name[5..^4]);
        }

        return null;
    }

    /// <summary>Файл рынка по пути от папки данных (разделитель <c>/</c>): вид, инструмент, день.</summary>
    public static bool TryClassify(string relative, out CatalogKind kind, out InstrumentId instrument, out DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(relative);
        if (relative.Split('/').Any(p => p is "" or "." or "..") || Classify(relative) is not { } place)
        {
            (kind, instrument, day) = (default, default, default);
            return false;
        }

        (kind, instrument, day) = (place.Kind, place.Instrument, place.Day);
        return true;
    }

    private static string OtherCategory(string relative)
    {
        var parts = relative.Split('/');
        var name = parts[^1];
        if (name.EndsWith(".bad", StringComparison.Ordinal) || name.Contains(".bad-", StringComparison.Ordinal)) return CatalogCategory.SetAside;
        if (parts.Length == 1 && name.StartsWith(FileName, StringComparison.Ordinal)) return CatalogCategory.Catalog;
        if (name.EndsWith(SegmentMerge.MergedSuffix, StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal)) return CatalogCategory.Temp;
        return parts[0] switch
        {
            "history" => CatalogCategory.History,
            "fixtures" => CatalogCategory.Fixtures,
            "tmp" => CatalogCategory.Temp,
            ".rebuild" => CatalogCategory.Rebuild,
            _ when parts.Length == 4 && (name == "instrument.json" || name == SpecHistory.FileName || name == RemovalHistory.FileName || name == CompletenessLog.FileName || name == MarketStore.SessionFileName) => CatalogCategory.Instruments,
            _ when parts.Length == 4 && name == "rebuild.json" => CatalogCategory.Rebuild,
            _ => CatalogCategory.Other,
        };
    }

    // ---------- SQLite ----------

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly ParseDay(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? transaction, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, sql, transaction, parameters);
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, sql, transaction, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    /// <summary>
    /// Забыть файл (путь от папки данных, разделитель <c>/</c>): строки <c>files</c>, <c>gaps</c> и <c>holes</c>. Для файла, который
    /// программа сама заменила новым под тем же именем (испорченное дозаполнение из архива отложено как <c>.bad</c> и
    /// собрано заново): иначе каталог сравнивал бы новый файл с образцом SHA-256 старого и видел подмену. Вызывать под
    /// тем же замком, что и проверку каталога.
    /// </summary>
    public void Forget(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Execute(_connection, "DELETE FROM files WHERE path = $p;", transaction, ("$p", relativePath));
            Execute(_connection, "DELETE FROM gaps WHERE path = $p;", transaction, ("$p", relativePath));
            Execute(_connection, "DELETE FROM holes WHERE path = $p;", transaction, ("$p", relativePath));
            transaction.Commit();
        }
    }

    /// <summary>
    /// Второе соединение — только для запросов окна: проверка каталога (иногда часами — полная) держит основное, а WAL
    /// даёт читать последнее записанное параллельно с ней. Сбой чтения закрывает соединение; следующий запрос откроет заново.
    /// </summary>
    private SqliteConnection Reader()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_reader is { } open) return open;
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA query_only=1;");
            return _reader = connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void CloseReader()
    {
        lock (_readGate)
        {
            _reader?.Dispose();
            _reader = null;
        }
    }

    public void Dispose()
    {
        lock (_readGate)
        {
            _disposed = true;
            _reader?.Dispose();
            _reader = null;
        }

        lock (_gate) _connection.Dispose();
    }
}
