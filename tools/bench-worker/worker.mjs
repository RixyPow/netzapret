// NZ Bench v1. На одном сокете один замер. В карточку попадают только
// наблюдения воркера. Сайты, ключи VPN, оценки и времена клиента не принимаем.
const encoder = new TextEncoder();
const lifetime = 30 * 86400;
const mib = 1024 * 1024;
const base = "/bench/v1/";
const headers = {
  "Cache-Control": "no-store",
  "Referrer-Policy": "no-referrer",
  "X-Robots-Tag": "noindex, nofollow",
  "X-Content-Type-Options": "nosniff",
  "Content-Security-Policy": "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'",
};
const fail = (status, message) => new Response(message, { status, headers });

function random(length) {
  const block = new Uint8Array(length);
  for (let i = 0; i < length; i += 65536) crypto.getRandomValues(block.subarray(i, i + 65536));
  return block;
}

function encode(bytes) {
  return btoa(String.fromCharCode(...new Uint8Array(bytes))).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
}

function macKey(secret) {
  return crypto.subtle.importKey("raw", encoder.encode(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign", "verify"]);
}

function median(values) {
  const sorted = [...values].sort((a,b) => a-b);
  return sorted[Math.floor(sorted.length / 2)];
}

function plan(full) {
  const steps = Array(full ? 11 : 5).fill("ping");
  steps.push("warm");
  for (let i = 0; i < (full ? 3 : 1); i++) steps.push("down", "up");
  return steps;
}

// Время на Workers обновляется при вводе-выводе. Отсчёт от выдачи
// случайного задания до ответа, включая задержку и работу клиента.
function measure(socket, full, location, secret) {
  const steps = plan(full);
  const samples = { ping: [], down: [], up: [], warm: [] };
  let index = 0, expected, started, busy = false, done = false;
  const deadline = Date.now() + 30000;
  const timer = setTimeout(() => finish(1008), 30000);
  function finish(code) {
    if (done) return;
    done = true;
    clearTimeout(timer);
    try { socket.close(code); } catch { /* Клиент уже закрыл сокет. */ }
  }
  async function next() {
    const kind = steps[index];
    if (!kind) {
      const fields = ["v1", Math.floor(Date.now()/1000), encode(random(12)), full ? "f" : "q",
        location, median(samples.ping), median(samples.down), median(samples.up)];
      const payload = fields.join(".");
      const mac = await crypto.subtle.sign("HMAC", await macKey(secret), encoder.encode(payload));
      if (!done) socket.send(payload + "." + encode(mac));
      finish(1000);
      return;
    }
    const block = random(kind === "down" ? mib : kind === "warm" ? 65536 : 32);
    expected = kind === "warm" || kind === "down"
      ? new Uint8Array(await crypto.subtle.digest("SHA-256", block)) : block;
    if (done) return;
    started = Date.now();
    busy = false;
    socket.send(block);
  }
  socket.binaryType = "arraybuffer";
  socket.accept();
  socket.addEventListener("close", () => finish(1000));
  socket.addEventListener("error", () => finish(1011));
  socket.addEventListener("message", event => {
    const now = Date.now();
    const kind = steps[index];
    const reply = event.data instanceof ArrayBuffer ? new Uint8Array(event.data) : null;
    if (busy || done || now > deadline || !reply
        || reply.length !== (kind === "up" ? mib : 32)
        || !expected || !expected.every((b,i) => reply[i] === b)) {
      finish(1008);
      return;
    }
    busy = true;
    samples[kind].push(Math.max(1, now - started));
    index++;
    next().catch(() => finish(1011));
  });
  next().catch(() => finish(1011));
}

async function card(token, secret) {
  const bad = () => fail(400, "NZ Bench · Ссылка недействительна или изменена.");
  if (!/^v1\.\d{10}\.[\w-]{16}\.[fq]\.[A-Z]{2}\.\d{1,5}\.\d{1,5}\.\d{1,5}\.[\w-]{43}$/.test(token)) return bad();
  const [, stamp, id, mode, country, ping, down, up, mac] = token.split(".");
  const bytes = Uint8Array.from(atob(mac.replaceAll("-", "+").replaceAll("_", "/") + "="), c => c.charCodeAt(0));
  if (encode(bytes) !== mac || !await crypto.subtle.verify("HMAC", await macKey(secret), bytes,
      encoder.encode(token.slice(0, -44)))) return bad();
  const age = Math.floor(Date.now()/1000) - Number(stamp);
  if (age < -60 || age >= lifetime) return fail(410, "NZ Bench · Срок действия отчёта истёк.");
  const date = new Date(stamp * 1000).toISOString().replace("T", " ").slice(0,19);
  const rate = ms => (mib * 8 / ms / 1000).toFixed(1);
  const full = mode === "f";
  return new Response(`<!doctype html><html lang="ru"><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1"><title>NZ Bench · ${date} UTC</title>
<style>
*{box-sizing:border-box}body{margin:0;padding:6vw 5vw;background:#09121e;color:#edf5ff;font:16px/1.5 system-ui,sans-serif}
main{max-width:680px;margin:auto}header,section{display:flex;flex-wrap:wrap;justify-content:space-between;gap:12px;align-items:center}
header{color:#71e6bd}h1{font-size:clamp(28px,6vw,42px);letter-spacing:-.04em;margin:28px 0 0}
p,small,footer{color:#a7bacf}section{margin:26px 0;background:#12243a;border:1px solid #28425f;border-radius:20px;padding:24px}
b{display:block;font-size:30px;font-weight:600}footer{margin-top:32px;border-top:1px solid #28425f;padding-top:16px;font-size:14px}
</style><main><header><strong>NZ BENCH / 01</strong><span>✓ Подлинность подтверждена</span></header>
<h1>Канал до Cloudflare</h1><p>${date} UTC · ${full ? "Полный" : "Быстрый"} · Страна выхода по IP — ${country === "XX" ? "не определена" : country}</p>
<section><div>Приём<b>${rate(down)}</b><small>Мбит/с</small></div><div>Отдача<b>${rate(up)}</b><small>Мбит/с</small></div><div>Отклик<b>${ping}</b><small>мс</small></div></section>
<p>Один сеанс WebSocket. ${full ? "Медиана трёх передач" : "Одна передача"} по 1 МиБ в каждую сторону с подтверждением. Время включает отклик сети и обработку данных. Медиана ${full ? 11 : 5} коротких проб.</p>
<p>Сервер подтверждает только этот обмен. Он не определяет поставщика VPN, наличие туннеля, доступность сайтов или качество других подключений.</p>
<footer>№ ${id} · Ссылка действует 30 дней с момента замера</footer></main></html>`,
    { headers: { ...headers, "Content-Type": "text/html; charset=utf-8" } });
}

export default { fetch: bench };

async function bench(request, env) {
  const url = new URL(request.url);
  if (request.method !== "GET" || url.search || !url.pathname.startsWith(base)) return fail(400, "NZ Bench");
  const secret = env.BENCH_SECRET;
  if (typeof secret !== "string" || secret.length < 32) return fail(503, "NZ Bench пока выключен.");
  const path = url.pathname.slice(base.length);
  if (path.startsWith("r/")) return card(path.slice(2), secret);
  if (path !== "quick" && path !== "full") return fail(404, "NZ Bench");
  if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket" || request.headers.has("Origin")
      || request.headers.has("Sec-WebSocket-Extensions")) return fail(400, "Нужен клиент NZ Bench.");
  const ip = request.headers.get("CF-Connecting-IP");
  if (!ip || !env.BENCH_LIMITER) return fail(503, "NZ Bench");
  const key = encode(await crypto.subtle.digest("SHA-256", encoder.encode(ip)));
  if (!(await env.BENCH_LIMITER.limit({ key })).success) return fail(429, "Повторите через минуту.");
  const country = request.cf?.country;
  const [client, server] = Object.values(new WebSocketPair());
  measure(server, path === "full", /^[A-Z]{2}$/.test(country) ? country : "XX", secret);
  return new Response(null, { status: 101, webSocket: client });
}
