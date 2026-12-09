# Матрица возможностей бирж

Проверено по официальной документации 2026-12-08 (ссылки внизу). Обозначения: **✅ подтверждено** документацией,
**⚠ ограничено** (есть, но с условиями), **❌ нет** в публичном API, **❓ не подтверждено** (нужна проверка — в
`docs/OPEN_QUESTIONS.md`). Ключи API не используем (правило `CLAUDE.md`), поэтому всё, что требует ключа, — ❌ для нас.

## 1. Bybit v5 (`category`: `spot`, `linear`, `inverse`)
| Возможность | Статус | Подробности |
|---|---|---|
| Сделки live `publicTrade.{symbol}` | ✅ | поля `T, s, S (taker), v, p, L, i, BT, RPI, seq`; до 1 024 сделок в сообщении, несколько сообщений могут иметь один `seq` |
| Уникальность и порядок id сделки `i` | ❓ | документация не обещает ни уникальность, ни возрастание → ключ дедупликации `(i)` + окно по `seq`/`T` |
| Догрузка сделок REST `/v5/market/recent-trade` | ⚠ | только последние: linear/inverse до 1 000, spot до 60; нет времени и курсора — дольше короткого обрыва не догрузить |
| Архив сделок по дням | ✅ | `public.bybit.com/trading/{symbol}/` (CSV.GZ, с 2020-03-25 для BTCUSDT); ссылка из документации recent-trade |
| Стакан `orderbook.{1,50,200,1000}` | ✅ | linear/inverse/spot: 1 — 10 мс, 50 — 20 мс, 200 — 100 мс, 1000 — 200 мс; снимок, затем дельты; новый снимок — сбросить книгу; `u=1` — перезапуск сервиса |
| Непрерывность `u` в `orderbook.N` | ❓ | документация не обещает `u+1`; проверяем порядок по `u`/`seq` и периодически сверяем с REST |
| Полный стакан `orderbook.full.{symbol}` | ✅ | 200 мс, **только дельты**; снимок через REST (до 10 000 уровней на сторону); `u` растёт на 1, разрыв → пересинхронизация; глубже снимка — неизвестно |
| Снимок REST `/v5/market/orderbook` | ✅ | spot и linear/inverse до 1 000 уровней; `u` совпадает с `u` потока 1000 |
| RPI-заявки | ⚠ | не входят в `orderbook.*` и REST; отдельный поток `orderbook.rpi` (по данным Tardis — глубина 50, с 2026-08-19) ❓ |
| Ликвидации `allLiquidation.{symbol}` | ✅ | linear/inverse, раз в 500 мс, все ликвидации; `S=Buy` — ликвидирован лонг; `p` — цена банкротства |
| Funding, mark, index, OI live `tickers` | ✅ | деривативы 100 мс (снимок + дельты), `fundingRate, nextFundingTime, fundingIntervalHour, openInterest, openInterestValue, markPrice, indexPrice` |
| История OI REST `/v5/market/open-interest` | ✅ | интервалы 5min…1d, до 200 за запрос, курсор; глубина — до запуска символа |
| История funding REST | ✅ | `/v5/market/funding/history` |
| Свечи REST `/v5/market/kline` | ✅ | до 1 000 за запрос (проверено в v1) |
| История стакана (L2 за прошлые дни) | ✅ | дневные архивы (снимок + изменения): `quote-saver.bycsi.com/orderbook/linear/{S}/{дата}_{S}_ob{N}.data.zip`. Проба с ПК ADK 2026-12-09 для BTCUSDT: 2026-12-08 — только `ob200` (303 МБ), 2025-06-01 и 2024-01-01 — `ob500` (≈ 210 МБ), 2023-06-01 — `ob500` (104 МБ), 2023-01-01 — нет. Формат строк — разобрать в 4Б (по [NautilusTrader](https://nautilustrader.io/docs/latest/tutorials/backtest_orderbook_bybit/)) |
| MBO (заявки по одной) | ❌ | только агрегат по цене |

## 2. Binance
### 2.1 USDⓈ-M (`fapi`) и COIN-M (`dapi`)
| Возможность | Статус | Подробности |
|---|---|---|
| Пути WebSocket | ✅ | `wss://fstream.binance.com/public` (стакан, bookTicker), `/market` (aggTrade, markPrice, kline, forceOrder, тикеры), `/private`; старые пути отключены после 2026-04-23 |
| Сделки live | ⚠ | только `aggTrade` (агрегат исполнений одной цены и стороны), отдельного потока сделок нет |
| Поля `aggTrade` | ✅ | `a` (номер агрегата), `p`, `q`, `nq` (объём без RPI), `f`, `l`, `T`, `m` |
| Догрузка `GET /fapi/v1/aggTrades` | ⚠ | без ключа, вес 20, до 1 000, **только последние 48 часов**, окно по времени < 1 ч; по `fromId` — без окна; ADL и страховой фонд не входят |
| Архивы `data.binance.vision` | ✅ | дневные и месячные ZIP с CHECKSUM: `trades`, `aggTrades`, `klines`, `markPriceKlines`, `indexPriceKlines`, `premiumIndexKlines`, `metrics` (OI 5 мин), `bookDepth`, `fundingRate` (месячные); COIN-M ещё `liquidationSnapshot` |
| Стакан diff `<symbol>@depth[@100ms|@500ms]` | ✅ | поля `U, u, pu`, количество абсолютное |
| Синхронизация стакана | ✅ | буфер → снимок `GET /fapi/v1/depth?limit=1000` → отбросить `u < lastUpdateId` → первое: `U ≤ lastUpdateId ≤ u` → далее `pu == u` предыдущего, иначе новый снимок |
| Ликвидации `forceOrder` | ⚠ | не больше одной ликвидации в секунду на символ (снимок) → **неполные** |
| Funding, mark, index `markPrice@1s` | ✅ | на пути `/market` |
| OI | ⚠ | текущий: REST `openInterest` (опрос); история: REST `openInterestHist` **только последний месяц**, 5m…; архив `metrics` 5 мин с 2022 |
| Свечи REST `klines` | ✅ | до 1 500 за запрос (проверено в v1) |
| История стакана | ❌ | полного L2 нет; `bookDepth` — суммы глубины на ±1…5 % раз в ~30 с с 2023-01-01; `bookTicker` архив прекращён после 2024-03-30 (замер) |
| MBO | ❌ | только агрегат по цене |

### 2.2 Spot (`api`)
| Возможность | Статус | Подробности |
|---|---|---|
| Сделки live `@trade` и `@aggTrade` | ✅ | отдельные сделки есть |
| Время в микросекундах | ✅ | параметр `timeUnit=MICROSECOND` |
| Синхронизация стакана | ✅ | снимок `GET /api/v3/depth?limit=5000` (максимум 7 500 уровней на сторону); если `lastUpdateId < U` первого события — снимок заново; отбросить `u ≤ lastUpdateId`; разрыв, если `U > ` id книги + 1 |
| Ограничения соединения | ✅ | 24 ч жизни, 5 входящих сообщений в секунду, до 1 024 потоков, 300 подключений на IP за 5 мин |
| Архивы | ✅ | `trades`, `aggTrades`, `klines` |

## 3. Где MBO действительно есть (для решения ADK)
| Биржа | Поток | Условие |
|---|---|---|
| Kraken spot | WebSocket v2 `level3` — отдельные заявки (add/modify/delete), глубина 10/100/1000 | **нужен токен API** |
| Coinbase Exchange | `full` и `level3` | **нужна аутентификация** (без ключа — только `matches` и `level2_batch`) |
| **Kraken Futures** | История API `GET /api/history/v3/market/{tradeable}/orders` — события заявок (выставлена, изменена, снята; номер заявки, сторона, цена, объём) и `…/executions` — сделки с заявками мейкера и тейкера | **без ключа**; до 1 000 событий за запрос, курсор `next-continuation-token`; события заявок с 2022-03-22, сделки с 2022-03-23; виды событий OrderPlaced/Cancelled/Updated/Rejected; в пике ≈ 1 000 событий за 0,6 с; заголовков лимитов нет (проба с ПК ADK 2026-12-09) |

Вывод: на Bybit и Binance MBO нет. Живой MBO Kraken spot и Coinbase требует ключ API, что противоречит текущему
правилу (Q7). Без ключа отдельные заявки есть только в истории Kraken Futures (проверено по документации 2026-12-09) —
план этапа 4В, решение Q15. MBO по L2 **не имитируем**.

## 4. Поведение, когда актуальность стакана нельзя подтвердить
| Случай | Состояние | Что видит пользователь |
|---|---|---|
| Разрыв номеров | `gap` → `syncing` | стакан и heatmap серые, интервал пропуска |
| Нет сообщений дольше 3 × частоты потока | `stale` | метка «нет обновлений N с» |
| Bybit `orderbook.N`, где непрерывность `u` не гарантирована | `unverified` после 5 мин без сверки REST | метка «не сверено»; сверка снимком по таймеру |
| Пересечение стакана (лучший бид ≥ лучшего аска) | `gap` → `syncing` | то же |

## 5. Источники
- Bybit: [orderbook](https://bybit-exchange.github.io/docs/v5/websocket/public/orderbook),
  [full orderbook](https://bybit-exchange.github.io/docs/v5/websocket/public/full-ob),
  [trade](https://bybit-exchange.github.io/docs/v5/websocket/public/trade),
  [all liquidation](https://bybit-exchange.github.io/docs/v5/websocket/public/all-liquidation),
  [ticker](https://bybit-exchange.github.io/docs/v5/websocket/public/ticker),
  [REST orderbook](https://bybit-exchange.github.io/docs/v5/market/orderbook),
  [recent trade](https://bybit-exchange.github.io/docs/v5/market/recent-trade),
  [open interest](https://bybit-exchange.github.io/docs/v5/market/open-interest).
- Binance: [WebSocket change notice](https://developers.binance.com/docs/derivatives/usds-margined-futures/websocket-market-streams/Important-WebSocket-Change-Notice),
  [local order book USDⓈ-M](https://developers.binance.com/docs/derivatives/usds-margined-futures/websocket-market-streams/How-to-manage-a-local-order-book-correctly),
  [aggTrades REST](https://developers.binance.com/docs/derivatives/usds-margined-futures/market-data/rest-api/Compressed-Aggregate-Trades-List),
  [open interest statistics](https://developers.binance.com/docs/derivatives/usds-margined-futures/market-data/rest-api/Open-Interest-Statistics),
  [liquidation stream](https://developers.binance.com/docs/derivatives/usds-margined-futures/websocket-market-streams/Liquidation-Order-Streams),
  [spot streams](https://developers.binance.com/en/docs/products/spot/web-socket-streams),
  листинг `data.binance.vision` (S3, проверен 2026-12-08).
- MBO: [Kraken level3](https://docs.kraken.com/exchange/api-reference/spot-websocket-v2/level3),
  [Coinbase channels](https://docs.cdp.coinbase.com/exchange/websocket-feed/channels),
  [Kraken Futures public order events](https://docs.kraken.com/api-reference/market-history/get-public-order-events),
  [Kraken Futures public executions](https://docs.kraken.com/api-reference/market-history/get-public-execution-events),
  [Kraken: исторические данные](https://docs.kraken.com/exchange/guides/general/historical-data) (массовых архивов нет).
- Сторонний (не официальный): [Tardis — Bybit](https://docs.tardis.dev/historical-data-details/bybit) — даты каналов.

## 6. Критерии приёмки
- [ ] Каждая строка ✅ подтверждается эталонной записью в тестах к концу этапа 2Б.
- [ ] Каждая строка ❓ закрыта проверкой или решением ADK до этапа, где она нужна.
- [ ] Матрица перепроверяется при каждом изменении в changelog бирж (раз в месяц).
