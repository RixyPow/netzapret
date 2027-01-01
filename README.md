# NetZapret

[![Скачиваний](https://img.shields.io/github/downloads/RixyPow/netzapret/total?label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D0%B9)](https://github.com/RixyPow/netzapret/releases)
[![Скачиваний последней версии](https://img.shields.io/github/downloads/RixyPow/netzapret/latest/total?label=%D0%BF%D0%BE%D1%81%D0%BB%D0%B5%D0%B4%D0%BD%D0%B5%D0%B9%20%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D0%B8)](https://github.com/RixyPow/netzapret/releases/latest)
[![Последний выпуск](https://img.shields.io/github/v/release/RixyPow/netzapret?label=%D0%B2%D1%8B%D0%BF%D1%83%D1%81%D0%BA)](https://github.com/RixyPow/netzapret/releases/latest)
[![Звёзды](https://img.shields.io/github/stars/RixyPow/netzapret?label=%D0%B7%D0%B2%D1%91%D0%B7%D0%B4&style=flat)](https://github.com/RixyPow/netzapret/stargazers)<br>
[![Телеграм-канал](https://img.shields.io/badge/%D1%82%D0%B5%D0%BB%D0%B5%D0%B3%D1%80%D0%B0%D0%BC-%D0%BA%D0%B0%D0%BD%D0%B0%D0%BB-26A5E4?logo=telegram&logoColor=white)](https://t.me/netzapret23)
[![Вики](https://img.shields.io/badge/%D0%B2%D0%B8%D0%BA%D0%B8-%D0%B1%D0%B0%D0%B7%D0%B0%20%D0%B7%D0%BD%D0%B0%D0%BD%D0%B8%D0%B9-6E56CF?logo=bookstack&logoColor=white)](https://rixypow.github.io/netzapret-wiki/)
[![Поддержать](https://img.shields.io/badge/%D0%BF%D0%BE%D0%B4%D0%B4%D0%B5%D1%80%D0%B6%D0%B0%D1%82%D1%8C-Tribute-26A5E4)](https://t.me/tribute/app?startapp=g6vq)
[![VirusTotal](https://img.shields.io/badge/VirusTotal-1.15.1-394EFF?logo=virustotal&logoColor=white)](https://www.virustotal.com/gui/file/2d0b4fdf005e246709e80f2544ceffa016115089c1305ba59d5bf0bd9a56dad5?nocache=1)

<a href="https://trendshift.io/repositories/288100?utm_source=repository-badge&amp;utm_medium=badge&amp;utm_campaign=badge-repository-288100" target="_blank" rel="noopener noreferrer"><img src="https://trendshift.io/api/badge/repositories/288100" alt="RixyPow%2Fnetzapret | Trendshift" width="250" height="55"/></a>

**YouTube, Discord, Telegram, игры и точечный VPN для Windows — в одном окне.**

Десинк (**Zapret 2 / `winws2`**) чинит замедления и блокировки напрямую без потери скорости, VPN (**`sing-box`**) открывает то, что закрыто по IP или по стране, — а **NetZapret** решает, что куда пустить, **не ломая банки, Госуслуги и друг друга**.

### [⬇ Скачать установщик для Windows 10 / 11 (141 КБ)](https://github.com/RixyPow/netzapret/releases/download/installer-v1.0.0/NetZapret-Setup.exe)

Сам скачает актуальную версию, сверит `SHA-256`, поставит в `%LOCALAPPDATA%\NetZapret` (вне OneDrive), создаст ярлыки и запустит программу ([исходники](installer/) · [отчёт VirusTotal](https://www.virustotal.com/gui/file/8fc653ba5dc5aeb90b3bb5060a1ee0eb3b5dfdbf8300d34511d74975c2533fed?nocache=1) · [SHA-256](https://github.com/RixyPow/netzapret/releases/tag/installer-v1.0.0)).

Нужен портативный вариант без установщика? **[⬇ Скачать архив NetZapret .zip](https://github.com/RixyPow/netzapret/releases/latest)** ([зеркало на Codeberg](https://codeberg.org/RixyPow/netzapret/releases)) — распаковать и запустить `NetZapret.exe`.  
Подписка VPN **не обязательна**: без неё работают десинк, бесплатный Cloudflare WARP и встроенный прокси для Telegram с фото и видео.

<img width="1544" height="913" alt="Главное окно NetZapret" src="https://github.com/user-attachments/assets/c7935d26-d1be-4d6a-b341-464af37f9016" />

---

## Чем отличается от батников и обычного VPN

| Задача | Батники Zapret | Обычный VPN | **NetZapret** |
| --- | --- | --- | --- |
| **YouTube 4K, Discord (с голосом), игры** | Ручной подбор `.bat` | Режет скорость, поднимает пинг, тратит трафик | **Из коробки:** пресет `Universal V15` + `YT FIX` + `Game filter` + автоподбор |
| **Сервисы с отказом по стране** *(ChatGPT, Claude, Spotify…)* | Не открывает | Открывает | **Открывает** через пин посредника *(без VPN)* или точечный VPN |
| **Российские банки, Госуслуги, Ozon / WB** | Работают | Часто ломаются и просят капчу | **Идут напрямую** с домашним адресом |
| **Zapret + VPN одновременно** | Конфликтуют *(ломают `fake`)* | Конфликтуют | **Работают вместе** без конфликта *(выборочный `fakeip` + щит)* |
| **Telegram Desktop с фото и видео без VPN** | Нужна отдельная утилита | Только через VPN | **Встроенный `TG Proxy`** + раздача на телефон по Wi-Fi |

---

## Возможности

* **Три режима работы** — **«Гибрид»** *(основной: каждому сайту и программе — свой путь)*, **«Десинк»** *(без VPN)* и **«Туннель»** *(весь трафик через VPN, кроме исключений)*; отдельно доступны локальный прокси *(SOCKS5/HTTP, в том числе режим «VPN только через прокси»)* и список **«Программы мимо VPN»** для торрентов и игр. → [Режимы работы](https://rixypow.github.io/netzapret-wiki/%D0%A0%D0%B5%D0%B6%D0%B8%D0%BC%D1%8B-%D1%80%D0%B0%D0%B1%D0%BE%D1%82%D1%8B) · [Локальный прокси](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%9B%D0%BE%D0%BA%D0%B0%D0%BB%D1%8C%D0%BD%D1%8B%D0%B9-%D0%BF%D1%80%D0%BE%D0%BA%D1%81%D0%B8)
* **Маршруты по сервисам, программам и автоподбор** — YouTube, Discord *(отдельно голос, текст, картинки, квесты)*, игры *(плюс свёрнутые каталоги игр и сервисов по желанию)*, соцсети, нейросети, списки адресов *(с TCP/UDP-рецептами)* и отдельные программы *(через `--applist` и `process_path_regex`)* настраиваются отдельно, с проверкой перекрытий правил. Если сайт не открывается, кнопка **«Сайт не открывается?»** сама подберёт рабочий путь: рецепт десинка, другой DNS, пин посредника/сервиса или VPN. → [Маршруты](https://rixypow.github.io/netzapret-wiki/%D0%9C%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D1%8B) · [Автоподбор](https://rixypow.github.io/netzapret-wiki/%D0%90%D0%B2%D1%82%D0%BE%D0%BF%D0%BE%D0%B4%D0%B1%D0%BE%D1%80-%D0%BC%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D0%B0) · [Пины](https://rixypow.github.io/netzapret-wiki/%D0%9F%D0%B8%D0%BD%D1%8B)
* **Подписки VPN и бесплатный WARP** — поддержка VLESS *(включая постквантовый REALITY и XHTTP)*, VMess, Trojan, Shadowsocks, Hysteria2 *(с port hopping)*, TUIC, AnyTLS, WireGuard, AmneziaWG и SOCKS/HTTP. Импорт по ссылке, из буфера, из файлов (`mihomo` YAML, `Xray` / `sing-box` JSON, `.conf`) и QR-кода *(включая подписки «только для Happ»)*. Автопроверка узлов (`sing-box check`), автоподбор живого сервера, десинк серверов VPN *(если режут подключение к самому серверу)*, метка `fake server` для копий одного узла, Selective Routing и встроенный бесплатный **Cloudflare WARP**. → [Подписки и ключи](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A4%D0%BE%D1%80%D0%BC%D0%B0%D1%82%D1%8B-%D0%BA%D0%BB%D1%8E%D1%87%D0%B5%D0%B9-%D0%B8-%D0%BF%D0%BE%D0%B4%D0%BF%D0%B8%D1%81%D0%BE%D0%BA) · [WARP](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/WARP)
* **Telegram без VPN** — встроенный `tg-ws-proxy-rs` с автоподбором живых мостов Cloudflare для фото и видео, входом SOCKS5 и раздачей на телефон по домашнему Wi-Fi. → [Прокси Telegram](https://rixypow.github.io/netzapret-wiki/%D0%9F%D1%80%D0%BE%D0%BA%D1%81%D0%B8-Telegram)
* **Раздельный шифрованный DNS и защита от утечек** — Split-DNS по умолчанию *(прямые и российские сайты — напрямую, маршруты VPN — через туннель)*, точечный DNS для отдельных правил, DoH *(с авто-десинком зарубежных DoH)*, DNSCrypt, анонимный DNSCrypt и ODoH (`dnscrypt-proxy`), шифрованный авторезерв при отказе резолвера, WFP-защита от утечки DNS мимо TUN и опциональный Kill Switch. → [DNS движка](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/DNS-%D0%B4%D0%B2%D0%B8%D0%B6%D0%BA%D0%B0) · [Защита от утечек](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%97%D0%B0%D1%89%D0%B8%D1%82%D0%B0-%D0%BE%D1%82-%D1%83%D1%82%D0%B5%D1%87%D0%B5%D0%BA-%D0%B8-Kill-Switch)
* **Система модов** — установка дополнений прямо из каталога в окне:
  * **AdBlock (DNS)** — системная блокировка рекламы и трекеров внутри `sing-box` *(AdGuard, OISD, StevenBlack, HaGeZi)* с белым списком и горячим обновлением;
  * **Коллектор бесплатных VPN** — поиск и проверка живых публичных серверов VPN *(TCP-предфильтр, пакетный `sing-box`, проверка передачи 256 КБ против заморозки ТСПУ, фильтр по странам)* с добавлением на вкладку «VPN» в один клик;
  * **MCP для ИИ-агентов** — 65 инструментов для Claude, Cursor, Codex и Antigravity: ИИ сам диагностирует блокировки, прогоняет A/B/A-тесты рецептов с автооткатом и чинит сломанный сайт;
  * открытый API (`ModApi` v2) для своих тем, пресетов, вкладок и протоколов VPN. → [Моды](https://rixypow.github.io/netzapret-wiki/%D0%9C%D0%BE%D0%B4%D1%8B) · [MCP для ИИ-агентов](https://rixypow.github.io/netzapret-wiki/MCP-%D0%B4%D0%BB%D1%8F-%D0%98%D0%98-%D0%B0%D0%B3%D0%B5%D0%BD%D1%82%D0%BE%D0%B2) · [Руководство разработчика](docs/mods-guide.md)
* **Диагностика, проверка блокировок и замер скорости** — проверка сайтов и их сторонних ресурсов по стадиям (`DNS → TCP → TLS → Данные → HTTP` + `Порт 80` / `QUIC`), живое «Наблюдение» (ETW), коды ошибок `NZ-*`, сравнение скорости через туннель и напрямую, сборка и отправка очищенного отчёта разработчику из окна. → [Проверка блокировок](https://rixypow.github.io/netzapret-wiki/%D0%9F%D1%80%D0%BE%D0%B2%D0%B5%D1%80%D0%BA%D0%B0-%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BE%D0%BA) · [Разбор отчёта](https://rixypow.github.io/netzapret-wiki/%D0%A0%D0%B0%D0%B7%D0%B1%D0%BE%D1%80-%D0%BE%D1%82%D1%87%D1%91%D1%82%D0%B0)
* **Оформление и автообновление** — 14 тем *(включая живой видеофон «Рыбка»)* с мгновенным переключением, настройкой скорости GPU-анимаций и встроенным редактором тем *(экспорт в `.zip`)*, поиск по программе `Ctrl+K`, экономный режим простоя в трее и автообновление с проверкой `SHA-256`, откатом на прошлую версию и резервным зеркалом на [Codeberg](https://codeberg.org/RixyPow/netzapret). → [Окно и интерфейс](https://rixypow.github.io/netzapret-wiki/%D0%9E%D0%BA%D0%BD%D0%BE-%D0%B8-%D0%B8%D0%BD%D1%82%D0%B5%D1%80%D1%84%D0%B5%D0%B9%D1%81) · [Обновления](https://rixypow.github.io/netzapret-wiki/%D0%9E%D0%B1%D0%BD%D0%BE%D0%B2%D0%BB%D0%B5%D0%BD%D0%B8%D1%8F-%D0%B8-%D0%B7%D0%B0%D1%89%D0%B8%D1%82%D0%B0-%D1%81%D0%B5%D0%BA%D1%80%D0%B5%D1%82%D0%BE%D0%B2)

---

## Быстрый старт

**С установщиком (проще всего):**
1. Скачайте [NetZapret-Setup.exe](https://github.com/RixyPow/netzapret/releases/download/installer-v1.0.0/NetZapret-Setup.exe) (141 КБ) и нажмите **«Установить»**.
2. Программа сама скачает актуальный выпуск, проверит `SHA-256`, создаст ярлыки и откроет короткий мастер из трёх шагов. Дальше NetZapret обновляется сам с сохранением всех настроек, подписок, маршрутов и модов.

**Портативным архивом:**
1. Скачайте `NetZapret-*.zip` со страницы [релизов](https://github.com/RixyPow/netzapret/releases/latest) *(или [зеркала на Codeberg](https://codeberg.org/RixyPow/netzapret/releases))* и распакуйте в обычную локальную папку (например, `C:\NetZapret`).
   > **Не кладите программу в OneDrive, Dropbox, Google Диск или Яндекс Диск** (включая «Рабочий стол» и «Документы», если в Windows включена их синхронизация с OneDrive) — облачный клиент занимает файлы и мешает обновлению.
2. Запустите `NetZapret.exe` — права администратора программа запросит сама *(нужны для драйвера перехвата и адаптера туннеля)*.

---

## Безопасность и антивирусы

* **Открытый исходный код ([MIT](LICENSE)).** Хэши `SHA-256` архива и `NetZapret.exe` публикуются в каждом выпуске — исполняемый файл можно собрать самостоятельно и сверить.
* **Никакой телеметрии и утечки ключей.** Ссылки подписок, ключи серверов и секреты хранятся только рядом с программой, не показываются обратно и автоматически вычищаются из журналов и отчётов. Полный список сетевых запросов и правила обработки отчётов — в [PRIVACY.md](PRIVACY.md), политика уязвимостей — в [SECURITY.md](SECURITY.md).
* **Бережная работа с системой.** Программа не отключает Windows Defender *(при необходимости добавляет исключение только на свою папку)* и не меняет системный DNS без вашего явного выбора.
* **Почему срабатывает антивирус.** Веб-установщик [NetZapret-Setup.exe](https://www.virustotal.com/gui/file/8fc653ba5dc5aeb90b3bb5060a1ee0eb3b5dfdbf8300d34511d74975c2533fed?nocache=1) проверяется отдельно; внутри основного архива лежит драйвер перехвата пакетов **WinDivert** (`Monkey64.sys`) — без него обход DPI на Windows невозможен, та же картина у Zapret и GoodbyeDPI. В [отчёте VirusTotal для архива 1.15.1](https://www.virustotal.com/gui/file/2d0b4fdf005e246709e80f2544ceffa016115089c1305ba59d5bf0bd9a56dad5?nocache=1) от 1 января 2027 года архив отметили 3 из 66 антивирусов — Bkav Pro (`W32.Malware.EE391A4`), Elastic (`Windows.Rootkit.WinDivert`) и Kaspersky (`Not-a-virus:UDS:NetTool.Win64.CloudTunnel.a`). Подробнее — в [статье «Движки»](https://rixypow.github.io/netzapret-wiki/%D0%94%D0%B2%D0%B8%D0%B6%D0%BA%D0%B8) и [docs/THIRD-PARTY.md](docs/THIRD-PARTY.md).

---

## Подробная документация — в Вики

Все технические детали, разбор проблем, замеры и руководства вынесены в открытую **[Вики NetZapret](https://rixypow.github.io/netzapret-wiki/)**:

| Тема | Статьи |
| --- | --- |
| **Основы и маршрутизация** | [Как устроены блокировки и обход](https://rixypow.github.io/netzapret-wiki/%D0%9A%D0%B0%D0%BA-%D1%83%D1%81%D1%82%D1%80%D0%BE%D0%B5%D0%BD%D1%8B-%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BA%D0%B8-%D0%B8-%D0%BE%D0%B1%D1%85%D0%BE%D0%B4) · [Режимы работы](https://rixypow.github.io/netzapret-wiki/%D0%A0%D0%B5%D0%B6%D0%B8%D0%BC%D1%8B-%D1%80%D0%B0%D0%B1%D0%BE%D1%82%D1%8B) · [Маршруты](https://rixypow.github.io/netzapret-wiki/%D0%9C%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D1%8B) · [Почему Zapret и VPN не мешают друг другу](docs/coexistence.md) · [Пины и hosts](https://rixypow.github.io/netzapret-wiki/%D0%9F%D0%B8%D0%BD%D1%8B) |
| **YouTube, Discord, игры, Telegram** | [YouTube и YT FIX](https://rixypow.github.io/netzapret-wiki/YouTube) · [Discord и игры](https://rixypow.github.io/netzapret-wiki/Discord-%D0%B8-%D0%B8%D0%B3%D1%80%D1%8B) · [Прокси Telegram](https://rixypow.github.io/netzapret-wiki/%D0%9F%D1%80%D0%BE%D0%BA%D1%81%D0%B8-Telegram) |
| **VPN, DNS и защита** | [Форматы подписок](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A4%D0%BE%D1%80%D0%BC%D0%B0%D1%82%D1%8B-%D0%BA%D0%BB%D1%8E%D1%87%D0%B5%D0%B9-%D0%B8-%D0%BF%D0%BE%D0%B4%D0%BF%D0%B8%D1%81%D0%BE%D0%BA) · [Серверы и сторож](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%A1%D0%B5%D1%80%D0%B2%D0%B5%D1%80%D1%8B-%D0%B8-%D1%81%D1%82%D0%BE%D1%80%D0%BE%D0%B6) · [DNS движка](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/DNS-%D0%B4%D0%B2%D0%B8%D0%B6%D0%BA%D0%B0) · [Защита от утечек и Kill Switch](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%97%D0%B0%D1%89%D0%B8%D1%82%D0%B0-%D0%BE%D1%82-%D1%83%D1%82%D0%B5%D1%87%D0%B5%D0%BA-%D0%B8-Kill-Switch) · [Локальный прокси](https://rixypow.github.io/netzapret-wiki/%D0%A2%D1%83%D0%BD%D0%BD%D0%B5%D0%BB%D1%8C/%D0%9B%D0%BE%D0%BA%D0%B0%D0%BB%D1%8C%D0%BD%D1%8B%D0%B9-%D0%BF%D1%80%D0%BE%D0%BA%D1%81%D0%B8) |
| **Десинк и диагностика** | [Десинк](https://rixypow.github.io/netzapret-wiki/%D0%94%D0%B5%D1%81%D0%B8%D0%BD%D0%BA) · [Пресеты и секции](https://rixypow.github.io/netzapret-wiki/%D0%9F%D1%80%D0%B5%D1%81%D0%B5%D1%82%D1%8B-%D0%B8-%D1%81%D0%B5%D0%BA%D1%86%D0%B8%D0%B8) · [Проверка блокировок](https://rixypow.github.io/netzapret-wiki/%D0%9F%D1%80%D0%BE%D0%B2%D0%B5%D1%80%D0%BA%D0%B0-%D0%B1%D0%BB%D0%BE%D0%BA%D0%B8%D1%80%D0%BE%D0%B2%D0%BE%D0%BA) · [Наблюдение (ETW)](https://rixypow.github.io/netzapret-wiki/%D0%9D%D0%B0%D0%B1%D0%BB%D1%8E%D0%B4%D0%B5%D0%BD%D0%B8%D0%B5-%D0%B8-%D0%BE%D0%B1%D1%83%D1%87%D0%B5%D0%BD%D0%B8%D0%B5-%D0%BC%D0%B0%D1%80%D1%88%D1%80%D1%83%D1%82%D0%BE%D0%B2) · [Коды ошибок `NZ-*`](https://rixypow.github.io/netzapret-wiki/%D0%9A%D0%BE%D0%B4%D1%8B-%D0%BE%D1%88%D0%B8%D0%B1%D0%BE%D0%BA-NZ) · [Разбор отчёта](https://rixypow.github.io/netzapret-wiki/%D0%A0%D0%B0%D0%B7%D0%B1%D0%BE%D1%80-%D0%BE%D1%82%D1%87%D1%91%D1%82%D0%B0) |
| **Разработчикам** | [Как помочь](CONTRIBUTING.md) · [Переключатель Prod ↔ Fork](tools/dev/README.md) · [Сборка из исходников и `nz`](https://rixypow.github.io/netzapret-wiki/%D0%A1%D0%B1%D0%BE%D1%80%D0%BA%D0%B0-%D0%B8%D0%B7-%D0%B8%D1%81%D1%85%D0%BE%D0%B4%D0%BD%D0%B8%D0%BA%D0%BE%D0%B2-%D0%B8-nz) · [Архитектура программы](https://rixypow.github.io/netzapret-wiki/%D0%90%D1%80%D1%85%D0%B8%D1%82%D0%B5%D0%BA%D1%82%D1%83%D1%80%D0%B0-%D0%BF%D1%80%D0%BE%D0%B3%D1%80%D0%B0%D0%BC%D0%BC%D1%8B) · [Как писать моды](https://rixypow.github.io/netzapret-wiki/%D0%9A%D0%B0%D0%BA-%D0%BF%D0%B8%D1%81%D0%B0%D1%82%D1%8C-%D0%BC%D0%BE%D0%B4%D1%8B) · [Формат тем](themes/README.md) · [Пример мода](examples/sample-mod/) |

---

## Состав и лицензии

NetZapret бесплатен и распространяется под лицензией **[MIT](LICENSE)**. Внешние движки запускаются отдельными процессами и остаются на своих лицензиях (подробно — в [docs/THIRD-PARTY.md](docs/THIRD-PARTY.md) и в окне «Ещё → О программе»):

| Компонент | Зачем | Лицензия | Исходники |
| --- | --- | --- | --- |
| **sing-box extended** | Туннель: серверы подписки и WARP | GPL v3 | [shtorm-7/sing-box-extended](https://github.com/shtorm-7/sing-box-extended) |
| **Zapret 2** *(bol-van)* | Десинк: `winws2` и библиотека Lua | MIT | [bol-van/zapret2](https://github.com/bol-van/zapret2) |
| **zapret2-fork** *(loop-uh)* | Родная сборка `winws2` под Windows без Cygwin | MIT | [zapret2-fork](https://git.zapret.moe/zapretdiscordyoutube/zapret2-fork) |
| **Zapret GUI** *(loop-uh)* | Сценарии Lua, списки, пресеты и каталог адресов | MIT | [wiki.zapret.moe](https://wiki.zapret.moe/) · [zapretgui](https://git.zapret.moe/zapretdiscordyoutube/zapretgui) |
| **zapret-discord-youtube** *(Flowseal)* | `Game filter`, `ipset-all`, `quic-upgrade.lua` и образцы пакетов | MIT | [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) |
| **tg-ws-proxy-rs** *(valnesfjord)* | Прокси для Telegram Desktop (порт [tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) Flowseal) | MIT | [valnesfjord/tg-ws-proxy-rs](https://github.com/valnesfjord/tg-ws-proxy-rs) |
| **dnscrypt-proxy** *(Frank Denis)* | Шифрованный DNS (DNSCrypt, ODoH) | ISC | [DNSCrypt/dnscrypt-proxy](https://github.com/DNSCrypt/dnscrypt-proxy) |
| **WinDivert** *(basil00)* | Драйвер перехвата пакетов для `winws2` | LGPL v3 / GPL v2 | [basil00/WinDivert](https://github.com/basil00/WinDivert) |
| **Wintun** | Сетевой адаптер туннеля (вшит в `sing-box`) | WireGuard LLC | [wintun.net](https://www.wintun.net/) |
| **ZXing.Net** / **Manrope** | Чтение QR-кодов / встроенный шрифт (М. Шаранда) | Apache 2.0 / SIL OFL 1.1 | [ZXing.Net](https://github.com/micjahn/ZXing.Net) · [Manrope](https://github.com/googlefonts/manrope) |

---

## Сообщество и поддержка

* **Новости и релизы:** [Телеграм-канал @netzapret23](https://t.me/netzapret23)
* **Вопросы, идеи и ошибки:** [Обсуждения](https://github.com/RixyPow/netzapret/discussions) и [Issues](https://github.com/RixyPow/netzapret/issues)
* **Зеркало кода и релизов:** [Codeberg](https://codeberg.org/RixyPow/netzapret)
* **База знаний:** [Вики NetZapret](https://rixypow.github.io/netzapret-wiki/)
* **Поддержать автора ([RixyPow](https://github.com/RixyPow)):** [Tribute в Telegram](https://t.me/tribute/app?startapp=g6vq) — программа бесплатная и останется такой.

---

## Отказ от ответственности

* NetZapret — инструмент с открытым исходным кодом под лицензией [MIT](LICENSE) и предоставляется **«как есть» (`AS IS`)**, без каких-либо явных или подразумеваемых гарантий.
* Автор не предоставляет собственные VPN-серверы и не несёт ответственности за работу, безопасность и условия сторонних VPN-провайдеров, подписок, модов от третьих лиц и внешних сервисов (включая площадки добровольной поддержки и партнёрские ссылки — переход по ним полностью добровольный).
* Пользователь самостоятельно отвечает за настройку программы и соблюдение законодательства своей страны.
