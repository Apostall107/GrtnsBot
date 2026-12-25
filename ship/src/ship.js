// The ship itself: main deck, corridor, six compartments behind doors, and the lights.
import * as THREE from "three";
import { makeKit, VIOLET, CYAN, HT, DW, DH } from "./kit.js";
import { makeDoor, makeSteam } from "./doors.js";
import { buildRoom } from "./rooms.js";
import { rooms, sections } from "./data.js";
import { sectionDisplay, signDisplay, mapDisplay } from "./screens.js";

const Z = -5, DX = 3.15, v3 = (x, y, z) => new THREE.Vector3(x, y, z);
export const CORRIDOR = 24, HALF = 1.7, PAIR_A = -11.5, PAIR_B = -18, VIEW = -4.6;
const TOP = 3;   // corridor height

export async function buildShip(scene, sky, where, walk) {
  const kit = await makeKit(), { M, glow, add, box, strip, face, group, frame, wallWithHoles, sign, panelWall, shinyFloor, board, desk, bake } = kit;
  const displays = Object.fromEntries(Object.keys(sections).map(id => [id, sectionDisplay(id)])), steam = makeSteam(scene), boards = {};

  // ================= Deck =================
  const deck = group(scene);
  wallWithHoles(deck, 7, [[-DX, .06, DW, DH], [DX, .06, DW, DH], [0, .95, 2.9, 2.1]], .4, Z - .4);
  frame(deck, -DX, .06, DW, DH, .16, .16, M.trim, Z - .05); frame(deck, -DX, .06, DW, DH, .035, .03, glow(CYAN, 2.4), Z + .12);
  frame(deck, 0, .95, 2.9, 2.1, .14, .2, M.trim, Z - .05); frame(deck, 0, .95, 2.9, 2.1, .025, .03, glow(VIOLET, 2.6), Z + .16);
  const deckPane = sky.pane(3, 2.2); deckPane.position.set(0, 2, Z - .22); deck.add(deckPane);
  box(deck, 2.9, .5, .3, M.trim, 0, .42, Z + .12); strip(deck, 2.6, .03, .02, 0, .62, Z + .29);
  for (let i = -1; i <= 1; i++) box(deck, .82, .3, .06, M.dark, i * .92, .4, Z + .29);
  box(deck, 14, .3, .3, M.trim, 0, HT - .2, Z + .12);
  for (const x of [-1.75, 1.75]) { box(deck, .26, HT, .3, M.trim, x, HT / 2, Z + .1); strip(deck, .035, 2.6, .02, x, 1.9, Z + .27, VIOLET, 2); }
  sign(deck, "COMPARTMENTS", "#7fe3ff", -DX, 3.23, Z + .16); sign(deck, "ENGINE ROOM", "#ff9be8", DX, 3.23, Z + .16);
  for (const s of [-1, 1]) panelWall(deck, s * 6.05, -1.4, -s * (Math.PI / 2 - .3), s < 0 ? -9.75 : -3.75, 10);
  box(deck, 21, .2, 14.4, M.ceil, 0, HT + .12, 1.8);
  for (let i = 0; i < 6; i++) box(deck, 21, .26, .34, M.trim, 0, HT - .08, -4 + i * 2.1);
  for (const x of [-1.5, 1.5]) { strip(deck, .06, .05, 12, x, HT - .24, .9, VIOLET, 2.4); strip(deck, .03, .01, 12, x * .93, .006, .9, VIOLET, 2.4); }
  shinyFloor(deck, 21, 14, 0, 0, 1.6); box(deck, 2.3, .06, .5, M.dark, -DX, -.02, Z - .22);
  const rear = group(deck, 0, 0, 7.9, Math.PI);
  box(rear, 21, HT + .2, .2, M.wall, 0, HT / 2, 0); box(rear, 4.2, 1.25, .1, M.dark, 0, 2.35, .14, .04);
  face(rear, signDisplay("GREATNESS", "#B9A9FF", 150, 1200, 300), 3.9, .975, 0, 2.35, .2, 1.4);
  for (const y of [1.68, 3.02]) strip(rear, 4.2, .03, .03, 0, y, .2);
  for (const x of [-7.5, -2.5, 2.5, 7.5]) { box(rear, .26, HT, .3, M.trim, x, HT / 2, .14); strip(rear, .035, 3, .02, x, 2, .3, VIOLET, 2); }
  const put = (id, parent, x, y, z, ry) => (boards[id] = { ...board(parent, displays[id], 2.4, 1.5, x, y, z, ry), zone: "deck" });
  const D = rooms.deck.boards;
  put(D[0], deck, -4.02, 1.8, -.95, .72); desk(put(D[1], deck, 4.02, 1.82, -.95, -.72), 0);
  put(D[2], rear, -4.1, 1.8, .75, .32); put(D[3], rear, 4.1, 1.8, .75, -.32);

  // ================= Corridor =================
  const corridor = group(scene, -DX, 0, Z - .4, .2), L = CORRIDOR;
  /** Side wall s = -1 left, 1 right, with openings [z, bottom, width, height]. */
  const side = (s, z0, holes) => { const mid = (z0 - L) / 2, g = group(corridor, s * HALF, 0, mid, -s * Math.PI / 2); wallWithHoles(g, (z0 + L) / 2, holes.map(([z, ...h]) => [s * (z - mid), ...h]), .1, -.1, TOP + .1); };
  const doorway = z => [z, .06, DW, DH];
  side(-1, -.35, [doorway(PAIR_A), doorway(PAIR_B)]); side(1, .35, [[VIEW, .95, 2.6, 1.7], doorway(PAIR_A), doorway(PAIR_B)]);
  const end = group(corridor, 0, 0, -L); wallWithHoles(end, HALF + .1, [[0, .06, DW, DH]], .1, -.1, TOP + .1);
  const deckplate = kit.std(0x14162c, .32, .75);
  box(corridor, 2 * HALF + .2, .1, L + .3, deckplate, 0, -.054, -L / 2 + .15); box(corridor, 2 * HALF + .2, .1, L, M.ceil, 0, TOP + .05, -L / 2);
  for (const s of [-1, 1]) { strip(corridor, .03, .012, L - .6, s * 1.32, .003, -L / 2, VIOLET, 1.7); box(corridor, .22, .16, L - .4, M.dark, s * (HALF - .1), TOP - .1, -L / 2, .04); }
  for (let z = -1.4; z > -L; z -= 1.4) box(corridor, 2.5, .006, .02, M.dark, 0, 0, z, .002);
  for (const x of [-.55, -.38]) { const pipe = add(corridor, new THREE.CylinderGeometry(.05, .05, L - .4, 12), M.trim, x, TOP - .1, -L / 2); pipe.rotation.x = Math.PI / 2; }
  [-.95, -2.75, -6.5, -8.7, -14.3, -15.4, -20.8, -22.6].forEach((z, i) => {
    for (const s of [-1, 1]) { box(corridor, .2, TOP, .26, M.trim, s * (HALF - .06), TOP / 2, z); for (const f of [-1, 1]) strip(corridor, .04, 2.2, .04, s * (HALF - .17), 1.4, z + f * .135, i % 2 ? CYAN : VIOLET, i % 2 ? 1.2 : 1.8); }
    box(corridor, 2 * HALF, .16, .26, M.trim, 0, TOP - .09, z);
  });
  for (const z of [-3.7, -10.1, -13, -16.7, -19.5, -23.2]) { box(corridor, 1.1, .06, .3, M.dark, .35, TOP - .04, z); strip(corridor, .95, .02, .18, .35, TOP - .08, z, 0xb9c4ff, 1.7); }
  // window and the ship map across from it
  const view = group(corridor, HALF, 0, VIEW, -Math.PI / 2);
  frame(view, 0, .95, 2.6, 1.7, .12, .14, M.trim, -.04); frame(view, 0, .95, 2.6, 1.7, .025, .03, glow(CYAN, 1.1), .1); frame(view, 0, .95, 2.6, 1.7, .1, .3, M.dark, -.34);
  const viewPane = sky.pane(2.8, 1.9); viewPane.position.set(0, 1.8, -.3); view.add(viewPane);
  box(view, 2.4, .3, .12, M.dark, 0, .5, .05);
  const plan = mapDisplay(where, walk), map = { ...board(corridor, plan, 1.96, 1.4, -HALF + .16, 1.62, VIEW, Math.PI / 2, 1, 0x1b86b0), zone: "corridor" };
  const hang = (z, facing, left, right) => { const g = group(corridor, 0, 0, z, facing); for (const [s, text] of [[-1, `‹ ${left}`], [1, `${right} ›`]]) { box(g, 1.02, .26, .05, M.dark, s * .72, 2.62, 0); face(g, signDisplay(text, "#bfefff", 88), .98, .167, s * .72, 2.62, .031, 1.3); } };
  hang(PAIR_A + 1.75, 0, "Reception", "Comms"); hang(PAIR_A - 1.75, Math.PI, "Comms", "Reception"); hang(PAIR_B + 1.75, 0, "Crew deck", "Armory"); hang(PAIR_B - 1.75, Math.PI, "Armory", "Crew deck");
  { const g = group(corridor, 0, 0, -L + .3); box(g, 1.7, .26, .05, M.dark, 0, 2.79, -.02); face(g, signDisplay("LFG HANGAR", "#7fe3ff"), 1.4, .238, 0, 2.79, .01, 1.4); }

  // ================= Compartments =================
  const spots = { engine: [scene, DX, Z - .4, 0, .4, true], reception: [corridor, -HALF, PAIR_A, Math.PI / 2], comms: [corridor, HALF, PAIR_A, -Math.PI / 2], crew: [corridor, -HALF, PAIR_B, Math.PI / 2], armory: [corridor, HALF, PAIR_B, -Math.PI / 2], lfg: [corridor, 0, -L, 0, 0, true] };
  const doors = {}, room = {};
  scene.updateMatrixWorld(true);
  for (const [id, [parent, x, z, ry, front, narrow]] of Object.entries(spots)) {
    // doors stand in the scene, not inside the corridor, so hiding a compartment never hides its door
    const p = parent.localToWorld(v3(x, 0, z)), turn = ry + parent.rotation.y;
    doors[id] = makeDoor(kit, steam, scene, p.x, p.z, turn, rooms[id].name, front, narrow);
    const r = room[id] = buildRoom(kit, sky, id, rooms[id].name, rooms[id].boards.map(b => b && displays[b]));
    r.group.position.set(p.x, 0, p.z); r.group.rotation.y = turn; r.group.userData.keep = true; scene.add(r.group);
    rooms[id].boards.forEach((b, i) => { if (b) boards[b] = { ...r.boards[["fl", "fr", "l", "r"][i]], zone: id }; });
  }

  // ================= Lights =================
  // Their number never changes (that would recompile every shader): one set follows the visitor from compartment to compartment.
  const lights = group(scene), hall = group(scene, -DX, 0, Z - .4, .2);
  const rect = (p, c, i, w, h, pos, to) => { const l = new THREE.RectAreaLight(c, i, w, h); l.position.copy(pos); p.add(l); p.updateWorldMatrix(true, true); l.lookAt(p.localToWorld(to.clone())); };
  const point = (p, c, i, x, y, z, d = 8) => { const l = new THREE.PointLight(c, i, d, 2); l.position.set(x, y, z); p.add(l); return l; };
  const spot = (c, i, from, to, a) => { const l = new THREE.SpotLight(c, i, 30, a, .7, 2); l.position.copy(from); l.target.position.copy(to); l.castShadow = true; l.shadow.mapSize.set(2048, 2048); l.shadow.bias = -.0006; l.shadow.normalBias = .03; l.shadow.radius = 5; lights.add(l, l.target); return l; };
  scene.add(new THREE.HemisphereLight(0x5a4bb0, 0x120a30, .9));
  for (const x of [-1.5, 1.5]) rect(lights, VIOLET, 9, .3, 9, v3(x, HT - .3, -.5), v3(x, 0, -.501));
  spot(0xb9a9ff, 55, v3(0, 3.7, 2.5), v3(0, .8, -5), 1.05);
  for (const x of [-4.6, 4.6]) { point(lights, 0x7a5cff, 14, x, 3.1, -3.2); point(lights, 0x7a5cff, 12, x, 3.1, .3); }
  for (const x of [-3.6, 3.6]) point(lights, 0x8a6bff, 34, x, 3, 4.6, 13);
  [-3.8, -10.4, -16.4, -22.4].forEach((z, i) => point(hall, i % 2 ? 0x8f9dff : 0x9a86ff, 15, .3, 2.5, z, 9));
  const pool = Array.from({ length: 4 }, () => point(lights, 0xffffff, 0, 0, -20, 0)), down = spot(CYAN, 0, v3(-3.1, 2.2, -6.5), v3(-2, 0, -2), .6);
  /** Moves the travelling lights into a compartment (null switches them off). */
  const light = id => {
    const t = id && room[id].theme, w = p => room[id].group.localToWorld(p.clone());
    pool.forEach((l, i) => { const q = t?.lights[i]; l.userData.full = q?.intensity ?? 0; l.intensity = l.userData.full; if (q) { l.color.set(q.color); l.distance = q.distance; l.position.copy(w(v3(q.x, q.y, q.z))); } });
    down.userData.full = down.intensity = t?.spot.intensity ?? 0; if (t) { down.color.set(t.spot.color); down.position.copy(w(t.spot.from)); down.target.position.copy(w(t.spot.to)); }
  };
  const dim = id => { const k = room[id].theme.level?.value ?? 1; for (const l of [...pool, down]) l.intensity = l.userData.full * k; };

  boards[D[0]].screen.userData.keep = true; bake(corridor); bake(deck);
  scene.updateMatrixWorld(true);
  return { deck, corridor, room, doors, boards, map, plan, displays, steam, light, dim, deckPane, viewPane, kit };
}
