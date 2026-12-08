# Контракт адаптера биржи

Адаптер — единственное место, где живут форматы и правила конкретной биржи. Он делится на две части:
**транспорт** (сеть, лимиты, переподключение; есть состояние и время) и **декодер** (сырые байты → канонические
события; чистая функция без часов и сети). Благодаря этому декодер одинаково работает для сокета, архива и
повтора из журнала (ADR-0004).

## 1. Интерфейсы (эскиз C#, имена уточняются в 2А)
```csharp
public interface IExchangeAdapter
{
    VenueId Venue { get; }
    ExchangeCapabilities Capabilities { get; }                      // строки матрицы возможностей

    // Транспорт: сеть, лимиты, Retry-After
    Task<IReadOnlyList<InstrumentSpec>> LoadInstrumentsAsync(MarketType market, CancellationToken ct);
    IAsyncEnumerable<RawFrame> StreamAsync(StreamRequest request, CancellationToken ct);  // переподключается сам
    Task<RawFrame> GetBookSnapshotAsync(InstrumentId id, int depth, CancellationToken ct);
    IAsyncEnumerable<RawFrame> BackfillTradesAsync(InstrumentId id, TradeCursor from, CancellationToken ct);
    IAsyncEnumerable<ArchiveFile> ListArchivesAsync(InstrumentId id, ArchiveKind kind, DateOnly from, DateOnly to, CancellationToken ct);

    // Чистые части
    IFrameDecoder CreateDecoder(InstrumentSpec spec, StreamKind kind);
    IBookSyncRule CreateBookSyncRule(StreamKind kind);               // правило синхронизации стакана биржи
}

public readonly record struct RawFrame(int ConnId, long RecvTimeUs, long RecvSeq, StreamKey Stream, ReadOnlyMemory<byte> Bytes);

public interface IFrameDecoder
{
    // Без исключений на «плохие» данные: ошибка разбора — событие качества с причиной.
    void Decode(in RawFrame frame, ICanonicalSink sink);
}

public interface IBookSyncRule
{
    SyncDecision OnSnapshot(in BookSnapshot snapshot);
    SyncDecision OnDelta(in BookDelta delta, in BookSyncState state);   // Apply | DropOld | Buffer | Resync(reason)
}
```

## 2. Обязанности транспорта
1. Подписки и их подтверждение; на ответ об ошибке подписки — событие качества `disconnected` с причиной.
2. Пинги по правилам биржи (Bybit — `ping` каждые 20 с; Binance — ответ на ping сервера).
3. Плановое переподключение до принудительного (Binance — до 24 ч) с перекрытием: новое соединение поднимается
   раньше закрытия старого, дубликаты отсекает актор.
4. Лимиты REST: учёт веса по заголовкам биржи; 429/418/403 — стоп до `Retry-After` (без обхода, без смены IP);
   экспоненциальная пауза при сетевых ошибках, максимум 60 с.
5. Время получения `RecvTimeUs` ставится сразу после чтения кадра из сокета.
6. Ничего не знает о стакане и барах.

## 3. Обязанности декодера
1. Разбор JSON без `double`: `JsonDocument` по байтам кадра, число берётся сырыми байтами UTF-8
   (`JsonMarshal.GetRawUtf8Value`) и сразу переводится в целые единицы (`CANONICAL_MARKET_DATA.md` §2).
   Кадр публикуется, только если разобран целиком. Выделения памяти на кадр — долг TD13 (`Utf8JsonReader`, если замер
   на ПК ADK покажет нужду; в облаке 2,8 мкс на кадр биржи — 3,3 млн изменений уровней и сделок в секунду при цели 200 тыс.).
2. Неизвестные поля игнорируются; отсутствие обязательного поля — событие качества `parse_error`, а не падение.
3. Перевод семантики биржи в канон: сторона агрессора, сторона ликвидированной позиции, единицы количества.
4. Детерминизм: одинаковый вход → одинаковый выход (проверяется тестом на эталонах).

## 4. Правила синхронизации (реализации `IBookSyncRule`)
| Правило | Биржа и поток |
|---|---|
| `BinanceFuturesDiffRule` | USDⓈ-M и COIN-M `@depth` (`pu`) |
| `BinanceSpotDiffRule` | spot `@depth` (`U ≤ id+1`) |
| `BybitDepthRule` | `orderbook.{1,50,200,1000}` (снимок в потоке, `u=1` сброс) |
| `BybitFullRule` | `orderbook.full` (снимок REST, строгий `u+1`) |
Подробно — `ORDERBOOK_ENGINE.md` §3.

## 5. Как добавить биржу
1. Строки биржи в `EXCHANGE_CAPABILITY_MATRIX.md` со ссылками на документацию.
2. Эталонные записи всех используемых потоков (минуты) и ожидаемые канонические события.
3. Декодер + правило синхронизации + тесты на эталонах и на нарушениях (дубликаты, разрывы, сброс).
4. Транспорт; проверка вживую на ПК ADK.
Остальная система не меняется. Если меняется — значит, формат биржи протёк за адаптер (ошибка архитектуры).

## 6. Критерии приёмки
- [x] Декодер каждого потока проходит эталон: «сырые байты → список событий» совпадает побайтно с ожидаемым JSON
      (2А: 13 синтетических эталонов; эталоны из настоящих записей — 2Б после Q2).
- [ ] Транспорт на 429 с `Retry-After: 30` не делает запросов 30 с (тест с подменным сервером и часами).
- [ ] Переподключение Binance по таймеру не даёт ни пропуска, ни дубликата сделок (тест на записи с перекрытием).
- [ ] Ни один тип из `QuantumBook.Exchanges` не виден в `QuantumBook.Chart` и `QuantumBook.AI` (архитектурный тест
      ссылок сборок есть с 2А; сборки Chart и AI появятся позже и попадут в него).
