// Palette cycling, the way old adventure games animated water and stars: pictures store colour numbers and never change,
// only the palette row slides under them. One small texture drives stars, nebulae, planets, plasma and instrument lights.
import * as THREE from "three";
const N = 256;
const ROWS = {
  star: ["#050510", "#141a40", "#8fb4ff", "#ffffff", "#ffe0a8", "#2a2038", "#0a0a18", "#1c2c60", "#d8c8ff", "#ffffff", "#7a90ff", "#0a0a20"],
  violet: ["#05030f", "#1c0c4a", "#5a22b8", "#c04cff", "#ff7bd0", "#7a2cc0", "#2a1068", "#0c0628"],
  teal: ["#020a12", "#063a4a", "#0c8a8a", "#33d0ff", "#8affe8", "#1070a0", "#0a2c5a", "#040c20"],
  ember: ["#0c0304", "#4a1008", "#b83a10", "#ff8a2c", "#ffd07a", "#c0481c", "#5a140c", "#1a0606"],
  gas: ["#2b1a6e", "#5a30b0", "#a05cff", "#c890ff", "#7a48d8", "#38c8ff", "#8a50e8", "#40208a"],
  ocean: ["#062a5a", "#0d4f92", "#1c78c0", "#3f9ad8", "#e8f4ff", "#ffffff", "#7ab8e4", "#0f5a9c"],
  rust: ["#3a1410", "#7a2c18", "#c05a28", "#e89a50", "#ffd8a0", "#b04a24", "#8a341c", "#4a1a14"],
  plasma: ["#2a0a5a", "#7b2cff", "#ff4fc0", "#ffe0ff", "#ff8a50", "#c02cff", "#5a18d0", "#1a0840"],
  leds: ["#04060c", "#33d0ff", "#04060c", "#04060c", "#9270ff", "#04060c", "#2bd69a", "#04060c", "#ffbb33", "#04060c", "#04060c", "#33d0ff"]
};
const names = Object.keys(ROWS);
export const row = name => (names.indexOf(name) + .5) / names.length;
const data = new Uint8Array(N * names.length * 4), c = new THREE.Color(), d = new THREE.Color();
names.forEach((n, y) => { const s = ROWS[n]; for (let x = 0; x < N; x++) { const f = x / N * s.length, i = Math.floor(f); c.set(s[i]).lerp(d.set(s[(i + 1) % s.length]), f - i); data.set([Math.sqrt(c.r) * 255, Math.sqrt(c.g) * 255, Math.sqrt(c.b) * 255, 255], (y * N + x) * 4); } });
const map = new THREE.DataTexture(data, N, names.length); map.wrapS = THREE.RepeatWrapping; map.magFilter = map.minFilter = THREE.LinearFilter; map.needsUpdate = true;
export const palette = { pal: { value: map }, time: { value: 0 } };
export const GLSL = `uniform sampler2D pal;uniform float time;
  vec3 ink(float r,float i){vec3 c=texture2D(pal,vec2(i,r)).rgb;return c*c;}
  float h1(vec2 p){p=fract(p*vec2(123.34,456.21));p+=dot(p,p+45.32);return fract(p.x*p.y);}
  float h3(vec3 x){return fract(sin(dot(x,vec3(12.9,78.2,37.7)))*43758.5);}
  float N3(vec3 x){vec3 i=floor(x),f=fract(x);f=f*f*(3.-2.*f);return mix(mix(mix(h3(i),h3(i+vec3(1,0,0)),f.x),mix(h3(i+vec3(0,1,0)),h3(i+vec3(1,1,0)),f.x),f.y),mix(mix(h3(i+vec3(0,0,1)),h3(i+vec3(1,0,1)),f.x),mix(h3(i+vec3(0,1,1)),h3(i+vec3(1,1,1)),f.x),f.y),f.z);}
  float fbm(vec3 x){float s=0.,k=.5;for(int i=0;i<5;i++){s+=k*N3(x);x*=2.1;k*=.5;}return s;}`;
export const inkMaterial = (uniforms, vertexShader, fragmentShader, extra = {}) => new THREE.ShaderMaterial({ uniforms: { ...palette, ...uniforms }, vertexShader, fragmentShader: GLSL + fragmentShader, ...extra });
