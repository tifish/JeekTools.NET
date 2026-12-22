#!/usr/bin/env python3
"""Sync public showcase files (README, LICENSE, referenced images & docs) to a Tencent CNB repo.

Only showcase files are synced to the CNB default branch; source code and .github/ are excluded.
Relative links to unsynced source files, directories, or agent docs are rewritten to GitHub URLs.
Uses only the Python standard library and git, working on both Linux and Windows.
"""

from __future__ import annotations

import argparse
from collections import deque
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import urllib.parse


STATIC_EXTENSIONS = {
    ".png",
    ".jpg",
    ".jpeg",
    ".gif",
    ".webp",
    ".svg",
    ".avif",
    ".ico",
    ".bmp",
    ".mp4",
    ".webm",
}
EXCLUDED_DOC_NAMES = {
    "AGENTS.MD",
    "CLAUDE.MD",
    "GEMINI.MD",
    "SKILL.MD",
}
LICENSE_CANDIDATES = ("LICENSE", "LICENSE.txt", "LICENSE.md")
DEFAULT_GIT_TIMEOUT = 120

FENCE_RE = re.compile(r"^[ ]{0,3}(`{3,}|~{3,})")
REF_DEF_RE = re.compile(r"^([ ]{0,3}\[[^\]]+\]:[ \t]*)(<[^>]+>|\S+)(.*)$")
TOKEN_RE = re.compile(
    r"(?P<code>(`+)(?:(?!(?<!`)\2(?!`)).)*?(?<!`)\2(?!`))"
    r"|(?P<link>(?P<lprefix>!?\[(?:[^\[\]`]|`[^`]*`|\[[^\]]*\])*\])\((?P<lsp1>[ \t]*)(?P<ltarget><[^>]+>|[^\s()]+(?:\([^\s()]*\)[^\s()]*)*)(?P<ltitle>[ \t]+(?:\"[^\"]*\"|'[^']*'|\([^)]*\)))?(?P<lsp2>[ \t]*)\))"
    r"|(?P<html>(?P<hprefix><(?:img|a)\b[^>]*?\b(?:src|href)\s*=\s*)(?P<hquote>[\"'])(?P<htarget>[^\"']+)(?P=hquote))",
    re.IGNORECASE,
)


def _is_external_or_anchor(target: str) -> bool:
    t = target.strip()
    if not t or t.startswith("#") or t.startswith("//"):
        return True
    lower = t.lower()
    return lower.startswith(("http://", "https://", "mailto:", "tel:", "data:", "javascript:"))


def _split_target_suffix(target: str) -> tuple[str, str]:
    q_idx = target.find("?")
    h_idx = target.find("#")
    indices = [i for i in (q_idx, h_idx) if i >= 0]
    if not indices:
        return target, ""
    cut = min(indices)
    return target[:cut], target[cut:]


def _parse_submodules(source_dir: Path) -> set[str]:
    gitmodules = source_dir / ".gitmodules"
    result: set[str] = set()
    if not gitmodules.is_file():
        return result
    for line in gitmodules.read_text(encoding="utf-8", errors="replace").splitlines():
        m = re.match(r"^\s*path\s*=\s*(.+?)\s*$", line)
        if m:
            norm = m.group(1).replace("\\", "/").strip("/")
            if norm:
                result.add(norm)
    return result


def _is_inside_submodule(rel_posix: str, submodules: set[str]) -> bool:
    for sub in submodules:
        if rel_posix == sub or rel_posix.startswith(sub + "/"):
            return True
    return False


def _resolve_repo_relative(source_dir: Path, current_src_rel: str, raw_path: str) -> tuple[str | None, Path | None]:
    decoded = urllib.parse.unquote(raw_path.strip()).replace("\\", "/")
    if not decoded:
        return None, None
    if decoded.startswith("/"):
        candidate = (source_dir / decoded.lstrip("/")).resolve()
    else:
        base_dir = (source_dir / current_src_rel).parent
        candidate = (base_dir / decoded).resolve()
    try:
        rel = candidate.relative_to(source_dir).as_posix()
    except ValueError:
        return None, None
    if rel == ".":
        return "", candidate
    return rel, candidate


def _relative_posix(from_dst_file: str, to_dst_file: str) -> str:
    from_dir = PurePosixPath(from_dst_file).parent
    to_path = PurePosixPath(to_dst_file)
    rel = os.path.relpath(str(to_path), str(from_dir)).replace("\\", "/")
    return rel


def _encode_url_path(rel_posix: str) -> str:
    return "/".join(urllib.parse.quote(part, safe="-_.~") for part in rel_posix.split("/"))


def _github_url(github_repo: str, github_branch: str, rel_posix: str, is_dir: bool, suffix: str) -> str:
    kind = "tree" if is_dir else "blob"
    if not rel_posix:
        return f"https://github.com/{github_repo}/{kind}/{github_branch}{suffix}"
    return f"https://github.com/{github_repo}/{kind}/{github_branch}/{_encode_url_path(rel_posix)}{suffix}"





class ShowcaseCollector:
    def __init__(
        self,
        source_dir: Path,
        github_repo: str,
        github_branch: str,
        extra_files: list[str],
    ) -> None:
        self.source_dir = source_dir.resolve()
        self.github_repo = github_repo.strip().strip("/")
        self.github_branch = github_branch.strip()
        self.submodules = _parse_submodules(self.source_dir)
        self.readme_map: dict[str, str] = {}
        self.license_rel: str | None = None
        self.text_outputs: dict[str, str] = {}
        self.binary_outputs: dict[str, Path] = {}
        self.rewritten_links: list[tuple[str, str, str]] = []
        self._doc_queue: deque[tuple[str, str]] = deque()
        self._queued_docs: set[str] = set()
        self._extra_files = extra_files

    def collect(self) -> tuple[dict[str, str], dict[str, Path]]:
        has_en = (self.source_dir / "README.md").is_file()
        has_zh = (self.source_dir / "README.zh.md").is_file()

        if has_en and has_zh:
            self.readme_map = {
                "README.zh.md": "README.md",
                "README.md": "README.en.md",
            }
            self._enqueue_doc("README.zh.md", "README.md")
            self._enqueue_doc("README.md", "README.en.md")
        elif has_zh:
            self.readme_map = {"README.zh.md": "README.md"}
            self._enqueue_doc("README.zh.md", "README.md")
        elif has_en:
            self.readme_map = {"README.md": "README.md"}
            self._enqueue_doc("README.md", "README.md")
        else:
            raise FileNotFoundError(f"No README.md or README.zh.md found in {self.source_dir}")

        for cand in LICENSE_CANDIDATES:
            p = self.source_dir / cand
            if p.is_file():
                self.license_rel = cand
                self.binary_outputs[cand] = p
                break

        for extra in self._extra_files:
            norm = extra.replace("\\", "/").lstrip("/")
            p = (self.source_dir / norm).resolve()
            try:
                rel = p.relative_to(self.source_dir).as_posix()
            except ValueError:
                continue
            if p.is_file():
                if p.suffix.lower() == ".md":
                    self._enqueue_doc(rel, rel)
                else:
                    self.binary_outputs[rel] = p

        while self._doc_queue:
            src_rel, dst_rel = self._doc_queue.popleft()
            self._process_markdown(src_rel, dst_rel)

        return self.text_outputs, self.binary_outputs

    def _enqueue_doc(self, src_rel: str, dst_rel: str) -> None:
        if src_rel in self._queued_docs:
            return
        self._queued_docs.add(src_rel)
        self._doc_queue.append((src_rel, dst_rel))

    def _should_sync_doc(self, rel_posix: str, abs_path: Path) -> bool:
        if not abs_path.is_file():
            return False
        if abs_path.suffix.lower() != ".md":
            return False
        if abs_path.name.upper() in EXCLUDED_DOC_NAMES:
            return False
        if rel_posix.startswith(".github/") or "/.github/" in rel_posix:
            return False
        if _is_inside_submodule(rel_posix, self.submodules):
            return False
        return True

    def _should_sync_static(self, rel_posix: str, abs_path: Path) -> bool:
        if not abs_path.is_file():
            return False
        if abs_path.suffix.lower() not in STATIC_EXTENSIONS:
            return False
        if _is_inside_submodule(rel_posix, self.submodules):
            return False
        return True

    def _rewrite_target(self, current_src_rel: str, current_dst_rel: str, raw_target: str) -> str:
        wrapped = raw_target.startswith("<") and raw_target.endswith(">")
        inner = raw_target[1:-1] if wrapped else raw_target
        if _is_external_or_anchor(inner):
            return raw_target

        path_part, suffix = _split_target_suffix(inner)
        if not path_part:
            return raw_target

        rel_posix, abs_path = _resolve_repo_relative(self.source_dir, current_src_rel, path_part)
        if rel_posix is None or abs_path is None or not abs_path.exists():
            return raw_target

        new_inner: str
        if rel_posix in self.readme_map:
            dst_target = self.readme_map[rel_posix]
            new_inner = _relative_posix(current_dst_rel, dst_target) + suffix
        elif self.license_rel and rel_posix == self.license_rel:
            new_inner = _relative_posix(current_dst_rel, self.license_rel) + suffix
        elif self._should_sync_static(rel_posix, abs_path):
            self.binary_outputs[rel_posix] = abs_path
            new_inner = _relative_posix(current_dst_rel, rel_posix) + suffix
        elif self._should_sync_doc(rel_posix, abs_path):
            self._enqueue_doc(rel_posix, rel_posix)
            new_inner = _relative_posix(current_dst_rel, rel_posix) + suffix
        elif self.github_repo:
            new_inner = _github_url(
                self.github_repo,
                self.github_branch,
                rel_posix,
                abs_path.is_dir(),
                suffix,
            )
        else:
            return raw_target

        if new_inner != inner:
            self.rewritten_links.append((current_dst_rel, inner, new_inner))
        return f"<{new_inner}>" if wrapped else new_inner

    def _rewrite_line(self, current_src_rel: str, current_dst_rel: str, line: str) -> str:
        def repl(m: re.Match[str]) -> str:
            if m.group("code") is not None:
                return m.group(0)
            if m.group("link") is not None:
                prefix = m.group("lprefix")
                sp1 = m.group("lsp1")
                target = m.group("ltarget")
                title = m.group("ltitle") or ""
                sp2 = m.group("lsp2")
                new_target = self._rewrite_target(current_src_rel, current_dst_rel, target)
                return f"{prefix}({sp1}{new_target}{title}{sp2})"
            prefix = m.group("hprefix")
            quote = m.group("hquote")
            target = m.group("htarget")
            new_target = self._rewrite_target(current_src_rel, current_dst_rel, target)
            return f"{prefix}{quote}{new_target}{quote}"

        return TOKEN_RE.sub(repl, line)

    def _process_markdown(self, src_rel: str, dst_rel: str) -> None:
        src_path = self.source_dir / src_rel
        raw_text = src_path.read_text(encoding="utf-8")
        lines = raw_text.splitlines(keepends=True)

        out_lines: list[str] = []
        in_fence = False
        fence_char = ""
        fence_len = 0

        for line in lines:
            stripped_nl = line.rstrip("\r\n")
            nl = line[len(stripped_nl) :]

            fence_match = FENCE_RE.match(stripped_nl)
            if fence_match:
                marker = fence_match.group(1)
                if not in_fence:
                    in_fence = True
                    fence_char = marker[0]
                    fence_len = len(marker)
                elif marker[0] == fence_char and len(marker) >= fence_len and stripped_nl[fence_match.end() :].strip() == "":
                    in_fence = False
                out_lines.append(line)
                continue

            if in_fence:
                out_lines.append(line)
                continue

            ref_match = REF_DEF_RE.match(stripped_nl)
            if ref_match:
                prefix, target, rest = ref_match.group(1), ref_match.group(2), ref_match.group(3)
                new_target = self._rewrite_target(src_rel, dst_rel, target)
                out_lines.append(f"{prefix}{new_target}{rest}{nl}")
                continue

            out_lines.append(self._rewrite_line(src_rel, dst_rel, stripped_nl) + nl)

        self.text_outputs[dst_rel] = "".join(out_lines)


def _create_askpass_script(tmp_dir: Path) -> Path:
    if os.name == "nt":
        script = tmp_dir / "git-askpass.cmd"
        script.write_text(
            "@echo off\r\n"
            "echo %~1 | findstr /I \"Username\" >nul\r\n"
            "if %errorlevel%==0 (\r\n"
            "  echo cnb\r\n"
            ") else (\r\n"
            "  echo %CNB_TOKEN%\r\n"
            ")\r\n",
            encoding="ascii",
        )
        return script

    script = tmp_dir / "git-askpass.sh"
    script.write_text(
        "#!/bin/sh\n"
        "case \"$1\" in\n"
        "  *Username*|*username*) printf '%s\\n' 'cnb' ;;\n"
        "  *) printf '%s\\n' \"$CNB_TOKEN\" ;;\n"
        "esac\n",
        encoding="utf-8",
    )
    script.chmod(stat.S_IRUSR | stat.S_IWUSR | stat.S_IXUSR)
    return script


def _sanitize(text: str, token: str) -> str:
    if not token:
        return text
    return text.replace(token, "***")


def _run_git(
    args: list[str],
    *,
    cwd: Path | None,
    env: dict[str, str],
    token: str,
    timeout: int,
    check: bool = True,
) -> subprocess.CompletedProcess[str]:
    proc = subprocess.run(
        ["git", *args],
        cwd=str(cwd) if cwd else None,
        env=env,
        capture_output=True,
        text=True,
        timeout=timeout,
    )
    if check and proc.returncode != 0:
        stdout = _sanitize(proc.stdout.strip(), token)
        stderr = _sanitize(proc.stderr.strip(), token)
        detail = "\n".join(part for part in (stdout, stderr) if part)
        raise RuntimeError(f"git {' '.join(args)} failed (exit {proc.returncode}): {detail}")
    return proc


def _short_source_sha(source_dir: Path) -> str:
    try:
        proc = subprocess.run(
            ["git", "rev-parse", "--short", "HEAD"],
            cwd=str(source_dir),
            capture_output=True,
            text=True,
            timeout=15,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            return proc.stdout.strip()
    except Exception:
        pass
    return "unknown"


def _clear_working_tree(repo_dir: Path) -> None:
    for child in repo_dir.iterdir():
        if child.name == ".git":
            continue
        if child.is_dir() and not child.is_symlink():
            shutil.rmtree(child)
        else:
            child.unlink()


def sync_to_cnb(
    *,
    repo: str,
    token: str,
    cnb_branch: str,
    github_repo: str,
    source_sha: str,
    text_outputs: dict[str, str],
    binary_outputs: dict[str, Path],
    timeout: int,
) -> bool:
    remote_url = f"https://cnb.cool/{repo}.git"

    with tempfile.TemporaryDirectory(prefix="cnb-docs-sync-") as tmp_root_str:
        tmp_root = Path(tmp_root_str)
        askpass = _create_askpass_script(tmp_root)
        env = os.environ.copy()
        env["CNB_TOKEN"] = token
        env["GIT_ASKPASS"] = str(askpass)
        env["GIT_TERMINAL_PROMPT"] = "0"
        env["GCM_INTERACTIVE"] = "never"

        ls_proc = _run_git(
            ["ls-remote", "--heads", remote_url, cnb_branch],
            cwd=tmp_root,
            env=env,
            token=token,
            timeout=timeout,
            check=True,
        )
        branch_exists = bool(ls_proc.stdout.strip())
        repo_dir = tmp_root / "repo"

        if branch_exists:
            _run_git(
                ["clone", "--depth=1", "--branch", cnb_branch, "--single-branch", remote_url, str(repo_dir)],
                cwd=tmp_root,
                env=env,
                token=token,
                timeout=timeout,
            )
            _clear_working_tree(repo_dir)
        else:
            repo_dir.mkdir(parents=True, exist_ok=True)
            _run_git(["init", "-b", cnb_branch], cwd=repo_dir, env=env, token=token, timeout=timeout)
            _run_git(["remote", "add", "origin", remote_url], cwd=repo_dir, env=env, token=token, timeout=timeout)

        for rel_path, text in sorted(text_outputs.items()):
            dest = repo_dir / rel_path
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_text(text, encoding="utf-8", newline="")

        for rel_path, src_file in sorted(binary_outputs.items()):
            dest = repo_dir / rel_path
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src_file, dest)

        _run_git(["add", "-A"], cwd=repo_dir, env=env, token=token, timeout=timeout)
        status_proc = _run_git(["status", "--porcelain"], cwd=repo_dir, env=env, token=token, timeout=timeout)
        if branch_exists and not status_proc.stdout.strip():
            print(f"CNB docs already up to date: https://cnb.cool/{repo}")
            return False

        source_label = f"{github_repo}@{source_sha}" if github_repo else source_sha
        commit_msg = f"Sync docs from {source_label}"
        _run_git(
            [
                "-c",
                "user.name=github-actions[bot]",
                "-c",
                "user.email=github-actions[bot]@users.noreply.github.com",
                "commit",
                "-m",
                commit_msg,
            ],
            cwd=repo_dir,
            env=env,
            token=token,
            timeout=timeout,
        )
        _run_git(
            ["push", "origin", f"HEAD:{cnb_branch}"],
            cwd=repo_dir,
            env=env,
            token=token,
            timeout=timeout,
        )
        print(f"Synced {len(text_outputs) + len(binary_outputs)} showcase files to https://cnb.cool/{repo}")
        return True


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Sync showcase docs (README, LICENSE, assets) to Tencent CNB.")
    parser.add_argument(
        "--repo",
        default=os.environ.get("CNB_REPO", ""),
        help="CNB repository path in 'org/repo' format (default: CNB_REPO env var)",
    )
    parser.add_argument(
        "--github-repo",
        default=os.environ.get("GITHUB_REPOSITORY", ""),
        help="GitHub source repository in 'owner/repo' format for rewriting unsynced links",
    )
    parser.add_argument(
        "--github-branch",
        default="main",
        help="GitHub source branch used when rewriting unsynced relative links (default: main)",
    )
    parser.add_argument(
        "--cnb-branch",
        default="main",
        help="Target branch in CNB repository (default: main)",
    )
    parser.add_argument(
        "--source-dir",
        default=".",
        help="Source repository root directory (default: current directory)",
    )
    parser.add_argument(
        "--extra-file",
        dest="extra_files",
        action="append",
        default=[],
        help="Additional relative file path to include (repeatable)",
    )
    parser.add_argument(
        "--skip-if-no-token",
        action="store_true",
        help="Exit 0 silently when CNB_TOKEN is not set",
    )
    parser.add_argument(
        "--timeout",
        type=int,
        default=DEFAULT_GIT_TIMEOUT,
        help=f"Per-git-command timeout in seconds (default: {DEFAULT_GIT_TIMEOUT})",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Collect files and rewrite links without connecting to CNB",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(line_buffering=True)
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(line_buffering=True)

    args = parse_args(argv if argv is not None else sys.argv[1:])
    source_dir = Path(args.source_dir).resolve()

    collector = ShowcaseCollector(
        source_dir=source_dir,
        github_repo=args.github_repo,
        github_branch=args.github_branch,
        extra_files=args.extra_files,
    )
    text_outputs, binary_outputs = collector.collect()

    all_files = sorted(set(text_outputs.keys()) | set(binary_outputs.keys()))
    print(f"Collected {len(all_files)} showcase files:")
    for rel in all_files:
        print(f"  - {rel}")

    if args.dry_run:
        if collector.rewritten_links:
            print(f"Rewritten {len(collector.rewritten_links)} links:")
            for doc, old, new in collector.rewritten_links:
                print(f"  [{doc}] {old} -> {new}")
        return 0

    token = os.environ.get("CNB_TOKEN", "").strip()
    if not token:
        if args.skip_if_no_token:
            print("CNB_TOKEN is not set; skipping CNB docs sync.")
            return 0
        print("Error: CNB_TOKEN environment variable is required.", file=sys.stderr)
        return 1

    repo = args.repo.strip().strip("/")
    if not repo or "/" not in repo:
        print("Error: --repo (or CNB_REPO) must be in 'org/repo' format.", file=sys.stderr)
        return 1

    try:
        sync_to_cnb(
            repo=repo,
            token=token,
            cnb_branch=args.cnb_branch,
            github_repo=args.github_repo,
            source_sha=_short_source_sha(source_dir),
            text_outputs=text_outputs,
            binary_outputs=binary_outputs,
            timeout=args.timeout,
        )
    except Exception as exc:
        print(f"Error syncing CNB docs: {_sanitize(str(exc), token)}", file=sys.stderr)
        if "403" in str(exc) or "Authentication failed" in str(exc):
            print(
                "Hint: Ensure CNB_TOKEN has repository code write permission (repo-code:rw).",
                file=sys.stderr,
            )
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())