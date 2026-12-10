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

    /// <summary>Повтор, если архив ещё не опубликован или не скачался (дальше — реже, см. <see cref="RetryDelay"/>).</summary>
    public static readonly TimeSpan RetryLater = TimeSpan.FromHours(1);

    /// <summary>Реже всего — раз в сутки.</summary>
    public static readonly TimeSpan RetryLongest = TimeSpan.FromDays(1);

    /// <summary>Архив дня старше стольких дней так и не опубликован — спрашиваем раз в сутки.</summary>
    public const int FreshDays = 3;

    /// <summary>
    /// После стольких неудачных скачиваний подряд (не 404) день до перезапуска записи качается только по кнопке: испорченный
    /// на стороне биржи файл не скачивается заново каждые сутки.
    /// </summary>
    public const int MaxFetchFailures = 5;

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
    private readonly Action<string>? _setAside;
    private readonly Dictionary<InstrumentId, VenueState> _states = []; // только под _run
    private readonly Dictionary<(InstrumentId, DateOnly), (string Key, bool Settled)> _settled = []; // только под _gate

    /// <param name="gate">Замок хранилища (общий с проверкой каталога, бюджетом диска и пересборкой).</param>
    /// <param name="diskProblem">Почему сейчас нельзя качать архивы (бюджет, свободное место); <see langword="null"/> — можно.</param>
    /// <param name="pause">Пауза между скачиваниями.</param>
    /// <param name="setAside">Каталогу: забыть файл, который сверка заменила новым (вызывается под <paramref name="gate"/>).</param>
    public ArchiveBackfill(
        string dataRoot,
        string reportDirectory,
        SemaphoreSlim gate,
        Func<string?> diskProblem,
        ArchiveDownloader? downloader = null,
        string userAgent = "QuantumBook/0.1",
        Func<DateTime>? utcNow = null,
        TimeSpan? pause = null,
        Action<string>? setAside = null)
    {
        _setAside = setAside;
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
        /// <summary>Повтор дня: когда, почему, неудачных скачиваний подряд, неудач подряд для задержки (404 обнуляет).</summary>
        public Dictionary<DateOnly, (DateTime At, string Why, int Failures, int Attempts)> Retry { get; } = [];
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

        IReadOnlyList<DateOnly> candidates = Candidates(_dataRoot, id, variant, today);
        if (only is { } one)
        {
            if (one < today && !candidates.Contains(one))
            {
                // Раньше первого дня нашей записи: такой день не «пустой день внутри записи», заполнять его нечем сверять.
                days.Add(new BackfillDay(one, "нет нашей записи ни за этот день, ни раньше — сверять не с чем"));
                return new BackfillPass(id, days, null);
            }

            candidates = [one];
        }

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

            if (!force && state.Retry.TryGetValue(day, out var retry))
            {
                if (retry.Failures >= MaxFetchFailures)
                {
                    days.Add(new BackfillDay(day, $"{retry.Why}; после {MaxFetchFailures} неудач подряд — только по кнопке «Проверить полноту»"));
                    continue;
                }

                if (retry.At > now)
                {
                    days.Add(new BackfillDay(day, $"{retry.Why}; повтор около {Local(retry.At)}"));
                    continue;
                }
            }

            if (state.LimitedUntil > now)
            {
                return new BackfillPass(id, days, $"{state.Limited}; следующая попытка не раньше {Local(state.LimitedUntil)}");
            }

            if (_diskProblem() is { } disk) return new BackfillPass(id, days, "архивы не качаются: " + disk);

            if (downloaded) await Task.Delay(_pause, cancel).ConfigureAwait(false);
            downloaded = true;
            progress?.Report($"{day:dd.MM}: скачиваю архив биржи…");
            ArchiveFetch fetch;
            DownloadedArchive? archive;
            try
            {
                (fetch, archive) = await ArchiveFetcher.DownloadAsync(spec, day, _downloader, TempPath(_dataRoot), cancel).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // Временный файл занят (антивирус), нет прав… — этот день позже, остальные дни сверяются дальше.
                days.Add(new BackfillDay(day, Later(state, day, today, _utcNow(), "архив не скачался: " + exception.Message, notPublished: false)));
                continue;
            }

            now = _utcNow();
            if (fetch.State == ArchiveFetchState.Limited)
            {
                state.LimitedUntil = now + (fetch.RetryAfter ?? TimeSpan.FromMinutes(1));
                state.Limited = fetch.Message ?? "биржа ограничила запросы";
                return new BackfillPass(id, days, $"{state.Limited}; следующая попытка не раньше {Local(state.LimitedUntil)}");
            }

            if (fetch.State != ArchiveFetchState.Ok || archive is null)
            {
                var notPublished = fetch.State == ArchiveFetchState.NotPublished;
                days.Add(new BackfillDay(day, Later(state, day, today, now, notPublished ? "архив биржи за день ещё не опубликован" : "архив не скачался: " + fetch.Message, notPublished)));
                continue;
            }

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
                    mark = await Task.Run(() => CheckDay(_dataRoot, _reports, spec, day, archive, now, _setAside, cancel), cancel).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }

                // Сверен — повторов не нужно; проблема — следующая попытка через час, потом реже: три неудачи подряд
                // (после них день только по кнопке) не набираются за пару часов временной помехи.
                if (mark.Problem is null)
                {
                    state.Retry.Remove(day);
                }
                else
                {
                    if (state.Retry.TryGetValue(day, out var previous))
                    {
                        previous.Failures = 0; // архив скачался: счёт неудачных скачиваний подряд — заново
                        state.Retry[day] = previous;
                    }

                    Later(state, day, today, _utcNow(), "прошлая сверка: " + mark.Problem, notPublished: false, countFetch: false);
                }
                marks = [.. marks, mark];
                WriteDailySummary(day);
                days.Add(new BackfillDay(day, Describe(mark), mark));
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // Отметка не записалась (файл занят, нет места…): этот день — позже и всё реже, остальные дни сверяются
                // дальше. Сбои самой сверки CheckDay уже превращает в отметку с проблемой (три подряд — только по кнопке).
                days.Add(new BackfillDay(day, Later(state, day, today, _utcNow(), "сверка не удалась: " + exception.Message, notPublished: false)));
            }
            finally
            {
                ArchiveFetcher.Delete(archive.Path);
            }
        }

        return new BackfillPass(id, days, null);
    }

    /// <summary>
    /// Через сколько повторить день: архив не опубликован — через час, а у дня старше <see cref="FreshDays"/> дней — раз в
    /// сутки; сбой — через час, потом через 2, 4… часа, не реже раза в сутки.
    /// </summary>
    public static TimeSpan RetryDelay(DateOnly day, DateOnly today, int failures, bool notPublished)
    {
        if (notPublished) return day < today.AddDays(-FreshDays) ? RetryLongest : RetryLater;
        var hours = RetryLater.TotalHours * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return TimeSpan.FromHours(Math.Min(hours, RetryLongest.TotalHours));
    }

    /// <param name="countFetch">Считать ли неудачу к <see cref="MaxFetchFailures"/> (404 и проблема сверки — не считаются).</param>
    private static string Later(VenueState state, DateOnly day, DateOnly today, DateTime now, string why, bool notPublished, bool countFetch = true)
    {
        var previous = state.Retry.TryGetValue(day, out var p) ? p : default;
        var attempts = notPublished ? 0 : previous.Attempts + 1; // 404 не копит задержку для настоящих сбоев
        var failures = notPublished || !countFetch ? previous.Failures : previous.Failures + 1;
        var at = now + RetryDelay(day, today, Math.Max(1, attempts), notPublished);
        state.Retry[day] = (at, why, failures, attempts);
        return $"{why}; повтор около {Local(at)}";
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
        => CheckDay(dataRoot, reportDirectory, spec, day, archive, utcNow, null, cancel);

    /// <inheritdoc cref="CheckDay(string, string, InstrumentSpec, DateOnly, DownloadedArchive, DateTime, CancellationToken)"/>
    /// <param name="setAside">Вызывается с путём файла дозаполнения (от папки данных), который сейчас будет заменён новым:
    /// каталог должен его забыть.</param>
    public static CompletenessMark CheckDay(string dataRoot, string reportDirectory, InstrumentSpec spec, DateOnly day, DownloadedArchive archive, DateTime utcNow, Action<string>? setAside, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(archive);
        var id = spec.Id;
        // Архив с контрольной суммой биржи (Binance) уже проверен целиком: края дня у него — настоящие (сбой биржи), а не обрезка.
        var checksummed = TradeArchives.ChecksumUri(id, day) is not null;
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

        if (recorded.Exists && Damaged(recordedPath) is { } damaged)
        {
            return Finish(dataRoot, id, mark with { Problem = $"наш файл сделок дня повреждён ({damaged}) — сверка и дозаполнение отложены" }, fillPath);
        }

        // Дозаполнение — наше, его можно собрать заново из архива: испорченное сверяется без него и заменяется новым только
        // перед записью нового (откладывается как .bad, не удаляется). Не вышло — остаётся на месте, причина в отметке.
        string? note = null;
        Action? replace = null;
        var rebuild = File.Exists(fillPath) && Damaged(fillPath) is { } fillDamaged ? fillDamaged : null;
        if (rebuild is not null)
        {
            var bad = File.Exists(fillPath + ".bad") ? $"{fillPath}.bad-{utcNow:yyyyMMddHHmmss}" : fillPath + ".bad";
            note = $"файл дозаполнения повреждён ({rebuild})";
            replace = () =>
            {
                setAside?.Invoke(Relative(dataRoot, fillPath)); // каталог забывает образец SHA-256 старого файла
                File.Move(fillPath, bad);
                note = $"файл дозаполнения был повреждён ({rebuild}) и отложен как {Path.GetFileName(bad)}";
            };
        }

        CompletenessResult result;
        ArchiveParseStats stats;
        (long First, long Last)? span;
        long filled;
        try
        {
            var marks = QualityMarks(dataRoot, spec, day);
            try
            {
                (result, stats, span, filled) = Reconcile(dataRoot, spec, day, variant, archive, marks, Completeness.WindowUs, checksummed, replace, cancel);
            }
            catch (ArchiveOrderException)
            {
                // Запись или архив не по порядку больше чем на окно (догрузка после долгого обрыва): весь день в памяти.
                (result, stats, span, filled) = Reconcile(dataRoot, spec, day, variant, archive, marks, Completeness.WholeDay, checksummed, replace, cancel);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // Архив прошёл проверку целостности, но не читается как архив сделок, файл дня не читается, файл занят…:
            // отметка с причиной (без дозаполнения) — после трёх подряд день сверяется только по кнопке.
            return Finish(dataRoot, id, mark with { Problem = $"сверка не удалась: {exception.Message}" + (note is null ? string.Empty : "; " + note) }, fillPath);
        }

        var problem = ArchiveProblem(stats, result, checksummed ? null : span);
        if (problem is not null && rebuild is not null) problem += $"; {note} — оставлен как есть до удачной сверки";
        result = result with
        {
            Filled = filled,
            // По часам «дозаполнено» = прежнее + записанное этой сверкой (если записано).
            Hours = problem is null ? [.. result.Hours.Select(h => h with { Filled = h.Filled + h.Absent })] : result.Hours,
        };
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
            Problem = problem,
        };

        // Сначала отметка (дозаполнение уже записано), отчёт — потом и без права сорвать сверку.
        mark = Finish(dataRoot, id, mark, fillPath);
        try
        {
            WriteReport(reportDirectory, result, mark, note);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Отчёт перепишется при следующей сверке этого дня; итог уже в completeness.jsonl.
        }

        return mark;
    }

    private static CompletenessMark Finish(string dataRoot, InstrumentId id, CompletenessMark mark, string fillPath)
    {
        var fill = new FileInfo(fillPath);
        mark = mark with { Fill = fill.Exists ? Relative(dataRoot, fillPath) : null, FillBytes = fill.Exists ? fill.Length : 0 };
        CompletenessLog.Append(dataRoot, id, mark);
        return mark;
    }

    /// <summary>Архив, начатый позже начала дня или кончившийся раньше конца больше чем на это, считается обрезанным.</summary>
    public static readonly TimeSpan MaxEdgeGap = TimeSpan.FromHours(1);

    /// <summary>Края дня проверяются у дня от стольких сделок: у живого рынка (BTCUSDT — миллионы в день) тихого часа нет.</summary>
    public const long EdgeCheckTrades = 10_000;

    /// <summary>
    /// Почему архив нельзя использовать для дозаполнения (план 4А.8); <see langword="null"/> — можно. <paramref name="span"/>
    /// — первая и последняя сделка архива: у BTCUSDT сделки идут каждую секунду, и архив дня от
    /// <see cref="EdgeCheckTrades"/> сделок, который начинается позже 01:00 или кончается раньше 23:00, — обрезанный файл,
    /// а не тихий рынок.
    /// </summary>
    public static string? ArchiveProblem(ArchiveParseStats stats, CompletenessResult result, (long First, long Last)? span = null)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(result);
        if (stats.Rows == 0 || result.ArchiveTrades == 0) return "в архиве биржи нет сделок за этот день";
        if (stats.FormatBroken)
        {
            return $"архив не разобран: не прочитано {RecorderText.Number(stats.FormatRejected)} строк из {RecorderText.Number(stats.Rows)} "
                   + $"(допустимо не больше {ArchiveParseStats.MaxFormatRejectedShare * 100:0.#} %), первая: {stats.FirstRejected}";
        }

        if (span is { } s && result.ArchiveTrades >= EdgeCheckTrades)
        {
            var dayStart = Completeness.DayStartUs(result.Day);
            var edge = MaxEdgeGap.Ticks / 10;
            if (s.First > dayStart + edge || s.Last < dayStart + 86_400_000_000L - edge)
            {
                return $"архив биржи покрывает только {Clock(s.First)}–{Clock(s.Last)} UTC — похоже, файл обрезан; дозаполнение не сделано";
            }
        }

        return null;
    }

    private static string Clock(long timeUs) => DateTime.UnixEpoch.AddTicks(timeUs * 10).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Повреждение посреди файла (не оборванный хвост, как после сбоя); <see langword="null"/> — цел.</summary>
    private static string? Damaged(string path)
    {
        var scan = SegmentReader.Scan(path);
        return scan.Problem is { } problem && !SegmentReader.IsUnfinished(problem) ? problem : null;
    }

    /// <summary>
    /// Одна сверка: сделки архива, которых нет ни в записи, ни в прежнем дозаполнении, копятся во временном файле и
    /// становятся дозаполнением, только если архив разобран (не больше 0,1 % строк в неверном формате).
    /// </summary>
    /// <param name="replace">Не <see langword="null"/> — прежнее дозаполнение испорчено: сверка идёт без него, а перед записью
    /// нового оно откладывается (действие вызывается только если новое будет записано).</param>
    private static (CompletenessResult Result, ArchiveParseStats Stats, (long First, long Last)? Span, long Filled) Reconcile(
        string dataRoot, InstrumentSpec spec, DateOnly day, string variant, DownloadedArchive archive, IReadOnlyList<MarkInterval> marks, long windowUs, bool checksummed, Action? replace, CancellationToken cancel)
    {
        var id = spec.Id;
        var stats = new ArchiveParseStats();
        using var writer = TradeFillWriter.Begin(dataRoot, id, day, variant);
        var sink = new FillSink(spec, writer, windowUs);
        CompletenessResult result;
        long first = long.MaxValue, last = long.MinValue;
        using (var file = new FileStream(archive.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        {
            var trades = TradeArchives.Read(spec, file, stats).Select(t =>
            {
                cancel.ThrowIfCancellationRequested();
                first = Math.Min(first, t.TimeUs);
                last = Math.Max(last, t.TimeUs);
                return t;
            });
            result = Completeness.Reconcile(spec, day, trades, stats, Ours(dataRoot, id, day, variant, withFill: replace is null), marks, sink.Add, windowUs, archive.Source.ToString(), archive.Check);
        }

        (long, long)? span = first <= last ? (first, last) : null;
        sink.Flush();
        if (ArchiveProblem(stats, result, checksummed ? null : span) is not null) return (result, stats, span, 0); // временный файл удалит Dispose
        cancel.ThrowIfCancellationRequested();
        replace?.Invoke();
        var commit = writer.Commit();
        return (result, stats, span, commit.Records);
    }

    /// <summary>Наши сделки дня для сверки: запись и прежнее дозаполнение одним потоком по времени.</summary>
    private static IEnumerable<OurTrade> Ours(string dataRoot, InstrumentId id, DateOnly day, string variant, bool withFill)
    {
        var recorded = TradeDay.RecordedPath(dataRoot, id, day, variant);
        var fill = TradeDay.ArchivePath(dataRoot, id, day, variant);
        var a = File.Exists(recorded) ? SegmentReader.ReadTrades(recorded) : [];
        var b = withFill && File.Exists(fill) ? SegmentReader.ReadTrades(fill) : [];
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
    /// закрывается позже, чем открылась; открытая и закрытая — одна отметка с концом). «Синхронизация» при подключении
    /// потока сделок — не пропуск (её никто не закрывает), она не берётся. Отметка без конца остаётся без конца: сверка
    /// считает, что она длится до первой нашей сделки после её начала. Не прочитались — пропуски этих часов будут
    /// «необъяснёнными», и это видно в отчёте.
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
                events.AddRange(SegmentReader.ReadEvents(path).OfType<QualityEvent>().Where(q => q.Stream == stream && q.State is not (StreamState.Normal or StreamState.Syncing)));
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                // Файл событий не читается: отметок этого дня нет.
            }
        }

        var dayStart = Completeness.DayStartUs(day);
        var dayEnd = dayStart + 86_400_000_000L;
        var list = new List<MarkInterval>();
        foreach (var group in events.GroupBy(q => (q.State, q.FromUs)))
        {
            var from = group.Key.FromUs;
            var to = group.Max(q => q.ToUs);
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

    private static void WriteReport(string reportDirectory, CompletenessResult result, CompletenessMark mark, string? note)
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
        if (note is not null) text.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Внимание: {note}.");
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

    /// <summary>Сколько последних сверенных дней показывает очередь загрузок окна «Данные».</summary>
    public const int RecentShown = 5;

    /// <summary>
    /// Последние сверки дней инструмента (по времени сверки, свежие первыми) с итогом — для очереди загрузок окна
    /// «Данные». Сверка с проблемой — тоже: она объясняет «×» в календаре.
    /// </summary>
    public IReadOnlyList<ArchiveWaitingDay> Recent(InstrumentId id)
        => [.. CompletenessLog.Latest(_dataRoot, id).Values
            .OrderByDescending(m => m.AtUtc)
            .Take(RecentShown)
            .Select(m => new ArchiveWaitingDay(m.Day, $"{Describe(m)} · сверено {Local(m.AtUtc)}"))];

    /// <summary>Строка инструмента для «Диагностики» после прохода.</summary>
    public string Status(BackfillPass pass)
    {
        ArgumentNullException.ThrowIfNull(pass);
        var parts = new List<string>();
        var latest = CompletenessLog.Latest(_dataRoot, pass.Instrument);
        var checkedDays = latest.Where(p => p.Value.Problem is null).ToList();
        if (checkedDays.Count > 0)
        {
            var (day, mark) = checkedDays.MaxBy(p => p.Key);
            parts.Add($"сверка с архивом: {day:dd.MM} — {Describe(mark)} · отчёт {Path.GetFileName(SummaryPath(_reports, day))}");
        }
        else
        {
            parts.Add("сверка с архивом: сверенных дней пока нет");
        }

        var problems = latest.Where(p => p.Value.Problem is not null).OrderByDescending(p => p.Key).ToList();
        if (problems.Count > 0)
        {
            parts.Add("ПРОБЛЕМЫ: " + string.Join("; ", problems.Take(3).Select(p => $"{p.Key:dd.MM} — {p.Value.Problem}")) + (problems.Count > 3 ? $" … (всего дней: {problems.Count})" : string.Empty));
        }

        var waiting = pass.Days.Where(d => d.Mark is null).ToList();
        if (waiting.Count > 0) parts.Add("ждут: " + string.Join("; ", waiting.Take(3).Select(d => $"{d.Day:dd.MM} — {d.Text}")) + (waiting.Count > 3 ? $" … (всего дней: {waiting.Count})" : string.Empty));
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

    private static string Local(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return local.ToString(local.Date == DateTime.Now.Date ? "HH:mm" : "dd.MM HH:mm", CultureInfo.InvariantCulture);
    }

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
