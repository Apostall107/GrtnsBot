// Point-and-click movement, cursors, hotspots, the site's pages on the panels, and the render loop.
import * as THREE from "three";
import { EffectComposer } from "three/addons/postprocessing/EffectComposer.js";
import { RenderPass } from "three/addons/postprocessing/RenderPass.js";
import { GTAOPass } from "three/addons/postprocessing/GTAOPass.js";
import { UnrealBloomPass } from "three/addons/postprocessing/UnrealBloomPass.js";
import { OutputPass } from "three/addons/postprocessing/OutputPass.js";
import { buildShip, CORRIDOR, HALF, PAIR_A, PAIR_B, VIEW } from "./ship.js";
import { makeSky } from "./sky.js";
import { connect, refresh, setView, live, Outside, canSee, canEnter, rooms, sections } from "./data.js";
import { audio, startAudio, setSound, play, listen, ambience, shipLife } from "./audio.js";
import { cursors } from "./cursors.js";

const $ = id => document.getElementById(id);
const params = new URLSearchParams(location.search);
const calm = matchMedia("(prefers-reduced-motion: reduce)").matches;
const v = (x, y, z) => new THREE.Vector3(x, y, z), clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
const EYE = 1.7, WALK = 2.4, TURN = 1.75, STRIDE = 1.02;

let msgTimer = 0;
function say(text, bad = false) {
  clearTimeout(msgTimer);
  $("msg").textContent = text; $("msg").className = bad ? "chip bad" : "chip"; $("msg").hidden = !text;
  if (text) msgTimer = setTimeout(() => { $("msg").hidden = true; }, 5000);
}
class Absent extends Error {}

async function main() {
  try { await connect(); await refresh(rooms.deck.boards); }
  catch (e) { if (e instanceof Outside) return location.replace("/"); console.warn(e); throw new Absent("The site did not answer. Reload this page in a moment."); }
  const renderer = new THREE.WebGLRenderer({ antialias: false, powerPreference: "high-performance" });
  renderer.shadowMap.enabled = true; renderer.shadowMap.type = THREE.PCFShadowMap; renderer.shadowMap.autoUpdate = false;
  renderer.toneMapping = THREE.ACESFilmicToneMapping; renderer.toneMappingExposure = 1.15;
  document.body.prepend(renderer.domElement);
  const canvas = renderer.domElement;
  await Promise.all(["600 40px Inter", "800 40px Inter"].map(f => document.fonts.load(f)));

  const scene = new THREE.Scene(); scene.background = new THREE.Color(0x010108); scene.fog = new THREE.FogExp2(0x0d0820, .014);
  const camera = new THREE.PerspectiveCamera(45, 1, .05, 500); camera.rotation.order = "YXZ";
  const sky = makeSky(renderer);
  let here = "deck", zone = "deck";
  const ship = await buildShip(scene, sky, () => zone, room => { route(room); });

  // ================= Places =================
  // back / left / right / ahead name the place an edge of the screen (or the way ahead) leads to
  const hall = (x, y, z) => ship.corridor.localToWorld(v(x, y, z)), inRoom = (id, x, y, z) => ship.room[id].group.localToWorld(v(x, y, z));
  const places = {
    deck: { zone: "deck", p: v(0, 1.78, 6.4), look: v(0, 1.84, -5), back: "rear", left: "rear", right: "rear" },
    rear: { zone: "deck", p: v(0, 1.78, -1.6), look: v(0, 1.95, 7.9), back: "deck", left: "deck", right: "deck" },
    deckView: { zone: "deck", view: true, name: "Main deck window", p: v(0, 1.9, -2.55), look: v(0, 2.03, -30), back: "deck" }
  };
  const ahead = [-1.5, -7.4, -14.3, -20.6];                                // stops in the corridor, each looking both ways
  ahead.forEach((z, i) => {
    places["f" + i] = { zone: "corridor", p: hall(0, EYE, z), look: hall(0, 1.62, -CORRIDOR - 4), ahead: "f" + (i + 1), back: i ? "b" + i : "deck", left: "b" + i, right: "b" + i };
    places["b" + i] = { zone: "corridor", p: hall(0, EYE, z), look: hall(0, 1.62, 6), ahead: i ? "b" + (i - 1) : "deck", back: "f" + i, left: "f" + i, right: "f" + i };
  });
  delete places.f3.ahead;
  for (const [id, z, next, prev] of [["A", PAIR_A, "f2", "b1"], ["B", PAIR_B, "f3", "b2"]]) {
    places["f" + id] = { zone: "corridor", p: hall(0, EYE, z), look: hall(0, 1.62, -CORRIDOR - 4), ahead: next, back: "b" + id, left: "b" + id, right: "b" + id };
    places["b" + id] = { zone: "corridor", p: hall(0, EYE, z), look: hall(0, 1.62, 6), ahead: prev, back: "f" + id, left: "f" + id, right: "f" + id };
  }
  places.hallView = { zone: "corridor", view: true, name: "Corridor window", p: hall(HALF - 1.45, 1.78, VIEW), look: hall(30, 1.85, VIEW), back: "f0" };
  // which stop a door is entered from, and where one comes out
  const gates = { engine: ["deck", "deck"], reception: ["f1", "bA"], comms: ["f1", "bA"], crew: ["f2", "bB"], armory: ["f2", "bB"], lfg: ["f3", "b3"] };
  for (const [id, [from]] of Object.entries(gates)) {
    const r = ship.room[id], w = p => r.group.localToWorld(p.clone());
    places["at " + id] = { zone: from === "deck" ? "deck" : "corridor", name: rooms[id].name, door: id, p: ship.doors[id].local(id === "engine" ? -.15 : .2, EYE, id === "engine" ? 3 : id === "lfg" ? 2.7 : 2.45), look: ship.doors[id].local(.42, 1.5, 0), back: from };
    places[id] = { zone: id, p: inRoom(id, 0, EYE, -1.95), look: inRoom(id, 0, 1.72, -9.5), back: gates[id][1], left: id + " left", right: id + " right" };
    places[id + " left"] = { zone: id, p: inRoom(id, .7, EYE, -3.6), look: inRoom(id, -4, 1.7, -3.75), back: id, left: id + " right", right: id };
    places[id + " right"] = { zone: id, p: inRoom(id, -.7, EYE, -3.6), look: inRoom(id, 4, 1.7, -3.75), back: id, left: id, right: id + " left" };
    const far = r.window ?? r.reactor; places[id + " view"] = { zone: id, view: !!r.window, name: r.window ? `${rooms[id].name} window` : "Reactor", p: w(far.p).lerp(places[id].p, r.window ? .12 : .05), look: w(far.look), back: id };
  }
  for (const p of Object.values(places)) p.name ??= p.zone === "corridor" ? "Corridor" : rooms[p.zone].name;
  /** A place right in front of a screen: as close as the window allows. */
  const facing = (b, share) => () => { const t = Math.tan(camera.fov * Math.PI / 360), h = b.h / b.g.scale.y, w = b.w / b.g.scale.x, d = Math.max(h / share / 2 / t, w / .94 / 2 / t / camera.aspect); return { p: b.g.localToWorld(v(0, 0, d)), look: b.g.localToWorld(v(0, 0, 0)) }; };
  const base = {}; for (const id of Object.keys(gates)) rooms[id].boards.forEach((s, i) => { if (s) base[s] = id + ["", "", " left", " right"][i]; });
  rooms.deck.boards.forEach((s, i) => { base[s] = i < 2 ? "deck" : "rear"; });
  for (const [s, b] of Object.entries(ship.boards)) places["screen " + s] = { zone: b.zone, name: sections[s][0], section: s, screen: b.screen, spot: facing(b, .9), back: base[s] };
  places.map = { zone: "corridor", name: "Ship plan", screen: ship.map.screen, spot: facing(ship.map, .84), back: "f0" };

  // ================= Hotspots =================
  const blocker = (parent, w, h, x, y, z, ry = 0) => { const o = new THREE.Mesh(new THREE.PlaneGeometry(w, h), new THREE.MeshBasicMaterial({ side: THREE.DoubleSide })); o.position.set(x, y, z); o.rotation.y = ry; o.visible = false; parent.add(o); return o; };
  const spots = [];
  const hot = (at, mesh, cursor, tip, act) => spots.push({ at: [].concat(at), mesh, cursor, tip, act });
  const enter = id => () => go(canEnter(id) ? id : "at " + id);
  const doorSpot = (at, id) => { const mesh = blocker(ship.doors[id].root, 2.2, 2.7, 0, 1.4, .08); hot(at, mesh, () => canEnter(id) ? "forward" : "lock", () => canEnter(id) ? rooms[id].name : `${rooms[id].name}: no access`, enter(id)); hot("at " + id, mesh, () => canEnter(id) ? "forward" : "lock", () => canEnter(id) ? "Go in" : "No access", () => canEnter(id) ? go(id) : refuse(id)); };
  doorSpot("deck", "engine"); doorSpot(["f1", "b2", "fA", "bA"], "reception"); doorSpot(["f1", "b2", "fA", "bA"], "comms"); doorSpot(["f2", "b3", "fB", "bB"], "crew"); doorSpot(["f2", "b3", "fB", "bB"], "armory"); doorSpot("f3", "lfg");
  hot("deck", blocker(ship.deck, 2.2, 2.7, -3.15, 1.4, -4.9), "forward", "Corridor", () => go("f0"));
  hot(["b0"], blocker(ship.corridor, 3.2, 2.9, 0, 1.45, .2), "forward", "Main deck", () => go("deck"));
  hot("deck", ship.deckPane, "lens", "Look outside", () => go("deckView")); hot(["f0", "b1"], ship.viewPane, "lens", "Look outside", () => go("hallView"));
  hot(["f0", "b1"], ship.map.screen, "lens", "Ship plan", () => go("map"));
  for (const [s, b] of Object.entries(ship.boards)) hot(base[s], b.screen, () => canSee(s) ? "lens" : "lock", () => canSee(s) ? sections[s][0] : `${sections[s][0]}: no access`, () => go("screen " + s));
  for (const id of Object.keys(gates)) {
    const r = ship.room[id], at = [id, id + " left", id + " right"], far = r.window ? blocker(r.group, 3.6, 2.5, 0, 2.05, -9.35) : blocker(r.group, 3, 3, 0, 1.9, -9.2);
    hot(id, far, "lens", r.window ? "Look outside" : "Reactor", () => go(id + " view"));
    for (const q of r.props) hot([...at, id + " view"], q.mesh, "hand", q.tip, () => q.use(play));
    if (r.keys) hot([id, id + " right"], r.keys, "hand", null, hit => press(r.keys, hit.instanceId));
  }
  const matrix = new THREE.Matrix4();
  function press(keys, i) { if (i === undefined) return play("key"); keys.getMatrixAt(i, matrix); const y = matrix.elements[13]; if (keys.userData.down === i) return; keys.userData.down = i; matrix.elements[13] = y - .018; keys.setMatrixAt(i, matrix); keys.instanceMatrix.needsUpdate = true; play("key", { gain: .7 }); setTimeout(() => { keys.getMatrixAt(i, matrix); matrix.elements[13] = y; keys.setMatrixAt(i, matrix); keys.instanceMatrix.needsUpdate = true; keys.userData.down = null; }, 130); }

  // ================= Walking =================
  const angles = (p, look) => { const d = look.clone().sub(p).normalize(); return { yaw: Math.atan2(-d.x, -d.z), pitch: Math.asin(d.y) }; };
  const stand = id => { const s = places[id].spot?.() ?? places[id]; return { p: s.p.clone(), ...angles(s.p, s.look) }; };
  const stop = (p, look) => ({ p, ...angles(p, look) });
  const pose = stand("deck");
  let trip = null, queue = [], walked = 0, foot = 0, clock = 0, kick = 0, closing = [];

  const deckArch = () => stop(v(-3, 1.73, -3.5), hall(0, 1.6, -11)), intoDeck = () => [stop(hall(0, EYE, -.7), v(-1.6, 1.7, 7)), stop(v(-2.3, 1.75, -1.6), v(0, 1.8, 7)), stop(v(-.8, 1.78, 3), v(5, 1.8, -1))];
  /** Legs of a walk. A leg may end at a door, then the next one starts once the door is open wide enough. */
  function legs(from, to) {
    const a = places[from], b = places[to], end = stand(to), corridorIn = z => places[from].zone === "deck" && z;
    if (b.zone !== a.zone && gates[to]) {                                   // through a door into a compartment
      const d = ship.doors[to], inner = [stop(d.local(0, EYE, -.25), d.local(0, 1.7, -9)), end];
      return [{ stops: [stop(d.local(0, EYE, to === "engine" ? 1.75 : 1.3), d.local(0, 1.6, -4))], door: to }, { stops: inner, leave: to, zone: to }];
    }
    if (gates[a.zone] && b.zone !== a.zone) {                                // and out of it
      const id = a.zone, d = ship.doors[id], out = id === "engine" ? [stop(v(3.1, 1.75, -2.2), v(1, 1.8, 7)), stop(v(1.6, 1.78, 2.6), v(-5, 1.8, 1))] : [stop(d.local(0, EYE, .5), d.local(0, 1.65, 6))];
      return [{ stops: [stop(inRoom(id, 0, EYE, -2.25), d.local(0, 1.65, 2))], door: id }, { stops: [stop(d.local(0, EYE, -.25), d.local(0, 1.65, 6)), ...out, end], leave: id, zone: b.zone }];
    }
    if (a.zone === "deck" && b.zone === "corridor") return [{ stops: [deckArch(), end], zone: "corridor" }];
    if (a.zone === "corridor" && b.zone === "deck") return [{ stops: [...intoDeck(), end], zone: "deck" }];
    return [{ stops: [end] }];
  }
  function go(to) {
    if (trip || !places[to] || to === here) return;
    closePage(); ship.plan.setHover(null); say("");
    if (places[here].screen) play("beep", { gain: .22 });
    trip = { to, legs: legs(here, to), i: -1, wait: null }; nextLeg(); target = null; showCursor();
  }
  function nextLeg() {
    const leg = trip.legs[++trip.i]; if (!leg) return arrive();
    const s = [{ p: pose.p.clone(), yaw: pose.yaw, pitch: pose.pitch }, ...leg.stops];
    for (let i = 1; i < s.length; i++) s[i].yaw = s[i - 1].yaw + Math.atan2(Math.sin(s[i].yaw - s[i - 1].yaw), Math.cos(s[i].yaw - s[i - 1].yaw));
    const at = [0]; for (let i = 1; i < s.length; i++) at.push(at[i - 1] + Math.max(s[i].p.distanceTo(s[i - 1].p) / WALK, Math.abs(s[i].yaw - s[i - 1].yaw) / TURN, .22));
    Object.assign(trip, { s, at, t: 0, dur: calm ? .01 : Math.max(.75, at.at(-1) * 1.18 + .2), leg, last: pose.p.clone() });
  }
  function arrive() {
    const to = trip.to; here = to; trip = null; const q = places[to]; $("place").textContent = q.name; pointer.dirty = true;
    if (walked > STRIDE * .35) { play("step", { gain: .3 }); walked = 0; }
    if (queue.length) return go(queue.shift());
    if (q.door && !canEnter(q.door)) refuse(q.door);
    if (q.section) canSee(q.section) ? openPage(q.section) : (play("deny", { gain: .5 }), say("Your role does not open this section.", true));
  }
  function refuse(id) { ship.doors[id].deny(); say(`${rooms[id].name}: your role does not open this door.`, true); }
  const back = () => { if (!trip && places[here].back) leave(places[here].back); };
  /** Steps away; a page with unsaved changes asks first, the way the site itself does. */
  async function leave(to) {
    const w = page.open && frame.contentWindow;
    if (w && typeof w.leavePage === "function") { if (!await w.leavePage()) return; w.leaving = true; }
    go(to);
  }
  /** The shortest walk to a compartment, through every stop on the way (the ship plan uses it). */
  function route(room) {
    const goal = room; if (goal === here || trip) return;
    const ways = id => { const p = places[id]; return [p.ahead, p.back, p.left, p.right, ...Object.keys(gates).filter(g => id === gates[g][0] || g !== "engine" && g !== "lfg" && ["f", "b"].some(f => id === f + (g === "reception" || g === "comms" ? "A" : "B"))), id === "deck" && "f0"].filter(Boolean); };
    const came = { [here]: null }, line = [here];
    while (line.length && !(goal in came)) { const at = line.shift(); for (const n of ways(at)) if (!(n in came)) { came[n] = at; line.push(n); } }
    const path = []; for (let n = goal; n !== here; n = came[n]) path.unshift(n);
    if (gates[goal] && !canEnter(goal)) path[path.length - 1] = "at " + goal;
    queue = path.slice(1); go(path[0]);
  }
  function hermite(k) {
    const { s, at } = trip, T = k * at.at(-1); let i = 0; while (i < s.length - 2 && T > at[i + 1]) i++;
    const h = at[i + 1] - at[i], u = clamp((T - at[i]) / h), u2 = u * u, u3 = u2 * u;
    const f = get => {
      const m = j => { if (j === 0 || j === s.length - 1) return 0; const a = (get(s[j]) - get(s[j - 1])) / (at[j] - at[j - 1]), b = (get(s[j + 1]) - get(s[j])) / (at[j + 1] - at[j]); return a * b <= 0 ? 0 : 2 * a * b / (a + b); };
      return (2 * u3 - 3 * u2 + 1) * get(s[i]) + (u3 - 2 * u2 + u) * h * m(i) + (3 * u2 - 2 * u3) * get(s[i + 1]) + (u3 - u2) * h * m(i + 1);
    };
    pose.p.set(f(q => q.p.x), f(q => q.p.y), f(q => q.p.z)); pose.yaw = f(q => q.yaw); pose.pitch = f(q => q.pitch);
  }
  function walk(dt) {
    const { leg } = trip, door = leg.door && ship.doors[leg.door];
    trip.t += dt * (trip.fast ? 2.1 : 1); const k = clamp(trip.t / trip.dur);
    hermite(k * k * (3 - 2 * k));
    // boots meet the floor every stride, at the lowest point of the camera's bob
    walked += Math.hypot(pose.p.x - trip.last.x, pose.p.z - trip.last.z); trip.last.copy(pose.p);
    if (walked >= STRIDE) { walked -= STRIDE; play("step", { gain: zone === "deck" ? .5 : .6, echo: zone === "corridor" ? .9 : .6 }); }
    if (door && k > .35) { if (door.shut || door.phase === "closing") { showRoom(leg.door, true); door.unlock(); } }
    if (leg.zone && leg.zone !== zone && k > .3) enterZone(leg.zone);
    if (k === 1 && (!door || door.passable)) { if (leg.leave) closing.push({ id: leg.leave, in: .5 }); nextLeg(); }
  }
  // Only the deck, the corridor and the compartment next to the open door are drawn
  let shown = null;
  function showRoom(id, on) { if (on && shown && shown !== id) ship.room[shown].group.visible = false; ship.room[id].group.visible = on; if (on) { if (shown !== id) { ship.light(id); renderer.shadowMap.needsUpdate = true; } shown = id; } else if (shown === id) { shown = null; ship.light(null); } }
  const things = z => (ship.room[z]?.things.map(t => ({ ...t, at: ship.room[z].group.localToWorld(t.at.clone()) })) ?? []).concat(Object.values(ship.boards).filter(b => b.zone === z && !ship.room[z]).map((b, i) => ({ sound: "hum_panel", at: b.g.getWorldPosition(v(0, 0, 0)), gain: .3, rate: .94 + i * .05 })), z === "corridor" ? [{ sound: "hum_panel", at: ship.map.g.getWorldPosition(v(0, 0, 0)), gain: .3, rate: 1 }] : []);
  let around = [];
  function enterZone(z) { zone = z; const t = things(z); around = t.map(x => x.at); ambience(z, t); ship.plan.draw(); }

  // ================= The site's page on a screen =================
  const frame = $("page"), page = { open: false, section: null };
  function fit() {
    if (!page.open) return;
    const o = places[here].screen, { width: w, height: h } = o.geometry.parameters, c = [[-1, 1], [1, -1]].map(([x, y]) => o.localToWorld(v(x * w / 2, y * h / 2, 0)).project(camera));
    const x = (c[0].x + 1) / 2 * innerWidth, y = (1 - c[0].y) / 2 * innerHeight, W = (c[1].x - c[0].x) / 2 * innerWidth, H = (c[0].y - c[1].y) / 2 * innerHeight, k = Math.min(1, W / 1200);
    Object.assign(frame.style, { left: `${x}px`, top: `${y}px`, width: `${W / k}px`, height: `${H / k}px`, transform: `scale(${k})` });
  }
  function openPage(section) { page.open = true; $("hud").classList.add("away"); page.section = section; play("beep", { gain: .4 }); camera.updateMatrixWorld(); fit(); frame.src = `/ship/page?tab=${section}`; frame.hidden = false; }
  frame.addEventListener("load", () => {
    if (!page.open || !frame.contentWindow.location.pathname.startsWith("/ship/page")) return;
    const w = frame.contentWindow, d = w.document; let tries = 0;
    const ready = () => { if (d.querySelector(".main > *, .login") || ++tries > 80) { frame.classList.add("on"); w.focus(); } else setTimeout(ready, 50); }; ready();
    d.addEventListener("keydown", e => { if (e.key === "Escape" && !e.defaultPrevented && !d.querySelector("dialog[open], .select-pop, .menu-pop") && !/^(INPUT|TEXTAREA|SELECT)$/.test(d.activeElement?.tagName)) back(); });
    // the site's controls sound like the ship's instruments
    d.addEventListener("pointerdown", e => { const b = e.target.closest?.("button, a, input, select, label, [role=button]"); if (b) play(b.matches(".switch, [type=checkbox]") || b.querySelector?.(".switch, [type=checkbox]") ? "switch" : "key", { gain: .6 }); }, true);
    let over = null; d.addEventListener("pointerover", e => { const b = e.target.closest?.("button, a"); if (b !== over) { over = b; if (b) play("hover", { gain: .35 }); } }, true);
  });
  function closePage() {
    if (!page.open) return; const s = page.section; page.open = false; frame.classList.remove("on"); $("hud").classList.remove("away"); setTimeout(() => { if (!page.open) { frame.hidden = true; frame.src = "about:blank"; } }, 260);
    focus(); renew(rooms[places[here].zone]?.boards ?? [s]);
  }

  // ================= Pointer =================
  const pointer = { x: 0, y: 0, nx: 0, ny: 0, px: 0, py: 0, dirty: false }, ray = new THREE.Raycaster(); let target = null, lastMesh = null;
  const value = x => typeof x === "function" ? x() : x;
  function showCursor() { const c = trip ? "walk" : target?.cursor ?? "idle"; if (canvas.dataset.cursor !== c) { canvas.dataset.cursor = c; canvas.style.cursor = cursors[c]; }
    const t = $("tip"), tip = trip ? null : target?.tip; t.hidden = !tip; if (!tip) return;
    t.textContent = tip; const r = t.getBoundingClientRect(); t.style.transform = `translate(${clamp(pointer.x + 30, 8, innerWidth - r.width - 8)}px, ${clamp(pointer.y + 34, 8, innerHeight - r.height - 8)}px)`; }
  function pick() {
    pointer.dirty = false; if (trip) { target = null; return showCursor(); }
    const q = places[here], x = pointer.x / innerWidth, y = pointer.y / innerHeight, edge = (side, to, cursor) => ({ cursor, tip: null, act: () => leave(to) });
    target = null;
    if (!q.screen) { if (y > .93 && q.back) target = edge(0, q.back, "back"); else if (x < .045 && q.left) target = edge(0, q.left, "left"); else if (x > .955 && q.right) target = edge(0, q.right, "right"); }
    camera.updateMatrixWorld(); ray.setFromCamera(new THREE.Vector2(pointer.nx, pointer.ny), camera);
    if (!target && here === "map") {
      const hit = ray.intersectObject(q.screen, false)[0], at = hit && ship.plan.at(hit.uv); ship.plan.setHover(at?.r?.id ?? null);
      if (at?.r) target = { cursor: canEnter(at.r.id) ? "hand" : "lock", id: at.r.id, act: () => { play("key"); at.r.act(at); } }; else if (hit) target = { cursor: "idle" };
    } else if (!target) {
      const list = spots.filter(s => s.at.includes(here)), hit = list.length && ray.intersectObjects(list.map(s => s.mesh), true).find(h => h.object.visible || h.object.geometry.type === "PlaneGeometry" || h.object.geometry.type === "SphereGeometry");
      if (hit) { const s = list.find(s => { for (let o = hit.object; o; o = o.parent) if (o === s.mesh) return true; return false; }); target = { cursor: value(s.cursor), tip: value(s.tip), id: s, act: () => s.act(hit) }; }
      else if (q.screen && ray.intersectObject(q.screen, false).length) target = { cursor: canSee(q.section) ? "hand" : "lock", act: () => canSee(q.section) ? openPage(q.section) : play("deny", { gain: .5 }) };
    }
    if (!target) {
      if (q.screen || q.view || q.door || !q.left) target = q.back && edge(0, q.back, "back");
      else if (y > .84 && q.back) target = edge(0, q.back, "back"); else if (x < .1) target = edge(0, q.left, "left"); else if (x > .9) target = edge(0, q.right, "right");
      else if (q.ahead && x > .25 && x < .75) target = edge(0, q.ahead, "forward");
    }
    const id = target?.id ?? null; if (id !== lastMesh) { lastMesh = id; if (id) play("hover", { gain: .3 }); }
    for (const [s, b] of Object.entries(ship.boards)) if (b.zone === zone) ship.displays[s].setHover(canSee(s) && typeof id === "object" && id?.mesh === b.screen ? "open" : null);
    showCursor();
  }
  const track = e => { pointer.x = e.clientX; pointer.y = e.clientY; pointer.nx = e.clientX / innerWidth * 2 - 1; pointer.ny = 1 - e.clientY / innerHeight * 2; pointer.dirty = true; };
  canvas.addEventListener("pointermove", track);
  canvas.addEventListener("pointerdown", e => { if (e.button) return; track(e); if (trip) { trip.fast = true; return; } pick(); target?.act?.(); });
  canvas.addEventListener("contextmenu", e => { e.preventDefault(); back(); });
  addEventListener("keydown", e => { if (e.key === "Escape") back(); });
  $("sound").onclick = () => { setSound(!audio.on); $("sound").textContent = `Sound: ${audio.on ? "on" : "off"}`; };
  const redraw = () => { for (const d of Object.values(ship.displays)) d.draw(); ship.room.reception.counter.draw(); };
  /** Reads these summaries again and shows them on the screens. */
  const renew = ids => refresh(ids.filter(Boolean)).then(redraw, () => {});
  /** Doors and screens follow the rights the server gives. */
  const label = () => { for (const [id, d] of Object.entries(ship.doors)) d.allowed = canEnter(id); redraw(); ship.plan.draw(); pointer.dirty = true; };
  // ----- the profile menu: the same place the ship is boarded from on the site
  const { me } = live, menu = $("menu"), openMenu = on => { menu.hidden = !on; $("user").setAttribute("aria-expanded", on); };
  if (me.avatarUrl) $("avatar").src = me.avatarUrl; else $("avatar").remove();
  $("name").textContent = $("who").textContent = me.name;
  $("view").hidden = !me.isOwner;
  const role = () => { const { me } = live; $("role").textContent = me.viewAsMember ? "Owner · viewing as member" : me.isOwner ? "Owner" : me.isAdmin ? "Admin access" : "Member"; $("member").checked = !!me.viewAsMember; };
  role();
  $("user").onclick = () => openMenu(menu.hidden);
  addEventListener("pointerdown", e => { if (!e.target.closest("#profile")) openMenu(false); });
  addEventListener("keydown", e => { if (e.key === "Escape" && !menu.hidden) { e.stopImmediatePropagation(); openMenu(false); $("user").focus(); } }, true);
  $("exit").onclick = () => { location.href = "/"; };
  /** Asks the server about the rights again; a visitor who may no longer be in the compartment is walked out to the deck. */
  async function rights(load) {
    try { await load(); } catch (e) { if (e instanceof Outside) return location.replace("/"); role(); return say("The site did not answer. Try again in a moment.", true); }
    role(); label(); await refresh(Object.keys(sections)); label();
    if (!page.open && !trip && gates[zone] && !canEnter(zone)) go(gates[zone][1]);
  }
  $("member").onchange = async e => {
    e.target.disabled = true; play("switch");
    await rights(() => setView(e.target.checked)); e.target.disabled = false;
    say(live.me.viewAsMember ? "Doors and screens now follow the rights of an ordinary member." : "Doors and screens follow your own rights again.");
  };
  // the same switch or the server was changed on the site's page, here on a screen or in another tab
  addEventListener("storage", e => { if (e.key === "gb.viewAs" || e.key === "gb.guild") rights(connect); });

  // ================= Picture =================
  const all = on => { for (const r of Object.values(ship.room)) r.group.visible = on; };
  all(false); enterZone("deck");
  const composer = new EffectComposer(renderer, new THREE.WebGLRenderTarget(4, 4, { type: THREE.HalfFloatType, samples: 4 }));
  const ao = new GTAOPass(scene, camera, 4, 4); ao.updateGtaoMaterial({ radius: .45, distanceExponent: 1.4, thickness: 1, scale: 1.2, samples: 16 });
  const bloom = new UnrealBloomPass(new THREE.Vector2(4, 4), .42, .6, .95);
  composer.addPass(new RenderPass(scene, camera)); composer.addPass(ao); composer.addPass(bloom); composer.addPass(new OutputPass());
  const levels = [["low", .7], ["medium", 1], ["high", 1.5]]; let level = 2, auto = true;
  function resize() {
    const ratio = Math.min(devicePixelRatio, levels[level][1]); ao.enabled = level === 2;
    renderer.setPixelRatio(ratio); renderer.setSize(innerWidth, innerHeight); composer.setPixelRatio(ratio); composer.setSize(innerWidth, innerHeight); sky.resize(Math.ceil(innerWidth * ratio), Math.ceil(innerHeight * ratio));
    camera.aspect = innerWidth / innerHeight; camera.fov = Math.max(45, 2 * Math.atan(.7364 / camera.aspect) * 180 / Math.PI); camera.updateProjectionMatrix();
    if (!trip && places[here].spot) { Object.assign(pose, stand(here)); camera.position.copy(pose.p); camera.rotation.set(pose.pitch, pose.yaw, 0); camera.updateMatrixWorld(); fit(); }
    $("gfx").textContent = `Graphics: ${levels[level][0]}`; pointer.dirty = true;
  }
  addEventListener("resize", resize);
  $("gfx").onclick = () => { auto = false; level = (level + 1) % 3; resize(); };
  if (params.has("q")) { level = +params.get("q"); auto = false; }
  resize(); label();
  for (const d of Object.values(ship.doors)) d.slam = k => { if (d.at.distanceTo(pose.p) < 6) kick = k; };
  sky.onEvent((name, near) => play(name, { gain: near ? .5 : .1, echo: near ? .3 : .8 }));

  const outward = v(0, 0, -1);
  function update(dt) {
    clock += dt;
    if (trip) walk(dt);
    for (const c of [...closing]) if ((c.in -= dt) <= 0) { closing.splice(closing.indexOf(c), 1); if (!(trip?.leg.door === c.id)) ship.doors[c.id].close(); }
    for (const [id, d] of Object.entries(ship.doors)) { d.update(dt, clock); if (d.shut && shown === id && zone !== id && !(trip?.leg.door === id)) showRoom(id, false); }
    for (const [id, d] of Object.entries(ship.doors)) { d.near(pose.p); if (id !== "engine") d.root.visible = ship.corridor.visible || zone === id; }
    ship.steam.update(dt);
    if (shown) { ship.room[shown].update(dt, clock); ship.dim(shown); }
    ship.deck.visible = !ship.room[zone] || zone === "engine" && !ship.doors.engine.shut || !ship.doors.engine.shut; ship.corridor.visible = zone !== "engine" && (!ship.room[zone] || !ship.doors[zone].shut);
    if (ship.room[zone] && zone !== "engine") ship.deck.visible = false;
    // the head turns a little after the mouse, and rocks with every step
    const q = places[here], still = trip || calm || q.screen ? 0 : 1, e = 1 - Math.exp(-dt * 5);
    pointer.px += (pointer.nx * still - pointer.px) * e; pointer.py += (pointer.ny * still - pointer.py) * e; kick *= Math.exp(-dt * 7); foot += ((trip && !calm ? 1 : 0) - foot) * e;
    const phase = walked / STRIDE * Math.PI * 2, free = q.view ? 2.2 : 1;
    camera.position.copy(pose.p); camera.position.y += (Math.cos(phase) * -.018 + .004) * foot + Math.sin(clock * 55) * .005 * kick;
    camera.rotation.set(pose.pitch + pointer.py * .035 * free, pose.yaw - pointer.px * .07 * free, Math.sin(phase / 2) * .0035 * foot);
    if (q.view && !trip) outward.set(0, 0, -1).applyAxisAngle(THREE.Object3D.DEFAULT_UP, pose.yaw);
    sky.update(dt, camera, { near: !!q.view && !trip, out: outward }); camera.updateMatrixWorld();
    listen(camera.position, camera.rotation.y); shipLife(dt, around);
    bloom.strength += ((places[trip?.to ?? here].screen ? .1 : .42) - bloom.strength) * e;
    if (pointer.dirty) pick(); else if (!trip && target === null) pick();
  }
  const draw = () => { if (ship.deck.visible && !places[here].screen || trip || places[here].view || shown || ship.corridor.visible) sky.render(camera); composer.render(); };

  // reflections: the deck photographed from its middle; then every compartment is drawn once, so walking in later costs nothing
  const cube = new THREE.WebGLCubeRenderTarget(256, { type: THREE.HalfFloatType }), eye = new THREE.CubeCamera(.1, 300, cube); eye.position.set(0, 1.8, -.8);
  update(0); sky.render(camera); renderer.shadowMap.needsUpdate = true; eye.update(renderer, scene);
  scene.environment = new THREE.PMREMGenerator(renderer).fromCubemap(cube.texture).texture; scene.environmentIntensity = 1.3;
  for (const d of [...Object.values(ship.displays), ship.plan, ...Object.values(ship.doors).map(d => d.display)]) renderer.initTexture(d.texture);
  if (!params.has("manual")) { all(true); ship.light("lfg"); ship.corridor.visible = true; renderer.shadowMap.needsUpdate = true; scene.traverse(o => { if (o.isMesh) { o.userData.cull = o.frustumCulled; o.frustumCulled = false; } }); composer.render(); scene.traverse(o => { if (o.isMesh) o.frustumCulled = o.userData.cull; }); all(false); ship.light(null); renderer.shadowMap.needsUpdate = true; }
  draw();

  // slow computer: step graphics down by itself, unless the visitor chose a level
  let last = performance.now(), slow = 0, frames = 0, rest = 0;
  const loop = now => {
    const ms = now - last; last = now; update(Math.min(ms, 50) / 1000);
    if (page.open && frame.classList.contains("on") && (rest += ms) < 150) return; rest = 0;   // behind an open page the ship is drawn rarely
    draw();
    if (auto && level && !page.open && ms < 3000 && ++frames > 5) { slow = Math.max(0, slow + (ms > 30 ? ms : -ms)); if (slow > 2500) { level--; slow = 0; frames = 0; resize(); } }
  };
  $("start").disabled = false; $("start").textContent = "Enter the ship"; $("start").focus();
  $("start").onclick = async () => { $("start").disabled = true; await startAudio(); enterZone(zone); $("load").classList.add("off"); $("hud").hidden = false; last = performance.now(); if (!params.has("manual")) renderer.setAnimationLoop(loop); };
  renew(Object.keys(sections).filter(s => !rooms.deck.boards.includes(s)));   // the other compartments, while the visitor looks at the start screen
  setInterval(() => { if (!document.hidden && !page.open && !trip && rooms[zone]) renew(rooms[zone].boards); }, 60000);

  if (params.has("manual")) window.shipTest = {
    step: (s, render = true) => { for (; s > 0; s -= .03) update(Math.min(.03, s)); if (render) draw(); }, run: () => { let n = 0; while (trip && n++ < 3000) update(.03); draw(); return here; },
    go, route, jump: id => { for (const c of closing.splice(0)) ship.doors[c.id].close(); trip = null; queue = []; Object.assign(pose, stand(id)); here = id; enterZone(places[id].zone); if (shown && shown !== zone) showRoom(shown, false); if (ship.room[zone]) showRoom(zone, true); update(.03); draw(); }, sky, ship, audio, places, camera, renderer,
    get here() { return trip ? "moving" : here; }, get zone() { return zone; }, cursor: () => canvas.dataset.cursor,
    spots: () => spots.filter(s => s.at.includes(here)).map(s => { const b = new THREE.Box3().setFromObject(s.mesh), c = b.getCenter(v(0, 0, 0)).project(camera); return { tip: value(s.tip), cursor: value(s.cursor), x: (c.x + 1) / 2 * innerWidth, y: (1 - c.y) / 2 * innerHeight, front: c.z < 1 }; }),
    region: id => { const o = places[here].screen, d = ship.plan, r = d.regions.find(q => q.id === id), g = o.geometry.parameters, c = o.localToWorld(v(((r.x + r.w / 2) / d.w - .5) * g.width, (.5 - (r.y + r.h / 2) / d.h) * g.height, 0)).project(camera); return [(c.x + 1) / 2 * innerWidth, (1 - c.y) / 2 * innerHeight]; },
    calls: () => { renderer.info.autoReset = false; renderer.info.reset(); draw(); return [renderer.info.render.calls, renderer.info.programs.length]; }
  };
}
main().catch(e => { console.error(e); $("load").classList.remove("off"); $("load").textContent = e instanceof Absent ? e.message : "The ship could not start: this browser has no 3D graphics (WebGL 2). Turn on hardware acceleration or try another browser."; });
