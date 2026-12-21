#!/usr/bin/env python3
"""Sync a built release and its asset files to a Tencent CNB (cnb.cool) mirror repo.

Uses only the Python standard library so it works out of the box on both
ubuntu-latest and windows-latest GitHub Actions runners.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
from pathlib import Path
import sys
import time
import urllib.error
import urllib.parse
import urllib.request


API_BASE = "https://api.cnb.cool"
RETRYABLE_STATUSES = {408, 429, 500, 502, 503, 504}
UPLOAD_CHUNK_SIZE = 256 * 1024
DEFAULT_SOCKET_TIMEOUT = 60
DEFAULT_UPLOAD_ATTEMPT_TIMEOUT = 180
DEFAULT_MAX_TOTAL_SECONDS = 420


class CnbApiError(RuntimeError):
    def __init__(self, status: int, message: str, body: str = "") -> None:
        super().__init__(f"CNB API error (HTTP {status}): {message}" + (f" | {body}" if body else ""))
        self.status = status
        self.body = body


def _remaining_seconds(deadline: float | None) -> float | None:
    if deadline is None:
        return None
    return deadline - time.monotonic()


def _effective_timeout(requested: float, deadline: float | None, *, label: str) -> float:
    remaining = _remaining_seconds(deadline)
    if remaining is None:
        return requested
    if remaining <= 0:
        raise TimeoutError(f"Exceeded total CNB sync time limit before {label}")
    return max(1.0, min(requested, remaining))


def _retry_sleep(attempt: int, deadline: float | None = None) -> bool:
    delay = min(2 ** attempt, 10)
    remaining = _remaining_seconds(deadline)
    if remaining is not None:
        if remaining <= 2:
            return False
        delay = min(delay, max(0.5, remaining - 1))
    time.sleep(delay)
    return True


def _api_request(
    method: str,
    url: str,
    token: str,
    payload: dict | None = None,
    *,
    timeout: int = DEFAULT_SOCKET_TIMEOUT,
    max_attempts: int = 3,
    allow_404: bool = False,
    deadline: float | None = None,
) -> tuple[int, dict | list | str | None]:
    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/json",
        "User-Agent": "JeekTools-CNB-Release-Sync/1.0",
    }
    data: bytes | None = None
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json"

    last_err: Exception | None = None
    for attempt in range(max_attempts):
        req_timeout = _effective_timeout(timeout, deadline, label=f"{method} {url}")
        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=req_timeout) as resp:
                raw = resp.read().decode("utf-8", errors="replace").strip()
                if not raw:
                    return resp.status, None
                try:
                    return resp.status, json.loads(raw)
                except json.JSONDecodeError:
                    return resp.status, raw
        except urllib.error.HTTPError as e:
            body = e.read().decode("utf-8", errors="replace").strip()
            if allow_404 and e.code == 404:
                return 404, None
            if e.code in RETRYABLE_STATUSES and attempt + 1 < max_attempts:
                print(
                    f"[retry {attempt + 1}/{max_attempts - 1}] {method} {url} -> HTTP {e.code}",
                    file=sys.stderr,
                )
                last_err = CnbApiError(e.code, str(e.reason), body)
                if _retry_sleep(attempt, deadline):
                    continue
                raise last_err from e
            raise CnbApiError(e.code, str(e.reason), body) from e
        except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as e:
            if attempt + 1 < max_attempts:
                print(
                    f"[retry {attempt + 1}/{max_attempts - 1}] {method} {url} -> {e}",
                    file=sys.stderr,
                )
                last_err = e
                if _retry_sleep(attempt, deadline):
                    continue
                raise RuntimeError(f"Request timed out: {method} {url}: {e}") from e
            raise RuntimeError(f"Request failed: {method} {url}: {e}") from e

    assert last_err is not None
    raise last_err


def _put_file_streaming(
    upload_url: str,
    file_path: Path,
    *,
    socket_timeout: int = DEFAULT_SOCKET_TIMEOUT,
    attempt_timeout: int = DEFAULT_UPLOAD_ATTEMPT_TIMEOUT,
    max_attempts: int = 3,
    deadline: float | None = None,
) -> None:
    parsed = urllib.parse.urlsplit(upload_url)
    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        raise ValueError("Invalid presigned upload_url returned by CNB")

    file_size = file_path.stat().st_size
    path_and_query = parsed.path + (f"?{parsed.query}" if parsed.query else "")
    safe_target = f"{parsed.scheme}://{parsed.netloc}{parsed.path}"

    last_err: Exception | None = None
    for attempt in range(max_attempts):
        attempt_deadline = time.monotonic() + attempt_timeout
        effective_deadline = min(attempt_deadline, deadline) if deadline is not None else attempt_deadline
        conn_timeout = _effective_timeout(socket_timeout, effective_deadline, label=f"PUT {file_path.name}")
        conn_cls = http.client.HTTPSConnection if parsed.scheme == "https" else http.client.HTTPConnection
        conn = conn_cls(parsed.netloc, timeout=conn_timeout)
        try:
            conn.putrequest("PUT", path_and_query)
            conn.putheader("Content-Length", str(file_size))
            conn.putheader("Content-Type", "application/octet-stream")
            conn.endheaders()
            with file_path.open("rb") as f:
                while True:
                    chunk_timeout = _effective_timeout(
                        socket_timeout, effective_deadline, label=f"uploading {file_path.name}"
                    )
                    if conn.sock is not None:
                        conn.sock.settimeout(chunk_timeout)
                    chunk = f.read(UPLOAD_CHUNK_SIZE)
                    if not chunk:
                        break
                    conn.send(chunk)
            resp_timeout = _effective_timeout(
                socket_timeout, effective_deadline, label=f"response for {file_path.name}"
            )
            if conn.sock is not None:
                conn.sock.settimeout(resp_timeout)
            resp = conn.getresponse()
            body = resp.read().decode("utf-8", errors="replace").strip()
            if 200 <= resp.status < 300:
                return
            if resp.status in RETRYABLE_STATUSES and attempt + 1 < max_attempts:
                print(
                    f"[retry {attempt + 1}/{max_attempts - 1}] PUT {safe_target} -> HTTP {resp.status}",
                    file=sys.stderr,
                )
                last_err = CnbApiError(resp.status, resp.reason, body)
                if _retry_sleep(attempt, deadline):
                    continue
                raise last_err
            raise CnbApiError(resp.status, f"PUT {safe_target} failed: {resp.reason}", body)
        except (http.client.HTTPException, TimeoutError, OSError) as e:
            if attempt + 1 < max_attempts and (_remaining_seconds(deadline) is None or _remaining_seconds(deadline) > 2):
                print(
                    f"[retry {attempt + 1}/{max_attempts - 1}] PUT {safe_target} -> {e}",
                    file=sys.stderr,
                )
                last_err = e
                if _retry_sleep(attempt, deadline):
                    continue
            raise RuntimeError(f"Upload failed for {file_path.name} -> {safe_target}: {e}") from e
        finally:
            conn.close()

    assert last_err is not None
    raise last_err


def _resolve_verify_url(verify_url: str, *, ttl: int = 0) -> str:
    if verify_url.startswith("http://") or verify_url.startswith("https://"):
        full = verify_url
    else:
        full = API_BASE.rstrip("/") + "/" + verify_url.lstrip("/")

    parts = urllib.parse.urlsplit(full)
    query = urllib.parse.parse_qsl(parts.query, keep_blank_values=True)
    if not any(k == "ttl" for k, _ in query):
        query.append(("ttl", str(ttl)))
    return urllib.parse.urlunsplit(
        (parts.scheme, parts.netloc, parts.path, urllib.parse.urlencode(query), parts.fragment)
    )


def ensure_release(
    *,
    repo: str,
    token: str,
    tag: str,
    name: str,
    body: str,
    target_commitish: str,
    make_latest: str,
    prerelease: bool,
    skip_metadata_if_exists: bool = False,
    deadline: float | None = None,
) -> str:
    tag_quoted = urllib.parse.quote(tag, safe="")
    get_url = f"{API_BASE}/{repo}/-/releases/tags/{tag_quoted}"
    status, existing = _api_request("GET", get_url, token, allow_404=True, deadline=deadline)

    if status == 200 and isinstance(existing, dict) and existing.get("id"):
        release_id = str(existing["id"])
        if skip_metadata_if_exists:
            print(f"CNB release '{tag}' already exists (id={release_id}); keeping existing metadata.")
            return release_id
        print(f"CNB release '{tag}' already exists (id={release_id}); updating metadata.")
        patch_url = f"{API_BASE}/{repo}/-/releases/{urllib.parse.quote(release_id, safe='')}"
        _api_request(
            "PATCH",
            patch_url,
            token,
            payload={
                "name": name,
                "body": body,
                "draft": False,
                "prerelease": prerelease,
                "make_latest": make_latest,
            },
            deadline=deadline,
        )
        return release_id

    print(f"Creating CNB release '{tag}' on {repo} (target={target_commitish}, make_latest={make_latest})...")
    create_url = f"{API_BASE}/{repo}/-/releases"
    try:
        _, created = _api_request(
            "POST",
            create_url,
            token,
            payload={
                "tag_name": tag,
                "target_commitish": target_commitish,
                "name": name,
                "body": body,
                "draft": False,
                "prerelease": prerelease,
                "make_latest": make_latest,
            },
            deadline=deadline,
        )
    except CnbApiError as e:
        if e.status in (400, 409, 422):
            status2, existing2 = _api_request("GET", get_url, token, allow_404=True, deadline=deadline)
            if status2 == 200 and isinstance(existing2, dict) and existing2.get("id"):
                release_id = str(existing2["id"])
                print(f"CNB release '{tag}' created concurrently (id={release_id}); reusing it.")
                return release_id
        raise

    if not isinstance(created, dict) or not created.get("id"):
        raise RuntimeError(f"Unexpected create release response: {created!r}")
    release_id = str(created["id"])
    print(f"Created CNB release '{tag}' (id={release_id}).")
    return release_id


def upload_asset(
    *,
    repo: str,
    token: str,
    release_id: str,
    file_path: Path,
    ttl: int = 0,
    upload_timeout: int = DEFAULT_UPLOAD_ATTEMPT_TIMEOUT,
    deadline: float | None = None,
) -> None:
    if not file_path.is_file():
        raise FileNotFoundError(f"Release asset not found: {file_path}")

    started = time.monotonic()
    size = file_path.stat().st_size
    asset_name = file_path.name
    print(f"Uploading asset '{asset_name}' ({size:,} bytes)...")

    url_endpoint = f"{API_BASE}/{repo}/-/releases/{urllib.parse.quote(release_id, safe='')}/asset-upload-url"
    _, upload_info = _api_request(
        "POST",
        url_endpoint,
        token,
        payload={
            "asset_name": asset_name,
            "size": size,
            "overwrite": True,
            "ttl": ttl,
        },
        deadline=deadline,
    )
    if not isinstance(upload_info, dict) or not upload_info.get("upload_url") or not upload_info.get("verify_url"):
        raise RuntimeError(f"Unexpected asset-upload-url response: {upload_info!r}")

    _put_file_streaming(
        str(upload_info["upload_url"]),
        file_path,
        attempt_timeout=upload_timeout,
        deadline=deadline,
    )

    verify_url = _resolve_verify_url(str(upload_info["verify_url"]), ttl=ttl)
    _api_request("POST", verify_url, token, deadline=deadline)
    elapsed = time.monotonic() - started
    print(f"Confirmed asset '{asset_name}' in {elapsed:.1f}s.")


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Sync a release and assets to a CNB mirror repository.")
    parser.add_argument("--repo", default=os.environ.get("CNB_REPO", ""), help="CNB repo slug, e.g. org/repo")
    parser.add_argument("--tag", required=True, help="Release tag name")
    parser.add_argument("--name", required=True, help="Release title")
    parser.add_argument("--body", default=None, help="Inline release body text")
    parser.add_argument("--body-file", type=Path, default=None, help="Path to release notes file (UTF-8)")
    parser.add_argument("--target-commitish", default="main", help="Target branch or commit in CNB mirror repo")
    parser.add_argument(
        "--make-latest",
        choices=("true", "false", "legacy"),
        default="false",
        help="Whether to mark this release as latest on CNB",
    )
    parser.add_argument("--prerelease", action="store_true", help="Mark release as prerelease")
    parser.add_argument("--ttl", type=int, default=0, help="Asset retention days (0 = permanent)")
    parser.add_argument(
        "--file",
        dest="files",
        action="append",
        default=[],
        type=Path,
        help="Asset file to upload (may be repeated)",
    )
    parser.add_argument(
        "--skip-if-no-token",
        action="store_true",
        help="Exit 0 with a notice when CNB_TOKEN is unset (useful for forks)",
    )
    parser.add_argument(
        "--skip-metadata-if-exists",
        action="store_true",
        help="Keep existing release title/body when the fixed release already exists",
    )
    parser.add_argument(
        "--upload-timeout",
        type=int,
        default=DEFAULT_UPLOAD_ATTEMPT_TIMEOUT,
        help="Per-attempt wall-clock timeout in seconds for each asset upload (default: 180)",
    )
    parser.add_argument(
        "--max-total-seconds",
        type=int,
        default=DEFAULT_MAX_TOTAL_SECONDS,
        help="Overall wall-clock time budget in seconds for the whole sync (0 = unlimited, default: 420)",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(line_buffering=True)
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(line_buffering=True)

    args = parse_args(argv if argv is not None else sys.argv[1:])

    token = os.environ.get("CNB_TOKEN", "").strip()
    if not token:
        if args.skip_if_no_token:
            print("CNB_TOKEN is not set; skipping CNB release sync.")
            return 0
        print("Error: CNB_TOKEN environment variable is required.", file=sys.stderr)
        return 1

    repo = args.repo.strip().strip("/")
    if not repo or "/" not in repo:
        print("Error: --repo (or CNB_REPO) must be in 'org/repo' format.", file=sys.stderr)
        return 1

    if args.body_file is not None:
        body = args.body_file.read_text(encoding="utf-8")
    elif args.body is not None:
        body = args.body
    else:
        body = ""

    for file_path in args.files:
        if not file_path.is_file():
            print(f"Error: asset file does not exist: {file_path}", file=sys.stderr)
            return 1

    deadline = time.monotonic() + args.max_total_seconds if args.max_total_seconds > 0 else None

    release_id = ensure_release(
        repo=repo,
        token=token,
        tag=args.tag,
        name=args.name,
        body=body,
        target_commitish=args.target_commitish,
        make_latest=args.make_latest,
        prerelease=args.prerelease,
        skip_metadata_if_exists=args.skip_metadata_if_exists,
        deadline=deadline,
    )

    for file_path in args.files:
        upload_asset(
            repo=repo,
            token=token,
            release_id=release_id,
            file_path=file_path,
            ttl=args.ttl,
            upload_timeout=args.upload_timeout,
            deadline=deadline,
        )

    print(f"Done: https://cnb.cool/{repo}/-/releases/tag/{urllib.parse.quote(args.tag, safe='')}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
