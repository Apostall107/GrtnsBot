// Space outside the windows. It is its own scene, drawn into a texture; window panes show that texture by screen position,
// so nothing of the ship behind a pane can get in the way. Pictures are baked once, only the palette moves over them.
import * as THREE from "three";
import { mergeGeometries } from "three/addons/utils/BufferGeometryUtils.js";
import { palette, row, inkMaterial, GLSL } from "./palette.js";

const v3 = (x, y, z) => new THREE.Vector3(x, y, z), UP = v3(0, 1, 0);
const deg = Math.PI / 180;
/** Direction by angles: 0 looks along -z, positive yaw goes to the right. */
const dir = (yaw, pitch) => v3(Math.sin(yaw * deg) * Math.cos(pitch * deg), Math.sin(pitch * deg), -Math.cos(yaw * deg) * Math.cos(pitch * deg));
let seed = 11;
const rnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
const range = (a, b) => a + Math.random() * (b - a);

export function makeSky(renderer) {
  const space = new THREE.Scene(), eye = new THREE.PerspectiveCamera(45, 1, .5, 900); eye.rotation.order = "YXZ";
  const target = new THREE.WebGLRenderTarget(4, 4, { type: THREE.HalfFloatType, samples: 4 });
  const pixels = { value: 1080 };

  /** Paints a round-the-world picture once: `code` turns direction d into colour numbers. */
  function bake(w, h, code) {
    const rt = new THREE.WebGLRenderTarget(w, h, { depthBuffer: false }); rt.texture.wrapS = THREE.RepeatWrapping;
    const m = new THREE.ShaderMaterial({ uniforms: { ...palette }, depthTest: false, depthWrite: false, vertexShader: "varying vec2 u;void main(){u=uv;gl_Position=vec4(position.xy,0.,1.);}",
      fragmentShader: `${GLSL}varying vec2 u;void main(){float a=(u.x-.5)*6.2831853,b=(u.y-.5)*3.1415927;vec3 d=vec3(cos(b)*sin(a),sin(b),cos(b)*cos(a));${code}}` });
    const quad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), m); quad.frustumCulled = false; const s = new THREE.Scene(); s.add(quad);
    const old = renderer.getRenderTarget(); renderer.setRenderTarget(rt); renderer.render(s, eye); renderer.setRenderTarget(old); m.dispose(); quad.geometry.dispose();
    return rt.texture;
  }
  const LOOK = "vec2 at(vec3 d){return vec2(atan(d.x,d.z)/6.2831853+.5,asin(clamp(d.y,-1.,1.))/3.1415927+.5);}";

  // ---- nebula ----
  // r: colour number, g: violet clouds, b: teal clouds, a: dark dust
  const clouds = bake(2048, 1024, `vec3 w=d+.55*vec3(fbm(d*2.1),fbm(d*2.1+7.),fbm(d*2.1+13.));float f=fbm(w*2.6),k=fbm(w*5.5+3.),band=exp(-pow(dot(d,normalize(vec3(.25,.92,.3)))*2.3,2.));
    float v=smoothstep(.42,.85,f+band*.22)*(.4+.9*k),t=smoothstep(.5,.85,fbm(w*2.1+21.)+band*.12)*(.3+k);gl_FragColor=vec4(clamp(f*.75+k*.25,0.,1.),v,t,smoothstep(.35,.65,fbm(w*4.+31.)));`);
  const dome = new THREE.Mesh(new THREE.SphereGeometry(700, 48, 32), inkMaterial({ clouds: { value: clouds } }, "varying vec3 d;void main(){d=position;gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);}",
    `${LOOK}varying vec3 d;uniform sampler2D clouds;void main(){vec4 k=texture2D(clouds,at(normalize(d)));vec3 c=vec3(.0016,.0014,.005);
      c+=ink(${row("violet")},.22+k.r*.42+.13*sin(time*.11))*k.g*.17*(.35+.65*k.a);c+=ink(${row("teal")},.12+k.r*.5+.14*sin(time*.083+2.))*k.b*.115*k.a;gl_FragColor=vec4(c,1.);}`, { side: THREE.BackSide, depthWrite: false }));
  dome.renderOrder = -3; space.add(dome);

  // ---- stars ----
  {
    const n = 6500, p = new Float32Array(n * 3), s = new Float32Array(n * 4), pole = v3(.25, .92, .3).normalize(), d = v3(0, 0, 0);
    for (let i = 0; i < n; i++) {
      d.set(rnd() * 2 - 1, rnd() * 2 - 1, rnd() * 2 - 1); if (d.lengthSq() > 1 || d.lengthSq() < .01) { i--; continue; } d.normalize();
      if (i % 2) d.addScaledVector(pole, -d.dot(pole) * (.65 + rnd() * .3)).normalize();   // half of them make the galaxy band
      p.set([d.x * 600, d.y * 600, d.z * 600], i * 3); const b = Math.pow(rnd(), 9); s.set([rnd(), .7 + b * 2.6, .25 + b * 3.2 + rnd() * .25, rnd() < .3 ? .05 + rnd() * .16 : .004 + rnd() * .02], i * 4);
    }
    const g = new THREE.BufferGeometry(); g.setAttribute("position", new THREE.BufferAttribute(p, 3)); g.setAttribute("star", new THREE.BufferAttribute(s, 4));
    const o = new THREE.Points(g, inkMaterial({ pixels }, `attribute vec4 star;uniform float pixels;varying vec3 c;varying float size;void main(){vec3 a=ink(${row("star")},star.x+time*star.w);c=(a*.8+vec3(.12,.13,.2))*star.z;gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);size=max(1.5,star.y*pixels/420.);gl_PointSize=size;}`.replace(/^/, GLSL),
      "varying vec3 c;varying float size;void main(){vec2 q=gl_PointCoord*2.-1.;float r=length(q),k=exp(-r*r*5.)+(size>6.?.35*exp(-abs(q.x)*14.-abs(q.y)*2.5)+.35*exp(-abs(q.y)*14.-abs(q.x)*2.5):0.);gl_FragColor=vec4(c*k*smoothstep(1.,.6,r),1.);}",
      { transparent: true, blending: THREE.AdditiveBlending, depthWrite: false }));
    o.frustumCulled = false; o.renderOrder = -2; space.add(o);
  }

  // ---- soft lights: sun, flashes, engine glows ----
  const flare = (color, power, size, rays = 0) => {
    const m = new THREE.ShaderMaterial({ uniforms: { c: { value: new THREE.Color(color) }, k: { value: power } }, transparent: true, blending: THREE.AdditiveBlending, depthWrite: false,
      vertexShader: "varying vec2 u;void main(){u=uv*2.-1.;gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);}",
      fragmentShader: `varying vec2 u;uniform vec3 c;uniform float k;void main(){float r=length(u),e=smoothstep(1.,.3,r);float g=exp(-r*r*90.)*2.5+exp(-r*7.)*.35${rays ? "+(exp(-abs(u.y)*90.)*exp(-abs(u.x)*4.)+.4*exp(-abs(u.x)*110.)*exp(-abs(u.y)*7.))*.6" : ""};gl_FragColor=vec4((c+vec3(exp(-r*r*140.)))*g*k*e,1.);}` });
    const o = new THREE.Mesh(new THREE.PlaneGeometry(size, size), m); return o;
  };
  const turned = [];   // things that always face the visitor
  const sun = flare("#ffb488", .8, 300, 1); sun.position.copy(dir(58, 13)).multiplyScalar(560); space.add(sun); turned.push(sun);

  // ---- planets ----
  const planet = ({ yaw, pitch, radius, light, tilt, spin, rim, map, color }) => {
    const D = 300, r = D * Math.sin(radius * deg), g = new THREE.Group(); g.position.copy(dir(yaw, pitch)).multiplyScalar(D); g.rotation.z = tilt; space.add(g);
    const u = { map: { value: map }, light: { value: light.clone().normalize() }, rim: { value: new THREE.Color(rim) } };
    const VS = "varying vec3 n,q,e;void main(){n=normalize(mat3(modelMatrix)*normal);q=normalize(position);vec4 w=modelMatrix*vec4(position,1.);e=normalize(cameraPosition-w.xyz);gl_Position=projectionMatrix*viewMatrix*w;}";
    g.add(new THREE.Mesh(new THREE.SphereGeometry(r, 96, 64), inkMaterial(u, VS, `${LOOK}varying vec3 n,q,e;uniform sampler2D map;uniform vec3 light,rim;void main(){
      vec2 p=at(normalize(q));p.x+=time*${spin};vec4 k=texture2D(map,p);float s=dot(normalize(n),light),l=smoothstep(-.12,.9,s),f=1.-max(0.,dot(normalize(n),e));vec3 c;${color}
      c+=rim*(pow(f,4.)*1.3+pow(f,1.6)*.12)*smoothstep(-.35,.7,s);gl_FragColor=vec4(c,1.);}`)));
    // thin air around the edge
    const air = new THREE.Mesh(new THREE.SphereGeometry(r * 1.07, 96, 64), new THREE.ShaderMaterial({ uniforms: u, vertexShader: VS, side: THREE.BackSide, transparent: true, blending: THREE.AdditiveBlending, depthWrite: false,
      fragmentShader: "varying vec3 n,q,e;uniform vec3 light,rim;void main(){float f=max(0.,-dot(normalize(n),e));gl_FragColor=vec4(rim*pow(f*2.75,3.5)*.55*smoothstep(-.45,.6,dot(normalize(n),light)),1.);}" }));
    g.add(air); return { g, r };
  };
  planet({ yaw: -9, pitch: -8, radius: 12.6, light: v3(.75, .5, .4), tilt: .38, spin: ".0006", rim: "#b06cff",
    map: bake(1536, 768, `float y=d.y+.045*(fbm(d*3.)-.5)+.02*sin(d.x*7.);vec3 w=vec3(d.x*1.5,y*8.5,d.z*1.5);float f=fbm(w+fbm(d*4.5)*1.5);vec3 o=(d-normalize(vec3(.35,-.32,.85)))*vec3(5.,9.,5.);float eye=exp(-dot(o,o));
      gl_FragColor=vec4(clamp(f*.5+y*.16+eye*.2+.17,0.,1.),clamp(.5+.8*fbm(w*vec3(2.5,3.,2.5)),0.,1.),eye,1.);`),
    color: `c=ink(${row("gas")},k.r*2.+time*.012)*(.55+.75*k.g);c=mix(c,vec3(.26,.10,.62)*(.5+.8*k.g),.38)*(l*.72+.004);` });
  planet({ yaw: 97, pitch: -6, radius: 11.5, light: v3(.1, .4, -.92), tilt: -.3, spin: ".0009", rim: "#4fb4ff",
    map: bake(1536, 768, `float h=fbm(d*2.3+4.)+.35*fbm(d*7.)-.17,land=smoothstep(.5,.53,h),cl=smoothstep(.52,.78,fbm(vec3(d.x*2.6,d.y*5.,d.z*2.6)+fbm(d*5.)*1.2));
      float town=smoothstep(.6,.72,fbm(d*13.))*step(.55,h3(floor(d*190.)));gl_FragColor=vec4(clamp(h,0.,1.),cl,land*town*smoothstep(.5,.6,h),land);`),
    color: `float day=smoothstep(-.08,.3,s);vec3 sea=mix(ink(${row("ocean")},k.r*.32+.02+.02*sin(time*.5+k.r*40.)),vec3(.09,.13,.07)+k.r*.09,k.a);c=mix(sea,vec3(.62,.7,.8),k.g*.85)*l*.8;
      c+=ink(${row("ember")},.33+.1*sin(time*.7+k.r*90.))*k.b*(1.-day)*(1.-k.g*.8)*2.4;c+=vec3(.30,.08,.05)*exp(-pow((s-.03)*11.,2.))*.13;` });
  const rust = planet({ yaw: -84, pitch: -3, radius: 8.5, light: v3(.3, .45, -.84), tilt: 0, spin: ".0008", rim: "#ff9a5c",
    map: bake(1024, 512, `float f=fbm(d*3.2+fbm(d*6.))+.25*fbm(vec3(d.x*2.,d.y*14.,d.z*2.))-.12;gl_FragColor=vec4(clamp(f*.55,0.,1.),.45+.8*fbm(d*17.),0.,1.);`), color: `c=ink(${row("rust")},k.r*2.+time*.006)*k.g*(l*.85+.004);` });
  {
    const a = rust.r * 1.35, b = rust.r * 2.35, ring = new THREE.Mesh(new THREE.RingGeometry(a, b, 160, 1), inkMaterial({ centre: { value: rust.g.position }, light: { value: v3(.3, .45, -.84).normalize() } },
      "varying vec3 w,o;void main(){o=position;vec4 p=modelMatrix*vec4(position,1.);w=p.xyz;gl_Position=projectionMatrix*viewMatrix*p;}",
      `varying vec3 w,o;uniform vec3 centre,light;void main(){float r=(length(o.xy)-${a.toFixed(3)})/${(b - a).toFixed(3)},g=.5*N3(vec3(r*16.,1.,2.))+.5*N3(vec3(r*61.,5.,2.));g*=smoothstep(0.,.06,r)*smoothstep(1.,.9,r)*(1.-.93*smoothstep(.03,.0,abs(r-.62)-.02));
       vec3 d=w-centre;float along=dot(d,light),off=length(d-light*along),lit=along<0.?smoothstep(${(rust.r * .97).toFixed(3)},${(rust.r * 1.04).toFixed(3)},off):1.;
       gl_FragColor=vec4(ink(${row("rust")},r*.7+.35+time*.01)*g*lit*.8,clamp(g*1.5,0.,.85));}`, { side: THREE.DoubleSide, transparent: true, depthWrite: false }));
    ring.rotation.set(-1.22, .26, 0); rust.g.add(ring);
  }

  // ---- ships ----
  space.add(new THREE.AmbientLight(0x4a3c90, .8)); const key = new THREE.DirectionalLight(0xffe4cc, 3.2); key.position.set(.9, .7, .45); space.add(key);
  const steel = new THREE.MeshStandardMaterial({ color: 0x565d7c, roughness: .55, metalness: .35, flatShading: true }), hot = c => new THREE.MeshBasicMaterial({ color: new THREE.Color(c).multiplyScalar(4) });
  const part = (g, x = 0, y = 0, z = 0) => { g = g.index ? g.toNonIndexed() : g; g.deleteAttribute("uv"); g.translate(x, y, z); return g; };
  const box = (w, h, d, x, y, z) => part(new THREE.BoxGeometry(w, h, d), x, y, z);
  /** Glowing tail behind an engine; both crossed planes start at the nozzle and fade away. */
  const trail = (length, width, color) => {
    const g = mergeGeometries([0, 1].map(i => { const p = new THREE.PlaneGeometry(width, length); p.translate(0, -length / 2, 0); p.rotateX(-Math.PI / 2); if (i) p.rotateZ(Math.PI / 2); return p; }));
    return new THREE.Mesh(g, new THREE.ShaderMaterial({ uniforms: { c: { value: new THREE.Color(color) }, k: { value: 1 } }, transparent: true, blending: THREE.AdditiveBlending, depthWrite: false, side: THREE.DoubleSide,
      vertexShader: "varying vec2 u;void main(){u=uv;gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.);}", fragmentShader: "varying vec2 u;uniform vec3 c;uniform float k;void main(){float x=abs(u.x*2.-1.),y=u.y;gl_FragColor=vec4((c*exp(-x*x*(6.+14.*y))+vec3(exp(-x*x*60.))*y*y)*y*y*2.6*k,1.);}" }));
  };
  // models fly nose first along -z
  const wing = s => { const p = new THREE.Shape([[.12, -.5], [1.15, .55], [1.15, .95], [.12, .7]].map(([x, y]) => new THREE.Vector2(x * s, y))); const g = new THREE.ExtrudeGeometry(p, { depth: .05, bevelEnabled: false }); g.rotateX(Math.PI / 2); return part(g); };
  const nose = part(new THREE.CylinderGeometry(.03, .24, 1.5, 6).rotateX(-Math.PI / 2), 0, 0, -.95), hull = mergeGeometries([nose, box(.44, .3, 1.1, 0, 0, .3), wing(1), wing(-1), box(.09, .16, 1.1, 1.15, 0, .5), box(.09, .16, 1.1, -1.15, 0, .5), box(.05, .4, .4, 0, .3, .6)]);
  const fighter = color => { const g = new THREE.Group(); g.add(new THREE.Mesh(hull, steel)); for (const x of [-.13, .13]) { const e = new THREE.Mesh(new THREE.SphereGeometry(.1, 8, 6), hot(color)); e.position.set(x, 0, .9); g.add(e); const t = trail(9, .34, color); t.position.copy(e.position); g.add(t); } return g; };
  const trio = new THREE.Group(); [[0, 0, 0], [-2.6, -.5, 2.4], [2.7, .4, 3.1]].forEach((p, i) => { const f = fighter(i ? "#33d0ff" : "#ff5ec8"); f.position.set(...p); trio.add(f); });
  const freighter = new THREE.Group(), lamps = [];
  {
    const parts = [box(3.4, 2.6, 5, 0, .3, -11.5), box(2, 1.2, 2.4, 0, 2, -11), box(1.1, 1.1, 19, 0, 0, 0), box(4.6, 3.2, 5, 0, .2, 10.5)];
    for (let i = 0; i < 4; i++) for (const s of [-1, 1]) parts.push(box(1.9, 2.1, 3.3, s * 1.65, -.1, -6.4 + i * 3.8)); for (const s of [-1, 1]) parts.push(box(1.4, .5, 4, s * 2.8, .2, 10.8));
    freighter.add(new THREE.Mesh(mergeGeometries(parts), steel));
    for (const x of [-1.5, 0, 1.5]) { const e = new THREE.Mesh(new THREE.CircleGeometry(.55, 20), hot("#5a8cff")); e.position.set(x, .2, 13.05); freighter.add(e); const t = trail(16, 1.5, "#4a7dff"); t.position.copy(e.position); freighter.add(t); }
    const windows = []; for (let i = 0; i < 9; i++) windows.push(box(.16, .12, .02, -1.4 + i * .35, .8, -14.02)); for (const s of [-1, 1]) for (let i = 0; i < 12; i++) windows.push(box(.02, .12, .2, s * 1.71, .2 + (i % 2) * .5, -13.6 + i * .36));
    freighter.add(new THREE.Mesh(mergeGeometries(windows), new THREE.MeshBasicMaterial({ color: new THREE.Color("#ffd9a0").multiplyScalar(1.8) })));
    [["#ff3350", 0, 3.4, 9.5], ["#33ffb0", 2.8, 1, -12], ["#ff3350", -2.8, 1, -12], ["#ffffff", 0, -1.9, 0], ["#ffffff", 0, 3, -11]].forEach(([c, x, y, z], i) => { const f = flare(c, 1, 3.2); f.position.set(x, y, z); f.userData.beat = [1.1 + i * .13, i * .4]; freighter.add(f); lamps.push(f); turned.push(f); });
  }
  const streaks = Array.from({ length: 7 }, (_, i) => trail(30, .55, i % 3 ? "#8fd4ff" : "#ffb070"));
  const shells = Array.from({ length: 16 }, (_, i) => flare(["#ff8a4c", "#8fb4ff", "#ff5ec8"][i % 3], 1, 44)), beams = Array.from({ length: 5 }, (_, i) => trail(1, .9, i % 2 ? "#33ffb0" : "#ff4060"));
  const flash = flare("#8f8cff", 1, 170, 1), wave = new THREE.Mesh(new THREE.RingGeometry(.86, 1, 96), new THREE.MeshBasicMaterial({ color: new THREE.Color("#7a6cff"), transparent: true, blending: THREE.AdditiveBlending, depthWrite: false, side: THREE.DoubleSide }));
  turned.push(...shells, flash, wave);
  const cast = [trio, freighter, ...streaks, ...shells, ...beams, flash, wave]; for (const o of cast) { o.visible = false; space.add(o); }

  // ---- events ----
  let listener = () => {}, now = null, wait = 9, near = false, out = v3(0, 0, -1), last = null;
  const ease = x => { x = Math.min(1, Math.max(0, x)); return x * x * (3 - 2 * x); };
  /** Point in front of the window: x to the right, y up, z away (all in metres of the space scene). */
  const frame = d => { const o = v3(d.x, 0, d.z).normalize(), r = v3(0, 0, 0).crossVectors(o, UP); return (x, y, z) => v3(0, 0, 0).addScaledVector(r, x).addScaledVector(UP, y).addScaledVector(o, z); };
  const fly = (o, a, b, k, roll = 0) => { o.position.lerpVectors(a, b, k); o.lookAt(o.position.clone().add(a).sub(b)); if (roll) o.rotateZ(roll); };
  // lookAt turns +z to the target for a mesh, so the nose (-z) is aimed by looking the opposite way
  const events = {
    fighters(at) {
      const s = Math.random() < .5 ? 1 : -1, a = at(-34 * s, -5, 26), b = at(44 * s, 13, 78); trio.scale.setScalar(1.5);
      return { time: 6.5, show: [trio], sounds: [[1.2, "flyby"]], run: (t, k) => fly(trio, a, b, k * .75 + k * k * .25, -.5 * s * Math.sin(k * 3.1)) };
    },
    freighter(at) {
      const s = Math.random() < .5 ? 1 : -1, a = at(-88 * s, 2, 92), b = at(92 * s, 15, 132); freighter.scale.setScalar(1.15);
      return { time: 46, show: [freighter], sounds: [[5, "jets"]], run: (t, k) => fly(freighter, a, b, k, .06 * s) };
    },
    meteors(at) {
      const s = Math.random() < .5 ? 1 : -1, path = streaks.map((_, i) => { const x = range(-50, 30) * s, y = range(18, 42), z = range(90, 170); return [at(x, y, z), at(x + 62 * s, y - 44, z + 8), i * .62 + range(0, .4)]; });
      return { time: 6.5, show: streaks, run: t => streaks.forEach((o, i) => { const k = (t - path[i][2]) / 1.5; fly(o, path[i][0], path[i][1], k); o.material.uniforms.k.value = k < 0 || k > 1 ? 0 : Math.sin(k * Math.PI) * 1.5; }) };
    },
    battle(at) {
      const X = range(-70, 70), Y = range(48, 66), far = shells.map((_, i) => [at(X + range(-38, 38), Y + range(-13, 13), 245), i * .5 + range(0, .5), range(.6, 1.5)]);
      const shots = beams.map((o, i) => { const a = at(X + (i % 2 ? 34 : -34), Y + range(-9, 9), 243), b = at(X + (i % 2 ? -26 : 26), Y + range(-9, 9), 243); return [a, b, 1 + i * 1.5 + range(0, .6)]; });
      return { time: 10, show: [...shells, ...beams], sounds: [[1.6, "boom"], [5.4, "boom"]], run: t => {
        shells.forEach((o, i) => { const [p, from, big] = far[i], k = (t - from) / .85; o.position.copy(p); o.scale.setScalar(big * (.6 + .6 * Math.max(0, k))); o.material.uniforms.k.value = k < 0 || k > 1 ? 0 : (1 - k) ** 2 * Math.min(1, k * 14) * 1.6; });
        beams.forEach((o, i) => { const [a, b, from] = shots[i], k = (t - from) / .55; o.scale.set(1, 1, a.distanceTo(b) * .35); fly(o, a, b, Math.min(1, Math.max(0, k)) * .7 + .3); o.material.uniforms.k.value = k < 0 || k > 1 ? 0 : 1.6; });
      } };
    },
    jump(at) {
      const s = Math.random() < .5 ? 1 : -1, p = at(20 * s, 11, 120), q = at(-14 * s, 16, 150), end = at(-190 * s, 38, 330); freighter.scale.setScalar(.95);
      return { time: 15, show: [flash, wave, freighter], sounds: [[.35, "boom"], [1.6, "jets"], [12.6, "boom"]], run: t => {
        const k = t < 11 ? 0 : 1, u = k ? t - 12.4 : t - .3, g = u < 0 ? ease(1 + u / .3) * .5 : Math.exp(-u * 2.4) * 2.4; flash.material.uniforms.k.value = u < -.3 ? 0 : g; flash.position.copy(k ? q : p);
        wave.position.copy(flash.position); wave.scale.setScalar(2 + Math.max(0, u) * 26); wave.material.opacity = u < 0 ? 0 : Math.max(0, .55 - u * .5);
        freighter.visible = t > .35 && t < 12.75; const m = Math.min(1, (t - .35) / 12); fly(freighter, p, q, m); if (t > 12.35) freighter.position.lerp(end, ((t - 12.35) / .4) ** 3);
      } };
    }
  };
  const kinds = Object.keys(events);
  function stop() { if (now) for (const o of now.show) o.visible = false; now = null; }
  function event(kind, d = out) { stop(); last = kind; now = events[kind](frame(d)); now.kind = kind; now.t = 0; now.sounds = [...(now.sounds ?? [])]; for (const o of now.show) o.visible = true; now.run(0, 0); return now.time; }

  // ---- window glass ----
  const size = new THREE.Vector2();
  function pane(w, h) {
    const m = new THREE.ShaderMaterial({ fog: false, uniforms: { space: { value: target.texture }, size: { value: new THREE.Vector2(1, 1) }, half2: { value: new THREE.Vector2(w / 2, h / 2) } },
      vertexShader: "varying vec2 p;varying vec3 e,n;void main(){p=position.xy;vec4 w=modelMatrix*vec4(position,1.);e=cameraPosition-w.xyz;n=mat3(modelMatrix)*normal;gl_Position=projectionMatrix*viewMatrix*w;}",
      fragmentShader: `uniform sampler2D space;uniform vec2 size,half2;varying vec2 p;varying vec3 e,n;void main(){vec3 c=texture2D(space,gl_FragCoord.xy/size).rgb*vec3(.95,.98,1.);
        vec2 b=half2-abs(p);float edge=min(b.x,b.y),f=pow(1.-abs(dot(normalize(e),normalize(n))),3.),s=smoothstep(.32,.0,abs(fract((p.x*.8+p.y*.45)*.42+.15)-.5)-.06);
        c+=vec3(.20,.11,.42)*(exp(-edge*16.)*.22+f*.10)+vec3(.10,.13,.22)*s*(.018+f*.05);gl_FragColor=vec4(c,1.);}` });
    const o = new THREE.Mesh(new THREE.PlaneGeometry(w, h), m); o.userData.keep = true; o.castShadow = o.receiveShadow = false;
    o.onBeforeRender = r => { const t = r.getRenderTarget(); t ? size.set(t.width, t.height) : r.getDrawingBufferSize(size); if (!m.uniforms.size.value.equals(size)) { m.uniforms.size.value.copy(size); m.uniformsNeedUpdate = true; } };
    return o;
  }

  const turn = new THREE.Quaternion(), spot = v3(0, 0, 0);
  return {
    pane, event, kinds, target,
    get playing() { return now?.kind ?? null; },
    onEvent(fn) { listener = fn; },
    resize(w, h) { target.setSize(Math.max(1, Math.round(w)), Math.max(1, Math.round(h))); pixels.value = h; },
    update(dt, camera, o = {}) {
      palette.time.value += dt; if (o.out) out.copy(o.out);
      if (o.near && !near && !now) wait = Math.min(wait, 3); near = !!o.near;
      if (now) {
        now.t += dt; for (const s of now.sounds) if (s[1] && now.t >= s[0]) { listener(s[1], near); s[1] = null; }
        if (now.t >= now.time) { stop(); wait = range(14, 30); } else now.run(now.t, now.t / now.time);
      } else if ((wait -= dt) <= 0) { const fresh = kinds.filter(k => k !== last); event(fresh[Math.floor(Math.random() * fresh.length)]); }
      for (const l of lamps) { const [every, shift] = l.userData.beat, k = ((palette.time.value + shift) % every) / every; l.material.uniforms.k.value = k < .16 ? 1.3 : .12; }
    },
    render(camera) {
      camera.getWorldQuaternion(turn); camera.getWorldPosition(spot); eye.quaternion.copy(turn); eye.position.copy(spot).multiplyScalar(.12);
      eye.fov = camera.fov; eye.aspect = camera.aspect; eye.updateProjectionMatrix();
      for (const o of turned) { o.quaternion.copy(turn); if (o.parent !== space) o.quaternion.premultiply(o.parent.getWorldQuaternion(new THREE.Quaternion()).invert()); }
      const old = renderer.getRenderTarget(); renderer.setRenderTarget(target); renderer.render(space, eye); renderer.setRenderTarget(old);
    }
  };
}
