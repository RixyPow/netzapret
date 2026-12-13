# NetZapret

[![Скачиваний](https://img.shields.io/github/downloads/RixyPow/netzapret/total?label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D0%B9)](https://github.com/RixyPow/netzapret/releases)
[![Скачиваний последней версии](https://img.shields.io/github/downloads/RixyPow/netzapret/latest/total?label=%D0%BF%D0%BE%D1%81%D0%BB%D0%B5%D0%B4%D0%BD%D0%B5%D0%B9%20%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D0%B8)](https://github.com/RixyPow/netzapret/releases/latest)
[![Последний выпуск](https://img.shields.io/github/v/release/RixyPow/netzapret?label=%D0%B2%D1%8B%D0%BF%D1%83%D1%81%D0%BA)](https://github.com/RixyPow/netzapret/releases/latest)
[![Звёзды](https://img.shields.io/github/stars/RixyPow/netzapret?label=%D0%B7%D0%B2%D1%91%D0%B7%D0%B4&style=flat)](https://github.com/RixyPow/netzapret/stargazers)<br>
[![Телеграм-канал](https://img.shields.io/badge/%D1%82%D0%B5%D0%BB%D0%B5%D0%B3%D1%80%D0%B0%D0%BC-%D0%BA%D0%B0%D0%BD%D0%B0%D0%BB-26A5E4?logo=telegram&logoColor=white)](https://t.me/netzapret23)
[![Вики](https://img.shields.io/badge/%D0%B2%D0%B8%D0%BA%D0%B8-%D0%B1%D0%B0%D0%B7%D0%B0%20%D0%B7%D0%BD%D0%B0%D0%BD%D0%B8%D0%B9-6E56CF?logo=bookstack&logoColor=white)](https://github.com/RixyPow/netzapret-wiki)
[![Поддержать](https://img.shields.io/badge/%D0%BF%D0%BE%D0%B4%D0%B4%D0%B5%D1%80%D0%B6%D0%B0%D1%82%D1%8C-Tribute-26A5E4)](https://t.me/tribute/app?startapp=g6vq)
[![VirusTotal](https://img.shields.io/badge/VirusTotal-1.11.0-394EFF?logo=virustotal&logoColor=white)](https://www.virustotal.com/gui/file/8221c955b47177823e7604b83d4f6de7441bbc85af5a56d8e1781a1765c588e5?nocache=1)

<a href="https://trendshift.io/repositories/288100?utm_source=repository-badge&amp;utm_medium=badge&amp;utm_campaign=badge-repository-288100" target="_blank" rel="noopener noreferrer"><img src="https://trendshift.io/api/badge/repositories/288100" alt="RixyPow%2Fnetzapret | Trendshift" width="250" height="55"/></a>

**YouTube, Discord, Telegram, игры и точечный VPN для Windows — в одном окне.**

Десинк (**Zapret 2 / `winws2`**) чинит замедления и блокировки напрямую без потери скорости, VPN (**`sing-box`**) открывает то, что закрыто по IP или по стране, — а **NetZapret** решает, что куда пустить, **не ломая банки, Госуслуги и друг друга**.

### [⬇ Скачать установщик для Windows 10 / 11 (141 КБ)](https://github.com/RixyPow/netzapret/releases/download/installer-v1.0.0/NetZapret-Setup.exe)

Сам скачает актуальную версию, сверит `SHA-256`, поставит в `%LOCALAPPDATA%\NetZapret` (вне OneDrive), создаст ярлыки и запустит программу ([исходники](installer/) · [отчёт VirusTotal](https://www.virustotal.com/gui/file/8fc653ba5dc5aeb90b3bb5060a1ee0eb3b5dfdbf8300d34511d74975c2533fed?nocache=1) · [SHA-256](https://github.com/RixyPow/netzapret/releases/tag/installer-v1.0.0)).

Нужен портативный вариант без установщика? **[⬇ Скачать архив NetZapret .zip](https://github.com/RixyPow/netzapret/releases/latest)** — распаковать и запустить `NetZapret.exe`.  
Подписка VPN **не обязательна**: без неё работают десинк, бесплатный Cloudflare WARP и встроенный прокси для Telegram с фото и видео.

<img width="1544" height="913" alt="Главное окно NetZapret" src="https://github.com/user-attachments/assets/c7935d26-d1be-4d6a-b341-464af37f9016" />

---

## Чем отличается от батников и обычного VPN

| Задача | Батники Zapret | Обычный VPN | **NetZapret** |
| --- | --- | --- | --- |
| **YouTube 4K, Discord (с голосом), игры** | Ручной подбор `.bat` | Режет скорость, поднимает пинг, тратит трафик | **Из коробки:** пресет `Universal V14` + `YT FIX` + `Game filter` + автоподбор |
| **Сервисы с отказом по стране** *(ChatGPT, Claude, Spotify…)* | Не открывает | Открывает | **Открывает** через пин посредника *(без VPN)* или точечный VPN |
| **Российские банки, Госуслуги, Ozon / WB** | Работают | Часто ломаются и просят капчу | **Идут напрямую** с домашним адресом |
| **Zapret + VPN одновременно** | Конфликтуют *(ломают `fake`)* | Конфликтуют | **Работают вместе** без конфликта *(выборочный `fakeip` + щит)* |
| **Telegram Desktop с фото и видео без VPN** | Нужна отдельная утилита | Только через VPN | **Встроенный `TG Proxy`** + раздача на телефон по Wi-Fi |

---

## Возможности

* **Три режима работы** — **«Гибрид»** *(основной: каждому сайту — свой путь)*, **«Десинк»** *(без VPN)* и **«Туннель»** *(весь трафик через VPN, кроме исключений)*, плюс список **«Программы мимо VPN»** для торрентов и игр. → [Режимы работы](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A0%D0%B5%D0%B6%D0%B8%D0%BC%D1%8B%20%D1%80%D0%B0%D0%B1%D0%BE%D1%82%D1%8B.md)
* **Маршруты по сервисам и автоподбор** — YouTube, Discord *(отдельно голос, текст, картинки, квесты)*, игры, соцсети и нейросети настраиваются отдельно. Если сайт не открывается, кнопка **«Сайт не открывается?»** сама подберёт рабочий путь: рецепт десинка, пин посредника/сервиса или VPN. → [Маршруты](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9C%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D1%8B.md) · [Автоподбор](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%90%D0%B2%D1%82%D0%BE%D0%BF%D0%BE%D0%B4%D0%B1%D0%BE%D1%80%20%D0%BC%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D0%B0.md) · [Пины](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D0%B8%D0%BD%D1%8B.md)
* **Подписки VPN и бесплатный WARP** — поддержка VLESS *(включая постквантовый REALITY и XHTTP)*, VMess, Trojan, Shadowsocks, Hysteria2 *(с port hopping)*, TUIC, AnyTLS, WireGuard, AmneziaWG и SOCKS/HTTP. Импорт по ссылке, из буфера, из файлов (`mihomo` YAML, `Xray` JSON, `.conf`) и QR-кода *(включая подписки «только для Happ»)*. Автоподбор живого сервера, метка `fake server` для копий одного узла, Selective Routing и встроенный бесплатный **Cloudflare WARP**. → [Подписки и ключи](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A4%D0%BE%D1%80%D0%BC%D0%B0%D1%82%D1%8B%20%D0%BA%D0%BB%D1%8E%D1%87%D0%B5%D0%B9%20%D0%B8%20%D0%BF%D0%BE%D0%B4%D0%BF%D0%B8%D1%81%D0%BE%D0%BA.md) · [WARP](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/WARP.md)
* **Telegram без VPN** — встроенный `tg-ws-proxy-rs` с автоподбором живых мостов Cloudflare для фото и видео, входом SOCKS5 и раздачей на телефон по домашнему Wi-Fi. → [Прокси Telegram](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D1%80%D0%BE%D0%BA%D1%81%D0%B8%20Telegram.md)
* **Шифрованный DNS и защита от утечек** — DoH, DNSCrypt, анонимный DNSCrypt и ODoH (`dnscrypt-proxy`), авторезерв при отказе резолвера, WFP-защита от утечки DNS мимо TUN и опциональный Kill Switch. → [DNS движка](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/DNS%20%D0%B4%D0%B2%D0%B8%D0%B6%D0%BA%D0%B0.md) · [Защита от утечек](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%97%D0%B0%D1%89%D0%B8%D1%82%D0%B0%20%D0%BE%D1%82%20%D1%83%D1%82%D0%B5%D1%87%D0%B5%D0%BA%20%D0%B8%20Kill%20Switch.md)
* **Система модов** — установка дополнений прямо из каталога в окне:
  * **AdBlock (DNS)** — системная блокировка рекламы и трекеров внутри `sing-box` *(AdGuard, OISD, StevenBlack, HaGeZi)* с белым списком и горячим обновлением;
  * **MCP для ИИ-агентов** — 59 инструментов для Claude, Cursor, Codex и Antigravity: ИИ сам диагностирует блокировки, прогоняет A/B/A-тесты рецептов с автооткатом и чинит сломанный сайт;
  * открытый API для своих тем, пресетов, вкладок и протоколов VPN. → [Моды](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9C%D0%BE%D0%B4%D1%8B.md) · [MCP для ИИ-агентов](https://github.com/RixyPow/netzapret-wiki/blob/master/MCP%20%D0%B4%D0%BB%D1%8F%20%D0%98%D0%98-%D0%B0%D0%B3%D0%B5%D0%BD%D1%82%D0%BE%D0%B2.md) · [Руководство разработчика](docs/mods-guide.md)
* **Диагностика, проверка блокировок и замер скорости** — проверка сайтов по стадиям (`DNS → TCP → TLS → Данные → HTTP` + `Порт 80` / `QUIC`), живое «Наблюдение» (ETW), коды ошибок `NZ-*`, сравнение скорости через туннель и напрямую, сборка и отправка очищенного отчёта разработчику из окна. → [Проверка блокировок](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D1%80%D0%BE%D0%B2%D0%B5%D1%80%D0%BA%D0%B0%20%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BE%D0%BA.md) · [Разбор отчёта](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A0%D0%B0%D0%B7%D0%B1%D0%BE%D1%80%20%D0%BE%D1%82%D1%87%D1%91%D1%82%D0%B0.md)
* **Оформление и автообновление** — 14 тем *(включая живой видеофон «Рыбка»)*, встроенный редактор тем с экспортом в `.zip`, поиск по программе `Ctrl+K`, многопоточное автообновление с проверкой SHA-256 и откатом на прошлую версию. → [Окно и интерфейс](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9E%D0%BA%D0%BD%D0%BE%20%D0%B8%20%D0%B8%D0%BD%D1%82%D0%B5%D1%80%D1%84%D0%B5%D0%B9%D1%81.md) · [Обновления](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9E%D0%B1%D0%BD%D0%BE%D0%B2%D0%BB%D0%B5%D0%BD%D0%B8%D1%8F%20%D0%B8%20%D0%B7%D0%B0%D1%89%D0%B8%D1%82%D0%B0%20%D1%81%D0%B5%D0%BA%D1%80%D0%B5%D1%82%D0%BE%D0%B2.md)

---

## Быстрый старт

**С установщиком (проще всего):**
1. Скачайте [NetZapret-Setup.exe](https://github.com/RixyPow/netzapret/releases/download/installer-v1.0.0/NetZapret-Setup.exe) (141 КБ) и нажмите **«Установить»**.
2. Программа сама скачает актуальный выпуск, проверит `SHA-256`, создаст ярлыки и откроет короткий мастер из трёх шагов. Дальше NetZapret обновляется сам с сохранением всех настроек, подписок, маршрутов и модов.

**Портативным архивом:**
1. Скачайте `NetZapret-*.zip` со страницы [релизов](https://github.com/RixyPow/netzapret/releases/latest) и распакуйте в обычную локальную папку (например, `C:\NetZapret`).
   > **Не кладите программу в OneDrive, Dropbox, Google Диск или Яндекс Диск** (включая «Рабочий стол» и «Документы», если в Windows включена их синхронизация с OneDrive) — облачный клиент занимает файлы и мешает обновлению.
2. Запустите `NetZapret.exe` — права администратора программа запросит сама *(нужны для драйвера перехвата и адаптера туннеля)*.

---

## Безопасность и антивирусы

* **Открытый исходный код ([MIT](LICENSE)).** Хэши `SHA-256` архива и `NetZapret.exe` публикуются в каждом выпуске — исполняемый файл можно собрать самостоятельно и сверить.
* **Никакой телеметрии и утечки ключей.** Ссылки подписок, ключи серверов и секреты хранятся только рядом с программой, не показываются обратно и автоматически вычищаются из журналов и отчётов.
* **Бережная работа с системой.** Программа не отключает Windows Defender *(при необходимости добавляет исключение только на свою папку)* и не меняет системный DNS без вашего явного выбора.
* **Почему срабатывает антивирус.** Веб-установщик [NetZapret-Setup.exe](https://www.virustotal.com/gui/file/8fc653ba5dc5aeb90b3bb5060a1ee0eb3b5dfdbf8300d34511d74975c2533fed?nocache=1) проверяется отдельно; внутри основного архива лежит драйвер перехвата пакетов **WinDivert** (`Monkey64.sys`) — без него обход DPI на Windows невозможен, та же картина у Zapret и GoodbyeDPI. По [отчёту VirusTotal для архива 1.11.0](https://www.virustotal.com/gui/file/8221c955b47177823e7604b83d4f6de7441bbc85af5a56d8e1781a1765c588e5?nocache=1) — 2 срабатывания из 63: Elastic на WinDivert и Kaspersky (`Not-a-virus: NetTool`). Подробнее — в [статье «Движки»](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%94%D0%B2%D0%B8%D0%B6%D0%BA%D0%B8.md) и [docs/THIRD-PARTY.md](docs/THIRD-PARTY.md).

---

## Подробная документация — в Вики

Все технические детали, разбор проблем, замеры и руководства вынесены в открытую **[Вики NetZapret](https://github.com/RixyPow/netzapret-wiki)**:

| Тема | Статьи |
| --- | --- |
| **Основы и маршрутизация** | [Как устроены блокировки и обход](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9A%D0%B0%D0%BA%20%D1%83%D1%81%D1%82%D1%80%D0%BE%D0%B5%D0%BD%D1%8B%20%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BA%D0%B8%20%D0%B8%20%D0%BE%D0%B1%D1%85%D0%BE%D0%B4.md) · [Режимы работы](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A0%D0%B5%D0%B6%D0%B8%D0%BC%D1%8B%20%D1%80%D0%B0%D0%B1%D0%BE%D1%82%D1%8B.md) · [Маршруты](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9C%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D1%8B.md) · [Почему Zapret и VPN не мешают друг другу](docs/coexistence.md) · [Пины и hosts](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D0%B8%D0%BD%D1%8B.md) |
| **YouTube, Discord, игры, Telegram** | [YouTube и YT FIX](https://github.com/RixyPow/netzapret-wiki/blob/master/YouTube.md) · [Discord и игры](https://github.com/RixyPow/netzapret-wiki/blob/master/Discord%20%D0%B8%20%D0%B8%D0%B3%D1%80%D1%8B.md) · [Прокси Telegram](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D1%80%D0%BE%D0%BA%D1%81%D0%B8%20Telegram.md) |
| **VPN, DNS и защита** | [Форматы подписок](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A4%D0%BE%D1%80%D0%BC%D0%B0%D1%82%D1%8B%20%D0%BA%D0%BB%D1%8E%D1%87%D0%B5%D0%B9%20%D0%B8%20%D0%BF%D0%BE%D0%B4%D0%BF%D0%B8%D1%81%D0%BE%D0%BA.md) · [Серверы и сторож](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A1%D0%B5%D1%80%D0%B2%D0%B5%D1%80%D1%8B%20%D0%B8%20%D1%81%D1%82%D0%BE%D1%80%D0%BE%D0%B6.md) · [DNS движка](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/DNS%20%D0%B4%D0%B2%D0%B8%D0%B6%D0%BA%D0%B0.md) · [Защита от утечек и Kill Switch](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%97%D0%B0%D1%89%D0%B8%D1%82%D0%B0%20%D0%BE%D1%82%20%D1%83%D1%82%D0%B5%D1%87%D0%B5%D0%BA%20%D0%B8%20Kill%20Switch.md) · [Локальный прокси](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%9B%D0%BE%D0%BA%D0%B0%D0%BB%D1%8C%D0%BD%D1%8B%D0%B9%20%D0%BF%D1%80%D0%BE%D0%BA%D1%81%D0%B8.md) |
| **Десинк и диагностика** | [Десинк](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%94%D0%B5%D1%81%D0%B8%D0%BD%D0%BA.md) · [Пресеты и секции](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D1%80%D0%B5%D1%81%D0%B5%D1%82%D1%8B%20%D0%B8%20%D1%81%D0%B5%D0%BA%D1%86%D0%B8%D0%B8.md) · [Проверка блокировок](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9F%D1%80%D0%BE%D0%B2%D0%B5%D1%80%D0%BA%D0%B0%20%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BE%D0%BA.md) · [Наблюдение (ETW)](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9D%D0%B0%D0%B1%D0%BB%D1%8E%D0%B4%D0%B5%D0%BD%D0%B8%D0%B5%20%D0%B8%20%D0%BE%D0%B1%D1%83%D1%87%D0%B5%D0%BD%D0%B8%D0%B5%20%D0%BC%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D0%BE%D0%B2.md) · [Коды ошибок `NZ-*`](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9A%D0%BE%D0%B4%D1%8B%20%D0%BE%D1%88%D0%B8%D0%B1%D0%BE%D0%BA%20NZ.md) · [Разбор отчёта](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A0%D0%B0%D0%B7%D0%B1%D0%BE%D1%80%20%D0%BE%D1%82%D1%87%D1%91%D1%82%D0%B0.md) |
| **Разработчикам** | [Сборка из исходников и `nz`](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%A1%D0%B1%D0%BE%D1%80%D0%BA%D0%B0%20%D0%B8%D0%B7%20%D0%B8%D1%81%D1%85%D0%BE%D0%B4%D0%BD%D0%B8%D0%BA%D0%BE%D0%B2%20%D0%B8%20nz.md) · [Архитектура программы](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%90%D1%80%D1%85%D0%B8%D1%82%D0%B5%D0%BA%D1%82%D1%83%D1%80%D0%B0%20%D0%BF%D1%80%D0%BE%D0%B3%D1%80%D0%B0%D0%BC%D0%BC%D1%8B.md) · [Как писать моды](https://github.com/RixyPow/netzapret-wiki/blob/master/%D0%9A%D0%B0%D0%BA%20%D0%BF%D0%B8%D1%81%D0%B0%D1%82%D1%8C%20%D0%BC%D0%BE%D0%B4%D1%8B.md) · [Формат тем](themes/README.md) · [Пример мода](examples/sample-mod/) |

---

## Состав и лицензии

NetZapret бесплатен и распространяется под лицензией **[MIT](LICENSE)**. Внешние движки запускаются отдельными процессами и остаются на своих лицензиях (подробно — в [docs/THIRD-PARTY.md](docs/THIRD-PARTY.md) и в окне «Ещё → О программе»):

| Компонент | Зачем | Лицензия | Исходники |
| --- | --- | --- | --- |
| **sing-box extended** | Туннель: серверы подписки и WARP | GPL v3 | [shtorm-7/sing-box-extended](https://github.com/shtorm-7/sing-box-extended) |
| **Zapret 2** *(bol-van)* | Десинк: `winws2` и библиотека Lua | MIT | [bol-van/zapret2](https://github.com/bol-van/zapret2) |
| **zapret2-fork** *(loop-uh)* | Родная сборка `winws2` под Windows без Cygwin | MIT | [zapret2-fork](https://git.zapret.moe/zapretdiscordyoutube/zapret2-fork) |
| **Zapret GUI** *(loop-uh)* | Сценарии Lua, списки, пресеты и каталог адресов | MIT | [wiki.zapret.moe](https://wiki.zapret.moe/) · [zapretgui](https://git.zapret.moe/zapretdiscordyoutube/zapretgui) |
| **zapret-discord-youtube** *(Flowseal)* | `Game filter`, `ipset-all` и образцы пакетов | MIT | [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) |
| **tg-ws-proxy-rs** *(valnesfjord)* | Прокси для Telegram Desktop (порт [tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) Flowseal) | MIT | [valnesfjord/tg-ws-proxy-rs](https://github.com/valnesfjord/tg-ws-proxy-rs) |
| **dnscrypt-proxy** *(Frank Denis)* | Шифрованный DNS (DNSCrypt, ODoH) | ISC | [DNSCrypt/dnscrypt-proxy](https://github.com/DNSCrypt/dnscrypt-proxy) |
| **WinDivert** *(basil00)* | Драйвер перехвата пакетов для `winws2` | LGPL v3 / GPL v2 | [basil00/WinDivert](https://github.com/basil00/WinDivert) |
| **Wintun** | Сетевой адаптер туннеля (вшит в `sing-box`) | WireGuard LLC | [wintun.net](https://www.wintun.net/) |
| **ZXing.Net** / **Manrope** | Чтение QR-кодов / встроенный шрифт (М. Шаранда) | Apache 2.0 / SIL OFL 1.1 | [ZXing.Net](https://github.com/micjahn/ZXing.Net) · [Manrope](https://github.com/googlefonts/manrope) |

---

## Сообщество и поддержка

* **Новости и релизы:** [Телеграм-канал @netzapret23](https://t.me/netzapret23)
* **Вопросы, идеи и ошибки:** [Обсуждения](https://github.com/RixyPow/netzapret/discussions) и [Issues](https://github.com/RixyPow/netzapret/issues)
* **База знаний:** [Вики NetZapret](https://github.com/RixyPow/netzapret-wiki)
* **Поддержать автора ([RixyPow](https://github.com/RixyPow)):** [Tribute в Telegram](https://t.me/tribute/app?startapp=g6vq) — программа бесплатная и останется такой.
