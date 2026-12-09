using System.Globalization;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Recorder;

/// <summary>Итог пересборки дней одного инструмента.</summary>
public sealed record RebuildResult(IReadOnlyList<DateOnly> Days, long Records, int Sessions, IReadOnlyList<string> Problems);

/// <summary>
/// День для пересборки: весь день журнала (<paramref name="BeforeRecvUs"/> = <see langword="null"/>) или только записи,
/// полученные раньше начала живой записи хранилища в этот день.
/// </summary>
public sealed record RebuildDay(DateOnly Day, long? BeforeRecvUs);

/// <summary>
/// Пересборка хранилища из сырого журнала (STAGE_04.md, 4А.5): те же кадры, в том же порядке, через те же декодеры и
/// актор, что вживую (ADR-0004) — значит те же сделки, книга и события. Так в хранилище попадает запись, сделанная до
/// него. Берутся прошедшие дни UTC: целиком, если в хранилище нет файла стакана, или часть до начала живой записи
/// хранилища (день перехода на новую версию). Восстановленные блоки ставятся перед живыми. Новая сессия записи (номер получения начался заново) — новый актор, а книга прошлой сессии помечается «очищена».
/// Такты таймера актора (раз в секунду вживую) восстанавливаются по времени получения.
/// </summary>
public static class JournalRebuild
{
    private const long TickUs = 1_000_000;
    private const long MinimumPartUs = 60_000_000;
    public const string TempDirectory = ".rebuild";

    /// <summary>
    /// Что пересобрать: дни журнала раньше <paramref name="today"/>, которых нет в хранилище или которые начаты в
    /// хранилище позже начала журнала больше чем на минуту. Дни, файлы которых менялись в последние 10 минут
    /// (живая запись ещё может дописать поздние сделки после полуночи), откладываются до следующего раза.
    /// </summary>
    public static IReadOnlyList<RebuildDay> Plan(string dataRoot, InstrumentId id, DateOnly today, DateTime utcNow)
    {
        var plan = new List<RebuildDay>();
        foreach (var (day, journal) in RawJournalReader.Files(dataRoot, id))
        {
            if (day >= today) continue;
            var dir = SegmentFormat.DayDirectory(dataRoot, id, day);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
            if (files.Any(f => File.GetLastWriteTimeUtc(f) > utcNow.AddMinutes(-10))) continue;
            var books = files.Where(f => Path.GetFileName(f).StartsWith("book-", StringComparison.Ordinal) && f.EndsWith(".qbb", StringComparison.Ordinal)).ToList();
            if (books.Count == 0)
            {
                plan.Add(new RebuildDay(day, null));
                continue;
            }

            var liveStart = files.Where(IsSegment).Select(FirstRecvUs).Where(t => t is not null).Min();
            var journalStart = RawJournalReader.Read(journal).Select(r => (long?)r.RecvTimeUs).FirstOrDefault();
            if (liveStart is { } live && journalStart is { } first && live - first > MinimumPartUs) plan.Add(new RebuildDay(day, live));
        }

        return plan;
    }

    private static bool IsSegment(string path) => path.EndsWith(".qbt", StringComparison.Ordinal) || path.EndsWith(".qbb", StringComparison.Ordinal) || path.EndsWith(".qbm", StringComparison.Ordinal);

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

    public static RebuildResult Rebuild(string dataRoot, InstrumentSpec spec, IReadOnlyCollection<RebuildDay> plan, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(plan);
        var ordered = plan.DistinctBy(p => p.Day).OrderBy(p => p.Day).ToList();
        var problems = new List<string>();
        var days = ordered.Select(p => p.Day).ToList();
        if (ordered.Count == 0) return new RebuildResult([], 0, 0, problems);

        var tempRoot = Path.Combine(dataRoot, TempDirectory);
        DeleteQuietly(tempRoot); // остатки прерванной пересборки
        var temp = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        long records = 0;
        var sessions = 0;
        try
        {
            var store = new MarketStore(temp, spec.Id, options: new MarketStoreOptions { WaitWhenFull = true, CloseIdleAfter = TimeSpan.FromHours(1) });
            try
            {
                InstrumentActor? actor = null;
                var lastSeq = long.MinValue;
                var nextTick = 0L;
                foreach (var (day, before) in ordered)
                {
                    var path = RawJournalFormat.FilePath(dataRoot, spec.Id, day);
                    if (!File.Exists(path)) continue;
                    progress?.Report($"пересборка {day:yyyy-MM-dd} из журнала…");
                    foreach (var record in RawJournalReader.Read(path))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (record.RecvTimeUs >= before) break;
                        var newSession = actor is null || record.RecvSeq < lastSeq;

                        // Сессия, начатая незадолго до первой записи хранилища, — это сама живая запись: её не повторяем.
                        if (newSession && before is { } cut && record.RecvTimeUs >= cut - MinimumPartUs) break;
                        if (newSession || actor is null)
                        {
                            store.EndBookSessions();
                            actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), NoRequests.Instance, store, new InstrumentActorOptions { BookListeners = store });
                            sessions++;
                            nextTick = record.RecvTimeUs + TickUs;
                        }

                        while (nextTick <= record.RecvTimeUs)
                        {
                            actor.Process(ActorInput.Tick(nextTick), nextTick);
                            nextTick += TickUs;
                        }

                        actor.Process(record.ToInput(), record.RecvTimeUs);
                        lastSeq = record.RecvSeq;
                        records++;
                        if (records % 1_000_000 == 0) progress?.Report($"пересборка {day:yyyy-MM-dd}: {records.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))} записей журнала…");
                    }
                }
            }
            finally
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            if (store.Status.Lost > 0) problems.Add($"потеряно записей хранилища: {store.Status.Lost}");
            if (store.Status.LastError is { } error) problems.Add(error);

            // Переносятся только заказанные дни: соседние (сделки после полуночи) пишет их собственный журнал или живая запись.
            foreach (var day in days)
            {
                var from = SegmentFormat.DayDirectory(temp, spec.Id, day);
                if (!Directory.Exists(from)) continue;
                var to = SegmentFormat.DayDirectory(dataRoot, spec.Id, day);
                foreach (var file in Directory.EnumerateFiles(from))
                {
                    try
                    {
                        SegmentMerge.PrependTo(file, Path.Combine(to, Path.GetFileName(file)));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        problems.Add($"{day:yyyy-MM-dd} {Path.GetFileName(file)}: {e.Message}");
                    }
                }
            }
        }
        finally
        {
            DeleteQuietly(temp);
        }

        return new RebuildResult(days, records, sessions, problems);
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
