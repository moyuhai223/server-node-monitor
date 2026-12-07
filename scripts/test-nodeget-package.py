"""Check that the NodeGet upload ZIP matches the built-in source with its canonical upgrade identity."""
import json
import sys
from html.parser import HTMLParser
from pathlib import Path
from zipfile import ZipFile


class ThemeId(HTMLParser):
    def handle_starttag(self, tag, attrs):
        if tag == 'html':
            self.theme = dict(attrs).get('data-snm-theme')


def verify(package):
    root = Path(__file__).resolve().parents[1] / 'web/themes/nodeget'
    src = json.loads((root / 'theme.json').read_text(encoding='utf-8'))
    with ZipFile(package) as archive:
        assert archive.testzip() is None
        manifest = json.loads(archive.read('theme.json'))
        assert src['id'] == manifest['id'] == 'nodeget'
        assert manifest == src
        entry = src['entry']
        for html, expected in [(archive.read(entry).decode(), manifest['id']),
                               ((root / entry).read_text(encoding='utf-8'), src['id'])]:
            parser = ThemeId()
            parser.feed(html)
            assert parser.theme == expected
        for name in ('theme.js', 'style.css', 'os-icons.svg', 'logo.svg', src['preview']):
            assert archive.read(name) == (root / name).read_bytes(), name
    print(f'OK: {package} – canonical upgrade identity, versions and render assets')


if __name__ == '__main__':
    verify(sys.argv[1])
