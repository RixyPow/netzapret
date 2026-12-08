# Приёмник отчётов NetZapret (Cloudflare Worker)

Принимает собранный архив `netzapret-report-*.zip` и описание проблемы из окна NetZapret и пересылает их разработчику через Telegram Bot API. Токен бота хранится только в секретах Cloudflare и не попадает в `NetZapret.exe`.

## Развёртывание

1. Создайте бота в `@BotFather` и получите `TELEGRAM_BOT_TOKEN`.
2. Добавьте бота в закрытую группу/канал (или напишите ему в личку) и узнайте `TELEGRAM_CHAT_ID` (для супергруппы с темами — также `TELEGRAM_THREAD_ID`).
3. Разверните воркер любым способом:
   - **Через панель Cloudflare:** Workers & Pages → Create Worker → вставьте `worker.js` → Settings → Variables and Secrets → добавьте секреты `TELEGRAM_BOT_TOKEN` и `TELEGRAM_CHAT_ID` (и при желании `TELEGRAM_THREAD_ID`).
   - **Через CLI (`wrangler`):**
     ```sh
     cd tools/report-worker
     npx wrangler deploy
     npx wrangler secret put TELEGRAM_BOT_TOKEN
     npx wrangler secret put TELEGRAM_CHAT_ID
     ```
4. Впишите выданный URL (например, `https://netzapret-report-worker.<имя>.workers.dev/report` или свой домен) в `ReportSender.DefaultEndpoint` в `src/NetZapret.Supervisor/ReportSender.cs`.

## Защита и приватность

- Принимаются только реальные ZIP-архивы (проверка сигнатуры `PK\x03\x04`) размером до 10 МБ с непустым описанием.
- Ограничение частоты: не больше 3 отчётов за 10 минут с одного IP (хэш IP хранится только в краткоживущем кэше Cloudflare и никуда не логируется).
- При недоступности воркера напрямую NetZapret автоматически повторяет отправку через запущенный туннель (`health-in`).
