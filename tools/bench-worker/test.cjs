// Интеграция с локальным workerd из Miniflare. Никаких запросов к боевому воркеру.
const { Miniflare, convertV4MiniflareOptions } = require("miniflare");
const { randomBytes, createHash } = require("node:crypto");
const assert = require("node:assert/strict");
const path = require("node:path");
const test = require("node:test");
const { spawn } = require("node:child_process");
const WebSocket = require("ws");

async function run(base, mode, invalid = false) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(base.replace("http:", "ws:") + mode, { perMessageDeflate: false });
    ws.binaryType = "arraybuffer";
    ws.on("unexpected-response", (_, res) => {
      clearTimeout(timeout);
      res.once("data", data => reject(Error(data.toString().slice(0, 400))));
      res.resume();
    });
    let received = 0;
    const timeout = setTimeout(() => { ws.close(); reject(Error("timeout")); }, 10000);
    ws.onmessage = ({ data }) => {
      if (typeof data === "string") {
        resolve(data);
        return;
      }
      const ping = mode === "full" ? 11 : 5;
      if (received++ < ping) ws.send(data);
      else if (invalid) ws.send(new Uint8Array(32));
      else if (data.byteLength > 32) ws.send(createHash("sha256").update(Buffer.from(data)).digest());
      else {
        const bytes = randomBytes(1048576);
        bytes.set(new Uint8Array(data));
        ws.send(bytes);
      }
    };
    ws.onclose = ({ code }) => {
      clearTimeout(timeout);
      if (invalid && code === 1008) resolve(null);
      else reject(Error("closed " + code));
    };
    ws.onerror = e => reject(e.error);
  });
}

test("NZ Bench v1", async t => {
  const options = {
    cf: { country: "DE" }, host: "127.0.0.1",
    workers: [{
      modulesRoot: __dirname,
      modules: [
        { type: "ESModule", path: path.join(__dirname, "fixture.mjs"), contents: `
          import worker from "./worker.mjs";
          export default { fetch(request, env) {
            const limiter = { limit: async () => ({ success: true }) };
            return worker.fetch(request, { ...env, BENCH_LIMITER: limiter });
          } };` },
        { type: "ESModule", path: path.join(__dirname, "worker.mjs") }
      ],
      compatibilityDate: "2026-03-17",
      bindings: { BENCH_SECRET: randomBytes(32).toString("hex") },
    }],
  };
  const mf = new Miniflare(convertV4MiniflareOptions ? await convertV4MiniflareOptions(options) : options);
  t.after(() => mf.dispose());
  const base = (await mf.ready).href + "bench/v1/";
  if (process.env.BENCH_DOTNET === "1") {
    const child = spawn("dotnet", ["test", "tests/NetZapret.Gui.Tests", "-c", "Release", "--no-build", "-m:1",
      "--filter", "FullyQualifiedName~BenchModTests.WorkerRoundTrip"], {
      cwd: path.join(__dirname, "../.."), stdio: "inherit", env: { ...process.env, BENCH_LOCAL: base }
    });
    assert.equal(await new Promise(resolve => child.on("exit", resolve)), 0);
  }
  for (const mode of ["quick", "full"]) {
    const token = await run(base, mode);
    const card = base + "r/" + token;
    const response = await fetch(card);
    assert.equal(response.status, 200);
    const html = await response.text();
    assert.match(html, /Подлинность подтверждена/);
    assert.ok(html.includes(mode === "quick" ? "Быстрый" : "Полный"));
    assert.doesNotMatch(html, /127\.0\.0\.1/);
    for (let i = 1; i < 9; i++) {
      const fields = token.split(".");
      fields[i] = (fields[i][0] === "7" ? "6" : "7") + fields[i].slice(1);
      assert.equal((await fetch(base + "r/" + fields.join("."))).status, 400);
    }
    assert.equal((await fetch(card + "?speed=9999")).status, 400);
    assert.equal((await fetch(card, {method: "POST"})).status, 400);
  }
  assert.equal(await run(base, "quick", true), null);
});
