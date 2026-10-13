// Renders the fixtures: every screenshot, and fixtures.json naming each one's question and the values
// its answer must hold. The values come from a fixed seed, so a run renders the same set; they are random
// so the model cannot know them from anything but the image. Run from fixtures/ with Playwright's
// Chromium and the Liberation fonts installed:
//   cd fixtures && node ../render.mjs
import { writeFileSync } from "node:fs";
import { chromium } from "playwright-core";
let seed = 20261013;
const rnd = () => { seed = (seed * 1103515245 + 12345) % 2147483648; return seed / 2147483648; };
const ri = (a, b) => a + Math.floor(rnd() * (b - a + 1));
const pick = (xs) => xs[ri(0, xs.length - 1)];
const p2 = (n) => String(n).padStart(2, "0");
const time = () => `${p2(ri(0, 23))}:${p2(ri(0, 59))}:${p2(ri(0, 59))}`;
const ver = () => `${ri(1, 9)}.${ri(0, 19)}.${ri(0, 29)}`;
const ip = () => `${pick([10, 172, 192])}.${ri(0, 255)}.${ri(0, 255)}.${ri(2, 254)}`;
const WORDS = ["Harbor", "Lumen", "Quartz", "Vesper", "Bramble", "Cobalt", "Juniper", "Marrow", "Onyx", "Pylon", "Thistle", "Wren"];
const fixtures = [];
const browser = await chromium.launch();
async function shoot(name, w, h, dpr, html, question, facts) {
  const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: dpr });
  await page.setContent(html); await page.screenshot({ path: name + ".png" }); await page.close();
  fixtures.push({ name, file: name + ".png", px: [w * dpr, h * dpr], question, facts });
}
const mono = (fs) => `font:${fs}px 'Liberation Mono',monospace`;
const sans = (fs) => `font:${fs}px 'Liberation Sans',sans-serif`;
// 1 consoles
for (const [w, h, fs, tag] of [[1600, 1000, 11, "a"], [1600, 1000, 13, "b"], [1600, 1000, 15, "c"], [1920, 1080, 13, "d"], [1366, 768, 12, "e"], [900, 500, 13, "f"]]) {
  const plugin = pick(WORDS) + pick(["Guard", "Core", "Edit", "Chat"]), dep = pick(WORDS) + "Lib", t = time(), v = ver(), dv = ver();
  const n = Math.floor((h - 24) / (fs * 1.35));
  const lines = []; for (let i = 0; i < n; i++) lines.push(`[${time()}] [Server thread/INFO]: Saving chunks for level 'ServerLevel[world]'/minecraft:overworld (${ri(10, 999)} chunks)`);
  lines[Math.floor(n * 0.6)] = `[${t}] [Server thread/ERROR]: Failed to load plugin '${plugin}' v${v}: missing dependency '${dep}' >= ${dv}`;
  await shoot("console-" + tag, w, h, 1, `<body style="margin:0;padding:12px;background:#0c0c0c;color:#cfcfcf;${mono(fs)}">${lines.map(l => `<div style="white-space:pre">${l}</div>`).join("")}</body>`,
    "This is a screenshot of my game server console. One line is an error. Give its timestamp, the plugin's name and version, the missing dependency and the version it needs.", [t, plugin, v, dep, dv]);
}
// 2 config files in an editor
for (const [w, h, fs, tag] of [[1600, 1000, 12, "a"], [1600, 1000, 14, "b"], [1920, 1080, 13, "c"]]) {
  const vals = { "server-port": ri(20000, 29999), "max-players": ri(8, 120), "view-distance": ri(6, 32), "rcon.port": ri(25000, 29999), "level-seed": ri(100000000, 999999999) };
  const filler = ["allow-flight=false", "difficulty=normal", "enable-command-block=false", "gamemode=survival", "motd=A Minecraft Server", "online-mode=true", "pvp=true", "spawn-protection=16", "white-list=false", "hardcore=false", "enable-rcon=true", "sync-chunk-writes=true", "network-compression-threshold=256", "simulation-distance=10", "max-world-size=29999984"];
  const all = [...filler.slice(0, 6), `server-port=${vals["server-port"]}`, ...filler.slice(6, 9), `max-players=${vals["max-players"]}`, `view-distance=${vals["view-distance"]}`, ...filler.slice(9, 12), `rcon.port=${vals["rcon.port"]}`, `level-seed=${vals["level-seed"]}`, ...filler.slice(12)];
  await shoot("config-" + tag, w, h, 1, `<body style="margin:0;display:flex;background:#1e1e1e;color:#d4d4d4;${mono(fs)}"><div style="width:220px;background:#252526;padding:10px;color:#999">EXPLORER<br>server.properties<br>bukkit.yml<br>spigot.yml</div><div style="padding:10px">${all.map((l, i) => `<div style="white-space:pre"><span style="color:#6e7681">${String(i + 1).padStart(3)}  </span>${l}</div>`).join("")}</div></body>`,
    "This is my server.properties open in an editor. What are server-port, max-players, view-distance, rcon.port and level-seed set to?", Object.values(vals).map(String));
}
// 3 error dialogs on a desktop
for (const [w, h, fs, tag] of [[1920, 1080, 13, "a"], [1920, 1080, 15, "b"]]) {
  const code = "0x" + ri(0x10000000, 0x7fffffff).toString(16).toUpperCase(), line = ri(100, 999), file = pick(WORDS).toLowerCase() + "_" + ri(10, 99) + ".dll";
  await shoot("dialog-" + tag, w, h, 1, `<body style="margin:0;background:linear-gradient(#2b5876,#4e4376);height:100vh;display:flex;align-items:center;justify-content:center;${sans(fs)}"><div style="width:440px;background:#f3f3f3;color:#222;border:1px solid #888;box-shadow:0 8px 30px #0008"><div style="background:#fff;padding:8px 12px;border-bottom:1px solid #ddd">Application Error</div><div style="padding:16px">The application failed to start correctly (${code}).<br><br>Module: ${file}<br>Line: ${line}<br><br>Click OK to close the application.</div><div style="text-align:right;padding:10px"><button>OK</button></div></div></body>`,
    "I got this error. What is the error code, the module and the line number?", [code, file, String(line)]);
}
// 4 table of servers
for (const [w, h, fs, tag] of [[1280, 800, 12, "a"], [1280, 800, 14, "b"], [1920, 1080, 13, "c"]]) {
  const rows = WORDS.slice(0, 10).map(n => [n, ip(), ri(20000, 29999), pick(["online", "offline", "starting"])]);
  const ask = [rows[2], rows[5], rows[8]];
  await shoot("table-" + tag, w, h, 1, `<body style="margin:0;padding:20px;background:#fff;color:#222;${sans(fs)}"><h3 style="margin:0 0 10px">Servers</h3><table style="border-collapse:collapse;width:100%">${["Name", "Address", "Port", "State"].map(c => `<th style="text-align:left;border-bottom:2px solid #ccc;padding:6px">${c}</th>`).join("")}${rows.map(r => `<tr>${r.map(c => `<td style="border-bottom:1px solid #eee;padding:6px">${c}</td>`).join("")}</tr>`).join("")}</table></body>`,
    `From this table, give the address and port of ${ask.map(r => r[0]).join(", ")}.`, ask.flatMap(r => [r[1], String(r[2])]));
}
// 5 phone chat
for (const [w, h, dpr, fs, tag] of [[360, 780, 3, 14, "a"], [360, 780, 3, 16, "b"], [390, 844, 3, 15, "c"]]) {
  const tm = `${ri(17, 22)}:${pick(["05", "15", "25", "35", "45", "55"])}`, room = `${ri(1, 9)}${pick(["A", "B", "C", "D"])}`, codeN = String(ri(1000, 9999)), phone = `+34 6${ri(10, 99)} ${ri(100, 999)} ${ri(100, 999)}`;
  const msgs = [["them", "Are we still on for tonight?"], ["me", "Yes! What time?"], ["them", `Let's say ${tm}, it's in room ${room} this time`], ["me", "Perfect, do I need a code?"], ["them", `Door code is ${codeN}. Call me on ${phone} if it doesn't work`], ["me", "Got it, see you there"]];
  await shoot("chat-" + tag, w, h, dpr, `<body style="margin:0;background:#0b141a;color:#e9edef;${sans(fs)};padding:10px">${msgs.map(([who, t]) => `<div style="display:flex;justify-content:${who == "me" ? "flex-end" : "flex-start"};margin:6px 0"><div style="max-width:75%;padding:8px 10px;border-radius:8px;background:${who == "me" ? "#005c4b" : "#202c33"}">${t}</div></div>`).join("")}</body>`,
    "From this chat, what time are we meeting, in which room, what is the door code and the phone number?", [tm, room, codeN, phone]);
}
// 6 phone watchlist
for (const [fs, tag] of [[13, "a"], [15, "b"]]) {
  const films = Array.from({ length: 9 }, () => [`The ${pick(WORDS)} ${pick(["Affair", "Line", "Garden", "Signal", "Winter"])}`, ri(1960, 2024)]);
  await shoot("watchlist-" + tag, 360, 780, 3, `<body style="margin:0;background:#101418;color:#e8eaed;${sans(fs)}"><div style="padding:14px 16px;font-size:20px;font-weight:600">Watchlist</div>${films.map(([t, y]) => `<div style="display:flex;gap:12px;align-items:center;padding:9px 16px;border-bottom:1px solid #222"><div style="width:34px;height:50px;background:#2a3540"></div><div><div>${t}</div><div style="font-size:${fs - 3}px;color:#9aa0a6">${y}</div></div></div>`).join("")}</body>`,
    "List every title in this watchlist with its year, one per line.", films.map(([t, y]) => `${t}|${y}`));
}
// 7 phone settings
for (const [fs, tag] of [[13, "a"], [15, "b"]]) {
  const build = ver(), storage = `${ri(10, 99)}.${ri(0, 9)} GB`, serial = Array.from({ length: 8 }, () => pick("ABCDEFGHJKLMNPQRSTUVWXYZ23456789".split(""))).join(""), kernel = `${ri(4, 6)}.${ri(1, 19)}.${ri(10, 199)}`;
  await shoot("settings-" + tag, 360, 780, 3, `<body style="margin:0;background:#fff;color:#111;${sans(fs)}"><div style="padding:16px;font-size:20px">About phone</div>${[["Build number", build], ["Storage used", storage], ["Serial number", serial], ["Kernel version", kernel], ["Model", "Pixel 8"], ["Android version", "15"]].map(([k, v]) => `<div style="padding:12px 16px;border-bottom:1px solid #eee"><div>${k}</div><div style="color:#666;font-size:${fs - 2}px">${v}</div></div>`).join("")}</body>`,
    "From this screenshot, what are the build number, storage used, serial number and kernel version?", [build, storage, serial, kernel]);
}
// 8 IDE stack trace
{
  const cls = pick(WORDS) + "Service", ln1 = ri(100, 999), ln2 = ri(10, 99), ex = pick(["NullPointerException", "IllegalStateException", "ConcurrentModificationException"]);
  await shoot("ide-a", 1920, 1080, 1, `<body style="margin:0;background:#2b2b2b;color:#a9b7c6;${mono(12)};padding:10px">${Array.from({ length: 30 }, (_, i) => `<div style="white-space:pre;color:#629755">// ${pick(WORDS)} handler ${i}</div>`).join("")}<div style="white-space:pre;color:#ff6b68">Exception in thread "main" java.lang.${ex}: value was null\n    at com.tks.${cls}.load(${cls}.java:${ln1})\n    at com.tks.Main.main(Main.java:${ln2})</div></body>`,
    "What exception was thrown, in which class and at which line numbers?", [ex, cls, String(ln1), String(ln2)]);
}
await browser.close();
writeFileSync("fixtures.json", JSON.stringify(fixtures, null, 1));
console.log(fixtures.length, "fixtures,", fixtures.reduce((a, f) => a + f.facts.length, 0), "facts");
