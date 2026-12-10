using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Recorder;

/// <summary>
/// Канал «окно ↔ запись» (ADR-0014): именованный канал Windows только для текущего пользователя. Сообщение —
/// длина (4 байта, little-endian) и JSON. Окно спрашивает, запись отвечает; запись сама ничего не шлёт.
/// Версия протокола растёт только при несовместимых изменениях: старая запись и новое окно должны понимать
/// друг друга, иначе окно предлагает «Обновить запись».
/// </summary>
public static class RecorderProtocol
{
    public const int Version = 1;
    public const int MaxMessageBytes = 16 << 20;

    /// <summary>
    /// Имя канала: своё для пользователя Windows. Сам канал создаётся с <c>PipeOptions.CurrentUserOnly</c> —
    /// другой пользователь подключиться не может.
    /// </summary>
    public static string PipeName(string? userKey = null)
    {
        userKey ??= Environment.UserDomainName + "\\" + Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userKey.ToUpperInvariant()));
        return "QuantumBook.Recorder." + Convert.ToHexString(hash, 0, 8);
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length > MaxMessageBytes) throw new InvalidDataException($"сообщение {payload.Length} байт больше предела {MaxMessageBytes}");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancel).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    /// <summary>Читает одно сообщение; <see langword="null"/> — собеседник закрыл канал.</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[4];
        if (!await ReadExactlyOrEndAsync(stream, header, cancel).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > MaxMessageBytes) throw new InvalidDataException($"неверная длина сообщения: {length}");
        var payload = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, payload, cancel).ConfigureAwait(false)) throw new EndOfStreamException("канал закрыт посреди сообщения");
        return payload;
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken cancel)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancel).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException("канал закрыт посреди сообщения");
            }

            read += n;
        }

        return true;
    }

    public static byte[] Serialize(RecorderRequest request) => JsonSerializer.SerializeToUtf8Bytes(request, RecorderJson.Default.RecorderRequest);

    public static byte[] Serialize(RecorderResponse response) => JsonSerializer.SerializeToUtf8Bytes(response, RecorderJson.Default.RecorderResponse);

    public static RecorderRequest? ParseRequest(byte[] payload) => JsonSerializer.Deserialize(payload, RecorderJson.Default.RecorderRequest);

    public static RecorderResponse? ParseResponse(byte[] payload) => JsonSerializer.Deserialize(payload, RecorderJson.Default.RecorderResponse);
}

/// <summary>Что окно просит у записи.</summary>
public enum RecorderOp
{
    /// <summary>Снимок состояния (раз в полсекунды, пока окно открыто).</summary>
    Snapshot = 1,

    /// <summary>«Сохранить эталон»: последние 30 с каждого потока в <c>data\fixtures</c>.</summary>
    SaveFixtures,

    /// <summary>«Проверить полноту» за день <see cref="RecorderRequest.Day"/> (UTC).</summary>
    CheckCompleteness,

    /// <summary>«Обновить запись»: запустить <see cref="RecorderRequest.Exe"/> в роли записи и выйти (перерыв 10–20 с).</summary>
    Restart,

    /// <summary>Остановить запись.</summary>
    Stop,

    /// <summary>«Проверить хранилище»: полная проверка каталога <c>market.db</c> (CRC всех блоков, SHA-256 закрытых дней).</summary>
    CheckStorage,

    /// <summary>Окно «Данные»: календарь дней <see cref="RecorderRequest.From"/>…<see cref="RecorderRequest.To"/> (план 4А.9).</summary>
    Calendar,

    /// <summary>Окно «Данные»: день <see cref="RecorderRequest.Day"/> инструмента <see cref="RecorderRequest.Instrument"/> подробно.</summary>
    Day,

    /// <summary>Окно «Данные»: новый бюджет диска <see cref="RecorderRequest.BudgetGb"/> — сразу, без перезапуска записи (TD32).</summary>
    SetBudget,

    /// <summary>
    /// Окно «Данные»: что удалится, если поставить бюджет <see cref="RecorderRequest.BudgetGb"/> (ничего не меняет). Окно
    /// показывает это и спрашивает подтверждение до <see cref="SetBudget"/> (план 4А.9).
    /// </summary>
    BudgetPreview,
}

public sealed record RecorderRequest
{
    public required RecorderOp Op { get; init; }
    public int Protocol { get; init; } = RecorderProtocol.Version;

    /// <summary>День для проверки полноты, <c>yyyy-MM-dd</c>.</summary>
    public string? Day { get; init; }

    /// <summary>Новая версия программы для «Обновить запись»: только <c>QuantumBook.exe</c> в папке <c>app</c>.</summary>
    public string? Exe { get; init; }

    /// <summary>Первый и последний день календаря, <c>yyyy-MM-dd</c>.</summary>
    public string? From { get; init; }

    public string? To { get; init; }

    /// <summary>Инструмент дня: <c>binance:linear_perp:BTCUSDT</c>.</summary>
    public string? Instrument { get; init; }

    /// <summary>Новый бюджет диска, ГБ.</summary>
    public int? BudgetGb { get; init; }

    /// <summary>
    /// К <see cref="RecorderOp.SetBudget"/>: по какой проверке окно показало «что удалится»
    /// (<see cref="BudgetPreview.CheckedUtc"/>). Удаляется только показанное и подтверждённое; каталог с тех пор
    /// проверен заново — бюджет не меняется, окно считает заново.
    /// </summary>
    public DateTime? ConfirmedCheckedUtc { get; init; }
}

public sealed record RecorderResponse
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public string? Message { get; init; }
    public RecorderSnapshot? Snapshot { get; init; }

    /// <summary>Календарь окна «Данные» (на запрос <see cref="RecorderOp.Calendar"/>).</summary>
    public CalendarView? Calendar { get; init; }

    /// <summary>Последние удаления по бюджету и сроку из <c>removed.jsonl</c> (на запрос <see cref="RecorderOp.Calendar"/>, TD33).</summary>
    public IReadOnlyList<RemovedFile>? Removals { get; init; }

    /// <summary>День подробно (на запрос <see cref="RecorderOp.Day"/>).</summary>
    public DayView? DayView { get; init; }

    /// <summary>Отчёт полноты инструмента за день (<c>logs\reports\completeness-…md</c>), если есть.</summary>
    public string? Report { get; init; }

    /// <summary>Что удалится с новым бюджетом (на запрос <see cref="RecorderOp.BudgetPreview"/>).</summary>
    public BudgetPreview? Preview { get; init; }

    /// <summary>Команда запустила задачу записи (ход виден в <see cref="RecorderSnapshot.Job"/>); иначе — применится позже.</summary>
    public bool? JobStarted { get; init; }

    public static RecorderResponse Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// Снимок состояния записи для окна (ADR-0010: окно видит только подготовленные данные, без форматов бирж).
/// Числа — как есть, подписи строит окно.
/// </summary>
public sealed record RecorderSnapshot
{
    public int Protocol { get; init; } = RecorderProtocol.Version;

    /// <summary>Версия программы записи, например <c>0.4.15 (main)</c>.</summary>
    public required string Version { get; init; }

    /// <summary>Номер сборки CI (0 — сборка разработчика).</summary>
    public int Run { get; init; }

    public required string Exe { get; init; }
    public int ProcessId { get; init; }
    public long StartedUs { get; init; }
    public long NowUs { get; init; }
    public bool KeepAwake { get; init; }
    public bool StartWithWindows { get; init; }
    public required string DataRoot { get; init; }
    public required string LogsDirectory { get; init; }
    public long QualityWritten { get; init; }
    public long QualityLost { get; init; }

    /// <summary>Текст текущей или последней задачи (эталоны, полнота).</summary>
    public string? Job { get; init; }

    public bool JobRunning { get; init; }
    public required IReadOnlyList<VenueSnapshot> Venues { get; init; }

    /// <summary>Каталог хранилища (<c>market.db</c>); у записи старше 4А.6 — <see langword="null"/>.</summary>
    public StorageSnapshot? Storage { get; init; }
}

/// <summary>
/// Каталог хранилища для окна: итог последней проверки (<paramref name="Summary"/>, <see langword="null"/> — проверки ещё
/// не было), что идёт или чем кончилось (<paramref name="Status"/>), что пришлось исправить в самом каталоге, бюджет
/// диска (<paramref name="Budget"/>; у записи старше 4А.7 — <see langword="null"/>).
/// </summary>
public sealed record StorageSnapshot(CatalogSummary? Summary, string? Status, bool Running, string? Recovered, BudgetSnapshot? Budget = null);

/// <summary>
/// Бюджет диска (<see cref="DiskBudget"/>): занято, бюджет, свободно на диске, уровень, превышен ли без возможности
/// удалить, что уйдёт первым при нехватке места (<paramref name="Next"/>), последние удаления (<paramref name="Recent"/>) и
/// почему что-то не сделано (<paramref name="Error"/>: ошибка, отложенное удаление, неудалённый журнал).
/// </summary>
public sealed record BudgetSnapshot(
    long UsedBytes,
    long BudgetBytes,
    long? FreeBytes,
    BudgetLevel Level,
    bool LowDisk,
    bool Exceeded,
    IReadOnlyList<BudgetLine> Next,
    IReadOnlyList<BudgetLine> Recent,
    string? Error = null);

/// <summary>Файл в строке бюджета: что, сколько, когда удалён и почему не удалён (<paramref name="Error"/>).</summary>
public sealed record BudgetLine(string What, long Bytes, DateTime? AtUtc = null, string? Error = null);

/// <summary>
/// Что сделает новый бюджет (<see cref="RecorderOp.BudgetPreview"/>), по последней проверке каталога
/// (<paramref name="CheckedUtc"/>): занято, уровень с новым бюджетом, что удалится (<paramref name="Remove"/> — первые
/// <see cref="MaxLines"/> файлов, всего <paramref name="RemoveFiles"/> на <paramref name="RemoveBytes"/> байт), не
/// останется ли бюджет превышен и почему удаление будет отложено (<paramref name="Note"/>: часы ПК, журнал).
/// </summary>
public sealed record BudgetPreview(
    long UsedBytes,
    long BudgetBytes,
    long? FreeBytes,
    BudgetLevel Level,
    bool LowDisk,
    bool Exceeded,
    IReadOnlyList<BudgetLine> Remove,
    int RemoveFiles,
    long RemoveBytes,
    DateTime? CheckedUtc,
    string? Note = null)
{
    /// <summary>Сколько файлов перечислять поимённо.</summary>
    public const int MaxLines = 40;
}

public sealed record VenueSnapshot(string Name, string Instrument, string Symbol, string? Startup, RawJournalStatus Journal, SessionSnapshot? Session, MarketStoreStatus? Store = null, string? Rebuild = null, string? Completeness = null, ArchiveDownloads? Queue = null);

/// <summary>
/// Очередь загрузок архивов инструмента для окна «Данные» (план 4А.9): что качается сейчас (<paramref name="Running"/>),
/// какие дни ждут и почему (<paramref name="Waiting"/>: архив не вышел, повтор около…, только по кнопке), почему проход
/// остановлен (<paramref name="Stopped"/>: ограничение биржи, бюджет диска), когда кончился последний проход и последние
/// сверенные дни с итогом (<paramref name="Checked"/>; у записи старше 4А.9б — <see langword="null"/>).
/// </summary>
public sealed record ArchiveDownloads(string? Running, IReadOnlyList<ArchiveWaitingDay> Waiting, string? Stopped, DateTime? PassUtc, IReadOnlyList<ArchiveWaitingDay>? Checked = null);

public sealed record ArchiveWaitingDay(DateOnly Day, string Text);

public sealed record SessionSnapshot(
    string SpecSource,
    int SpecVersion,
    int PriceDecimals,
    int QtyDecimals,
    IReadOnlyList<ConnectionStatus> Connections,
    long RestRequests,
    long? LimitedUntilUs,
    string? RestIssue,
    double? ClockOffsetMs,
    double? RoundTripMs,
    int QueueLength,
    long Overflows,
    FrameSnapshot? Frame);

public sealed record FrameSnapshot(
    long Version,
    long NowUs,
    double QueueLagMs,
    long ProcessingErrors,
    string? LastProcessingError,
    IReadOnlyList<StreamSnapshot> Streams,
    IReadOnlyList<TapeTrade> Tape);

public sealed record StreamSnapshot(
    string Kind,
    string Variant,
    StreamRole Role,
    StreamState State,
    bool Connected,
    string? Reason,
    long Frames,
    long Events,
    double FramesPerSecond,
    double? LatencyP50Ms,
    double? LatencyP99Ms,
    long Gaps,
    double GapSeconds,
    long Resyncs,
    long Duplicates,
    long Late,
    long ParseErrors,
    long Backfilled,
    long LastEventTimeUs);

/// <summary>Сделка ленты: время биржи, цена и количество в масштабе инструмента.</summary>
public sealed record TapeTrade(long TimeUs, long Price, long Qty, Aggressor Aggressor, bool Backfill);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RecorderRequest))]
[JsonSerializable(typeof(RecorderResponse))]
internal sealed partial class RecorderJson : JsonSerializerContext;
