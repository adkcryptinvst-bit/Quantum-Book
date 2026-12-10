using System.Collections.Immutable;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>Канал «окно ↔ запись» (ADR-0014): формат сообщений, сервер и клиент на настоящем именованном канале.</summary>
public sealed class RecorderTests
{
    private static string UniquePipe() => RecorderProtocol.PipeName("тест-" + Guid.NewGuid().ToString("N"));

    private static RecorderSnapshot Sample(int run = 60) => new()
    {
        Version = $"0.4.{run} (main)",
        Run = run,
        Exe = @"C:\Quantum Book\app\versions\build-60-main\QuantumBook.exe",
        ProcessId = 4242,
        StartedUs = 1_796_830_000_000_000,
        NowUs = 1_796_830_100_000_000,
        KeepAwake = true,
        StartWithWindows = false,
        DataRoot = @"C:\Quantum Book\data",
        LogsDirectory = @"C:\Quantum Book\logs",
        QualityWritten = 12,
        Job = "Эталоны сохранены",
        Venues =
        [
            new VenueSnapshot(
                "Binance",
                "binance:linear_perp:BTCUSDT",
                "BTCUSDT",
                "спецификация: биржа",
                new RawJournalStatus(@"C:\Quantum Book\data\raw\x.qraw", 10, 2, 2048, 0, 0, null, null, 0),
                new SessionSnapshot(
                    "биржа",
                    1,
                    1,
                    3,
                    [new ConnectionStatus("ws", "подключено", 2)],
                    5,
                    null,
                    null,
                    -1.5,
                    40.2,
                    0,
                    0,
                    new FrameSnapshot(
                        7,
                        1_796_830_100_000_000,
                        0.4,
                        0,
                        null,
                        [new StreamSnapshot("trade", "agg", StreamRole.Trades, StreamState.Normal, true, "synced", 100, 120, 9.5, 12.0, 80.0, 0, 0, 0, 1, 0, 0, 3, 1_796_830_099_000_000)],
                        [new TapeTrade(1_796_830_099_000_000, 934_215, 1_250, Aggressor.Sell, false)])),
                new MarketStoreStatus(1_200, 3, 45_000, 0, 0, 3, null, "trade-agg.qbt: отрезан хвост 7 байт")),
            new VenueSnapshot("Bybit", "bybit:linear_perp:BTCUSDT", "BTCUSDT", "загрузка спецификации инструмента…", new RawJournalStatus(null, 0, 0, 0, 0, 0, null, null, 0), null),
        ],
        Storage = new StorageSnapshot(
            new CatalogSummary(
                236_045_000,
                [new CatalogUsage(CatalogCategory.Trades, 4, 45_000), new CatalogUsage(CatalogCategory.History, 1_790, 236_000_000)],
                46,
                8,
                new DateOnly(2026, 12, 1),
                new DateOnly(2026, 12, 9),
                1,
                2,
                new DateTime(2026, 12, 9, 21, 0, 0, DateTimeKind.Utc),
                null),
            "проверка: файлов рынка 46",
            false,
            null,
            new BudgetSnapshot(
                236_045_000,
                300L << 30,
                410L << 30,
                BudgetLevel.Normal,
                false,
                false,
                [new BudgetLine("сырой журнал Binance BTCUSDT 12.11.2026", 2_400_000_000)],
                [new BudgetLine("временные tmp/x.part", 10, new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc), "файл занят")])),
    };

    [Fact]
    public async Task Сообщение_проходит_туда_и_обратно()
    {
        using var stream = new MemoryStream();
        var payload = RecorderProtocol.Serialize(new RecorderResponse { Ok = true, Snapshot = Sample() });
        await RecorderProtocol.WriteAsync(stream, payload, TestContext.Current.CancellationToken);
        await RecorderProtocol.WriteAsync(stream, RecorderProtocol.Serialize(new RecorderRequest { Op = RecorderOp.Stop }), TestContext.Current.CancellationToken);
        stream.Position = 0;

        var first = RecorderProtocol.ParseResponse((await RecorderProtocol.ReadAsync(stream, TestContext.Current.CancellationToken))!);
        Assert.NotNull(first?.Snapshot);
        Assert.Equivalent(Sample(), first.Snapshot, strict: true);
        var second = RecorderProtocol.ParseRequest((await RecorderProtocol.ReadAsync(stream, TestContext.Current.CancellationToken))!);
        Assert.Equal(RecorderOp.Stop, second?.Op);
        Assert.Null(await RecorderProtocol.ReadAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Обрыв_посреди_сообщения_и_неверная_длина_видны()
    {
        using var cut = new MemoryStream([10, 0, 0, 0, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => RecorderProtocol.ReadAsync(cut, TestContext.Current.CancellationToken));
        using var huge = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]);
        await Assert.ThrowsAsync<InvalidDataException>(() => RecorderProtocol.ReadAsync(huge, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Перечисления_в_JSON_словами_а_лишние_поля_не_мешают()
    {
        var json = System.Text.Encoding.UTF8.GetString(RecorderProtocol.Serialize(new RecorderRequest { Op = RecorderOp.CheckCompleteness, Day = "2026-12-10" }));
        Assert.Contains("\"op\":\"CheckCompleteness\"", json, StringComparison.Ordinal);

        // Новое окно может прислать поле, которого старая запись не знает (протокол растёт только добавлением полей).
        var parsed = RecorderProtocol.ParseRequest(System.Text.Encoding.UTF8.GetBytes("""{"op":"Snapshot","protocol":1,"новоеПоле":5}"""));
        Assert.Equal(RecorderOp.Snapshot, parsed?.Op);
    }

    [Fact]
    public async Task Окно_получает_снимок_по_каналу_и_видит_пропажу_записи()
    {
        var pipe = UniquePipe();
        var handler = new FakeHandler(Sample());
        var link = new RecorderLink(new RecorderClient(pipe), TimeSpan.FromSeconds(10));
        await using (link)
        {
            // Записи ещё нет: связи нет, снимка нет.
            await link.PollAsync(TestContext.Current.CancellationToken);
            Assert.False(link.Connected);
            Assert.Null(link.Latest);
            Assert.Equal(1, link.Misses);

            var server = new RecorderServer(pipe, handler);
            server.Start();
            await using (server)
            {
                await link.PollAsync(TestContext.Current.CancellationToken);
                Assert.True(link.Connected, link.Error);
                Assert.Equal(60, link.Latest?.Run);
                Assert.Equal(0, link.Misses);

                handler.Snapshot = Sample(61);
                await link.PollAsync(TestContext.Current.CancellationToken);
                Assert.Equal(61, link.Latest?.Run);

                var command = await link.CommandAsync(new RecorderRequest { Op = RecorderOp.SaveFixtures }, TestContext.Current.CancellationToken);
                Assert.True(command.Ok);
                Assert.Equal([RecorderOp.Snapshot, RecorderOp.Snapshot, RecorderOp.SaveFixtures], handler.Ops);
            }

            // Запись остановилась: окно это видит, последний снимок остаётся для показа.
            await link.PollAsync(TestContext.Current.CancellationToken);
            Assert.False(link.Connected);
            Assert.Equal(61, link.Latest?.Run);
        }
    }

    [Fact]
    public async Task Окно_переподключается_к_новой_записи()
    {
        var pipe = UniquePipe();
        var link = new RecorderLink(new RecorderClient(pipe), TimeSpan.FromSeconds(10));
        await using (link)
        {
            var first = new RecorderServer(pipe, new FakeHandler(Sample(60)));
            first.Start();
            await link.PollAsync(TestContext.Current.CancellationToken);
            Assert.Equal(60, link.Latest?.Run);
            await first.DisposeAsync();

            // «Обновить запись»: старая вышла, новая подняла канал с тем же именем.
            var second = new RecorderServer(pipe, new FakeHandler(Sample(61)));
            second.Start();
            await using (second)
            {
                await link.PollAsync(TestContext.Current.CancellationToken);
                if (!link.Connected) await link.PollAsync(TestContext.Current.CancellationToken);
                Assert.True(link.Connected, link.Error);
                Assert.Equal(61, link.Latest?.Run);
            }
        }
    }

    [Fact]
    public async Task Ошибка_обработчика_приходит_ответом_а_канал_живёт()
    {
        var pipe = UniquePipe();
        var server = new RecorderServer(pipe, new FakeHandler(Sample()) { Throw = true });
        server.Start();
        await using (server)
        {
            var client = new RecorderClient(pipe);
            await using (client)
            {
                var failed = await client.SendAsync(new RecorderRequest { Op = RecorderOp.Snapshot }, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.False(failed.Ok);
                Assert.Contains("сломался", failed.Error, StringComparison.Ordinal);
                var again = await client.SendAsync(new RecorderRequest { Op = RecorderOp.Stop }, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.False(again.Ok);
            }
        }
    }

    [Fact]
    public void Обновить_запись_можно_только_на_QuantumBook_exe_из_папки_программы()
    {
        var root = Path.Combine(Path.GetTempPath(), "qb-recorder-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "app");
        var exe = Path.Combine(app, "versions", "build-61-main", "QuantumBook.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "exe");
        var other = Path.Combine(root, "other", "QuantumBook.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "exe");
        try
        {
            Assert.Null(RecorderService.ValidateExe(exe, app));
            Assert.NotNull(RecorderService.ValidateExe(null, app));
            Assert.NotNull(RecorderService.ValidateExe("QuantumBook.exe", app));
            Assert.NotNull(RecorderService.ValidateExe(other, app));
            Assert.NotNull(RecorderService.ValidateExe(Path.Combine(app, "versions", "build-61-main", "cmd.exe"), app));
            Assert.NotNull(RecorderService.ValidateExe(Path.Combine(app, "versions", "build-62-main", "QuantumBook.exe"), app));
            Assert.NotNull(RecorderService.ValidateExe(Path.Combine(app, "..", "other", "QuantumBook.exe"), app));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Итог_проверки_хранилища_показывает_проблемы_и_не_больше_десяти()
    {
        var summary = new CatalogSummary(5L << 30, [], 46, 8, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 9), 12, 3, DateTime.UtcNow, DateTime.UtcNow);
        var problems = Enumerable.Range(1, 12).Select(i => $"binance/linear_perp/BTCUSDT/2026/12/0{i % 9 + 1}/trade-agg.qbt: CRC блока не совпадает").ToList();
        var text = StorageText.Report(new CatalogRefresh(true, 46, 46, 40, 0, problems, TimeSpan.FromSeconds(83), summary), recovered: null);

        Assert.StartsWith("Хранилище проверено полностью за 1 мин 23 с: файлов рынка 46, дней 8 (01.12.2026–09.12.2026), папка данных 5,0 ГБ", text, StringComparison.Ordinal);
        Assert.Contains("ПРОБЛЕМЫ (12):", text, StringComparison.Ordinal);
        Assert.Equal(10, text.Split('\n').Count(l => l.Contains("CRC", StringComparison.Ordinal)));
        Assert.EndsWith("… и ещё 2", text, StringComparison.Ordinal);
        Assert.Contains("Проблем нет.", StorageText.Report(new CatalogRefresh(true, 0, 0, 0, 0, [], TimeSpan.FromSeconds(0.2), summary with { FirstDay = null, LastDay = null }), null), StringComparison.Ordinal);
    }

    [Fact]
    public void Снимок_записи_старше_бюджета_читается_без_него()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(RecorderProtocol.Serialize(new RecorderResponse { Ok = true, Snapshot = Sample() }))!;
        Assert.True(json["snapshot"]!["storage"]!.AsObject().Remove("budget"));

        var parsed = RecorderProtocol.ParseResponse(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()));

        Assert.Null(parsed!.Snapshot!.Storage!.Budget);
        Assert.Equivalent(Sample().Storage!.Summary, parsed.Snapshot.Storage.Summary, strict: true);
    }

    [Fact]
    public void Удаление_по_датам_только_когда_часы_ПК_сходятся_с_биржей()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var nowUs = (now - DateTime.UnixEpoch).Ticks / 10;

        Assert.Null(MarketHost.ClockProblem(now, nowUs, [12.5, null]));
        Assert.Equal("нет замера часов биржи (нет связи)", MarketHost.ClockProblem(now, nowUs, [null, null]));
        Assert.Equal("нет замера часов биржи (нет связи)", MarketHost.ClockProblem(now, nowUs, []));

        // Часы ПК ушли вперёд после запуска записи: часы записи и смещение биржи этого не видят, а разница видна.
        Assert.Equal("часы ПК расходятся с биржей на 2 ч", MarketHost.ClockProblem(now.AddHours(2), nowUs, [0.0]));

        // Часы ПК были неверны уже при запуске записи: видно по смещению биржи.
        Assert.Equal("часы ПК расходятся с биржей на 40 ч", MarketHost.ClockProblem(now, nowUs, [-40 * 3_600_000.0]));
        Assert.Null(MarketHost.ClockProblem(now, nowUs, [-59 * 60_000.0]));
    }

    [Fact]
    public void Строки_бюджета_диска()
    {
        var budget = new BudgetSnapshot(96L << 30, 100L << 30, 15L << 30, BudgetLevel.Critical, true, false,
            [new BudgetLine("сырой журнал Binance BTCUSDT 12.11.2026", 2L << 30)],
            [new BudgetLine("стакан Bybit BTCUSDT 01.10.2026 book-diff.qbb", 1L << 30, new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc)), new BudgetLine("временные tmp/x.part", 10, null, "файл занят")]);

        var text = StorageText.Budget(budget);

        Assert.StartsWith("Бюджет: 96 из 100 ГБ (96 %) · свободно на диске 15 ГБ", text, StringComparison.Ordinal);
        Assert.Contains("Занято ≥ 95 %: удаляется самое старое из разрешённого до 90 %", text, StringComparison.Ordinal);
        Assert.Contains("МАЛО МЕСТА НА ДИСКЕ: свободно меньше 20 ГБ", text, StringComparison.Ordinal);
        Assert.Contains("Первым при нехватке места уйдёт: сырой журнал Binance BTCUSDT 12.11.2026 (2,0 ГБ)", text, StringComparison.Ordinal);
        Assert.Contains("Удалено по бюджету: стакан Bybit BTCUSDT 01.10.2026 book-diff.qbb ", text, StringComparison.Ordinal);
        Assert.Contains("временные tmp/x.part — НЕ УДАЛЁН: файл занят", text, StringComparison.Ordinal);

        var exceeded = StorageText.Budget(budget with { Exceeded = true, LowDisk = false, Next = [], Recent = [], FreeBytes = null, Error = "ошибка: журнал не читается" });
        Assert.Contains("БЮДЖЕТ ПРЕВЫШЕН", exceeded, StringComparison.Ordinal);
        Assert.Contains("свободное место на диске неизвестно", exceeded, StringComparison.Ordinal);
        Assert.Contains("При нехватке места удалять пока нечего", exceeded, StringComparison.Ordinal);
        Assert.Contains("Бюджет: ошибка: журнал не читается", exceeded, StringComparison.Ordinal);
        Assert.DoesNotContain("МАЛО МЕСТА", exceeded, StringComparison.Ordinal);

        var warning = StorageText.Budget(budget with { UsedBytes = 80L << 30, Level = BudgetLevel.Warning, LowDisk = false });
        Assert.Contains("Занято ≥ 80 %: при 95 % начнётся удаление", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Проверка_каталога_видна_в_снимке_записи_и_сбой_тоже()
    {
        var root = Path.Combine(Path.GetTempPath(), "qb-host-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(root, "data");
            await using (var host = new MarketHost(data, Path.Combine(root, "logs"), "test"))
            {
                Assert.Null(host.Storage.Summary);
                Assert.Contains("через 2 минуты", host.Storage.Status, StringComparison.Ordinal);

                // Каталог не открывается (на месте market.db — папка): строка каталога говорит об этом, задача не падает.
                var blocker = Path.Combine(data, "market.db");
                Directory.CreateDirectory(blocker);
                await Assert.ThrowsAsync<IOException>(() => host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken));
                Assert.StartsWith("проверка каталога не удалась: ", host.Storage.Status, StringComparison.Ordinal);
                Assert.False(host.Storage.Running);

                // Следующая проверка открывает каталог заново.
                Directory.Delete(blocker);
                var result = await host.RefreshCatalogAsync(full: true, progress: null, TestContext.Current.CancellationToken);
                Assert.True(result.Full);
                Assert.False(host.Storage.Running);
                Assert.NotNull(host.Storage.Summary?.FullCheckUtc);
                Assert.StartsWith("полная проверка: файлов рынка 0", host.Storage.Status, StringComparison.Ordinal);
                var budget = host.Storage.Budget;
                Assert.NotNull(budget);
                Assert.Equal((300L << 30, BudgetLevel.Normal, false, null), (budget.BudgetBytes, budget.Level, budget.Exceeded, budget.Error));
                Assert.Equal(host.Storage.Summary!.TotalBytes, budget.UsedBytes);
                Assert.Same(host.Storage, SnapshotBuilder.Build(host, new RecorderIdentity("dev", 0, "x", 1, 0), true, true, null, false).Storage);
            }

            Assert.True(File.Exists(Path.Combine(root, "data", "market.db")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Имя_канала_своё_для_пользователя()
    {
        Assert.Equal(RecorderProtocol.PipeName("ПК\\adk"), RecorderProtocol.PipeName("пк\\ADK"));
        Assert.NotEqual(RecorderProtocol.PipeName("ПК\\adk"), RecorderProtocol.PipeName("ПК\\other"));
        Assert.StartsWith("QuantumBook.Recorder.", RecorderProtocol.PipeName(), StringComparison.Ordinal);
    }

    private sealed class FakeHandler(RecorderSnapshot snapshot) : IRecorderHandler
    {
        public RecorderSnapshot Snapshot { get; set; } = snapshot;

        public bool Throw { get; init; }

        public List<RecorderOp> Ops { get; } = [];

        public RecorderResponse Handle(RecorderRequest request)
        {
            lock (Ops) Ops.Add(request.Op);
            if (Throw) throw new InvalidOperationException("обработчик сломался");
            return request.Op == RecorderOp.Snapshot
                ? new RecorderResponse { Ok = true, Snapshot = Snapshot }
                : new RecorderResponse { Ok = true, Message = "принято" };
        }
    }
}
