#!/usr/bin/env python3
"""Real local restore drill. Accepts either a published snm-master or its framework-dependent DLL."""
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request


def drill(binary, root):
    exe = ['dotnet', str(binary)] if binary.suffix == '.dll' else [str(binary)]
    data = root / 'data'; source = root / 'snapshot.db'; password = secrets.token_urlsafe(24)
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0)); port = sock.getsockname()[1]
    origin = f'http://127.0.0.1:{port}'
    env = dict(os.environ, SNM_LISTEN=origin, SNM_DATA_DIR=str(data), SNM_ADMIN_PASSWORD=password, SNM_GEOIP_ENABLED='false')
    proc = None; token = ''
    def cli(*args, ok=True):
        r = subprocess.run(exe + ['restore', '--data-dir', str(data), *map(str, args)], cwd=root, env=env, capture_output=True, timeout=60)
        assert (r.returncode == 0) == ok, (args, r.returncode, r.stdout, r.stderr)
        return r.stdout.decode().strip()
    def http(method, path, body=None, auth=True):
        req = urllib.request.Request(origin+path, method=method, headers={'Content-Type':'application/json', 'Authorization':'Bearer '+token if auth else ''}, data=json.dumps(body).encode() if body is not None else None)
        try:
            with urllib.request.urlopen(req, timeout=4) as response: return response.status, response.read()
        except urllib.error.HTTPError as e: return e.code, e.read()
    def api(method, path, body=None):
        code, raw = http(method, path, body); assert 200 <= code < 300, (path,code,raw); return json.loads(raw)['data']
    def start():
        nonlocal proc, token
        proc=subprocess.Popen(exe,cwd=root,env=env,stdout=log,stderr=log)
        for _ in range(200):
            if proc.poll() is not None: raise RuntimeError('Master exited: '+(root/'master.log').read_text(errors='replace')[-2000:])
            try:
                if http('GET','/api/health')[0]==200:break
            except OSError:pass
            time.sleep(.1)
        token=api('POST','/api/auth/login',{'username':'admin','password':password})['accessToken']
    def stop():
        nonlocal proc
        if proc is not None and proc.poll() is None: proc.kill();proc.wait(timeout=20)
        proc=None
    def hashes():
        return {n:hashlib.sha256((data/n).read_bytes()).hexdigest() for n in ('snm.db','snm.db-wal','snm.db-shm','snm.db-journal') if (data/n).exists()}
    def marker(out):
        assert out.startswith('restore-id='),out
        return data/('.snm-restore-'+out.split('=')[1])
    with (root/'master.log').open('wb') as log:
        try:
            start(); api('PATCH','/api/settings',{'site':{'title':'before-backup'}})
            id=api('POST','/api/system/backups')['id'];path='/api/system/backups/'+id
            rc,blob=http('GET',path);assert rc==200;source.write_bytes(blob)
            assert api('GET',path+'/compatibility')['needsMigration'] is False
            assert http('GET',path+'/compatibility',auth=False)[0]==401
            rc,script=http('GET',path+'/restore-script');assert rc==200 and id.encode() in script and b'--dry-run' in script and b'sudo' not in script and b'@@' not in script
            assert http('GET',path+'/restore-script',auth=False)[0]==401
            assert http('POST',path+'/restore')[0] in (404,405)
            api('PATCH','/api/settings',{'site':{'title':'after-backup'}})
            assert 'quick_check=ok' in cli('--file',source,'--dry-run')
            cli('--file',source,ok=False);assert api('GET','/api/settings')['site']['title']=='after-backup'
            stop();old=hashes()
            for mode in ('corrupt','future'):
                bad=root/(mode+'.db');shutil.copyfile(source,bad)
                if mode=='corrupt':bad.write_bytes(b'broken')
                else:
                    c=sqlite3.connect(bad); c.execute("INSERT INTO __EFMigrationsHistory VALUES('99999999999999_Future','99.0')");c.commit();c.close()
                cli('--file',bad,'--dry-run',ok=False);cli('--file',bad,ok=False);assert hashes()==old
            print('PASS read-only preflight, online refusal, corrupt/future rejection, admin-only recovery assistance',flush=True)
            receipt=marker(cli('--file',source));assert (receipt/'manifest.json').exists()
            # Real listener failure AFTER initialization and migration, not an injected success/failure flag.
            with socket.socket() as occupied:
                occupied.bind(('127.0.0.1',0));occupied.listen()
                badenv=dict(env,SNM_LISTEN='http://127.0.0.1:'+str(occupied.getsockname()[1]))
                failed=subprocess.run(exe,cwd=root,env=badenv,stdout=log,stderr=log,timeout=45);assert failed.returncode!=0
            assert (receipt/'rolled-back').exists() and hashes()==old and not (data/'.restore-pending.json').exists()
            start();assert api('GET','/api/settings')['site']['title']=='after-backup';stop()
            print('PASS failed startup rolls back database and every original sidecar byte-for-byte',flush=True)
            receipt=marker(cli('--file',source));start();assert api('GET','/api/settings')['site']['title']=='before-backup'
            for _ in range(80):
                if (receipt/'accepted').exists(): break
                time.sleep(.05)
            assert (receipt/'accepted').exists() and not (data/'.restore-pending.json').exists()
            stop();start();assert api('GET','/api/settings')['site']['title']=='before-backup'
            print('PASS restore accepted after healthy startup and survives a second restart',flush=True)
        finally:stop()


if __name__=='__main__':
    with tempfile.TemporaryDirectory(prefix='snm-restore-drill-') as d:drill(Path(sys.argv[1]).resolve(),Path(d))
