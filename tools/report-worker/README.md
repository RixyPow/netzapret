# Приёмник отчётов и ответов NetZapret (Cloudflare Worker)

Принимает собранный архив `netzapret-report-*.zip` и описание проблемы из окна NetZapret, пересылает их разработчику через Telegram Bot API, раздаёт резервное зеркало `docs/notices.json` (`/notices`) и доставляет анонимные ответы разработчика по отправленным отчётам обратно в колокольчик NetZapret (`/replies` + `/telegram-webhook`). Токен бота хранится только в секретах Cloudflare и не попадает в `NetZapret.exe`.

## Развёртывание

1. Создайте бота в `@BotFather` и получите `TELEGRAM_BOT_TOKEN`.
2. Добавьте бота в закрытую группу/канал (или напишите ему в личку) и узнайте `TELEGRAM_CHAT_ID` (для супергруппы с темами — также `TELEGRAM_THREAD_ID`).
3. Разверните воркер через `wrangler` (бесплатный тариф Workers Free, работает на `*.workers.dev`):
   ```sh
   cd tools/report-worker
   npx wrangler deploy --keep-vars
   npx wrangler secret put TELEGRAM_BOT_TOKEN
   npx wrangler secret put TELEGRAM_CHAT_ID
   ```
   Флаг `--keep-vars` (и `keep_vars = true` в `wrangler.toml`) сохраняет переменные, заданные в веб-панели Cloudflare. Привязка `[[ratelimits]]` (`REPORT_LIMITER`, 3 отправки за 60 секунд) и `[[kv_namespaces]]` (`RATE_LIMIT_KV`, 3 отправки за 10 минут + хранение ответов 45 суток; при своём развёртывании создать через `npx wrangler kv namespace create RATE_LIMIT_KV`) бесплатны на Workers Free и работают на `*.workers.dev`.
4. Впишите выданный URL (например, `https://reports.<поддомен>.workers.dev/report` или свой домен) в `ReportSender.DefaultEndpoint` в `src/NetZapret.Supervisor/ReportSender.cs`.

## Включение ответов по отчётам через Telegram

Чтобы отвечать пользователям прямо из Telegram (они увидят ответ в колокольчике NetZapret без указания Telegram/почты):

1. Придумайте случайную строку (например 32 символа латиницы и цифр) и запишите её в секрет:
   ```sh
   cd tools/report-worker
   npx wrangler secret put TELEGRAM_WEBHOOK_SECRET
   ```
2. Зарегистрируйте вебхук у Telegram Bot API (подставьте свой токен бота, домен воркера и тот же секрет):
   ```sh
   curl -X POST "https://api.telegram.org/bot<TELEGRAM_BOT_TOKEN>/setWebhook" \
     -H "Content-Type: application/json" \
     -d '{"url":"https://reports.<поддомен>.workers.dev/telegram-webhook","secret_token":"<TELEGRAM_WEBHOOK_SECRET>","allowed_updates":["message","channel_post"]}'
   ```
3. Как отвечать в Telegram:
   - Сделайте **Reply (Ответить)** прямо на сообщение бота с файлом отчёта (или на второе сообщение с полным описанием) и напишите текст ответа.
   - Либо отправьте команду `/reply NZ-XXXXXX текст ответа`.
   - Можно добавить тег раздела (например `#dns`, `#desync`, `#routes`, `#vpn`, `#tgproxy`, `#update`, `#doctor`, `#hosts`) — тег уберётся из текста и превратится в кнопку перехода прямо в этот раздел окна. Любая `https://`-ссылка в ответе также станет кнопкой «Открыть ссылку».
   - Бот подтвердит сохранение ответа сообщением в тот же чат.
   - Чтобы ответить разработчику, пользователь собирает свежий отчёт в рамках того же открытого обращения (`POST /report` с `ticketId` + `X-Ticket-Token`): новый архив приходит в Telegram реплаем в ту же ветку (`Продолжение NZ-XXXXXX`), а TTL обращения продлевается на 45 суток.

## Защита и приватность

- Принимаются только целые ZIP-архивы (проверка сигнатур `PK\x03\x04` и `PK\x05\x06`) размером до 10 МБ с непустым описанием.
- Ограничение частоты (два бесплатных слоя): встроенный Cloudflare Rate Limiting API (`REPORT_LIMITER`, 3 отправки за 60 с) + Workers KV (`RATE_LIMIT_KV`, 3 отправки за 10 мин с одного SHA-256 хэша IP; сам IP никуда не логируется).
- Ответы по отчётам защищены 128-битным `replyToken`, который хранится в `RATE_LIMIT_KV` только в виде SHA-256 хэша (TTL 45 суток) и выдаётся один раз клиенту при отправке отчёта. Вебхук принимает сообщения только с совпавшим `TELEGRAM_WEBHOOK_SECRET` и только из `TELEGRAM_CHAT_ID` (+ `TELEGRAM_THREAD_ID`, если задан).
- При недоступности воркера напрямую NetZapret автоматически повторяет отправку и проверку ответов через запущенный туннель (`health-in`).
