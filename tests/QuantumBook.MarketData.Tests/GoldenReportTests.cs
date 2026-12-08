using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Determinism;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Serialization;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Отчёт по эталонам для приёмки этапа 2А: читаемая таблица «что проверяет эталон → сколько кадров и событий →
/// совпало ли с ожидаемым → хэш». Хэши записаны в <c>Golden/hashes.txt</c> на Linux; CI на Windows проверяет, что
/// хэш тот же (детерминизм между машинами, ADR-0008). Отчёт пишется в папку из <c>QB_REPORT_DIR</c>
/// (в CI — в сводку запуска), иначе в <c>reports/</c> рядом с тестами.
/// </summary>
public sealed class GoldenReportTests
{
    private sealed record Row(DecoderGoldenTests.GoldenCase Case, int Frames, IReadOnlyList<MarketEvent> Events, bool Matches, string Hash, string? RecordedHash);

    private static Dictionary<string, string> RecordedHashes()
        => File.ReadLines(Path.Combine(DecoderGoldenTests.GoldenDir, "hashes.txt"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
            .ToDictionary(p => p[0], p => p[1].Trim(), StringComparer.Ordinal);

    private static Row Evaluate(DecoderGoldenTests.GoldenCase c, IReadOnlyDictionary<string, string> recorded)
    {
        var catalog = Specs.Catalog();
        var events = DecoderGoldenTests.DecodeAll(c);
        var actual = events.Select(e => CanonicalJson.Serialize(e, catalog)).ToList();
        var expected = File.ReadAllLines(Path.Combine(DecoderGoldenTests.GoldenDir, c.Name + ".expected.jsonl")).Where(l => l.Length > 0).ToList();
        var hasher = new RunHasher();
        foreach (var e in events) hasher.Publish(e);
        return new Row(c, DecoderGoldenTests.ReadFrames(c).Count, events, actual.SequenceEqual(expected, StringComparer.Ordinal), hasher.Hex, recorded.GetValueOrDefault(c.Name));
    }

    [Fact]
    public void Отчёт_по_эталонам()
    {
        var recorded = RecordedHashes();
        var rows = DecoderGoldenTests.Cases.Select(c => Evaluate(c, recorded)).ToList();
        var report = Render(rows);

        var dir = Environment.GetEnvironmentVariable("QB_REPORT_DIR") is { Length: > 0 } d ? d : Path.Combine(AppContext.BaseDirectory, "reports");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "golden-report.md"), report, new UTF8Encoding(false));

        Assert.All(rows, r => Assert.True(r.Matches, $"{r.Case.Name}: вывод не совпал с эталоном"));
        Assert.All(rows, r => Assert.True(r.RecordedHash == r.Hash, $"{r.Case.Name}: хэш {r.Hash}, записан {r.RecordedHash ?? "—"} (Golden/hashes.txt)"));
        Assert.Equal(DecoderGoldenTests.Cases.Length, recorded.Count);
    }

    private static string Render(IReadOnlyList<Row> rows)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("## Эталоны декодеров (этап 2А)");
        sb.AppendLine();
        sb.AppendLine("Сырые кадры бирж (синтетические, по форматам из документации) проходят через декодеры и сравниваются построчно");
        sb.AppendLine("с вручную записанными каноническими событиями. Отметка качества — кадр, который декодер честно отказался");
        sb.AppendLine("публиковать (битый JSON, лишняя точность, чужой символ): ничего не округляется и не подменяется нулём.");
        sb.AppendLine();
        sb.AppendLine("| Эталон | Что проверяет | Кадров | Событий | Из них отметок качества | Совпадает с ожидаемым | Хэш совпадает с записанным |");
        sb.AppendLine("|---|---|---:|---:|---:|:---:|:---:|");
        foreach (var r in rows)
        {
            var quality = r.Events.Count(e => e is QualityEvent);
            sb.Append(inv, $"| `{r.Case.Name}` | {r.Case.About} | {r.Frames} | {r.Events.Count} | {quality} | ");
            sb.Append(r.Matches ? "✅" : "❌ расхождение").Append(" | ");
            sb.Append(r.RecordedHash == r.Hash ? "✅" : $"❌ `{r.Hash}`").AppendLine(" |");
        }

        var all = rows.SelectMany(r => r.Events).ToList();
        sb.AppendLine();
        sb.Append(inv, $"Всего: {rows.Count} эталонов, {rows.Sum(r => r.Frames)} кадров, {all.Count} событий; ");
        sb.Append(inv, $"совпали {rows.Count(r => r.Matches)} из {rows.Count}, хэши совпали {rows.Count(r => r.RecordedHash == r.Hash)} из {rows.Count}.");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("**События по типам:** " + string.Join(", ", all.GroupBy(e => CanonicalJson.TypeName(e.Kind)).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} — {g.Count()}")));
        sb.AppendLine();
        sb.AppendLine("**Отметки качества (причины):**");
        sb.AppendLine();
        foreach (var r in rows)
        {
            foreach (var q in r.Events.OfType<QualityEvent>()) sb.AppendLine(inv, $"- `{r.Case.Name}`: {q.Reason}");
        }

        return sb.ToString();
    }
}
