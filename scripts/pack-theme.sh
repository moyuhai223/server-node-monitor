#!/usr/bin/env bash
# Packs a theme directory into a zip that the master accepts at 系统设置 → 大屏主题 → 上传 (docs/THEMES.md).
# Usage: scripts/pack-theme.sh [--standalone] <theme-dir> [output.zip]
# --standalone packages <id>-snm without modifying the source. The entry must declare data-snm-theme.
set -euo pipefail
STANDALONE=0
if [ "${1:-}" = --standalone ]; then STANDALONE=1; shift; fi
DIR=${1:-}
[ -n "$DIR" ] && [ -f "$DIR/theme.json" ] || { echo "usage: $0 <theme-dir with theme.json> [output.zip]" >&2; exit 2; }
ID=$(sed -n 's/.*"id" *: *"\([^"]*\)".*/\1/p' "$DIR/theme.json" | head -1)
VER=$(sed -n 's/.*"version" *: *"\([^"]*\)".*/\1/p' "$DIR/theme.json" | head -1)
[ -n "$ID" ] || { echo "theme.json has no id" >&2; exit 2; }
PACK_ID="$ID"
if [ "$STANDALONE" = 1 ]; then PACK_ID="${ID}-snm"; fi
OUT=${2:-"snm-theme-$PACK_ID-${VER:-0.0.0}.zip"}
PY=$(command -v python3 || command -v python) || { echo "python is required" >&2; exit 2; }
"$PY" - "$DIR" "$OUT" "$STANDALONE" "$PACK_ID" <<'EOF'
import json, os, re, sys, zipfile
from pathlib import Path
src, out, standalone, pack_id = sys.argv[1:]
replacements = {}
if standalone == '1':
    root = Path(src)
    manifest = json.loads((root / 'theme.json').read_text(encoding='utf-8'))
    if not re.fullmatch(r'[a-z0-9][a-z0-9-]{1,31}', pack_id) or pack_id != manifest['id'] + '-snm':
        sys.exit('invalid standalone theme id')
    entry = manifest.get('entry', 'index.html')
    page = (root / entry).resolve()
    if not page.is_relative_to(root.resolve()):
        sys.exit('theme entry must be inside theme directory')
    html = page.read_text(encoding='utf-8')
    marker = 'data-snm-theme="' + manifest['id'] + '"'
    if html.count(marker) != 1:
        sys.exit('standalone entry must declare its theme id in data-snm-theme')
    replacements[entry] = html.replace(marker, 'data-snm-theme="' + pack_id + '"')
    manifest.update(id=pack_id, name=manifest['name'] + ' · 独立版')
    replacements['theme.json'] = json.dumps(manifest, ensure_ascii=False, indent=2) + '\n'
allowed = {'.html','.htm','.css','.js','.mjs','.json','.map','.svg','.png','.jpg','.jpeg','.gif','.webp','.avif','.ico','.woff','.woff2','.ttf','.otf','.eot','.txt','.md','.webmanifest','.mp4','.webm','.mp3','.wasm'}
count = 0
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    for root, dirs, files in os.walk(src):
        dirs[:] = [d for d in dirs if d not in ('node_modules', '.git', 'dist')]
        for f in files:
            p = os.path.join(root, f); rel = os.path.relpath(p, src).replace(os.sep, '/')
            if os.path.splitext(f)[1].lower() not in allowed: print('skip (type not allowed):', rel); continue
            if rel in replacements: z.writestr(rel, replacements[rel])
            else: z.write(p, rel)
            count += 1
print(f'{out}: {count} files')
EOF
