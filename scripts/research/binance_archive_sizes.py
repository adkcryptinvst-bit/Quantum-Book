# Замер размеров дневных архивов Binance (data.binance.vision, публичный листинг S3). Только чтение.
import re, sys, urllib.request, os
S3="https://s3-ap-northeast-1.amazonaws.com/data.binance.vision"
def q(path, marker, n=7):
    url=f"{S3}?prefix=data/{path}/&marker=data/{path}/{marker}"
    x=urllib.request.urlopen(url, timeout=30).read().decode()
    rows=re.findall(r"<Key>([^<]+\.zip)</Key>.*?<Size>(\d+)</Size>", x)
    rows=[(k.split('/')[-1], int(s)/1e6) for k,s in rows][-n:]
    sizes=[s for _,s in rows]
    print(f"{path}: " + ", ".join(f"{k.split('-',2)[-1][:-4]}={s:.1f}" for k,s in rows) + (f" | avg {sum(sizes)/len(sizes):.1f} MB" if sizes else ""))
for path, marker in [
 ("futures/um/daily/trades/BTCUSDT","BTCUSDT-trades-2026-11-30"),
 ("futures/um/daily/aggTrades/BTCUSDT","BTCUSDT-aggTrades-2026-11-30"),
 ("futures/um/daily/bookDepth/BTCUSDT","BTCUSDT-bookDepth-2026-11-30"),
 ("futures/um/daily/metrics/BTCUSDT","BTCUSDT-metrics-2026-11-30"),
 ("futures/um/daily/klines/BTCUSDT/1m","BTCUSDT-1m-2026-11-30"),
 ("spot/daily/trades/BTCUSDT","BTCUSDT-trades-2026-11-30"),
 ("spot/daily/aggTrades/BTCUSDT","BTCUSDT-aggTrades-2026-11-30"),
 ("futures/cm/daily/trades/BTCUSD_PERP","BTCUSD_PERP-trades-2026-11-30"),
 ("futures/um/daily/bookTicker/BTCUSDT","BTCUSDT-bookTicker-2024-03-25"),
 ("futures/um/monthly/trades/BTCUSDT","BTCUSDT-trades-2026-05"),
 ("futures/um/monthly/fundingRate/BTCUSDT","BTCUSDT-fundingRate-2026-05"),
]:
    try: q(path, marker)
    except Exception as e: print(path, "ERR", e)
