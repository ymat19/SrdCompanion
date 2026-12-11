"""Unity を起動せずに .unitypackage をプロジェクトに展開する（GUID と .meta はそのまま）。

使い方: python3 import_unitypackage.py <package> <project_dir> [--exclude PREFIX ...]
"""
import argparse
import os
import tarfile


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('package')
    ap.add_argument('project')
    ap.add_argument('--exclude', action='append', default=[])
    a = ap.parse_args()

    entries = {}
    with tarfile.open(a.package, 'r:gz') as tar:
        for m in tar.getmembers():
            if not m.isfile():
                continue
            guid, _, name = m.name.lstrip('./').partition('/')
            if name in ('pathname', 'asset', 'asset.meta'):
                entries.setdefault(guid, {})[name] = tar.extractfile(m).read()

    written = 0
    root = os.path.realpath(a.project)
    for guid, files in entries.items():
        path = files.get('pathname', b'').decode('utf-8').splitlines()[0].strip() if files.get('pathname') else ''
        if not path.startswith('Assets/') or any(path.startswith(p) for p in a.exclude):
            continue
        dest = os.path.realpath(os.path.join(root, path))
        if not dest.startswith(root + os.sep):
            raise SystemExit(f'unsafe path: {path}')
        if 'asset' in files:
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            with open(dest, 'wb') as f:
                f.write(files['asset'])
            written += 1
        else:
            os.makedirs(dest, exist_ok=True)
        if 'asset.meta' in files:
            with open(dest + '.meta', 'wb') as f:
                f.write(files['asset.meta'])
    print(f'imported {written} files from {os.path.basename(a.package)}')


if __name__ == '__main__':
    main()
