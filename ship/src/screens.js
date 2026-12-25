// Ship displays: canvases used as textures, with clickable regions in canvas pixels. A section's display shows a short
// live summary; its real page of the site opens on top of it.
import * as THREE from "three";
import { sections, rooms, live, canSee, canEnter } from "./data.js";

export const C = { bg: ["#120d2a", "#0b0a18"], fg: "#F1F3F8", mut: "#A79FD0", acc: "#9270FF", cyan: "#33D0FF", ok: "#2BD69A", bad: "#FF5468", warn: "#F5B942", off: "#5b5486",
  line: "rgba(146,112,255,.30)", row: "rgba(123,77,255,.14)", hover: "rgba(146,112,255,.38)" };
export const W = 1600, H = 1000;
const PW = 1400;   // the ship plan

export class Display {
  constructor(w, h, paint, section = null) {
    this.w = w; this.h = h; this.paint = paint; this.section = section; this.hover = null; this.regions = [];
    this.canvas = Object.assign(document.createElement("canvas"), { width: w, height: h });
    this.g = this.canvas.getContext("2d");
    this.texture = new THREE.CanvasTexture(this.canvas);
    this.texture.colorSpace = THREE.SRGBColorSpace; this.texture.anisotropy = 8;
    this.draw();
  }
  get open() { return !this.section || canSee(this.section); }
  draw() {
    const { g, w, h } = this, k = g.createLinearGradient(0, 0, 0, h);
    k.addColorStop(0, C.bg[0]); k.addColorStop(1, C.bg[1]);
    g.globalAlpha = 1; g.fillStyle = k; g.fillRect(0, 0, w, h); g.textBaseline = "middle";
    this.regions = [];
    if (this.open) this.paint(this); else noAccess(this, sections[this.section][0]);
    this.texture.needsUpdate = true;
  }
  text(s, x, y, size, col = C.fg, wt = 500, al = "left", max) {
    const g = this.g; g.font = `${wt} ${size}px Inter, "Segoe UI", sans-serif`; g.fillStyle = col; g.textAlign = al; max ? g.fillText(s, x, y, max) : g.fillText(s, x, y);
  }
  rect(x, y, w, h, r, fill, stroke, lw = 3) {
    const g = this.g; g.beginPath(); g.roundRect(x, y, w, h, r);
    if (fill) { g.fillStyle = fill; g.fill(); }
    if (stroke) { g.strokeStyle = stroke; g.lineWidth = lw; g.stroke(); }
  }
  dot(x, y, r, col) { const g = this.g; g.beginPath(); g.arc(x, y, r, 0, 7); g.fillStyle = col; g.fill(); }
  /** Clickable area; `o.sound` names the click sound. Returns true while hovered. */
  region(id, x, y, w, h, act, o = {}) { this.regions.push({ id, x, y, w, h, act, ...o }); return this.hover === id; }
  at(uv) { const x = uv.x * this.w, y = (1 - uv.y) * this.h; return { x, y, r: this.regions.findLast(r => x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h) }; }
  setHover(id) { if (id === this.hover) return false; this.hover = id; this.draw(); return !!id; }
}
const padlock = (d, x, y, s, col) => {
  const g = d.g; g.strokeStyle = col; g.lineWidth = 14 * s; g.beginPath(); g.arc(x, y - 30 * s, 32 * s, Math.PI, 0); g.lineTo(x + 32 * s, y); g.moveTo(x - 32 * s, y - 30 * s); g.lineTo(x - 32 * s, y); g.stroke();
  d.rect(x - 52 * s, y - 8 * s, 104 * s, 76 * s, 10 * s, col); d.dot(x, y + 25 * s, 10 * s, "#0b0a18");
};
const noAccess = (d, title) => {
  d.g.strokeStyle = "rgba(255,84,104,.55)"; d.g.lineWidth = 8; d.g.strokeRect(24, 24, d.w - 48, d.h - 48);
  d.text(title, 70, 100, 72, C.mut, 800, "left", d.w - 140); padlock(d, d.w / 2, 420, 2, C.bad);
  d.text("NO ACCESS", d.w / 2, 690, 110, C.bad, 800, "center"); d.text("Your role does not open this section", d.w / 2, 800, 46, C.mut, 500, "center");
};
const tone = t => C[t] ?? t ?? C.fg;
/** Shortens with an ellipsis instead of squeezing the letters; whole characters only, so emoji stay in one piece. */
const fit = (d, s, size, wt, max) => {
  s = String(s); d.g.font = `${wt} ${size}px Inter, "Segoe UI", sans-serif`; if (d.g.measureText(s).width <= max) return s;
  const a = [...s]; while (a.length && d.g.measureText(a.join("") + "…").width > max) a.pop(); return a.join("").trimEnd() + "…";
};

function row(d, r, x, y, w, h) {
  d.rect(x, y, w, h, 16, C.row); const m = y + h / 2 + 3, on = r.on !== undefined;
  d.dot(x + 38, m - 3, 11, tone(on ? (r.on ? "ok" : "off") : r.dot ?? "acc"));
  const value = on ? (r.on ? "On" : "Off") : r.value ?? "", size = 44, v = fit(d, value, size, 700, w * .56), vw = d.g.measureText(v).width;
  d.text(v, x + w - 30, m, size, on && !r.on ? C.mut : C.fg, 700, "right");
  d.text(fit(d, r.name, size, 500, w - vw - 130), x + 70, m, size, C.fg);
  if (r.bar !== undefined) { d.rect(x + 20, y + h - 9, w - 40, 5, 2.5, "rgba(146,112,255,.22)"); d.rect(x + 20, y + h - 9, Math.max(5, (w - 40) * Math.min(1, r.bar)), 5, 2.5, tone(r.dot ?? "acc")); }
}
function sparkline(d, list, label, x, y, w, h) {
  const g = d.g, lo = Math.min(...list), hi = Math.max(...list), px = i => x + i / Math.max(1, list.length - 1) * w, py = v => y + h - (v - lo) / Math.max(1, hi - lo) * h;
  g.beginPath(); list.forEach((v, i) => i ? g.lineTo(px(i), py(v)) : g.moveTo(px(i), py(v))); g.strokeStyle = C.cyan; g.lineWidth = 7; g.lineJoin = "round"; g.stroke();
  g.lineTo(x + w, y + h + 14); g.lineTo(x, y + h + 14); g.closePath(); const k = g.createLinearGradient(0, y, 0, y + h + 14); k.addColorStop(0, "rgba(51,208,255,.32)"); k.addColorStop(1, "rgba(51,208,255,0)"); g.fillStyle = k; g.fill();
  d.dot(px(list.length - 1), py(list.at(-1)), 12, "#fff"); d.text(label, x, y + h + 50, 32, C.mut); d.text(`${list[0]} → ${list.at(-1)}`, x + w, y + h + 50, 32, C.fg, 700, "right");
}
/** Shares of a whole as one bar with names under it. */
function split(d, parts, x, y, w) {
  const all = parts.reduce((a, p) => a + p.count, 0), g = d.g; let at = x;
  g.save(); g.beginPath(); g.roundRect(x, y, w, 40, 12); g.clip(); for (const p of parts) { const k = w * p.count / all; g.fillStyle = p.color ?? C.acc; g.fillRect(at, y, k - 4, 40); at += k; } g.restore();
  parts.slice(0, 5).forEach((p, i) => { const cy = y + 84 + i * 44; d.dot(x + 9, cy - 2, 9, p.color ?? C.acc); d.text(fit(d, p.name, 34, 500, w - 90), x + 30, cy, 34, C.fg); d.text(p.count, x + w, cy, 34, C.mut, 700, "right"); });
}
/** A section of the site in brief. Call draw() after `refresh()` or after the view has changed. */
export const sectionDisplay = id => new Display(W, H, d => {
  const g = d.g, s = live.data[id], hot = d.region("open", 0, 0, W, H, () => {}, { sound: "beep" });
  d.rect(70, 66, 12, 72, 6, C.acc); d.text(sections[id][0], 108, 106, 78, C.fg, 800, "left", 1000);
  g.fillStyle = C.line; g.fillRect(70, 176, W - 140, 3);
  d.rect(W - 440, 62, 370, 80, 40, hot ? C.acc : "rgba(146,112,255,.16)", hot ? "#fff" : C.acc); d.text("Press to open", W - 255, 105, 40, hot ? "#0b0a18" : C.fg, 700, "center");
  if (!s) return d.text("Loading…", W / 2, 560, 60, C.mut, 600, "center");
  if (s.failed) return d.text("No signal from the site", W / 2, 560, 60, C.warn, 600, "center");

  // numbers on the left, rows on the right; a page without numbers gives rows the whole width
  const left = s.nums.length ? 470 : 0, x = 70 + left, w = W - 140 - left, extra = s.spark || s.split?.length;
  const step = extra ? 178 : 300; s.nums.forEach(([value, label, t], i) => {
    const y = (extra ? 268 : 330) + i * step, size = extra ? 128 : 190;
    d.text(value, 70, y, size, tone(t), 800, "left", 420); d.text(label, 74, y + size * .66, extra ? 38 : 44, C.mut, 500, "left", 420);
  });
  if (s.spark) sparkline(d, s.spark, s.sparkLabel, 76, 660, 384, 180);
  if (s.split?.length) split(d, s.split, 74, 640, 400);
  if (s.more) d.text(s.more, 74, 900, 38, C.cyan, 600, "left", 420);
  const rows = s.rows.slice(0, 5), h = 128, gap = 18;
  if (rows.length) rows.forEach((r, i) => row(d, r, x, 222 + i * (h + gap), w, h));
  else d.text(s.empty ?? "Nothing here yet", x + w / 2, 560, 54, C.mut, 600, "center", w - 40);
}, id);

// ---- signs, door panels, the map ----
export const signDisplay = (s, col, size = 92, w = 1000, h = 170) => new Display(w, h, d => { d.g.fillStyle = "#0b0a18"; d.g.fillRect(0, 0, w, h); d.text(s, w / 2, h / 2 + 6, size, col, 800, "center", w - 40); });
const DOOR = { open: ["OPEN", C.ok], ready: ["READY", C.cyan], unlocking: ["UNLOCKING", C.warn], locked: ["LOCKED", "#b8404e"], denied: ["NO ACCESS", "#ff4058"] };
export function doorDisplay(name) {
  const d = new Display(500, 640, d => {
    const [s, col] = DOOR[d.state ?? "ready"], g = d.g, loud = d.state === "denied"; if (loud) { g.fillStyle = "#5a0a18"; g.fillRect(0, 0, 500, 640); }
    g.strokeStyle = col; g.lineWidth = 14; g.strokeRect(14, 14, 472, 612); d.text(name, 250, 78, 48, C.fg, 700, "center", 430);
    if (d.state === "locked" || loud) padlock(d, 250, 285, 1.9, loud ? "#ffd9de" : col); else { g.strokeStyle = col; g.lineWidth = 20; g.beginPath(); g.arc(250, 285, 105, 0, 7); g.stroke(); g.beginPath(); const o = d.state === "open" ? 60 : 14; g.moveTo(250 - o, 225); g.lineTo(250 - o, 345); g.moveTo(250 + o, 225); g.lineTo(250 + o, 345); g.stroke(); }
    d.text(s, 250, 505, 66, loud ? "#fff" : col, 800, "center", 440); d.text(loud ? "Your role is not enough" : { locked: "Restricted", unlocking: "Stand back", open: "Come in" }[d.state] ?? "Press the door", 250, 575, 32, loud ? "#ffc4cc" : C.mut, 500, "center", 430);
  });
  d.set = s => { if (s !== d.state) { d.state = s; d.draw(); } }; return d;
}
/** Plan of the ship. `where()` tells the current compartment, `walk(room)` sends the visitor there. */
export function mapDisplay(where, walk) {
  const box = { lfg: [520, 190, 360, 170], crew: [120, 390, 350, 150], armory: [930, 390, 350, 150], reception: [120, 570, 350, 150], comms: [930, 570, 350, 150], deck: [430, 770, 380, 170], engine: [930, 770, 350, 170] };
  return new Display(PW, 1000, d => {
    d.text("Ship plan", 60, 84, 58, C.fg, 800); d.text("Press a compartment to walk there", PW - 60, 88, 34, C.mut, 500, "right"); d.g.fillStyle = C.line; d.g.fillRect(60, 150, PW - 120, 3); const g = d.g; g.strokeStyle = C.off; g.lineWidth = 46; g.lineCap = "butt"; g.beginPath(); g.moveTo(700, 770); g.lineTo(700, 360); g.moveTo(470, 465); g.lineTo(930, 465); g.moveTo(470, 645); g.lineTo(930, 645); g.moveTo(810, 855); g.lineTo(930, 855); g.stroke();
    const at = where(); for (const [id, [x, y, w, h]] of Object.entries(box)) { const open = canEnter(id), here = at === id, hot = !here && d.region(id, x, y, w, h, () => walk(id)); d.rect(x, y, w, h, 18, hot ? C.hover : "#171236", here ? C.cyan : open ? C.acc : C.bad, here ? 8 : 4); d.text(rooms[id].name, x + w / 2, y + h / 2 - (here || !open ? 18 : -3), 38, C.fg, 700, "center", w - 30); if (here || !open) d.text(here ? "You are here" : "No access", x + w / 2, y + h / 2 + 34, 28, here ? C.cyan : C.bad, 600, "center"); }
    if (at === "corridor") { d.dot(700, 700, 22, C.cyan); d.text("You are here", 735, 703, 28, C.cyan, 600); }
  });
}
/** The board above the reception desk: open tickets, or a greeting for those who do not see them. */
export const counterDisplay = () => new Display(700, 420, d => {
  const open = canSee("tickets") ? live.data.tickets?.nums[0]?.[0] : null;
  if (open == null) { d.text("Welcome", 350, 215, 130, C.cyan, 800, "center"); return; }
  d.text("Open tickets", 350, 95, 52, C.mut, 700, "center"); d.text(String(open), 350, 255, 210, C.cyan, 800, "center");
});
