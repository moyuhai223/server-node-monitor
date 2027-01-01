#!/usr/bin/env python3
"""Exercise local v2 crash recovery. No running service or real database is used."""
import argparse
from contextlib import closing
import http.client
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import time

from workload import fixture


def wait_online(port, after_ms, agent):
    end = time.monotonic() + 30
    while time.monotonic() < end:
        if agent.poll() is not None:
            raise RuntimeError('Agent exited instead of retrying')
        with closing(http.client.HTTPConnection('127.0.0.1', port, timeout=5)) as conn:
            conn.request('GET', '/api/v2/nodes')
            with conn.getresponse() as response:
                rows = json.loads(response.read())
                if response.status == 200 and len(rows) == 1 and rows[0]['online'] and rows[0]['seen'] * 1000 > after_ms:
                    return
        time.sleep(0.25)
    raise TimeoutError('Agent did not return online')


def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=8)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bin_dir', type=Path)
    directory = parser.parse_args().bin_dir.resolve()
    ext = '.exe' if os.name == 'nt' else ''
    master = directory / ('lightning-master' + ext)
    probe = directory / ('lightning-agent' + ext)
    env = {k: v for k, v in os.environ.items() if not k.startswith('LM_')}
    with fixture(directory, 1) as (_, port, tokens, db, first):
        address = f'127.0.0.1:{port}'
        admin = subprocess.check_output([master, 'keygen'], cwd=db.parent, timeout=10, env=env, text=True).strip()
        cfg = dict(env, LM_ADMIN_KEY=admin, LM_DB=str(db), LM_LISTEN=address, LM_LOCAL_HTTP='1')
        agent_env = dict(env, LM_AGENT_KEY=tokens[0], LM_SERVER='http://' + address, LM_INTERVAL='1')
        with subprocess.Popen([probe], cwd=db.parent, env=agent_env, stderr=subprocess.PIPE) as agent:
            try:
                wait_online(port, 0, agent)
                # Terminate only the disposable child. The original Agent stays alive.
                first.kill()
                first.wait(timeout=10)
                with closing(sqlite3.connect(db)) as conn:
                    before = conn.execute('SELECT seen_ms FROM nodes').fetchone()[0]
                    count = conn.execute('SELECT sum(samples) FROM metrics').fetchone()[0]
                time.sleep(6)
                start = time.monotonic()
                with subprocess.Popen([master], cwd=db.parent, env=cfg, stdout=subprocess.PIPE, text=True) as second:
                    try:
                        if not second.stdout.readline().strip().endswith('http://' + address):
                            raise RuntimeError('Could not restart disposable Master')
                        wait_online(port, before, agent)
                        elapsed = time.monotonic() - start
                        with closing(sqlite3.connect(db)) as conn:
                            after = conn.execute('SELECT sum(samples) FROM metrics').fetchone()[0]
                            if after <= count or conn.execute('PRAGMA integrity_check').fetchone() != ('ok',):
                                raise RuntimeError('Missing metric or corrupt database after restart')
                            if conn.execute('PRAGMA foreign_key_check').fetchone() is not None:
                                raise RuntimeError('Foreign key inconsistency')
                        print(f'PASS same Agent reconnected after Master crash; recovery {elapsed:.2f}s; samples {count} -> {after}')
                        print('PASS SQLite integrity and foreign keys')
                    finally:
                        stop(second)
            finally:
                stop(agent)
            logs = agent.stderr.read()
            if b'reconnecting' not in logs or tokens[0].encode() in logs:
                raise RuntimeError('Retry evidence missing or credential in Agent logs')
            print('PASS retry observed without logging the node token')


if __name__ == '__main__':
    main()
