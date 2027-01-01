#!/usr/bin/env python3
"""Bounded local read benchmark. Only talks to a fresh Master started by this process."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import http.client
import http.cookiejar
import json
import math
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request


@contextmanager
def fixture(directory, nodes):
    ext = '.exe' if os.name == 'nt' else ''
    master = directory / ('lightning-master' + ext)
    agent = directory / ('lightning-agent' + ext)
    env = {k: v for k, v in os.environ.items() if not k.startswith('LM_')}
    with tempfile.TemporaryDirectory(prefix='lm-bench-') as tmp:
        key = subprocess.check_output([master, 'keygen'], env=env, timeout=10, text=True).strip()
        cfg = dict(env, LM_LISTEN='127.0.0.1:0', LM_DB=str(Path(tmp) / 'bench.db'),
                   LM_ADMIN_KEY=key, LM_LOCAL_HTTP='1')
        with subprocess.Popen([master], env=cfg, cwd=tmp, stdout=subprocess.PIPE, text=True) as proc:
            try:
                line = proc.stdout.readline().strip()
                match = re.fullmatch(r'Lightning Monitor (\S+) http://127\.0\.0\.1:(\d+)', line)
                if not match:
                    raise RuntimeError('Master did not announce a local port')
                version, port = match.groups()
                base = 'http://127.0.0.1:' + port
                client = urllib.request.build_opener(urllib.request.ProxyHandler({}),
                                                     urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

                def request(path, form=None):
                    data = urllib.parse.urlencode(form).encode() if form else None
                    with client.open(base + path, data=data, timeout=10) as response:
                        return response.read().decode()

                page = request('/login', {'secret': key})
                csrf = re.search(r'name="csrf" value="([a-f0-9]{64})"', page)[1]
                for i in range(nodes):
                    form = dict(id=0, csrf=csrf, name=f'bench-{i:03d}', region='local', remark='',
                                vendor='', monthly_cents=0, currency='CNY', expires='', quota_gib=0,
                                reset_day=1, cpu_limit=90, public='on')
                    created = request('/admin/save', form)
                    if i == 0:
                        token = re.search(r'<code id="key">([a-f0-9]{64})</code>', created)[1]
                        subprocess.run([agent, '--once'], cwd=tmp, check=True, timeout=20,
                                       env=dict(env, LM_AGENT_KEY=token, LM_SERVER=base))
                rows = json.loads(request('/api/v2/nodes'))
                if len(rows) != nodes or not any(row['online'] for row in rows):
                    raise RuntimeError('Agent sample or fixture missing')
                yield version, int(port)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=8)
                    except subprocess.TimeoutExpired:
                        proc.kill()


def measure(port, path, clients, count):
    def worker(n):
        conn = http.client.HTTPConnection('127.0.0.1', port, timeout=10)
        samples = []
        try:
            for _ in range(n):
                start = time.perf_counter_ns()
                conn.request('GET', path)
                response = conn.getresponse()
                size = len(response.read())
                if response.status != 200 or not size:
                    raise RuntimeError(f'{path}: HTTP {response.status} or empty body')
                samples.append((time.perf_counter_ns() - start) / 1e6)
        finally:
            conn.close()
        return samples

    worker(8)  # warm-up, excluded from the measurement
    with ThreadPoolExecutor(max_workers=clients) as pool:
        start = time.perf_counter()
        groups = pool.map(worker, [count // clients + (i < count % clients) for i in range(clients)])
        samples = sorted(ms for group in groups for ms in group)
        elapsed = time.perf_counter() - start
    return dict(path=path, completed=len(samples), requests_per_second=round(len(samples) / elapsed, 1),
                **{f'p{p}_ms': round(samples[math.ceil(len(samples)*p/100)-1], 3) for p in (50, 95, 99)})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bin_dir', type=Path)
    parser.add_argument('--nodes', type=int, default=12)
    parser.add_argument('--clients', type=int, default=4)
    parser.add_argument('--requests', type=int, default=400, help='per route')
    args = parser.parse_args()
    if not (1 <= args.clients <= 16 and args.clients <= args.requests <= 5000 and 1 <= args.nodes <= 100):
        parser.error('clients 1..16, requests clients..5000, nodes 1..100')
    with fixture(args.bin_dir.resolve(), args.nodes) as (version, port):
        results = [measure(port, path, args.clients, args.requests) for path in ('/api/v2/nodes', '/')]
        print(json.dumps(dict(version=version, clients=args.clients, nodes=args.nodes, sampled_nodes=1,
                              requests_per_route=args.requests, results=results), indent=2))


if __name__ == '__main__':
    main()
