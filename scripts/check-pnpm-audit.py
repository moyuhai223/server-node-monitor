#!/usr/bin/env python3
"""pnpm 10 reports exit 1 for lower-severity findings too. Only accept complete reports."""
import json
import shutil
import subprocess
import sys
from pathlib import Path


def check(code, raw):
    if code not in (0, 1):
        raise RuntimeError(f"pnpm audit exited with {code}")
    report = json.loads(raw)
    if not isinstance(report, dict) or report.get('error') or report.get('errors'):
        raise ValueError('pnpm audit reported an error')
    meta = report['metadata']
    counts = meta['vulnerabilities']
    levels = ('critical', 'high', 'moderate', 'low', 'info')
    if any(type(counts[k]) is not int or counts[k] < 0 for k in levels) or meta['totalDependencies'] <= 0:
        raise ValueError('Invalid audit counts')
    if code and not any(counts[k] for k in levels):
        raise ValueError('Unexplained audit failure')
    print('Emerald:', counts)
    return int(bool(counts['critical'] or counts['high']))


if __name__ == '__main__':
    target = Path(__file__).resolve().parents[1] / 'web' / 'emerald-snm'
    result = subprocess.run([shutil.which('pnpm') or 'pnpm', 'audit', '--json', '--registry=https://registry.npmjs.org'],
                            cwd=target, stdout=subprocess.PIPE, timeout=150)
    try:
        sys.exit(check(result.returncode, result.stdout))
    except (ValueError, TypeError, KeyError, RuntimeError) as exc:
        sys.exit(f'Cannot validate dependency audit: {exc}')
