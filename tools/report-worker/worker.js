// Приёмник отчётов и центр ответов NetZapret для Cloudflare Workers.
//
// Маршруты:
//   GET  /health           — проверка живости воркера
//   GET  /notices          — зеркало статической ленты объявлений docs/notices.json (кэш 5 мин)
//   POST /report (и /)     — приём ZIP-архива отчёта → Telegram + выдача ticketId и replyToken
//   GET  /replies?id=...   — анонимная проверка ответов разработчика по X-Ticket-Token
//   POST /telegram-webhook — вебхук Telegram: Reply на отчёт или «/reply NZ-XXXXXX текст»
//
// Секреты (задаются через `wrangler secret put` или в панели Cloudflare Workers):
//   TELEGRAM_BOT_TOKEN      — токен бота из @BotFather
//   TELEGRAM_CHAT_ID        — ID закрытой группы/канала/личного чата разработчика
//   TELEGRAM_THREAD_ID      — (необязательно) ID темы в супергруппе-форуме
//   TELEGRAM_WEBHOOK_SECRET — (для ответов по отчётам) секрет заголовка X-Telegram-Bot-Api-Secret-Token

const MAX_ARCHIVE_BYTES = 10 * 1024 * 1024; // 10 МБ
const MAX_REQUEST_BYTES = MAX_ARCHIVE_BYTES + 64 * 1024;
const MAX_SMALL_BODY_BYTES = 128 * 1024;
const MAX_DESCRIPTION_CHARS = 2000;
const MAX_CONTACT_CHARS = 120;
const MAX_REPLY_CHARS = 4096;
const MAX_REPLIES_PER_TICKET = 20;
const KV_WINDOW_SEC = 600;       // 10 минут (лимит отправки отчётов)
const KV_MAX = 3;                // не больше 3 отчётов за окно KV с одного IP
const TICKET_TTL_SEC = 45 * 86400; // 45 суток хранения тикета и ответов в KV
const DEDUP_TTL_SEC = 300;       // 5 минут кэша идемпотентности X-Report-Id (от повтора direct → tunnel)
const NOTICES_CACHE_SEC = 300;   // 5 минут кэширования docs/notices.json на узле Cloudflare

const NOTICES_UPSTREAMS = [
  "https://raw.githubusercontent.com/RixyPow/netzapret/master/docs/notices.json",
  "https://codeberg.org/RixyPow/netzapret/raw/branch/master/docs/notices.json",
];

const ALLOWED_SECTIONS = new Set([
  "status", "vpn", "desync", "routes", "tgproxy", "check", "speed",
  "dns", "hosts", "watch", "doctor", "look", "mods", "more", "update",
  "youtube", "discord",
]);

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);

    if (request.method === "GET" && (url.pathname === "/" || url.pathname === "/health")) {
      return json({ ok: true, service: "netzapret-report-worker", features: ["report", "replies", "notices"] }, 200);
    }

    if (request.method === "GET" && url.pathname === "/notices") {
      return handleNotices(request, env, ctx);
    }

    if (request.method === "GET" && url.pathname === "/replies") {
      return handleReplies(request, env, url);
    }

    if (request.method === "POST" && url.pathname === "/telegram-webhook") {
      return handleTelegramWebhook(request, env);
    }

    if (request.method === "POST" && (url.pathname === "/" || url.pathname === "/report")) {
      return handleReport(request, env);
    }

    return json({ ok: false, error: "Метод не поддерживается." }, 405);
  },
};

async function handleNotices(request, env, ctx) {
  // Аварийное переопределение через KV (ключ notices:override), если GitHub и Codeberg оба недоступны.
  if (env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.get === "function") {
    try {
      const override = await env.RATE_LIMIT_KV.get("notices:override");
      if (override && override.length <= MAX_SMALL_BODY_BYTES && isValidNoticesJson(override)) {
        return new Response(override, {
          status: 200,
          headers: {
            "content-type": "application/json; charset=utf-8",
            "cache-control": "public, max-age=60",
            "x-notices-source": "kv-override",
          },
        });
      }
    } catch (err) {
      console.error("notices_kv_err:", err instanceof Error ? err.message : String(err));
    }
  }

  const cache = caches.default;
  const cacheKey = new Request("https://notices.netzapret.internal/v1/notices.json", { method: "GET" });
  const cached = await cache.match(cacheKey);
  if (cached) {
    return cached;
  }

  for (const upstream of NOTICES_UPSTREAMS) {
    try {
      const res = await fetch(upstream, {
        headers: { "user-agent": "NetZapret-Worker", accept: "application/json" },
      });
      if (!res.ok) continue;

      const text = await res.text();
      if (text.length > MAX_SMALL_BODY_BYTES || !isValidNoticesJson(text)) continue;

      const response = new Response(text, {
        status: 200,
        headers: {
          "content-type": "application/json; charset=utf-8",
          "cache-control": `public, max-age=${NOTICES_CACHE_SEC}`,
        },
      });
      if (ctx && typeof ctx.waitUntil === "function") {
        ctx.waitUntil(cache.put(cacheKey, response.clone()));
      }
      return response;
    } catch {
      // Переходим к следующему зеркалу.
    }
  }

  return json({ ok: false, error: "Не удалось получить ленту объявлений." }, 502);
}

async function handleReport(request, env) {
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
  const fastLimit = await checkBindingRateLimit(`report:${ipHash}`, env);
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

  // Дедупликация по X-Report-Id (от дублей при таймауте прямого запроса и повторе через туннель):
  // проверяем ДО списания KV rate-limit и ДО отправки в Telegram.
  const rawReportId = (request.headers.get("x-report-id") || "").trim().toLowerCase();
  const reportId = /^[0-9a-f]{16,64}$/.test(rawReportId) ? rawReportId : null;
  const dedupKey = reportId ? `sub:${reportId}` : null;

  if (dedupKey && env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.get === "function") {
    const existingDedup = await checkOrAwaitDedup(env.RATE_LIMIT_KV, dedupKey);
    if (existingDedup.hit) {
      return json(existingDedup.payload, 200);
    }
    if (existingDedup.stillPending) {
      return json({ ok: false, error: "Отчёт уже обрабатывается — подождите пару секунд и проверьте колокольчик." }, 409);
    }
  }

  // Квоту KV тратим только после полной валидации клиента, описания, целостности ZIP и проверки дубля.
  const kvLimit = await checkKvRateLimit(ipHash, env);
  if (kvLimit.limited) {
    return rateLimitedResponse(kvLimit.retryAfter);
  }

  const contact = clamp(form.get("contact"), MAX_CONTACT_CHARS);
  const version = clamp(form.get("version"), 80);
  const mode = clamp(form.get("mode"), 100);
  const isp = clamp(form.get("isp"), 120);
  const errors = clamp(form.get("errors"), 200);

  // Если клиент прислал ticketId + X-Ticket-Token уже открытого обращения —
  // прикрепляем новый архив к тому же тикету реплаем в Telegram (продолжение ветки).
  let continuing = false;
  let existingRecord = null;
  let replyToMsgId = null;
  let ticketId = makeTicketId();
  let providedToken = (request.headers.get("x-ticket-token") || "").trim();
  const requestedTicketId = clamp(form.get("ticketId"), 24).toUpperCase();

  if (requestedTicketId && /^NZ-[0-9A-F]{6}$/.test(requestedTicketId) && providedToken.length >= 16
      && env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.get === "function") {
    try {
      const storedRaw = await env.RATE_LIMIT_KV.get(`ticket:${requestedTicketId}`);
      if (storedRaw) {
        const parsed = JSON.parse(storedRaw);
        if (parsed && typeof parsed.tokenHash === "string") {
          const providedHash = await sha256Hex(providedToken);
          if (!timingSafeEqualStrings(providedHash, parsed.tokenHash)) {
            return json({ ok: false, error: "Неверный токен обращения — закройте его в колокольчике или отправьте как новый отчёт." }, 403);
          }
          continuing = true;
          existingRecord = parsed;
          ticketId = requestedTicketId;
          replyToMsgId = (Number.isInteger(parsed.lastMsgId) && parsed.lastMsgId > 0)
            ? parsed.lastMsgId
            : (Number.isInteger(parsed.docMsgId) && parsed.docMsgId > 0 ? parsed.docMsgId : null);
        }
      }
    } catch (err) {
      console.error("continue_ticket_lookup_err:", err instanceof Error ? err.message : String(err));
    }
  }

  const safeName = sanitizeFilename(file.name, ticketId);

  const headerLines = [continuing
    ? `<b>Продолжение ${escapeHtml(ticketId)}</b>`
    : `<b>Отчёт ${escapeHtml(ticketId)}</b>`];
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

  const threadId = parseThreadId(env.TELEGRAM_THREAD_ID);

  const tgForm = new FormData();
  tgForm.append("chat_id", env.TELEGRAM_CHAT_ID);
  if (threadId !== null) {
    tgForm.append("message_thread_id", String(threadId));
  }
  if (replyToMsgId !== null) {
    tgForm.append("reply_to_message_id", String(replyToMsgId));
    tgForm.append("allow_sending_without_reply", "true");
  }
  tgForm.append("parse_mode", "HTML");
  tgForm.append("caption", caption);
  tgForm.append("document", new Blob([bytes], { type: "application/zip" }), safeName);

  // Ставим маркер pending до sendDocument, чтобы параллельный повтор через туннель
  // не отправил второй архив в Telegram, пока этот запрос ещё ждёт ответа Telegram API.
  if (dedupKey && env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.put === "function") {
    try {
      await env.RATE_LIMIT_KV.put(dedupKey, JSON.stringify({ status: "pending" }), { expirationTtl: DEDUP_TTL_SEC });
    } catch {}
  }

  let sendDoc;
  try {
    sendDoc = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendDocument`, {
      method: "POST",
      body: tgForm,
    });
  } catch {
    await clearDedupQuietly(env, dedupKey);
    return json({ ok: false, error: "Сбой соединения с Telegram API." }, 502);
  }

  if (!sendDoc.ok) {
    await clearDedupQuietly(env, dedupKey);
    return json({ ok: false, error: "Не удалось передать отчёт в Telegram." }, 502);
  }

  let docMsgId = null;
  try {
    const docBody = await sendDoc.json();
    if (!docBody || docBody.ok !== true) {
      await clearDedupQuietly(env, dedupKey);
      return json({ ok: false, error: "Telegram API отклонил отправку файла отчёта." }, 502);
    }
    docMsgId = docBody.result && Number.isInteger(docBody.result.message_id) ? docBody.result.message_id : null;
  } catch {
    await clearDedupQuietly(env, dedupKey);
    return json({ ok: false, error: "Некорректный ответ Telegram API." }, 502);
  }

  let followMsgId = null;
  let followWarning = null;
  if (!fitsInCaption) {
    const msgPayload = {
      chat_id: env.TELEGRAM_CHAT_ID,
      parse_mode: "HTML",
      text: `<b>Описание к ${escapeHtml(ticketId)}:</b>\n${escapeHtml(description)}`,
    };
    if (threadId !== null) {
      msgPayload.message_thread_id = threadId;
    }
    if (docMsgId !== null) {
      msgPayload.reply_to_message_id = docMsgId;
      msgPayload.allow_sending_without_reply = true;
    }

    try {
      const sendMsg = await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendMessage`, {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify(msgPayload),
      });
      if (!sendMsg.ok) {
        followWarning = "Полное описание не доставлено отдельным сообщением.";
      } else {
        const msgBody = await sendMsg.json().catch(() => null);
        if (!msgBody || msgBody.ok !== true) {
          followWarning = "Полное описание не доставлено отдельным сообщением.";
        } else if (msgBody.result && Number.isInteger(msgBody.result.message_id)) {
          followMsgId = msgBody.result.message_id;
        }
      }
    } catch {
      followWarning = "Полное описание не доставлено отдельным сообщением.";
    }
  }

  // Регистрируем новый тикет или обновляем продолженный в KV (только SHA-256, без IP).
  let replyToken;
  let followUpId = null;

  if (continuing && existingRecord) {
    replyToken = providedToken;
    followUpId = await appendContinuationInKv(env, ticketId, existingRecord, description, [docMsgId, followMsgId]);
  } else {
    replyToken = await registerTicketInKv(env, ticketId, docMsgId, [docMsgId, followMsgId]);
  }

  const responsePayload = { ok: true, id: ticketId };
  if (replyToken) responsePayload.replyToken = replyToken;
  if (continuing) responsePayload.continued = true;
  if (followUpId) responsePayload.followUpId = followUpId;
  if (followWarning) responsePayload.warning = followWarning;

  if (dedupKey && env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.put === "function") {
    try {
      await env.RATE_LIMIT_KV.put(
        dedupKey,
        JSON.stringify({ status: "done", payload: responsePayload }),
        { expirationTtl: DEDUP_TTL_SEC }
      );
    } catch {}
  }

  return json(responsePayload, 200);
}

async function checkOrAwaitDedup(kv, dedupKey) {
  for (let attempt = 0; attempt < 5; attempt++) {
    try {
      const raw = await kv.get(dedupKey);
      if (!raw) return { hit: false, stillPending: false };
      const parsed = JSON.parse(raw);
      if (parsed && parsed.status === "done" && parsed.payload && parsed.payload.ok === true) {
        return { hit: true, payload: parsed.payload };
      }
      if (parsed && parsed.status === "pending") {
        if (attempt < 4) {
          await new Promise((r) => setTimeout(r, 1000));
          continue;
        }
        return { hit: false, stillPending: true };
      }
      return { hit: false, stillPending: false };
    } catch {
      return { hit: false, stillPending: false };
    }
  }
  return { hit: false, stillPending: false };
}

async function clearDedupQuietly(env, dedupKey) {
  if (!dedupKey || !env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.delete !== "function") return;
  try {
    await env.RATE_LIMIT_KV.delete(dedupKey);
  } catch {}
}

async function handleReplies(request, env, url) {
  const origin = request.headers.get("origin");
  if (origin && origin.trim().length > 0) {
    return json({ ok: false, error: "Запросы из браузера не поддерживаются." }, 403);
  }

  if (request.headers.get("x-netzapret-client") !== "1") {
    return json({ ok: false, error: "Требуется клиент NetZapret." }, 403);
  }

  const rawId = (url.searchParams.get("id") || "").trim().toUpperCase();
  if (!/^NZ-[0-9A-F]{6}$/.test(rawId)) {
    return json({ ok: false, error: "Некорректный номер обращения." }, 400);
  }

  const token = (request.headers.get("x-ticket-token") || "").trim();
  if (token.length < 16 || token.length > 128) {
    return json({ ok: false, error: "Отсутствует токен обращения." }, 401);
  }

  // Раздельный ключ по тикету, чтобы клиент с несколькими открытыми отчётами
  // не упирался в лимит 3 запроса/мин, но подбор по одному тикету оставался ограничен.
  const ipHash = await hashClientIp(request);
  const fastLimit = await checkBindingRateLimit(`replies:${ipHash}:${rawId}`, env);
  if (fastLimit.limited) {
    return rateLimitedResponse(fastLimit.retryAfter);
  }

  if (!env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.get !== "function") {
    return json({ ok: true, ticketId: rawId, replies: [] }, 200);
  }

  let storedRaw;
  try {
    storedRaw = await env.RATE_LIMIT_KV.get(`ticket:${rawId}`);
  } catch (err) {
    console.error("replies_kv_get_err:", err instanceof Error ? err.message : String(err));
    return json({ ok: false, error: "Временная ошибка хранилища." }, 503);
  }

  if (!storedRaw) {
    return json({ ok: false, error: "Обращение не найдено или срок его хранения истёк." }, 404);
  }

  let record;
  try {
    record = JSON.parse(storedRaw);
  } catch {
    return json({ ok: false, error: "Повреждённая запись обращения." }, 500);
  }

  if (!record || typeof record.tokenHash !== "string") {
    return json({ ok: false, error: "Обращение не поддерживает ответы." }, 404);
  }

  const providedHash = await sha256Hex(token);
  if (!timingSafeEqualStrings(providedHash, record.tokenHash)) {
    return json({ ok: false, error: "Неверный токен обращения." }, 403);
  }

  return json({
    ok: true,
    ticketId: rawId,
    replies: Array.isArray(record.replies) ? record.replies : [],
  }, 200, { "cache-control": "no-store" });
}

async function handleTelegramWebhook(request, env) {
  if (!env.TELEGRAM_WEBHOOK_SECRET || !env.TELEGRAM_BOT_TOKEN || !env.TELEGRAM_CHAT_ID) {
    return json({ ok: false, error: "Вебхук не настроен." }, 503);
  }

  const secretHeader = request.headers.get("x-telegram-bot-api-secret-token") || "";
  if (!timingSafeEqualStrings(secretHeader, String(env.TELEGRAM_WEBHOOK_SECRET))) {
    return json({ ok: false, error: "Неверный секрет вебхука." }, 403);
  }

  const bodyRead = await readBodyLimited(request, MAX_SMALL_BODY_BYTES);
  if (bodyRead.tooLarge) {
    return json({ ok: false, error: "Слишком большое тело вебхука." }, 413);
  }

  let update;
  try {
    update = JSON.parse(new TextDecoder().decode(bodyRead.bytes));
  } catch {
    return json({ ok: false, error: "Некорректный JSON." }, 400);
  }

  const msg = update && (update.message || update.channel_post);
  if (!msg || !msg.chat) {
    return json({ ok: true, ignored: "no_message" }, 200);
  }

  // Принимаем ответы строго из чата разработчика (и указанной темы, если задана).
  if (String(msg.chat.id) !== String(env.TELEGRAM_CHAT_ID)) {
    return json({ ok: true, ignored: "wrong_chat" }, 200);
  }

  const threadId = parseThreadId(env.TELEGRAM_THREAD_ID);
  if (threadId !== null && msg.message_thread_id !== threadId) {
    return json({ ok: true, ignored: "wrong_thread" }, 200);
  }

  if (msg.from && msg.from.is_bot === true) {
    return json({ ok: true, ignored: "bot_message" }, 200);
  }

  const rawSource = typeof msg.text === "string"
    ? msg.text
    : (typeof msg.caption === "string" ? msg.caption : "");
  const rawEntities = typeof msg.text === "string"
    ? (Array.isArray(msg.entities) ? msg.entities : [])
    : (Array.isArray(msg.caption_entities) ? msg.caption_entities : []);

  const trimmedRaw = rawSource.trim();
  if (!trimmedRaw) {
    return json({ ok: true, ignored: "empty" }, 200);
  }

  let ticketId = null;
  let bodyOffset = 0;

  // Вариант 1: явная команда «/reply NZ-XXXXXX текст ответа».
  const cmdPrefix = rawSource.match(/^(\s*\/reply(?:@\S+)?\s+(NZ-[0-9A-F]{6})\s+)/i);
  if (cmdPrefix) {
    ticketId = cmdPrefix[2].toUpperCase();
    bodyOffset = cmdPrefix[1].length;
  } else if (msg.reply_to_message && !trimmedRaw.startsWith("/")) {
    // Вариант 2: обычный Telegram Reply на сообщение с архивом отчёта или его описанием.
    const repliedId = msg.reply_to_message.message_id;
    if (env.RATE_LIMIT_KV && typeof env.RATE_LIMIT_KV.get === "function" && Number.isInteger(repliedId)) {
      try {
        const mapped = await env.RATE_LIMIT_KV.get(`tgmsg:${repliedId}`);
        if (mapped && /^NZ-[0-9A-F]{6}$/i.test(mapped)) {
          ticketId = mapped.toUpperCase();
        }
      } catch (err) {
        console.error("tgmsg_kv_err:", err instanceof Error ? err.message : String(err));
      }
    }

    if (!ticketId) {
      const parentText = `${msg.reply_to_message.caption || ""}\n${msg.reply_to_message.text || ""}`;
      const idMatch = parentText.match(/\b(NZ-[0-9A-F]{6})\b/i);
      if (idMatch) {
        ticketId = idMatch[1].toUpperCase();
      }
    }
  }

  if (!ticketId) {
    return json({ ok: true, ignored: "not_a_ticket_reply" }, 200);
  }

  if (!env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.get !== "function") {
    await sendTelegramNote(env, threadId, msg.message_id, "Хранилище RATE_LIMIT_KV не подключено — сохранить ответ нельзя.");
    return json({ ok: true, saved: false }, 200);
  }

  const formattedBody = telegramEntitiesToMarkdown(rawSource, rawEntities, bodyOffset);
  const parsed = parseReplyDecorations(formattedBody, rawEntities, bodyOffset);
  if (!parsed.text) {
    await sendTelegramNote(env, threadId, msg.message_id, `Пустой текст ответа для ${escapeHtml(ticketId)}.`);
    return json({ ok: true, saved: false }, 200);
  }

  const ticketKey = `ticket:${ticketId}`;
  const storedRaw = await env.RATE_LIMIT_KV.get(ticketKey);
  if (!storedRaw) {
    await sendTelegramNote(
      env,
      threadId,
      msg.message_id,
      `Обращение <b>${escapeHtml(ticketId)}</b> не найдено в хранилище (старше 45 дней или отправлено до обновления воркера).`
    );
    return json({ ok: true, saved: false }, 200);
  }

  let record;
  try {
    record = JSON.parse(storedRaw);
  } catch {
    return json({ ok: false, error: "Повреждённая запись обращения." }, 500);
  }

  const replies = Array.isArray(record.replies) ? record.replies : [];
  const replyId = String(msg.message_id || Date.now());

  if (!replies.some((r) => r && String(r.id) === replyId)) {
    const entry = {
      id: replyId,
      from: "dev",
      at: new Date().toISOString(),
      text: parsed.text,
    };
    if (parsed.section) entry.section = parsed.section;
    if (parsed.url) entry.url = parsed.url;

    replies.push(entry);
    while (replies.length > MAX_REPLIES_PER_TICKET) {
      replies.shift();
    }

    record.replies = replies;
    if (Number.isInteger(msg.message_id) && msg.message_id > 0) {
      record.lastMsgId = msg.message_id;
    }
    await env.RATE_LIMIT_KV.put(ticketKey, JSON.stringify(record), { expirationTtl: TICKET_TTL_SEC });
  }

  const extras = [];
  if (parsed.section) extras.push(`кнопка #${escapeHtml(parsed.section)}`);
  if (parsed.url) extras.push("ссылка");
  const extraSuffix = extras.length > 0 ? ` (${extras.join(", ")})` : "";

  await sendTelegramNote(
    env,
    threadId,
    msg.message_id,
    `Ответ по <b>${escapeHtml(ticketId)}</b> сохранён${extraSuffix}. Пользователь увидит его в колокольчике NetZapret.`
  );

  return json({ ok: true, saved: true, ticketId, count: replies.length }, 200);
}

function telegramEntitiesToMarkdown(source, entities, sliceFrom) {
  const startOffset = Number.isInteger(sliceFrom) && sliceFrom > 0 ? sliceFrom : 0;
  const sliceText = source.slice(startOffset);
  if (!Array.isArray(entities) || entities.length === 0) {
    return sliceText.trim();
  }

  const supported = new Set(["bold", "italic", "code", "pre", "text_link"]);
  const filtered = entities
    .filter((e) => e && supported.has(e.type) && Number.isInteger(e.offset) && Number.isInteger(e.length) && e.length > 0)
    .map((e) => ({
      type: e.type,
      start: e.offset - startOffset,
      end: e.offset + e.length - startOffset,
      url: typeof e.url === "string" ? e.url : null,
    }))
    .filter((e) => e.start >= 0 && e.end <= sliceText.length && e.end > e.start)
    .sort((a, b) => a.start - b.start || b.end - a.end);

  if (filtered.length === 0) {
    return sliceText.trim();
  }

  // Берём непересекающиеся диапазоны (простой и надёжный проход без порчи Markdown).
  let out = "";
  let pos = 0;

  for (const e of filtered) {
    if (e.start < pos) continue;
    out += sliceText.slice(pos, e.start);
    const inner = sliceText.slice(e.start, e.end);

    if (e.type === "bold") {
      out += `**${inner}**`;
    } else if (e.type === "italic") {
      out += `*${inner}*`;
    } else if (e.type === "code") {
      out += `\`${inner}\``;
    } else if (e.type === "pre") {
      out += `\n\`\`\`\n${inner.replace(/^\n+|\n+$/g, "")}\n\`\`\`\n`;
    } else if (e.type === "text_link" && e.url) {
      const safe = normalizePublicHttps(e.url);
      out += safe ? `[${inner}](${safe})` : inner;
    } else {
      out += inner;
    }
    pos = e.end;
  }

  out += sliceText.slice(pos);
  return out.trim();
}

function normalizePublicHttps(candidate) {
  try {
    const parsed = new URL(String(candidate || "").trim());
    if (parsed.protocol === "https:" && !parsed.username && !parsed.password) {
      return parsed.href;
    }
  } catch {
  }
  return null;
}

function parseReplyDecorations(rawText, entities, sliceFrom) {
  let section = null;
  // Ищем тег вида #dns, #desync, #routes, #update и т. п. на границе слов и убираем его из текста ответа.
  const textWithoutTag = rawText.replace(/(^|\s)#([a-z]{2,16})\b/gi, (match, prefix, tag) => {
    const lower = tag.toLowerCase();
    if (!section && ALLOWED_SECTIONS.has(lower)) {
      section = lower;
      return prefix === " " ? "" : prefix;
    }
    return match;
  }).trim();

  // Первая публичная https://-ссылка (из text_link или текста) становится кнопкой «Открыть ссылку».
  let extractedUrl = null;
  if (Array.isArray(entities)) {
    const startOffset = Number.isInteger(sliceFrom) && sliceFrom > 0 ? sliceFrom : 0;
    for (const e of entities) {
      if (e && e.type === "text_link" && e.offset >= startOffset && e.url) {
        const safe = normalizePublicHttps(e.url);
        if (safe) {
          extractedUrl = safe;
          break;
        }
      }
    }
  }

  if (!extractedUrl) {
    const urlMatch = textWithoutTag.match(/https:\/\/[^\s<>")]+/i);
    if (urlMatch) {
      extractedUrl = normalizePublicHttps(urlMatch[0].replace(/[.,;:!?)\]]+$/, ""));
    }
  }

  return {
    text: clamp(textWithoutTag, MAX_REPLY_CHARS),
    section,
    url: extractedUrl,
  };
}

async function registerTicketInKv(env, ticketId, docMsgId, messageIds) {
  if (!env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.put !== "function") {
    return null;
  }

  try {
    const replyToken = makeReplyToken();
    const tokenHash = await sha256Hex(replyToken);
    const validIds = messageIds.filter((id) => Number.isInteger(id) && id > 0);
    const lastMsgId = validIds.length > 0 ? validIds[validIds.length - 1] : null;
    const payload = JSON.stringify({
      tokenHash,
      createdAt: new Date().toISOString(),
      docMsgId: Number.isInteger(docMsgId) && docMsgId > 0 ? docMsgId : null,
      lastMsgId,
      replies: [],
    });

    await env.RATE_LIMIT_KV.put(`ticket:${ticketId}`, payload, { expirationTtl: TICKET_TTL_SEC });

    for (const msgId of validIds) {
      await env.RATE_LIMIT_KV.put(`tgmsg:${msgId}`, ticketId, { expirationTtl: TICKET_TTL_SEC });
    }

    return replyToken;
  } catch (err) {
    console.error("ticket_kv_register_err:", err instanceof Error ? err.message : String(err));
    return null;
  }
}

async function appendContinuationInKv(env, ticketId, existingRecord, description, messageIds) {
  if (!env.RATE_LIMIT_KV || typeof env.RATE_LIMIT_KV.put !== "function") {
    return null;
  }

  try {
    const validIds = messageIds.filter((id) => Number.isInteger(id) && id > 0);
    const followUpId = `u-${validIds[0] || Date.now()}`;
    const replies = Array.isArray(existingRecord.replies) ? existingRecord.replies : [];

    replies.push({
      id: followUpId,
      from: "user",
      at: new Date().toISOString(),
      text: description,
    });
    while (replies.length > MAX_REPLIES_PER_TICKET) {
      replies.shift();
    }

    existingRecord.replies = replies;
    if (validIds.length > 0) {
      existingRecord.lastMsgId = validIds[validIds.length - 1];
    }

    await env.RATE_LIMIT_KV.put(`ticket:${ticketId}`, JSON.stringify(existingRecord), { expirationTtl: TICKET_TTL_SEC });

    for (const msgId of validIds) {
      await env.RATE_LIMIT_KV.put(`tgmsg:${msgId}`, ticketId, { expirationTtl: TICKET_TTL_SEC });
    }

    return followUpId;
  } catch (err) {
    console.error("ticket_kv_continue_err:", err instanceof Error ? err.message : String(err));
    return null;
  }
}

async function sendTelegramNote(env, threadId, replyToMessageId, htmlText) {
  const payload = {
    chat_id: env.TELEGRAM_CHAT_ID,
    parse_mode: "HTML",
    text: htmlText,
  };
  if (threadId !== null) payload.message_thread_id = threadId;
  if (Number.isInteger(replyToMessageId) && replyToMessageId > 0) {
    payload.reply_to_message_id = replyToMessageId;
  }

  try {
    await fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN}/sendMessage`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(payload),
    });
  } catch (err) {
    console.error("tg_note_err:", err instanceof Error ? err.message : String(err));
  }
}

function parseThreadId(raw) {
  const n = raw ? Number(raw) : null;
  return Number.isInteger(n) && n > 0 ? n : null;
}

function isValidNoticesJson(text) {
  try {
    const parsed = JSON.parse(text);
    return parsed && typeof parsed === "object" && Array.isArray(parsed.notices);
  } catch {
    return false;
  }
}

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

async function sha256Hex(value) {
  const buf = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
  return Array.from(new Uint8Array(buf))
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
}

function timingSafeEqualStrings(a, b) {
  const enc = new TextEncoder();
  const ab = enc.encode(String(a || ""));
  const bb = enc.encode(String(b || ""));
  if (ab.length !== bb.length || ab.length === 0) return false;
  let diff = 0;
  for (let i = 0; i < ab.length; i++) {
    diff |= ab[i] ^ bb[i];
  }
  return diff === 0;
}

async function checkBindingRateLimit(key, env) {
  try {
    if (!env.REPORT_LIMITER || typeof env.REPORT_LIMITER.limit !== "function") {
      return { limited: false, retryAfter: 0 };
    }
    const res = await env.REPORT_LIMITER.limit({ key });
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

function makeReplyToken() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  return Array.from(bytes)
    .map((b) => b.toString(16).padStart(2, "0"))
    .join("");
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
