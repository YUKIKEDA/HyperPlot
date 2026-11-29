# Model of PointBudget.Decide for one plan, one panel, constant per-layer inputs, searching for a cycle of drawings.
import random, sys

F, TH, BACK = 1.56, 14.1, 0.8

def decide(L, dens, T, C, B):
    n = len(L)
    d = list(dens); was = list(dens); may = [True]*n
    # panel counts
    while True:
        raw = [i for i in range(n) if not d[i]]
        if not raw: break
        cnt = sum(L[i]['c'] for i in raw); lim = min(L[i]['th'] for i in raw)
        most = max(raw, key=lambda i: (L[i]['c'], -i))
        if cnt <= lim: break
        d[most] = True
    # tick time
    while True:
        raw = [i for i in range(n) if not d[i]]
        if not raw: break
        t = F + sum(L[i]['t'] for i in raw)
        longest = max(raw, key=lambda i: (L[i]['t'], -i))
        if t < TH: break
        d[longest] = True
    s = T + C + sum(L[i]['N'] for i in range(n) if not d[i])
    if s > B:
        raw = sorted([i for i in range(n) if not d[i]], key=lambda i: (-L[i]['N'], i))
        for i in raw:
            s -= L[i]['N']; d[i] = True
            if s <= B: break
    # qualify
    raw = [i for i in range(n) if not d[i]]
    cnt = sum(L[i]['c'] for i in raw); lim = min([L[i]['th'] for i in raw] + [10**18])
    for i in range(n):
        if d[i] and was[i] and not (cnt + L[i]['c'] < min(lim, L[i]['th']) * BACK): may[i] = False
    terms = sum(L[i]['t'] for i in raw); t4 = sum(L[i]['t4'] for i in raw)
    room = B * BACK - s
    best = None
    for i in range(n):
        if d[i] and was[i] and may[i] and L[i]['N'] < room and F + terms + L[i]['t'] < TH * BACK and F + t4 + L[i]['t4'] < TH:
            if best is None or L[i]['t'] < L[best]['t'] or (L[i]['t'] == L[best]['t'] and i < best): best = i
    if best is not None: d[best] = False
    return tuple(d)

def run(L, init, C, B, lag, rounds=60):
    n = len(L)
    dens = init; age = [lag if x else 0 for x in init]
    seen = {}
    hist = []
    for r in range(rounds):
        T = sum(L[i]['D'] * min(1.0, age[i] / lag) if lag else (L[i]['D'] if dens[i] else 0) for i in range(n))
        key = (dens, tuple(age))
        if key in seen:
            period = r - seen[key]
            if any(hist[j] != hist[-1] for j in range(seen[key], r)) or period > 1:
                return hist, period
            return None
        seen[key] = r
        new = decide(L, dens, T, C, B)
        age = [min(lag, age[i] + 1) if new[i] else 0 for i in range(n)] if lag else age
        dens = new
        hist.append(dens)
    return None

def rnd_layer(budget_only):
    if budget_only:
        return dict(c=0, th=10**12, t=0.0, t4=0.0, N=random.randint(0, 120), D=random.randint(0, 120))
    t = random.choice([0.0, random.uniform(0, 14)])
    return dict(c=random.randint(0, 100), th=random.choice([50, 100, 10**12]), t=t, t4=t * random.uniform(1, 4),
                N=random.randint(0, 120), D=random.randint(0, 120))

def conv(L, init, C, B, lag, rounds=200):
    n = len(L); dens = init; age = [lag if x else 0 for x in init]; changes = 0; flips = [0]*n; last = 0
    for r in range(rounds):
        T = sum(L[i]['D'] * min(1.0, age[i] / lag) if lag else (L[i]['D'] if dens[i] else 0) for i in range(n))
        new = decide(L, dens, T, C, B)
        if new != dens:
            changes += 1; last = r + 1
            for i in range(n):
                if new[i] != dens[i]: flips[i] += 1
        age = [min(lag, age[i] + 1) if new[i] else 0 for i in range(n)] if lag else age
        dens = new
    return changes, max(flips), last
random.seed(int(sys.argv[1]) if len(sys.argv) > 1 else 1)
tries = int(sys.argv[2]) if len(sys.argv) > 2 else 200000
found = 0
for k in range(tries):
    n = random.randint(1, 4)
    budget_only = random.random() < 0.5
    L = [rnd_layer(budget_only) for _ in range(n)]
    B = 100; C = random.randint(0, 100)
    lag = random.choice([0, 0, 1, 2, 3])
    for m in range(2 ** n):
        init = tuple(bool(m >> i & 1) for i in range(n))
        res = run(L, init, C, B, lag)
        if res:
            found += 1
            if found <= 5:
                print('CYCLE', 'lag', lag, 'C', C, L, 'init', init, 'period', res[1], res[0][-res[1]:])
            break
print('tries', tries, 'cycles', found)
worst = (0, 0, 0)
for k in range(tries // 4):
    n = random.randint(1, 8)
    L = [rnd_layer(random.random() < 0.5) for _ in range(n)]
    C = random.randint(0, 100); lag = random.choice([0, 1, 2, 3])
    init = tuple(random.random() < 0.5 for _ in range(n))
    ch, fl, last = conv(L, init, C, 100, lag)
    worst = (max(worst[0], ch), max(worst[1], fl), max(worst[2], last))
print('worst changes, flips of one layer, last changing round', worst)
