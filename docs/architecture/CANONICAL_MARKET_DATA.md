# Каноническая модель рыночных данных

Единый формат событий для всех бирж и рынков. Всё после декодера биржи (стакан, бары, индикаторы, хранилище,
повтор, UI, AI) работает только с этими типами. Машинная форма — JSON Schema в `schemas/` (для эталонов, экспорта
и тестов); в памяти и на диске — те же поля в двоичном виде.

## 1. Идентификаторы
| Поле | Формат | Пример |
|---|---|---|
| `venue` | `bybit` \| `binance` (расширяется) | `bybit` |
| `market` | `spot` \| `linear_perp` \| `linear_future` \| `inverse_perp` \| `inverse_future` | `linear_perp` |
| `symbol` | символ биржи как есть | `BTCUSDT`, `BTCUSD_PERP` |
| `instrumentId` | `venue:market:symbol` | `binance:inverse_perp:BTCUSD_PERP` |
| `specVersion` | целое, растёт при смене шага цены/лота/множителя | `1` |
| `streamKey` | `instrumentId/kind/variant` | `bybit:linear_perp:BTCUSDT/book/full` |

Соответствие рынков: Bybit `category=spot|linear|inverse`, Binance `api` (spot), `fapi` (USDⓈ-M), `dapi` (COIN-M).
USDT- и USDC-маржинальные бессрочные — `linear_perp`; COIN-M (инверсные) — `inverse_perp` / `inverse_future`.

## 2. Числа (ADR-0002)
- **Цена** — `long PriceUnits` в фиксированном десятичном масштабе инструмента: `price = units × 10^-priceDecimals`.
  `priceDecimals` фиксируется при первом знакомстве с инструментом (число знаков шага цены). Шаг цены хранится как
  `tickUnits` в тех же единицах. Если биржа меняет шаг (например, 0,1 → 0,5), меняется только `tickUnits`, а уже
  записанные числа остаются верными. Если биржа вводит **более мелкий** шаг — новая `specVersion` с новым масштабом,
  чтение старых сегментов умножает на `10^k` (детерминированно).
- **Количество** — `long QtyUnits` в масштабе `qtyDecimals` по шагу лота.
- **Строки биржи разбираются сразу в целые** без `double`/`decimal`. Строка, не ложащаяся на масштаб
  (лишние ненулевые знаки), или экспонента (`1e-3`) — ошибка разбора, событие с флагом `parse_error` уходит в журнал
  качества, а не округляется.
- **Низкочастотные величины** (funding rate, OI, mark/index, премия) — `decimal` (точный десятичный тип .NET):
  их мало, точность важнее скорости.
- **Денежный объём** (notional) — вычисляется: linear — `price × qty`; inverse — `qty(контракты) × contractSize`
  в валюте котировки, количество в базовой валюте — `notional / price`. Суммы в расчётах — `Int128`.
- `double` — только для экранной геометрии и итоговых отображаемых значений (VWAP, σ), никогда для накоплений.

## 3. Спецификация инструмента (`InstrumentSpec`)
`instrumentId, specVersion, validFromUs, baseAsset, quoteAsset, settleAsset, market, contractType (perpetual|dated|spot),
priceDecimals, tickUnits, qtyDecimals, lotUnits, minQtyUnits, quantityUnit (base|contracts|quote), contractSize (decimal, для inverse и контрактов),
deliveryTimeUs? , fundingIntervalHours?, status (trading|halted|delisted), sourceRaw (хэш ответа биржи)`.
Источник: Bybit `GET /v5/market/instruments-info`, Binance `exchangeInfo` (`/api/v3`, `/fapi/v1`, `/dapi/v1`).
Спецификация перечитывается при каждом запуске; изменение шага или множителя создаёт новую версию и событие качества.

## 4. Время
| Поле | Тип | Смысл |
|---|---|---|
| `eventTimeUs` | long, мкс UTC | время события на бирже: сделка (`T`), изменение стакана (`cts` Bybit / `T` Binance), funding и т. п. |
| `publishTimeUs` | long?, мкс UTC | время отправки биржей (`ts` Bybit, `E` Binance) |
| `recvTimeUs` | long, мкс UTC | время получения ПК: системные часы, привязанные к монотонному счётчику на старте процесса |
| `recvSeq` | long | сквозной номер получения в сессии записи (полный порядок захвата) |

Биржи дают миллисекунды (Binance spot — микросекунды по запросу `timeUnit=MICROSECOND`); храним всё в мкс.
Снимок REST Binance spot времени биржи не содержит: там `eventTimeUs = recvTimeUs`, а `publishTimeUs` нет.

**Exchange timestamp и local receive timestamp никогда не смешиваются**: бары — по `eventTimeUs`, задержки — `recvTimeUs − publishTimeUs`.

## 5. События
Общие поля всех событий: `type, instrumentId, specVersion, eventTimeUs, publishTimeUs?, recvTimeUs, recvSeq, source, flags`.
`source`: `ws` | `rest` | `archive` | `replay` | `derived`. `flags` — набор из §7.

### 5.1 Сделка (`trade`)
| Поле | Тип | Примечание |
|---|---|---|
| `tradeId` | string | Bybit `i` (строка, формат биржей не гарантирован); Binance aggTrade — номер `a`; Binance spot trade — `t` |
| `venueSeq` | long? | Bybit `seq` (cross sequence); Binance — номер агрегата `a` |
| `price`, `qty` | PriceUnits, QtyUnits | |
| `aggressor` | `buy` \| `sell` \| `unknown` | Bybit `S`; Binance `m=true` → продавец-агрессор (`sell`) |
| `isAggregate` | bool | Binance aggTrade = `true`, Bybit = `false` |
| `firstTradeId`, `lastTradeId` | long? | Binance `f`, `l` (справочно, **не** для контроля непрерывности, см. `DATA_QUALITY.md`) |
| `normalQty` | QtyUnits? | Binance `nq` — объём без сделок с RPI-заявками |
| флаги | `block`, `rpi`, `liquidation?` | Bybit `BT`, `RPI` |

### 5.2 Изменение стакана (`book_delta`) и снимок (`book_snapshot`)
| Поле | Тип | Примечание |
|---|---|---|
| `bookKind` | `depth_1` … `depth_1000`, `full`, `rpi` | Bybit `orderbook.N` / `orderbook.full` / `orderbook.rpi`; Binance `diff` |
| `firstUpdateId`, `lastUpdateId` | long | Binance `U`, `u`; Bybit `u` (оба поля = `u`) |
| `prevUpdateId` | long? | Binance USDⓈ-M/COIN-M `pu` |
| `crossSeq` | long? | Bybit `seq` |
| `bids`, `asks` | массив `[PriceUnits, QtyUnits]` | количество **абсолютное**, 0 — удалить уровень |
| `isReset` | bool | Bybit `u = 1` (перезапуск сервиса биржи) |
| `depthLimit` | int? | для снимка: сколько уровней на сторону запрошено/получено |

### 5.3 Funding и опорные цены (`funding`, `reference_price`)
`funding`: `rate (decimal), nextFundingTimeUs, intervalHours?, predicted (bool)`.
`reference_price`: `markPrice?, indexPrice?, lastPrice? (decimal)`.
Источник: Bybit `tickers` (100 мс, дельты), Binance `markPrice@1s` и REST.

### 5.4 Open Interest (`open_interest`)
`openInterest (decimal, в единицах инструмента), openInterestValue (decimal, в валюте котировки)?, granularity`
(`tick` — из потока тикеров Bybit; `poll` — опрос REST; `bucket_5m` — история 5 мин).

### 5.5 Ликвидация (`liquidation`)
`liquidatedSide (long|short)`, `price (PriceUnits)`, `qty (QtyUnits)`, `priceKind (bankruptcy|average|order)`,
`completeness (full|sampled)`. Bybit `allLiquidation`: `S=Buy` — ликвидирован **лонг**, цена банкротства, `full`.
Binance `forceOrder`: сторона заявки ликвидации (`SELL` закрывает лонг), не больше одного события в секунду на
символ → `sampled`.

### 5.6 Свеча (`candle`)
`interval (5m|15m|1h|4h|1d|1w|…), openTimeUs, open, high, low, close (PriceUnits), volume (QtyUnits), quoteVolume (decimal)?,
takerBuyVolume (QtyUnits)?, tradeCount?, isClosed, origin (exchange|built)`. Неделя начинается в понедельник 00:00 UTC.

### 5.7 Отметка качества (`quality`)
`streamKey, state (normal|syncing|gap|stale|disconnected|unverified), fromUs, toUs?, reason, recovered (bool)`.
Подробно — `DATA_QUALITY.md`.

## 6. Дубликаты, пропуски, порядок, переподключения
| Ситуация | Правило |
|---|---|
| Повтор сделки | ключ `(instrumentId, tradeId)`; проверка в окне по `venueSeq`/времени (ограниченная память, урок v1) |
| Повтор изменения стакана | `lastUpdateId ≤` уже применённого → отбросить |
| Разрыв в стакане | по правилу биржи (`ORDERBOOK_ENGINE.md`) → пересинхронизация + интервал `gap` |
| Разрыв в сделках | Binance: разрыв номера агрегата `a`; Bybit: см. `DATA_QUALITY.md` → догрузка или интервал `gap` |
| Нарушенный порядок | события одного соединения приходят по порядку; событие «из прошлого» с новым ключом применяется к своему бару и порождает `bar_revised` |
| Переподключение | новый снимок стакана; сделки за время обрыва — догрузка REST (Binance до 48 ч по `fromId`; Bybit — только последние 1000) или дневной архив на следующий день |
| Разные правила бирж | живут только в декодере и правиле синхронизации биржи; дальше всё одинаково |

## 7. Флаги
`backfill` (догружено), `archive` (из архива), `estimated` (оценка по L2, «≈»), `incomplete` (поток неполный по
природе, например Binance forceOrder), `late` (пришло после закрытия бара), `rpi`, `block`, `parse_error`, `gap_before`.

## 8. JSON Schema
| Файл | Тип |
|---|---|
| `schemas/common.schema.json` | общие определения (идентификаторы, десятичные строки, время, флаги) |
| `schemas/instrument.schema.json` | спецификация инструмента |
| `schemas/trade.schema.json` | сделка |
| `schemas/book.schema.json` | изменение и снимок стакана |
| `schemas/funding.schema.json` | funding и опорные цены |
| `schemas/open-interest.schema.json` | OI |
| `schemas/liquidation.schema.json` | ликвидация |
| `schemas/candle.schema.json` | свеча |
| `schemas/quality.schema.json` | отметка качества |

В JSON цены и количества записываются **десятичными строками** (`"67412.5"`) — это читаемо и точно; при чтении
они проходят тот же разбор в целые. Примеры в `schemas/examples/` проверены валидатором (2026-12-08).

## 9. Критерии приёмки (этап 2А)
- [x] Каждый пример из `schemas/examples/` проходит схему и разбирается в типы C# без потерь (тест туда-обратно).
- [x] Разбор чисел: таблица граничных строк (`"0.1"`, `"67412.50"`, `"0"`, `"1e-3"`, `"-0"`, лишние знаки) даёт точный
      результат или явную ошибку.
- [ ] Для каждой биржи и каждого типа события есть эталон декодирования из реальной записи.
      (2А: синтетические эталоны по документации для всех 13 потоков; из реальной записи — 2Б после Q2.)
- [x] Смена шага цены не меняет уже записанные значения (тест на двух версиях спецификации).
