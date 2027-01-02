# Что входит в состав

NetZapret не работает сам по себе: он управляет двумя чужими движками. В готовый
архив они входят целиком, чтобы после распаковки ничего не приходилось доставлять.
Ниже — что именно, откуда и на каких условиях.

Ниже не юридическая консультация. Это сведения, собранные из файлов лицензий
и метаданных самих бинарников, чтобы было с чего начинать разбор.

| Что | Лицензия | Текст в комплекте |
| --- | --- | --- |
| sing-box | GPL v3 или новее | `engines/sing-box/LICENSE` |
| wintun.dll | проприетарная, © WireGuard LLC | см. wintun.net |
| Zapret 2 (winws2 и его библиотека lua; winws2 — родная сборка loop-uh, с 07.10) | MIT, © 2016–2024 bol-van | `engines/zapret/LICENSE.txt` |
| Zapret GUI (сценарии lua, списки, пресеты, каталог адресов) | MIT, © 2025–2026 censorliber; автор — loop-uh | `engines/zapret/LICENSE-ZapretGUI.txt` |
| zapret-discord-youtube (game filter, пресет Flowseal ALT11, список ipset-all, образцы пакетов, модуль quic-upgrade.lua) | MIT, © 2024–2026 Flowseal, © 2016–2026 bol-van | `engines/zapret/LICENSE-Flowseal.txt` |
| tg-ws-proxy-rs (прокси вкладки «TG Proxy», с 07.10) — порт tg-ws-proxy Flowseal | MIT, © 2026 valnesfjord; MIT, © 2026 Flowseal | `engines/tg-ws-proxy/LICENSE`, `engines/tg-ws-proxy/LICENSE-Flowseal-tg-ws-proxy.txt` |
| dnscrypt-proxy (шифрованные резолверы вкладки DNS, с 04.11) | ISC, © 2018–2026 Frank Denis | `engines/dnscrypt/LICENSE` |
| WinDivert | LGPL v3 либо GPL v2 | `engines/zapret/LICENSE-WinDivert.txt` |
| ZXing.Net (чтение QR-кодов с ключами, с 01.10) | Apache-2.0, Michael Jahn | `LICENSE-ZXing.Net.txt` |
| Шрифт Manrope (встроен в `NetZapret.exe`, с 20.10) | SIL OFL 1.1, © 2018 The Manrope Project Authors; автор — Михаил Шаранда | `LICENSE-Manrope.txt` |
| netzapret-sub-ua-bridge (пресеты User-Agent подписок, заголовки Mikan/Kabosu, разворот `kabosu://`/`v2raytun://`, нормализация XHTTP `reuse-settings` и `downloadSettings`, с 02.01.2027) | MIT, © 2026 Acler | исходники в `src/NetZapret.Subscriptions/` |

## Как это соотносится с лицензией самого NetZapret

NetZapret **запускает движки отдельными процессами** и общается с ними через
командную строку и HTTP-интерфейс Clash API. Он не линкуется с их кодом и не
включает его в себя.

GPLv3 прямо оговаривает такой случай: объединение независимых программ на одном
носителе — «простая агрегация», и она не распространяет условия GPL на остальное
содержимое носителя. Поэтому присутствие GPL-движков в архиве само по себе
не обязывает лицензировать NetZapret под GPL.

Из этого следуют три обязанности на каждый GPL/LGPL-файл в составе:

1. приложить текст лицензии;
2. обеспечить доступ к исходному коду — для неизменённых бинарников, взятых
   с публичного сервера, GPLv3 §6 разрешает сослаться на тот же сервер;
3. не убирать уведомления об авторстве и не изменять бинарники молча.

Ничего из этого мы не нарушаем: движки берутся как есть и не правятся.

## sing-box

`engines/sing-box/sing-box.exe` — **изменённая сборка**, называющая себя
`1.14.9-extended-2.7.5` (в 1.7.0–1.11.1 стояла `1.14.6-extended-2.7.4`, до 02.12 — `1.14.3-extended-2.7.3`). Берётся
готовым двоичным файлом из выпусков
[github.com/shtorm-7/sing-box-extended](https://github.com/shtorm-7/sing-box-extended).
Она, в свою очередь, основана на
[github.com/SagerNet/sing-box](https://github.com/SagerNet/sing-box)
© 2022 nekohasekai.

Отличается от исходной поддержкой транспорта `xhttp` и рядом протоколов,
которых нет в основной ветке: WireGuard, MASQUE, MTProto, Tailscale. Мы её
не собираем и не правим.

**GNU GPL v3 или новее.** Текст — в `engines/sing-box/LICENSE`, он едет вместе
с движком. Лицензия требует назвать источник именно изменённой сборки, а не
только исходный проект: исходный код этой сборки лежит в репозитории форка,
ссылка на который приведена выше.

## wintun.dll

`engines/sing-box/wintun.dll`, версия 0.14.1, © 2018–2021 WireGuard LLC —
драйвер туннельного адаптера, [wintun.net](https://www.wintun.net/).
Поставляется в составе релиза sing-box. Без него туннель не поднимается.

**Лицензия проприетарная, не GPL** — «Prebuilt Binaries License». Существенны
два пункта:

* распространять его отдельно нельзя, но разрешено «в составе другого
  программного обеспечения, использующего Software только через Permitted API».
  sing-box обращается к нему именно так, поэтому наш архив под это исключение
  подпадает;
* нельзя использовать названия WireGuard, WireGuard LLC и Wintun для
  продвижения продукта.

Запрета на коммерческое использование в лицензии нет. Изменять библиотеку
и извлекать из неё что-либо запрещено — мы этого и не делаем.

## WinDivert

`engines/zapret/exe/WinDivert.dll` и драйвер `engines/zapret/exe/Monkey64.sys` —
[reqrypt.org/windivert.html](https://reqrypt.org/windivert.html), исходники —
[github.com/basil00/WinDivert](https://github.com/basil00/WinDivert).

**LGPL v3 или GPL v2 на выбор**, есть и коммерческая лицензия; текст — файл
`LICENSE` проекта (в нём LGPL v3, GPL v3 и GPL v2), в архиве — рядом с движком.
До 22.10 здесь значилось «GPL v3» и стояла только ссылка. Метаданных
в файлах нет; они взяты из установки Zapret GUI той версии, что названа
в `vendor/zapret-gui/VERSION.txt`.

**О подписи драйвера.** `Monkey64.sys` — переименованный драйвер WinDivert,
подписанный **成都密思听科技有限公司**, сторонней организацией, не имеющей
отношения к проекту WinDivert. Переименование и чужая подпись — обычная
практика в этой области: Windows не загружает неподписанные драйверы ядра,
а подпись Microsoft получить трудно. Подпись действительна, система драйвер
принимает.

Знать об этом стоит потому, что распространяя сборку, вы ручаетесь за этот
файл. Если такое положение не устраивает — не включайте Zapret в архив
и оставьте его отдельной установкой.

На драйвер перехвата и средства обхода приходятся срабатывания антивирусов:
архив 1.11.0 на VirusTotal (13.12) даёт 2 из 63 — Elastic на WinDivert
(`Windows.Rootkit.WinDivert`) и Kaspersky на средство туннелирования
(`Not-a-virus:UDS:NetTool.Win64.CloudTunnel.a`, где прямо указано, что это не
вирус). Подробнее — раздел «Безопасность и антивирусы» в README.

## Zapret

`engines/zapret/exe/winws2.exe` — с 07.10 родная сборка под Windows от loop-uh
(автора Zapret GUI): [zapret2-fork](https://git.zapret.moe/zapretdiscordyoutube/zapret2-fork),
с 18.12 — выпуск `v1.0.9-136-g6f1382e-native-32-g72db64d-native`
(SHA-256 `10ea8b2e1defb709f921ede1ab7437fabb77145b6adb87b96315ea287faf6fcf`,
сверен с описанием выпуска; 17.12 стоял `v1.0.9-136-g6f1382e-native`
`8cb19c9d…a69b990`), в 1.11.2 (а также ранее в 1.7.0–1.7.2) —
`v1.0.8-103-g63c6fe1-native` (`0f574974…6c152a3e`, временный откат с
`v1.0.8-128-g43b95e9-native`, стоявшего в 1.8.0–1.11.1), в 1.6.5–1.6.7 — `v1.0.7-34-gfd8ae05-native-3-g0de505f-native-113-gbb02010-native`
(`d3f878ee…53a1c1f`), в 1.6.4 — `…-native-101-g928984d-native` (`90cfe5f8…b92a63ba`),
в 1.6.3 — `…-native-67-ge2bb3c5-native` (`673fac55…94f40869c`),
в 1.6.2 — `…-native-39-g3be561a-native` (`cbf227e8…ba40354e`),
в 1.6.1 — `…-native-24-g7513f59-native` (`4a8a5579…b191030514`),
в 1.6.0 — `…-native-10-gdd65679-native` (`28f55a11…c2da1b2f2e`),
в 1.5.1–1.5.5 — `…-native-6-gd5f65b7-native`
(`05cd64e6…ed9aabc5`), в 1.5.0 — `…-native-2-gfe91a63-native` (`17fdb2cd…2e458c64`),
в 1.4.1 — `v1.0.7-34-gfd8ae05-native` (`b24d1e85…7c1136dee`),
в 1.2.4–1.4.0 — `v1.0.6-49-g9600a09-native` (`1a02c60e…d4a01fd2`),
в 1.2.2–1.2.3 — `v1.0.6-33-gcb4b3d2-native` (`a8755b37…ae17f061`),
в 1.2.1 стоял `v1.0.6-31-gb18c712-native` (`8767b3fd…3a05dd4d`),
в 1.1.0–1.2.0 — `v1.0.6-25-g26fb2e8-native`
(`b36e701abb1cb5f47382ec689e8a4369f6e427f6540fd6a1c23f76e5af7ed25a`), в 0.16.1–1.0.0 стоял `v1.0.5.2-41-g204fd66-native-5-gdc41b27-native`
(`2151eabfd33562419b333eb6242bb3020cca524b218e54acadf4e4bd77642b63`), в 0.15.1–0.16.0 —
`v1.0.5.2-41-g204fd66-native-3-g9528c5b-native`, в 0.14.2–0.15.0 —
`v1.0.5.2-41-g204fd66-native`. Это исходники bol-van (у нынешнего — выпуск 1.0.9
и последующие правки `upstream/master`), а вместо Cygwin — своя прослойка (`nfq2/winnative/` форка):
файлы, пути, разбор командной строки, сигналы, пакетная отправка пакетов,
быстрый поиск процессов через `WinDivert SOCKET` для `--applist`.
Поверх — правки самой прослойки и одна правка выхода движка (`839a5045`).
Внутри статически собраны LuaJIT и zlib.
Единственный файл лицензии форка — MIT bol-van (`docs/LICENSE.txt`, годы
2016–2026); своего уведомления у прослойки нет. С 03.10 до 07.10 стоял выпуск
bol-van 1.0.5.2 (коммит `6b6c63e3`), до того — копия из Zapret GUI, версия 1.0.3.
В нашей копии файлов Zapret GUI (`vendor/zapret-gui`) его winws2 нет вовсе:
движок — только наш, из `tools\`.

И шесть модулей его библиотеки в `engines/zapret/lua/`:
`zapret-lib.lua`, `zapret-antidpi.lua`, `zapret-auto.lua`, `zapret-obfs.lua`,
`zapret-pcap.lua`, `zapret-tests.lua` — эти по-прежнему из Zapret GUI. С копии
21.1.7.201 (24.10) первые пять побайтно те же, что в выпуске bol-van 1.0.6,
`zapret-tests.lua` — старее (пресеты его не подключают); номер совместимости
Lua у них и у winws2 один (6). Оттуда же
часть образцов пакетов в `bin/` и частей фильтра в `windivert.filter/`.

**Cygwin больше не входит.** До 07.10 архив вёз `engines/zapret/exe/cygwin1.dll`
(версия 3.4.10, © Cygwin Authors 1996–2023, Red Hat, GNU LGPL v3): winws2
bol-van собран под Cygwin и без него не запускается. Упаковка кладёт его,
только если выбранный `winws2.exe` на него ссылается; родная сборка — нет.
У обновившихся старый файл может остаться в папке — его ничто не загружает.

Всё остальное в `engines/zapret/` — не его, а Zapret GUI, о нём следующий
раздел. До 30.09 этот документ приписывал bol-van папку целиком, и это было
неверно.

**MIT License, Copyright (c) 2016–2024 bol-van.** «Zapret 2»
([github.com/bol-van/zapret2](https://github.com/bol-van/zapret2)) — форк проекта
[bol-van/zapret](https://github.com/bol-van/zapret), и условия наследуются
от него. Текст лежит в `engines/zapret/LICENSE.txt`.

MIT разрешает распространение в любом виде, включая состав архива, и требует
единственного: чтобы уведомление об авторстве и текст лицензии сопровождали
копии. Именно это мы и делаем.

Оговорка о происхождении текста: в установке Zapret файла лицензии нет ни
одного, у `winws2.exe` пусты поля версии, автора и копирайта. Текст взят
из первоисточника — [docs/LICENSE.txt](https://github.com/bol-van/zapret/blob/master/docs/LICENSE.txt)
в репозитории bol-van. Там он лежит не в корне, поэтому GitHub его
не распознаёт и показывает репозиторий как «без лицензии»; это особенность
размещения файла, а не отсутствие условий.

## Zapret GUI

Программа **Zapret GUI**, автор — **loop-uh**:
[wiki.zapret.moe](https://wiki.zapret.moe/), исходники —
[git.zapret.moe/zapretdiscordyoutube/zapretgui](https://git.zapret.moe/zapretdiscordyoutube/zapretgui).
Папка `engines/zapret/` в архиве собрана из нашей копии её файлов —
[`vendor/zapret-gui`](../vendor/zapret-gui) в репозитории — плюс наш winws2
и наши списки и образцы с приставкой `nz-`; на этих файлах NetZapret стоит
не меньше, чем на самом winws2. Копия снята с установки Zapret GUI (какой
версии и когда — в `vendor/zapret-gui/VERSION.txt`) и обновляется только
решением владельца, а не сама вместе с Zapret GUI. Из Zapret GUI взято:

* **сценарии десинка на lua** — пятнадцать модулей в `engines/zapret/lua/`:
  `combined-detector.lua`, `custom_diag.lua`, `custom_funcs.lua`,
  `domain-grouping.lua`, `fakemultidisorder.lua`, `fakemultisplit.lua`,
  `init_vars.lua`, `silent-drop-detector.lua`, `strategies.lua`,
  `strategy-lock-manager.lua`, `strategy-stats.lua`, `zapret-16kb.lua`,
  `zapret-multishake.lua`, `zapret-rst-flood.lua`, `zapret-wgobfs.lua` —
  и файл со стратегиями `circular-config.txt` рядом с ними (пять устаревших
  `strategies-*-source.txt` убраны с копии 21.1.7.313). Наши пресеты Universal V10, V11, V11 Lite, V12, V12 Lite, V13, V13 Lite, V13 YT FIX, V14 и V14 Lite грузят пять из этих
  модулей: на одном winws2 от bol-van они бы не поднялись;
* **списки доменов и адресов** в `engines/zapret/lists/` — мы их не изменяем
  и не дополняем, только читаем. Один из них, `ipset-all.txt`, в установку
  пришёл от Flowseal — о нём следующий раздел;
* **реестр блокировок** — `config/lists/russia-blacklist.txt`, наша копия
  его `lists/russia-blacklist.txt` (снята 15.10.2026 с файла от 05.07.2026,
  117 132 имени) и пять российских имён из его же `other.txt`
  и `rutracker.txt`. Лежит у нас, а не берётся из установки, по тому же
  правилу, что все наши списки: маршрут «Реестр блокировок РФ» и правило
  российских зон опираются на него, и состав задаём мы;
* **образцы пакетов** в `engines/zapret/bin/` — те, которых нет у bol-van;
* **пресеты** в `presets/` — формат и сами наборы секций. Сверка с установкой
  30.09: четыре пресета совпадают с её пресетами дословно, семь отличаются
  на одну — двенадцать строк, а Universal V7–V10 в установке нет — они
  собраны уже здесь, но из тех же секций и в том же формате. 08.10 убраны
  Universal V5, V5 (game filter), V5 my, V6, V6 voicefix, V7 и V8 diag.
  С 14.11 — «Default + YouTube no QUIC + wssize», встроенный пресет
  Zapret GUI 2.44, без изменений (дописано только описание);
* **каталог адресов**. `config/catalog.zapret.yaml` — выборка из каталога
  установки (`system/hosts_catalog.sqlite3`): те записи «имя — адрес», что
  ответили при проверке в день сборки. Сам каталог `pack.cmd` тоже кладёт
  в архив — из той же копии. Это адреса чужих публичных
  DNS-сервисов (XBOX DNS, Comss DNS и других), то есть ответы, которые
  те раздают всем желающим; собрал их в каталог автор Zapret GUI;
* **пины напрямую**. `config/pin-solutions.yaml` — раздел «Напрямую» того же
  каталога (версия 2026.10.01.1, снят 06.10): двенадцать сервисов, у которых
  имя прибивается к адресу как есть, — Instagram, X, YouTube, Discord и другие.
  Взяты имена и адреса; какой пин чей (адрес самого сервиса или посредника)
  и как с ним обходится щит, решено здесь, по замеру. Одно из решений,
  голосовые узлы Discord на одном адресе Cloudflare, в самом каталоге названо
  «Решение от Flowseal»;
* **сборка драйвера** — `Monkey64.sys`, о котором сказано в разделе WinDivert,
  едет в том виде, в каком лежит в установке Zapret GUI;
* **архитектура обвязки нативного C-оркестратора** (с 02.01.2027) — модель
  состояний, поуровневая проверка закрытых по IP адресов (`closed-ips.txt`,
  `WN_REDIRECT`), пассивный детектор сбоев провайдера по свидетелям `pass` и
  `ipset-ru-white.txt`, наблюдение `SYN_SENT`, статистика сессии, журнал
  программ по сайтам и резервные копии базы знаний в `src/NetZapret.Zapret/Orchestra/`
  и `src/NetZapret.Supervisor/Orchestra/` спроектированы с опорой на
  исходники `src/orchestra/` Zapret GUI (MIT), с адаптацией под гибридный
  VPN-слой NetZapret (без телеметрии и без скрытых правок `hosts`).

**MIT License, Copyright (c) 2025–2026 censorliber.** Так правообладатель назван
в самом файле лицензии —
[docs/LICENSE](https://git.zapret.moe/zapretdiscordyoutube/zapretgui/src/branch/main/docs/LICENSE)
в репозитории проекта; коммиты в репозитории подписаны loop-uh. Строка
приведена дословно, как того требует MIT, а текст целиком лежит
в `engines/zapret/LICENSE-ZapretGUI.txt` (в репозитории —
[docs/licenses/zapretgui-MIT.txt](licenses/zapretgui-MIT.txt)). В нём же сам
Zapret GUI называет, что взял у bol-van.

Оговорка о точности. Какие именно образцы пакетов и части фильтра WinDivert
в установке принадлежат bol-van, а какие добавлены Zapret GUI, пофайлово
не разобрано: сверены только модули lua (30.09, по каталогу `lua/`
репозитория zapret2). Лицензия у обоих одна — MIT, и оба уведомления едут
рядом с файлами.

### v2fly/domain-list-community

Открытый каталог доменов по сервисам —
[github.com/v2fly/domain-list-community](https://github.com/v2fly/domain-list-community),
MIT. Кода из него нет; 01.10 по сверке с ним в наши списки `config/lists/`
добавлены около сорока имён (Gemini, ChatGPT, Notion, Perplexity, JetBrains AI,
Telegram, Docker, Minecraft, Spotify) — каждое подписано в своём файле.

### Zapret KVN

VPN-клиент той же команды —
[git.zapret.moe/zapretkvn/zapret-kvn](https://git.zapret.moe/zapretkvn/zapret-kvn),
GPL v3. Кода из него в NetZapret нет. Взят только **список из двенадцати
имён** для выключателя «Прятать VPN от российских приложений»
(`src/NetZapret.Core/Rules/VpnHiding.cs`): сервисы «узнать свой адрес»
и адреса, к которым ходят приложения Яндекса, VK, MAX и 2ГИС, — из правила
блокировки в шаблоне его конфига sing-box (`default.json`, сверка 01.10
по версии 0.8.4). Это перечень доменных имён, а не код; назван здесь,
чтобы не выдавать чужую находку за свою. Распоряжаемся мы им иначе:
KVN эти имена блокирует, мы пускаем напрямую.

## zapret-discord-youtube

Сборка **zapret-discord-youtube**, автор — **Flowseal**:
[github.com/Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube).
Отсюда взято семь вещей:

* **game filter** — выключатель на вкладке «Десинк». У Flowseal это
  выключатель в `service.bat`: он открывает двум последним секциям каждого
  `.bat` порты 1024–65535. У нас те же две секции дописываются к любому
  пресету (`GameFilter` в коде). Отбор по `ipset-all` и `ipset-exclude`,
  обрезка на четвёртом пакете, рецепты — секции его `general (ALT11).bat`
  для Zapret 2 (с 08.12 обновлены по выпуску 2.0.0: разделены
  `tls_client_hello`, `http_req` и `unknown`, `tcp_ts=-600000`, `seqovl=661`);
* **список адресов** `engines/zapret/lists/ipset-all.txt` — облака, хостинги
  и Cloudflare, по которым game filter отбирает трафик. Сверка 30.09: все
  33 048 записей нашего файла совпадают с `lists/ipset-all.txt.backup`
  в репозитории Flowseal. К нам он попадает с файлами Zapret GUI (`vendor/zapret-gui`);
* **три образца пакетов**, которыми эти секции пользуются:
  `bin/tls_clienthello_www_sferum_ru.bin` (до 21.10 — `tls_clienthello_max_ru.bin`;
  Flowseal сменил подделку в 1.10.4), `bin/stun2.bin` и `bin/ACTIVE_GAME_UDP.bin`.
  Сверка 30.09: побайтно те же файлы, что в `bin/` его репозитория. Тоже
  едут с файлами Zapret GUI;
* **семь приветствий V3nilla** из его 1.10.4 (PR 17925, 20.10): TLS с именами
  awswaf.com, steam-chat.com, steamstatic.com, teamspeak.com и QUIC lemana.pro,
  steam-chat.com, steamstatic.com. Лежат в `config/blobs/`, едут как
  `engines/zapret/bin/nz-*.bin`; сверены хэшами с `bin/` его репозитория 21.10.
  Ими пользуются рецепты каталога «Приветствие … (Flowseal)»;
* **четыре образца пакетов Google из его выпуска 2.0.0** (03.12, добавлены 08.12):
  `quic_initial_www_google_com_2.bin` (1250 Б, QUIC v1),
  `quic_initial_www_google_com_3.bin` (1200 Б, QUIC GREASE),
  `tls_clienthello_www_google_com_2.bin` (717 Б) и
  `tls_clienthello_www_google_com_3.bin` (600 Б). Лежат в `config/blobs/`,
  едут как `engines/zapret/bin/nz-*.bin` (не перекрывая одноимённый файл
  Zapret GUI) и доступны в «Подделках секций» на вкладке «Десинк»;
* **модуль `lua/quic-upgrade.lua`** из его выпуска 2.0.0 (03.12): подделка
  заголовка QUIC v2 с настоящими Connection IDs перед первым `QUIC v1 Initial`.
  Лежит в `config/lua/quic-upgrade.lua`, едет как
  `engines/zapret/lua/nz-quic-upgrade.lua`, используется в пресетах
  «Universal V14» и «Universal V14 Lite» в паре после `fake`;
* **пресет `presets/Flowseal ALT11.txt`** (добавлен 02.01.2027) — порт
  `general (ALT11).bat` выпуска 2.0.0 (коммит `5c5e0ca`, режим IPSet loaded):
  `Domain Quic`, `Discord Voice` (`ACTIVE_DISCORD_UDP.bin` ×6 без `--out-range`
  и `ip_autottl`), `Discord Media`, `Youtube`, `Domain TLS`, `IP Quic`, `IP TLS`;
  секции Game Filter подключаются штатным выключателем «Game filter».

**MIT License, Copyright (c) 2016–2026 bol-van, Copyright (c) 2024–2026
Flowseal** — обе строки стоят в его
[LICENSE.txt](https://github.com/Flowseal/zapret-discord-youtube/blob/main/LICENSE.txt),
и приводятся как есть. Текст целиком — в `engines/zapret/LICENSE-Flowseal.txt`
(в репозитории — [docs/licenses/flowseal-MIT.txt](licenses/flowseal-MIT.txt)).

Исполняемых файлов из этой сборки в архиве нет: winws2 и WinDivert у нас свои,
описанные выше. Остальные образцы пакетов в `bin/` с его репозиторием
не сверялись.

## tg-ws-proxy-rs и tg-ws-proxy

Прокси вкладки «TG Proxy» (с 07.10) — **tg-ws-proxy-rs**, автор — **valnesfjord**:
[github.com/valnesfjord/tg-ws-proxy-rs](https://github.com/valnesfjord/tg-ws-proxy-rs),
порт на Rust программы **tg-ws-proxy** того же **Flowseal**:
[github.com/Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy).
Едет как есть, исполняемым файлом выпуска 2.9.0 (`engines/tg-ws-proxy/tg-ws-proxy.exe`,
архив сверен с их `SHA256SUMS` и `digest` GitHub: `93848b88…fcaee873`; в 1.11.2 стоял 2.8.3, в 1.8.0–1.11.1 — 2.8.2, в 1.7.0–1.7.2 — 2.7.3, в 1.6.4–1.6.7 — 2.7.2, в 1.4.0–1.6.2 — 2.7.0); запускает его наш надзор. Список доменов
за Cloudflare, через которые прокси ведёт Telegram, ведёт проект Flowseal:
прокси берёт его из `.github/cfproxy-domains.txt` репозитория tg-ws-proxy,
а не ответил GitHub — из копии, зашитой в сам прокси.

**MIT License, Copyright (c) 2026 valnesfjord** и **MIT License, Copyright (c)
2026 Flowseal** — строки из их файлов LICENSE, приводятся как есть. Тексты
целиком — `engines/tg-ws-proxy/LICENSE` и `engines/tg-ws-proxy/LICENSE-Flowseal-tg-ws-proxy.txt`.

## dnscrypt-proxy

Раздел «Шифрованные» вкладки DNS (с 04.11) — DNSCrypt, анонимный DNSCrypt и ODoH —
держит **dnscrypt-proxy**, автор — **Frank Denis**:
[github.com/DNSCrypt/dnscrypt-proxy](https://github.com/DNSCrypt/dnscrypt-proxy).
Едет как есть, исполняемым файлом выпуска 2.1.22 (`engines/dnscrypt/dnscrypt-proxy.exe`,
архив `dnscrypt-proxy-win64-2.1.22.zip` сверен с `digest` выпуска на GitHub:
`6b2146a4…013878`; в 1.6.5–1.11.2 стоял 2.1.21, в 1.4.0–1.6.4 — 2.1.20); запускает его наш надзор, конфиг собирает программа.
Рядом — снимок списков серверов и релеев проекта
[DNSCrypt/dnscrypt-resolvers](https://github.com/DNSCrypt/dnscrypt-resolvers)
(`v3`, с подписями minisign, обновлён 17.12): прокси стартует с них и обновляет сам. Файла лицензии
у списков нет — их публикуют для того, чтобы dnscrypt-proxy их скачивал.

**ISC License, Copyright (c) 2018-2026, Frank Denis** — строка из файла LICENSE,
приводится как есть. Текст целиком — `engines/dnscrypt/LICENSE`.

## Manrope

Шрифт **Manrope** (с 20.10) — в списке шрифтов «Оформления», для тех, у кого
его нет в Windows. Автор — **Михаил Шаранда**, исходники —
[github.com/googlefonts/manrope](https://github.com/googlefonts/manrope);
оттуда же шесть статических начертаний (`fonts/ttf`, Light–ExtraBold), без
правок. Едут ресурсом внутри `NetZapret.exe`, отдельными файлами в архиве
их нет.

**SIL Open Font License 1.1, Copyright 2018 The Manrope Project Authors** —
строка из их файла OFL.txt, приводится как есть; зарезервированного имени
шрифта у него нет. OFL разрешает встраивать шрифт в программу и
распространять вместе с ней, если рядом лежат уведомление и текст лицензии —
`LICENSE-Manrope.txt` в корне архива. Продавать сам шрифт отдельно она
не разрешает; мы и не продаём.

## Сам NetZapret

Всё, что вне `engines/`, написано в рамках этого проекта и распространяется
под **MIT License** — текст в [LICENSE](../LICENSE) в корне репозитория.

Отдельные части слоя подписок — пресеты `User-Agent` (включая заголовки
Mikan/Kabosu), расширенный разворот обёрток ссылок (`kabosu://`, `v2raytun://`,
`sing-box://`) и перенос `reuse-settings` / `downloadSettings` для split XHTTP
в `src/NetZapret.Subscriptions/SubscriptionUserAgent.cs`, `SubscriptionClient.cs`
и `XhttpSettings.cs` — основаны на проекте
[Aclerr/netzapret-sub-ua-bridge](https://github.com/Aclerr/netzapret-sub-ua-bridge)
(**MIT License, Copyright (c) 2026 Acler**).

Совместимость с составом сомнений не вызывает: MIT ничему не противоречит,
а движки остаются на своих условиях и запускаются отдельными процессами.
