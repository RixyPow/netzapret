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
const MAX_REQUEST_BYTES = MAX_ARCHIVE_BYTES + 64 * 1024;
const MAX_DESCRIPTION_CHARS = 2000;
const MAX_CONTACT_CHARS = 120;
const KV_WINDOW_SEC = 600; // 10 минут (если дополнительно подключён RATE_LIMIT_KV)
const KV_MAX = 3;          // не больше 3 отчётов за окно KV с одного IP

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/health")) {
      return json({ ok: true, service: "netzapret-report-worker" }, 200);
    }

    if (request.method !== "POST" || (url.pathname !== "/" && url.pathname !== "/report")) {
      return json({ ok: false, error: "Метод не поддерживается." }, 405);
    }

    // Отсекаем кросс-доменные браузерные запросы и случайных сканеров ДО обращения к KV.
    const origin = request.headers.get("origin");
    if (origin && origin.trim().length > 0) {
      return json({ ok: false, error: "Запросы из браузера не поддерживаются." }, 403);
    }

    if (request.headers.get("x-netzapret-client") !== "1") {
      return json({ ok: false, error: "Требуется клиент NetZapret." }, 403);
    }

    if (!env.TELEGRAM_BOT_TOKEN || !env.TELEGRAM_CHAT_ID) {
      return json({ ok: false, error: "Приёмник не настроен на сервере." }, 500);
    }

    // Быстрый лимит по IP без траты квоты записей KV — до разбора тела.
    const ipHash = await hashClientIp(request);
    const fastLimit = await checkBindingRateLimit(ipHash, env);
    if (fastLimit.limited) {
      return rateLimitedResponse(fastLimit.retryAfter);
    }

    const contentType = request.headers.get("content-type") || "";
    if (!contentType.toLowerCase().includes("multipart/form-data")) {
      return json({ ok: false, error: "Неверный формат запроса (ожидается multipart/form-data)." }, 400);
    }

    const rawContentLength = request.headers.get("content-length");
    if (rawContentLength !== null) {
      const contentLength = Number(rawContentLength);
      if (!Number.isFinite(contentLength) || contentLength < 0) {
        return json({ ok: false, error: "Некорректный заголовок Content-Length." }, 400);
      }
      if (contentLength > MAX_REQUEST_BYTES) {
        return json({ ok: false, error: "Архив слишком большой (лимит 10 МБ)." }, 413);
      }
    }

    // Ограничиваем фактический объём потока и при chunked-передаче без Content-Length.
    const bodyRead = await readBodyLimited(request, MAX_REQUEST_BYTES);
    if (bodyRead.tooLarge) {
      return json({ ok: false, error: "Архив слишком большой (лимит 10 МБ)." }, 413);
    }

    let form;
    try {
      form = await new Response(bodyRead.bytes, {
        headers: { "content-type": contentType },
      }).formData();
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
    if (bytes.length < 22 || bytes[0] !== 0x50 || bytes[1] !== 0x4b || bytes[2] !== 0x03 || bytes[3] !== 0x04
        || !hasZipEocd(bytes)) {
      return json({ ok: false, error: "Файл отчёта должен быть целым ZIP-архивом." }, 400);
    }

    // Квоту KV тратим только после полной валидации клиента, описания и целостности ZIP.
    const kvLimit = await checkKvRateLimit(ipHash, env);
    if (kvLimit.limited) {
      return rateLimitedResponse(kvLimit.retryAfter);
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

    const threadIdRaw = env.TELEGRAM_THREAD_ID ? Number(env.TELEGRAM_THREAD_ID) : null;
    const threadId = Number.isInteger(threadIdRaw) && threadIdRaw > 0 ? threadIdRaw : null;

    const tgForm = new FormData();
    tgForm.append("chat_id", env.TELEGRAM_CHAT_ID);
    if (threadId !== null) {
      tgForm.append("message_thread_id", String(threadId));
    }
    tgForm.append("parse_mode", "HTML");
    tgForm.append("caption", caption);
    tgForm.append("document", new Blob([bytes], { type: "application/zip" }), safeName);

    let sendDoc;
    try {
      sendDoc = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendDocument`, {
        method: "POST",
        body: tgForm,
      });
    } catch {
      return json({ ok: false, error: "Сбой соединения с Telegram API." }, 502);
    }

    if (!sendDoc.ok) {
      return json({ ok: false, error: "Не удалось передать отчёт в Telegram." }, 502);
    }

    try {
      const docBody = await sendDoc.json();
      if (!docBody || docBody.ok !== true) {
        return json({ ok: false, error: "Telegram API отклонил отправку файла отчёта." }, 502);
      }
    } catch {
      return json({ ok: false, error: "Некорректный ответ Telegram API." }, 502);
    }

    if (!fitsInCaption) {
      const msgPayload = {
        chat_id: env.TELEGRAM_CHAT_ID,
        parse_mode: "HTML",
        text: `<b>Описание к ${escapeHtml(ticketId)}:</b>\n${escapeHtml(description)}`,
      };
      if (threadId !== null) {
        msgPayload.message_thread_id = threadId;
      }

      try {
        const sendMsg = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendMessage`, {
          method: "POST",
          headers: { "content-type": "application/json" },
          body: JSON.stringify(msgPayload),
        });
        if (!sendMsg.ok) {
          return json({ ok: true, id: ticketId, warning: "Полное описание не доставлено отдельным сообщением." }, 200);
        }
        const msgBody = await sendMsg.json().catch(() => null);
        if (!msgBody || msgBody.ok !== true) {
          return json({ ok: true, id: ticketId, warning: "Полное описание не доставлено отдельным сообщением." }, 200);
        }
      } catch {
        return json({ ok: true, id: ticketId, warning: "Полное описание не доставлено отдельным сообщением." }, 200);
      }
    }

    return json({ ok: true, id: ticketId }, 200);
  },
};

function rateLimitedResponse(retryAfter) {
  const waitText = retryAfter >= 120
    ? "попробуйте через 10 минут."
    : "попробуйте через минуту.";
  return json(
    { ok: false, error: `Слишком много отправок подряд — ${waitText}` },
    429,
    { "retry-after": String(retryAfter) }
  );
}

async function hashClientIp(request) {
  const ip = request.headers.get("cf-connecting-ip") || "unknown";
  const hashBuf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(ip));
  return Array.from(new Uint8Array(hashBuf).slice(0, 8))
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}

async function checkBindingRateLimit(ipHash, env) {
  try {
    if (!env.REPORT_LIMITER || typeof env.REPORT_LIMITER.limit !== "function") {
      return { limited: false, retryAfter: 0 };
    }
    const res = await env.REPORT_LIMITER.limit({ key: `report:${ipHash}` });
    if (!res || !res.success) {
      return { limited: true, retryAfter: 60 };
    }
    return { limited: false, retryAfter: 0 };
  } catch (err) {
    console.error("rate_limit_binding_err:", err instanceof Error ? err.message : String(err));
    return { limited: false, retryAfter: 0 };
  }
}

async function checkKvRateLimit(ipHash, env) {
  try {
    if (!env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.get !== "function") {
      return { limited: false, retryAfter: 0 };
    }
    // Фиксированный временной интервал не сдвигает окно при каждом запросе и снижает гонку TTL.
    const bucket = Math.floor(Date.now() / (KV_WINDOW_SEC * 1000));
    const key = `report:${ipHash}:${bucket}`;
    const existing = await env.RATE_LIMIT_KV.get(key);
    const count = existing ? Number(existing) || 0 : 0;
    if (count >= KV_MAX) {
      return { limited: true, retryAfter: KV_WINDOW_SEC };
    }
    await env.RATE_LIMIT_KV.put(key, String(count + 1), { expirationTtl: KV_WINDOW_SEC + 60 });
    return { limited: false, retryAfter: 0 };
  } catch (err) {
    console.error("rate_limit_kv_err:", err instanceof Error ? err.message : String(err));
    return { limited: false, retryAfter: 0 };
  }
}

async function readBodyLimited(request, maxBytes) {
  if (!request.body) {
    return { tooLarge: false, bytes: new Uint8Array(0) };
  }
  const reader = request.body.getReader();
  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        try { await reader.cancel(); } catch {}
        return { tooLarge: true, bytes: null };
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
  const combined = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    combined.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return { tooLarge: false, bytes: combined };
}

function makeTicketId() {
  const bytes = crypto.getRandomValues(new Uint8Array(3));
  const hex = Array.from(bytes)
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("")
    .toUpperCase();
  return `NZ-${hex}`;
}

function hasZipEocd(bytes) {
  // End of Central Directory (PK\x05\x06) находится в последних 65557 байтах ZIP-файла.
  const minPos = Math.max(0, bytes.length - 65557);
  for (let i = bytes.length - 22; i >= minPos; i--) {
    if (bytes[i] === 0x50 && bytes[i + 1] === 0x4b && bytes[i + 2] === 0x05 && bytes[i + 3] === 0x06) {
      return true;
    }
  }
  return false;
}

function sanitizeFilename(name, ticketId) {
  const base = String(name || "")
    .replace(/[^a-zA-Z0-9._-]/g, "_")
    .replace(/^\.+/, "")
    .slice(0, 80);
  return base.length > 4 && base.toLowerCase().endsWith(".zip")
    ? base
    : `netzapret-report-${ticketId}.zip`;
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

function json(payload, status, extraHeaders) {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "content-type": "application/json; charset=utf-8", ...(extraHeaders || {}) },
  });
}
