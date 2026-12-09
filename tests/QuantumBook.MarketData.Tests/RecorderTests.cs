using System.Collections.Immutable;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Recorder;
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
