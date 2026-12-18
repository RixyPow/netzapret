"""Публикация выпуска NetZapret на зеркало Codeberg (Forgejo API).

Вызывается из release.cmd после успешного создания релиза на GitHub (если задана
переменная среды CODEBERG_TOKEN или лежит файл config/codeberg.token), либо вручную:

    py -3 tools/mirror/publish_codeberg.py --tag v1.12.0 --zip dist/NetZapret-1.12.0.zip --notes dist/notes.md --push-git

Что делает:
1. При --push-git отправляет текущую ветку и тег в remote codeberg (если настроен).
2. Создаёт выпуск по тегу на https://codeberg.org/RixyPow/netzapret (или берёт существующий).
3. Потоково загружает .zip-архив во вложения выпуска (по 1 МБ, без чтения всего файла в память).
4. Удаляет старые .zip-вложения у выпусков старше последних --keep (по умолчанию 6),
   чтобы уверенно держаться в стандартной квоте Codeberg 1,5 ГБ на вложения;
   сами теги и тексты примечаний при этом сохраняются.

Токен никуда не печатается — ни в вывод, ни в сообщения об ошибках.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
import subprocess
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request
import uuid

HOST = "codeberg.org"
DEFAULT_REPO = "RixyPow/netzapret"
DEFAULT_KEEP = 6
USER_AGENT = "NetZapret-Mirror/1.0"
CHUNK_BYTES = 1024 * 1024


def project_root() -> str:
    return os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))


def load_token(token_file: str | None) -> str | None:
    env_token = os.environ.get("CODEBERG_TOKEN", "").strip()
    if env_token:
        return env_token

    path = token_file or os.path.join(project_root(), "config", "codeberg.token")
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as handle:
            value = handle.read().strip()
        if value:
            return value

    return None


def api_request(
    method: str,
    path: str,
    token: str,
    payload: dict | None = None,
    timeout: int = 30,
) -> tuple[int, dict | list | None, str]:
    url = f"https://{HOST}{path}"
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    headers = {
        "Authorization": f"token {token}",
        "User-Agent": USER_AGENT,
        "Accept": "application/json",
    }
    if data is not None:
        headers["Content-Type"] = "application/json"

    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
            parsed = json.loads(raw) if raw.strip() else None
            return resp.status, parsed, raw
    except urllib.error.HTTPError as err:
        raw = err.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw) if raw.strip() else None
        except ValueError:
            parsed = None
        return err.code, parsed, raw


def upload_asset_streaming(repo: str, release_id: int, file_path: str, token: str) -> dict:
    filename = os.path.basename(file_path)
    file_size = os.path.getsize(file_path)
    boundary = f"----NetZapretMirror{uuid.uuid4().hex}"

    header_part = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="attachment"; filename="{filename}"\r\n'
        f"Content-Type: application/zip\r\n\r\n"
    ).encode("utf-8")
    footer_part = f"\r\n--{boundary}--\r\n".encode("utf-8")
    total_length = len(header_part) + file_size + len(footer_part)

    query = urllib.parse.urlencode({"name": filename})
    path = f"/api/v1/repos/{repo}/releases/{release_id}/assets?{query}"

    conn = http.client.HTTPSConnection(HOST, timeout=300)
    try:
        conn.putrequest("POST", path)
        conn.putheader("Authorization", f"token {token}")
        conn.putheader("User-Agent", USER_AGENT)
        conn.putheader("Accept", "application/json")
        conn.putheader("Content-Type", f"multipart/form-data; boundary={boundary}")
        conn.putheader("Content-Length", str(total_length))
        conn.endheaders()

        conn.send(header_part)

        sent = 0
        next_mark = 15
        with open(file_path, "rb") as handle:
            while True:
                chunk = handle.read(CHUNK_BYTES)
                if not chunk:
                    break
                conn.send(chunk)
                sent += len(chunk)
                if file_size > 0:
                    pct = int(sent * 100 / file_size)
                    if pct >= next_mark:
                        print(f"  загрузка {filename}: {pct}% ({sent / 1048576:.1f} / {file_size / 1048576:.1f} МБ)")
                        while next_mark <= pct:
                            next_mark += 15

        conn.send(footer_part)

        resp = conn.getresponse()
        raw = resp.read().decode("utf-8", errors="replace")
        if resp.status not in (200, 201):
            raise RuntimeError(f"Codeberg отклонил загрузку вложения (HTTP {resp.status}): {raw[:300]}")

        return json.loads(raw) if raw.strip() else {}
    finally:
        conn.close()


_ACTIVE_TOKEN = ""


def run_git_with_token(root: str, args: list[str], username: str, token: str) -> None:
    """Запускает git с токеном через временный Python credential.helper (stdin, без cmd.exe и утечки в argv)."""
    fd, helper_path = tempfile.mkstemp(prefix="nz-cb-cred-", suffix=".py")
    try:
        script = (
            "import os, sys\n"
            "if len(sys.argv) < 2 or sys.argv[1] != 'get':\n"
            "    sys.exit(0)\n"
            "fields = {}\n"
            "for line in sys.stdin:\n"
            "    line = line.strip()\n"
            "    if '=' in line:\n"
            "        k, v = line.split('=', 1)\n"
            "        fields[k] = v\n"
            "if fields.get('protocol') == 'https' and fields.get('host', '').lower() == os.environ['CODEBERG_GIT_HOST'].lower():\n"
            "    sys.stdout.write(f\"username={os.environ['CODEBERG_GIT_USER']}\\n\")\n"
            "    sys.stdout.write(f\"password={os.environ['CODEBERG_GIT_TOKEN']}\\n\")\n"
        )
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(script)

        env = os.environ.copy()
        env["GIT_TERMINAL_PROMPT"] = "0"
        env["GCM_INTERACTIVE"] = "never"
        env["CODEBERG_GIT_HOST"] = HOST
        env["CODEBERG_GIT_USER"] = username
        env["CODEBERG_GIT_TOKEN"] = token

        py_exec = sys.executable.replace("\\", "/")
        helper_posix = helper_path.replace("\\", "/")

        # Отключаем локальный credential.helper и задаём одноразовый Python-скрипт только для HOST.
        cmd = [
            "git",
            "-C",
            root,
            "-c",
            "credential.helper=",
            "-c",
            f'credential.helper=!"{py_exec}" "{helper_posix}"',
            *args,
        ]
        result = subprocess.run(cmd, env=env, capture_output=True, text=True)
        if result.returncode != 0:
            detail = (result.stderr or result.stdout or "").strip()
            # На всякий случай вычищаем токен, если git повторил бы что-то неожиданное.
            if token:
                detail = detail.replace(token, "<hidden>")
            raise RuntimeError(f"git {' '.join(args)} завершился с кодом {result.returncode}: {detail[:300]}")
    finally:
        try:
            os.remove(helper_path)
        except OSError:
            pass


def push_git_mirror(root: str, remote: str, repo: str, token: str, tag: str | None, push_all_tags: bool = False) -> None:
    check = subprocess.run(
        ["git", "-C", root, "remote", "get-url", remote],
        capture_output=True,
        text=True,
    )
    if check.returncode != 0:
        print(f"Remote '{remote}' не настроен — пропуск git push.")
        return

    username = repo.split("/", 1)[0]
    branch = subprocess.run(
        ["git", "-C", root, "rev-parse", "--abbrev-ref", "HEAD"],
        capture_output=True,
        text=True,
        check=True,
    ).stdout.strip()

    print(f"Отправка ветки {branch} в remote '{remote}'...")
    run_git_with_token(root, ["push", remote, branch], username, token)

    if push_all_tags:
        print(f"Отправка тегов в remote '{remote}'...")
        run_git_with_token(root, ["push", remote, "--tags"], username, token)
    elif tag:
        # Убеждаемся, что локальный тег существует (gh release create создаёт его на GitHub, локально может не быть).
        tag_check = subprocess.run(
            ["git", "-C", root, "rev-parse", "--verify", f"refs/tags/{tag}"],
            capture_output=True,
            text=True,
        )
        if tag_check.returncode != 0:
            subprocess.run(["git", "-C", root, "fetch", "--quiet", "origin", "tag", tag], check=False)

        print(f"Отправка тега {tag} в remote '{remote}'...")
        run_git_with_token(root, ["push", remote, f"refs/tags/{tag}"], username, token)


def prune_old_archives(repo: str, token: str, keep: int, dry_run: bool) -> int:
    if keep <= 0:
        return 0

    status, data, raw = api_request("GET", f"/api/v1/repos/{repo}/releases?limit=50", token)
    if status != 200 or not isinstance(data, list):
        print(f"Не удалось получить список релизов для чистки квоты (HTTP {status}): {raw[:200]}")
        return 0

    stable_with_zip = [
        rel
        for rel in data
        if not rel.get("draft")
        and any((a.get("name") or "").lower().endswith(".zip") for a in (rel.get("assets") or []))
    ]

    if len(stable_with_zip) <= keep:
        return 0

    removed = 0
    for rel in stable_with_zip[keep:]:
        rel_id = rel["id"]
        rel_tag = rel.get("tag_name", str(rel_id))
        for asset in rel.get("assets") or []:
            name = asset.get("name") or ""
            if not name.lower().endswith(".zip"):
                continue

            if dry_run:
                print(f"[dry-run] удалил бы старое вложение {rel_tag}/{name} (сверх лимита {keep})")
                removed += 1
                continue

            del_status, _, del_raw = api_request(
                "DELETE",
                f"/api/v1/repos/{repo}/releases/{rel_id}/assets/{asset['id']}",
                token,
            )
            if del_status in (200, 204):
                print(f"Очищено старое вложение для квоты Codeberg: {rel_tag}/{name}")
                removed += 1
            else:
                print(f"Не удалось удалить {rel_tag}/{name} (HTTP {del_status}): {del_raw[:200]}")

    return removed


def main() -> int:
    parser = argparse.ArgumentParser(description="Публикация выпуска NetZapret на зеркало Codeberg.")
    parser.add_argument("--repo", default=DEFAULT_REPO, help=f"Репозиторий Codeberg (по умолчанию {DEFAULT_REPO}).")
    parser.add_argument("--remote", default="codeberg", help="Имя git remote для --push-git (по умолчанию codeberg).")
    parser.add_argument("--tag", help="Тег выпуска, например v1.12.0.")
    parser.add_argument("--zip", dest="zip_path", help="Путь к архиву NetZapret-X.Y.Z.zip.")
    parser.add_argument("--notes", dest="notes_path", help="Путь к файлу примечаний выпуска (UTF-8).")
    parser.add_argument("--keep", type=int, default=DEFAULT_KEEP, help=f"Сколько последних .zip хранить (по умолчанию {DEFAULT_KEEP}).")
    parser.add_argument("--token-file", help="Путь к файлу с токеном Codeberg (по умолчанию config/codeberg.token).")
    parser.add_argument("--push-git", action="store_true", help="Отправить текущую ветку и тег в remote codeberg.")
    parser.add_argument("--push-all-tags", action="store_true", help="При --push-git отправить все локальные теги.")
    parser.add_argument("--push-only", action="store_true", help="Только отправить текущую ветку (и теги при --push-all-tags) в remote codeberg.")
    parser.add_argument("--prune-only", action="store_true", help="Только очистить старые .zip сверх --keep.")
    parser.add_argument("--dry-run", action="store_true", help="Показать план без отправки на Codeberg.")
    args = parser.parse_args()

    global _ACTIVE_TOKEN
    token = load_token(args.token_file)
    _ACTIVE_TOKEN = token or ""
    if not token and not args.dry_run:
        print("Нет токена Codeberg: задайте CODEBERG_TOKEN или создайте config/codeberg.token.", file=sys.stderr)
        return 2

    if args.push_only:
        if args.dry_run:
            print(f"[dry-run] push-only в remote '{args.remote}', all_tags={args.push_all_tags}")
            return 0
        assert token is not None
        push_git_mirror(project_root(), args.remote, args.repo, token, tag=args.tag, push_all_tags=args.push_all_tags)
        print("Git-зеркало Codeberg обновлено.")
        return 0

    if args.prune_only:
        if args.dry_run and not token:
            print(f"[dry-run] prune-only для {args.repo}, keep={args.keep}")
            return 0
        prune_old_archives(args.repo, token or "", args.keep, args.dry_run)
        return 0

    if not args.tag or not args.zip_path:
        parser.error("Нужны аргументы --tag и --zip (либо --prune-only).")

    if not os.path.isfile(args.zip_path):
        print(f"Архив не найден: {args.zip_path}", file=sys.stderr)
        return 1

    notes = ""
    if args.notes_path:
        if not os.path.isfile(args.notes_path):
            print(f"Файл примечаний не найден: {args.notes_path}", file=sys.stderr)
            return 1
        with open(args.notes_path, "r", encoding="utf-8") as handle:
            notes = handle.read()

    tag = args.tag.strip()
    version = tag.lstrip("vV")
    title = f"NetZapret {version}"
    prerelease = "-" in version
    asset_name = os.path.basename(args.zip_path)
    zip_mb = os.path.getsize(args.zip_path) / 1048576.0

    if args.dry_run:
        print(f"[dry-run] Репозиторий: https://{HOST}/{args.repo}")
        print(f"[dry-run] Тег: {tag}, заголовок: {title}, prerelease={prerelease}")
        print(f"[dry-run] Архив: {asset_name} ({zip_mb:.1f} МБ), примечаний: {len(notes)} знаков")
        print(f"[dry-run] Хранить последних архивов: {args.keep}, push_git={args.push_git}")
        return 0

    assert token is not None

    if args.push_git:
        push_git_mirror(project_root(), args.remote, args.repo, token, tag=tag, push_all_tags=args.push_all_tags)

    # 1. Ищем существующий релиз по тегу или создаём новый.
    encoded_tag = urllib.parse.quote(tag, safe="")
    status, existing, raw = api_request("GET", f"/api/v1/repos/{args.repo}/releases/tags/{encoded_tag}", token)

    if status == 200 and isinstance(existing, dict):
        release = existing
        print(f"Выпуск {tag} уже есть на Codeberg (id={release['id']}).")
    elif status == 404:
        create_payload = {
            "tag_name": tag,
            "name": title,
            "body": notes,
            "draft": False,
            "prerelease": prerelease,
        }
        c_status, created, c_raw = api_request("POST", f"/api/v1/repos/{args.repo}/releases", token, create_payload)
        if c_status not in (200, 201) or not isinstance(created, dict):
            print(f"Не удалось создать выпуск {tag} на Codeberg (HTTP {c_status}): {c_raw[:300]}", file=sys.stderr)
            return 1
        release = created
        print(f"Создан выпуск {tag} на Codeberg (id={release['id']}).")
    else:
        print(f"Codeberg вернул HTTP {status} при проверке выпуска {tag}: {raw[:300]}", file=sys.stderr)
        return 1

    # 2. Загружаем .zip, если его ещё нет среди вложений.
    existing_assets = release.get("assets") or []
    already = next((a for a in existing_assets if (a.get("name") or "").lower() == asset_name.lower()), None)
    if already is not None:
        print(f"Вложение {asset_name} уже загружено на Codeberg.")
    else:
        print(f"Загрузка {asset_name} ({zip_mb:.1f} МБ) на Codeberg...")
        uploaded = upload_asset_streaming(args.repo, int(release["id"]), args.zip_path, token)
        print(f"Готово: {uploaded.get('browser_download_url') or asset_name}")

    # 3. Удерживаем квоту в пределах 1,5 ГБ, убирая .zip со старых релизов.
    prune_old_archives(args.repo, token, args.keep, dry_run=False)
    print(f"Зеркало Codeberg обновлено: https://{HOST}/{args.repo}/releases/tag/{tag}")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        # Никогда не печатаем аргументы заголовков или токен.
        msg = str(exc)
        for secret in (_ACTIVE_TOKEN, os.environ.get("CODEBERG_TOKEN", "")):
            if secret:
                msg = msg.replace(secret, "<hidden>")
        print(f"Ошибка публикации на Codeberg ({type(exc).__name__}): {msg}", file=sys.stderr)
        sys.exit(1)
