// Heavy compartment doors: bolts withdraw one after another, steam, two thick leaves part. Timed to door_open.ogg and door_close.ogg.
import * as THREE from "three";
import { DW, DH } from "./kit.js";
import { doorDisplay } from "./screens.js";
import { play } from "./audio.js";

const OPEN = 4.6, CLOSE = 3.8, BOLTS = [.25, .43, .61, .79], LEAF = 1.1, TRAVEL = 1.13;
const clamp = x => Math.min(1, Math.max(0, x)), glide = x => (1 - Math.cos(Math.PI * clamp(x))) / 2, unglide = y => Math.acos(1 - 2 * clamp(y)) / Math.PI;
const LIGHT = { ready: [0x33d0ff, 1.25], unlocking: [0xffb020, 2], open: [0x2bd69a, 1.4], locked: [0xf01030, .8], denied: [0xff0a24, 2.6] };

/** Soft puffs shared by all doors; they stay in the scene, so opening a door compiles nothing. */
export function makeSteam(scene, count = 44) {
  const c = Object.assign(document.createElement("canvas"), { width: 64, height: 64 }), g = c.getContext("2d"), k = g.createRadialGradient(32, 32, 0, 32, 32, 32);
  k.addColorStop(0, "rgba(255,255,255,.55)"); k.addColorStop(.5, "rgba(255,255,255,.18)"); k.addColorStop(1, "rgba(255,255,255,0)"); g.fillStyle = k; g.fillRect(0, 0, 64, 64);
  const map = new THREE.CanvasTexture(c);
  const puffs = Array.from({ length: count }, () => {
    const s = new THREE.Sprite(new THREE.SpriteMaterial({ map, color: 0xbfb4ff, transparent: true, opacity: 0, depthWrite: false, fog: false })); s.isPoints = true; s.scale.setScalar(.001); scene.add(s);
    return { s, life: 0, max: 1, v: new THREE.Vector3(), size: 1 };
  });
  let next = 0;
  return {
    puff(p, v, size, max) { const q = puffs[next++ % count]; q.s.position.copy(p); q.v.copy(v); q.size = size; q.life = q.max = max; q.s.material.rotation = Math.random() * 6; },
    update(dt) { for (const q of puffs) if (q.life > 0) { q.life -= dt; const a = clamp(1 - q.life / q.max); q.s.position.addScaledVector(q.v, dt); q.v.multiplyScalar(Math.exp(-dt * 1.7)); q.s.scale.setScalar(q.size * (.35 + a)); q.s.material.opacity = Math.max(0, .5 * (1 - a) * Math.min(1, a * 9)); } }
  };
}

/** Door frame of reference: origin on the floor, the corridor on +z, the compartment on -z. `front` is where the outer wall's face is. */
export function makeDoor(kit, steam, parent, x, z, ry, name, front = 0, narrow = false) {
  const { box, strip, group, frame, face, worldUv, add } = kit, root = group(parent, x, 0, z, ry); root.userData.keep = true;
  const M = { ...kit.M, door: kit.doorSteel, trim: kit.doorTrim };
  const light = new THREE.MeshBasicMaterial({ fog: false }), display = doorDisplay(name), still = group(root);
  const lamp = (p, w, h, d, x, y, z) => add(p, new THREE.BoxGeometry(w, h, d), light, x, y, z, false);
  // both sides: outer frame, thin light, control panel
  const sides = [group(root, 0, 0, front), group(root, 0, 0, -.5, Math.PI)];
  sides.forEach(s => {
    frame(s, 0, .06, DW, DH, .17, .16, M.trim, -.02); frame(s, 0, .06, DW, DH, .022, .03, light, .15);
    const a = group(s, narrow && s === sides[0] ? 1.49 : 1.62, 1.45, 0); if (narrow && s === sides[0]) a.scale.set(.6, .6, 1);
    box(a, .56, .74, .1, M.dark, 0, 0, .06, .04); box(a, .1, .9, .06, M.trim, 0, -.9, .05); face(a, display, .44, .563, 0, 0, .115, 1.25);
  });
  frame(still, 0, .06, DW, DH, .12, front + .08, M.dark, -.08); frame(still, 0, .06, DW, DH, .12, .08, M.dark, -.5);
  box(still, DW, .05, front + .5, M.trim, 0, .035, (front - .5) / 2);
  const leaves = [-1, 1].map(s => {
    const l = group(root, s * LEAF / 2, 0, -.25); l.userData.keep = true; const body = group(l);
    box(body, LEAF, 2.72, .28, M.door, 0, 1.38, 0, .025);
    for (const f of [-1, 1]) {
      const F = f * .14;
      box(body, .84, .56, .05, M.trim, s * .04, .5, F, .04); box(body, .84, .5, .05, M.trim, s * .04, 2.34, F, .04);
      for (let i = 0; i < 4; i++) box(body, .62, .035, .03, M.dark, s * .04, .34 + i * .105, F + f * .035);
      box(body, .3, .92, .06, M.wall, s * .36, 1.42, F, .03); lamp(body, .045, .78, .02, s * .36, 1.42, F + f * .04);
      for (const y of [.86, 1.98]) box(body, LEAF - .03, .07, .04, M.dark, 0, y, F);
      for (const cx of [-.36, .36]) for (const y of [.28, .72, 2.14, 2.54]) { const b = add(body, new THREE.CylinderGeometry(.02, .02, .02, 8), M.dark, s * .04 + cx, y, F + f * .03); b.rotation.x = Math.PI / 2; }
      for (const y of [1.0, 1.22, 1.62, 1.84]) box(body, .3, .1, .07, M.dark, -s * (LEAF / 2 - .16), y, F, .02);
    }
    kit.bake(body); return l;
  });
  // bolts lie across the seam and withdraw into the left leaf; the hand wheel turns meanwhile
  const steel = kit.std(0xb9bfd6, .25, .95), small = [], bolts = [], wheels = [];
  for (const f of [-1, 1]) {
    [1.0, 1.22, 1.62, 1.84].forEach((y, i) => { const b = add(leaves[0], new THREE.CylinderGeometry(.03, .03, .44, 14), steel, LEAF / 2, y, f * .185); b.rotation.z = Math.PI / 2; bolts.push({ b, i }); small.push(b); });
    const w = group(leaves[0], LEAF / 2 - .02, 1.42, f * .2); add(w, new THREE.TorusGeometry(.1, .018, 10, 32), steel); for (let i = 0; i < 3; i++) { const r = add(w, new THREE.CylinderGeometry(.011, .011, .19, 8), steel); r.rotation.z = i * Math.PI / 3; } wheels.push(w); small.push(w);
  }
  kit.bake(still); sides.forEach(s => kit.bake(s));

  const at = root.localToWorld(new THREE.Vector3(0, 1.4, -.25)), color = new THREE.Color();
  const door = {
    root, name, at, open: 0, phase: null, t: 0, denied: 0, allowed: true, slam: null, display, local: (x, y, z) => root.localToWorld(new THREE.Vector3(x, y, z)),
    get passable() { return this.open > .62; }, get shut() { return !this.phase && this.open === 0; },
    unlock() { if (this.phase === "opening" || this.open === 1 && !this.phase) return; this.t = this.open > 0 ? 1.15 + 2.05 * unglide(this.open) : 0; if (!this.t) play("door_open", { at, gain: 1.1, echo: .5, near: 3 }); this.phase = "opening"; },
    close() { if (this.phase === "closing" || !this.phase && this.open === 0) return; this.t = 1.6 * unglide(1 - this.open); this.phase = "closing"; play("door_close", { at, gain: 1, echo: .5, near: 3 }); },
    /** The door itself never moves when it refuses: only its lights and panel answer. */
    deny() { this.denied = 3.2; play("deny", { at, gain: .8, near: 3 }); },
    /** Small parts are drawn only when somebody is near enough to see them. */
    near(p) { const on = at.distanceToSquared(p) < 90; if (small[0].visible !== on) for (const o of small) o.visible = on; },
    update(dt, clock) {
      if (this.phase === "opening") {
        const was = this.t, t = this.t += dt; this.open = glide((t - 1.15) / 2.05);
        bolts.forEach(({ b, i }) => { b.position.x = LEAF / 2 - .23 * clamp((t - BOLTS[i]) / .09); }); wheels.forEach(w => { w.rotation.z = 2.6 * glide(t / .95); });
        if (was < .95 && t >= .95 || t > .95 && t < 1.75 && Math.random() < dt * 16) for (const s of [-1, 1]) for (const f of [1, -1]) {
          const y = t < 1 ? .2 : .1 + Math.random() * 2.4; steam.puff(this.local(s * (t < 1 ? .04 : 1.02), y, f > 0 ? front + .06 : -.56), new THREE.Vector3(s * -.35, .25 + Math.random() * .3, f * 1.1).applyAxisAngle(THREE.Object3D.DEFAULT_UP, ry), .7 + Math.random() * .5, 1.2 + Math.random() * .7);
        }
        if (was < 3.15 && t >= 3.15) this.slam?.(1); if (t >= OPEN) this.phase = null;
      } else if (this.phase === "closing") {
        const was = this.t, t = this.t += dt; this.open = 1 - glide(t / 1.6);
        bolts.forEach(({ b, i }) => { b.position.x = LEAF / 2 - .23 * (1 - clamp((t - 1.9 - (i >> 1) * .15) / .09)); }); wheels.forEach(w => { w.rotation.z = 2.6 * (1 - glide((t - 1.7) / .8)); });
        if (was < 1.6 && t >= 1.6) this.slam?.(1.2); if (t >= CLOSE) { this.phase = null; this.open = 0; }
      }
      leaves.forEach((l, i) => { l.position.x = (i ? 1 : -1) * (LEAF / 2 + this.open * TRAVEL); });
      this.denied = Math.max(0, this.denied - dt);
      const state = this.denied > 0 ? "denied" : !this.allowed ? "locked" : this.phase === "opening" && this.open < .05 ? "unlocking" : this.open > 0 ? "open" : "ready"; display.set(state);
      const [c, k] = LIGHT[state]; light.color.lerp(color.set(c).multiplyScalar(state === "denied" ? k * (.62 + .38 * Math.cos(clock * 3.2)) : k), 1 - Math.exp(-dt * 12));
    }
  };
  door.update(1, 0); return door;
}
