# SPIKE (Issue #841): tables and the cost model from the csv files of "time". Usage: python fit.py 1e7.csv 1e8.csv
import csv, sys, collections
from statistics import median
dot = lambda a, b: a[0] * b[0] + a[1] * b[1]
def lstsq(A, y):
    a = sum(r[0] ** 2 for r in A); b = sum(r[0] * r[1] for r in A); d = sum(r[1] ** 2 for r in A)
    p = sum(r[0] * v for r, v in zip(A, y)); q = sum(r[1] * v for r, v in zip(A, y)); det = a * d - b * b
    return ((d * p - b * q) / det, (a * q - b * p) / det)
rows = []
for f in sys.argv[1:]:
    rows += list(csv.DictReader(l for l in open(f, encoding='utf-8-sig') if not l.startswith('#') and ',' in l))
g = collections.OrderedDict()
for r in rows:
    g.setdefault(tuple(r[k] for k in ('kind', 'series', 'rows', 'x', 'shape', 'view')), {}).setdefault((r['form'], int(r['workers'])), []).append(r)
f = lambda r, k: float(r[k])
print('| scene | form | 1 worker: wall best (spread) | M4 | count | grids | 8 workers: wall best (spread) | M4 | count | grids | other CPU % (median) |\n|' + ' --- |' * 11)
best = {}
for s, forms in g.items():
    for form in ('m4+diff', 'm4+touch', 'scan+diff'):
        line = []
        for w in (1, 8):
            rs = forms.get((form, w), [])
            if not rs: continue
            b = min(rs, key=lambda r: f(r, 'wall_ms')); best[s, form, w] = b
            line += [f"{f(b,'wall_ms'):.1f} (-{max(f(r,'wall_ms') for r in rs):.1f})", f"{f(b,'m4_ms'):.1f}", f"{f(b,'walk_ms'):.1f}", f"{f(b,'reduce_ms'):.1f}"]
        load = median([f(r, 'other_cpu_pct') for w in (1, 8) for r in forms.get((form, w), [])])
        print('|', ' '.join(s), '|', form, '|', ' | '.join(line), f'| {load:.0f} |')
W = 1920
def feat(s, what):
    S = int(s[1]); n = int(s[2]) / S * (0.1 if s[5] == 'tenth' else 1); p = min(n, 4 * W)
    return S, {'m4': [W, p], 'walk': [W, p], 'scan': [W, n]}[what]
print('\nCost model, ns a series, 1 worker, fitted (relative least squares) to the noisy line scenes only')
coef = {}
for x in ('uniform', 'stored'):
    for what, form, col in (('m4', 'm4+diff', 'm4_ms'), ('walk', 'm4+diff', 'walk_ms'), ('scan', 'scan+diff', 'walk_ms')):
        A, y = [], []
        for s in g:
            if s[0] == 'noisy' and s[4] == 'line' and s[3] == x and (s, form, 1) in best:
                S, v = feat(s, what); t = f(best[s, form, 1], col) * 1e6 / S
                A.append((v[0] / t, v[1] / t)); y.append(1)
        if len(A) >= 2:
            coef[x, what] = lstsq(A, y)
            print(x, what, 'per column %.1f ns, per point or row %.2f ns' % tuple(coef[x, what]), 'from', len(A), 'scenes')
print('\n| scene | role | M4+count 1w: measured | predicted | off | scan 1w: measured | predicted | off | 8w best form | 1w/8w |\n|' + ' --- |' * 10)
for s in g:
    if (s[3], 'm4') not in coef or (s, 'm4+diff', 1) not in best: continue
    S, v = feat(s, 'm4'); b = best[s, 'm4+diff', 1]
    m = f(b, 'm4_ms') + f(b, 'walk_ms'); p = S * (dot(coef[s[3], 'm4'], v) + dot(coef[s[3], 'walk'], v)) / 1e6
    S, v = feat(s, 'scan'); m2 = f(best[s, 'scan+diff', 1], 'walk_ms'); p2 = S * dot(coef[s[3], 'scan'], v) / 1e6
    e = min(('m4+diff', 'm4+touch', 'scan+diff'), key=lambda q: f(best[s, q, 8], 'wall_ms'))
    ratio = f(best[s, e, 1], 'wall_ms') / f(best[s, e, 8], 'wall_ms')
    print('|', ' '.join(s), '|', 'fit' if s[0] == 'noisy' and s[4] == 'line' else 'check', f'| {m:.0f} | {p:.0f} | {100*(p/m-1):+.0f} % | {m2:.0f} | {p2:.0f} | {100*(p2/m2-1):+.0f} % | {e} {f(best[s,e,8],"wall_ms"):.1f} | {ratio:.1f} |')
