// Sound of the ship: recorded CC0 sounds (list in README), placed in space around the listener.
import step1 from "./audio/step1.ogg"; import step2 from "./audio/step2.ogg"; import step3 from "./audio/step3.ogg"; import step4 from "./audio/step4.ogg"; import step5 from "./audio/step5.ogg"; import step6 from "./audio/step6.ogg";
import amb_deck from "./audio/amb_deck.ogg"; import amb_corridor from "./audio/amb_corridor.ogg"; import amb_engine from "./audio/amb_engine.ogg"; import amb_lfg from "./audio/amb_hangar.ogg";
import amb_crew from "./audio/amb_crew.ogg"; import amb_comms from "./audio/amb_comms.ogg"; import amb_armory from "./audio/amb_armory.ogg"; import amb_reception from "./audio/amb_reception.ogg";
import hum_panel from "./audio/hum_panel.ogg"; import hum_reactor from "./audio/hum_reactor.ogg"; import hum_servers from "./audio/hum_servers.ogg";
import door_open from "./audio/door_open.ogg"; import door_close from "./audio/door_close.ogg"; import deny from "./audio/deny.ogg";
import beep1 from "./audio/beep1.ogg"; import beep2 from "./audio/beep2.ogg"; import beep3 from "./audio/beep3.ogg"; import beep4 from "./audio/beep4.ogg"; import beep5 from "./audio/beep5.ogg"; import beep6 from "./audio/beep6.ogg";
import key1 from "./audio/key1.ogg"; import key2 from "./audio/key2.ogg"; import key3 from "./audio/key3.ogg"; import key4 from "./audio/key4.ogg";
import switch1 from "./audio/switch.ogg"; import hover from "./audio/hover.ogg"; import saved from "./audio/saved.ogg"; import lever from "./audio/lever.ogg"; import power from "./audio/power.ogg"; import bell from "./audio/bell.ogg";
import hull1 from "./audio/hull1.ogg"; import hull2 from "./audio/hull2.ogg"; import hull3 from "./audio/hull3.ogg"; import thud1 from "./audio/thud1.ogg"; import thud2 from "./audio/thud2.ogg"; import vent from "./audio/vent.ogg";
import flyby from "./audio/flyby.ogg"; import boom from "./audio/boom.ogg"; import jets from "./audio/jets.ogg";

const files = { step1, step2, step3, step4, step5, step6, amb_deck, amb_corridor, amb_engine, amb_lfg, amb_crew, amb_comms, amb_armory, amb_reception, hum_panel, hum_reactor, hum_servers, door_open, door_close, deny,
  beep1, beep2, beep3, beep4, beep5, beep6, key1, key2, key3, key4, switch: switch1, hover, saved, lever, power, bell, hull1, hull2, hull3, thud1, thud2, vent, flyby, boom, jets };
const count = { step: 6, beep: 6, key: 4, hull: 3, thud: 2 };
/** The recordings start loading with the page, so that they are ready when the visitor presses "Enter the ship". */
const loading = Object.fromEntries(Object.entries(files).map(([k, url]) => [k, fetch(url).then(r => r.ok ? r.arrayBuffer() : null).catch(() => null)]));
let ctx, master, dry, room, bank = {}, bed = null, emitters = [], lastPick = {};
export const audio = { on: true, log: [] };

/** Starts sound; browsers allow it only after a click. */
export async function startAudio() {
  try {
    ctx = new AudioContext();
    const limiter = ctx.createDynamicsCompressor(); limiter.threshold.value = -10; limiter.ratio.value = 6;
    master = ctx.createGain(); master.gain.value = audio.on ? .9 : 0; master.connect(limiter).connect(ctx.destination);
    dry = ctx.createGain(); dry.connect(master);
    // echo of a steel room
    const n = ctx.sampleRate * 1.7, ir = ctx.createBuffer(2, n, ctx.sampleRate);
    for (let ch = 0; ch < 2; ch++) { const d = ir.getChannelData(ch); let lp = 0; for (let i = 0; i < n; i++) { const t = i / n; lp += ((Math.random() * 2 - 1) - lp) * (.5 - .38 * t); d[i] = lp * Math.exp(-6 * t); } }
    room = ctx.createConvolver(); room.buffer = ir; const wet = ctx.createGain(); wet.gain.value = .22; room.connect(wet).connect(master);
    await Promise.all(Object.keys(files).map(async k => {
      const data = await loading[k]; if (data) bank[k] = await ctx.decodeAudioData(data);
    }));
  } catch (e) { console.warn("Sound is off:", e.message); ctx = null; }
}
export function setSound(on) { audio.on = on; if (ctx) master.gain.setTargetAtTime(on ? .9 : 0, ctx.currentTime, .05); }

function source(name, { at, gain = 1, rate = 1, loop = false, echo = .6, near = 1.6 } = {}) {
  const s = ctx.createBufferSource(), g = ctx.createGain(); s.buffer = bank[name]; s.loop = loop; s.playbackRate.value = rate; g.gain.value = gain; s.connect(g);
  let end = g;
  if (at) { const p = ctx.createPanner(); p.panningModel = "equalpower"; p.refDistance = near; p.rolloffFactor = 1.4; p.positionX.value = at.x; p.positionY.value = at.y; p.positionZ.value = at.z; g.connect(p); end = p; }
  end.connect(dry); if (echo) { const e = ctx.createGain(); e.gain.value = echo; end.connect(e).connect(room); }
  return { s, g };
}
/** Plays "step", "beep"… (a random take, never the same twice in a row) or one exact sound. */
export function play(kind, o = {}) {
  let name = kind; const n = count[kind];
  if (n) { let i; do i = 1 + Math.floor(Math.random() * n); while (i === lastPick[kind]); lastPick[kind] = i; name = kind + i; o = { ...o, rate: (o.rate ?? 1) * (.95 + Math.random() * .1) }; }
  audio.log.push(name); if (audio.log.length > 200) audio.log.shift();
  if (!ctx || !bank[name]) return null;
  const x = source(name, o); x.s.start(); return x;
}
export function listen(p, yaw) {
  if (!ctx) return; const l = ctx.listener, f = [-Math.sin(yaw), 0, -Math.cos(yaw)];
  if (l.positionX) { l.positionX.value = p.x; l.positionY.value = p.y; l.positionZ.value = p.z; l.forwardX.value = f[0]; l.forwardY.value = 0; l.forwardZ.value = f[2]; l.upY.value = 1; }
  else { l.setPosition(p.x, p.y, p.z); l.setOrientation(...f, 0, 1, 0); }
}
/** Cross-fades to the background of a compartment; `things` are humming devices: [{ sound, at, gain, rate }]. */
export function ambience(zone, things) {
  audio.zone = zone; if (!ctx || !bank["amb_" + zone]) return [];
  const t = ctx.currentTime, off = x => { x.g.gain.cancelScheduledValues(t); x.g.gain.setTargetAtTime(0, t, .5); x.s.stop(t + 3); };
  if (bed) off(bed); emitters.forEach(off);
  bed = source("amb_" + zone, { gain: 0, loop: true, echo: 0 }); bed.s.start(0, Math.random() * 10); bed.g.gain.setTargetAtTime(.5, t, .7);
  emitters = things.filter(o => bank[o.sound]).map(o => { const e = source(o.sound, { at: o.at, gain: 0, rate: o.rate ?? 1, loop: true, echo: .15, near: o.near ?? .9 }); e.s.start(0, Math.random() * 4); e.g.gain.setTargetAtTime(o.gain, t, .7); return e; });
  return emitters;
}
/** Rare sounds of the ship itself. */
let next = 6;
export function shipLife(dt, places) {
  if ((next -= dt) > 0) return; next = 5 + Math.random() * 9;
  const r = Math.random(), at = places.length ? places[Math.floor(Math.random() * places.length)] : null;
  if (r < .5 && at) { const n = 1 + Math.floor(Math.random() * 3); for (let i = 0; i < n; i++) setTimeout(() => play("beep", { at, gain: .16 }), i * 230); }
  else if (r < .72) play("hull", { gain: .3, rate: .85 + Math.random() * .3, echo: .3 }); else if (r < .88) play("thud", { gain: .28, echo: .3 }); else play("vent", { gain: .22, at });
}
