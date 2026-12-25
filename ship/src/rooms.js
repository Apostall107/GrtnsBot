// The six compartments behind doors. All share one shell; every theme adds its own furniture, colours and light.
import * as THREE from "three";
import { HT, DW, DH } from "./kit.js";
import { inkMaterial, row } from "./palette.js";
import { counterDisplay } from "./screens.js";

const FAR = -9.5, HALF = 4;
const v3 = (x, y, z) => new THREE.Vector3(x, y, z);
const light = (color, intensity, x, y, z, distance = 9) => ({ color, intensity, x, y, z, distance });
const UV = "varying vec2 u;void main(){u=uv;gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);}";

const themes = {
  lfg: { accent: 0x33d0ff, line: 0x2f7dff, css: "#7fe3ff", window: [.55, 5, 2.7],
    lights: [light(0x6fb4ff, 40, -2.4, 3.3, -3), light(0xb8e6ff, 44, 1.9, 3.4, -3.4), light(0x55d0ff, 22, 0, 1.6, -8.6), light(0x8f9cff, 24, 0, 1.9, -4.6)], spot: { color: 0xc4ecff, intensity: 60, from: v3(1.2, 3.9, -1.6), to: v3(2.3, .6, -4) } },
  reception: { accent: 0xffa53a, line: 0xff7a3c, css: "#ffce8a", window: [.85, 3.6, 2.4],
    lights: [light(0xffc080, 38, -2.4, 3.2, -3), light(0xffc890, 36, 2.1, 3.1, -3), light(0xffa060, 30, 0, 3, -8.2), light(0xffdcb0, 34, 0, 3.2, -5.4)], spot: { color: 0xffdcae, intensity: 55, from: v3(0, 3.9, -2.4), to: v3(2.4, .8, -4) } },
  comms: { accent: 0x4a8dff, line: 0x33d0ff, css: "#9cc4ff", window: [.85, 3.6, 2.4],
    lights: [light(0x6a9cff, 46, -2.6, 3, -2.8), light(0x6a9cff, 46, 2.6, 3, -2.8), light(0x5cd2ff, 40, 0, 2.7, -6.8), light(0x8a96ff, 40, 0, 3.2, -4.4)], spot: { color: 0x9cc4ff, intensity: 45, from: v3(0, 3.9, -2.2), to: v3(0, 0, -6) } },
  crew: { accent: 0xff7a5c, line: 0xff4f9a, css: "#ffb59e", window: [.85, 3.6, 2.4],
    lights: [light(0xffbe90, 38, -2.3, 2.6, -3.4), light(0xffa89a, 36, 2.4, 2.8, -3.2), light(0xffb888, 38, 0, 2.8, -5.8), light(0xff86a8, 28, 0, 2.8, -8.4)], spot: { color: 0xffc8a0, intensity: 40, from: v3(.6, 3.9, -2.2), to: v3(-1.6, 0, -5) } },
  armory: { accent: 0xff8a2c, line: 0xdfe8ff, css: "#ffbe8a", window: [.85, 3.6, 2.4],
    lights: [light(0xe4ebff, 40, -2.4, 3.3, -3), light(0xeef2ff, 38, 2, 3.3, -3), light(0xffb070, 30, 0, 2.6, -8.3), light(0xdde6ff, 42, 0, 3.2, -5.4)], spot: { color: 0xffffff, intensity: 60, from: v3(-1, 3.9, -2), to: v3(2.6, 1, -4) } },
  engine: { accent: 0xff3fc0, line: 0xb04cff, css: "#ff9ae0", window: null,
    lights: [light(0xc07cff, 40, -2.5, 3, -3), light(0xc07cff, 40, 2.5, 3, -3), light(0xff70c8, 64, 0, 1.9, -9.1, 12), light(0xff9a88, 34, 0, 3.1, -5.2)], spot: { color: 0xffb0e4, intensity: 40, from: v3(.4, 3.9, -2.2), to: v3(-1.2, .4, -5.4) } }
};

export function buildRoom(kit, sky, id, title, displays) {
  const { M, metal, std, glow, worldUv, add, box, strip, face, group, frame, wallWithHoles, sign, panelWall, shinyFloor, board, bake, rnd } = kit;
  const T = themes[id], { accent, line } = T, g = new THREE.Group(), ticks = [], props = [];
  const keep = o => { o.userData.keep = true; return o; };
  const ghost = o => { keep(o); o.isPoints = true; o.castShadow = o.receiveShadow = false; return o; };   // left out of the ambient-shadow pass
  const cyl = (p, r1, r2, h, m, x, y, z, n = 28, shadow = true) => add(p, worldUv(new THREE.CylinderGeometry(r1, r2, h, n)), m, x, y, z, shadow);
  const disc = (p, r, h, c, k, x, y, z) => add(p, new THREE.CylinderGeometry(r, r, h, 28), glow(c, k), x, y, z, false);
  const torus = (p, r, t, m, x, y, z, flat = true, shadow = true) => { const o = add(p, worldUv(new THREE.TorusGeometry(r, t, 12, 48)), m, x, y, z, shadow); if (flat) o.rotation.x = Math.PI / 2; return o; };
  const pipe = (p, points, r, m) => add(p, worldUv(new THREE.TubeGeometry(new THREE.CatmullRomCurve3(points.map(a => v3(...a)), false, "catmullrom", .12), points.length * 10, r, 12)), m);
  const steel = std(0x9aa3b8, .32, .9), brass = std(0xd09a4a, .28, .95), rubber = std(0x0a0b12, .85, .1);
  const prop = (mesh, tip, use) => { mesh.traverse(o => { o.userData.keep = true; }); props.push({ mesh, tip, use }); return mesh; };
  const at = o => { const p = v3(0, 0, 0); o.getWorldPosition(p); return p; };

  // ---- shell ----
  wallWithHoles(g, HALF + .3, [[0, .06, DW, DH]], .1, -.5);
  const back = group(g, 0, 0, -.5, Math.PI);
  sign(back, id === "engine" ? "MAIN DECK" : "CORRIDOR", T.css, 0, 3.3, .1);
  for (const x of [-2.55, 2.55]) { box(back, .26, HT, .3, M.trim, x, HT / 2, .1); strip(back, .035, 3, .02, x, 2, .27, accent, 2); }
  for (const s of [-1, 1]) { for (const [y, h] of [[.62, 1], [2.06, 1.75], [3.42, .85]]) box(back, 1.2, h, .1, M.wall, s * 3.33, y, .04, .03); for (let k = 0; k < 5; k++) box(back, .8, .03, .03, M.dark, s * 3.33, .4 + k * .1, .1); }
  box(back, 8, .3, .3, M.trim, 0, HT - .2, .12);
  const far = group(g, 0, 0, FAR), [wy, ww, wh] = T.window ?? [.35, 3.4, 3.1];
  wallWithHoles(far, HALF + .3, [[0, wy, ww, wh]], .4, -.4);
  frame(far, 0, wy, ww, wh, .14, .2, M.trim, -.05); frame(far, 0, wy, ww, wh, .025, .03, glow(accent, 2.2), .16);
  for (const s of [-1, 1]) { const x = s * (ww / 2 + .48); box(far, .26, HT, .3, M.trim, x, HT / 2, .1); strip(far, .035, 3, .02, x, 2, .27, accent, 2); }
  box(far, 8, .3, .3, M.trim, 0, HT - .16, .1);
  if (T.window) {
    const pane = keep(sky.pane(ww, wh)); pane.position.set(0, wy + wh / 2, -.2); far.add(pane);
    if (wy > .6) { box(far, ww, .45, .3, M.trim, 0, .4, .12); strip(far, ww - .4, .03, .02, 0, .55, .29, accent, 2); for (let i = -1; i <= 1; i++) box(far, ww / 3.6, .16, .05, M.dark, i * ww / 3.2, .34, .29); }
  }
  for (const s of [-1, 1]) panelWall(g, s * HALF, s < 0 ? 0 : -10, -s * Math.PI / 2, 1.25, 6, accent, line);
  box(g, 2 * HALF + .6, .2, 9.2, M.ceil, 0, HT + .12, -5);
  for (let i = 0; i < 5; i++) box(g, 2 * HALF, .26, .3, M.trim, 0, HT - .08, -1.2 - i * 1.95);
  for (const s of [-1, 1]) {
    pipe(g, [[s * 3.55, 3.72, -.6], [s * 3.55, 3.72, -9.4]], .09, M.trim); pipe(g, [[s * 3.3, 3.8, -.6], [s * 3.3, 3.8, -9.4]], .05, M.dark);
    for (let i = 0; i < 5; i++) { const c = cyl(g, .125, .125, .07, M.dark, s * 3.55, 3.72, -1.6 - i * 1.75, 16); c.rotation.x = Math.PI / 2; }
    strip(g, .03, .01, 8.6, s * .98, .006, -5, accent, 1.6);
  }
  shinyFloor(g, 2 * HALF + .2, 9, 0, 0, -5);

  // ---- boards ----
  const [dfl, dfr, dl, dr] = displays, boards = {}, B = (d, x, z, ry) => board(g, d, 2.4, 1.5, x, 1.8, z, ry, .92, accent);
  if (dfl) boards.fl = B(dfl, -2.55, -7.1, .6);
  if (dfr) boards.fr = B(dfr, 2.55, -7.1, -.6);
  if (dl) boards.l = B(dl, -3.72, -3.6, Math.PI / 2);
  if (dr) boards.r = B(dr, 3.72, -3.6, -Math.PI / 2);
  let keys;
  if (boards.fr) {
    const b = boards.fr.g, y0 = -1.8 / .92;
    box(b, 2.4, .75, .55, M.trim, 0, y0 + .38, .05, .03); box(b, 2.1, .5, .06, M.wall, 0, y0 + .38, .33); strip(b, 2.1, .02, .02, 0, y0 + .67, .35, accent, 2);
    for (const x of [-.7, 0, .7]) box(b, .55, .3, .04, M.dark, x, y0 + .36, .365);
    const d = keep(group(b, 0, y0 + .82, .22)); d.rotation.x = .42; box(d, 2.5, .07, .62, M.door, 0, 0, 0, .03);
    keys = add(d, new THREE.BoxGeometry(.1, .035, .09), new THREE.MeshBasicMaterial({ fog: false }), 0, 0, 0, false); d.remove(keys);
    const list = new THREE.InstancedMesh(keys.geometry, keys.material, 45), m = new THREE.Matrix4(), c = new THREE.Color();
    for (let i = 0; i < 45; i++) { const r = rnd(); list.setMatrixAt(i, m.makeTranslation(-.98 + i % 15 * .14, .05, -.17 + Math.floor(i / 15) * .16)); list.setColorAt(i, c.set(r < .3 ? accent : r < .5 ? line : 0x262840).multiplyScalar(r < .5 ? 1.5 : 1)); }
    keys = list; d.add(keys); keep(keys);
  }
  const things = Object.values(boards).map((b, i) => ({ sound: "hum_panel", at: b.g.position.clone(), gain: .3, rate: .92 + i * .06 }));

  // ---- themes ----
  const dress = {
    lfg() {
      // force field over the open bay
      const field = ghost(new THREE.Mesh(new THREE.PlaneGeometry(ww, wh), inkMaterial({ color: { value: new THREE.Color(accent) }, kick: { value: 0 }, size: { value: new THREE.Vector2(ww, wh) } }, UV,
        `varying vec2 u;uniform vec3 color;uniform vec2 size;uniform float kick;float hx(vec2 p){p=abs(p);return max(dot(p,vec2(.5,.8660254)),p.x);}void main(){vec2 p=abs(u-.5)*size,m=size*.5-p;float cut=(m.x+m.y-.42)*.7071;if(cut<0.)discard;float e=exp(-min(min(m.x,m.y),cut)*11.);vec2 q=(u-.5)*size*7.,r=vec2(1.,1.7320508),h=r*.5,a=mod(q,r)-h,b=mod(q-h,r)-h;float hex=smoothstep(.44,.5,hx(dot(a,a)<dot(b,b)?a:b));
         float wave=pow(.5+.5*sin(u.y*9.-time*1.4+sin(u.x*5.+time*.6)),6.);gl_FragColor=vec4(color*(e*(.75+.25*sin(time*7.+u.x*30.))+hex*(.035+.16*wave)+kick*(.25+hex)),1.);}`,
        { transparent: true, depthWrite: false, blending: THREE.AdditiveBlending })));
      field.position.set(0, wy + wh / 2, -.12); far.add(field);
      for (const s of [-1, 1]) for (let i = 0; i < 4; i++) { box(far, .2, .3, .26, M.dark, s * (ww / 2 + .08), 1 + i * .58, .16); strip(far, .05, .16, .02, s * (ww / 2 + .04), 1 + i * .58, .3, accent, 3); }
      // the fighter in its cradle
      const paint = std(0x5a6484, .38, .75), mark = std(0x1f5fae, .4, .6), glass = std(0x06131f, .06, .9);
      const fs = new THREE.Shape(); fs.moveTo(0, 0); fs.lineTo(.4, .46); fs.lineTo(.66, .46); fs.lineTo(.6, 0); const finShape = worldUv(new THREE.ExtrudeGeometry(fs, { depth: .03, bevelEnabled: true, bevelSize: .008, bevelThickness: .008, bevelSegments: 1 }));
      const fighter = f => {
      const hull = add(f, worldUv(new THREE.LatheGeometry([[.001, -1.85], [.05, -1.8], [.13, -1.45], [.24, -.8], [.33, -.1], [.36, .5], [.31, 1.05], [.24, 1.3], [.001, 1.3]].map(p => new THREE.Vector2(...p)), 28)), paint);
      hull.rotation.x = Math.PI / 2; hull.scale.set(1.1, 1, .8);
      const canopy = add(f, new THREE.SphereGeometry(.22, 28, 18), glass, 0, .2, -.45); canopy.scale.set(.9, .85, 2.1); box(f, .05, .05, 1, paint, 0, .385, -.32);
      const wing = new THREE.Shape(); for (const [i, p] of [[0, 0], [.95, .75], [.98, 1.12], [.3, 1.2], [0, 1.3]].entries()) i ? wing.lineTo(...p) : wing.moveTo(...p);
      const wg = worldUv(new THREE.ExtrudeGeometry(wing, { depth: .05, bevelEnabled: true, bevelSize: .02, bevelThickness: .02, bevelSegments: 2 }));
      for (const s of [-1, 1]) {
        const w = add(f, s > 0 ? wg : wg.clone().applyMatrix4(new THREE.Matrix4().makeScale(1, 1, 1)), paint, s * .22, -.03, -.35); w.rotation.set(Math.PI / 2, 0, 0); if (s < 0) { w.rotation.set(-Math.PI / 2, 0, Math.PI); w.position.y = -.08; }
        box(f, .34, .02, .5, mark, s * .78, .012, .55); strip(f, .5, .012, .025, s * .78, .02, .28, accent, 2.4);
        const e = cyl(f, .15, .17, 1.05, M.trim, s * .42, .02, .75); e.rotation.x = Math.PI / 2; const n = cyl(f, .17, .13, .2, steel, s * .42, .02, 1.36); n.rotation.x = Math.PI / 2;
        const j = disc(f, .115, .02, accent, 1.7, s * .42, .02, 1.45); j.rotation.x = Math.PI / 2;
        const gun = cyl(f, .022, .028, .9, steel, s * .98, -.04, .12, 12); gun.rotation.x = Math.PI / 2;
        const fin = add(f, finShape, paint, s * .3 + .0175, .16, .62); fin.rotation.set(0, -Math.PI / 2, -s * .32, "ZYX"); strip(f, .024, .024, .16, s * .425, .6, 1.2, 0xff5468, 2.4);
      }
      for (let k = 0; k < 3; k++) box(f, .3 - k * .04, .015, .05, M.dark, 0, .3 - k * .012, .45 + k * .16);
      };
      fighter(group(g, 2.42, 1.12, -3.75, .1));
      // a second one hangs from the crane over the bay
      const hung = group(g, 0, 3.02, -6.75); hung.scale.setScalar(.82); hung.rotation.x = .1; fighter(hung);
      for (const x of [-.75, .75]) box(g, .12, .16, 7.4, M.dark, x, HT - .24, -5.4, .02); box(g, 1.9, .16, .5, M.trim, 0, HT - .36, -6.75, .03); for (const s of [-1, 1]) for (const z of [-7.15, -6.35]) { cyl(g, .014, .014, .62, steel, s * .3, 3.46, z, 8); box(g, .1, .1, .1, M.dark, s * .3, 3.2, z, .02); } strip(g, 1.5, .03, .02, 0, HT - .36, -6.49, 0xffb033, 1.4);
      for (const z of [-4.4, -3.05]) { box(g, 1.1, .14, .24, M.dark, 2.42, .07, z, .03); for (const s of [-1, 1]) { const a = box(g, .12, .86, .16, M.trim, 2.42 + s * .3, .48, z); a.rotation.z = s * .22; box(g, .26, .08, .24, rubber, 2.42 + s * .2, .84, z); } }
      pipe(g, [[3.9, 2.3, -2.5], [3.4, 1.7, -2.5], [2.95, .7, -2.7], [2.6, 1.05, -2.95]], .045, rubber); pipe(g, [[3.9, 2.05, -2.7], [3.5, 1.2, -2.75], [3, .4, -2.8], [2.3, .9, -2.9]], .03, std(0xb8551e, .6, .2));
      // pad markings and hazard stripes
      const amber = glow(0xffb033, .75), dim = glow(0x05060c, 1);
      for (const [x, z, w, d] of [[1.42, -3.75, .05, 3.3], [3.42, -3.75, .05, 3.3], [2.42, -2.1, 2.05, .05], [2.42, -5.4, 2.05, .05]]) add(g, new THREE.BoxGeometry(w, .006, d), amber, x, .006, z, false);
      for (let i = 0; i < 26; i++) add(g, new THREE.BoxGeometry(.3, .008, .32), i % 2 ? amber : dim, -3.75 + i * .3, .008, -8.95, false);
      for (let i = 0; i < 4; i++) { const a = add(g, new THREE.ConeGeometry(.2, .3, 3), glow(accent, .9), 0, .004, -4 - i * 1.05, false); a.scale.set(1, 1, .02); a.rotation.x = -Math.PI / 2; }
      for (const [x, y, z, w, h, d] of [[-3.45, .3, -6, .8, .6, .7], [-3.5, .82, -6.05, .6, .42, .5], [-3.4, .22, -1.4, .9, .44, .6]]) { box(g, w, h, d, M.door, x, y, z, .04); box(g, w + .03, .05, d + .03, M.dark, x, y + h * .2, z); strip(g, .16, .03, .01, x, y - h * .1, z + d / 2 + .005, 0xffb033, 1.6); }
      // field control post
      const post = keep(group(g, -1.5, 0, -4.35, .35)); box(post, .3, .95, .24, M.trim, 0, .48, 0, .04); box(post, .4, .06, .34, M.dark, 0, .98, 0, .02); const cap = add(post, new THREE.CylinderGeometry(.085, .095, .05, 28), glow(accent, .9), 0, 1.03, 0, false); strip(post, .2, .015, .01, 0, .75, .125, accent, 2);
      prop(post, "Test the force field", play => { play("beep", { at: at(post), gain: .5 }); play("power", { at: at(field), gain: .35, rate: 1.3 }); field.material.uniforms.kick.value = 1; cap.position.y = 1.012; });
      ticks.push(dt => { const k = field.material.uniforms.kick; k.value *= Math.exp(-dt * 1.7); cap.position.y += (1.03 - cap.position.y) * Math.min(1, dt * 9); });
    },
    reception() {
      // counter with a wing towards the visitor
      const body = (x, z, w, d) => { box(g, w, 1, d, M.trim, x, .5, z, .04); box(g, w + .12, .07, d + .12, M.dark, x, 1.04, z, .03); box(g, w + .06, .12, d + .06, M.dark, x, .06, z, .02); };
      body(2.62, -3.35, .6, 2.3); body(2.1, -4.45, 1.3, .55);
      for (let i = 0; i < 4; i++) { box(g, .05, .66, .46, M.wall, 2.31, .55, -2.5 - i * .5, .02); strip(g, .015, .02, .4, 2.28, .26, -2.5 - i * .5, accent, 2.4); }
      for (let i = 0; i < 3; i++) { box(g, .36, .66, .05, M.wall, 1.68 + i * .4, .55, -4.165, .02); strip(g, .3, .02, .015, 1.68 + i * .4, .26, -4.135, accent, 2.4); }
      strip(g, .02, .025, 2.3, 2.27, .985, -3.35, accent, 3); strip(g, 1.3, .025, .02, 2.1, .985, -4.13, accent, 3); strip(g, .02, .025, .55, 1.43, .985, -4.45, accent, 3);
      // things on the counter: terminal, tray, bell
      const t = group(g, 2.7, 1.08, -2.6, -Math.PI / 2 + .3); box(t, .5, .34, .035, M.dark, 0, .27, 0, .015); box(t, .06, .2, .06, M.trim, 0, .06, -.02); box(t, .24, .02, .16, M.trim, 0, .01, 0); strip(t, .42, .015, .006, 0, .36, .02, accent, 2); for (let k = 0; k < 4; k++) strip(t, .16 + rnd() * .2, .012, .006, -.06, .3 - k * .045, .02, line, 1.1);
      box(g, .24, .03, .34, M.dark, 2.62, 1.09, -3.3); box(g, .2, .012, .29, std(0xcfc4b0, .9, 0), 2.62, 1.11, -3.3);
      const bell = keep(group(g, 1.78, 1.075, -4.4)); cyl(bell, .115, .13, .03, M.dark, 0, .015, 0); const dome = add(bell, new THREE.SphereGeometry(.1, 32, 16, 0, Math.PI * 2, 0, Math.PI / 2), brass, 0, .03, 0); const pin = add(bell, new THREE.CylinderGeometry(.016, .02, .045, 16), brass, 0, .145, 0);
      counter = counterDisplay(); const hang = group(g, 3.7, 2.45, -3.35, -Math.PI / 2); box(hang, 1.5, .94, .08, M.dark, 0, 0, 0, .03); face(hang, counter, 1.38, .83, 0, 0, .046, 1.15); for (const s of [-1, 1]) strip(hang, .02, .84, .02, s * .72, 0, .05, accent, 2.6); box(hang, .3, .3, .3, M.trim, 0, 0, -.16);
      let ring = 0; prop(bell, "Ring the bell", play => { play("bell", { at: at(bell), gain: .7 }); setTimeout(() => play("beep", { at: at(hang), gain: .35 }), 700); ring = 1; });
      ticks.push((dt, time) => { ring *= Math.exp(-dt * 3.5); pin.position.y = .145 - ring * .02; dome.rotation.z = Math.sin(time * 55) * ring * .07; });
      // waiting seats
      const cloth = std(0x5a4a3c, .85, .02), sofa = group(g, -3.35, 0, -3.5, Math.PI / 2);
      box(sofa, 3.5, .1, .5, M.dark, 0, .3, 0, .03); for (const x of [-1.5, 0, 1.5]) box(sofa, .12, .3, .4, M.trim, x, .15, 0); strip(sofa, 3.4, .02, .02, 0, .24, .25, accent, 2);
      for (let i = 0; i < 4; i++) { const x = -1.3 + i * .868; box(sofa, .8, .13, .56, cloth, x, .42, .02, .05); const r = box(sofa, .8, .62, .12, cloth, x, .8, -.25, .05); r.rotation.x = -.16; } for (let i = 0; i < 5; i++) box(sofa, .05, .24, .46, M.trim, -1.735 + i * .868, .5, 0, .02);
      const info = group(g, -3.72, 2.25, -3.5, Math.PI / 2); for (let i = 0; i < 3; i++) { box(info, .85, 1.05, .05, M.dark, -1.05 + i * 1.05, 0, 0, .02); poster(info, -1.05 + i * 1.05, 0, .03, i); }
      // queue posts and the line to the counter
      for (const z of [-2.6, -3.55]) { cyl(g, .14, .15, .03, M.dark, 1.45, .015, z); cyl(g, .022, .022, .92, brass, 1.45, .47, z, 14); add(g, new THREE.SphereGeometry(.04, 16, 12), brass, 1.45, .95, z); } pipe(g, [[1.45, .86, -2.6], [1.45, .68, -3.07], [1.45, .86, -3.55]], .016, std(0xb8551e, .6, .1));
      for (let i = 0; i < 9; i++) { const a = add(g, new THREE.BoxGeometry(.16, .006, .05), glow(accent, 1.2), 0, .006, 0, false); a.position.set(.2 + i * .13, .006, -2.3 - i * .2); a.rotation.y = Math.atan2(.2, .13); }
      for (const z of [-2.2, -4.15, -6.1]) lampRing(0, z, .55);
    },
    comms() {
      const leds = inkMaterial({ row: { value: row("leds") } }, UV, `varying vec2 u;uniform float row;void main(){vec2 q=u*vec2(14.,44.),c=floor(q),f=fract(q)-.5;float r=h1(c+7.3),on=step(.45,h1(c*1.7+3.1));float d=smoothstep(.34,.2,max(abs(f.x)*.8,abs(f.y)));
        float unit=step(.12,fract(u.y*11.));vec3 k=ink(row,fract(r+time*(.05+.2*h1(c+1.9))));gl_FragColor=vec4(vec3(.006,.01,.022)*(.5+unit)+k*d*on*unit*2.2,1.);}`);
      for (const s of [-1, 1]) for (const z of [-1.35, -5.62]) {
        const c = group(g, s * 3.5, 0, z, -s * Math.PI / 2); box(c, .92, 3.1, .7, M.dark, 0, 1.55, 0, .04); for (const x of [-.45, .45]) { box(c, .06, 3.1, .08, M.trim, x, 1.55, .35); strip(c, .014, 2.8, .012, x * .92, 1.6, .395, accent, 2.6); }
        for (let k = 0; k < 9; k++) box(c, .03, .02, .5, M.trim, -.475, .5 + k * .3, 0); for (let k = 0; k < 12; k++) for (const x of [-.475, .475]) box(c, .03, .1, .52, M.trim, x, .35 + k * .23, 0, .01);
        const p = keep(add(c, new THREE.PlaneGeometry(.78, 2.7), leds, 0, 1.6, .356, false)); p.renderOrder = 0; box(c, .9, .1, .74, M.trim, 0, 3.12, 0);
        pipe(c, [[-.2, 3.1, 0], [-.2, 3.6, 0], [-.2, 3.72, -.3]], .05, rubber); pipe(c, [[.15, 3.1, .05], [.15, 3.5, .05], [.15, 3.75, -.2]], .035, rubber);
        if (z < -4) things.push({ sound: "hum_servers", at: v3(s * 3.4, 1.5, z), gain: .34, rate: s < 0 ? 1 : 1.06 });
      }
      for (const s of [-1, 1]) { box(far, 1.75, .85, .12, M.dark, s * 3, 3.2, .1, .03); const p = keep(add(far, new THREE.PlaneGeometry(1.6, .7), leds.clone(), s * 3, 3.2, .165, false)); p.material.uniforms.pal = leds.uniforms.pal; p.material.uniforms.time = leds.uniforms.time; p.geometry.attributes.uv.array.set(p.geometry.attributes.uv.array.map((v, i) => i % 2 ? v * .26 + (s + 1) * .2 : v * 2)); strip(far, 1.75, .02, .02, s * 3, 3.65, .16, accent, 2.6); }
      // the globe under the ceiling
      const G = keep(group(g, 0, 3.08, -6.6)); cyl(G, .5, .34, .16, M.trim, 0, .93, 0); cyl(G, .3, .2, .16, M.dark, 0, .8, 0); torus(G, .36, .012, glow(accent, 3), 0, .77, 0, true, false);
      const additive = { transparent: true, depthWrite: false, blending: THREE.AdditiveBlending, side: THREE.DoubleSide };
      const NV = "varying vec3 p,n,e;varying vec2 u;void main(){u=uv;p=normalize(position);vec4 w=modelMatrix*vec4(position,1.);n=normalize(mat3(modelMatrix)*normal);e=normalize(cameraPosition-w.xyz);gl_Position=projectionMatrix*viewMatrix*w;}";
      const globe = ghost(new THREE.Mesh(new THREE.SphereGeometry(.46, 56, 40), inkMaterial({ row: { value: row("teal") }, kick: { value: 0 } }, NV, `varying vec3 p,n,e;varying vec2 u;uniform float row,kick;void main(){float r=pow(1.-abs(dot(n,e)),2.2),l=fbm(p*2.6+4.),coast=smoothstep(.5,.52,l),edge=smoothstep(.025,.0,abs(l-.51));
        vec2 grid=abs(fract(u*vec2(24.,12.))-.5);float lines=smoothstep(.47,.5,max(grid.x,grid.y));float scan=.75+.25*sin(gl_FragCoord.y*1.6);vec3 k=ink(row,fract(l*1.3-time*.05));gl_FragColor=vec4((k*coast*.5+vec3(.2,.7,1.)*(edge*.9+lines*.13+r*.5+kick*(edge*2.+r)))*scan,1.);}`, additive)));
      G.add(globe); const rings = [.58, .66].map((r, i) => { const o = ghost(torus(G, r, .004, glow(line, 2.2), 0, 0, 0)); o.rotation.x = Math.PI / 2 + (i ? -.35 : .25); return o; });
      const beam = ghost(new THREE.Mesh(new THREE.CylinderGeometry(.3, .44, .7, 40, 1, true), inkMaterial({}, UV, "varying vec2 u;void main(){gl_FragColor=vec4(vec3(.1,.4,.9)*u.y*.16,1.);}", additive))); beam.position.y = .42; G.add(beam);
      const spots = [0, 1, 2, 3, 4].map(i => { const o = ghost(add(globe, new THREE.SphereGeometry(.013, 10, 8), glow(0xffb033, 3), 0, 0, 0, false)); o.position.setFromSphericalCoords(.465, .7 + i * .38, i * 2.4); return o; });
      const hit = keep(new THREE.Mesh(new THREE.SphereGeometry(.6, 12, 10), new THREE.MeshBasicMaterial())); hit.visible = false; G.add(hit); let spin = .12;
      props.push({ mesh: hit, tip: "Spin the star map", use: play => { spin = 3.2; globe.material.uniforms.kick.value = 1; play("beep", { at: at(G), gain: .5 }); play("switch", { at: at(G), gain: .4 }); } });
      ticks.push((dt, time) => { spin += (.12 - spin) * Math.min(1, dt * .9); globe.rotation.y += spin * dt; globe.material.uniforms.kick.value *= Math.exp(-dt * 1.6); rings[0].rotation.y = time * .3; rings[1].rotation.y = -time * .22; spots.forEach((o, i) => o.scale.setScalar(1 + .7 * Math.max(0, Math.sin(time * 2.2 - i)))); });
      // cable channels in the floor, antenna cluster over the window
      for (const s of [-1, 1]) for (const [a, b] of [[-1.9, -4.9], [-6.1, -8.7]]) { box(g, .3, .02, a - b, M.dark, s * 1.55, .01, (a + b) / 2); strip(g, .02, .012, a - b - .1, s * 1.55, .018, (a + b) / 2, line, 1.8); }
      for (const s of [-1, 1]) { pipe(far, [[s * 2.6, 3.6, .3], [s * 1.2, 3.55, .3], [s * .5, 3.62, .28]], .03, rubber); box(far, .5, .22, .16, M.dark, s * .32, 3.62, .24, .03); strip(far, .36, .02, .01, s * .32, 3.62, .325, line, 2.4); }
    },
    crew() {
      const cloth = std(0x2c5460, .9, 0), pillow = std(0xc98a52, .9, 0), wood = std(0x6b4a33, .55, .05), leaf = std(0x3f9a5c, .6, 0), pot = std(0x9a8576, .7, .05);
      // sofa under the left screen
      const s = group(g, -3.42, 0, -3.6, Math.PI / 2); box(s, 2.7, .16, .82, M.trim, 0, .16, 0, .03); strip(s, 2.5, .02, .02, 0, .07, .4, accent, 2);
      for (let i = 0; i < 3; i++) { box(s, .86, .2, .72, cloth, -.88 + i * .88, .34, .05, .07); const b = box(s, .86, .42, .2, cloth, -.88 + i * .88, .62, -.27, .07); b.rotation.x = -.14; } for (const x of [-1.38, 1.38]) box(s, .2, .55, .82, cloth, x, .38, 0, .07);
      for (const [x, r] of [[-1.05, .3], [1, -.25]]) { const p = box(s, .38, .36, .14, pillow, x, .62, -.05, .06); p.rotation.set(-.3, 0, r); }
      // table, mugs and the lamp
      const t = group(g, -2.3, 0, -3.6); cyl(t, .46, .46, .05, wood, 0, .42, 0, 40); torus(t, .46, .02, M.trim, 0, .42, 0); cyl(t, .05, .07, .38, M.trim, 0, .2, 0); cyl(t, .26, .3, .03, M.dark, 0, .015, 0);
      for (const [x, z] of [[.22, .2], [-.1, .28]]) { cyl(t, .04, .035, .09, steel, x, .49, z, 18); torus(t, .026, .007, steel, x + .045, .49, z, false); }
      const lamp = keep(group(g, -2.4, .445, -3.75)); cyl(lamp, .09, .11, .03, M.dark, 0, .015, 0); cyl(lamp, .012, .012, .24, brass, 0, .14, 0, 10); const shadeMat = new THREE.MeshBasicMaterial({ color: 0xffa860, fog: false }), shade = add(lamp, new THREE.CylinderGeometry(.09, .16, .18, 32, 1, true), shadeMat, 0, .33, 0, false); shadeMat.side = THREE.DoubleSide; add(lamp, new THREE.SphereGeometry(.045, 16, 12), shadeMat, 0, .3, 0, false);
      const bulbs = [], bulbMat = new THREE.MeshBasicMaterial({ fog: false }); for (let i = 0; i < 11; i++) { const a = i / 10, x = -3.1 + a * 6.2; bulbs.push(v3(x, 3.5 - .32 * Math.abs(Math.sin(Math.PI * a * 3)), -7.4 - Math.sin(a * 9) * .15)); }
      pipe(g, bulbs.map(b => [b.x, b.y + .07, b.z]), .008, rubber); const row2 = keep(new THREE.InstancedMesh(new THREE.SphereGeometry(.055, 14, 10), bulbMat, 11)); bulbs.forEach((b, i) => row2.setMatrixAt(i, new THREE.Matrix4().makeTranslation(b.x, b.y, b.z))); g.add(row2);
      let on = 1, now = 1; const base = new THREE.Color(0xffa860), toggle = play => { on = 1 - on; play("switch", { at: at(lamp), gain: .6 }); };
      prop(lamp, "Switch the lights", toggle); props.push({ mesh: row2, tip: "Switch the lights", use: toggle });
      ticks.push(dt => { now += (on - now) * Math.min(1, dt * 9); shadeMat.color.copy(base).multiplyScalar(.12 + 1.9 * now); bulbMat.color.copy(base).multiplyScalar(.1 + 2.6 * now); lampLevel.value = now; });
      // plants by the window
      const plant = (x, y, z, k, n) => { cyl(g, .2 * k, .14 * k, .34 * k, pot, x, y + .17 * k, z, 24); torus(g, .2 * k, .018 * k, M.trim, x, y + .34 * k, z); for (let i = 0; i < n; i++) { const a = i * 2.4, u = .5 + rnd() * .7, l = add(g, leafShape, leaf, x, y + .33 * k, z); l.scale.set(k, k * (1 + rnd() * .5), k); l.rotation.order = "YXZ"; l.rotation.set(u * .75, a, 0); } };
      const lg = new THREE.PlaneGeometry(.16, .8, 2, 10); lg.translate(0, .4, 0); { const p = lg.attributes.position; for (let i = 0; i < p.count; i++) { const y = p.getY(i) / .8, x = p.getX(i); p.setX(i, x * Math.sin(Math.PI * Math.min(.97, y * .9 + .08)) * 1.15); p.setZ(i, y * y * .3 + Math.abs(x) * .4); } lg.computeVertexNormals(); } leaf.side = THREE.DoubleSide; const leafShape = worldUv(lg);
      plant(-1.55, .62, -9.28, .5, 9); plant(1.5, .62, -9.28, .45, 8); plant(-3.5, 0, -6.1, 1.15, 13); plant(3.5, 0, -6.1, 1.15, 13); plant(3.45, 0, -1.4, 1, 11);
      box(far, 3.6, .05, .42, wood, 0, .645, .2, .02);
      // bunk-side bench, rug, photo frames
      const rug = std(0x28404c, .95, 0), rug2 = std(0xa8734a, .95, 0); for (const [w, d, m, y] of [[2.3, 3.4, rug2, .008], [2.14, 3.24, rug, .012], [1.7, 2.8, rug2, .015], [1.62, 2.72, rug, .018]]) box(g, w, .014, d, m, 0, y, -5, .005);
      const r = group(g, 3.5, 0, -3.6, -Math.PI / 2); box(r, 2.6, .4, .6, M.trim, 0, .22, 0, .03); box(r, 2.62, .06, .64, wood, 0, .45, 0, .02); for (let i = 0; i < 4; i++) { box(r, .56, .26, .03, M.wall, -.93 + i * .62, .22, .31, .015); strip(r, .14, .015, .01, -.93 + i * .62, .28, .33, accent, 1.6); } for (let i = 0; i < 6; i++) box(r, .07 + rnd() * .04, .24 + rnd() * .06, .2, [cloth, pillow, wood, M.door][i % 4], -1.1 + i * .115, .6, -.05, .006); cyl(r, .07, .06, .16, pot, .95, .56, 0, 18);
    },
    armory() {
      const blade = std(0xaab6cc, .34, .9), grip = std(0x2a1a12, .7, .2), core = glow(accent, 2.6);
      const sword = (p, x, y, L) => { box(p, .055, L, .014, blade, x, y + L / 2 + .02, .06, .006); add(p, worldUv(new THREE.ConeGeometry(.0275, .12, 4)), blade, x, y + L + .08, .06).scale.z = .3; strip(p, .01, L * .82, .018, x, y + L * .45, .06, accent, 2); box(p, .24, .035, .04, M.trim, x, y, .06); cyl(p, .018, .018, .22, grip, x, y - .12, .06, 12); add(p, new THREE.SphereGeometry(.028, 14, 10), brass, x, y - .24, .06); };
      const spear = (p, x, y) => { cyl(p, .017, .017, 1.9, grip, x, y + .55, .06, 12); const t = add(p, worldUv(new THREE.ConeGeometry(.05, .36, 4)), blade, x, y + 1.68, .06); t.scale.z = .35; torus(p, .03, .012, core, x, y + 1.48, .06, true, false); };
      const edge = new THREE.Shape(); edge.moveTo(0, -.07); edge.quadraticCurveTo(.12, -.09, .22, -.24); edge.quadraticCurveTo(.34, 0, .22, .24); edge.quadraticCurveTo(.12, .09, 0, .07); const head = worldUv(new THREE.ExtrudeGeometry(edge, { depth: .02, bevelEnabled: true, bevelSize: .012, bevelThickness: .008, bevelSegments: 2 }));
      const axe = (p, x, y) => { cyl(p, .02, .02, 1.35, grip, x, y + .35, .06, 12); add(p, head, blade, x + .01, y + .85, .05); const k = add(p, worldUv(new THREE.ConeGeometry(.035, .2, 4)), blade, x - .1, y + .85, .06); k.rotation.z = Math.PI / 2; box(p, .07, .18, .07, M.trim, x, y + .85, .06, .012); add(p, new THREE.SphereGeometry(.022, 14, 10), core, x, y + .85, .1, false); };
      const shield = (p, x, y, r = .32) => { const o = cyl(p, r, r * 1.05, .06, M.door, x, y, .07, 6); o.rotation.x = Math.PI / 2; const e = torus(p, r, .022, steel, x, y, .1, false); e.rotation.z = Math.PI / 6; const k = cyl(p, r * .3, r * .36, .06, steel, x, y, .11, 24); k.rotation.x = Math.PI / 2; const c = disc(p, r * .16, .02, accent, 2.6, x, y, .145); c.rotation.x = Math.PI / 2; };
      const rack = (p, w, x, y = 0) => { box(p, w, 2.5, .1, M.dark, x, y + 1.65, -.03, .03); for (const s of [-1, 1]) box(p, .1, 2.6, .24, M.trim, x + s * w / 2, y + 1.65, .05); for (const h of [.42, 2.92]) { box(p, w, .1, .26, M.trim, x, y + h, .06); strip(p, w - .2, .02, .02, x, y + h + (h < 1 ? .06 : -.06), .16, accent, 3); } box(p, w - .1, .05, .1, M.trim, x, y + 1.35, .03); };
      // right wall: three bays
      const R = group(g, 3.72, 0, -3.6, -Math.PI / 2); rack(R, 1.3, -1.45); rack(R, 1.3, 0); rack(R, 1.3, 1.45); [-1.85, -1.45, -1.05].forEach((x, i) => sword(R, x, .95, 1.1 + i % 2 * .16)); spear(R, -.42, .72); spear(R, .42, .72); shield(R, 0, 2.3); axe(R, 0, .72); [1.05, 1.85].forEach(x => axe(R, x, 1.1)); sword(R, 1.45, .95, 1.3);
      // left wall beside the screen, cases by the entrance, trophy over the window
      const L = group(g, -3.72, 0, -3.6, Math.PI / 2); for (const s of [-1, 1]) { rack(L, .74, s * 2.05); sword(L, s * 2.05 - .17, .95, 1.15); spear(L, s * 2.05 + .17, .72); }
      const X = group(far, 0, 3.62, .28); for (const s of [-1, 1]) { const a = group(X, 0, 0, 0); a.rotation.z = s * 1.25; sword(a, 0, -.45, .95); } shield(X, 0, 0, .24);
      for (const s of [-1, 1]) { box(g, .9, .5, .6, M.door, s * 3.35, .25, -8.3, .04); box(g, .94, .06, .64, M.trim, s * 3.35, .4, -8.3); strip(g, .2, .03, .01, s * 3.35, .22, -7.995, accent, 2); }
      // crystal
      const P = keep(group(g, 1.62, 0, -4.4)); P.scale.setScalar(.8); cyl(P, .27, .32, .1, M.dark, 0, .05, 0, 6); cyl(P, .15, .22, .8, M.trim, 0, .48, 0, 6); cyl(P, .26, .17, .12, M.trim, 0, .93, 0, 6); torus(P, .2, .012, glow(accent, 3), 0, 1, 0, true, false); for (let i = 0; i < 3; i++) { const a = i * Math.PI * 2 / 3; const c = add(P, worldUv(new THREE.ConeGeometry(.03, .26, 4)), steel, Math.cos(a) * .2, 1.1, Math.sin(a) * .2); c.rotation.set(-Math.sin(a) * .3, 0, Math.cos(a) * .3); }
      const cm = inkMaterial({ row: { value: row("ember") }, kick: { value: 0 } }, "varying vec3 p,n,e;void main(){p=position;vec4 w=modelMatrix*vec4(position,1.);n=normalize(mat3(modelMatrix)*normal);e=normalize(cameraPosition-w.xyz);gl_Position=projectionMatrix*viewMatrix*w;}",
        "varying vec3 p,n,e;uniform float row,kick;void main(){float f=max(0.,dot(n,e)),v=fbm(p*9.);gl_FragColor=vec4(ink(row,fract(v*.8+f*.35-time*.07))*(.5+1.1*pow(f,2.)+kick*3.)+vec3(1.,.7,.4)*pow(1.-f,4.)*.6,1.);}");
      const cg = new THREE.CylinderGeometry(.075, .095, .3, 6, 1).toNonIndexed(); cg.computeVertexNormals(); const crystal = keep(group(P, 0, 1.33, 0)); add(crystal, cg, cm, 0, 0, 0, false); for (const s of [-1, 1]) { const tip = new THREE.ConeGeometry(s > 0 ? .075 : .095, .13, 6).toNonIndexed(); tip.computeVertexNormals(); const o = add(crystal, tip, cm, 0, s * .215, 0, false); if (s < 0) o.rotation.x = Math.PI; } crystal.children.forEach(keep);
      let spin = .5; prop(P, "Touch the crystal", play => { spin = 9; cm.uniforms.kick.value = 1; play("power", { at: at(P), gain: .35, rate: 1.7 }); });
      ticks.push((dt, time) => { spin += (.5 - spin) * Math.min(1, dt); crystal.rotation.y += spin * dt; crystal.position.y = 1.33 + Math.sin(time * 1.3) * .02; cm.uniforms.kick.value *= Math.exp(-dt * 1.5); });
      const white = metal(0x9aa4b8, .55, .8); for (const s of [-1, 1]) for (let i = 0; i < 6; i++) if (!(s > 0 && i > 0 && i < 4)) { box(g, .06, .62, 1.16, white, s * 3.9, 3.42, -1.25 - i * 1.5, .025); box(g, .03, .3, .8, M.dark, s * 3.865, 3.42, -1.25 - i * 1.5, .012); strip(g, .01, .02, .62, s * 3.845, 3.42, -1.25 - i * 1.5, accent, 1.6); } for (const s of [-1, 1]) for (const [y, h] of [[2.1, 1.1], [.62, .6]]) { box(back, 1, h, .05, white, s * 3.33, y, .1, .025); for (const a of [-1, 1]) for (const b of [-1, 1]) { const o = cyl(back, .025, .025, .02, steel, s * 3.33 + a * .42, y + b * (h / 2 - .08), .13, 12); o.rotation.x = Math.PI / 2; } if (h > 1) for (let i = 0; i < 3; i++) box(back, .5, .05, .02, M.dark, s * 3.33, y - .12 + i * .12, .128, .008); }
      for (const z of [-2.18, -4.13, -6.08]) { box(g, 3.2, .06, .5, white, 0, HT - .1, z, .02); strip(g, 2.9, .02, .16, 0, HT - .14, z, 0xe8eeff, 2.2); }
    },
    engine() {
      // alcove behind the far wall
      const A = group(far, 0, 0, -.4); box(A, 3.9, 4.4, .15, M.dark, 0, 2, -2.1); for (const s of [-1, 1]) { box(A, .15, 4.4, 2.2, M.wall, s * 1.85, 2, -1); for (let i = 0; i < 3; i++) strip(A, .02, 2.6, .03, s * 1.76, 1.9, -.4 - i * .6, i % 2 ? line : accent, 2); } box(A, 3.9, .15, 2.3, M.floor, 0, .02, -1); box(A, 3.9, .15, 2.3, M.ceil, 0, 3.7, -1);
      for (let i = 0; i < 7; i++) box(A, 3.4, .1, .1, M.trim, 0, .5 + i * .5, -1.98);
      const core = inkMaterial({ row: { value: row("plasma") }, kick: { value: 0 } }, "varying vec3 p,n,e;void main(){p=position;vec4 w=modelMatrix*vec4(position,1.);n=normalize(mat3(modelMatrix)*normal);e=normalize(cameraPosition-w.xyz);gl_Position=projectionMatrix*viewMatrix*w;}",
        "varying vec3 p,n,e;uniform float row,kick;void main(){float a=atan(p.z,p.x),f=max(0.,dot(n,e));vec3 q=vec3(cos(a)*1.6,p.y*1.1,sin(a)*1.6);float v=fbm(q*1.7+fbm(q*2.3)*1.5);vec3 k=ink(row,fract(v*1.5+p.y*.16-time*(.09+.0*kick)));gl_FragColor=vec4(k*(.3+1.15*f*f)*(1.+2.2*kick)+vec3(1.,.25,.75)*pow(1.-f,3.)*.5,1.);}");
      const Y = 1.86, plasma = keep(add(A, new THREE.CylinderGeometry(.5, .5, 2.4, 48, 1, true), core, 0, Y, -.95, false));
      const glass = ghost(new THREE.Mesh(new THREE.CylinderGeometry(.76, .76, 2.4, 48, 1, true), new THREE.ShaderMaterial({ transparent: true, depthWrite: false, blending: THREE.AdditiveBlending, vertexShader: "varying vec3 n,e;void main(){vec4 w=modelMatrix*vec4(position,1.);n=normalize(mat3(modelMatrix)*normal);e=normalize(cameraPosition-w.xyz);gl_Position=projectionMatrix*viewMatrix*w;}", fragmentShader: "varying vec3 n,e;void main(){float f=max(0.,dot(n,e));gl_FragColor=vec4(vec3(.75,.35,1.)*(pow(1.-f,2.5)*.75+.03)+vec3(.9)*smoothstep(.985,1.,dot(n,normalize(vec3(-.55,0.,.83))))*.35,1.);}" }))); glass.position.set(0, Y, -.95); A.add(glass);
      for (const s of [-1, 1]) { const y = Y + s * 1.24; cyl(A, 1, 1, .2, M.trim, 0, y, -.95, 48); cyl(A, .84, .84, .16, M.dark, 0, y - s * .14, -.95, 48); torus(A, .86, .02, glow(accent, 3), 0, y - s * .1, -.95, true, false); cyl(A, s > 0 ? .7 : 1.15, s > 0 ? 1.1 : .9, .34, M.door, 0, y + s * .26, -.95, 48); for (let i = 0; i < 12; i++) { const a = i * Math.PI / 6; box(A, .09, .24, .09, steel, Math.cos(a) * .98, y, -.95 + Math.sin(a) * .98); } }
      for (let i = 0; i < 6; i++) { const a = i * Math.PI / 3 + Math.PI / 6; box(A, .07, 2.4, .07, steel, Math.cos(a) * .86, Y, -.95 + Math.sin(a) * .86); }
      const bands = [-.55, 0, .55].map(y => { const o = keep(group(A, 0, Y + y, -.95)); torus(o, .81, .035, M.trim, 0, 0, 0); torus(o, .81, .012, glow(accent, 3), 0, .045, 0, true, false); return o; });
      things.push({ sound: "hum_reactor", at: v3(0, 1.8, -10.4), gain: .9, rate: 1 });
      // pipes along the walls into the alcove
      const copper = std(0x8a6048, .42, .85);
      for (const s of [-1, 1]) {
        pipe(g, [[s * 3.7, 2.95, -.7], [s * 3.7, 2.95, -8.7], [s * 3.3, 2.95, -9.15], [s * 2.35, 2.95, -9.2]], .13, copper); pipe(g, [[s * 3.72, 3.28, -.7], [s * 3.72, 3.28, -8.8], [s * 2.5, 3.28, -9.25]], .08, steel); pipe(g, [[s * 3.75, .3, -.7], [s * 3.75, .3, -8.6], [s * 3.3, .3, -9.1], [s * 2.2, .3, -9.2]], .16, M.door);
        for (let i = 0; i < 5; i++) { const z = -1.2 - i * 1.75; for (const [x, y, r] of [[3.7, 2.95, .18], [3.75, .3, .21]]) { const c = cyl(g, r, r, .09, M.dark, s * x, y, z, 20); c.rotation.x = Math.PI / 2; } }
        const w = group(g, s * 3.5, 2.95, -5.6, 0); torus(w, .17, .022, std(0xc4402c, .5, .4), 0, 0, 0, false).rotation.y = Math.PI / 2; for (let i = 0; i < 3; i++) { const b = box(w, .02, .32, .025, M.trim, 0, 0, 0); b.rotation.x = i * Math.PI / 3; }
        for (let i = 0; i < 12; i++) add(g, new THREE.BoxGeometry(.24, .008, .26), i % 2 ? glow(0xffb033, .7) : glow(0x05060c, 1), s * (1.4 + i * .22), .008, -8.75, false);
        // floor grille with light from below
        strip(g, .5, .006, 5.6, s * 1.5, .004, -5.4, accent, .5); for (let i = 0; i < 36; i++) box(g, .56, .02, .06, M.dark, s * 1.5, .012, -2.65 - i * .157, .004);
        // railing before the core
        for (const x of [1.02, 1.95]) cyl(g, .025, .03, .95, steel, s * x, .48, -8.95, 14); pipe(g, [[s * 1.02, .95, -8.95], [s * 1.95, .95, -8.95]], .024, steel); pipe(g, [[s * 1.02, .55, -8.95], [s * 1.95, .55, -8.95]], .015, steel);
      }
      // power lever
      const D = keep(group(g, -1.5, 0, -4.4, .35)); box(D, .42, .92, .36, M.trim, 0, .46, 0, .04); const topBox = box(D, .46, .08, .42, M.dark, 0, .96, 0, .02); topBox.rotation.x = .2; strip(D, .3, .02, .01, 0, .7, .185, accent, 2.5); for (let i = 0; i < 4; i++) box(D, .28, .025, .02, M.dark, 0, .5 - i * .08, .185); box(D, .05, .02, .3, glow(accent, 1.2), .0, 1.0, 0);
      const arm = keep(group(D, 0, .96, 0)); arm.rotation.x = -.55; cyl(arm, .018, .022, .34, steel, 0, .17, 0, 14); const knob = cyl(arm, .035, .035, .2, std(0xd0342c, .35, .3), 0, .35, 0, 18); knob.rotation.z = Math.PI / 2; bakeKeep(D);
      let pull = 0, want = 0, heat = 0, turn = 0;
      prop(D, "Pull the power lever", play => { play("lever", { at: at(D), gain: .7 }); play("power", { at: at(plasma), gain: .8 }); want = 1; heat = 1; });
      ticks.push(dt => { pull += (want - pull) * Math.min(1, dt * 7); if (pull > .97) want = 0; arm.rotation.x = -.55 + pull * 1.15; heat *= Math.exp(-dt * .55); core.uniforms.kick.value = heat; turn += dt * (.25 + heat * 7); bands.forEach((b, i) => { b.rotation.y = turn * (i % 2 ? -1 : 1); b.position.y = Y + (i - 1) * .55 + Math.sin(turn * 1.3 + i * 2) * .12; }); lampLevel.value = 1 + heat * 1.8; });
    }
  };
  let counter = null;               // the board with the number of open tickets (reception)
  const lampLevel = { value: 1 };   // how bright the compartment's own lamps are now; the game multiplies its pooled lights by it
  const bakeKeep = o => bake(o);
  const lampRing = (x, z, r) => { torus(g, r, .05, M.trim, x, HT - .32, z); torus(g, r, .022, glow(accent, 2.6), x, HT - .37, z, true, false); cyl(g, .02, .02, .2, M.trim, x - r, HT - .2, z, 10); cyl(g, .02, .02, .2, M.trim, x + r, HT - .2, z, 10); };
  /** Small glowing poster: planet, chevrons or bars. */
  function poster(p, x, y, z, kind) {
    if (kind === 0) { const c = disc(p, .2, .006, accent, 1.3, x, y + .12, z); c.rotation.x = Math.PI / 2; const r = torus(p, .32, .008, glow(line, 1.6), x, y + .12, z, false, false); r.scale.y = .3; r.rotation.z = .4; }
    else if (kind === 1) for (let i = 0; i < 3; i++) for (const s of [-1, 1]) { const b = strip(p, .26, .04, .006, x + s * .09, y + .28 - i * .15, z, i ? line : accent, 1.5); b.rotation.z = -s * .6; }
    else for (let i = 0; i < 5; i++) strip(p, .07, .12 + i * .09, .006, x - .22 + i * .11, y - .1 + i * .045, z, i > 2 ? accent : line, 1.3);
    strip(p, .5, .018, .006, x, y - .3, z, accent, 1.2); strip(p, .34, .012, .006, x - .08, y - .37, z, line, .9);
  }
  dress[id]();
  bake(g);
  return {
    group: g, boards, keys, props, things, counter, theme: { lights: T.lights, spot: T.spot, accent, level: lampLevel },
    update(dt, time) { for (const t of ticks) t(dt, time); },
    window: T.window ? { p: v3(0, 1.7, -7.95), look: v3(0, 1.75, -20) } : null,
    reactor: id === "engine" ? { p: v3(0, 1.75, -7.4), look: v3(0, 1.85, -10.85) } : null
  };
}
