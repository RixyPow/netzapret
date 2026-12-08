// Приёмник отчётов NetZapret для Cloudflare Workers.
// Принимает multipart/form-data от NetZapret.exe (поле report — ZIP-архив,
// description — описание проблемы, contact/version/mode/isp/errors — метаданные)
// и пересылает обращение разработчику через Telegram Bot API.
//
// Секреты (задаются через `wrangler secret put` или в панели Cloudflare Workers):
//   TELEGRAM_BOT_TOKEN — токен бота из @BotFather
//   TELEGRAM_CHAT_ID   — ID закрытой группы/канала/личного чата разработчика
//   TELEGRAM_THREAD_ID — (необязательно) ID темы в супергруппе-форуме

const MAX_ARCHIVE_BYTES = 10 * 1024 * 1024; // 10 МБ
const MAX_DESCRIPTION_CHARS = 2000;
const MAX_CONTACT_CHARS = 120;
const RATE_LIMIT_WINDOW_SEC = 600; // 10 минут
const RATE_LIMIT_MAX = 3;          // не больше 3 отчётов за окно с одного IP

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/health")) {
      return json({ ok: true, service: "netzapret-report-worker" }, 200);
    }

    if (request.method !== "POST" || (url.pathname !== "/" && url.pathname !== "/report")) {
      return json({ ok: false, error: "Метод не поддерживается." }, 405);
    }

    if (!env.TELEGRAM_BOT_TOKEN || !env.TELEGRAM_CHAT_ID) {
      return json({ ok: false, error: "Приёмник не настроен на сервере." }, 500);
    }

    // Ограничение частоты по IP через встроенный Cache API Cloudflare (работает на бесплатном тарифе).
    const limited = await checkRateLimit(request);
    if (limited) {
      return json({ ok: false, error: "Слишком много отправок подряд — попробуйте через 10 минут." }, 429);
    }

    const contentLength = Number(request.headers.get("content-length") || "0");
    if (contentLength > MAX_ARCHIVE_BYTES + 64 * 1024) {
      return json({ ok: false, error: "Архив слишком большой (лимит 10 МБ)." }, 413);
    }

    let form;
    try {
      form = await request.formData();
    } catch {
      return json({ ok: false, error: "Неверный формат запроса (ожидается multipart/form-data)." }, 400);
    }

    const description = clamp(form.get("description"), MAX_DESCRIPTION_CHARS);
    if (!description) {
      return json({ ok: false, error: "Нужно заполнить описание проблемы." }, 400);
    }

    const file = form.get("report");
    if (!(file instanceof File)) {
      return json({ ok: false, error: "В запросе нет файла отчёта." }, 400);
    }

    if (file.size <= 4) {
      return json({ ok: false, error: "Файл отчёта пуст." }, 400);
    }

    if (file.size > MAX_ARCHIVE_BYTES) {
      return json({ ok: false, error: "Архив слишком большой (лимит 10 МБ)." }, 413);
    }

    const bytes = new Uint8Array(await file.arrayBuffer());
    if (bytes[0] !== 0x50 || bytes[1] !== 0x4b || bytes[2] !== 0x03 || bytes[3] !== 0x04) {
      return json({ ok: false, error: "Файл отчёта должен быть ZIP-архивом." }, 400);
    }

    const contact = clamp(form.get("contact"), MAX_CONTACT_CHARS);
    const version = clamp(form.get("version"), 80);
    const mode = clamp(form.get("mode"), 100);
    const isp = clamp(form.get("isp"), 120);
    const errors = clamp(form.get("errors"), 200);

    const ticketId = makeTicketId();
    const safeName = sanitizeFilename(file.name, ticketId);

    const headerLines = [`<b>Отчёт ${escapeHtml(ticketId)}</b>`];
    if (version) headerLines.push(`<b>Версия:</b> ${escapeHtml(version)}`);
    if (mode) headerLines.push(`<b>Режим:</b> ${escapeHtml(mode)}`);
    if (isp) headerLines.push(`<b>Оператор:</b> ${escapeHtml(isp)}`);
    if (errors) headerLines.push(`<b>Коды:</b> <code>${escapeHtml(errors)}</code>`);
    if (contact) headerLines.push(`<b>Контакт:</b> ${escapeHtml(contact)}`);

    const fullText = `${headerLines.join("\n")}\n\n<b>Описание:</b>\n${escapeHtml(description)}`;

    // Лимит подписи к документу в Telegram — 1024 символа. Если описание длинное,
    // отправляем файл с шапкой и вторым сообщением — полный текст.
    const fitsInCaption = fullText.length <= 1024;
    const caption = fitsInCaption ? fullText : `${headerLines.join("\n")}\n\n<i>Полное описание — следующим сообщением.</i>`;

    const tgForm = new FormData();
    tgForm.append("chat_id", env.TELEGRAM_CHAT_ID);
    if (env.TELEGRAM_THREAD_ID) {
      tgForm.append("message_thread_id", env.TELEGRAM_THREAD_ID);
    }
    tgForm.append("parse_mode", "HTML");
    tgForm.append("caption", caption);
    tgForm.append("document", new Blob([bytes], { type: "application/zip" }), safeName);

    const sendDoc = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendDocument`, {
      method: "POST",
      body: tgForm,
    });

    if (!sendDoc.ok) {
      return json({ ok: false, error: "Не удалось передать отчёт в Telegram." }, 502);
    }

    if (!fitsInCaption) {
      const msgPayload = {
        chat_id: env.TELEGRAM_CHAT_ID,
        parse_mode: "HTML",
        text: `<b>Описание к ${escapeHtml(ticketId)}:</b>\n${escapeHtml(description)}`,
      };
      if (env.TELEGRAM_THREAD_ID) {
        msgPayload.message_thread_id = Number(env.TELEGRAM_THREAD_ID);
      }

      await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendMessage`, {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify(msgPayload),
      });
    }

    return json({ ok: true, id: ticketId }, 200);
  },
};

async function checkRateLimit(request) {
  try {
    const ip = request.headers.get("cf-connecting-ip") || "unknown";
    const hashBuf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(ip));
    const ipHash = Array.from(new Uint8Array(hashBuf).slice(0, 8))
      .map((b) => b.toString(16).padStart(2, "0"))
      .join("");

    const cache = caches.default;
    const key = new Request(`https://rate.netzapret.invalid/report/${ipHash}`);
    const existing = await cache.match(key);
    const count = existing ? Number(await existing.text()) || 0 : 0;

    if (count >= RATE_LIMIT_MAX) {
      return true;
    }

    await cache.put(
      key,
      new Response(String(count + 1), {
        headers: { "cache-control": `max-age=${RATE_LIMIT_WINDOW_SEC}` },
      })
    );
    return false;
  } catch {
    return false;
  }
}

function makeTicketId() {
  const bytes = crypto.getRandomValues(new Uint8Array(3));
  const hex = Array.from(bytes)
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("")
    .toUpperCase();
  return `NZ-${hex}`;
}

function sanitizeFilename(name, ticketId) {
  const base = String(name || "")
    .replace(/[^a-zA-Z0-9._-]/g, "_")
    .slice(0, 80);
  return base.toLowerCase().endsWith(".zip") ? base : `netzapret-report-${ticketId}.zip`;
}

function clamp(value, max) {
  if (typeof value !== "string") return "";
  const trimmed = value.trim();
  return trimmed.length <= max ? trimmed : trimmed.slice(0, max);
}

function escapeHtml(text) {
  return String(text)
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;");
}

function json(payload, status) {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "content-type": "application/json; charset=utf-8" },
  });
}
