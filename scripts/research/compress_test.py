# Оценка нашего колоночного формата сделок: delta-кодирование + zstd. Только замер, не код проекта.
import sys, time, numpy as np, zstandard as zs
path = sys.argv[1]
t0=time.time()
ids=[];px=[];qty=[];ts=[];side=[]
with open(path) as f:
    next(f)
    for line in f:
        a=line.rstrip().split(',')
        ids.append(int(a[0])); px.append(round(float(a[1])*10)); qty.append(round(float(a[2])*1000)); ts.append(int(a[4])); side.append(a[5]=='true')
n=len(ids)
ids=np.array(ids,np.int64); px=np.array(px,np.int64); qty=np.array(qty,np.int64); ts=np.array(ts,np.int64); side=np.array(side,np.uint8)
def zz(x): return ((x<<1)^(x>>63)).astype(np.uint64)
def varint(arr):
    out=bytearray()
    for v in arr.tolist():
        while v>=0x80: out.append((v&0x7f)|0x80); v>>=7
        out.append(v)
    return bytes(out)
cols={'id':zz(np.diff(ids,prepend=ids[0])),'price':zz(np.diff(px,prepend=px[0])),'qty':qty.astype(np.uint64),'time':zz(np.diff(ts,prepend=ts[0])),'side':side.astype(np.uint64)}
total={}
for lvl in (3,9,19):
    c=zs.ZstdCompressor(level=lvl)
    s=0
    for k,v in cols.items():
        raw=varint(v) if k!='side' else np.packbits(side).tobytes()
        s+=len(c.compress(raw))
    total[lvl]=s
print(f"trades={n:,} parse={time.time()-t0:.1f}s")
for lvl,s in total.items(): print(f"zstd-{lvl}: {s/1e6:.1f} MB, {s/n:.2f} bytes/trade")
print(f"id gaps>1: {(np.diff(ids)>1).sum()}, non-monotonic time: {(np.diff(ts)<0).sum()}, price ticks range {px.min()}..{px.max()}, max qty lots {qty.max()}")
