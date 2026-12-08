using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.Pipeline;

/// <summary>
/// Сырой кадр биржи, как он пришёл: из сокета, REST, архива или сырого журнала при повторе (ADR-0004).
/// <see cref="RecvTimeUs"/> ставит транспорт сразу после чтения; <see cref="RecvSeq"/> — сквозной номер получения.
/// </summary>
public readonly record struct RawFrame(int ConnId, long RecvTimeUs, long RecvSeq, StreamKey Stream, EventSource Source, ReadOnlyMemory<byte> Bytes);

/// <summary>
/// Декодер потока биржи: сырые байты → канонические события. Чистая функция: без часов, сети и состояния между кадрами,
/// одинаковый вход даёт одинаковый выход. Плохие данные не бросают исключение, а дают отметку качества с причиной.
/// </summary>
public interface IFrameDecoder
{
    void Decode(in RawFrame frame, ICanonicalSink sink);
}
