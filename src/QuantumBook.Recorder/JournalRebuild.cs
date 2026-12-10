using System.Globalization;
using System.Text.Json;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Recorder;

/// <summary>
/// Итог пересборки дней одного инструмента. <paramref name="Problems"/> — то, из-за чего дни не перенесены или
/// перенесены не все (повторится при следующем запуске); <paramref name="Notes"/> — сведения, перенос не мешают.
/// </summary>
public sealed record RebuildResult(IReadOnlyList<DateOnly> Days, long Records, int Sessions, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes);

/// <summary>
/// День для пересборки: весь день журнала (<paramref name="BeforeRecvUs"/> = <see langword="null"/>) или только записи,
/// полученные раньше начала живой записи хранилища в этот день.
/// </summary>
public sealed record RebuildDay(DateOnly Day, long? BeforeRecvUs);

/// <summary>Отметка пересборки дня: граница, с которой день переносился, и закончен ли перенос.</summary>
public sealed record RebuildMark(DateOnly Day, long? BeforeRecvUs, bool Done);

/// <summary>
/// Пересборка хранилища из сырого журнала (STAGE_04.md, 4А.5): те же кадры, в том же порядке, через те же декодеры и
/// актор, что вживую (ADR-0004) — значит те же сделки, книга и события. Так в хранилище попадает запись, сделанная до
/// него. Берутся прошедшие дни UTC: целиком, если в хранилище за день нет ни одного файла, или часть до начала живой
/// записи хранилища (день перехода на новую версию). Восстановленные блоки ставятся перед живыми.
/// Новая сессия записи (номер получения начался заново после перерыва) — новый актор, а книга прошлой сессии
/// помечается «очищена». Такты таймера актора восстанавливаются по времени получения с тем же шагом, что вживую.
/// Перенос дня отмечается в <c>rebuild.json</c> инструмента: прерванный перенос повторяется с той же границей,
/// а уже соединённые файлы второй раз не соединяются — повтор ничего не задваивает.
/// </summary>
public static class JournalRebuild
{
    private static readonly long TickUs = ActorRunner.DefaultTick.Ticks / 10;
    private const long MinimumPartUs = 60_000_000;

    /// <summary>Номер получения упал, и запись пришла позже прошлой больше чем на это — новый запуск записи.</summary>
    private const long RestartGapUs = 1_000_000;

    /// <summary>
    /// Номера получения берутся из одного счётчика в нескольких потоках (соединения, ответы REST) до постановки в
    /// очередь журнала, поэтому соседние записи журнала бывают на несколько номеров «назад». Падение больше этого —
    /// тоже новый запуск, даже без перерыва по времени.
    /// </summary>
    private const long ReorderSeqLimit = 100_000;

    /// <summary>
    /// Запуск записи с хранилищем доходит до первой записи хранилища за секунды (спецификация, соединение); запуск
    /// раньше границы больше чем на это — старая сессия, а не живая.
    /// </summary>
    private const long LiveStartWindowUs = 10 * 60 * 1_000_000L;

    /// <summary>Файлы, менявшиеся недавно, не трогаем: живая запись ещё может дописать поздние события прошлого дня.</summary>
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(10);

    public const string TempDirectory = ".rebuild";

    /// <summary>Временная папка пересборки инструмента: у каждого своя, чтобы пересборки бирж не мешали друг другу.</summary>
    public static string TempPath(string dataRoot, InstrumentId id)
        => Path.Combine(dataRoot, TempDirectory, $"{CanonicalNames.Of(id.Venue)}-{CanonicalNames.Of(id.Market)}-{id.Symbol}");

    /// <summary>Остатки прерванной пересборки инструмента.</summary>
    public static void CleanTemp(string dataRoot, InstrumentId id) => DeleteQuietly(TempPath(dataRoot, id));

    /// <summary>
    /// Что пересобрать: дни журнала раньше <paramref name="today"/>, которых нет в хранилище или которые начаты в
    /// хранилище позже начала журнала больше чем на минуту, и дни с прерванным переносом. Дни, файлы которых (или журнал)
    /// менялись в последние 10 минут, откладываются до следующего раза.
    /// </summary>
    public static IReadOnlyList<RebuildDay> Plan(string dataRoot, InstrumentId id, DateOnly today, DateTime utcNow)
    {
        var marks = RebuildMarks.Read(dataRoot, id);
        var plan = new List<RebuildDay>();
        foreach (var (day, journal) in RawJournalReader.Files(dataRoot, id))
        {
            if (day >= today) continue;
            if (marks.TryGetValue(day, out var mark) && mark.Done) continue;
            try
            {
                PlanDay(dataRoot, id, day, journal, mark, utcNow, plan);
            }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException || (e.HResult & 0xFFFF) is 32 or 33)
            {
                // Файл дня исчез или занят прямо сейчас (бюджет диска, срок журнала) — день решится в следующий раз.
                // Прочие ошибки чтения выходят наружу и видны строкой пересборки.
            }
        }

        return plan;
    }

    private static void PlanDay(string dataRoot, InstrumentId id, DateOnly day, string journal, RebuildMark? mark, DateTime utcNow, List<RebuildDay> plan)
    {
        if (File.GetLastWriteTimeUtc(journal) > utcNow - QuietPeriod) return;
        var dir = SegmentFormat.DayDirectory(dataRoot, id, day);
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
        var segments = files.Where(IsSegment).ToList();
        if (segments.Any(f => File.GetLastWriteTimeUtc(f) > utcNow - QuietPeriod)) return;

        // Копии от соединения, прерванного сбоем: пересборка этого инструмента сейчас не идёт.
        foreach (var stale in files.Where(f => f.EndsWith(SegmentMerge.MergedSuffix, StringComparison.Ordinal))) DeleteFileQuietly(stale);
        if (mark is not null)
        {
            plan.Add(new RebuildDay(day, mark.BeforeRecvUs));
            return;
        }

        var starts = segments.Select(FirstRecvUs).ToList();
        if (starts.All(t => t is null))
        {
            plan.Add(new RebuildDay(day, null));
            return;
        }

        // Файл, начатый позже начала журнала больше чем на минуту, — живая запись без пересобранной части: граница —
        // самое раннее такое начало. Файлы, уже начатые с начала журнала, соединение пропустит.
        var journalStart = RawJournalReader.Read(journal).Select(r => (long?)r.RecvTimeUs).FirstOrDefault();
        if (journalStart is not { } first) return;
        var late = starts.Where(t => t is { } start && start - first > MinimumPartUs).Min();
        if (late is { } cut) plan.Add(new RebuildDay(day, cut));
    }

    /// <summary>
    /// Дни журнала, которые хранилище уже содержит целиком, — только их бюджет диска может удалить (план 4А.7): пересборка
    /// отметила день перенесённым, или каждый файл дня начат не позже минуты от начала журнала (живая запись с начала
    /// журнала этого дня). Всё, что решить не удалось — нет файлов дня, файл или журнал не читается, перенос прерван, —
    /// не входит. Отметки пересборки были испорчены (<c>rebuild.json.bad</c>) — не входит ни один день: прерванный перенос
    /// без отметки не отличить от полного. В отличие от <see cref="Plan"/> ничего не откладывает и ничего не удаляет.
    /// <paramref name="cache"/> — решения по дням без отметок по размерам и времени файлов: прошлые дни не меняются, и их
    /// первые блоки не читаются каждые 10 минут заново.
    /// </summary>
    public static IReadOnlySet<DateOnly> Settled(string dataRoot, InstrumentId id, DateOnly today, IDictionary<(InstrumentId, DateOnly), (string Key, bool Settled)>? cache = null)
    {
        var settled = new HashSet<DateOnly>();
        var bad = RebuildMarks.PathOf(dataRoot, id) + ".bad";
        if (File.Exists(bad)) return settled;
        var marks = RebuildMarks.Read(dataRoot, id);
        if (File.Exists(bad)) return settled; // испорчены только что
        foreach (var (day, journal) in RawJournalReader.Files(dataRoot, id))
        {
            if (day >= today) continue;
            if (marks.TryGetValue(day, out var mark))
            {
                if (mark.Done) settled.Add(day);
                continue;
            }

            try
            {
                var dir = SegmentFormat.DayDirectory(dataRoot, id, day);
                var segments = Directory.Exists(dir) ? Directory.GetFiles(dir).Where(IsSegment).Order(StringComparer.Ordinal).ToList() : [];
                if (segments.Count == 0) continue;
                var key = string.Join("|", segments.Prepend(journal).Select(f => new FileInfo(f)).Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
                if (cache is not null && cache.TryGetValue((id, day), out var known) && known.Key == key)
                {
                    if (known.Settled) settled.Add(day);
                    continue;
                }

                var starts = segments.Select(FirstRecvUs).ToList();
                var journalStart = starts.Any(t => t is null) ? null : RawJournalReader.Read(journal).Select(r => (long?)r.RecvTimeUs).FirstOrDefault();
                var whole = journalStart is { } first && starts.All(t => t!.Value - first <= MinimumPartUs);
                if (cache is not null) cache[(id, day)] = (key, whole);
                if (whole) settled.Add(day);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
            {
                // Не решить — день остаётся.
            }
        }

        return settled;
    }

    /// <summary>
    /// Файл записи дня. Дозаполнение из архива биржи (<c>trade-agg.archive.qbt</c>, план 4А.8) — не запись: оно начинается
    /// с первой недостающей сделки, а не с начала сессии, и не должно ни откладывать пересборку, ни делать день «неполным».
    /// </summary>
    private static bool IsSegment(string path)
    {
        if (!(path.EndsWith(".qbt", StringComparison.Ordinal) || path.EndsWith(".qbb", StringComparison.Ordinal) || path.EndsWith(".qbm", StringComparison.Ordinal))) return false;
        var name = Path.GetFileNameWithoutExtension(path);
        return !name.EndsWith(SegmentFormat.ArchiveSuffix, StringComparison.Ordinal);
    }

    /// <summary>Время получения первой записи файла (у живой записи — начало её сессии в этот день).</summary>
    private static long? FirstRecvUs(string file)
    {
        try
        {
            return Path.GetExtension(file) switch
            {
                ".qbt" => SegmentReader.ReadTrades(file).Select(r => (long?)r.Meta.RecvTimeUs).FirstOrDefault(),
                ".qbb" => SegmentReader.ReadBook(file).Select(r => (long?)r.Meta.RecvTimeUs).FirstOrDefault(),
                _ => SegmentReader.ReadEvents(file).Select(r => (long?)r.Meta.RecvTimeUs).FirstOrDefault(),
            };
        }
        catch (Exception e) when (e is InvalidDataException or IOException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Новый запуск записи: номер получения начался заново (а не пара записей пришла в журнал не по порядку).</summary>
    public static bool IsNewSession(long recvSeq, long recvUs, long maxSeq, long maxRecvUs)
        => recvSeq < maxSeq && (recvUs - maxRecvUs >= RestartGapUs || maxSeq - recvSeq > ReorderSeqLimit);

    /// <param name="live">
    /// Живое хранилище того же инструмента, если запись идёт: замена файла дня делается в его потоке записи
    /// (<see cref="MarketStore.CommitMergeAsync"/>). <see langword="null"/> — файлы никто не пишет, замена сразу.
    /// </param>
    public static async Task<RebuildResult> RebuildAsync(
        string dataRoot,
        InstrumentSpec spec,
        IReadOnlyCollection<RebuildDay> plan,
        MarketStore? live = null,
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(plan);
        var ordered = plan.DistinctBy(p => p.Day).OrderBy(p => p.Day).ToList();
        var problems = new List<string>();
        var notes = new List<string>();
        var days = ordered.Select(p => p.Day).ToList();
        if (ordered.Count == 0) return new RebuildResult([], 0, 0, problems, notes);

        var temp = TempPath(dataRoot, spec.Id);
        DeleteQuietly(temp);
        long records;
        int sessions;
        try
        {
            var store = new MarketStore(temp, spec.Id, options: new MarketStoreOptions { WaitWhenFull = true });
            try
            {
                (records, sessions) = Replay(dataRoot, spec, ordered, store, notes, progress, cancel);
            }
            finally
            {
                await store.DisposeAsync().ConfigureAwait(false);
            }

            // Хранилище пересборки что-то потеряло — неполные дни не переносятся: следующий запуск попробует снова.
            if (store.Status.Lost > 0) problems.Add($"потеряно записей при пересборке: {store.Status.Lost}; дни не перенесены");
            if (store.Status.LastError is { } error) problems.Add($"ошибка записи при пересборке: {error}; дни не перенесены");
            if (problems.Count > 0) return new RebuildResult(days, records, sessions, problems, notes);

            NoteNeighbourDays(temp, spec.Id, days, notes);
            foreach (var (day, before) in ordered)
            {
                cancel.ThrowIfCancellationRequested();
                if (await MoveDayAsync(dataRoot, temp, spec.Id, day, before, live, problems, cancel).ConfigureAwait(false))
                {
                    RebuildMarks.Save(dataRoot, spec.Id, new RebuildMark(day, before, Done: true));
                }
            }
        }
        finally
        {
            DeleteQuietly(temp);
        }

        return new RebuildResult(days, records, sessions, problems, notes);
    }

    private static (long Records, int Sessions) Replay(
        string dataRoot, InstrumentSpec spec, List<RebuildDay> ordered, MarketStore store, List<string> notes, IProgress<string>? progress, CancellationToken cancel)
    {
        long records = 0;
        var sessions = 0;
        InstrumentActor? actor = null;
        long maxSeq = 0, maxRecvUs = 0, nextTick = 0;
        DateOnly? previousDay = null;
        var previousCut = false;

        void Finish()
        {
            if (actor is null) return;
            if (actor.ProcessingErrors > 0) notes.Add($"ошибок обработки в сессии {sessions}: {actor.ProcessingErrors} ({actor.LastProcessingError}), так же было и вживую");
            if (actor.UnroutedFrames > 0) notes.Add($"кадров без потока в сессии {sessions}: {actor.UnroutedFrames}");
            actor = null;
        }

        foreach (var (day, before) in ordered)
        {
            var path = RawJournalFormat.FilePath(dataRoot, spec.Id, day);
            var contiguous = previousDay is { } p && p.AddDays(1) == day && !previousCut;
            previousDay = day;
            previousCut = before is not null;

            // Прошлый день не пересобирался (или оборван границей): сессия, если и шла через полночь, начинается заново —
            // книга неизвестна до снимка в журнале, это видно как синхронизация.
            if (!contiguous) Finish();
            if (!File.Exists(path)) continue;
            progress?.Report($"пересборка {day:yyyy-MM-dd} из журнала…");
            var stopAt = before is { } cut ? LiveSessionStart(path, cut, cancel) : long.MaxValue;
            foreach (var record in RawJournalReader.Read(path))
            {
                cancel.ThrowIfCancellationRequested();
                if (record.RecvTimeUs >= stopAt) break;
                var newSession = actor is null || IsNewSession(record.RecvSeq, record.RecvTimeUs, maxSeq, maxRecvUs);
                if (newSession || actor is null)
                {
                    Finish();
                    store.EndBookSessions();
                    actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), NoRequests.Instance, store, new InstrumentActorOptions { BookListeners = store });
                    sessions++;
                    nextTick = record.RecvTimeUs + TickUs;
                    maxSeq = 0;
                    maxRecvUs = 0;
                }

                while (nextTick <= record.RecvTimeUs)
                {
                    actor.Process(ActorInput.Tick(nextTick), nextTick);
                    nextTick += TickUs;
                }

                actor.Process(record.ToInput(), record.RecvTimeUs);
                maxSeq = Math.Max(maxSeq, record.RecvSeq);
                maxRecvUs = Math.Max(maxRecvUs, record.RecvTimeUs);
                records++;
                if (records % 1_000_000 == 0) progress?.Report($"пересборка {day:yyyy-MM-dd}: {records.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))} записей журнала…");
            }
        }

        Finish();
        return (records, sessions);
    }

    /// <summary>
    /// Начало живой записи в журнале дня перехода: последний запуск записи не позже <paramref name="cut"/> (первой
    /// записи хранилища), если он был незадолго до неё — его записи уже в хранилище. Иначе (живая запись началась в
    /// другой день) — сама граница. Всё, что раньше, — старые сессии, их и пересобираем.
    /// </summary>
    private static long LiveSessionStart(string journal, long cut, CancellationToken cancel)
    {
        long maxSeq = 0, maxRecvUs = 0, last = long.MinValue;
        foreach (var record in RawJournalReader.Read(journal, toUs: cut))
        {
            cancel.ThrowIfCancellationRequested();
            // Первая запись хранилища сделана из записи журнала той же живой сессии — с тем же временем получения.
            if (record.RecvTimeUs > cut) break;
            if (last == long.MinValue || IsNewSession(record.RecvSeq, record.RecvTimeUs, maxSeq, maxRecvUs))
            {
                last = record.RecvTimeUs;
                maxSeq = 0;
                maxRecvUs = 0;
            }

            maxSeq = Math.Max(maxSeq, record.RecvSeq);
            maxRecvUs = Math.Max(maxRecvUs, record.RecvTimeUs);
        }

        return last != long.MinValue && cut - last <= LiveStartWindowUs ? last : cut;
    }

    /// <summary>
    /// Перенос одного дня: отметка «переносится» с границей, потом файлы по одному. Файл, записи которого уже в файле
    /// дня (перенос прерывался), пропускается. <see langword="true"/> — день перенесён целиком.
    /// </summary>
    private static async Task<bool> MoveDayAsync(
        string dataRoot, string temp, InstrumentId id, DateOnly day, long? before, MarketStore? live, List<string> problems, CancellationToken cancel)
    {
        var from = SegmentFormat.DayDirectory(temp, id, day);
        if (!Directory.Exists(from)) return true;
        RebuildMarks.Save(dataRoot, id, new RebuildMark(day, before, Done: false));
        var to = SegmentFormat.DayDirectory(dataRoot, id, day);
        var ok = true;
        foreach (var file in Directory.EnumerateFiles(from).Order(StringComparer.Ordinal).ToList())
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var merge = SegmentMerge.Prepare(file, Path.Combine(to, Path.GetFileName(file)), cancel);
                if (merge is null) continue;
                if (live is null) SegmentMerge.Commit(merge);
                else await live.CommitMergeAsync(merge, cancel).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                problems.Add($"{day:yyyy-MM-dd} {Path.GetFileName(file)}: {e.Message}; перенос повторится при следующем запуске");
                ok = false;
            }
        }

        return ok;
    }

    /// <summary>
    /// Записи соседних дней (поздние сделки прошлого дня, полученные после полуночи), которые не переносятся: их день
    /// пишет своя живая запись или своя пересборка.
    /// </summary>
    private static void NoteNeighbourDays(string temp, InstrumentId id, List<DateOnly> days, List<string> notes)
    {
        var root = SegmentFormat.InstrumentDirectory(temp, id);
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(IsSegment).Order(StringComparer.Ordinal))
        {
            var scan = SegmentReader.Scan(file);
            if (scan.Records == 0 || days.Contains(scan.Header.Day)) continue;
            notes.Add($"не перенесено записей за {scan.Header.Day:yyyy-MM-dd} ({Path.GetFileName(file)}): {scan.Records}");
        }
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Повтор не ходит на биржу: ответы REST, полученные вживую, уже лежат в журнале.</summary>
    private sealed class NoRequests : IVenueRequests
    {
        public static readonly NoRequests Instance = new();

        public void RequestBookSnapshot(StreamKey stream)
        {
        }

        public void RequestTradeBackfill(StreamKey stream, long fromSeq, long toSeq)
        {
        }

        public void RequestRecentTrades(StreamKey stream)
        {
        }
    }
}

/// <summary>
/// Отметки пересборки инструмента: <c>data\{биржа}\{рынок}\{символ}\rebuild.json</c>. Пишется атомарно (временный файл
/// и замена). Испорченный файл откладывается как <c>rebuild.json.bad</c>: план строится по самим файлам дня (файл,
/// начатый позже журнала, ещё без пересобранной части), а повторное соединение не задваивает записи.
/// </summary>
public static class RebuildMarks
{
    public const string FileName = "rebuild.json";
    private const int Version = 1;

    public static string PathOf(string dataRoot, InstrumentId id) => Path.Combine(SegmentFormat.InstrumentDirectory(dataRoot, id), FileName);

    public static IReadOnlyDictionary<DateOnly, RebuildMark> Read(string dataRoot, InstrumentId id)
    {
        var marks = new Dictionary<DateOnly, RebuildMark>();
        var path = PathOf(dataRoot, id);
        if (!File.Exists(path)) return marks;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            foreach (var day in document.RootElement.GetProperty("days").EnumerateArray())
            {
                var date = DateOnly.ParseExact(day.GetProperty("day").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var before = day.GetProperty("before_us") is { ValueKind: JsonValueKind.Number } b ? b.GetInt64() : (long?)null;
                marks[date] = new RebuildMark(date, before, day.GetProperty("done").GetBoolean());
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentNullException)
        {
            // Испорчен: откладывается рядом (виден в каталоге), план строится по самим файлам дня.
            marks.Clear();
            try
            {
                File.Move(path, path + ".bad", overwrite: true);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
            }
        }

        return marks;
    }

    public static void Save(string dataRoot, InstrumentId id, RebuildMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        var marks = Read(dataRoot, id).Values.Where(m => m.Day != mark.Day).Append(mark).OrderBy(m => m.Day).ToList();
        var path = PathOf(dataRoot, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var w = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("version", Version);
                w.WriteStartArray("days");
                foreach (var m in marks)
                {
                    w.WriteStartObject();
                    w.WriteString("day", m.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    if (m.BeforeRecvUs is { } before) w.WriteNumber("before_us", before);
                    else w.WriteNull("before_us");
                    w.WriteBoolean("done", m.Done);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }
}
