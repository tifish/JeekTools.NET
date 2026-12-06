#!/usr/bin/env python3
"""Generate or read a fixed-channel update manifest JSON file (e.g. latest.json / desktop-latest.json)."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import sys
import urllib.request


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def cmd_write(args: argparse.Namespace) -> int:
    pkg = args.file
    if not pkg.is_file():
        print(f"Error: package file not found: {pkg}", file=sys.stderr)
        return 1

    notes = args.notes_file.read_text(encoding="utf-8").strip() if args.notes_file and args.notes_file.is_file() else ""
    manifest = {
        "version": args.version,
        "displayVersion": args.display_version or f"v{args.version}",
        "tag": args.tag,
        "file": pkg.name,
        "size": pkg.stat().st_size,
        "sha256": sha256_file(pkg),
        "notes": notes,
        "commit": args.commit,
    }
    args.output.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(f"Wrote manifest {args.output} (version={manifest['version']}, size={manifest['size']:,}, sha256={manifest['sha256'][:12]}...)")
    return 0


def cmd_read_commit(args: argparse.Namespace) -> int:
    for url in args.url:
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "JeekTools-Update-CI/1.0"})
            with urllib.request.urlopen(req, timeout=10) as resp:
                if resp.status != 200:
                    continue
                data = json.loads(resp.read().decode("utf-8"))
                commit = str(data.get("commit") or "").strip()
                if commit:
                    print(commit)
                    return 0
        except Exception:
            continue
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Write or read fixed-channel update manifests.")
    sub = parser.add_subparsers(dest="command", required=True)

    p_write = sub.add_parser("write", help="Write a release manifest JSON file")
    p_write.add_argument("--version", type=int, required=True, help="Monotonic integer build version")
    p_write.add_argument("--display-version", default="", help="Display version string (e.g. v306)")
    p_write.add_argument("--tag", default="latest", help="Fixed release tag name")
    p_write.add_argument("--file", type=Path, required=True, help="Release archive/APK file path")
    p_write.add_argument("--notes-file", type=Path, default=None, help="Release notes file (UTF-8)")
    p_write.add_argument("--commit", required=True, help="Git commit SHA")
    p_write.add_argument("--output", type=Path, required=True, help="Output manifest JSON path")
    p_write.set_defaults(func=cmd_write)

    p_read = sub.add_parser("read-commit", help="Read previously published commit SHA from remote manifest URLs")
    p_read.add_argument("--url", action="append", required=True, help="Candidate manifest URL")
    p_read.set_defaults(func=cmd_read_commit)

    args = parser.parse_args(argv if argv is not None else sys.argv[1:])
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
