using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;
using QuantumBook.Storage.RawJournal;

namespace QuantumBook.Storage.Fixtures;

/// <summary>Что выгружено для одного потока.</summary>
public sealed record FixtureExport(string Name, StreamKey Stream, int Frames, long InputBytes, long ExpectedBytes, bool Truncated, string? Problem);

/// <summary>
/// Эталон теста из живой записи (решение ADK Q2): кадры потока из сырого журнала → <c>{имя}.input.jsonl</c>
/// (формат эталонов декодеров), их разбор нынешним декодером → <c>{имя}.expected.jsonl</c>, спецификация →
/// <c>{имя}.instrument.json</c>. Каждый файл не больше 1 МБ: кадры берутся подряд с начала отрезка, пока помещаются.
/// </summary>
public static class FixtureExporter
{
    public const int MaxFileBytes = 1 << 20;

    private static readonly UTF8Encoding Utf8 = new(false);

    public static FixtureExport Export(
        IEnumerable<JournalRecord> records,
        StreamKey stream,
        InstrumentSpec spec,
        IFrameDecoder decoder,
        IFrameDecoder? restDecoder,
        string directory,
        string name,
        int maxFileBytes = MaxFileBytes)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(decoder);
        Directory.CreateDirectory(directory);
        var catalog = new InstrumentCatalog(spec);
        var input = new StringBuilder();
        var expected = new StringBuilder();
        long inputBytes = 0, expectedBytes = 0;
        var frames = 0;
        var truncated = false;
        string? problem = null;
        var sink = new EventCollector();
        foreach (var record in records)
        {
            if (record.Kind != ActorInputKind.Frame || record.Stream != stream) continue;
            if (!IsJson(record.Payload.Span) || record.Payload.Span.IndexOfAny((byte)'\n', (byte)'\r') >= 0)
            {
                problem = "кадр не однострочный JSON — пропущен";
                continue;
            }

            var inputLine = InputLine(record);
            sink.Clear();
            var frame = record.ToFrame();
            (record.Source == EventSource.Rest && restDecoder is not null ? restDecoder : decoder).Decode(frame, sink);
            var expectedLines = new StringBuilder();
            foreach (var e in sink.Events) expectedLines.Append(CanonicalJson.Serialize(e, catalog)).Append('\n');

            var addInput = Utf8.GetByteCount(inputLine) + 1;
            var addExpected = Utf8.GetByteCount(expectedLines.ToString());
            if (inputBytes + addInput > maxFileBytes || expectedBytes + addExpected > maxFileBytes)
            {
                truncated = true;
                break;
            }

            input.Append(inputLine).Append('\n');
            expected.Append(expectedLines);
            inputBytes += addInput;
            expectedBytes += addExpected;
            frames++;
        }

        if (frames > 0)
        {
            File.WriteAllText(Path.Combine(directory, name + ".input.jsonl"), input.ToString(), Utf8);
            File.WriteAllText(Path.Combine(directory, name + ".expected.jsonl"), expected.ToString(), Utf8);
            File.WriteAllText(Path.Combine(directory, name + ".instrument.json"), CanonicalJson.SerializeInstrument(spec), Utf8);
            File.WriteAllText(Path.Combine(directory, name + ".stream.txt"), stream.ToString(), Utf8);
        }
        else
        {
            problem ??= "в отрезке нет кадров этого потока";
        }

        return new FixtureExport(name, stream, frames, inputBytes, expectedBytes, truncated, problem);
    }

    /// <summary>Строка эталона: <c>{"recvTimeUs","recvSeq","source","frame"}</c>, кадр — байты как пришли.</summary>
    public static string InputLine(in JournalRecord record)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, SkipValidation = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("recvTimeUs", record.RecvTimeUs);
            w.WriteNumber("recvSeq", record.RecvSeq);
            w.WriteString("source", CanonicalJson.SourceName(record.Source));
            w.WritePropertyName("frame");
            w.WriteRawValue(record.Payload.Span, skipInputValidation: true);
            w.WriteEndObject();
        }

        return Utf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static bool IsJson(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = 64 });
            while (reader.Read())
            {
            }

            return payload.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
