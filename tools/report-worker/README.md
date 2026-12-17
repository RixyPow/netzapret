# Приёмник отчётов NetZapret (Cloudflare Worker)

Принимает собранный архив `netzapret-report-*.zip` и описание проблемы из окна NetZapret и пересылает их разработчику через Telegram Bot API. Токен бота хранится только в секретах Cloudflare и не попадает в `NetZapret.exe`.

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
   Флаг `--keep-vars` (и `keep_vars = true` в `wrangler.toml`) сохраняет переменные, заданные в веб-панели Cloudflare. Привязка `[[ratelimits]]` (`REPORT_LIMITER`, 3 отправки за 60 секунд) и `[[kv_namespaces]]` (`RATE_LIMIT_KV`, 3 отправки за 10 минут; при своём развёртывании создать через `npx wrangler kv namespace create RATE_LIMIT_KV`) бесплатны на Workers Free и работают на `*.workers.dev`.
4. Впишите выданный URL (например, `https://reports.<поддомен>.workers.dev/report` или свой домен) в `ReportSender.DefaultEndpoint` в `src/NetZapret.Supervisor/ReportSender.cs`.

## Защита и приватность

- Принимаются только целые ZIP-архивы (проверка сигнатур `PK\x03\x04` и `PK\x05\x06`) размером до 10 МБ с непустым описанием.
- Ограничение частоты (два бесплатных слоя): встроенный Cloudflare Rate Limiting API (`REPORT_LIMITER`, 3 отправки за 60 с) + Workers KV (`RATE_LIMIT_KV`, 3 отправки за 10 мин с одного SHA-256 хэша IP; сам IP никуда не логируется).
- При недоступности воркера напрямую NetZapret автоматически повторяет отправку через запущенный туннель (`health-in`).
