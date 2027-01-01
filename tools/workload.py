#!/usr/bin/env python3
"""Bounded, synthetic v2 workload. Only targets a disposable local Master we start."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
import http.client
import http.cookiejar
import json
import math
import os
from pathlib import Path
import re
import sqlite3
import struct
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request


def report(seq):
    # Fixed MessagePack array matching lm_core::Report. No local machine data.
    def number(n):
        return b'\xce' + struct.pack('>I', n)

    return b''.join((b'\xdc\x00\x13', b'\x02\x01', number(seq), b'\xa5Linux\xa3CPU\x04',
                     b'\xca' + struct.pack('>f', 32.0), number(8192), number(2048), b'\x00\x00',
                     b'\x91\x93\xa1/\x64\x32', number(seq * 100), number(seq * 10),
                     number(500 + seq), b'\x90\xc0\xc0\xa5bench'))


@contextmanager
def fixture(directory, nodes):
    exe = directory / ('lightning-master.exe' if os.name == 'nt' else 'lightning-master')
    env = {k: v for k, v in os.environ.items() if not k.startswith('LM_')}
    with tempfile.TemporaryDirectory(prefix='lm-workload-') as tmp:
        db = Path(tmp) / 'workload.db'
        key = subprocess.check_output([exe, 'keygen'], cwd=tmp, timeout=10, env=env, text=True).strip()
        cfg = dict(env, LM_LISTEN='127.0.0.1:0', LM_DB=str(db), LM_ADMIN_KEY=key, LM_LOCAL_HTTP='1')
        with subprocess.Popen([exe], cwd=tmp, env=cfg, stdout=subprocess.PIPE, text=True) as proc:
            try:
                line = proc.stdout.readline().strip()
                match = re.fullmatch(r'Lightning Monitor (\S+) http://127\.0\.0\.1:(\d+)', line)
                if not match:
                    raise RuntimeError('Expected local master')
                version, port = match.groups()
                client = urllib.request.build_opener(urllib.request.ProxyHandler({}),
                    urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

                def form(path, **values):
                    body = urllib.parse.urlencode(values).encode()
                    with client.open('http://127.0.0.1:' + port + path, body, timeout=10) as response:
                        return response.read().decode()

                page = form('/login', secret=key)
                csrf = re.search(r'name="csrf" value="([a-f0-9]{64})"', page)[1]
                tokens = []
                for i in range(nodes):
                    page = form('/admin/save', id=0, csrf=csrf, name=f'local-{i:04d}', region='lab',
                                remark='not-public', vendor='', monthly_cents=0, currency='CNY',
                                expires='', quota_gib=0, reset_day=1, cpu_limit=90, public='on')
                    tokens.append(re.search(r'<code id="key">([a-f0-9]{64})</code>', page)[1])
                yield version, int(port), tokens, db, proc
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=8)
                    except subprocess.TimeoutExpired:
                        proc.kill()


def measure(port, clients, path, count, tokens=None, seq=0):
    packet = report(seq) if tokens else None

    def lane(start):
        times = []
        with closing(http.client.HTTPConnection('127.0.0.1', port, timeout=10)) as conn:
            for i in range(start, count, clients):
                before = time.perf_counter_ns()
                if tokens:
                    conn.request('POST', path, packet, {'Content-Type': 'application/msgpack',
                                                        'Authorization': 'Bearer ' + tokens[i]})
                else:
                    conn.request('GET', path)
                with conn.getresponse() as response:
                    data = response.read()
                    if response.status != (204 if tokens else 200) or (not tokens and not data):
                        raise RuntimeError(f'{path}: bad response HTTP {response.status}')
                times.append((time.perf_counter_ns() - before) / 1e6)
        return times

    with ThreadPoolExecutor(max_workers=clients) as pool:
        start = time.perf_counter()
        groups = list(pool.map(lane, range(clients)))
        seconds = time.perf_counter() - start
    return seconds, [n for group in groups for n in group]


def stats(batches):
    samples = sorted(v for _, times in batches for v in times)
    return dict(completed=len(samples), rps=round(len(samples) / sum(s for s, _ in batches), 1),
                **{f'p{p}_ms': round(samples[math.ceil(len(samples)*p/100)-1], 3) for p in (50, 95, 99)})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bin_dir', type=Path)
    parser.add_argument('--nodes', type=int, default=256)
    parser.add_argument('--clients', type=int, default=8)
    parser.add_argument('--rounds', type=int, default=3)
    parser.add_argument('--reads', type=int, default=160, help='per read endpoint')
    a = parser.parse_args()
    if not (1 <= a.clients <= 16 and a.clients <= a.nodes <= 1024 and
            1 <= a.rounds <= 10 and a.clients <= a.reads <= 1000):
        parser.error('clients 1..16, nodes clients..1024, rounds 1..10, reads clients..1000')
    with fixture(a.bin_dir.resolve(), a.nodes) as (version, port, tokens, db, _):
        results = {}
        path = '/api/v2/report'
        batches = []
        # One baseline report per node. Exclude setup, pacing and warm-ups from rates.
        for seq in range(1, a.rounds + 2):
            if seq > 1:
                time.sleep(0.32)
            batch = measure(port, a.clients, path, a.nodes, tokens, seq)
            if seq > 1:
                batches.append(batch)
        results[path] = stats(batches)
        with closing(sqlite3.connect(db)) as conn:
            totals = conn.execute('SELECT count(DISTINCT node),sum(samples),sum(rx),sum(tx) FROM metrics').fetchone()
            expected = (a.nodes, a.nodes*(a.rounds+1), a.nodes*a.rounds*100, a.nodes*a.rounds*10)
            if totals != expected or conn.execute('PRAGMA quick_check').fetchone() != ('ok',):
                raise RuntimeError('Heartbeat totals or SQLite check failed')
        for path in ('/api/v2/nodes', '/node/1', '/api/v2/nodes/1/history?days=1', '/'):
            measure(port, 1, path, 4)
            results[path] = stats([measure(port, a.clients, path, a.reads)])
        print(json.dumps(dict(version=version, nodes=a.nodes, clients=a.clients, rounds=a.rounds,
                              samples=totals[1], results=results), indent=2))


if __name__ == '__main__':
    main()
