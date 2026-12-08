using System.Collections.Immutable;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;

namespace QuantumBook.MarketData.Tests;

/// <summary>Как биржа нумерует изменения стакана.</summary>
internal enum Numbering
{
    /// <summary>Binance фьючерсы: диапазон U..u и pu = u предыдущего.</summary>
    BinanceFutures,
    /// <summary>Binance spot: диапазон U..u без pu.</summary>
    BinanceSpot,
    /// <summary>Bybit: один номер u, строго +1.</summary>
    Bybit,
}

/// <summary>
/// «Биржа в тесте»: держит эталонную книгу (бид 1000–1039, аск 1100–1139 — никогда не пересекаются) и выдаёт изменения
/// в нумерации конкретной биржи. Эталонная книга после каждого номера сохраняется для сверки.
/// </summary>
internal sealed class BookSimulator
{
    private readonly Random _rng;
    private readonly Numbering _numbering;
    private readonly InstrumentSpec _spec;
    private readonly BookKind _kind;
    private readonly SortedDictionary<long, long> _bids = [];
    private readonly SortedDictionary<long, long> _asks = [];
    private long _u;

    public BookSimulator(Random rng, Numbering numbering, InstrumentSpec spec, BookKind kind, long startU = 1_000)
    {
        _rng = rng;
        _numbering = numbering;
        _spec = spec;
        _kind = kind;
        _u = startU;
        for (var i = 0; i < 20; i++)
        {
            _bids[1000 + _rng.Next(40)] = 1 + _rng.Next(1000);
            _asks[1100 + _rng.Next(40)] = 1 + _rng.Next(1000);
        }

        States[_u] = Copy();
    }

    /// <summary>Эталонная книга после номера u: (биды от лучшего, аски от лучшего).</summary>
    public Dictionary<long, (PriceLevel[] Bids, PriceLevel[] Asks)> States { get; } = [];

    public long LastU => _u;

    private (PriceLevel[] Bids, PriceLevel[] Asks) Copy()
        => (_bids.Reverse().Select(p => new PriceLevel(p.Key, p.Value)).ToArray(), _asks.Select(p => new PriceLevel(p.Key, p.Value)).ToArray());

    public BookEvent Snapshot(long recvSeq, int? depthLimit = null)
    {
        var (bids, asks) = States[_u];
        return new BookEvent
        {
            Instrument = _spec.Id,
            Meta = new EventMeta(_u * 10, _u * 10, _u * 10 + 5, recvSeq, EventSource.Rest),
            IsSnapshot = true,
            BookKind = _kind,
            FirstUpdateId = _u,
            LastUpdateId = _u,
            DepthLimit = depthLimit,
            IsReset = _u == 1,
            Bids = [.. bids],
            Asks = [.. asks],
        };
    }

    public BookEvent NextDelta(long recvSeq)
    {
        var prev = _u;
        var first = _u + 1;
        _u = _numbering == Numbering.Bybit ? first : first + _rng.Next(0, 4);
        var bids = ImmutableArray.CreateBuilder<PriceLevel>();
        var asks = ImmutableArray.CreateBuilder<PriceLevel>();
        var changes = 1 + _rng.Next(4);
        for (var i = 0; i < changes; i++)
        {
            var isBid = _rng.Next(2) == 0;
            var price = isBid ? 1000 + _rng.Next(40) : 1100 + _rng.Next(40);
            var qty = _rng.Next(4) == 0 ? 0 : 1 + _rng.Next(1000);
            var side = isBid ? _bids : _asks;
            if (qty == 0) side.Remove(price);
            else side[price] = qty;
            (isBid ? bids : asks).Add(new PriceLevel(price, qty));
        }

        States[_u] = Copy();
        return new BookEvent
        {
            Instrument = _spec.Id,
            Meta = new EventMeta(_u * 10, _u * 10, _u * 10 + 5, recvSeq, EventSource.Ws),
            IsSnapshot = false,
            BookKind = _kind,
            FirstUpdateId = _numbering == Numbering.Bybit ? _u : first,
            LastUpdateId = _u,
            PrevUpdateId = _numbering == Numbering.BinanceFutures ? prev : null,
            Bids = bids.ToImmutable(),
            Asks = asks.ToImmutable(),
        };
    }

    /// <summary>Книга совпадает с эталоном на её номере.</summary>
    public bool Matches(BookFeed feed, out string difference)
    {
        if (!States.TryGetValue(feed.LastUpdateId, out var state))
        {
            difference = $"нет эталона для u={feed.LastUpdateId}";
            return false;
        }

        var bids = feed.Book.Bids.Levels().ToArray();
        var asks = feed.Book.Asks.Levels().ToArray();
        if (!bids.SequenceEqual(state.Bids) || !asks.SequenceEqual(state.Asks))
        {
            difference = $"u={feed.LastUpdateId}: биды {bids.Length}/{state.Bids.Length}, аски {asks.Length}/{state.Asks.Length}";
            return false;
        }

        difference = string.Empty;
        return true;
    }
}
