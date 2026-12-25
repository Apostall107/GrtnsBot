// Building blocks of the ship: materials, walls, frames, panels, floors. Used by every compartment.
import * as THREE from "three";
import { RoundedBoxGeometry } from "three/addons/geometries/RoundedBoxGeometry.js";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";
import { Reflector } from "three/addons/objects/Reflector.js";
import { RectAreaLightUniformsLib } from "three/addons/lights/RectAreaLightUniformsLib.js";
import normalUrl from "./assets/metal_nor_gl.jpg";
import armUrl from "./assets/metal_arm.jpg";
import { signDisplay } from "./screens.js";

export const VIOLET = 0x7b4dff, CYAN = 0x33d0ff, RED = 0xff3350;
export const HT = 4.1, DW = 2.2, DH = 2.65, CH = .42;   // ceiling height, door width and height, cut corners
let seed = 7;
const rnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;

export async function makeKit() {
  RectAreaLightUniformsLib.init();
  const load = async url => { const t = await new THREE.TextureLoader().loadAsync(url); t.wrapS = t.wrapT = THREE.RepeatWrapping; t.anisotropy = 8; return t; };
  const [normalMap, roughnessMap] = await Promise.all([load(normalUrl), load(armUrl)]);
  const metal = (color, metalness, roughness) => new THREE.MeshStandardMaterial({ color, metalness, roughness, normalMap, roughnessMap });
  const std = (color, roughness, metalness) => new THREE.MeshStandardMaterial({ color, roughness, metalness });
  const M = { wall: metal(0x2a2c44, .55, .75), floor: metal(0x14152a, .5, .6), door: metal(0x32304e, .65, .6), dark: std(0x0c0d17, .5, .6), trim: std(0x34364f, .3, .85), ceil: std(0x10111d, .6, .5) };
  const glows = new Map();
  const glow = (c, k = 1) => { const id = c + "/" + k; if (!glows.has(id)) glows.set(id, new THREE.MeshBasicMaterial({ color: new THREE.Color(c).multiplyScalar(k), fog: false })); return glows.get(id); };

  // ---- small building blocks ----
  /** UVs in metres, so the metal texture has one scale everywhere. */
  const worldUv = (g, s = .45) => {
    g = g.index ? g.toNonIndexed() : g;
    const p = g.attributes.position, n = g.attributes.normal, uv = new Float32Array(p.count * 2), ox = rnd() * 5, oy = rnd() * 5;
    for (let i = 0; i < p.count; i++) {
      const a = Math.abs(n.getX(i)), b = Math.abs(n.getY(i)), c = Math.abs(n.getZ(i)), x = p.getX(i), y = p.getY(i), z = p.getZ(i);
      const [u, v] = a > b && a > c ? [z, y] : b > c ? [x, z] : [x, y];
      uv[2 * i] = u * s + ox; uv[2 * i + 1] = v * s + oy;
    }
    g.setAttribute("uv", new THREE.BufferAttribute(uv, 2)); return g;
  };
  const add = (p, g, m, x = 0, y = 0, z = 0, shadow = true) => { const o = new THREE.Mesh(g, m); o.position.set(x, y, z); o.castShadow = o.receiveShadow = shadow; p.add(o); return o; };
  const box = (p, w, h, d, m, x, y, z, r = .018) => add(p, worldUv(new RoundedBoxGeometry(w, h, d, 2, Math.min(r, w / 2.01, h / 2.01, d / 2.01))), m, x, y, z);
  const strip = (p, w, h, d, x, y, z, c = VIOLET, k = 3) => add(p, new THREE.BoxGeometry(w, h, d), glow(c, k), x, y, z, false);
  const face = (p, display, w, h, x, y, z, k = 1.2) => { const o = add(p, new THREE.PlaneGeometry(w, h), new THREE.MeshBasicMaterial({ map: display.texture, color: new THREE.Color(k, k, k), fog: false }), x, y, z, false); o.userData.keep = true; return o; };
  const group = (p, x = 0, y = 0, z = 0, ry = 0) => { const g = new THREE.Group(); g.position.set(x, y, z); g.rotation.y = ry; p.add(g); return g; };
  const outline = (P, cx, y0, w, h, r) => { const a = cx - w / 2, b = cx + w / 2, t = y0 + h; P.moveTo(a + r, y0); P.lineTo(b - r, y0); P.lineTo(b, y0 + r); P.lineTo(b, t - r); P.lineTo(b - r, t); P.lineTo(a + r, t); P.lineTo(a, t - r); P.lineTo(a, y0 + r); P.lineTo(a + r, y0); return P; };
  const frame = (p, cx, y0, w, h, th, d, m, z) => {
    const s = outline(new THREE.Shape(), cx, y0 - th, w + 2 * th, h + 2 * th, CH + th * .45); s.holes.push(outline(new THREE.Path(), cx, y0, w, h, CH));
    return add(p, worldUv(new THREE.ExtrudeGeometry(s, { depth: d, bevelEnabled: true, bevelSize: .02, bevelThickness: .02, bevelSegments: 2 })), m, 0, 0, z);
  };
  /** Wall in the XY plane with cut-corner openings [centre x, bottom, width, height]. */
  const wallWithHoles = (p, half, holes, depth, z, top = HT + .2, bottom = -.1) => {
    const s = new THREE.Shape(); s.moveTo(-half, bottom); s.lineTo(half, bottom); s.lineTo(half, top); s.lineTo(-half, top); s.lineTo(-half, bottom);
    for (const h of holes) s.holes.push(outline(new THREE.Path(), ...h, CH));
    add(p, worldUv(new THREE.ExtrudeGeometry(s, { depth, bevelEnabled: false })), M.wall, 0, 0, z);
  };
  const sign = (p, s, col, x, y, z) => { box(p, 1.7, .36, .12, M.dark, x, y, z); face(p, signDisplay(s, col), 1.58, .269, x, y, z + .065, 1.4); };
  const panelWall = (p, x, z, ry, from, count, accent = VIOLET, line = CYAN) => {
    const g = group(p, x, 0, z, ry);
    box(g, count * 1.5, HT + .2, .2, M.dark, from + count * .75 - .75, HT / 2, -.12);
    for (let i = 0; i < count; i++) {
      const c = from + i * 1.5;
      box(g, 1.42, 1, .12, M.wall, c, .62, 0, .03); box(g, 1.42, 1.75, .1, M.wall, c, 2.06, 0, .03); box(g, 1.42, .85, .14, M.wall, c, 3.42, 0, .03);
      for (let k = 0; k < 4; k++) box(g, .9, .03, .03, M.dark, c, .4 + k * .1, .07);
      if (i < count - 1) { box(g, .16, HT, .32, M.trim, c + .75, HT / 2, .06); strip(g, .03, 3.2, .02, c + .75, 2, .235, accent, 2.2); }
    }
    strip(g, count * 1.5, .03, .03, from + count * .75 - .75, 1.15, .05, line, 1.4);
  };
  const shinyFloor = (p, w, d, x, y, z, lines = true) => {
    const geo = new THREE.PlaneGeometry(w, d), uv = geo.attributes.uv;
    for (let i = 0; i < uv.count; i++) uv.setXY(i, uv.getX(i) * w * .44, uv.getY(i) * d * .44);
    const mirror = new Reflector(new THREE.PlaneGeometry(w, d), { textureWidth: 960, textureHeight: 540, clipBias: .002, multisample: 0, shader: {
      name: "BlurredFloor", uniforms: { color: { value: null }, tDiffuse: { value: null }, textureMatrix: { value: null } },
      vertexShader: "uniform mat4 textureMatrix;varying vec4 u;void main(){u=textureMatrix*vec4(position,1.);gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);}",
      fragmentShader: "uniform sampler2D tDiffuse;varying vec4 u;void main(){vec2 p=u.xy/u.w;vec3 c=vec3(0.);float t=0.;for(int i=-2;i<=2;i++)for(int j=-3;j<=3;j++){float k=exp(-float(i*i)/3.-float(j*j)/5.);c+=k*min(texture2D(tDiffuse,p+vec2(float(i)*.0022,float(j)*.0045)).rgb,vec3(3.));t+=k;}gl_FragColor=vec4(c/t,1.);}" } });
    mirror.rotation.x = -Math.PI / 2; mirror.position.set(x, y - .012, z); mirror.userData.keep = true; p.add(mirror);
    const m = M.floor.clone(); m.transparent = true; m.opacity = .72;
    const f = add(p, geo, m, x, y, z); f.rotation.x = -Math.PI / 2; f.castShadow = false; f.userData.keep = true;
    if (lines) {
      const lm = glow(0x05060c, 1);
      for (let a = -Math.floor(w / 2.8); a <= w / 2.8; a++) add(p, new THREE.BoxGeometry(.018, .004, d), lm, x + a * 1.4, y + .002, z, false);
      for (let a = 0; a < d / 1.4; a++) add(p, new THREE.BoxGeometry(w, .004, .018), lm, x, y + .002, z - d / 2 + a * 1.4 + .4, false);
    }
  };
  const board = (p, display, w, h, x, y, z, ry, scale = .92, accent = VIOLET) => {
    const g = group(p, x, y, z, ry); g.scale.setScalar(scale);
    box(g, w + .12, h + .12, .05, M.dark, 0, 0, -.04);
    for (const s of [-1, 1]) { box(g, .07, h + .3, .12, M.trim, s * (w / 2 + .09), 0, -.02); strip(g, .018, h, .02, s * (w / 2 + .045), 0, .03, accent, 3); }
    strip(g, w, .018, .02, 0, h / 2 + .045, .03, accent, 3); box(g, .5, .5, 1.3, M.dark, 0, 0, -.9);
    // the back of the screen is seen too, when coming from the corridor
    box(g, w * .86, h * .74, .05, M.trim, 0, 0, -.085, .03); for (const s of [-1, 1]) { box(g, w * .26, h * .5, .05, M.wall, s * w * .27, 0, -.125, .03); strip(g, .02, h * .5, .02, s * w * .115, 0, -.13, accent, 1.6); }
    const screen = face(g, display, w, h, 0, 0, .028, 1.12); screen.userData.display = display;
    return { g, screen, h: h * scale, w: w * scale };
  };
  const desk = (b, floorY) => {
    const y0 = (floorY - b.g.position.y) / b.g.scale.y;
    box(b.g, 2.4, .75, .55, M.trim, 0, y0 + .38, .05, .03); box(b.g, 2.1, .5, .06, M.wall, 0, y0 + .38, .33);
    const d = group(b.g, 0, y0 + .82, .22); d.rotation.x = .42; box(d, 2.5, .07, .62, M.door, 0, 0, 0, .03);
    for (let r = 0; r < 3; r++) for (let i = 0; i < 15; i++) { const c = [VIOLET, CYAN, null, null][Math.floor(rnd() * 4)]; box(d, .1, .035, .09, c ? glow(c, 1.8) : M.trim, -.98 + i * .14, .05, -.17 + r * .16, .012); }
  };
  /** Joins static meshes that share a material, so the whole ship costs few draw calls. */
  const bake = root => {
    root.updateWorldMatrix(true, true);
    const inv = root.matrixWorld.clone().invert(), sets = new Map(), dead = [];
    (function walk(o) {
      if (o.userData.keep) return;
      if (o.isMesh) {
        const g = (o.geometry.index ? o.geometry.toNonIndexed() : o.geometry.clone()).applyMatrix4(inv.clone().multiply(o.matrixWorld));
        const id = o.material.uuid + o.castShadow; if (!sets.has(id)) sets.set(id, { m: o.material, s: o.castShadow, list: [] });
        sets.get(id).list.push(g); dead.push(o);
      }
      o.children.forEach(walk);
    })(root);
    dead.forEach(o => { o.removeFromParent(); o.geometry.dispose(); });
    for (const { m, s, list } of sets.values()) add(root, mergeGeometries(list), m, 0, 0, 0, s);
  };

  const doorSteel = metal(0x6d6c8c, .7, .62), doorTrim = std(0x55567a, .34, .85);
  return { M, doorSteel, doorTrim, metal, std, glow, worldUv, add, box, strip, face, group, frame, wallWithHoles, sign, panelWall, shinyFloor, board, desk, bake, rnd };
}
