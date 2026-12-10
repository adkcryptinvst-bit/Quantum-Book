using System.Globalization;
using System.Text;
using System.Threading.Channels;
using QuantumBook.Exchanges.Archive;
using QuantumBook.Exchanges.Live;
using QuantumBook.Exchanges.Transport;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.Fixtures;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Recorder;

/// <summary>
/// Один инструмент вживую: сырой журнал и хранилище пишутся сразу, сессия появляется, когда загружена спецификация.
/// </summary>
public sealed class MarketVenue(InstrumentId id, RawJournalWriter journal, MarketStore store)
{
    private VenueSession? _session;
    private string? _startup = "загрузка спецификации инструмента…";
    private string? _rebuild;
    private string? _completeness = "сверка с архивом биржи: первый проход через 5 минут после запуска записи";
    private InstrumentSpec? _cachedSpec;

    public InstrumentId Id { get; } = id;
    public RawJournalWriter Journal { get; } = journal;

    /// <summary>Хранилище дней: сделки, стакан с контрольными снимками, крипто-события (этап 4А).</summary>
    public MarketStore Store { get; } = store;

    public VenueSession? Session
    {
        get => Volatile.Read(ref _session);
        set => Volatile.Write(ref _session, value);
    }

    /// <summary>Что происходит до запуска сессии (или почему она не запустилась).</summary>
    public string? Startup
    {
        get => Volatile.Read(ref _startup);
        set => Volatile.Write(ref _startup, value);
    }

    /// <summary>Спецификация из кэша до запуска сессии: прежняя версия для истории версий (<see cref="SpecHistory"/>).</summary>
    public InstrumentSpec? CachedSpec
    {
        get => Volatile.Read(ref _cachedSpec);
        set => Volatile.Write(ref _cachedSpec, value);
    }

    /// <summary>Пересборка прошлых дней из журнала: что идёт или чем кончилась (<see langword="null"/> — нечего).</summary>
    public string? Rebuild
    {
        get => Volatile.Read(ref _rebuild);
        set => Volatile.Write(ref _rebuild, value);
    }

    /// <summary>Очередь загрузок архивов (план 4А.9): что качается, какие дни ждут, почему проход остановлен.</summary>
    public ArchiveDownloads? Queue
    {
        get => Volatile.Read(ref _queue);
        set => Volatile.Write(ref _queue, value);
    }

    private ArchiveDownloads? _queue;

    /// <summary>Сверка прошлых дней с архивом биржи и дозаполнение (план 4А.8): что идёт или чем кончился последний проход.</summary>
    public string? Completeness
    {
        get => Volatile.Read(ref _completeness);
        set => Volatile.Write(ref _completeness, value);
    }

    public string Name => Id.Venue switch
    {
        Venue.Binance => "Binance",
        Venue.Bybit => "Bybit",
        _ => Id.Venue.ToString(),
    };
}

/// <summary>
/// Живой сбор: Binance и Bybit BTCUSDT perpetual. Живёт в процессе записи (ADR-0014) с его запуска до остановки;
/// окно, блокировка экрана и вход на сбор не влияют. Пишет сырой журнал и журнал качества; окну отдаёт только
/// снимок состояния (<see cref="SnapshotBuilder"/>). Хранилище (сделки, стакан, события по дням) — с этапа 4А.
/// </summary>
public sealed class MarketHost : IAsyncDisposable
{
    public static readonly InstrumentId[] Instruments =
    [
        new(Venue.Binance, MarketType.LinearPerp, "BTCUSDT"),
        new(Venue.Bybit, MarketType.LinearPerp, "BTCUSDT"),
    ];

    private readonly string _dataRoot;
    private readonly string _logs;
    private readonly RecvClock _clock = new();
    private readonly RecvSequence _sequence = new();
    private readonly HttpRestTransport _rest;
    private readonly QualityLog _quality;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _starting = [];
    private readonly string _userAgent;
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private MarketCatalog? _catalog;
    private MarketCatalog? _shown; // каталог для окна «Данные»: только после законченной проверки (Volatile)
    private long _budgetBytes; // меняет окно «Данные» (SetBudget); читается через Volatile
    private readonly List<BudgetLine> _removedRecently = []; // только под _catalogGate
    private BudgetSnapshot? _budget; // только под _catalogGate
    private BudgetInputs? _budgetInputs; // что знала последняя проверка бюджета: для «что удалится» окна (Volatile)
    private readonly Lock _budgetLock = new(); // новый бюджет, расчёт «что удалится», подтверждение — вместе
    private Previewed? _previewed; // последний расчёт «что удалится» для окна (под _budgetLock)
    private BudgetGuard? _guard; // подтверждённое в окне к удалению для нового бюджета (пишется под _budgetLock, читается Volatile)
    private readonly Dictionary<(InstrumentId, DateOnly), (string Key, bool Settled)> _settled = []; // только под _catalogGate
    private Task _catalogLoop = Task.CompletedTask;
    private readonly ArchiveBackfill _backfill;
    private Task _backfillLoop = Task.CompletedTask;
    private StorageSnapshot _storage = new(null, "каталог хранилища: первая проверка через 2 минуты после запуска записи", false, null);

    /// <param name="version">Версия программы для заголовка User-Agent запросов к биржам (например <c>0.4.12</c>).</param>
    /// <param name="diskBudgetGb">Бюджет диска из настроек (ГБ); меняется с перезапуском записи.</param>
    public MarketHost(string dataRoot, string logsDirectory, string version, int diskBudgetGb = 300)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(diskBudgetGb);
        _budgetBytes = (long)diskBudgetGb << 30;
        _dataRoot = dataRoot;
        // Подтверждение нового бюджета, которое ещё не применилось до перезапуска; для другого бюджета — уже не действует.
        _guard = BudgetConfirmation.Read(dataRoot, _budgetBytes, DateTime.UtcNow);
        if (_guard is { } saved && saved.BudgetBytes != _budgetBytes)
        {
            _guard = null;
            BudgetConfirmation.Delete(dataRoot);
        }

        _logs = logsDirectory;
        _userAgent = "QuantumBook/" + version;
        _rest = new HttpRestTransport(_clock, _userAgent);
        _quality = new QualityLog(logsDirectory, dataRoot);
        // Каталог забывает файл дозаполнения, который сверка заменила новым (под тем же замком _catalogGate).
        _backfill = new ArchiveBackfill(dataRoot, Path.Combine(logsDirectory, "reports"), _catalogGate, DownloadProblem, userAgent: _userAgent, setAside: relative => (_catalog ??= MarketCatalog.Open(_dataRoot)).Forget(relative));
        Venues = [.. Instruments.Select(id => new MarketVenue(id, new RawJournalWriter(dataRoot, id), new MarketStore(dataRoot, id)))];
    }

    public IReadOnlyList<MarketVenue> Venues { get; }

    public string DataRoot => _dataRoot;

    public string LogsDirectory => _logs;

    public QualityLog Quality => _quality;

    public long NowUs => _clock.NowUs();

    /// <summary>Каталог хранилища для окна: итог последней проверки и что идёт сейчас.</summary>
    public StorageSnapshot Storage => Volatile.Read(ref _storage);

    /// <summary>Обычная проверка каталога: через 2 минуты после запуска, потом раз в 10 минут (план 4А.6).</summary>
    public static readonly TimeSpan CatalogFirstCheck = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan CatalogInterval = TimeSpan.FromMinutes(10);

    public void Start()
    {
        foreach (var venue in Venues)
        {
            _starting.Add(Task.Run(() => StartVenueAsync(venue)));
            _starting.Add(Task.Run(() => RebuildAsync(venue)));
        }

        _catalogLoop = Task.Run(CatalogAsync);
        _backfillLoop = Task.Run(BackfillAsync);
    }

    /// <summary>
    /// Сверка прошлых дней с архивами бирж и дозаполнение (<see cref="ArchiveBackfill"/>): через 5 минут после запуска,
    /// потом раз в час. Биржи по очереди — одно скачивание за раз. Сбой — видимая строка в «Диагностике».
    /// </summary>
    private async Task BackfillAsync()
    {
        var wait = ArchiveBackfill.FirstPass;
        while (true)
        {
            try
            {
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            foreach (var venue in Venues)
            {
                try
                {
                    await BackfillOnceAsync(venue, only: null, force: false, progress: null).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Уже показано строкой инструмента (BackfillOnceAsync); другая биржа сверяется дальше.
                }
            }

            wait = ArchiveBackfill.Interval;
        }
    }

    /// <summary>Последние сверенные дни для очереди окна; журнал сверок не прочитан — прежние (проход от этого не сбой).</summary>
    private IReadOnlyList<ArchiveWaitingDay>? RecentChecked(InstrumentId id, IReadOnlyList<ArchiveWaitingDay>? previous)
    {
        try
        {
            return _backfill.Recent(id);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return previous;
        }
    }

    private async Task<BackfillPass?> BackfillOnceAsync(MarketVenue venue, DateOnly? only, bool force, IProgress<string>? progress)
    {
        var spec = venue.Session?.Spec ?? InstrumentLoader.ReadCache(_dataRoot, venue.Id);
        if (spec is null)
        {
            venue.Completeness = "сверка с архивом отложена: нет спецификации инструмента";
            return null;
        }

        var previous = venue.Completeness;
        var report = new InlineProgress(message =>
        {
            venue.Completeness = "сверка с архивом: " + message;
            venue.Queue = (venue.Queue ?? new ArchiveDownloads(null, [], null, null)) with { Running = message };
            progress?.Report($"{venue.Name}: {message}");
        });
        try
        {
            var pass = await _backfill.RunAsync(spec, only, force, report, _stop.Token).ConfigureAwait(false);
            venue.Completeness = _backfill.Status(pass);
            venue.Queue = QueueAfter(venue.Queue, pass, only, DateTime.UtcNow) with { Checked = RecentChecked(pass.Instrument, venue.Queue?.Checked) };
            return pass;
        }
        catch (OperationCanceledException)
        {
            venue.Completeness = previous;
            if (venue.Queue is { } queue) venue.Queue = queue with { Running = null };
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Сбой прохода — строка в «Диагностике»; следующий проход — по расписанию.
            venue.Completeness = "сверка с архивом не удалась: " + exception.Message;
            venue.Queue = (venue.Queue ?? new ArchiveDownloads(null, [], null, null)) with { Running = null, Stopped = "проход не удался: " + exception.Message };
            throw;
        }
    }

    /// <summary>
    /// Очередь после прохода: полный проход заменяет список ждущих дней, проход одного дня («Проверить полноту») —
    /// только строку этого дня.
    /// </summary>
    internal static ArchiveDownloads QueueAfter(ArchiveDownloads? before, BackfillPass pass, DateOnly? only, DateTime utcNow)
    {
        var waiting = pass.Days.Where(d => d.Mark is null).Select(d => new ArchiveWaitingDay(d.Day, d.Text)).ToList();
        if (only is { } day && before is not null)
        {
            waiting = [.. before.Waiting.Where(w => w.Day != day).Concat(waiting).OrderByDescending(w => w.Day)];
            return before with { Running = null, Waiting = waiting, Stopped = pass.Stopped ?? before.Stopped };
        }

        return new ArchiveDownloads(null, waiting, pass.Stopped, utcNow);
    }

    /// <summary>Календарь окна «Данные» по каталогу; каталога ещё нет (первая проверка через 2 минуты) — <see langword="null"/>.</summary>
    public (CalendarView View, IReadOnlyList<RemovedFile> Removals)? Calendar(DateOnly from, DateOnly to)
    {
        if (Volatile.Read(ref _shown) is not { Rebuilding: false } catalog) return null; // собирается заново — неполон
        return (DataCalendar.Build(catalog, Instruments, from, to, DateTime.UtcNow), catalog.RecentRemovals(10));
    }

    /// <summary>День инструмента подробно и путь отчёта полноты за него (если есть).</summary>
    public (DayView View, string? Report)? Day(InstrumentId instrument, DateOnly day)
    {
        if (Volatile.Read(ref _shown) is not { Rebuilding: false } catalog) return null; // собирается заново — неполон
        var report = ArchiveBackfill.ReportPath(Path.Combine(_logs, "reports"), instrument, day);
        return (DataCalendar.Day(catalog, instrument, day, DateTime.UtcNow), File.Exists(report) ? report : null);
    }

    /// <summary>Подтверждение нового бюджета из окна, которое ещё не применила проверка каталога (для тестов).</summary>
    internal BudgetGuard? Guard => Volatile.Read(ref _guard);

    /// <summary>Бюджет диска, ГБ: с запуска — из настроек, потом — из окна «Данные» (TD32).</summary>
    public int BudgetGb => (int)(Volatile.Read(ref _budgetBytes) >> 30);

    /// <summary>Последний расчёт «что удалится»: бюджет, по какой проверке (время входных данных) и какие файлы.</summary>
    internal sealed record Previewed(long BudgetBytes, DateTime CheckedUtc, IReadOnlySet<string> Paths);

    /// <summary>
    /// Новый бюджет диска сразу, без перезапуска записи (TD32). Строка «Данные» меняется сразу. Удаление из-за нового
    /// бюджета — только того, что окно показало и ADK подтвердил: <paramref name="confirmedCheckedUtc"/> — время проверки,
    /// по которой окно считало «что удалится» (<see cref="PreviewBudget"/>); с тех пор каталог проверен заново или
    /// считали другой бюджет — бюджет не меняется, причина — в ответе. Без подтверждения (окно старой версии) из-за
    /// нового бюджета не удаляется ничего непоказанного. Подтверждение хранится на диске (<see cref="BudgetConfirmation"/>,
    /// переживает перезапуск записи) и действует, пока бюджету после проверки нужно ещё что-то удалить
    /// (<see cref="Settle"/>). Потом — обычные правила: с 95 % удаляется самое старое.
    /// </summary>
    /// <returns><see langword="null"/> — бюджет новый; иначе почему нет.</returns>
    public string? SetBudget(int gb, DateTime? confirmedCheckedUtc = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gb);
        var bytes = (long)gb << 30;
        lock (_budgetLock)
        {
            IReadOnlySet<string> allowed = new HashSet<string>(StringComparer.Ordinal);
            if (confirmedCheckedUtc is { } at)
            {
                if (_previewed is not { } previewed || previewed.BudgetBytes != bytes || previewed.CheckedUtc != at
                    || Volatile.Read(ref _budgetInputs)?.AtUtc != at)
                {
                    return "после расчёта «что удалится» каталог проверен заново или посчитан другой бюджет — нажмите «Применить» ещё раз и посмотрите, что удалится сейчас";
                }

                allowed = previewed.Paths;
            }

            var guard = new BudgetGuard(bytes, allowed, DateTime.UtcNow);
            try
            {
                BudgetConfirmation.Save(_dataRoot, guard);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return "не записано подтверждение удаления (" + exception.Message + ")";
            }

            Volatile.Write(ref _guard, guard);
            Volatile.Write(ref _budgetBytes, bytes);
        }

        UpdateStorage(s => s);
        return null;
    }

    /// <summary>
    /// Удаление по решению бюджета, пока действует подтверждение нового бюджета из окна: только подтверждённые файлы
    /// (день стакана — целиком или никак, как в <see cref="DiskBudget"/>). Бюджет плана не тот, что подтверждён (бюджет
    /// сменился посреди проверки), — не удаляется ничего. Примечание — сколько не удалено и почему.
    /// </summary>
    internal static (BudgetPlan Plan, string? Held) Guarded(BudgetPlan plan, BudgetGuard? guard)
    {
        if (guard is null || plan.Remove.Count == 0) return (plan, null);
        if (guard.BudgetBytes != plan.BudgetBytes) return (plan with { Remove = [] }, "бюджет только что изменён — удаление при следующей проверке");
        var keep = plan.Remove
            .GroupBy(r => r.Category == CatalogCategory.Book && r.Instrument is { } id && r.Day is { } day ? $"book|{id}|{day:yyyy-MM-dd}" : r.Path)
            .Where(g => g.All(r => guard.Paths.Contains(r.Path)))
            .SelectMany(g => g)
            .ToHashSet();
        var remove = plan.Remove.Where(keep.Contains).ToList();
        if (remove.Count == plan.Remove.Count) return (plan, null);
        var held = plan.Remove.Count - remove.Count;
        return (plan with { Remove = remove },
            $"новый бюджет из окна «Данные»: удаляется только показанное в окне; ещё файлов {held} ({StorageText.Gigabytes(plan.Remove.Except(remove).Sum(r => r.Bytes))} ГБ) не показаны");
    }

    /// <summary>
    /// После проверки, применившей подтверждённый бюджет: бюджету больше ничего не нужно (<paramref name="after"/> —
    /// решение по каталогу после удаления) — подтверждение снимается, дальше обычные правила. Нужно ещё — подтверждение
    /// остаётся (иначе следующая проверка удалила бы непоказанное): из-за бюджета по-прежнему удаляется только
    /// показанное, а непоказанное ждёт, пока ADK не посмотрит его в окне («Применить» ещё раз).
    /// </summary>
    internal static (bool Consume, string? Held) Settle(BudgetGuard guard, BudgetPlan after)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(after);
        if (after.Remove.Count == 0) return (true, null);
        var unshown = after.Remove.Where(r => !guard.Paths.Contains(r.Path)).ToList();
        return (false, unshown.Count == 0
            ? null // остались только показанные (файл был занят) — удалятся следующей проверкой
            : $"новый бюджет из окна «Данные»: удалено только показанное, а по правилам бюджета нужно удалить ещё файлов {unshown.Count} ({StorageText.Gigabytes(unshown.Sum(r => r.Bytes))} ГБ), которых окно не показывало — нажмите «Применить» в окне «Данные» ещё раз, чтобы посмотреть и подтвердить; до этого из-за бюджета удаляется только показанное");
    }

    /// <summary>
    /// Подтверждение применено проверкой: дальше — обычные правила. Новое подтверждение (окно успело снова) не трогаем.
    /// Файл не удалился — после перезапуска записи он снова в силе: из-за бюджета удаляется только показанное (оно уже
    /// удалено), а непоказанное — после «Применить» в окне; проверка, которой ничего не нужно, снимет его снова.
    /// </summary>
    private void ConsumeGuard(BudgetGuard guard)
    {
        lock (_budgetLock)
        {
            if (!ReferenceEquals(_guard, guard)) return;
            Volatile.Write(ref _guard, null);
            BudgetConfirmation.Delete(_dataRoot);
        }
    }

    /// <summary>
    /// Снимок хранилища меняется только здесь (проверка каталога, её ход, новый бюджет из окна — из разных потоков): без
    /// потерянных изменений, и бюджет в снимке — всегда действующий (проверка, начатая до нового бюджета, не вернёт старый).
    /// </summary>
    private void UpdateStorage(Func<StorageSnapshot, StorageSnapshot> change)
    {
        while (true)
        {
            var current = Volatile.Read(ref _storage);
            var next = change(current);
            var bytes = Volatile.Read(ref _budgetBytes);
            if (next.Budget is { } budget && budget.BudgetBytes != bytes)
            {
                next = next with { Budget = budget with { BudgetBytes = bytes, Level = DiskBudget.LevelOf(budget.UsedBytes, bytes), Exceeded = false } };
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _storage, next, current), current)) return;
        }
    }

    /// <summary>Почему сейчас не качаем архивы: бюджет диска с 95 % или на диске меньше 20 ГБ (план 4А.8).</summary>
    private string? DownloadProblem()
    {
        if (DiskBudget.FreeBytes(_dataRoot) is { } free && free < DiskBudget.LowDiskBytes)
        {
            return $"на диске свободно {StorageText.Gigabytes(free)} ГБ (меньше {DiskBudget.LowDiskBytes >> 30} ГБ)";
        }

        if (Storage.Budget is { BudgetBytes: > 0 } budget && budget.UsedBytes * 100 >= budget.BudgetBytes * DiskBudget.ActPercent)
        {
            return $"бюджет диска занят на {DiskBudget.Percent(budget.UsedBytes, budget.BudgetBytes)} % (с {DiskBudget.ActPercent} % не качаем)";
        }

        return null;
    }

    /// <summary>
    /// Каталог <c>data\market.db</c> (<see cref="MarketCatalog"/>): обычная проверка читает только новое; запись не
    /// прерывает и рыночные файлы не меняет. Сбой — видимая строка в «Диагностике», а не упавшая задача.
    /// </summary>
    private async Task CatalogAsync()
    {
        var wait = CatalogFirstCheck;
        while (true)
        {
            try
            {
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await RefreshCatalogAsync(full: false, progress: null, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Уже показано в строке каталога (RefreshCatalogAsync); следующая проверка — по расписанию.
            }

            wait = CatalogInterval;
        }
    }

    /// <summary>
    /// Проверка каталога: обычная или полная («Проверить хранилище»: CRC всех блоков, SHA-256 всех закрытых дней).
    /// Проверки идут по одной и не одновременно с переносом пересборки (открытый на чтение файл мешает его замене в
    /// Windows). Остановка записи прерывает проверку на ближайшем блоке.
    /// </summary>
    public async Task<CatalogRefresh> RefreshCatalogAsync(bool full, IProgress<string>? progress, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
        cancel = linked.Token;
        if (_catalogGate.CurrentCount == 0)
        {
            const string Waiting = "ждёт окончания пересборки из журнала или другой проверки…";
            UpdateStorage(s => s with { Status = Waiting });
            progress?.Report(Waiting);
        }

        await _catalogGate.WaitAsync(cancel).ConfigureAwait(false);
        var previousStatus = Storage.Status;
        try
        {
            UpdateStorage(s => s with { Running = true, Status = full ? "полная проверка хранилища…" : "проверка каталога…" });
            var report = new InlineProgress(message =>
            {
                UpdateStorage(s => s with { Status = message });
                progress?.Report(message);
            });
            var result = await Task.Run(() =>
            {
                foreach (var venue in Venues)
                {
                    var problem = RecordSpecHistory(venue);
                    if (problem.Length > 0) report.Report(problem.TrimStart(' ', '·'));
                }

                _catalog ??= MarketCatalog.Open(_dataRoot);
                var refresh = _catalog.Refresh(full, report, cancel);
                return (Refresh: ApplyBudget(_catalog, refresh, report, cancel), Budget: _budget);
            }, cancel).ConfigureAwait(false);
            UpdateStorage(_ => new StorageSnapshot(result.Refresh.Summary, StorageText.Result(result.Refresh), false, _catalog?.Recovered, result.Budget));
            Volatile.Write(ref _shown, _catalog);
            return result.Refresh;
        }
        catch (OperationCanceledException)
        {
            UpdateStorage(s => s with { Running = false, Status = previousStatus });
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Каталог открывается заново при следующей проверке (если он испорчен — откладывается и собирается заново).
            Volatile.Write(ref _shown, null);
            _catalog?.Dispose();
            _catalog = null;
            UpdateStorage(s => s with { Running = false, Status = (full ? "полная проверка хранилища не удалась: " : "проверка каталога не удалась: ") + exception.Message });
            throw;
        }
        finally
        {
            _catalogGate.Release();
        }
    }

    /// <summary>
    /// Бюджет диска после проверки каталога (<see cref="DiskBudget"/>, план 4А.7): с 95 % удаляет самое старое из
    /// разрешённого до 90 % и проверяет каталог ещё раз. Идёт под тем же замком, что пересборка, поэтому день журнала
    /// не исчезает посреди пересборки. Сбой решения или удаления не ломает проверку каталога: он виден строкой в
    /// «Диагностике»; сбой повторной проверки каталога выходит наружу, как у обычной проверки.
    /// </summary>
    private CatalogRefresh ApplyBudget(MarketCatalog catalog, CatalogRefresh refresh, IProgress<string> report, CancellationToken cancel)
    {
        BudgetRun? run = null;
        BudgetPlan plan;
        string? note = null;
        BudgetGuard? applying = null; // подтверждение нового бюджета, которое эта проверка применила
        try
        {
            var now = DateTime.UtcNow;
            (plan, note) = PlanBudget(catalog, refresh, now);
            // Подтверждение — после бюджета плана: SetBudget пишет его раньше бюджета, поэтому новый бюджет без своего
            // подтверждения здесь не встретится (а старый бюджет с новым подтверждением не удалит ничего).
            var guard = Volatile.Read(ref _guard);
            var (allowed, held) = Guarded(plan, guard);
            var mismatch = guard is not null && guard.BudgetBytes != plan.BudgetBytes;
            if (mismatch && held is not null) note = Join(note, held);
            var clock = plan.Remove.Count > 0 ? ClockProblem(now, _clock.NowUs(), Venues.Select(v => v.Session?.Status.ClockOffsetMs)) : null;
            if (clock is not null)
            {
                note = Join(note, "удаление отложено: " + clock); // подтверждение нового бюджета ждёт вместе с удалением
            }
            else if (allowed.Remove.Count > 0)
            {
                report.Report($"бюджет диска: занято {DiskBudget.Percent(allowed.UsedBytes, allowed.BudgetBytes)} % — удаляю самое старое ({allowed.Remove.Count} файлов, {StorageText.Gigabytes(allowed.UsedBytes - allowed.UsedAfter)} ГБ)…");
                run = DiskBudget.Apply(_dataRoot, _logs, allowed, now, cancel);
                foreach (var item in run.Removed) Remember(new BudgetLine(DiskBudget.Describe(item), item.Bytes, now));
                foreach (var kept in run.Kept) Remember(new BudgetLine(DiskBudget.Describe(kept.Item), kept.Item.Bytes, now, kept.Error));
            }

            if (guard is not null && !mismatch && clock is null && run is not { Cancelled: true }) applying = guard;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            var budgetBytes = Volatile.Read(ref _budgetBytes);
            _budget = (_budget ?? new BudgetSnapshot(refresh.Summary.TotalBytes, budgetBytes, null, DiskBudget.LevelOf(refresh.Summary.TotalBytes, budgetBytes), false, false, [], []))
                with { Error = "ошибка: " + exception.Message, Recent = [.. _removedRecently] };
            return refresh;
        }

        cancel.ThrowIfCancellationRequested();
        var settled = true; // знаем, что бюджет попросит после этой проверки
        if (run is { Removed.Count: > 0 })
        {
            refresh = catalog.Refresh(full: false, report, cancel); // сбой — как у обычной проверки: каталог откроется заново
            try
            {
                (plan, note) = PlanBudget(catalog, refresh, DateTime.UtcNow);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                // Занятое — уже после удаления; что уйдёт следующим, станет видно при следующей проверке.
                var used = refresh.Summary.TotalBytes;
                var budgetBytes = Volatile.Read(ref _budgetBytes);
                plan = new BudgetPlan(used, budgetBytes, DiskBudget.FreeBytes(_dataRoot), DiskBudget.LevelOf(used, budgetBytes), false, [], []);
                note = "ошибка: " + exception.Message;
                settled = false;
            }
        }

        if (applying is not null && settled)
        {
            var (consume, held) = Settle(applying, plan);
            if (consume) ConsumeGuard(applying);
            if (held is not null) note = Join(note, held);
        }

        _budget = Budget(plan, note);
        return refresh;
    }

    private static string? Join(string? first, string second) => first is null ? second : first + "; " + second;

    /// <summary>Допустимое расхождение часов ПК с биржей для удаления по датам.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromHours(1);

    /// <summary>
    /// Можно ли верить «сегодня» по часам ПК (<paramref name="utcNow"/>), чтобы удалять по датам. Время биржи = часы
    /// записи (<paramref name="recvNowUs"/>: часы ПК при запуске записи + секундомер) + смещение биржи из замеров
    /// (<paramref name="offsetsMs"/>, плюс — часы ПК отстают). Часы ПК могли сдвинуться и до запуска записи (видно по
    /// смещению), и после (видно по разнице с часами записи). Нет ни одного замера — нельзя. <see langword="null"/> — можно.
    /// </summary>
    internal static string? ClockProblem(DateTime utcNow, long recvNowUs, IEnumerable<double?> offsetsMs)
    {
        var wallUs = (utcNow - DateTime.UnixEpoch).Ticks / 10;
        var skews = offsetsMs.Where(o => o is not null).Select(o => Math.Abs(wallUs - (recvNowUs + (long)(o!.Value * 1000)))).ToList();
        if (skews.Count == 0) return "нет замера часов биржи (нет связи)";
        var worst = skews.Max();
        return worst > ClockTolerance.Ticks / 10
            ? "часы ПК расходятся с биржей на " + (worst / 3_600_000_000d).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " ч"
            : null;
    }

    /// <summary>
    /// Решение бюджета по каталогу. Сырой журнал удаляется только за дни, которые хранилище уже содержит целиком
    /// (<see cref="JournalRebuild.Settled"/>); не удалось узнать — журнал в этот раз не удаляется вовсе (причина — во
    /// втором значении). Папка данных — корень диска: временные файлы не трогаются.
    /// </summary>
    private (BudgetPlan Plan, string? Note) PlanBudget(MarketCatalog catalog, CatalogRefresh refresh, DateTime now)
    {
        var files = catalog.Files();
        var today = DateOnly.FromDateTime(now);
        HashSet<(InstrumentId Instrument, DateOnly Day)>? done = [];
        string? note = null;
        try
        {
            foreach (var id in files.Where(f => f.Kind == CatalogKind.Journal).Select(f => f.Instrument).Distinct())
            {
                if (File.Exists(RebuildMarks.PathOf(_dataRoot, id) + ".bad"))
                {
                    note = Join(note, $"сырой журнал {id.Venue} {id.Symbol} не удаляется: отметки пересборки были испорчены (rebuild.json.bad); если пересборка прошла без проблем, этот файл можно удалить");
                    continue;
                }

                foreach (var day in JournalRebuild.Settled(_dataRoot, id, today, _settled)) done.Add((id, day));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            done = null;
            note = "сырой журнал в этот раз не удаляется: не прочитаны отметки пересборки (" + exception.Message + ")";
        }

        var loose = DiskBudget.IsDriveRoot(_dataRoot) ? [] : refresh.Loose ?? [];
        Volatile.Write(ref _budgetInputs, new BudgetInputs(files, loose, refresh.Summary.TotalBytes, done, note, now));
        return (DiskBudget.Plan(files, loose, refresh.Summary.TotalBytes, Volatile.Read(ref _budgetBytes), DiskBudget.FreeBytes(_dataRoot), now, done), note);
    }

    /// <summary>Файлы каталога, временные файлы, занятое и дни журнала, которые можно удалить, — на время проверки.</summary>
    internal sealed record BudgetInputs(
        IReadOnlyList<CatalogFile> Files,
        IReadOnlyList<CatalogLoose> Loose,
        long UsedBytes,
        IReadOnlySet<(InstrumentId Instrument, DateOnly Day)>? JournalDone,
        string? Note,
        DateTime AtUtc);

    /// <summary>
    /// Что удалится с бюджетом <paramref name="gb"/> ГБ (окно «Данные» спрашивает подтверждение до <see cref="SetBudget"/>):
    /// то же решение <see cref="DiskBudget.Plan"/>, что примет следующая проверка, по файлам последней проверки каталога.
    /// Ничего не меняет. Проверки бюджета ещё не было — <see langword="null"/>.
    /// </summary>
    public BudgetPreview? PreviewBudget(int gb)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gb);
        if (Volatile.Read(ref _budgetInputs) is not { } inputs) return null;
        var now = DateTime.UtcNow;
        var bytes = (long)gb << 30;
        var plan = DiskBudget.Plan(inputs.Files, inputs.Loose, inputs.UsedBytes, bytes, DiskBudget.FreeBytes(_dataRoot), now, inputs.JournalDone);
        lock (_budgetLock) _previewed = new Previewed(bytes, inputs.AtUtc, plan.Remove.Select(r => r.Path).ToHashSet(StringComparer.Ordinal));
        return Preview(inputs, plan, ClockProblem(now, _clock.NowUs(), Venues.Select(v => v.Session?.Status.ClockOffsetMs)));
    }

    /// <summary>Решение бюджета для окна: что удалится, сколько, не останется ли превышен, почему отложится.</summary>
    internal static BudgetPreview Preview(BudgetInputs inputs, long budgetBytes, long? freeBytes, DateTime utcNow, string? clockProblem)
        => Preview(inputs, DiskBudget.Plan(inputs.Files, inputs.Loose, inputs.UsedBytes, budgetBytes, freeBytes, utcNow, inputs.JournalDone), clockProblem);

    private static BudgetPreview Preview(BudgetInputs inputs, BudgetPlan plan, string? clockProblem)
    {
        var note = inputs.Note;
        if (plan.Remove.Count > 0 && clockProblem is not null) note = Join(note, "удаление будет отложено: " + clockProblem);
        return new BudgetPreview(
            plan.UsedBytes,
            plan.BudgetBytes,
            plan.FreeBytes,
            plan.Level,
            plan.LowDisk,
            plan.Exceeded,
            [.. plan.Remove.Take(BudgetPreview.MaxLines).Select(item => new BudgetLine(DiskBudget.Describe(item), item.Bytes))],
            plan.Remove.Count,
            plan.UsedBytes - plan.UsedAfter,
            inputs.AtUtc,
            note);
    }

    private const int RecentShown = 5;

    private void Remember(BudgetLine line)
    {
        _removedRecently.Insert(0, line);
        if (_removedRecently.Count > RecentShown) _removedRecently.RemoveRange(RecentShown, _removedRecently.Count - RecentShown);
    }

    private BudgetSnapshot Budget(BudgetPlan plan, string? note) => new(
        plan.UsedBytes,
        plan.BudgetBytes,
        plan.FreeBytes,
        plan.Level,
        plan.LowDisk,
        plan.Exceeded,
        [.. plan.Next.Select(item => new BudgetLine(DiskBudget.Describe(item), item.Bytes))],
        [.. _removedRecently],
        note);

    /// <summary>
    /// Через минуту после запуска (живые соединения уже подняты) и дальше раз в час — пересборка прошлых дней, которых
    /// нет в хранилище, из сырого журнала (<see cref="JournalRebuild"/>). Идёт в фоне; запись не прерывает. Так и день,
    /// отложенный из-за свежих файлов, и день перехода, ставший вчерашним, пересоберутся без перезапуска.
    /// </summary>
    private async Task RebuildAsync(MarketVenue venue)
    {
        var wait = TimeSpan.FromMinutes(1);
        while (true)
        {
            try
            {
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await RebuildOnceAsync(venue).ConfigureAwait(false);
            wait = TimeSpan.FromHours(1);
        }
    }

    private async Task RebuildOnceAsync(MarketVenue venue)
    {
        try
        {
            var now = DateTime.UtcNow;
            var plan = JournalRebuild.Plan(_dataRoot, venue.Id, DateOnly.FromDateTime(now), now);
            if (plan.Count == 0)
            {
                JournalRebuild.CleanTemp(_dataRoot, venue.Id);
                return;
            }

            var spec = venue.Session?.Spec ?? InstrumentLoader.ReadCache(_dataRoot, venue.Id);
            if (spec is null)
            {
                venue.Rebuild = "пересборка из журнала отложена: нет спецификации инструмента";
                return;
            }

            var days = string.Join(", ", plan.Select(p => p.Day.ToString("dd.MM", CultureInfo.InvariantCulture) + (p.BeforeRecvUs is null ? string.Empty : " (часть)")));
            var previous = venue.Rebuild;
            venue.Rebuild = $"пересборка из журнала: {days} (ждёт проверки каталога)…";
            RebuildResult result;
            await _catalogGate.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                // План заново под замком: пока ждали, бюджет диска мог удалить дни журнала, а проверка каталога — закончиться.
                now = DateTime.UtcNow;
                plan = JournalRebuild.Plan(_dataRoot, venue.Id, DateOnly.FromDateTime(now), now);
                if (plan.Count == 0)
                {
                    venue.Rebuild = previous;
                    JournalRebuild.CleanTemp(_dataRoot, venue.Id);
                    return;
                }

                days = string.Join(", ", plan.Select(p => p.Day.ToString("dd.MM", CultureInfo.InvariantCulture) + (p.BeforeRecvUs is null ? string.Empty : " (часть)")));
                venue.Rebuild = $"пересборка из журнала: {days}…";
                result = await Task.Run(() => JournalRebuild.RebuildAsync(_dataRoot, spec, plan, venue.Store, new InlineProgress(m => venue.Rebuild = m), _stop.Token)).ConfigureAwait(false);
            }
            finally
            {
                _catalogGate.Release();
            }

            venue.Rebuild = (result.Problems.Count > 0 ? "пересборка из журнала: " : "пересобрано из журнала: ")
                            + $"{days}, записей журнала {result.Records.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))}, сессий {result.Sessions}"
                            + (result.Problems.Count > 0 ? " · ПРОБЛЕМЫ: " + string.Join("; ", result.Problems) : string.Empty)
                            + (result.Notes.Count > 0 ? " · " + string.Join("; ", result.Notes) : string.Empty)
                            + (File.Exists(RebuildMarks.PathOf(_dataRoot, venue.Id) + ".bad") ? " · отметки пересборки были испорчены и отложены (rebuild.json.bad), план построен по файлам дней" : string.Empty);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Любой сбой пересборки — видимая строка в «Диагностике», а не упавшая задача: остановка записи
            // дожидается всех задач и должна дописать журнал и хранилище.
            venue.Rebuild = "пересборка из журнала не удалась: " + exception.Message;
        }
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>
    /// История версий спецификации (<see cref="SpecHistory"/>): прежняя из кэша и текущая версия сессии. Повторяется при
    /// каждой проверке каталога (дописывается только новое), так что сбой записи истории не теряет версию. Пусто —
    /// записано; иначе — что не вышло (запись рынка идёт дальше).
    /// </summary>
    private string RecordSpecHistory(MarketVenue venue)
    {
        try
        {
            if (venue.CachedSpec is { } cached) SpecHistory.Append(_dataRoot, cached);
            if (venue.Session?.Spec is { } current) SpecHistory.Append(_dataRoot, current);
            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $" · история версий спецификации {venue.Id.Symbol} не записана: {exception.Message}";
        }
    }

    private async Task StartVenueAsync(MarketVenue venue)
    {
        var context = new LiveContext
        {
            Clock = _clock,
            Sequence = _sequence,
            Sockets = new ClientWebSocketFactory(),
            Rest = _rest,
            Journal = venue.Journal,
        };
        try
        {
            // Прежняя версия — в историю до загрузки справочника: загрузка может заменить кэш новой версией.
            venue.CachedSpec = InstrumentLoader.ReadCache(_dataRoot, venue.Id);
            _ = RecordSpecHistory(venue); // сбой виден ниже: вторая попытка вернёт ту же причину

            // Простой записи до этого запуска — отметками в файлах дня (TD27), раньше первой записи нового запуска.
            var downtime = BeginLiveSession(venue);
            var session = await VenueSession.StartAsync(
                venue.Id,
                context,
                new MarketSessionOptions { DataRoot = _dataRoot, Actor = new InstrumentActorOptions { BookListeners = venue.Store } },
                new FanOutSink(_quality, venue.Store),
                message => venue.Startup = message,
                _stop.Token).ConfigureAwait(false);
            venue.Session = session;
            venue.Startup = $"спецификация: {session.SpecSource}" + RecordSpecHistory(venue) + downtime;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is NotSupportedException or IOException or UnauthorizedAccessException)
        {
            venue.Startup = "не запущен: " + exception.Message;
        }
    }

    /// <summary>
    /// Начало живой записи в хранилище (<see cref="MarketStore.BeginLiveSession"/>): отметки простоя всех потоков
    /// инструмента. Потоки — из спецификации в кэше; её нет (первый запуск) — данных до этого тоже нет. Сбой не мешает
    /// записи: он виден в строке запуска.
    /// </summary>
    private string BeginLiveSession(MarketVenue venue)
    {
        try
        {
            IReadOnlyCollection<StreamKey> streams = venue.CachedSpec is { } spec ? [.. LiveFeeds.For(spec).Select(f => f.Binding.Key)] : [];
            if (venue.Store.BeginLiveSession(streams, _clock.NowUs()) is not { } start) return string.Empty;
            var at = DateTime.UnixEpoch.AddTicks(start.LastUs * 10).ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
            return start.Crashed
                ? $" · прошлый запуск записи оборвался, простой с {at} UTC отмечен"
                : $" · простой записи с {at} UTC отмечен";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return " · простой записи не отмечен: " + exception.Message;
        }
    }

    /// <summary>«Сохранить эталон»: последние <paramref name="seconds"/> секунд каждого потока — в <c>data\fixtures\{время}</c>.</summary>
    public async Task<(string Directory, IReadOnlyList<FixtureExport> Files)> SaveFixturesAsync(int seconds = 30)
    {
        var now = _clock.NowUs();
        var stamp = DateTime.UnixEpoch.AddTicks(now * 10).ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
        var directory = Path.Combine(_dataRoot, "fixtures", stamp);
        // Журнал пишет блок раз в секунду: подождём, чтобы последние кадры попали на диск.
        await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var files = new List<FixtureExport>();
            foreach (var venue in Venues)
            {
                if (venue.Session is not { } session) continue;
                var from = now - (seconds * 1_000_000L);
                foreach (var feed in LiveFeeds.For(session.Spec))
                {
                    var name = $"{CanonicalNames.Of(venue.Id.Venue)}-{CanonicalNames.Of(venue.Id.Market)}-{feed.Binding.Key.Kind}-{feed.Binding.Key.Variant}";
                    var records = RawJournalReader.ReadRange(_dataRoot, venue.Id, from, now + 2_000_000);
                    files.Add(FixtureExporter.Export(records, feed.Binding.Key, session.Spec, feed.Binding.Decoder, feed.Binding.RestDecoder, directory, name));
                }
            }

            return (directory, (IReadOnlyList<FixtureExport>)files);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// «Проверить полноту за вчера»: сверка дня с архивом и дозаполнение по каждой бирже заново, даже если день уже
    /// сверен (<see cref="ArchiveBackfill.RunAsync"/> с <c>force</c>).
    /// </summary>
    public async Task<IReadOnlyList<(MarketVenue Venue, BackfillPass? Pass, string? Problem)>> CheckCompletenessAsync(DateOnly day, IProgress<string>? progress)
    {
        var results = new List<(MarketVenue, BackfillPass?, string?)>();
        foreach (var venue in Venues)
        {
            try
            {
                var pass = await BackfillOnceAsync(venue, day, force: true, progress).ConfigureAwait(false);
                results.Add((venue, pass, pass is null ? venue.Completeness : null));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                results.Add((venue, null, exception.Message));
            }
        }

        return results;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_starting).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        foreach (var venue in Venues)
        {
            if (venue.Session is { } session) await session.DisposeAsync().ConfigureAwait(false);
            await venue.Journal.DisposeAsync().ConfigureAwait(false);
            await venue.Store.DisposeAsync().ConfigureAwait(false);
        }

        await _quality.DisposeAsync().ConfigureAwait(false);

        // Каталог и сверка с архивом — после того, как журнал и хранилище дописаны: они видят отмену на ближайшем блоке
        // или сделке, но ждать их перед сбросом рыночных данных нельзя (окно остановки — 10 с).
        try
        {
            await Task.WhenAll(_catalogLoop, _backfillLoop).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
        }

        if (await _catalogGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
        {
            Volatile.Write(ref _shown, null);
            _catalog?.Dispose();
            _catalog = null;
            _catalogGate.Release();
        }

        _backfill.Dispose();
        _rest.Dispose();
        _stop.Dispose();
    }
}

/// <summary>
/// Журнал качества <c>logs\quality-yyyyMMdd.jsonl</c>: каждая отметка качества (пропуск, пересинхронизация,
/// устаревание, обрыв) одной строкой канонического JSON. Пишет отдельный поток; актор только кладёт в очередь.
/// </summary>
public sealed class QualityLog : ICanonicalSink, IInstrumentCatalog, IAsyncDisposable
{
    private readonly string _directory;
    private readonly string _dataRoot;
    private static readonly UTF8Encoding NoBom = new(false);
    private readonly Dictionary<(InstrumentId, int), InstrumentSpec> _specs = [];
    private readonly Channel<QualityEvent> _queue = Channel.CreateBounded<QualityEvent>(new BoundedChannelOptions(10_000) { SingleReader = true });
    private readonly Task _loop;
    private long _written;
    private long _lost;

    public QualityLog(string directory, string dataRoot)
    {
        _directory = directory;
        _dataRoot = dataRoot;
        _loop = Task.Run(RunAsync);
    }

    public long Written => Interlocked.Read(ref _written);

    public long Lost => Interlocked.Read(ref _lost);

    public void Publish(MarketEvent marketEvent)
    {
        if (marketEvent is QualityEvent quality && !_queue.Writer.TryWrite(quality)) Interlocked.Increment(ref _lost);
    }

    private async Task RunAsync()
    {
        await foreach (var e in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var day = DateTime.UnixEpoch.AddTicks(e.Meta.RecvTimeUs * 10).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var line = CanonicalJson.Serialize(e, this) + "\n";
                await File.AppendAllTextAsync(Path.Combine(_directory, $"quality-{day}.jsonl"), line, NoBom).ConfigureAwait(false);
                Interlocked.Increment(ref _written);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or KeyNotFoundException)
            {
                Interlocked.Increment(ref _lost);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }

    /// <summary>Спецификация для записи: из кэша инструмента (сессия пишет его до запуска потоков).</summary>
    public InstrumentSpec Resolve(InstrumentId id, int specVersion)
    {
        if (_specs.TryGetValue((id, specVersion), out var spec)) return spec;
        spec = InstrumentLoader.ReadCache(_dataRoot, id);
        if (spec is null || spec.SpecVersion != specVersion) throw new KeyNotFoundException($"нет спецификации {id} версии {specVersion}");
        _specs[(id, specVersion)] = spec;
        return spec;
    }
}
