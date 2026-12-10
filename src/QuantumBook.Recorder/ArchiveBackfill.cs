using System.Globalization;
using System.Text;
using QuantumBook.Exchanges.Archive;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Recorder;

/// <summary>Чем кончилась сверка дня: строка для «Диагностики» и окна, отметка (если сверка дошла до неё).</summary>
public sealed record BackfillDay(DateOnly Day, string Text, CompletenessMark? Mark = null);

/// <summary>Итог прохода по инструменту: сверенные и отложенные дни, почему проход остановлен.</summary>
public sealed record BackfillPass(InstrumentId Instrument, IReadOnlyList<BackfillDay> Days, string? Stopped);

/// <summary>
/// Дозаполнение сделок из архивов бирж и ежедневный отчёт полноты (план 4А.8, утверждён ADK 2026-12-10). Каждый
/// прошедший день от первого дня нашей записи сверяется с дневным архивом биржи; недостающие сделки пишутся в
/// <c>trade-{вариант}.archive.qbt</c> рядом с нашей записью, которая не меняется. Итог дня — строка в
/// <c>completeness.jsonl</c> инструмента, подробный отчёт и сводка дня в <c>logs\reports</c>.
/// <para>
/// День сверяется, когда он прошёл (UTC), файл сделок дня не менялся 10 минут, и пересборка из журнала уже перенесла
/// день целиком (или журнала за день нет). Сверенный день второй раз не сверяется, пока не изменится наш файл дня.
/// Архив качается по одному, с паузой; 404 — повтор через час; 403/418/429 — ждём Retry-After и останавливаем проход;
/// бюджет диска ≥ 95 % или свободно меньше 20 ГБ — не качаем. Сверка и запись дозаполнения идут под замком хранилища
/// (тот же, что у проверки каталога, бюджета и пересборки).
/// </para>
/// </summary>
public sealed class ArchiveBackfill : IDisposable
{
    public static readonly TimeSpan FirstPass = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>Повтор, если архив ещё не опубликован или не скачался.</summary>
    public static readonly TimeSpan RetryLater = TimeSpan.FromHours(1);

    /// <summary>Файл дня менялся недавно — ждём: живая запись ещё может дописать поздние сделки прошлого дня.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(10);

    /// <summary>После стольких неудачных сверок подряд (при том же файле дня) день сверяется только по кнопке.</summary>
    public const int MaxProblems = 3;

    /// <summary>Временная папка архивов: <c>data\tmp\archive</c>.</summary>
    public static string TempPath(string dataRoot) => Path.Combine(dataRoot, "tmp", "archive");

    private readonly string _dataRoot;
    private readonly string _reports;
    private readonly ArchiveDownloader _downloader;
    private readonly bool _ownsDownloader;
    private readonly SemaphoreSlim _gate;
    private readonly SemaphoreSlim _run = new(1, 1);
    private readonly Func<string?> _diskProblem;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _pause;
    private readonly Dictionary<InstrumentId, VenueState> _states = []; // только под _run
    private readonly Dictionary<(InstrumentId, DateOnly), (string Key, bool Settled)> _settled = []; // только под _gate

    /// <param name="gate">Замок хранилища (общий с проверкой каталога, бюджетом диска и пересборкой).</param>
    /// <param name="diskProblem">Почему сейчас нельзя качать архивы (бюджет, свободное место); <see langword="null"/> — можно.</param>
    /// <param name="pause">Пауза между скачиваниями.</param>
    public ArchiveBackfill(
        string dataRoot,
        string reportDirectory,
        SemaphoreSlim gate,
        Func<string?> diskProblem,
        ArchiveDownloader? downloader = null,
        string userAgent = "QuantumBook/0.1",
        Func<DateTime>? utcNow = null,
        TimeSpan? pause = null)
    {
        _dataRoot = dataRoot;
        _reports = reportDirectory;
        _gate = gate;
        _diskProblem = diskProblem;
        _ownsDownloader = downloader is null;
        _downloader = downloader ?? new ArchiveDownloader(userAgent: userAgent);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _pause = pause ?? TimeSpan.FromSeconds(5);
    }

    private sealed class VenueState
    {
        public Dictionary<DateOnly, (DateTime At, string Why)> Retry { get; } = [];
        public DateTime LimitedUntil { get; set; }
        public string? Limited { get; set; }
    }

    /// <summary>Вариант потока сделок биржи: у Binance — агрегированные сделки, у Bybit — каждая сделка.</summary>
    public static string VariantOf(InstrumentId id) => SegmentFormat.TradeVariant(id.Venue == Venue.Binance);

    /// <summary>
    /// Проход по инструменту: все прошедшие дни (новые первыми) или один день <paramref name="only"/>.
    /// <paramref name="force"/> — «Проверить полноту»: день сверяется заново, даже если уже сверен, недавно не удался или
    /// ждёт повтора; но не раньше, чем он готов, и не в обход ограничения биржи и бюджета диска.
    /// </summary>
    public async Task<BackfillPass> RunAsync(InstrumentSpec spec, DateOnly? only, bool force, IProgress<string>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (_run.CurrentCount == 0) progress?.Report("ждёт окончания идущей сверки…");
        await _run.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            return await PassAsync(spec, only, force, progress, cancel).ConfigureAwait(false);
        }
        finally
        {
            _run.Release();
        }
    }

    private async Task<BackfillPass> PassAsync(InstrumentSpec spec, DateOnly? only, bool force, IProgress<string>? progress, CancellationToken cancel)
    {
        var id = spec.Id;
        var variant = VariantOf(id);
        if (!_states.TryGetValue(id, out var state)) _states[id] = state = new VenueState();
        var days = new List<BackfillDay>();
        var now = _utcNow();
        var today = DateOnly.FromDateTime(now);
        CleanTemp();

        IReadOnlyList<DateOnly> candidates = only is { } one ? [one] : Candidates(_dataRoot, id, variant, today);
        if (candidates.Count == 0) return new BackfillPass(id, days, null);

        var journalDays = RawJournalReader.Files(_dataRoot, id).Select(f => f.Day).ToHashSet();
        IReadOnlySet<DateOnly> settled;
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            settled = JournalRebuild.Settled(_dataRoot, id, today, _settled);
        }
        finally
        {
            _gate.Release();
        }

        var marks = CompletenessLog.Read(_dataRoot, id).Marks;
        var downloaded = false;
        foreach (var day in candidates)
        {
            cancel.ThrowIfCancellationRequested();
            now = _utcNow();
            if (NotReady(_dataRoot, id, variant, day, today, now, settled, journalDays) is { } wait)
            {
                days.Add(new BackfillDay(day, wait));
                continue;
            }

            if (!force && Done(_dataRoot, id, variant, day, marks) is { } done)
            {
                if (done.Problem is null) continue; // сверен, файл дня с тех пор не менялся
                days.Add(new BackfillDay(day, $"сверка остановлена после {MaxProblems} неудач подряд: {done.Problem}", done));
                continue;
            }

            if (!force && state.Retry.TryGetValue(day, out var retry) && retry.At > now)
            {
                days.Add(new BackfillDay(day, $"{retry.Why}; повтор около {Local(retry.At)}"));
                continue;
            }

            if (state.LimitedUntil > now)
            {
                return new BackfillPass(id, days, $"{state.Limited}; следующая попытка не раньше {Local(state.LimitedUntil)}");
            }

            if (_diskProblem() is { } disk) return new BackfillPass(id, days, "архивы не качаются: " + disk);

            if (downloaded) await Task.Delay(_pause, cancel).ConfigureAwait(false);
            downloaded = true;
            progress?.Report($"{day:dd.MM}: скачиваю архив биржи…");
            var (fetch, archive) = await ArchiveFetcher.DownloadAsync(spec, day, _downloader, TempPath(_dataRoot), cancel).ConfigureAwait(false);
            now = _utcNow();
            if (fetch.State == ArchiveFetchState.Limited)
            {
                state.LimitedUntil = now + (fetch.RetryAfter ?? TimeSpan.FromMinutes(1));
                state.Limited = fetch.Message ?? "биржа ограничила запросы";
                return new BackfillPass(id, days, $"{state.Limited}; следующая попытка не раньше {Local(state.LimitedUntil)}");
            }

            if (fetch.State != ArchiveFetchState.Ok || archive is null)
            {
                var why = fetch.State == ArchiveFetchState.NotPublished ? "архив биржи за день ещё не опубликован" : "архив не скачался: " + fetch.Message;
                state.Retry[day] = (now + RetryLater, why);
                days.Add(new BackfillDay(day, $"{why}; повтор около {Local(now + RetryLater)}"));
                continue;
            }

            state.Retry.Remove(day);
            try
            {
                progress?.Report($"{day:dd.MM}: сверяю с архивом (ждёт замка хранилища)…");
                await _gate.WaitAsync(cancel).ConfigureAwait(false);
                CompletenessMark mark;
                try
                {
                    // Под замком заново: пока качали, пересборка могла дописать день, а живая запись — поздние сделки.
                    now = _utcNow();
                    if (NotReady(_dataRoot, id, variant, day, today, now, JournalRebuild.Settled(_dataRoot, id, today, _settled), journalDays) is { } late)
                    {
                        days.Add(new BackfillDay(day, late));
                        continue;
                    }

                    progress?.Report($"{day:dd.MM}: сверяю с архивом…");
                    mark = await Task.Run(() => CheckDay(_dataRoot, _reports, spec, day, archive, now, cancel), cancel).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }

                marks = [.. marks, mark];
                WriteDailySummary(day);
                days.Add(new BackfillDay(day, Describe(mark), mark));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Файл дня занят или не читается прямо сейчас: этот день — через час, остальные дни сверяются дальше.
                var later = _utcNow() + RetryLater;
                state.Retry[day] = (later, "сверка не удалась: " + exception.Message);
                days.Add(new BackfillDay(day, $"сверка не удалась: {exception.Message}; повтор около {Local(later)}"));
            }
            finally
            {
                ArchiveFetcher.Delete(archive.Path);
            }
        }

        return new BackfillPass(id, days, null);
    }

    /// <summary>
    /// Дни для сверки, новые первыми: от первого дня нашей записи (файл сделок, дозаполнение или сырой журнал) до
    /// вчера. Дни внутри этого отрезка без нашей записи тоже входят: они заполняются из архива целиком.
    /// </summary>
    public static IReadOnlyList<DateOnly> Candidates(string dataRoot, InstrumentId id, string variant, DateOnly today)
    {
        DateOnly? first = null;
        foreach (var (day, _) in RawJournalReader.Files(dataRoot, id)) first = first is { } f && f <= day ? f : day;
        var root = SegmentFormat.InstrumentDirectory(dataRoot, id);
        if (Directory.Exists(root))
        {
            foreach (var year in Directory.EnumerateDirectories(root).Where(d => Digits(d, 4)))
            {
                foreach (var month in Directory.EnumerateDirectories(year).Where(d => Digits(d, 2)))
                {
                    foreach (var dayDir in Directory.EnumerateDirectories(month).Where(d => Digits(d, 2)))
                    {
                        var text = $"{Path.GetFileName(year)}-{Path.GetFileName(month)}-{Path.GetFileName(dayDir)}";
                        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                        if (!File.Exists(TradeDay.RecordedPath(dataRoot, id, day, variant)) && !File.Exists(TradeDay.ArchivePath(dataRoot, id, day, variant))) continue;
                        first = first is { } f && f <= day ? f : day;
                    }
                }
            }
        }

        var list = new List<DateOnly>();
        if (first is not { } start) return list;
        for (var day = today.AddDays(-1); day >= start; day = day.AddDays(-1)) list.Add(day);
        return list;
    }

    private static bool Digits(string path, int length)
    {
        var name = Path.GetFileName(path);
        return name.Length == length && name.All(char.IsAsciiDigit);
    }

    /// <summary>Почему день ещё рано сверять; <see langword="null"/> — можно.</summary>
    public static string? NotReady(string dataRoot, InstrumentId id, string variant, DateOnly day, DateOnly today, DateTime utcNow, IReadOnlySet<DateOnly> settled, IReadOnlySet<DateOnly> journalDays)
    {
        ArgumentNullException.ThrowIfNull(settled);
        ArgumentNullException.ThrowIfNull(journalDays);
        if (day >= today) return "день ещё идёт";
        var recorded = new FileInfo(TradeDay.RecordedPath(dataRoot, id, day, variant));
        if (recorded.Exists && recorded.LastWriteTimeUtc > utcNow - QuietPeriod) return "файл сделок дня ещё дописывается";
        if (journalDays.Contains(day) && !settled.Contains(day)) return "ждёт пересборки дня из сырого журнала";
        return null;
    }

    /// <summary>
    /// Последняя отметка дня, если день не нужно сверять снова: сверен без проблемы, и наш файл дня и файл дозаполнения
    /// с тех пор не менялись — или подряд <see cref="MaxProblems"/> неудач при том же файле дня (отметка с проблемой).
    /// </summary>
    public static CompletenessMark? Done(string dataRoot, InstrumentId id, string variant, DateOnly day, IReadOnlyList<CompletenessMark> marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        var recorded = new FileInfo(TradeDay.RecordedPath(dataRoot, id, day, variant));
        var fill = new FileInfo(TradeDay.ArchivePath(dataRoot, id, day, variant));
        var recordedBytes = recorded.Exists ? recorded.Length : 0;
        long? recordedTicks = recorded.Exists ? recorded.LastWriteTimeUtc.Ticks : null;
        var fillBytes = fill.Exists ? fill.Length : 0;
        bool Same(CompletenessMark m) => m.Variant == variant && m.RecordedBytes == recordedBytes && m.RecordedModifiedTicks == recordedTicks;

        CompletenessMark? last = null;
        var problems = 0;
        for (var i = marks.Count - 1; i >= 0; i--)
        {
            var m = marks[i];
            if (m.Day != day) continue;
            last ??= m;
            if (m.Problem is null || !Same(m)) break;
            problems++;
        }

        if (last is null || !Same(last)) return null;
        if (last.Problem is null) return last.FillBytes == fillBytes ? last : null;
        return problems >= MaxProblems ? last : null;
    }

    /// <summary>
    /// Сверка дня со скачанным архивом и дозаполнение (под замком хранилища): наш файл дня и прежнее дозаполнение —
    /// одним потоком по времени, архив — потоком из файла; недостающие сделки — в файл дозаполнения. Порядок нарушен
    /// больше чем на 10 минут — день сверяется ещё раз целиком в памяти. Итог — отметка в <c>completeness.jsonl</c> и
    /// подробный отчёт. Проблема (испорчен наш файл, архив не разобран) — отметка с причиной и без дозаполнения.
    /// </summary>
    public static CompletenessMark CheckDay(string dataRoot, string reportDirectory, InstrumentSpec spec, DateOnly day, DownloadedArchive archive, DateTime utcNow, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(archive);
        var id = spec.Id;
        var variant = VariantOf(id);
        utcNow = new DateTime(utcNow.Ticks - (utcNow.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc); // как в completeness.jsonl
        var recordedPath = TradeDay.RecordedPath(dataRoot, id, day, variant);
        var fillPath = TradeDay.ArchivePath(dataRoot, id, day, variant);
        var recorded = new FileInfo(recordedPath);
        var mark = new CompletenessMark
        {
            AtUtc = utcNow,
            Day = day,
            Variant = variant,
            Archive = archive.Source.ToString(),
            ArchiveSha256 = archive.Sha256,
            ArchiveBytes = archive.Bytes,
            Recorded = recorded.Exists ? Relative(dataRoot, recordedPath) : null,
            RecordedBytes = recorded.Exists ? recorded.Length : 0,
            RecordedModifiedTicks = recorded.Exists ? recorded.LastWriteTimeUtc.Ticks : null,
        };

        string? problem = null;
        if (recorded.Exists) problem = Damaged(recordedPath, "наш файл сделок дня");
        if (problem is null && File.Exists(fillPath)) problem = Damaged(fillPath, "файл дозаполнения");
        if (problem is not null) return Finish(dataRoot, id, mark with { Problem = problem }, fillPath);

        var marks = QualityMarks(dataRoot, spec, day);
        CompletenessResult result;
        ArchiveParseStats stats;
        long filled;
        try
        {
            try
            {
                (result, stats, filled) = Reconcile(dataRoot, spec, day, variant, archive, marks, Completeness.WindowUs, cancel);
            }
            catch (ArchiveOrderException)
            {
                // Запись или архив не по порядку больше чем на окно (догрузка после долгого обрыва): весь день в памяти.
                (result, stats, filled) = Reconcile(dataRoot, spec, day, variant, archive, marks, Completeness.WholeDay, cancel);
            }
        }
        catch (InvalidDataException exception)
        {
            // Архив прошёл проверку целостности, но не читается как архив сделок (нет CSV в ZIP и т. п.), или файл дня
            // не читается как сегмент: отметка с причиной — после трёх подряд день сверяется только по кнопке.
            return Finish(dataRoot, id, mark with { Problem = "не прочитано: " + exception.Message }, fillPath);
        }

        result = result with { Filled = filled };
        mark = mark with
        {
            ArchiveTrades = result.ArchiveTrades,
            Matched = result.Matched,
            MatchedBackfill = result.MatchedByBackfill,
            FilledBefore = result.FilledBefore,
            Filled = filled,
            Extra = result.Extra,
            Mismatched = result.Mismatched,
            Duplicates = result.Duplicates,
            Unexplained = result.Unexplained,
            UnexplainedRanges = result.RangesFor(MissingReason.Unexplained),
            Rows = stats.Rows,
            Rejected = stats.Rejected,
            FinerPrice = stats.FinerPrice,
            Streamed = result.Streamed,
            Problem = ArchiveProblem(stats, result),
        };

        WriteReport(reportDirectory, result, mark);
        return Finish(dataRoot, id, mark, fillPath);
    }

    private static CompletenessMark Finish(string dataRoot, InstrumentId id, CompletenessMark mark, string fillPath)
    {
        var fill = new FileInfo(fillPath);
        mark = mark with { Fill = fill.Exists ? Relative(dataRoot, fillPath) : null, FillBytes = fill.Exists ? fill.Length : 0 };
        CompletenessLog.Append(dataRoot, id, mark);
        return mark;
    }

    /// <summary>Почему архив нельзя использовать для дозаполнения (план 4А.8); <see langword="null"/> — можно.</summary>
    public static string? ArchiveProblem(ArchiveParseStats stats, CompletenessResult result)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(result);
        if (stats.Rows == 0 || result.ArchiveTrades == 0) return "в архиве биржи нет сделок за этот день";
        if (stats.FormatBroken)
        {
            return $"архив не разобран: не прочитано {RecorderText.Number(stats.FormatRejected)} строк из {RecorderText.Number(stats.Rows)} "
                   + $"(допустимо не больше {ArchiveParseStats.MaxFormatRejectedShare * 100:0.#} %), первая: {stats.FirstRejected}";
        }

        return null;
    }

    private static string? Damaged(string path, string what)
    {
        var scan = SegmentReader.Scan(path);
        return scan.Problem is { } problem && !SegmentReader.IsUnfinished(problem) ? $"{what} повреждён ({problem}) — сверка и дозаполнение отложены" : null;
    }

    /// <summary>
    /// Одна сверка: сделки архива, которых нет ни в записи, ни в прежнем дозаполнении, копятся во временном файле и
    /// становятся дозаполнением, только если архив разобран (не больше 0,1 % строк в неверном формате).
    /// </summary>
    private static (CompletenessResult Result, ArchiveParseStats Stats, long Filled) Reconcile(
        string dataRoot, InstrumentSpec spec, DateOnly day, string variant, DownloadedArchive archive, IReadOnlyList<MarkInterval> marks, long windowUs, CancellationToken cancel)
    {
        var id = spec.Id;
        var stats = new ArchiveParseStats();
        using var writer = TradeFillWriter.Begin(dataRoot, id, day, variant);
        var sink = new FillSink(spec, writer, windowUs);
        CompletenessResult result;
        using (var file = new FileStream(archive.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        {
            var trades = TradeArchives.Read(spec, file, stats).Select(t =>
            {
                cancel.ThrowIfCancellationRequested();
                return t;
            });
            result = Completeness.Reconcile(spec, day, trades, stats, Ours(dataRoot, id, day, variant), marks, sink.Add, windowUs, archive.Source.ToString(), archive.Check);
        }

        sink.Flush();
        if (ArchiveProblem(stats, result) is not null) return (result, stats, 0); // временный файл удалит Dispose
        cancel.ThrowIfCancellationRequested();
        var commit = writer.Commit();
        return (result, stats, commit.Records);
    }

    /// <summary>Наши сделки дня для сверки: запись и прежнее дозаполнение одним потоком по времени.</summary>
    private static IEnumerable<OurTrade> Ours(string dataRoot, InstrumentId id, DateOnly day, string variant)
    {
        var recorded = TradeDay.RecordedPath(dataRoot, id, day, variant);
        var fill = TradeDay.ArchivePath(dataRoot, id, day, variant);
        var a = File.Exists(recorded) ? SegmentReader.ReadTrades(recorded) : [];
        var b = File.Exists(fill) ? SegmentReader.ReadTrades(fill) : [];
        foreach (var trade in TradeDay.Interleave(a, b))
        {
            if (OurTrade.TryFrom(id.Venue, trade, out var ours)) yield return ours;
        }
    }

    /// <summary>
    /// Недостающие сделки в файл дозаполнения по порядку времени: архив может идти назад не больше чем на окно сверки,
    /// поэтому всё, что старше «самое позднее минус окно», уже не обгонит ни одна следующая сделка.
    /// </summary>
    private sealed class FillSink(InstrumentSpec spec, TradeFillWriter writer, long windowUs)
    {
        private readonly PriorityQueue<ArchiveTrade, (long TimeUs, long Order)> _queue = new();
        private long _order;
        private long _maxUs = long.MinValue;

        public void Add(ArchiveTrade trade)
        {
            _queue.Enqueue(trade, (trade.TimeUs, _order++));
            _maxUs = Math.Max(_maxUs, trade.TimeUs);
            var before = _maxUs - windowUs; // windowUs ≤ long.MaxValue / 4: не переполняется
            while (_queue.TryPeek(out _, out var key) && key.TimeUs < before) writer.Add(TradeArchives.ToEvent(spec, _queue.Dequeue()));
        }

        public void Flush()
        {
            while (_queue.Count > 0) writer.Add(TradeArchives.ToEvent(spec, _queue.Dequeue()));
        }
    }

    /// <summary>
    /// Отметки качества потока сделок, задевающие день: из <c>events.qbm</c> прошлого, этого и следующего дня (отметка
    /// закрывается позже, чем открылась). Открытая отметка без закрытия длится до следующей отметки потока.
    /// </summary>
    public static IReadOnlyList<MarkInterval> QualityMarks(string dataRoot, InstrumentSpec spec, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var stream = LiveFeeds.For(spec).Single(f => f.Binding.Role == StreamRole.Trades).Binding.Key;
        var events = new List<QualityEvent>();
        foreach (var d in new[] { day.AddDays(-1), day, day.AddDays(1) })
        {
            var path = SegmentFormat.FilePath(dataRoot, spec.Id, d, SegmentKind.Events, string.Empty);
            if (!File.Exists(path)) continue;
            try
            {
                events.AddRange(SegmentReader.ReadEvents(path).OfType<QualityEvent>().Where(q => q.Stream == stream && q.State != StreamState.Normal));
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                // Отметки не прочитались — пропуски этих часов окажутся «необъяснёнными», и их будет видно в отчёте.
            }
        }

        var starts = events.Select(q => q.FromUs).Distinct().Order().ToList();
        var dayStart = Completeness.DayStartUs(day);
        var dayEnd = dayStart + 86_400_000_000L;
        var list = new List<MarkInterval>();
        foreach (var group in events.GroupBy(q => (q.State, q.FromUs)))
        {
            var from = group.Key.FromUs;
            long? to = group.Max(q => q.ToUs);
            if (to is null)
            {
                var next = starts.FirstOrDefault(s => s > from);
                to = next > from ? next : null;
            }

            if (from > dayEnd + Completeness.MarkSlackUs || (to is { } end && end < dayStart - Completeness.MarkSlackUs)) continue;
            list.Add(new MarkInterval(from, to));
        }

        return list;
    }

    // ---------- Отчёты ----------

    /// <summary>Подробный отчёт дня инструмента: <c>logs\reports\completeness-{биржа}-{символ}-{день}.md</c>.</summary>
    public static string ReportPath(string reportDirectory, InstrumentId id, DateOnly day)
        => Path.Combine(reportDirectory, $"completeness-{CanonicalNames.Of(id.Venue)}-{id.Symbol}-{day:yyyy-MM-dd}.md");

    /// <summary>Сводка дня по всем инструментам: <c>logs\reports\completeness-{день}.md</c>.</summary>
    public static string SummaryPath(string reportDirectory, DateOnly day)
        => Path.Combine(reportDirectory, $"completeness-{day:yyyy-MM-dd}.md");

    private static void WriteReport(string reportDirectory, CompletenessResult result, CompletenessMark mark)
    {
        var text = new StringBuilder(Completeness.ToMarkdown(result));
        text.AppendLine();
        text.AppendLine("## Дозаполнение");
        text.AppendLine();
        if (mark.Problem is { } problem)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Не сделано: {problem}.");
        }
        else
        {
            var file = SegmentFormat.FileName(SegmentKind.Trades, SegmentFormat.ArchiveVariant(mark.Variant));
            text.AppendLine(CultureInfo.InvariantCulture, $"Дописано из архива сейчас: {RecorderText.Number(mark.Filled)}, было раньше: {RecorderText.Number(mark.FilledBefore)}. ")
                .AppendLine(CultureInfo.InvariantCulture, $"Наша запись не менялась; сделки архива лежат отдельным файлом рядом с ней (`{file}`), с пометкой «архив».");
        }

        if (!result.Streamed) text.AppendLine().AppendLine("Порядок времени нарушен больше чем на 10 минут — день сверен целиком в памяти.");
        Write(ReportPath(reportDirectory, result.Instrument, result.Day), text.ToString());
    }

    private void WriteDailySummary(DateOnly day)
    {
        try
        {
            WriteSummary(_dataRoot, _reports, day, MarketHost.Instruments, _utcNow());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Сводка пересобирается из отметок при следующей сверке любого инструмента за этот день.
        }
    }

    /// <summary>Сводка дня по отметкам всех инструментов (переписывается после каждой сверки дня).</summary>
    public static string WriteSummary(string dataRoot, string reportDirectory, DateOnly day, IReadOnlyList<InstrumentId> instruments, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(instruments);
        var s = new StringBuilder();
        s.AppendLine(CultureInfo.InvariantCulture, $"# Полнота сделок за {day:yyyy-MM-dd} (UTC)");
        s.AppendLine();
        s.AppendLine(CultureInfo.InvariantCulture, $"Сверка нашей записи с дневными архивами бирж. Обновлено {utcNow:yyyy-MM-dd HH:mm} UTC.");
        s.AppendLine();
        s.AppendLine("| Инструмент | Сделок в архиве | Записано вживую | С дозаполнением | Дозаполнено | Необъяснённые пропуски | Итог |");
        s.AppendLine("|---|---:|---:|---:|---:|---:|---|");
        foreach (var id in instruments)
        {
            var name = $"{Name(id.Venue)} {id.Symbol}";
            if (!CompletenessLog.Latest(dataRoot, id).TryGetValue(day, out var m))
            {
                s.AppendLine(CultureInfo.InvariantCulture, $"| {name} | — | — | — | — | — | ещё не сверено |");
                continue;
            }

            if (m.Problem is { } problem && m.ArchiveTrades == 0)
            {
                s.AppendLine(CultureInfo.InvariantCulture, $"| {name} | — | — | — | — | — | {problem} |");
                continue;
            }

            var result = m.Problem is { } p ? p : $"[подробно]({Path.GetFileName(ReportPath(reportDirectory, id, day))})";
            s.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {Completeness.N(m.ArchiveTrades)} | {Completeness.P(m.RecordedPercent)} | {Completeness.P(m.FilledPercent)} | "
                         + $"{Completeness.N(m.Filled + m.FilledBefore)} | {(m.Unexplained == 0 ? "нет" : $"{Completeness.N(m.Unexplained)} (отрезков: {Completeness.N(m.UnexplainedRanges)})")} | {result} |");
        }

        s.AppendLine();
        s.AppendLine("«Записано вживую» — доля сделок архива, которые есть в нашей записи. «С дозаполнением» — вместе со сделками, ");
        s.AppendLine("дописанными из архива в отдельный файл рядом с записью. Необъяснённые пропуски — внутри непрерывной записи без ");
        s.AppendLine("отметки качества: их разбираем как ошибку.");
        var path = SummaryPath(reportDirectory, day);
        Write(path, s.ToString());
        return path;
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Строка дня для «Диагностики».</summary>
    public static string Describe(CompletenessMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        if (mark.Problem is { } problem) return "ПРОБЛЕМА: " + problem;
        return $"записано {Completeness.P(mark.RecordedPercent)}, с дозаполнением {Completeness.P(mark.FilledPercent)}"
               + (mark.Filled > 0 ? $" (дописано {Completeness.N(mark.Filled)})" : string.Empty)
               + (mark.Unexplained == 0 ? ", необъяснённых пропусков нет" : $", НЕОБЪЯСНЁННЫХ пропусков {Completeness.N(mark.Unexplained)}")
               + (mark.Mismatched > 0 ? $", расходятся с архивом {Completeness.N(mark.Mismatched)}" : string.Empty);
    }

    /// <summary>Строка инструмента для «Диагностики» после прохода.</summary>
    public string Status(BackfillPass pass)
    {
        ArgumentNullException.ThrowIfNull(pass);
        var parts = new List<string>();
        var latest = CompletenessLog.Latest(_dataRoot, pass.Instrument);
        if (latest.Count > 0)
        {
            var (day, mark) = latest.MaxBy(p => p.Key);
            parts.Add($"сверка с архивом: {day:dd.MM} — {Describe(mark)} · отчёт {Path.GetFileName(SummaryPath(_reports, day))}");
        }
        else
        {
            parts.Add("сверка с архивом: сверенных дней пока нет");
        }

        var waiting = pass.Days.Where(d => d.Mark is null).Take(3).Select(d => $"{d.Day:dd.MM} — {d.Text}").ToList();
        if (waiting.Count > 0) parts.Add("ждут: " + string.Join("; ", waiting) + (pass.Days.Count(d => d.Mark is null) > waiting.Count ? " …" : string.Empty));
        if (pass.Stopped is { } stopped) parts.Add("проход остановлен: " + stopped);
        return string.Join(" · ", parts);
    }

    private static string Name(Venue venue) => venue switch
    {
        Venue.Binance => "Binance",
        Venue.Bybit => "Bybit",
        _ => venue.ToString(),
    };

    private static string Relative(string dataRoot, string path) => Path.GetRelativePath(dataRoot, path).Replace('\\', '/');

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Остатки прерванных скачиваний (каждый проход качает заново; между проходами там пусто).</summary>
    private void CleanTemp()
    {
        var dir = TempPath(_dataRoot);
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir)) ArchiveFetcher.Delete(file);
    }

    public void Dispose()
    {
        // Замок прохода не освобождается: проход, прерванный остановкой, ещё может его отпускать.
        if (_ownsDownloader) _downloader.Dispose();
    }
}
