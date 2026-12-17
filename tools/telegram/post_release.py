"""Пост о выпуске в Telegram-канал: примечания выпуска в разметке Telegram.

Зовётся из .github/workflows/telegram-release.yml. Берёт текст выпуска —
тот, что release.cmd собрал из docs/release-notes.md и подвала с хэшами, —
и переводит его в HTML, который понимает Bot API: Telegram не читает
Markdown GitHub (## заголовки, **жирный**).

Пост короткий (владелец, 26.09): разделы и заголовки пунктов, без пояснений,
и ссылка на выпуск, где полный текст, хэши и архив. Хвост «Чем это собрано
и как сверить» в пост не идёт вовсе.

Запуск руками, без отправки:
    RELEASE_BODY="$(cat notes.md)" RELEASE_TAG=v0.8.7 python post_release.py --dry-run

Переменные: RELEASE_BODY, RELEASE_TAG, RELEASE_URL, TELEGRAM_BOT_TOKEN,
TELEGRAM_CHAT_ID. Токен никуда не печатается — ни в вывод, ни в ошибку.
"""

import html
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

# Предел Bot API на одно сообщение, в символах.
LIMIT = 4096

FOOTER = "## Чем это собрано"

# Картинка выпуска (с 1.3.0, 03.11): docs/release-cards/<версия>.png в
# репозитории, над текстом поста. Фото с подписью, если текст влезает
# в подпись (у Bot API — до 1024 видимых знаков; пост 1.3.0 — 924), иначе
# сообщение с крупным превью картинки над текстом: подпись длиннее Telegram
# отвергает. Ссылка — на raw.githubusercontent: там картинка отдаётся как
# image/png, а вложение выпуска — как application/octet-stream. Вложением
# выпуска её не кладём ещё и потому, что DownloadStats считает скачивания
# всех вложений.
CARDS = "docs/release-cards"
RAW = "https://raw.githubusercontent.com/RixyPow/netzapret/master/"
CODEBERG_RELEASES = "https://codeberg.org/RixyPow/netzapret/releases/tag/"
CAPTION = 1024

# Кнопка под постом (владелец 15.10: «добавь кнопку поддержать в чейнджлоги
# на гитхабе и в тг»). Та же ссылка, что About.Support в программе: сменится
# донат — менять и здесь.
DONATE_URL = "https://t.me/tribute/app?startapp=g6vq"


def inline(text: str) -> str:
    """Экранирует HTML и переводит **жирный** и `код` в теги Telegram."""
    text = html.escape(text, quote=False)
    text = re.sub(r"\*\*(.+?)\*\*", r"<b>\1</b>", text)
    text = re.sub(r"`([^`]+)`", r"<code>\1</code>", text)
    return text


def convert(body: str) -> list[str]:
    """
    Примечания выпуска — коротко: разделы и заголовки пунктов, без пояснений.

    Владелец 26.09: пост с полным текстом в канале выглядел громадой. От
    пункта «**Свои DNS.** В разделе «DNS» можно…» остаётся «• Свои DNS»,
    а всё остальное — по ссылке на выпуск. Абзацы без жирного начала —
    пояснения, в пост не идут.
    """
    notes = body.split(FOOTER, 1)[0]

    # Абзац поста — раздел (## …) со всем, что под ним: заголовок сразу
    # над списком. С 0.14.0 разделы — части программы («## Десинк»), а вид
    # изменений под ними — «### Новое:», «### Исправления:», «### Удаления:»;
    # он идёт строкой курсивом внутри абзаца раздела. В чейнджлогах до 0.14.0
    # «## Новое:» — сам раздел, и пост выходит прежним.
    groups: list[list[str]] = []

    def add(line: str, new_group: bool = False) -> None:
        if new_group or not groups:
            groups.append([])
        groups[-1].append(line)

    for raw in re.split(r"\n\s*\n", notes.replace("\r\n", "\n")):
        block = raw.strip()

        if not block:
            continue

        # «# Что нового» — заголовок самих примечаний; в посте его место
        # занимает название выпуска.
        if block.startswith("# "):
            continue

        if block.startswith("### "):
            add(f"<i>{inline(heading(block[4:]))}</i>")
            continue

        if block.startswith("## "):
            add(f"<b>{inline(heading(block[3:]))}</b>", new_group=True)
            continue

        lead = re.match(r"\*\*(.+?)\*\*", block)

        if lead:
            add("• " + inline(lead.group(1).strip().rstrip(".")))

    return ["\n".join(group) for group in groups]


def heading(text: str) -> str:
    """Заголовок без нумерации и двоеточия: «1.1 Новое:» — «Новое»."""
    return re.sub(r"^\d+(\.\d+)*\.?\s+", "", text.strip()).rstrip(":").strip()


def compose(body: str, tag: str, url: str, mirror_url: str | None = None) -> str:
    version = tag.lstrip("v")
    head = f"<b>NetZapret {html.escape(version)}</b>"

    # Хэш архива — на странице выпуска, в канале он только добавлял длины.
    link_line = f'<a href="{html.escape(url, quote=True)}">Полный список изменений и скачивание — на GitHub</a>'
    if mirror_url:
        link_line += f' · <a href="{html.escape(mirror_url, quote=True)}">зеркало на Codeberg</a>'
    tail = [link_line]

    blocks = convert(body)
    ending = "\n\n".join(tail)

    # Не влезает — режем по абзацам, а не посреди тега: разорванный <b>
    # Telegram отвергнет всё сообщение целиком.
    while blocks:
        text = "\n\n".join([head, *blocks, ending])

        if len(text) <= LIMIT:
            return text

        blocks.pop()
        ending = "…полностью — на GitHub.\n\n" + "\n\n".join(tail)

    return "\n\n".join([head, ending])


def card(tag: str) -> str | None:
    """Адрес картинки выпуска, если она лежит в репозитории; иначе None."""
    path = f"{CARDS}/{tag.lstrip('v')}.png"
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")

    return RAW + path if os.path.isfile(os.path.join(root, path)) else None


def visible(text: str) -> int:
    """Длина текста так, как её считает Telegram: без тегов разметки."""
    return len(html.unescape(re.sub(r"<[^>]+>", "", text)))


def as_photo(text: str, picture: str | None) -> bool:
    """Идёт ли пост фото с подписью, а не сообщением."""
    return picture is not None and visible(text) <= CAPTION


def send(text: str, picture: str | None) -> None:
    token = os.environ["TELEGRAM_BOT_TOKEN"]
    chat = os.environ["TELEGRAM_CHAT_ID"]

    fields = {
        "chat_id": chat,
        "parse_mode": "HTML",
        # Кнопка под сообщением, а не ссылка в тексте: так её видно сразу,
        # и пост не удлиняется.
        "reply_markup": json.dumps({"inline_keyboard": [[{"text": "💛 Поддержать", "url": DONATE_URL}]]}),
    }

    if as_photo(text, picture):
        method = "sendPhoto"
        fields |= {"photo": picture, "caption": text}
    else:
        # Без картинки превью выключено, как прежде: иначе Telegram развернул
        # бы ссылку на выпуск карточкой GitHub под текстом.
        method = "sendMessage"
        fields |= {
            "text": text,
            "link_preview_options": json.dumps(
                {"url": picture, "prefer_large_media": True, "show_above_text": True}
                if picture
                else {"is_disabled": True}),
        }

    data = urllib.parse.urlencode(fields).encode()
    request = urllib.request.Request(f"https://api.telegram.org/bot{token}/{method}", data=data)

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            answer = json.load(response)
    except urllib.error.HTTPError as error:
        # Описание ошибки от Telegram — без адреса запроса: в нём токен.
        try:
            answer = json.load(error)
        except ValueError:
            answer = {"description": f"HTTP {error.code}"}

    if not answer.get("ok"):
        sys.exit(f"Telegram отказал: {answer.get('description', 'без объяснения')}")

    print("Отправлено в", chat)


def main() -> None:
    body = os.environ.get("RELEASE_BODY", "")
    tag = os.environ.get("RELEASE_TAG", "")
    url = os.environ.get("RELEASE_URL") or f"https://github.com/RixyPow/netzapret/releases/tag/{tag}"
    raw_mirror = os.environ.get("MIRROR_URL", "").strip()
    mirror_url: str | None = (
        None
        if raw_mirror.lower() == "none"
        else (raw_mirror or (f"{CODEBERG_RELEASES}{urllib.parse.quote(tag, safe='')}" if tag else None))
    )

    if not body.strip() or not tag:
        sys.exit("Нет текста выпуска или тега — отправлять нечего.")

    text = compose(body, tag, url, mirror_url)
    picture = card(tag)

    if "--dry-run" in sys.argv:
        way = "фото с подписью" if as_photo(text, picture) else "превью над текстом" if picture else "нет"
        print(f"[картинка: {picture or 'нет'} — {way}]\n")
        print(text)
        print(f"\n[кнопка под постом: 💛 Поддержать → {DONATE_URL}]")
        print(f"[{len(text)} символов из {LIMIT}, видимых {visible(text)}, подпись — до {CAPTION}]")
        return

    send(text, picture)


if __name__ == "__main__":
    main()
