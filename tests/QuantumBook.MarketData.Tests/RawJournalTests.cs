using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;
using QuantumBook.Storage.Fixtures;
using QuantumBook.Storage.RawJournal;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Сырой журнал <c>*.qraw</c> (DATABASE_DESIGN.md §3, §7): запись и чтение без потерь, день UTC на файл, обрезка
/// повреждённого хвоста при перезапуске, CRC, срок хранения, и главное — кадр из журнала даёт те же события, что
/// кадр из сокета (ADR-0004).
/// </summary>
public sealed class RawJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-journal-" + Guid.NewGuid().ToString("N"));
    private static readonly InstrumentId Id = Specs.BinancePerp.Id;
    private static readonly RawJournalOptions SmallBlocks = new() { BlockRecords = 3, FlushEvery = TimeSpan.FromMilliseconds(50), KeepDays = 100_000 };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static RawFrame Frame(long recvUs, long seq, string json, string kind = "trade", string variant = "agg", EventSource source = EventSource.Ws)
        => new(7, recvUs, seq, new StreamKey(Id, kind, variant), source, Encoding.UTF8.GetBytes(json));

    private async Task<List<RawFrame>> WriteAsync(IEnumerable<RawFrame> frames, RawJournalOptions? options = null, Action<RawJournalWriter>? more = null)
    {
        var writer = new RawJournalWriter(_root, Id, options: options ?? SmallBlocks);
        await using (writer)
        {
            foreach (var frame in frames) writer.Write(frame);
            more?.Invoke(writer);
        }

        Assert.Equal(0, writer.Status.Lost);
        Assert.Null(writer.Status.LastError);
        return [.. frames];
    }

    [Fact]
    public async Task Кадры_и_смены_связи_читаются_как_записаны()
    {
        var day = Specs.Day;
        var frames = Enumerable.Range(0, 10).Select(i => Frame(day + 10_000 + (i * 1000) - (i == 4 ? 2500 : 0), i + 1, $$"""{"i":{{i}}}""", source: i == 9 ? EventSource.Rest : EventSource.Ws)).ToList();
        var stream = new StreamKey(Id, "book", "diff");
        await WriteAsync(frames, more: w =>
        {
            w.WriteControl(ActorInput.Down(stream, day + 20_000, "network: reset"), 11);
            w.WriteControl(ActorInput.Up(stream, day + 21_000), 12);
            w.WriteControl(ActorInput.Tick(day + 22_000), 13); // такты не пишутся
        });

        var path = RawJournalFormat.FilePath(_root, Id, DateOnly.FromDateTime(DateTime.UnixEpoch.AddTicks(day * 10)));
        var scan = RawJournalReader.Scan(path);
        Assert.Null(scan.Problem);
        Assert.Equal(12, scan.Records);
        Assert.Equal(4, scan.Blocks); // по 3 записи в блоке
        Assert.Equal(Id, scan.Instrument);

        var records = RawJournalReader.Read(path).ToList();
        Assert.Equal(12, records.Count);
        for (var i = 0; i < 10; i++)
        {
            var r = records[i];
            Assert.Equal(ActorInputKind.Frame, r.Kind);
            Assert.Equal(frames[i].RecvSeq, r.RecvSeq);
            Assert.Equal(frames[i].RecvTimeUs, r.RecvTimeUs); // время может идти назад (разные потоки) — записано точно
            Assert.Equal(frames[i].Source, r.Source);
            Assert.Equal(7, r.ConnId);
            Assert.Equal(frames[i].Stream, r.Stream);
            Assert.Equal(frames[i].Bytes.ToArray(), r.Payload.ToArray());
        }

        var down = records[10].ToInput();
        Assert.Equal(ActorInputKind.StreamDown, down.Kind);
        Assert.Equal("network: reset", down.Reason);
        Assert.Equal(stream, down.Stream);
        Assert.Equal(ActorInputKind.StreamUp, records[11].ToInput().Kind);
    }

    [Fact]
    public async Task Новый_день_UTC_новый_файл()
    {
        var midnight = Specs.Day + 86_400_000_000L;
        await WriteAsync([Frame(midnight - 1, 1, "{}"), Frame(midnight, 2, "{}"), Frame(midnight + 1, 3, "{}")]);
        var files = RawJournalReader.Files(_root, Id);
        Assert.Equal(2, files.Count);
        Assert.Single(RawJournalReader.Read(files[0].Path));
        Assert.Equal(2, RawJournalReader.Read(files[1].Path).Count());
        Assert.Equal(3, RawJournalReader.ReadRange(_root, Id, midnight - 10, midnight + 10).Count());
        Assert.Equal(2, RawJournalReader.ReadRange(_root, Id, midnight, midnight + 10).Count());
    }

    [Fact]
    public async Task Повреждённый_хвост_отрезается_при_перезапуске_и_запись_продолжается()
    {
        var day = Specs.Day;
        await WriteAsync(Enumerable.Range(0, 6).Select(i => Frame(day + i, i + 1, "{}")));
        var path = RawJournalReader.Files(_root, Id).Single().Path;
        var goodLength = new FileInfo(path).Length;
        await File.AppendAllTextAsync(path, "QRB1 обрыв записи посреди блока", TestContext.Current.CancellationToken);
        var damaged = RawJournalReader.Scan(path);
        Assert.Equal(goodLength, damaged.ValidLength);
        Assert.True(damaged.DamagedTail > 0);
        Assert.NotNull(damaged.Problem);

        var writer = new RawJournalWriter(_root, Id, options: SmallBlocks);
        await using (writer)
        {
            writer.Write(Frame(day + 100, 7, "{}"));
        }

        Assert.Contains("отрезан повреждённый хвост", writer.Status.Recovered, StringComparison.Ordinal);
        var scan = RawJournalReader.Scan(path);
        Assert.Null(scan.Problem);
        Assert.Equal([1L, 2, 3, 4, 5, 6, 7], RawJournalReader.Read(path).Select(r => r.RecvSeq));
    }

    [Fact]
    public async Task CRC_ловит_порчу_и_чтение_останавливается_на_последнем_целом_блоке()
    {
        var day = Specs.Day;
        await WriteAsync(Enumerable.Range(0, 9).Select(i => Frame(day + i, i + 1, $$"""{"n":{{i}}}""")));
        var path = RawJournalReader.Files(_root, Id).Single().Path;
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        bytes[^3] ^= 0x5A; // последний блок
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        var scan = RawJournalReader.Scan(path);
        Assert.Equal("CRC блока не совпадает", scan.Problem);
        Assert.Equal(2, scan.Blocks);
        Assert.Equal(6, RawJournalReader.Read(path).Count());
    }

    [Fact]
    public void Срок_хранения_7_дней()
    {
        var dir = RawJournalFormat.Directory(_root, Id);
        Directory.CreateDirectory(dir);
        var today = new DateOnly(2026, 12, 9);
        for (var d = 0; d < 10; d++) File.WriteAllText(RawJournalFormat.FilePath(_root, Id, today.AddDays(-d)), "x");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "не журнал");

        Assert.Equal(2, RawJournalRetention.DeleteOlderThan(_root, Id, today, keepDays: 7, writing: today.AddDays(-9)));
        Assert.Equal(1, RawJournalRetention.DeleteOlderThan(_root, Id, today, keepDays: 7));
        var left = RawJournalReader.Files(_root, Id).Select(f => f.Day).ToList();
        Assert.Equal(7, left.Count);
        Assert.Equal(today.AddDays(-6), left[0]);
        Assert.True(File.Exists(Path.Combine(dir, "notes.txt")));
    }

    [Fact]
    public async Task Кадр_из_журнала_даёт_те_же_события_что_кадр_из_сокета()
    {
        // ADR-0004: один путь данных. Берём эталонные кадры декодеров, пропускаем через журнал и сравниваем результат.
        var catalog = Specs.Catalog();
        foreach (var c in DecoderGoldenTests.Cases.Where(c => c.Spec.Id == Id))
        {
            var direct = DecoderGoldenTests.ReadFrames(c);
            var root = Path.Combine(_root, c.Name);
            var writer = new RawJournalWriter(root, Id, options: SmallBlocks);
            await using (writer)
            {
                foreach (var frame in direct) writer.Write(frame);
            }

            var replayed = RawJournalReader.Files(root, Id).SelectMany(f => RawJournalReader.Read(f.Path)).Select(r => r.ToFrame()).ToList();
            Assert.Equal(direct.Count, replayed.Count);
            Assert.Equal(Decode(c, direct), Decode(c, replayed));
        }

        List<string> Decode(DecoderGoldenTests.GoldenCase c, List<RawFrame> frames)
        {
            var decoder = c.Decoder();
            var sink = new EventCollector();
            foreach (var frame in frames) decoder.Decode(frame, sink);
            return [.. sink.Events.Select(e => CanonicalJson.Serialize(e, catalog))];
        }
    }

    [Fact]
    public async Task Эталон_из_журнала_читается_тестами_декодеров_и_не_больше_лимита()
    {
        var c = DecoderGoldenTests.Cases.Single(x => x.Name == "binance-perp-aggtrade");
        var frames = DecoderGoldenTests.ReadFrames(c);
        await WriteAsync(frames);
        var records = RawJournalReader.ReadRange(_root, Id, long.MinValue / 2, long.MaxValue / 2).ToList();
        var dir = Path.Combine(_root, "fixtures");

        var export = FixtureExporter.Export(records, frames[0].Stream, Specs.BinancePerp, c.Decoder(), null, dir, "live-aggtrade");
        Assert.Equal(frames.Count, export.Frames);
        Assert.False(export.Truncated);

        // Тот же разбор, что у эталонов декодеров: ожидаемое совпадает с ручным эталоном.
        var expected = File.ReadAllLines(Path.Combine(DecoderGoldenTests.GoldenDir, c.Name + ".expected.jsonl")).Where(l => l.Length > 0);
        Assert.Equal(expected, File.ReadAllLines(Path.Combine(dir, "live-aggtrade.expected.jsonl")).Where(l => l.Length > 0));
        var reread = File.ReadAllLines(Path.Combine(dir, "live-aggtrade.input.jsonl"));
        Assert.Equal(frames.Count, reread.Length);
        Assert.Equal(Specs.BinancePerp, CanonicalJson.DeserializeInstrument(await File.ReadAllTextAsync(Path.Combine(dir, "live-aggtrade.instrument.json"), TestContext.Current.CancellationToken)));

        var small = FixtureExporter.Export(records, frames[0].Stream, Specs.BinancePerp, c.Decoder(), null, dir, "small", maxFileBytes: 600);
        Assert.True(small.Truncated);
        Assert.True(small.Frames is > 0 and < 5);
        Assert.True(new FileInfo(Path.Combine(dir, "small.input.jsonl")).Length <= 600);
        Assert.True(new FileInfo(Path.Combine(dir, "small.expected.jsonl")).Length <= 600);
    }
}
