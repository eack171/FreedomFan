// Freedom Fan dashboard. Live state over WebSocket; charts from /api/history.
"use strict";
// Secret key handed to this page by Freedom Fan's window; the service refuses changes without it.
const TOKEN_HEADER = "X-FreedomFan-Token";
const TOKEN = window.__ffToken || "";

let COLORS = ["#4cc2ff", "#ff7a59", "#4ade80", "#c084fc", "#ffd166", "#f472b6", "#2dd4bf", "#a3e635", "#fb923c", "#93c5fd"];

// ---------- themes ----------
const THEME_COLORS = [
  ["bg", "Background"], ["panel", "Panels"], ["panel2", "Inputs"], ["line", "Borders"],
  ["text", "Text"], ["muted", "Secondary text"], ["accent", "Accent / buttons"], ["onAccent", "Button text"],
  ["ok", "Good"], ["warn", "Warning"], ["bad", "Alert"],
  ["flagRed", "Flag red"], ["flagWhite", "Flag light"], ["flagBlue", "Flag blue"],
];
const CSS_VAR = { panel2: "--panel2", onAccent: "--on-accent", flagRed: "--flag-red", flagWhite: "--flag-white", flagBlue: "--flag-blue" };
const THEMES = {
  freedom: { header: "stars", colors: { bg: "#0f1115", panel: "#171a21", panel2: "#1e222b", line: "#2a2f3a", text: "#e6e8ec", muted: "#8b93a3",
    accent: "#4cc2ff", onAccent: "#001522", ok: "#4ade80", warn: "#ffb347", bad: "#ff5d5d", flagRed: "#b22234", flagWhite: "#ffffff", flagBlue: "#3c3b6e" },
    chart: ["#4cc2ff", "#ff7a59", "#4ade80", "#c084fc", "#ffd166", "#f472b6", "#2dd4bf", "#a3e635", "#fb923c", "#93c5fd"] },
  betsy: { header: "betsy", colors: { bg: "#0e1420", panel: "#151d2c", panel2: "#1c2638", line: "#2c3a52", text: "#efe6d2", muted: "#a49d8a",
    accent: "#e2c98f", onAccent: "#0a1f3d", ok: "#8fbf9f", warn: "#e0a458", bad: "#d9534f", flagRed: "#9e1b32", flagWhite: "#f3ead7", flagBlue: "#0a3161" },
    chart: ["#e2c98f", "#d9534f", "#7fa7d9", "#f3ead7", "#b5838d", "#8fbf9f", "#c9a66b", "#6c8ebf"] },
  gadsden: { header: "gadsden", colors: { bg: "#12110c", panel: "#1b1a12", panel2: "#24231a", line: "#3a3826", text: "#f1ead0", muted: "#a8a184",
    accent: "#f2c300", onAccent: "#1a1600", ok: "#8fd14f", warn: "#ffb347", bad: "#ff5d5d", flagRed: "#6b8f2a", flagWhite: "#f2c300", flagBlue: "#1d2a0c" },
    chart: ["#f2c300", "#8fd14f", "#e8d7a0", "#ff7a59", "#a9c25a", "#f1ead0", "#c9a227", "#6b8f2a"] },
  gold: { header: "gold", colors: { bg: "#0b0a07", panel: "#15120a", panel2: "#1f1a0e", line: "#3d3216", text: "#f6ecd0", muted: "#b8a676",
    accent: "#d4af37", onAccent: "#1a1405", ok: "#e8c75a", warn: "#ffb347", bad: "#ff6b5d", flagRed: "#d4af37", flagWhite: "#f9e79f", flagBlue: "#0b0a07" },
    chart: ["#d4af37", "#f9e79f", "#b8860b", "#ffd700", "#e6be8a", "#c5a253", "#fff1b8", "#a67c1a"] },
  a250: { header: "a250", colors: { bg: "#0c1220", panel: "#131b2e", panel2: "#1a2440", line: "#2a3658", text: "#eef1f8", muted: "#9aa6c2",
    accent: "#e2b93b", onAccent: "#16110a", ok: "#4ade80", warn: "#ffb347", bad: "#ff5d5d", flagRed: "#bf0a30", flagWhite: "#ffffff", flagBlue: "#002868" },
    chart: ["#e2b93b", "#ff4d6d", "#5b8def", "#ffffff", "#7dd3fc", "#f2c300", "#c084fc", "#4ade80"] },
  plain: { header: "plain", colors: null, chart: null },
};
// Built-in themes are locked; your own presets ("custom:Name") can be edited, renamed and deleted.
const BUILT_IN = ["freedom", "betsy", "gadsden", "gold", "a250", "plain"];
const BUILT_IN_NAMES = { freedom: "Freedom (stars and stripes)", betsy: "Betsy Ross", gadsden: "Don't Tread on Me",
  gold: "Trump Gold", a250: "America 250th (1776–2026)", plain: "Plain" };
const HEADER_CHART = { stars: "freedom", betsy: "betsy", gadsden: "gadsden", gold: "gold", a250: "a250", plain: "freedom" };
let theme = { preset: "freedom", header: "stars", customPresets: [] };
const isCustom = (id) => typeof id === "string" && id.startsWith("custom:");
const customOf = (t, id) => (t.customPresets || []).find(p => "custom:" + p.name === id);
function themeColors(t) {
  const c = isCustom(t.preset) ? customOf(t, t.preset) : null;
  return { ...THEMES.freedom.colors, ...(c ? c.colors : THEMES[t.preset]?.colors || {}) };
}
function themeHeader(t) {
  const c = isCustom(t.preset) ? customOf(t, t.preset) : null;
  return c ? c.header : THEMES[t.preset]?.header || "stars";
}
function applyTheme(t) {
  theme = { preset: t.preset || "freedom", customPresets: t.customPresets || [] };
  // older settings: a single edited "custom" theme becomes a preset called "My theme"
  if (t.preset === "custom" && t.colors && Object.keys(t.colors).length) {
    theme.customPresets = [...theme.customPresets.filter(p => p.name !== "My theme"), { name: "My theme", header: t.header || "stars", colors: t.colors }];
    theme.preset = "custom:My theme";
  }
  if (isCustom(theme.preset) && !customOf(theme, theme.preset)) theme.preset = "freedom";
  if (!isCustom(theme.preset) && !BUILT_IN.includes(theme.preset)) theme.preset = "freedom";
  theme.header = themeHeader(theme);
  const cols = themeColors(theme);
  for (const [k, v] of Object.entries(cols)) document.documentElement.style.setProperty(CSS_VAR[k] || "--" + k, v);
  document.body.dataset.header = theme.header;
  const flag = $("#hdrFlag");
  flag.hidden = theme.header === "plain";
  if (theme.header !== "plain") flag.src = `flags/${theme.header}.svg`;
  const chart = THEMES[isCustom(theme.preset) ? HEADER_CHART[theme.header] : theme.preset]?.chart || THEMES.freedom.chart;
  if (chart.join() !== COLORS.join()) { COLORS = chart; for (const id in charts) { charts[id].u.destroy(); delete charts[id]; } if (typeof refreshCharts === "function") refreshCharts(); }
}
let themeSaveTimer = null;
function saveTheme() {
  clearTimeout(themeSaveTimer);
  themeSaveTimer = setTimeout(() => patchSetting({ theme: { preset: theme.preset, header: theme.header, customPresets: theme.customPresets } }), 400);
}
function renderThemeEditor() {
  const sel = $("#themePreset");
  sel.innerHTML = `<optgroup label="Built-in (locked)">${BUILT_IN.map(k => `<option value="${k}">${BUILT_IN_NAMES[k]}</option>`).join("")}</optgroup>` +
    (theme.customPresets.length ? `<optgroup label="My presets">${theme.customPresets.map(p => `<option value="${esc("custom:" + p.name)}">${esc(p.name)}</option>`).join("")}</optgroup>` : "");
  sel.value = theme.preset;
  const editable = isCustom(theme.preset);
  $("#themeHeader").value = theme.header;
  $("#themeHeader").disabled = !editable;
  const cols = themeColors(theme);
  $("#themeColors").innerHTML = THEME_COLORS.map(([k, label]) =>
    `<label>${label}<input type="color" data-theme-color="${k}" value="${cols[k]}" ${editable ? "" : "disabled"}></label>`).join("");
  $("#themeRename").hidden = $("#themeDelete").hidden = !editable;
  $("#themeLockNote").textContent = editable
    ? "Your preset: every change shows straight away and is saved."
    : "Built-in themes are locked. Use “New preset from this” to make your own copy you can change.";
}
const $ = (s, el = document) => el.querySelector(s);
let state = null, range = 600, sensorNames = {}, channelNames = {};
const cards = new Map();
function short(id) { const n = sensorNames[id] || id || ""; const i = n.lastIndexOf("·"); return i >= 0 ? n.slice(i + 1).trim() : n; }
// Headers with nothing plugged in (never seen spinning) are tucked away after a few seconds.
const maxRpmSeen = {}; const firstSeen = {}; let showUnused = false;
function isUnused(c) {
  maxRpmSeen[c.id] = Math.max(maxRpmSeen[c.id] || 0, c.rpm || 0);
  firstSeen[c.id] ??= Date.now();
  return maxRpmSeen[c.id] === 0 && c.mode === "System" && !c.calibrationStatus && Date.now() - firstSeen[c.id] > 8000;
}

// ---------- API ----------
async function send(method, url, body) {
  const r = await fetch(url, {
    method, headers: { "Content-Type": "application/json", [TOKEN_HEADER]: TOKEN },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!r.ok) throw new Error((await r.text().catch(() => "")) || `${method} ${url} → ${r.status}`);
}
const patch = (p) => send("PUT", "/api/channel", p).catch(err => console.error(err));

// ---------- live state ----------
// Brief drops (waking from sleep, an update restarting the service) clear by themselves, so nothing shows
// for the first few seconds. After that: "Reconnecting…", and if it stays down, an offer to start it.
let downSince = Date.now(), retryTimer = null, startTried = false;
function connect() {
  const ws = new WebSocket(`ws://${location.host}/ws`);
  // Only real data counts as connected: a service that accepts the connection but sends nothing is still a problem.
  ws.onmessage = (e) => { if (downSince) { downSince = 0; startTried = false; showConnection(); } render(JSON.parse(e.data)); };
  ws.onclose = () => {
    if (!downSince) downSince = Date.now();
    showConnection();
    clearTimeout(retryTimer); retryTimer = setTimeout(connect, 2000);
  };
}
function showConnection() {
  const box = $("#svcDown");
  if (!downSince) { setStatus(""); box.hidden = true; return; }
  const secs = (Date.now() - downSince) / 1000;
  if (secs < 5) { setStatus(""); box.hidden = true; }
  else if (secs < 20) { setStatus("Reconnecting to the Freedom Fan service…", "bad"); box.hidden = true; }
  else { setStatus("Service not responding", "bad"); box.hidden = false; }
}
setInterval(() => { if (downSince) showConnection(); }, 1000);
// The badge only shows when there's something to say (no "Live" when all is normal).
function setStatus(text, cls) { const s = $("#status"); s.textContent = text; s.className = "pill " + (cls || ""); s.hidden = !text; }

let firstState = true;
function render(s) {
  state = s;
  s.sensors.forEach(x => sensorNames[x.id] = x.name);
  s.channels.forEach(c => channelNames[c.id] = c.name);
  if (firstState) { firstState = false; refreshCharts(); }
  if (s.safetyActive) setStatus("Safety override active", "bad");
  else if (s.calibrating) setStatus("Calibrating", "ok");
  else setStatus("");
  $("#calAll").hidden = s.calibrating;
  $("#calCancel").hidden = !s.calibrating;

  renderAlerts(s);

  // headline readouts: CPU, GPU, liquid
  // your chosen temperatures, in your order (or the usual CPU / GPU / liquid ones)
  const key = s.headerReadouts
    ? s.headerReadouts.map(id => s.sensors.find(x => x.id === id)).filter(Boolean)
    : s.sensors.filter(x => x.kind !== "Other" && x.value != null);
  const ro = key.map(x =>
    `<div class="readout"><b>${x.value != null ? x.value.toFixed(1) + "°" : "–"}</b><span>${esc(x.name)}</span></div>`).join("")
    + `<button class="linkish ro-edit" id="roEdit" title="Choose which temperatures show here">✎</button>`;
  if ($("#readouts").dataset.html !== ro) { $("#readouts").innerHTML = ro; $("#readouts").dataset.html = ro; $("#roEdit").onclick = openReadouts; }

  s.channels.forEach(renderFan);
  // Tucked away: fans you hid, plus empty headers (never seen spinning). Hiding doesn't change control.
  if (!dragging && Date.now() > holdOrderUntil) {
    const box = $("#fans"), want = s.channels.map(c => cards.get(c.id)?.el).filter(Boolean);
    const have = [...box.querySelectorAll(":scope > .fan")];
    if (want.some((el, i) => have[i] !== el)) want.forEach(el => box.appendChild(el));
  }
  const followers = applyGroups(s);
  const tucked = s.channels.filter(c => !followers.has(c.id) && (c.hidden || isUnused(c)));
  s.channels.forEach(c => { const k = cards.get(c.id); if (k) { k.el.hidden = followers.has(c.id) || (!showUnused && tucked.includes(c)); k.el.classList.toggle("tucked", tucked.includes(c)); } });
  const tb = $("#toggleUnused");
  tb.hidden = tucked.length === 0;
  tb.textContent = showUnused ? "Hide them again" : `Show ${tucked.length} hidden fan${tucked.length === 1 ? "" : "s"}`;
  for (const id of [...cards.keys()]) if (!s.channels.some(c => c.id === id)) { cards.get(id).el.remove(); cards.delete(id); }

  renderLearning(s);
  updateKrakenTab(s);
  updateHealthTab(s);
  for (const b of $("#profileSeg").children) b.classList.toggle("on", b.dataset.p === (s.profile || "Auto"));
  const sp = $("#schedulePill");
  sp.hidden = !s.activeSchedule;
  if (s.activeSchedule) sp.textContent = "🕑 " + s.activeSchedule;
  $("#devices").innerHTML = s.devices.map(d =>
    `<div class="device"><b>${esc(d.name)}</b> ${d.info ? `<span class="note">${esc(d.info)}</span>` : ""}
     ${d.error ? `<div class="err">${esc(d.error)}</div>` : ""}</div>`).join("") || `<div class="note">No devices.</div>`;
}

document.addEventListener("click", () => document.querySelectorAll(".followMenu").forEach(m => m.hidden = true));

// ---------- learning panel ----------
const fmtT = (v) => v == null ? "–" : v.toFixed(0) + "°";
function renderLearning(s) {
  $("#learnOff").hidden = s.learningEnabled;
  $("#loadNow").textContent = s.cpuLoad != null ? `CPU right now: ${s.cpuLoad.toFixed(0)}% (${s.loadLevel})` : "";
  const rows = s.channels.filter(c => c.controllable && !c.hidden && !cards.get(c.id)?.el.hidden).map(c => {
    const follows = (c.effectiveSources || []).map(id => (s.sensors.find(x => x.id === id) || {}).name || id).join(" + ") || "–";
    const eff = c.learnEffectPer10 == null ? "–"
      : c.learnEffectPer10 < 0.1 ? "barely affects it"
      : `+10% speed ≈ −${c.learnEffectPer10.toFixed(1)}°`;
    return `<tr><td>${esc(c.name)}</td><td>${esc(follows)}</td>
      <td><span class="bar"><i style="width:${c.learnProgress}%"></i></span>${c.learnProgress >= 100 ? "learned" : c.learnProgress + "%"}</td>
      <td>${eff}</td><td><button class="linkish" data-reset="${esc(c.id)}">reset</button></td></tr>`;
  }).join("");
  if ($("#learnRows").dataset.html !== rows) { $("#learnRows").innerHTML = rows; $("#learnRows").dataset.html = rows; }
  const usual = (s.usual || []).map(u => `<tr><td>${esc(u.name)}</td>${u.byLevel.map(v => `<td>${fmtT(v)}</td>`).join("")}</tr>`).join("");
  if ($("#usualRows").dataset.html !== usual) { $("#usualRows").innerHTML = usual; $("#usualRows").dataset.html = usual; }
}
$("#learnRows").onclick = (e) => {
  const id = e.target.dataset?.reset;
  if (id && confirm("Forget what Auto learned about this fan?")) send("POST", "/api/learning/reset?id=" + encodeURIComponent(id)).catch(console.error);
};
$("#learnResetAll").onclick = () => {
  if (confirm("Forget everything Auto has learned? It starts learning again from scratch.")) send("POST", "/api/learning/reset").catch(console.error);
};

// ---------- fan cards ----------
function renderFan(c) {
  let card = cards.get(c.id);
  if (!card) card = createCard(c);
  const el = card.el;
  el.classList.toggle("override", !!c.override);

  if (!card.editingName) $(".fan-name", el).textContent = c.name;
  $(".rpm", el).textContent = c.rpm ?? "–";
  $(".duty", el).textContent = c.duty != null ? Math.round(c.duty) : "–";
  $(".badge", el).textContent = c.override ? "⚠ " + c.override + ": 100%" : "";

  const mode = modeOf(c);
  el.querySelectorAll(".seg.mode button").forEach(b => {
    b.classList.toggle("on", b.dataset.mode === mode);
    b.disabled = !c.controllable || (b.dataset.mode === "Curve" && c.isPump && false);
  });
  $(".manualRow", el).hidden = c.mode !== "Manual";
  $(".autoRow", el).hidden = c.mode !== "Auto";
  const cb = $(".curveBox", el);
  cb.hidden = mode !== "Curve";
  if (mode === "Curve" && !card.curveDrag) {
    const t = curveTemp(c), sig = JSON.stringify(c.curve) + "|" + (t != null ? Math.round(t) : "") + "|" + c.minPercent;
    if (card.curveSig !== sig) { card.curveSig = sig; drawCurve(card, c); }
  } else if (mode !== "Curve") card.curveSig = null;
  $(".linkBtn", el).hidden = c.isPump || !c.controllable;
  $(".linkBtn", el).textContent = c.group ? "Linked…" : "Link…";
  $(".sysNote", el).hidden = c.mode !== "System";
  $(".sysNote", el).textContent = !c.controllable ? "Read-only on this device."
    : c.id.startsWith("kraken/") ? "Kraken runs its own built-in curve." : "BIOS fan curve is in control.";

  const slider = $(".manual", el);
  slider.min = c.minPercent;
  if (document.activeElement !== slider) slider.value = c.manualPercent;
  $(".manualVal", el).textContent = Math.round(slider.value) + "%";

  $(".followBtn", el).textContent = c.sourceSensorIds.length === 0
    ? `Default (${short(c.effectiveSource) || "none"})`
    : c.sourceSensorIds.length === 1 ? short(c.sourceSensorIds[0])
    : "Hottest of: " + c.sourceSensorIds.map(short).join(" + ");
  $(".followBtn", el).title = (c.effectiveSources || []).map(id => sensorNames[id] || id).join("\n");
  const min = $(".min", el);
  if (document.activeElement !== min) min.value = c.minPercent;

  $(".calStatus", el).textContent = c.calibrationStatus || "";
  $(".learnBadge", el).textContent = c.mode !== "Auto" ? "" : c.learnActive ? "Auto: running on what it learned"
    : state.learningEnabled ? `Auto: learning ${c.learnProgress}% (using the setpoint curve meanwhile)` : "Auto: setpoint curve";
  $(".calBtn", el).disabled = !c.controllable || !!c.calibrationStatus;
  $(".idBtn", el).disabled = !c.controllable || !!c.calibrationStatus;
  $(".hideBtn", el).textContent = c.hidden ? "Unhide" : "Hide";
  $(".hideBtn", el).title = c.hidden ? "Show this fan in the list again" : "Hide this fan from the list (doesn't change how it's controlled)";
  const cal = c.calibration;
  $(".calInfo", el).textContent = !cal ? "Not calibrated"
    : [cal.maxRpm ? `Max ${cal.maxRpm} RPM` : null,
       cal.stopsAtPercent != null ? `stops at ${Math.round(cal.stopsAtPercent)}%` : null,
       cal.startsAtPercent != null ? `restarts at ${Math.round(cal.startsAtPercent)}%`
         : cal.stopsAtPercent == null && !c.isPump ? (cal.minRpm ? `never stops (${cal.minRpm} RPM at lowest)` : "never stops") : null].filter(Boolean).join(" · ");
  if (c.restsBelowPercent && !c.hidden) $(".calInfo", el).textContent += (cal ? " · " : "") + `rests below ${Math.round(c.restsBelowPercent)}% (normal for this fan)`;
  $(".calWarn", el).textContent = cal?.warning || "";
  $(".fanType", el).textContent = c.fanType || "";
  const curve = $(".calCurve", el);
  const sig = cal ? JSON.stringify(cal.points) : "";
  if (curve.dataset.sig !== sig) { curve.dataset.sig = sig; curve.innerHTML = cal ? curveSvg(cal) : ""; }
}

/** Small speed-curve graph from calibration: RPM against speed setting. */
function curveSvg(cal) {
  const pts = (cal.points || []).filter(p => p.rpm != null).sort((a, b) => a.percent - b.percent);
  if (pts.length < 2 || !cal.maxRpm) return "";
  const W = 240, H = 46, X = (p) => 4 + p / 100 * (W - 8), Y = (r) => H - 4 - r / cal.maxRpm * (H - 10);
  const line = pts.map((p, i) => `${i ? "L" : "M"}${X(p.percent).toFixed(1)},${Y(p.rpm).toFixed(1)}`).join(" ");
  const stop = cal.stopsAtPercent != null ? `<line x1="${X(cal.stopsAtPercent)}" x2="${X(cal.stopsAtPercent)}" y1="4" y2="${H - 4}" stroke="var(--bad)" stroke-dasharray="2 2"/>` : "";
  return `<svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="none"><title>RPM at each speed setting</title>
    <path d="${line} L${X(pts[pts.length - 1].percent)},${H - 4} L${X(pts[0].percent)},${H - 4} Z" fill="var(--accent)" opacity=".15"/>
    <path d="${line}" fill="none" stroke="var(--accent)" stroke-width="1.6"/>${stop}</svg>`;
}

// ---------- custom curve ----------
const modeOf = (c) => c.mode === "Auto" && c.curve?.length >= 2 ? "Curve" : c.mode;
function defaultCurve(c) {
  const m = Math.max(c.minPercent || 0, c.isPump ? 30 : 20);
  return [{ tempC: 30, percent: m }, { tempC: 50, percent: Math.max(m, 40) }, { tempC: 65, percent: Math.max(m, 65) }, { tempC: 80, percent: 100 }];
}
const CV = { W: 280, H: 150, L: 30, R: 8, T: 8, B: 22, tMin: 20, tMax: 100 };
const cvX = (t) => CV.L + (t - CV.tMin) / (CV.tMax - CV.tMin) * (CV.W - CV.L - CV.R);
const cvY = (p) => CV.T + (1 - p / 100) * (CV.H - CV.T - CV.B);
const cvT = (x) => CV.tMin + (x - CV.L) / (CV.W - CV.L - CV.R) * (CV.tMax - CV.tMin);
const cvP = (y) => (1 - (y - CV.T) / (CV.H - CV.T - CV.B)) * 100;
function curveTemp(c) {
  // the hottest-relative source isn't known here; show the first followed sensor's temperature
  const id = c.effectiveSources?.[0] || c.effectiveSource;
  return state?.sensors?.find(x => x.id === id)?.value;
}
function drawCurve(card, c, pts) {
  pts = pts || (c.curve?.length >= 2 ? c.curve : defaultCurve(c)).map(p => ({ tempC: p.tempC, percent: p.percent }));
  card.curvePts = pts;
  const box = $(".curveBox", card.el);
  const t = curveTemp(c);
  const grid = [20, 40, 60, 80, 100].map(v => `<line x1="${cvX(v)}" x2="${cvX(v)}" y1="${CV.T}" y2="${CV.H - CV.B}" class="cg"/><text x="${cvX(v)}" y="${CV.H - 6}" class="cl" text-anchor="middle">${v}°</text>`).join("")
    + [0, 50, 100].map(v => `<line x1="${CV.L}" x2="${CV.W - CV.R}" y1="${cvY(v)}" y2="${cvY(v)}" class="cg"/><text x="${CV.L - 4}" y="${cvY(v) + 3}" class="cl" text-anchor="end">${v}%</text>`).join("");
  const min = c.minPercent || 0;
  const line = pts.map((p, i) => `${i ? "L" : "M"}${cvX(p.tempC).toFixed(1)},${cvY(Math.max(p.percent, min)).toFixed(1)}`).join(" ");
  const ext = `M${CV.L},${cvY(Math.max(pts[0].percent, min))} L${cvX(pts[0].tempC)},${cvY(Math.max(pts[0].percent, min))} M${cvX(pts[pts.length - 1].tempC)},${cvY(pts[pts.length - 1].percent)} L${CV.W - CV.R},${cvY(pts[pts.length - 1].percent)}`;
  box.innerHTML = `<svg viewBox="0 0 ${CV.W} ${CV.H}" class="curve-svg">
    ${grid}
    ${min > 0 ? `<rect x="${CV.L}" y="${cvY(min)}" width="${CV.W - CV.L - CV.R}" height="${cvY(0) - cvY(min)}" class="cmin"><title>Below this fan's minimum (${Math.round(min)}%)</title></rect>` : ""}
    <path d="${ext}" class="cext"/><path d="${line}" class="cline"/>
    ${t != null && t >= CV.tMin && t <= CV.tMax ? `<line x1="${cvX(t)}" x2="${cvX(t)}" y1="${CV.T}" y2="${CV.H - CV.B}" class="cnow"/><text x="${cvX(t) + 3}" y="${CV.T + 9}" class="cl now">${t.toFixed(0)}°</text>` : ""}
    ${pts.map((p, i) => `<circle cx="${cvX(p.tempC)}" cy="${cvY(p.percent)}" r="5.5" class="cpt" data-i="${i}"><title>${p.tempC.toFixed(0)} °C → ${Math.round(p.percent)}%</title></circle>`).join("")}
  </svg>
  <div class="note curve-help">Drag points. Double-click to add a point; right-click a point to remove it. Safety still forces 100% when it's too hot.</div>`;
  const svg = box.querySelector("svg");
  const toLocal = (ev) => { const r = svg.getBoundingClientRect(); return { x: (ev.clientX - r.left) / r.width * CV.W, y: (ev.clientY - r.top) / r.height * CV.H }; };
  const save = () => { const cur = state.channels.find(x => x.id === c.id) || c; patch({ id: c.id, mode: "Auto", curve: card.curvePts }); cur.curve = card.curvePts; };
  svg.querySelectorAll(".cpt").forEach(dot => {
    dot.addEventListener("pointerdown", (ev) => {
      ev.preventDefault(); dot.setPointerCapture(ev.pointerId);
      const i = +dot.dataset.i; card.curveDrag = true;
      const move = (e) => {
        const q = toLocal(e);
        const lo = i > 0 ? card.curvePts[i - 1].tempC + 1 : CV.tMin, hi = i < card.curvePts.length - 1 ? card.curvePts[i + 1].tempC - 1 : CV.tMax;
        card.curvePts[i] = { tempC: Math.round(Math.min(hi, Math.max(lo, cvT(q.x)))), percent: Math.round(Math.min(100, Math.max(0, cvP(q.y)))) };
        const keep = card.curveDrag; drawCurve(card, c, card.curvePts); card.curveDrag = keep;
        box.querySelector(`.cpt[data-i="${i}"]`)?.classList.add("drag");
      };
      const up = () => { removeEventListener("pointermove", move); removeEventListener("pointerup", up); card.curveDrag = false; save(); };
      addEventListener("pointermove", move); addEventListener("pointerup", up);
    });
    dot.addEventListener("contextmenu", (ev) => {
      ev.preventDefault();
      if (card.curvePts.length <= 2) return;
      card.curvePts.splice(+dot.dataset.i, 1); drawCurve(card, c, card.curvePts); save();
    });
  });
  svg.addEventListener("dblclick", (ev) => {
    if (ev.target.classList.contains("cpt") || card.curvePts.length >= 12) return;
    const q = toLocal(ev);
    const tc = Math.round(Math.min(CV.tMax, Math.max(CV.tMin, cvT(q.x))));
    if (card.curvePts.some(p => Math.abs(p.tempC - tc) < 2)) return;
    card.curvePts.push({ tempC: tc, percent: Math.round(Math.min(100, Math.max(0, cvP(q.y)))) });
    card.curvePts.sort((a, b) => a.tempC - b.tempC);
    drawCurve(card, c, card.curvePts); save();
  });
}

// ---------- linked fans ----------
let linkIds = [];
function openLink(id) {
  const c = state.channels.find(x => x.id === id);
  const eligible = state.channels.filter(x => x.controllable && !x.isPump);
  const group = c.group;
  $("#linkName").value = group || "";
  $("#linkErr").textContent = "";
  $("#linkUnlink").hidden = !group;
  $("#linkSave").textContent = group ? "Save" : "Link";
  $("#linkList").innerHTML = eligible.map(x => `<label class="check"><input type="checkbox" value="${esc(x.id)}" ${x.id === id || (group && x.group === group) ? "checked" : ""} ${x.id === id ? "disabled" : ""}>
    ${esc(x.name)} <span class="note">${x.group && x.group !== group ? "(in “" + esc(x.group) + "”)" : x.rpm ? x.rpm + " RPM" : ""}</span></label>`).join("");
  linkIds = [id];
  $("#linkDlg").dataset.id = id;
  $("#linkDlg").showModal();
}
$("#linkSave").onclick = async () => {
  const id = $("#linkDlg").dataset.id;
  const ids = [id, ...[...$("#linkList").querySelectorAll("input:checked:not(:disabled)")].map(i => i.value)];
  const name = $("#linkName").value.trim() || "Linked fans";
  const c = state.channels.find(x => x.id === id);
  // unlink members that were un-ticked
  const dropped = c.group ? state.channels.filter(x => x.group === c.group && !ids.includes(x.id)).map(x => x.id) : [];
  try {
    if (dropped.length) await send("POST", "/api/group", { name: "", ids: dropped });
    if (ids.length < 2) { await send("POST", "/api/group", { name: "", ids }); $("#linkDlg").close(); return; }
    await send("POST", "/api/group", { name, ids });
    $("#linkDlg").close();
  } catch (e) { $("#linkErr").textContent = e.message; }
};
$("#linkUnlink").onclick = async () => {
  const c = state.channels.find(x => x.id === $("#linkDlg").dataset.id);
  await send("POST", "/api/group", { name: "", ids: state.channels.filter(x => x.group === c.group).map(x => x.id) }).catch(console.error);
  $("#linkDlg").close();
};
/** Linked fans show as one card: the first in your order leads, the others are listed on it. */
function applyGroups(s) {
  const groups = new Map();
  for (const c of s.channels) if (c.group) { if (!groups.has(c.group)) groups.set(c.group, []); groups.get(c.group).push(c); }
  const followers = new Set();
  for (const c of s.channels) {
    const box = cards.get(c.id) && $(".groupBox", cards.get(c.id).el);
    if (box) box.hidden = true;
  }
  for (const [name, members] of groups) {
    const lead = members.find(m => !m.hidden) || members[0];
    members.filter(m => m !== lead).forEach(m => followers.add(m.id));
    const box = $(".groupBox", cards.get(lead.id).el);
    box.hidden = false;
    box.innerHTML = `<div class="gb-head">🔗 <b>${esc(name)}</b> · ${members.length} fans</div>` +
      members.filter(m => m !== lead).map(m => `<div class="gb-row"><span>${esc(m.name)}</span><span class="note">${m.rpm ?? "–"} RPM · ${m.duty != null ? Math.round(m.duty) : "–"}%</span></div>`).join("");
  }
  return followers;
}

// ---------- drag to reorder fan cards ----------
let dragging = null, holdOrderUntil = 0;
function startDrag(e, el) {
  if (e.button !== 0) return;
  e.preventDefault();
  const box = $("#fans"), r = el.getBoundingClientRect();
  const ghost = el.cloneNode(true);
  ghost.classList.add("drag-ghost");
  Object.assign(ghost.style, { width: r.width + "px", height: r.height + "px", left: r.left + "px", top: r.top + "px" });
  document.body.appendChild(ghost);
  el.classList.add("drag-source");
  dragging = { el, ghost, dx: e.clientX - r.left, dy: e.clientY - r.top };
  const move = (ev) => {
    ghost.style.left = ev.clientX - dragging.dx + "px";
    ghost.style.top = ev.clientY - dragging.dy + "px";
    const over = [...box.querySelectorAll(":scope > .fan:not([hidden])")].find(c => {
      if (c === el) return false;
      const b = c.getBoundingClientRect();
      return ev.clientX >= b.left && ev.clientX <= b.right && ev.clientY >= b.top && ev.clientY <= b.bottom;
    });
    if (over) {
      const b = over.getBoundingClientRect();
      const after = ev.clientX > b.left + b.width / 2;
      const ref = after ? over.nextSibling : over;
      if (ref !== el && el.nextSibling !== ref) box.insertBefore(el, ref);
    }
    // scroll the page when dragging near the top or bottom edge
    if (ev.clientY < 40) scrollBy(0, -12); else if (ev.clientY > innerHeight - 40) scrollBy(0, 12);
  };
  const up = () => {
    removeEventListener("pointermove", move); removeEventListener("pointerup", up); removeEventListener("pointercancel", up);
    ghost.remove(); el.classList.remove("drag-source");
    const order = [...box.querySelectorAll(":scope > .fan")].map(c => c.dataset.id);
    const before = state.channels.map(c => c.id);
    dragging = null;
    if (order.join("|") !== before.join("|")) {
      const byId = new Map(state.channels.map(c => [c.id, c]));
      state.channels = order.map(id => byId.get(id)).filter(Boolean);   // keep it in place until the server agrees
      holdOrderUntil = Date.now() + 2000;
      patchSetting({ fanOrder: order });
    }
  };
  addEventListener("pointermove", move); addEventListener("pointerup", up); addEventListener("pointercancel", up);
}

function createCard(c) {
  const el = document.createElement("div");
  el.className = "fan";
  el.innerHTML = `
    <div class="fan-top"><span class="grip" title="Drag to move this card">⠿</span><div class="fan-name" title="Click to rename"></div><button class="renameBtn" title="Rename">✎</button>${c.isPump ? '<span class="tag">pump</span>' : c.isGpu ? '<span class="tag">GPU</span>' : ""}</div>
    <div class="fan-nums"><div><b class="rpm"></b><span>RPM</span></div><div><b class="duty"></b><span>%</span></div></div>
    <div class="learnBadge"></div>
    <div class="groupBox" hidden></div>
    <div class="seg mode"><button data-mode="Auto">Auto</button><button data-mode="Curve" title="Your own temperature → speed curve">Curve</button><button data-mode="Manual">Manual</button><button data-mode="System">System</button></div>
    <div class="row manualRow"><label>Speed</label><input type="range" class="manual" min="0" max="100" step="1"><span class="manualVal"></span></div>
    <div class="row autoRow"><label>Follows</label><div class="follow"><button class="followBtn"></button><div class="followMenu" hidden></div></div></div>
    <div class="curveBox" hidden></div>
    <div class="note sysNote"></div>
    <div class="row"><label>Minimum</label><input type="number" class="min" min="0" max="100" step="1" style="width:70px"><span class="note">%</span></div>
    <div class="calStatus"></div>
    <div class="fanType note"></div>
    <div class="calCurve"></div>
    <div class="calWarn"></div>
    <div class="fan-foot"><span class="calInfo"></span></div>
    <div class="fan-actions">
      <button class="ghost small idBtn" title="Spin this fan up, down and up again so you can see which one it is">Identify</button>
      <button class="ghost small calBtn">Calibrate</button>
      <button class="ghost small hideBtn">Hide</button>
      <button class="ghost small linkBtn" title="Link this fan with others so they move together">Link…</button>
    </div>
    <div class="badge"></div>`;
  $("#fans").appendChild(el);
  el.dataset.id = c.id;
  $(".grip", el).addEventListener("pointerdown", (e) => startDrag(e, el));
  const card = { el, editingName: false };
  cards.set(c.id, card);

  el.querySelectorAll(".seg.mode button").forEach(b =>
    b.onclick = () => {
      const cur = state.channels.find(x => x.id === c.id) || c;
      if (b.dataset.mode === "Curve") patch({ id: c.id, mode: "Auto", curve: cur.curve?.length >= 2 ? cur.curve : defaultCurve(cur) });
      else if (b.dataset.mode === "Auto") patch({ id: c.id, mode: "Auto", clearCurve: true });
      else patch({ id: c.id, mode: b.dataset.mode });
    });
  $(".linkBtn", el).onclick = () => openLink(c.id);

  const slider = $(".manual", el);
  slider.oninput = () => $(".manualVal", el).textContent = slider.value + "%";
  slider.onchange = () => patch({ id: c.id, manualPercent: +slider.value });

  // Follows: tick one or more sensors; with several, the fan serves whichever is hottest (vs its own setpoints).
  const menu = $(".followMenu", el);
  $(".followBtn", el).onclick = (ev) => {
    ev.stopPropagation();
    document.querySelectorAll(".followMenu").forEach(m => { if (m !== menu) m.hidden = true; });
    if (!menu.hidden) { menu.hidden = true; return; }
    const cur = state.channels.find(x => x.id === c.id);
    const chosen = new Set(cur.sourceSensorIds);
    const order = [...state.sensors].sort((a, b) => (a.kind === "Other") - (b.kind === "Other"));
    menu.innerHTML = `<p class="note">Tick one or more. With several, the fan runs for whichever is hottest.</p>` +
      `<label><input type="checkbox" data-default ${chosen.size === 0 ? "checked" : ""}> Default (${esc(short(cur.effectiveSources[0] && chosen.size === 0 ? cur.effectiveSources[0] : "") || "automatic")})</label>` +
      order.map(x => `<label><input type="checkbox" data-sid="${esc(x.id)}" ${chosen.has(x.id) ? "checked" : ""}> ${esc(x.name)}${x.value != null ? ` <span class="note">${x.value.toFixed(0)}°</span>` : ""}</label>`).join("");
    menu.hidden = false;
  };
  menu.onclick = (ev) => ev.stopPropagation();
  menu.onchange = (ev) => {
    const box = ev.target;
    if (box.dataset.default !== undefined) {
      if (box.checked) { menu.querySelectorAll("[data-sid]").forEach(b => b.checked = false); patch({ id: c.id, clearSource: true }); }
      return;
    }
    const ids = [...menu.querySelectorAll("[data-sid]:checked")].map(b => b.dataset.sid);
    menu.querySelector("[data-default]").checked = ids.length === 0;
    patch(ids.length ? { id: c.id, sourceSensorIds: ids } : { id: c.id, clearSource: true });
  };

  $(".min", el).onchange = (e) => patch({ id: c.id, minPercent: +e.target.value });
  $(".calBtn", el).onclick = () => send("POST", "/api/calibrate?id=" + encodeURIComponent(c.id)).catch(console.error);
  $(".idBtn", el).onclick = () => send("POST", "/api/identify?id=" + encodeURIComponent(c.id)).catch(console.error);
  $(".hideBtn", el).onclick = () => {
    const cur = state.channels.find(x => x.id === c.id);
    patch({ id: c.id, hidden: !cur.hidden });
  };

  const name = $(".fan-name", el);
  $(".renameBtn", el).onclick = () => name.onclick();
  name.onclick = () => {
    if (card.editingName) return;
    card.editingName = true;
    const input = document.createElement("input");
    input.value = name.textContent;
    name.replaceChildren(input);
    input.focus(); input.select();
    const done = (save) => {
      card.editingName = false;
      if (save) patch({ id: c.id, name: input.value });
      name.textContent = save ? input.value : channelNames[c.id];
    };
    input.onkeydown = (e) => { if (e.key === "Enter") done(true); if (e.key === "Escape") done(false); };
    input.onblur = () => card.editingName && done(true);
  };
  return card;
}

// ---------- charts ----------
const charts = {};
function makeOpts(el, series, yLabel) {
  return {
    width: el.clientWidth, height: 240,
    scales: { x: { time: true } },
    series: [{}, ...series.map((s, i) => ({ label: s.label, stroke: COLORS[i % COLORS.length], width: 1.6, spanGaps: true,
      value: (u, v) => v == null ? "–" : v.toFixed(yLabel === "%" ? 0 : 1) + (yLabel === "%" ? "%" : "°") }))],
    axes: [
      { stroke: themeColors(theme).muted, grid: { stroke: themeColors(theme).line } },
      { stroke: themeColors(theme).muted, grid: { stroke: themeColors(theme).line }, values: (u, v) => v.map(x => x + (yLabel === "%" ? "%" : "°")) },
    ],
    legend: { live: true },
  };
}
function drawChart(id, keys, labels, h, yLabel) {
  const el = document.getElementById(id);
  const data = [h.t, ...keys.map(k => h.series[k])];
  const sig = keys.join("|") + "#" + labels.join("|");
  if (!charts[id] || charts[id].sig !== sig) {
    if (charts[id]) charts[id].u.destroy();
    el.innerHTML = "";
    charts[id] = { sig, u: new uPlot(makeOpts(el, keys.map((k, i) => ({ label: labels[i] })), yLabel), data, el) };
  } else charts[id].u.setData(data);
}

async function refreshCharts() {
  try {
    const h = await (await fetch(`/api/history?range=${range}`)).json();
    const keys = Object.keys(h.series);
    const temps = keys.filter(k => !k.startsWith("duty:") && !k.startsWith("rpm:"));
    const duties = keys.filter(k => k.startsWith("duty:"));
    drawChart("tempChart", temps, temps.map(k => sensorNames[k] || k), h, "°");
    drawChart("dutyChart", duties, duties.map(k => channelNames[k.slice(5)] || k.slice(5)), h, "%");
  } catch (e) { console.error(e); }
}

window.addEventListener("resize", () => {
  for (const id in charts) charts[id].u.setSize({ width: document.getElementById(id).clientWidth, height: 240 });
});
$("#range").onclick = (e) => {
  const b = e.target.closest("button"); if (!b) return;
  range = +b.dataset.r;
  $("#range").querySelectorAll("button").forEach(x => x.classList.toggle("on", x === b));
  refreshCharts();
};

// ---------- header buttons + settings ----------
document.querySelectorAll("[data-all]").forEach(b => b.onclick = () => {
  if (confirm(`Switch every fan to ${b.dataset.all}?`)) send("POST", `/api/all/${b.dataset.all}`).catch(console.error);
});

$("#toggleUnused").onclick = () => { showUnused = !showUnused; if (state) render(state); };
function askPresetName(start) {
  for (;;) {
    const n = (prompt("Name for the preset:", start) || "").trim().slice(0, 30);
    if (!n) return null;
    if (BUILT_IN_NAMES[n] || theme.customPresets.some(p => p.name === n)) { alert("There's already a theme with that name."); start = n; continue; }
    return n;
  }
}
$("#themeNew").onclick = () => {
  const base = isCustom(theme.preset) ? theme.preset.slice(7) : BUILT_IN_NAMES[theme.preset];
  const name = askPresetName(base + " (mine)");
  if (!name) return;
  theme.customPresets = [...theme.customPresets, { name, header: theme.header, colors: { ...themeColors(theme) } }];
  applyTheme({ ...theme, preset: "custom:" + name }); renderThemeEditor(); saveTheme();
};
$("#themeRename").onclick = () => {
  const p = customOf(theme, theme.preset); if (!p) return;
  const name = askPresetName(p.name); if (!name || name === p.name) return;
  p.name = name;
  applyTheme({ ...theme, preset: "custom:" + name }); renderThemeEditor(); saveTheme();
};
$("#themeDelete").onclick = () => {
  const p = customOf(theme, theme.preset); if (!p) return;
  if (!confirm(`Delete the preset “${p.name}”?`)) return;
  theme.customPresets = theme.customPresets.filter(x => x !== p);
  applyTheme({ ...theme, preset: "freedom" }); renderThemeEditor(); saveTheme();
};
$("#calAll").onclick = () => {
  if (confirm("Calibrate every fan? Each one is run to 100%, slowed until it stops, then restarted. " +
              "It takes about a minute per fan and will be loud for a bit. Best done while the PC is idle."))
    send("POST", "/api/calibrate").catch(console.error);
};
$("#calCancel").onclick = () => send("POST", "/api/calibrate/cancel").catch(console.error);

$("#copyDiag").onclick = async () => {
  const text = await (await fetch("/api/diagnostics")).text();
  try { await navigator.clipboard.writeText(text); alert("Diagnostics copied. Paste them into the chat."); }
  catch { prompt("Copy this:", text); }
};

const dlg = $("#settings"), form = $("#settingsForm");
let lastCfg = null;
const pick = (o, k) => o == null ? undefined : (k in o ? o[k] : o[Object.keys(o).find(x => x.toLowerCase() === k.toLowerCase())]);
const getPath = (o, p) => p.split(".").reduce((a, k) => pick(a, k), o);
$("#openSettings").onclick = async () => {
  const cfg = await (await fetch("/api/config")).json();
  lastCfg = cfg;
  form.querySelectorAll("[data-sp]").forEach(el => el.value = getPath(cfg, el.dataset.sp));
  $("#marginNote").textContent = cfg.emergencyMarginC;
  const sensors = state?.sensors || [];
  const ordered = [...sensors].sort((a, b) => (a.kind === "Other") - (b.kind === "Other"));
  $("#traySelect").innerHTML = `<option value="">CPU (default)</option>` +
    ordered.map(x => `<option value="${esc(x.id)}">${esc(x.name)}</option>`).join("");
  $("#traySelect").value = cfg.traySensorId ?? cfg.TraySensorId ?? "";
  $("#sensorNames").innerHTML = ordered.map(x =>
    `<label><span>${esc(x.defaultName)}</span><input data-sensor="${esc(x.id)}" value="${x.name !== x.defaultName ? esc(x.name) : ""}" placeholder="${esc(x.defaultName)}"></label>`).join("");
  $("#sensorNames").querySelectorAll("input").forEach(inp => inp.onchange = async (ev) => {
    ev.stopPropagation();
    try { await send("PUT", "/api/sensor", { id: inp.dataset.sensor, name: inp.value }); saveStatus("Saved ✓", "ok"); }
    catch (err) { saveStatus("Not saved: " + err.message, "bad"); }
  });
  try { $("#autoStart").checked = (await (await fetch("/api/autostart")).json()).enabled; } catch { }
  saveStatus("Changes save automatically");
  renderThemeEditor();
  const gpuIds = new Set((state?.sensors || []).filter(x => x.kind === "Gpu").map(x => x.id));
  $("#gpuRow").hidden = !pick(cfg, "gpuFanControl") && !(state?.channels || []).some(c => (c.effectiveSources || []).some(id => gpuIds.has(id)));
  for (const el of form.elements) {
    if (!el.name) continue;
    if (el.id === "traySelect") continue;
    if (el.type === "checkbox") el.checked = !!pick(cfg, el.name); else el.value = pick(cfg, el.name) ?? "";
  }
  schedules = JSON.parse(JSON.stringify(pick(cfg, "schedules") || [])).map(r => Object.fromEntries(Object.entries(r).map(([k, v]) => [k[0].toLowerCase() + k.slice(1), v])));
  renderSchedules();
  $("#notifyOpts").classList.toggle("off", !pick(cfg, "notifyEnabled"));
  renderMuted();
  searchIndex = null; $("#setSearch").value = ""; $("#setResults").hidden = true;
  let page = "general"; try { page = localStorage.getItem("ff.setPage") || "general"; } catch { }
  showSetPage(form.querySelector(`.set-page[data-set="${page}"]`) ? page : "general");
  dlg.showModal();
};
// Settings pages
function showSetPage(name) {
  $("#setNav").querySelectorAll("button").forEach(b => b.classList.toggle("on", b.dataset.set === name));
  form.querySelectorAll(".set-page").forEach(p => p.hidden = p.dataset.set !== name);
  try { localStorage.setItem("ff.setPage", name); } catch { }
}
$("#setNav").onclick = (e) => { const b = e.target.closest("button"); if (b) showSetPage(b.dataset.set); };
$("#healthClear").onclick = async () => {
  if (!confirm("Delete all fan health history? Tracking starts again from today.")) return;
  await send("POST", "/api/health/clear").then(() => saveStatus("Health history cleared ✓", "ok")).catch(e => saveStatus("Not cleared: " + e.message, "bad"));
};

// ---------- Schedules (optional) ----------
let schedules = [];
const DAY_NAMES = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
const PROFILE_NOTES = { Quiet: "Lets temperatures run warmer for less noise", Balanced: "Your usual Quiet ↔ Cool setting", Cool: "Keeps everything as cool as it can", Custom: "Pick your own Quiet ↔ Cool balance" };
function renderSchedules() {
  const on = $('[name="schedulesEnabled"]').checked;
  $("#schedArea").classList.toggle("off", !on);
  const list = $("#schedList");
  list.innerHTML = schedules.map((r, i) => `
    <div class="sched-card" data-i="${i}">
      <div class="sc-top">
        <label class="check" title="Turn this schedule on or off"><input type="checkbox" data-k="enabled" ${r.enabled !== false ? "checked" : ""}></label>
        <input class="sc-name" data-k="name" value="${esc(r.name || "")}" maxlength="30" placeholder="Name">
        <button type="button" class="ghost small sc-del" title="Delete this schedule">Delete</button>
      </div>
      <div class="sc-days">${DAY_NAMES.map((d, b) => `<button type="button" class="day ${(r.days >> b) & 1 ? "on" : ""}" data-bit="${b}">${d}</button>`).join("")}</div>
      <div class="sc-row"><span>From</span><input type="time" data-k="start" value="${esc(r.start)}"><span>to</span><input type="time" data-k="end" value="${esc(r.end)}">
        <span class="note">${r.end <= r.start ? "(ends the next morning)" : ""}</span></div>
      <div class="sc-row"><span>Cooling</span>
        <select data-k="profile">${["Quiet", "Balanced", "Cool", "Custom"].map(p => `<option value="${p}" ${r.profile === p ? "selected" : ""}>${p === "Balanced" ? "Normal" : p}</option>`).join("")}</select>
        ${r.profile === "Custom" ? `<span class="note">Quiet</span><input type="range" data-k="balance" min="0" max="100" step="5" value="${r.balance ?? 40}"><span class="note">Cool</span>` : `<span class="note">${PROFILE_NOTES[r.profile] || ""}</span>`}</div>
      <div class="sc-row"><label class="check"><input type="checkbox" data-opt="maxSpeed" ${r.maxSpeed != null ? "checked" : ""}> Limit case fans to</label>
        <input type="number" data-k="maxSpeed" min="20" max="100" step="5" value="${r.maxSpeed ?? 60}" ${r.maxSpeed == null ? "disabled" : ""}><span class="note">%</span></div>
      ${screen?.supported ? `<div class="sc-row"><label class="check"><input type="checkbox" data-opt="screenBrightness" ${r.screenBrightness != null ? "checked" : ""}> Kraken screen brightness</label>
        <input type="range" data-k="screenBrightness" min="0" max="100" step="5" value="${r.screenBrightness ?? 10}" ${r.screenBrightness == null ? "disabled" : ""}><span class="note">${r.screenBrightness ?? 10}%</span></div>` : ""}
    </div>`).join("") || `<p class="note">No schedules yet.</p>`;
}
let schedSaveTimer = null;
function saveSchedules() {
  clearTimeout(schedSaveTimer);
  schedSaveTimer = setTimeout(() => patchSetting({ schedules }), 400);
}
$("#schedAdd").onclick = () => {
  schedules.push(schedules.length === 0
    ? { name: "Night", enabled: true, days: 127, start: "23:00", end: "07:00", profile: "Quiet", balance: 40, maxSpeed: null, screenBrightness: null }
    : { name: "Schedule " + (schedules.length + 1), enabled: true, days: 31, start: "09:00", end: "17:00", profile: "Balanced", balance: 40, maxSpeed: null, screenBrightness: null });
  if (!$('[name="schedulesEnabled"]').checked) { $('[name="schedulesEnabled"]').checked = true; patchSetting({ schedulesEnabled: true }); }
  renderSchedules(); saveSchedules();
};
$("#schedList").addEventListener("click", (e) => {
  const card = e.target.closest(".sched-card"); if (!card) return;
  const r = schedules[+card.dataset.i];
  if (e.target.classList.contains("sc-del")) { schedules.splice(+card.dataset.i, 1); renderSchedules(); saveSchedules(); return; }
  const day = e.target.closest(".day");
  if (day) { r.days ^= 1 << +day.dataset.bit; renderSchedules(); saveSchedules(); }
});
for (const ev of ["change", "input"]) $("#schedList").addEventListener(ev, (e) => {
  e.stopPropagation();   // not a regular setting: saved as a whole list
  const card = e.target.closest(".sched-card"); if (!card) return;
  const r = schedules[+card.dataset.i], el = e.target;
  if (el.dataset.opt) {
    if (ev !== "change") return;
    r[el.dataset.opt] = el.checked ? (el.dataset.opt === "maxSpeed" ? 60 : 10) : null;
    renderSchedules(); saveSchedules(); return;
  }
  const k = el.dataset.k; if (!k) return;
  if (el.type === "checkbox") r[k] = el.checked;
  else if (el.type === "range" || el.type === "number") { if (el.value === "") return; r[k] = +el.value; }
  else r[k] = el.value;
  if (k === "screenBrightness") el.nextElementSibling.textContent = el.value + "%";
  if (ev === "change" && (k === "profile" || k === "start" || k === "end")) renderSchedules();
  if (ev === "change" || el.type === "range") saveSchedules();
});

// Every Settings field saves the moment it changes (no Save button to forget).
function saveStatus(text, cls) {
  const el = $("#saveStatus"); el.textContent = text; el.className = "note " + (cls || "");
}
async function patchSetting(obj) {
  saveStatus("Saving…");
  try {
    const r = await fetch("/api/settings/patch", { method: "POST", headers: { "Content-Type": "application/json", [TOKEN_HEADER]: TOKEN }, body: JSON.stringify(obj) });
    if (!r.ok) throw new Error(await r.text() || r.status);
    lastCfg = await r.json();
    saveStatus("Saved ✓", "ok");
    if ("gpuFanControl" in obj) $("#gpuRow").hidden = !obj.gpuFanControl;
    window.chrome?.webview?.postMessage({ type: "settingsChanged" });
    // the server may have adjusted the value (e.g. kept Max above Idle): show what was stored
    form.querySelectorAll("[data-sp]").forEach(el => { if (document.activeElement !== el) el.value = getPath(lastCfg, el.dataset.sp); });
  } catch (e) { saveStatus("Not saved: " + e.message, "bad"); }
}
form.addEventListener("input", (e) => {
  const k = e.target.dataset?.themeColor;
  if (!k) return;
  const p = customOf(theme, theme.preset);
  if (!p) return;                       // built-in themes are locked
  p.colors = { ...p.colors, [k]: e.target.value };
  applyTheme(theme); saveTheme();
});
form.addEventListener("change", async (e) => {
  const el = e.target;
  if (el.dataset?.themeColor) return;
  if (el.id === "themePreset") { applyTheme({ ...theme, preset: el.value }); renderThemeEditor(); saveTheme(); return; }
  if (el.id === "themeHeader") {
    const p = customOf(theme, theme.preset); if (!p) return;
    p.header = el.value; applyTheme(theme); saveTheme(); return;
  }
  if (el.dataset.sp) {
    const [k, f] = el.dataset.sp.split(".");
    if (el.value === "") return;
    return patchSetting({ [k]: { [f]: +el.value } });
  }
  if (el.id === "autoStart") return setAutoStart(el.checked);
  if (el.name === "schedulesEnabled") $("#schedArea").classList.toggle("off", !el.checked);
  if (el.name === "notifyEnabled") $("#notifyOpts").classList.toggle("off", !el.checked);
  if (!el.name) return;   // sensor names / file inputs save themselves
  const v = el.type === "checkbox" ? el.checked : el.tagName === "SELECT" ? el.value : +el.value;
  if (el.type === "number" && el.value === "") return;
  patchSetting({ [el.name]: v });
});
async function setAutoStart(auto) {
  saveStatus("Saving…");
  try {
    const r = await fetch("/api/autostart", { method: "PUT", headers: { "Content-Type": "application/json", [TOKEN_HEADER]: TOKEN }, body: JSON.stringify({ enabled: auto }) });
    if (!r.ok) throw new Error(await r.text() || r.status);
    const res = await r.json();
    window.chrome?.webview?.postMessage({ type: "autostart", enabled: auto });
    saveStatus("Saved ✓", "ok");
    alert(auto
      ? "Freedom Fan will now start with Windows." + (res.handover ? " It's switching to background mode; the panel reconnects in a few seconds." : "")
      : "Freedom Fan won't start with Windows anymore. It keeps running until you shut down.");
  } catch (e) { saveStatus("Not saved: " + e.message, "bad"); $("#autoStart").checked = !auto; }
}

function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c])); }

// ---------- easter egg: click "Fan" in the title ----------
async function showEgg() {
  let custom = false;
  try { custom = (await (await fetch("/api/egg")).json()).custom; } catch { }
  $("#eggImg").hidden = !custom;
  $("#eggDefault").hidden = custom;
  $("#eggReset").hidden = !custom;
  if (custom) $("#eggImg").src = "/api/egg/image?t=" + Date.now();
  const egg = $("#egg");
  egg.hidden = false;
  const card = $("#eggCard");                       // replay the pop-in animation every time
  card.style.animation = "none"; void card.offsetWidth; card.style.animation = "";
}
$("#fanEgg").onclick = showEgg;
$("#egg").onclick = (e) => { if (!e.target.closest(".egg-actions")) $("#egg").hidden = true; };
document.addEventListener("keydown", (e) => { if (e.key === "Escape") $("#egg").hidden = true; });
$("#eggPick").onclick = () => {
  if (inApp) window.chrome.webview.postMessage({ type: "pickFile", kind: "egg" });
  else alert("Choosing a picture works in Freedom Fan's own window.");
};
$("#eggReset").onclick = async () => { await send("POST", "/api/egg/reset").catch(console.error); showEgg(); };

// ---------- tabs ----------
let currentTab = "fans";
try { currentTab = localStorage.getItem("ff.tab") || "fans"; } catch { }
const savedTab = currentTab;   // Health appears once the first reading says tracking is on
function showTab(name) {
  if (name === "kraken" && $("#krakenTab").disabled) name = "fans";
  if (name === "health" && $("#healthTab").hidden) name = "fans";
  currentTab = name;
  try { localStorage.setItem("ff.tab", name); } catch { }
  $("#tabs").querySelectorAll("button").forEach(b => b.classList.toggle("on", b.dataset.tab === name));
  document.querySelectorAll(".tab-page").forEach(p => p.hidden = p.dataset.page !== name);
  if (name === "graphs") { refreshCharts(); window.dispatchEvent(new Event("resize")); }
  if (name === "health") pollHealth();
}
$("#tabs").onclick = (e) => { const b = e.target.closest("button"); if (b && !b.disabled) showTab(b.dataset.tab); };
// The Kraken tab is only available while a Kraken is connected (and Kraken support isn't switched off).
function updateKrakenTab(s) {
  const kraken = (s.channels || []).some(c => c.id.startsWith("kraken/")) && (s.devices || []).some(d => /kraken/i.test(d.name) && !/not detected/i.test(d.info || ""));
  const tab = $("#krakenTab");
  tab.disabled = !kraken;
  tab.title = kraken ? "" : "No NZXT Kraken is connected (or Kraken support is off in Settings)";
  if (!kraken && currentTab === "kraken") showTab("fans");
}

// ---------- warnings: hide for now, or don't show again ----------
const hiddenAlerts = new Set(JSON.parse(sessionStorage.getItem("ff.hiddenAlerts") || "[]"));
function renderAlerts(s) {
  // a hidden warning comes back if it clears and then happens again
  for (const k of [...hiddenAlerts]) if (!s.alerts.some(a => a.key === k)) hiddenAlerts.delete(k);
  sessionStorage.setItem("ff.hiddenAlerts", JSON.stringify([...hiddenAlerts]));
  const html = s.alerts.filter(a => !hiddenAlerts.has(a.key)).map(a => `<div class="alert" data-key="${esc(a.key)}">
      <span>${esc(a.text)}</span>
      <span class="alert-btns">
        <button class="linkish a-hide" title="Hide until this happens again">Hide</button>
        ${a.muteable ? `<button class="linkish a-mute" title="Never show this warning again (undo in Settings → Notifications)">Don't warn again</button>` : ""}
      </span></div>`).join("");
  const box = $("#alerts");
  if (box.dataset.html === html) return;
  box.dataset.html = html; box.innerHTML = html;
  box.querySelectorAll(".alert").forEach(el => {
    const k = el.dataset.key;
    $(".a-hide", el).onclick = () => { hiddenAlerts.add(k); sessionStorage.setItem("ff.hiddenAlerts", JSON.stringify([...hiddenAlerts])); el.remove(); box.dataset.html = ""; };
    const m = $(".a-mute", el);
    if (m) m.onclick = async () => {
      const cfg = await (await fetch("/api/config")).json();
      const muted = [...new Set([...(pick(cfg, "mutedAlerts") || []), k])];
      await send("POST", "/api/settings/patch", { mutedAlerts: muted }).catch(console.error);
      el.remove(); box.dataset.html = "";
    };
  });
}
async function renderMuted() {
  const cfg = lastCfg || await (await fetch("/api/config")).json();
  const muted = pick(cfg, "mutedAlerts") || [];
  $("#mutedList").innerHTML = muted.length ? muted.map((k, i) => `<div class="muted-row"><span>${esc(k.replace(/#/g, "…"))}</span>
    <button type="button" class="ghost small" data-i="${i}">Show again</button></div>`).join("") : `<p class="note">No muted warnings.</p>`;
  $("#mutedList").querySelectorAll("button").forEach(b => b.onclick = async () => {
    const next = muted.filter((_, i) => i !== +b.dataset.i);
    await patchSetting({ mutedAlerts: next });
    renderMuted();
  });
}

// ---------- which temperatures show at the top ----------
function openReadouts() {
  const ids = state.headerReadouts ?? state.sensors.filter(x => x.kind !== "Other").map(x => x.id);
  roOrder = [...ids, ...state.sensors.map(x => x.id).filter(id => !ids.includes(id))];
  roOn = new Set(ids);
  renderReadoutList();
  $("#roDlg").showModal();
}
let roOrder = [], roOn = new Set();
function renderReadoutList() {
  const byId = Object.fromEntries(state.sensors.map(x => [x.id, x]));
  $("#roList").innerHTML = roOrder.filter(id => byId[id]).map((id, i, arr) => `<div class="ro-row">
    <label class="check"><input type="checkbox" data-id="${esc(id)}" ${roOn.has(id) ? "checked" : ""}> ${esc(byId[id].name)}
      <span class="note">${byId[id].value != null ? byId[id].value.toFixed(1) + "°" : ""}</span></label>
    <span><button type="button" class="ghost small ro-up" data-i="${i}" ${i === 0 ? "disabled" : ""}>↑</button><button type="button" class="ghost small ro-down" data-i="${i}" ${i === arr.length - 1 ? "disabled" : ""}>↓</button></span>
  </div>`).join("");
  $("#roList").querySelectorAll("input").forEach(c => c.onchange = () => { c.checked ? roOn.add(c.dataset.id) : roOn.delete(c.dataset.id); saveReadouts(); });
  const swap = (i, j) => { [roOrder[i], roOrder[j]] = [roOrder[j], roOrder[i]]; renderReadoutList(); saveReadouts(); };
  $("#roList").querySelectorAll(".ro-up").forEach(b => b.onclick = () => swap(+b.dataset.i, +b.dataset.i - 1));
  $("#roList").querySelectorAll(".ro-down").forEach(b => b.onclick = () => swap(+b.dataset.i, +b.dataset.i + 1));
}
function saveReadouts() {
  send("POST", "/api/settings/patch", { headerReadouts: roOrder.filter(id => roOn.has(id)) }).catch(console.error);
}
$("#roReset").onclick = () => { send("POST", "/api/settings/patch", { headerReadouts: null }).catch(console.error); $("#roDlg").close(); };

// ---------- settings search ----------
let searchIndex = null;
function buildSearchIndex() {
  searchIndex = [];
  form.querySelectorAll(".set-page").forEach(page => {
    const pageName = $(`#setNav button[data-set="${page.dataset.set}"]`).textContent;
    page.querySelectorAll("fieldset, details").forEach(fs => {
      const legend = fs.querySelector(":scope > legend, :scope > summary")?.textContent.trim() || "";
      fs.querySelectorAll(":scope > label, :scope > .sub-opts > label, :scope > p.note, :scope > .btn-row button, :scope > .row, :scope > .sp-row").forEach(el => {
        const copy = el.cloneNode(true);
        copy.querySelectorAll("select, option, input").forEach(x => x.remove());   // not the dropdown's choices
        const text = copy.textContent.replace(/\s+/g, " ").trim();
        if (text) searchIndex.push({ page: page.dataset.set, pageName, legend, text, el });
      });
      if (legend) searchIndex.push({ page: page.dataset.set, pageName, legend, text: legend, el: fs });
    });
  });
}
$("#setSearch").addEventListener("input", (e) => {
  e.stopPropagation();
  const q = e.target.value.trim().toLowerCase();
  const res = $("#setResults");
  if (!q) { res.hidden = true; showSetPage(localStorage.getItem("ff.setPage") || "general"); return; }
  searchIndex ??= (buildSearchIndex(), searchIndex);
  const words = q.split(/\s+/);
  const hits = searchIndex.filter(h => words.every(w => (h.text + " " + h.legend + " " + h.pageName).toLowerCase().includes(w))).slice(0, 25);
  form.querySelectorAll(".set-page").forEach(p => p.hidden = true);
  $("#setNav").querySelectorAll("button").forEach(b => b.classList.remove("on"));
  res.hidden = false;
  res.innerHTML = hits.length ? hits.map((h, i) => `<button type="button" class="sr-item" data-i="${i}">
      <span class="sr-where">${esc(h.pageName)}${h.legend && h.legend !== h.text ? " › " + esc(h.legend) : ""}</span>
      <span class="sr-text">${esc(h.text.length > 140 ? h.text.slice(0, 140) + "…" : h.text)}</span></button>`).join("")
    : `<p class="note">Nothing matches “${esc(e.target.value)}”.</p>`;
  res.querySelectorAll(".sr-item").forEach(b => b.onclick = () => {
    const h = hits[+b.dataset.i];
    $("#setSearch").value = ""; res.hidden = true;
    showSetPage(h.page);
    h.el.closest("details")?.setAttribute("open", "");
    h.el.scrollIntoView({ block: "center" });
    h.el.classList.add("sr-flash"); setTimeout(() => h.el.classList.remove("sr-flash"), 1600);
  });
});
$("#setSearch").addEventListener("change", (e) => e.stopPropagation());
$("#setSearch").addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); $("#setResults .sr-item")?.click(); } });
$("#rerunSetup").onclick = () => { dlg.close(); openSetup(); };

// ---------- first-run setup guide ----------
let suStep = 0, suProfile = "Auto";
const suDlg = $("#setupDlg");
function openSetup() {
  if (!state) { setTimeout(openSetup, 800); return; }
  suStep = 0; suProfile = "Auto";
  $("#suNoKraken").checked = false;
  renderSetup();
  suDlg.showModal();
}
function setupFans() { return (state?.channels || []).filter(c => c.controllable); }
function renderSetup() {
  suDlg.querySelectorAll(".setup-page").forEach(p => p.hidden = +p.dataset.s !== suStep);
  $("#setupSteps").querySelectorAll("li").forEach(li => { li.classList.toggle("on", +li.dataset.s === suStep); li.classList.toggle("done", +li.dataset.s < suStep); });
  $("#suBack").hidden = suStep === 0;
  $("#suNext").textContent = suStep === 4 ? "Finish" : suStep === 2 ? (state?.calibrating ? "Next (keeps calibrating)" : "Next") : "Next";
  if (suStep === 0) {
    $("#suDevices").innerHTML = (state.devices || []).map(d => `<div class="device"><b>${esc(d.name)}</b> <span class="note">${esc(d.info || "")}</span></div>`).join("")
      || `<p class="note">Still looking…</p>`;
    const hasKraken = (state.devices || []).some(d => /kraken/i.test(d.name) && !/not detected/i.test(d.info || ""));
    $("#suNoKraken").closest("label").hidden = hasKraken;
  }
  if (suStep === 1) {
    const box = $("#suFans");
    if (!box.dataset.built) {
      box.dataset.built = "1";
      box.innerHTML = setupFans().map(c => `<div class="su-fan" data-id="${esc(c.id)}">
        <input type="text" class="su-name" maxlength="40" value="${esc(c.name)}">
        <span class="note su-rpm"></span>
        <button type="button" class="ghost small su-id">Identify</button>
        ${c.isPump ? `<span class="note">pump</span>` : `<label class="check"><input type="checkbox" class="su-empty" ${c.hidden || isUnused(c) ? "checked" : ""}> Nothing plugged in</label>`}
      </div>`).join("") || `<p class="note">No fans Freedom Fan can control were found.</p>`;
      box.querySelectorAll(".su-fan").forEach(row => {
        const id = row.dataset.id;
        $(".su-id", row).onclick = () => send("POST", "/api/identify?id=" + encodeURIComponent(id)).catch(console.error);
        $(".su-name", row).onchange = (e) => patch({ id, name: e.target.value });
        const em = $(".su-empty", row);
        if (em) em.onchange = () => patch({ id, hidden: em.checked });
      });
    }
    for (const row of box.querySelectorAll(".su-fan")) {
      const c = state.channels.find(x => x.id === row.dataset.id);
      if (c) $(".su-rpm", row).textContent = c.calibrationStatus || (c.rpm != null ? `${c.rpm} RPM` : "");
    }
  }
  if (suStep === 2) {
    const busy = !!state.calibrating;
    $("#suCalStart").hidden = busy; $("#suCalStop").hidden = !busy;
    const now = state.channels.find(c => c.calibrationStatus);
    const done = setupFans().filter(c => !c.hidden && c.calibration).length, total = setupFans().filter(c => !c.hidden).length;
    $("#suCalStatus").textContent = busy ? `${now ? now.name + ": " + now.calibrationStatus : "Calibrating…"} (${done} of ${total} done)`
      : done ? `${done} of ${total} fans calibrated.` : "";
  }
  if (suStep === 3) for (const b of $("#suProfile").children) b.classList.toggle("on", b.dataset.p === suProfile);
}
setInterval(() => { if (suDlg.open) renderSetup(); }, 1000);
$("#suProfile").onclick = (e) => { const b = e.target.closest("button"); if (b) { suProfile = b.dataset.p; renderSetup(); } };
$("#suCalStart").onclick = () => send("POST", "/api/calibrate").catch(console.error);
$("#suCalStop").onclick = () => send("POST", "/api/calibrate/cancel").catch(console.error);
$("#suBack").onclick = () => { suStep = Math.max(0, suStep - 1); renderSetup(); };
$("#suNext").onclick = async () => {
  if (suStep === 0 && $("#suNoKraken").checked) await send("POST", "/api/settings/patch", { krakenMode: "Off" }).catch(console.error);
  if (suStep === 1)   // save the "Nothing plugged in" ticks (including the ones pre-ticked for headers that never spun)
    for (const row of $("#suFans").querySelectorAll(".su-fan")) {
      const em = $(".su-empty", row), c = state.channels.find(x => x.id === row.dataset.id);
      if (em && c && em.checked !== !!c.hidden) await send("PUT", "/api/channel", { id: c.id, hidden: em.checked }).catch(console.error);
    }
  if (suStep < 4) { suStep++; renderSetup(); return; }
  // finish
  const mode = suDlg.querySelector('input[name="suMode"]:checked').value;
  try {
    if (mode === "Auto") {
      for (const c of setupFans()) if (!c.hidden && c.mode !== "Auto") await send("PUT", "/api/channel", { id: c.id, mode: "Auto" });
    }
    await send("POST", "/api/settings/patch", { profile: suProfile, autoCheckUpdates: $("#suUpdates").checked, setupDone: true });
    if ($("#suAutoStart").checked) await fetch("/api/autostart", { method: "PUT", headers: { "Content-Type": "application/json", [TOKEN_HEADER]: TOKEN }, body: JSON.stringify({ enabled: true }) });
  } catch (e) { alert("Part of the setup couldn't be saved: " + e.message); }
  $("#suFans").dataset.built = "";
  suDlg.close();
};
$("#suSkip").onclick = async () => {
  await send("POST", "/api/settings/patch", { setupDone: true }).catch(console.error);
  $("#suFans").dataset.built = "";
  suDlg.close();
};
suDlg.addEventListener("cancel", (e) => e.preventDefault());   // Esc doesn't silently skip it: use Skip setup

// ---------- Diagnostics: open the folder with errors.log ----------
$("#openLogs").hidden = !window.chrome?.webview;   // only from Freedom Fan's own window
$("#openLogs").onclick = () => window.chrome?.webview?.postMessage({ type: "openLogs" });

// ---------- uninstall ----------
$("#uninstallBox").hidden = !window.chrome?.webview;
$("#suRestoreRow").hidden = !window.chrome?.webview;
$("#suRestore").onclick = () => window.chrome.webview.postMessage({ type: "pickFile", kind: "restore" });
function updateUninstall() {
  const backup = $("#unBackup").checked, keep = $("#unKeep").checked;
  const w = $("#unWarn");
  w.hidden = keep;
  w.textContent = backup ? "Your settings, learning, health history and Kraken picture will be deleted. Only the backup file remains."
    : "Everything will be deleted with no backup. This can't be undone.";
  $("#unGo").textContent = backup ? "Back up and uninstall" : "Uninstall";
}
$("#uninstall").onclick = () => { $("#unBackup").checked = $("#unKeep").checked = true; $("#unGo").disabled = false; updateUninstall(); $("#unDlg").showModal(); };
$("#unBackup").onchange = $("#unKeep").onchange = updateUninstall;
$("#unGo").onclick = () => {
  $("#unGo").disabled = true;
  window.chrome.webview.postMessage({ type: "uninstall", backup: $("#unBackup").checked, keepSettings: $("#unKeep").checked });
};

// ---------- service down: offer to start it ----------
$("#svcStart").onclick = () => {
  $("#svcStart").disabled = true; startTried = true;
  $("#svcMsg").textContent = "Starting the service…";
  if (window.chrome?.webview) window.chrome.webview.postMessage({ type: "startService" });
  else $("#svcMsg").textContent = "Open Freedom Fan from its tray icon or Start menu to start the service.";
};

// ---------- quick profiles ----------
$("#profileSeg").onclick = async (e) => {
  const b = e.target.closest("button"); if (!b) return;
  for (const x of $("#profileSeg").children) x.classList.toggle("on", x === b);
  await send("POST", "/api/settings/patch", { profile: b.dataset.p }).catch(console.error);
  window.chrome?.webview?.postMessage({ type: "settingsChanged" });
};

// ---------- Fan health (optional) ----------
function updateHealthTab(s) {
  const tab = $("#healthTab");
  const was = tab.hidden;
  tab.hidden = !s.healthEnabled;
  if (!s.healthEnabled && currentTab === "health") showTab("fans");
  if (was && !tab.hidden && savedTab === "health") showTab("health");
}
function healthSpark(trend) {
  if (!trend || trend.length < 2) return "";
  const W = 220, H = 40, vals = trend.map(p => p.rpm), lo = Math.min(...vals) * 0.97, hi = Math.max(...vals) * 1.03 || 1;
  const X = i => 3 + i / (trend.length - 1) * (W - 6), Y = v => H - 3 - (v - lo) / (hi - lo || 1) * (H - 6);
  const d = trend.map((p, i) => `${i ? "L" : "M"}${X(i).toFixed(1)},${Y(p.rpm).toFixed(1)}`).join(" ");
  return `<svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="none"><title>Average RPM per day</title><path d="${d}" fill="none" stroke="var(--accent)" stroke-width="1.6"/></svg>`;
}
async function pollHealth() {
  if (currentTab !== "health") return;
  let h;
  try { h = await (await fetch("/api/health")).json(); } catch { return; }
  const list = $("#healthList");
  if (!h.enabled) { list.innerHTML = `<p class="note">Fan health tracking is off (Settings → Fan health).</p>`; return; }
  // only fans you see on the Fans tab: not hidden ones, and not empty headers tucked away automatically
  const shown = h.fans.filter(f => { const c = state?.channels.find(x => x.id === f.id); return c && !c.hidden && !isUnused(c); });
  list.innerHTML = shown.map(f => {
    const x = f.health;
    const lvl = x.acknowledged ? "ack" : x.level;
    const change = x.changePercent == null ? "–" : (x.changePercent > 0 ? "+" : "") + x.changePercent.toFixed(1) + "%";
    return `<div class="health-card lvl-${lvl}">
      <div class="hc-top"><b>${esc(f.name)}</b><span class="hc-chip">${{ ok: "Healthy", warn: "Check soon", bad: "Needs attention", info: "Learning", ack: "Acknowledged" }[lvl] || ""}</span></div>
      <div class="hc-status">${esc(x.status)}${x.acknowledged ? `<div class="note">Acknowledged ${esc(x.acknowledgedOn)}. It'll be flagged again if this fan gets worse.</div>` : ""}</div>
      <div class="hc-spark">${healthSpark(x.trend)}</div>
      <div class="hc-stats">
        <span title="Speed now compared with when tracking started, at the same settings">Speed vs normal <b>${change}</b></span>
        <span>Run time this week <b>${x.runHoursWeek} h</b></span>
        <span>Stops this week <b>${x.stopsWeek}</b></span>
      </div>
      <div class="hc-foot"><span class="note">${x.since ? "Tracking since " + esc(x.since) + (x.baselineFrom ? ` · normal reset ${esc(x.baselineFrom)}` : "") + (x.step ? ` · graph: RPM at ${x.step}%` : "") : "No data yet"}</span>
        <span class="hc-btns">
        ${x.canAcknowledge && !x.acknowledged ? `<button class="ghost small hcAck" data-id="${esc(f.id)}" title="You know about it: clear the flag until this fan gets worse">Acknowledge</button>` : ""}
        ${x.acknowledged ? `<button class="linkish hcUnack" data-id="${esc(f.id)}" title="Show the warning again">Undo</button>` : ""}
        ${x.since ? `<button class="ghost small hcReset" data-id="${esc(f.id)}" title="Use the next week as this fan's new normal (after cleaning or replacing it)">I cleaned it</button>` : ""}</span></div>
    </div>`;
  }).join("") || `<p class="note">No fans to show.</p>`;
  for (const [cls, url] of [[".hcAck", "/api/health/ack"], [".hcUnack", "/api/health/unack"]])
    list.querySelectorAll(cls).forEach(b => b.onclick = async () => {
      await send("POST", url + "?id=" + encodeURIComponent(b.dataset.id)).catch(console.error);
      pollHealth();
    });
  list.querySelectorAll(".hcReset").forEach(b => b.onclick = async () => {
    await send("POST", "/api/health/reset?id=" + encodeURIComponent(b.dataset.id)).catch(console.error);
    pollHealth();
  });
}
setInterval(pollHealth, 30000);

// ---------- Kraken screen ----------
let screen = null, screenBusy = false;
async function pollScreen() {
  try {
    screen = await (await fetch("/api/screen")).json();
  } catch { return; }
  $("#screenPanel").querySelectorAll("button, select, input").forEach(el => el.disabled = !screen.supported);
  $("#screenStatus").textContent = !screen.supported ? (screen.error || "Not available")
    : screen.error ? screen.error
    : screen.fps ? `streaming ${screen.fps} fps` : "";
  for (const b of $("#screenMode").children) { b.classList.toggle("on", b.dataset.v === screen.mode); b.disabled = !screen.supported; }
  for (const b of $("#screenRot").children) { b.classList.toggle("on", +b.dataset.v === screen.rotation); b.disabled = !screen.supported; }
  const br = $("#screenBright");
  if (document.activeElement !== br) br.value = screen.brightness;
  $("#screenBrightVal").textContent = br.value + "%";
  $("#uploadInfo").textContent = screen.hasUpload ? (screen.uploadFrames > 1 ? `GIF, ${screen.uploadFrames} frames` : "picture saved") : "";
  const sensorOpts = (first) => `<option value="">${first}</option>` + (state?.sensors || []).map(x => `<option value="${esc(x.id)}">${esc(x.name)}</option>`).join("");
  for (const [sel, val, first] of [[$("#screenOverlay"), screen.overlaySensorId, "Automatic"], [$("#screenOverlay2"), screen.overlaySensorId2, "Automatic"]]) {
    if (document.activeElement === sel) continue;
    const opts = sensorOpts(first);
    if (sel.dataset.html !== opts) { sel.innerHTML = opts; sel.dataset.html = opts; }
    sel.value = val || "";
  }
  const kind = $("#screenKind");
  if (document.activeElement !== kind) kind.value = screen.overlayKind || "None";
  $("#infoLabel").textContent = screen.mode === "Info" ? "Shows" : "On top";
  $("#sensorRow1").hidden = !["Temp", "TwoTemps", "Clock"].includes(kind.value);
  $("#s1Label").textContent = kind.value === "Clock" ? "Also show" : kind.value === "TwoTemps" ? "First" : "Temperature";
  $("#sensorRow2").hidden = kind.value !== "TwoTemps";
  $("#clockRow").hidden = kind.value !== "Clock";
  $("#clock24").checked = !!screen.clock24h;
  const fps = $("#screenFps");
  if (document.activeElement !== fps) fps.value = String(screen.maxFps);
  // picture fit (only for an uploaded picture)
  document.querySelectorAll(".picRow").forEach(r => r.hidden = screen.mode !== "Image" || !screen.hasUpload);
  for (const b of $("#screenFit").children) b.classList.toggle("on", b.dataset.v === screen.imageFit);
  for (const [id, v] of [["#screenZoom", screen.imageZoom], ["#screenPanX", screen.imageOffsetX], ["#screenPanY", screen.imageOffsetY]])
    if (document.activeElement !== $(id)) $(id).value = v;
  $("#screenZoomVal").textContent = $("#screenZoom").value + "%";
  $("#screenColors").checked = screen.colorReadouts !== false;
  const ts = $("#screenTextSize");
  if (document.activeElement !== ts) ts.value = screen.textScale ?? 100;
  $("#screenTextSizeVal").textContent = ts.value + "%";
  // readout text
  const hasText = kind.value !== "None" && screen.mode !== "Liquid";
  const labelled = kind.value === "TwoTemps" || kind.value === "Fans" ? 2 : kind.value === "Clock" ? (screen.overlaySensorId ? 1 : 0) : kind.value === "Temp" ? 1 : 0;
  document.querySelectorAll(".textRow").forEach(r => r.hidden = !hasText);
  $("#screenShowLabels").closest(".row").hidden = !hasText || labelled === 0;
  $("#screenShowLabels").checked = screen.showLabels !== false;
  $("#label1Row").hidden = !hasText || labelled < 1 || screen.showLabels === false;
  $("#label2Row").hidden = !hasText || labelled < 2 || screen.showLabels === false;
  $("#l1Label").textContent = labelled === 2 ? "First label" : "Label";
  for (const [id, v, auto] of [["#screenLabel1", screen.label1, screen.autoLabel1], ["#screenLabel2", screen.label2, screen.autoLabel2]]) {
    const el = $(id);
    el.placeholder = auto ? `Automatic (${auto})` : "Automatic";
    if (document.activeElement !== el) el.value = v || "";
  }
  document.querySelectorAll(".overRow").forEach(r => r.hidden = !hasText || screen.mode === "Info");
  for (const b of $("#screenPos").children) b.classList.toggle("on", b.dataset.v === (screen.overlayPosition || "Bottom"));
  $("#screenBg").checked = screen.overlayBackground !== false;
  const liquid = screen.mode === "Liquid";
  $("#screenLiquid").hidden = !liquid;
  $("#screenImg").hidden = liquid;
  if (!liquid) $("#screenImg").src = "/api/screen/preview.png?t=" + Date.now();
}
async function putScreen(changes) {
  if (!screen) return;
  const body = { mode: screen.mode, brightness: screen.brightness, rotation: screen.rotation,
                 overlayKind: screen.overlayKind, overlaySensorId: screen.overlaySensorId || "",
                 overlaySensorId2: screen.overlaySensorId2 || "", clock24h: !!screen.clock24h,
                 maxFps: screen.maxFps, showLabels: screen.showLabels !== false,
                 label1: screen.label1 || "", label2: screen.label2 || "",
                 textScale: screen.textScale ?? 100, colorReadouts: screen.colorReadouts !== false, overlayPosition: screen.overlayPosition || "Bottom", overlayBackground: screen.overlayBackground !== false,
                 imageFit: screen.imageFit || "Fill", imageZoom: screen.imageZoom ?? 100,
                 imageOffsetX: screen.imageOffsetX ?? 0, imageOffsetY: screen.imageOffsetY ?? 0, ...changes };
  await send("PUT", "/api/screen", body).catch(console.error);
  pollScreen();
}
$("#screenMode").onclick = (e) => { const b = e.target.closest("button"); if (b) putScreen({ mode: b.dataset.v }); };
$("#screenRot").onclick = (e) => { const b = e.target.closest("button"); if (b) putScreen({ rotation: +b.dataset.v }); };
$("#screenBright").oninput = (e) => $("#screenBrightVal").textContent = e.target.value + "%";
$("#screenBright").onchange = (e) => putScreen({ brightness: +e.target.value });
$("#screenOverlay").onchange = (e) => putScreen({ overlaySensorId: e.target.value });
$("#screenOverlay2").onchange = (e) => putScreen({ overlaySensorId2: e.target.value });
$("#screenKind").onchange = (e) => putScreen({ overlayKind: e.target.value });
$("#clock24").onchange = (e) => putScreen({ clock24h: e.target.checked });
$("#screenFps").onchange = (e) => putScreen({ maxFps: +e.target.value });
$("#screenFit").onclick = (e) => { const b = e.target.closest("button"); if (b) putScreen({ imageFit: b.dataset.v }); };
$("#screenZoom").oninput = (e) => $("#screenZoomVal").textContent = e.target.value + "%";
for (const [id, key] of [["#screenZoom", "imageZoom"], ["#screenPanX", "imageOffsetX"], ["#screenPanY", "imageOffsetY"]])
  $(id).onchange = (e) => putScreen({ [key]: +e.target.value });
$("#screenFitReset").onclick = () => putScreen({ imageFit: "Fill", imageZoom: 100, imageOffsetX: 0, imageOffsetY: 0 });
$("#screenShowLabels").onchange = (e) => putScreen({ showLabels: e.target.checked });
for (const [id, key] of [["#screenLabel1", "label1"], ["#screenLabel2", "label2"]]) {
  $(id).onchange = (e) => putScreen({ [key]: e.target.value.trim() });
  $(id).onkeydown = (e) => { if (e.key === "Enter") e.target.blur(); };
}
$("#screenColors").onchange = (e) => putScreen({ colorReadouts: e.target.checked });
$("#screenTextSize").oninput = (e) => $("#screenTextSizeVal").textContent = e.target.value + "%";
$("#screenTextSize").onchange = (e) => putScreen({ textScale: +e.target.value });
$("#screenPos").onclick = (e) => { const b = e.target.closest("button"); if (b) putScreen({ overlayPosition: b.dataset.v }); };
$("#screenBg").onchange = (e) => putScreen({ overlayBackground: e.target.checked });
$("#screenUpload").onclick = () => chooseFile("screen", $("#screenFile"));
$("#screenFile").onchange = async (e) => {
  const f = e.target.files[0]; e.target.value = "";
  if (!f) return;
  if (f.size > 40 * 1048576) { alert("That file is too big (40 MB max)."); return; }
  $("#uploadInfo").textContent = "Uploading…";
  const r = await fetch("/api/screen/upload", { method: "POST", headers: { [TOKEN_HEADER]: TOKEN, "Content-Type": "application/octet-stream" }, body: f });
  if (!r.ok) alert(await r.text());
  pollScreen();
};
setInterval(pollScreen, 1000);
pollScreen();

// ---------- updates ----------
let pageBuild = null, applying = false, restartDeadline = 0, whatsNewShown = false;
const fmtLeft = (sec) => sec == null ? "" : sec < 5 ? "a few seconds left" : sec < 60 ? `about ${Math.round(sec / 5) * 5 || 5} s left`
  : `about ${Math.ceil(sec / 60)} min left`;
function updateBarText(text, progress) {
  $("#updateText").textContent = text;
  $("#updateProgress").hidden = progress == null;
  if (progress != null) $("#updateProgressBar").style.width = Math.min(100, progress) + "%";
}
function showUpdate(u) {
  if (pageBuild === null) pageBuild = u.currentBuild;
  else if (u.currentBuild !== pageBuild) { location.reload(); return; }   // new version is running
  if (!whatsNewShown && u.whatsNewFrom != null && u.whatsNewFrom < u.currentBuild) { whatsNewShown = true; showWhatsNew(u.whatsNewFrom, u.currentBuild); }
  $("#versionNote").textContent = `You have ${u.current}.` +
    (u.error ? " " + u.error : u.available ? ` ${u.latest} is available.` : u.checkedAt ? " You're up to date." : "");
  const us = $("#updateNowSettings");
  us.hidden = !(u.available && !u.busy);
  us.textContent = u.latest ? `Update to ${u.latest}` : "Update now";
  const bar = $("#updateBar");
  bar.hidden = !(u.available || u.busy || (applying && u.error));
  if (u.busy) {
    if ((u.status || "").startsWith("Restarting")) restartDeadline = Date.now() + (u.eta ?? u.restartSeconds) * 1000;
    updateBarText(`${u.status || "Updating…"} · ${fmtLeft(u.eta)}`, u.progress);
  } else if (u.error && applying) updateBarText(u.error, null);
  else updateBarText(`Freedom Fan ${u.latest} is available (you have ${u.current}).`, null);
  $("#updateNow").hidden = u.busy;
  if (!u.busy) applying = false;
}
// While the service restarts it can't answer, so the page counts down by itself.
function restartCountdown() {
  if (!restartDeadline) return;
  const left = Math.max(0, (restartDeadline - Date.now()) / 1000);
  $("#updateBar").hidden = false; $("#updateNow").hidden = true;
  updateBarText(left > 0 ? `Restarting into the new version · ${fmtLeft(left)}` : "Restarting into the new version · almost there…", 100 - Math.min(4, left));
}
async function showWhatsNew(from, to) {
  let log = [];
  try { log = await (await fetch("/changelog.json")).json(); } catch { }
  const entries = log.filter(e => e.build > from && e.build <= to && e.changes.length);
  $("#whatsNewTitle").textContent = `Updated to build-${to}`;
  $("#whatsNewList").innerHTML = entries.length
    ? entries.map(e => `<h3>build-${e.build}<span>${esc(e.date)}</span></h3><ul>${e.changes.map(c => `<li>${esc(c)}</li>`).join("")}</ul>`).join("")
    : `<p class="note">Improvements and fixes since build-${from}.</p>`;
  $("#whatsNew").showModal();
}
$("#whatsNewOk").onclick = () => { $("#whatsNew").close(); send("POST", "/api/update/whatsnew/seen").catch(console.error); };
async function pollUpdate() {
  try { showUpdate(await (await fetch("/api/update")).json()); }
  catch { if (applying || restartDeadline) restartCountdown(); }
}
$("#updateNow").onclick = async () => {
  applying = true;
  $("#updateNow").hidden = true; $("#updateText").textContent = "Starting update…";
  await send("POST", "/api/update/apply").catch(console.error);
};
document.addEventListener("click", (e) => {
  const a = e.target.closest("a[data-external]");
  if (!a) return;
  e.preventDefault();
  if (inApp) window.chrome.webview.postMessage({ type: "openLink", url: a.href });
  else window.open(a.href, "_blank", "noopener");
});
$("#updateNowSettings").onclick = () => { dlg.close("cancel"); $("#updateNow").click(); };
$("#checkNow").onclick = async () => {
  $("#versionNote").textContent = "Checking…";
  try {
    const r = await fetch("/api/update/check", { method: "POST", headers: { [TOKEN_HEADER]: TOKEN } });
    showUpdate(await r.json());
  } catch (e) { $("#versionNote").textContent = "Couldn't check: " + e.message; }
};
const inApp = !!window.chrome?.webview;
function chooseFile(kind, input) {
  if (inApp) window.chrome.webview.postMessage({ type: "pickFile", kind });
  else input.click();
}
window.chrome?.webview?.addEventListener("message", (e) => {
  const m = e.data;
  if (m?.type === "uninstallCancelled") {
    $("#unGo").disabled = false; $("#unWarn").hidden = false; $("#unWarn").textContent = m.reason;
    return;
  }
  if (m?.type === "serviceStart") {
    $("#svcStart").disabled = false;
    $("#svcMsg").textContent = m.result === "ok" ? "Starting… this window reconnects by itself in a few seconds."
      : "Couldn't start it: " + m.result + ". Restarting the PC will start it too.";
    return;
  }
  if (!m || (m.type !== "fileStarted" && m.type !== "fileResult") || m.cancelled) return;
  if (m.kind === "update") {
    if (m.type === "fileStarted") {
      dlg.close("cancel"); applying = true;
      $("#updateBar").hidden = false; $("#updateNow").hidden = true;
      $("#updateText").textContent = `Installing ${m.file}…`;
    } else if (m.error) $("#updateText").textContent = "Couldn't install: " + m.error;
    else $("#updateText").textContent = "Restarting with the new version…";
  } else if (m.kind === "restore" && m.type === "fileResult") {
    if (m.error) alert("Couldn't restore: " + m.error);
    else {
      alert("Settings restored."); dlg.close("cancel");
      if (suDlg.open) { send("POST", "/api/settings/patch", { setupDone: true }).catch(console.error); suDlg.close(); }
    }
  } else if (m.kind === "backup" && m.type === "fileResult") {
    alert(m.error ? "Couldn't save the backup: " + m.error : `Settings saved to ${m.file}.`);
  } else if (m.kind === "egg" && m.type === "fileResult") {
    if (m.error) alert("Couldn't use that picture: " + m.error); else showEgg();
  } else if (m.kind === "screen") {
    if (m.type === "fileStarted") $("#uploadInfo").textContent = `Uploading ${m.file}…`;
    else { if (m.error) alert("Couldn't use that picture: " + m.error); pollScreen(); }
  }
});
$("#installFile").onclick = () => chooseFile("update", $("#exeFile"));
$("#exeFile").onchange = async (e) => {
  const f = e.target.files[0]; e.target.value = "";
  if (!f) return;
  if (!confirm(`Install ${f.name} (${(f.size / 1048576).toFixed(0)} MB)? Freedom Fan restarts and keeps your settings.`)) return;
  dlg.close("cancel");
  applying = true;
  $("#updateBar").hidden = false; $("#updateNow").hidden = true; $("#updateText").textContent = "Uploading…";
  try {
    const r = await fetch("/api/update/upload", { method: "POST", headers: { [TOKEN_HEADER]: TOKEN, "Content-Type": "application/octet-stream" }, body: f });
    if (!r.ok) throw new Error(await r.text() || r.status);
  } catch (err) { $("#updateText").textContent = "Couldn't install: " + err.message; }
};
$("#backupCfg").onclick = () => { if (inApp) window.chrome.webview.postMessage({ type: "pickFile", kind: "backup" }); else location.href = "/api/config/export"; };
$("#restoreCfg").onclick = () => chooseFile("restore", $("#cfgFile"));
$("#cfgFile").onchange = async (e) => {
  const f = e.target.files[0]; e.target.value = "";
  if (!f || !confirm(`Restore settings from ${f.name}? This replaces your current settings.`)) return;
  const r = await fetch("/api/config/import", { method: "POST", headers: { [TOKEN_HEADER]: TOKEN, "Content-Type": "application/json" }, body: await f.text() });
  if (r.ok) { alert("Settings restored."); dlg.close("cancel"); } else alert("Couldn't restore: " + await r.text());
};
setInterval(pollUpdate, 1000);
pollUpdate();
send("POST", "/api/update/nudge").catch(() => {});   // check for a new version now that the window is open

fetch("/api/config").then(r => r.json()).then(cfg => {
  const t = pick(cfg, "theme"); if (t) applyTheme(t);
  if (pick(cfg, "setupDone") === false) setTimeout(openSetup, 1200);   // first run: wait for the first readings
}).catch(() => { });
showTab(currentTab);
connect();
refreshCharts();
setInterval(() => refreshCharts(), 5000);
