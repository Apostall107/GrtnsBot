// What the ship knows about the guild: rights and short summaries, read from the same API the site's own pages use.
// The site's sections: [title, permission], same names and permissions as allTabs in the site's app.js
export const sections = {
  home: ["Home", "member"], play: ["Groups", "member"], chars: ["My characters", "member"], achievements: ["Achievements", "member"], schedule: ["Calendar", "member"], roster: ["Guild roster", "member"],
  lfg: ["LFG", "lfg"], guild: ["Guild", "guild"],
  welcome: ["Welcome", "welcome"], roles: ["Role panels", "roles"], tickets: ["Tickets", "tickets"], voice: ["Temp Voice", "voice"], birthdays: ["Birthdays", "birthdays"],
  pages: ["Channel pages", "pages"], announce: ["Announcements", "announce"], content: ["Panels & posts", "content"], media: ["Media library", "media"],
  overview: ["Dashboard", "admin"], log: ["Log", "log"], settings: ["Settings", "settings"],
  access: ["Access", "access"], voicenow: ["Voice now", "access"], mascot: ["Mascot", "access"], armoryauto: ["Armory auto-update", "access"]
};
// Compartments and the sections inside them: far left, far right (with a desk), left wall, right wall
export const rooms = {
  deck: { name: "Main deck", boards: ["roster", "settings", "overview", "log"] },
  lfg: { name: "LFG hangar", boards: ["play", "lfg", "guild", null] },
  reception: { name: "Reception", boards: ["tickets", "welcome", null, null] },
  comms: { name: "Comms", boards: ["announce", "content", "pages", "media"] },
  crew: { name: "Crew deck", boards: ["home", "voice", "schedule", "birthdays"] },
  armory: { name: "Armory", boards: ["chars", "roles", "achievements", null] },
  engine: { name: "Engine room", boards: ["access", "armoryauto", "voicenow", "mascot"] }
};

/** `data[section]` is a summary: { nums: [[value, label, tone?]], rows: [{ name, value, dot?, bar? }], more?, spark?, empty? } */
export const live = { me: null, guild: null, online: false, data: {} };
/** The site's own page takes over: not logged in, no access, or the owner's "View as non-member". */
export class Outside extends Error {}

async function get(path) {
  const headers = { "X-Panel": "1" };
  if (localStorage.getItem("gb.viewAs") === "member") headers["X-View-As"] = "member";
  const res = await fetch(path, { headers, credentials: "same-origin" });
  if (!res.ok) throw Object.assign(new Error(`${path}: ${res.status}`), { status: res.status });
  return res.json();
}

/** Who is on board and what they may open. Throws when the site does not answer. */
export async function connect() {
  const me = await get("/api/me").catch(e => { throw e.status === 401 ? new Outside() : e; });
  if (!me.allowed || me.isOwner && localStorage.getItem("gb.viewAs") === "guest") throw new Outside();
  const { guilds, connection } = await get("/api/guilds"), saved = localStorage.getItem("gb.guild");
  live.me = me; live.guild = guilds.find(g => g.id === saved) ?? guilds[0] ?? null; live.online = connection === "Connected"; live.data = {};
}
/** The site's own "View as member" switch: rights are checked by the server, not here. */
export async function setView(member) { localStorage.setItem("gb.viewAs", member ? "member" : ""); await connect(); }

export function canSee(section) {
  const need = sections[section][1], { me, guild } = live;
  if (!me || !guild) return false;
  if (need === "member") return guild.isMember;
  if (need === "admin") return me.isAdmin;
  if (need === "content") return me.permissions.includes("texts") || me.permissions.includes("posts");
  return me.permissions.includes(need);
}
export const canEnter = room => room === "deck" || rooms[room].boards.some(s => s && canSee(s));

// ---- summaries ----
const time = new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit" }), weekday = new Intl.DateTimeFormat("en-GB", { weekday: "short" }), date = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short" });
const days = at => Math.round((new Date(at).setHours(0, 0, 0, 0) - new Date().setHours(0, 0, 0, 0)) / 864e5);
const when = at => { if (!at) return "No time set"; const n = days(at); return `${n === 0 ? "Today" : n === 1 ? "Tomorrow" : n > 1 && n < 7 ? weekday.format(at) : date.format(at)}, ${time.format(at)}`; };
const ago = at => { const m = Math.max(0, Date.now() - at) / 6e4; return m < 60 ? `${Math.floor(m)} min ago` : m < 2880 ? `${Math.floor(m / 60)} h ago` : `${Math.floor(m / 1440)} days ago`; };
const plain = s => (s ?? "").replace(/<a?:\w+:\d+>|[#*_`>~]/g, "").trim();
const firstLine = s => plain((s ?? "").split("\n").find(x => plain(x)) ?? "");
const n = (count, one, many = one + "s") => `${count} ${count === 1 ? one : many}`;
const sum = (list, f) => list.reduce((a, x) => a + f(x), 0);
const fill = g => ({ name: g.activity, value: `${g.filled} / ${g.size}`, bar: g.filled / g.size, dot: g.filled >= g.size ? "ok" : "acc" });
const byStart = list => [...list].sort((a, b) => (a.startsAt ?? Infinity) - (b.startsAt ?? Infinity));
const PERMS = { lfg: "LFG", guild: "Guild", tickets: "Tickets", voice: "Voice", welcome: "Welcome", roles: "Roles", texts: "Texts", posts: "Posts", announce: "Announcements", pages: "Pages", media: "Media", birthdays: "Birthdays", log: "Log", settings: "Settings" };

// section → [addresses it reads (shared ones are asked once), how to turn the answers into a summary]
const summaries = {
  home: [["/me/home", "/me/summary"], (h, s) => ({ nums: [[h.groups.length, "my groups"], [s.voiceRooms, "voice rooms"]], empty: "No groups yet",
    rows: h.groups.map(g => ({ name: g.activity, value: when(g.startsAt), dot: g.status === "reserve" ? "warn" : "ok" })) })],
  play: [["/me/groups"], ({ groups }) => ({ nums: [[groups.length, "groups"], [groups.filter(g => g.filled < g.size).length, "recruiting", "cyan"]], rows: byStart(groups).map(fill), empty: "No groups right now" })],
  chars: [["/me/characters"], c => ({ nums: [[c.characters.length, "characters"], [Math.max(0, ...c.characters.map(x => x.gs ?? 0)) || "–", "best gear score", "cyan"]], empty: "Add your first character",
    rows: c.characters.map(x => ({ name: x.name, value: [x.classRole?.name, x.gs].filter(Boolean).join(" · ") || "No class", dot: x.classRole?.color ?? "acc" })) })],
  achievements: [["/me/achievements"], a => ({ nums: [[a.achievements.filter(x => x.unlocked).length, `of ${a.total} unlocked`], [a.points, "points", "warn"]], empty: "Nothing unlocked yet",
    rows: a.leaderboard.slice(0, 5).map(x => ({ name: `${x.rank}. ${x.member.name}`, value: n(x.points, "point"), dot: x.me ? "warn" : "off" })) })],
  schedule: [["/me/groups"], ({ groups }) => { const g = byStart(groups).filter(x => x.startsAt); return { nums: [[g.filter(x => days(x.startsAt) === 0).length, "today"], [g.filter(x => days(x.startsAt) < 7).length, "in 7 days", "cyan"]], rows: g.map(x => ({ name: x.activity, value: when(x.startsAt), dot: days(x.startsAt) === 0 ? "ok" : "acc" })), empty: "Nothing planned" }; }],
  roster: [["/me/guild"], r => {
    const by = new Map(); for (const { classRole: c } of r.roster) if (c) by.set(c.name, { name: c.name, color: c.color, count: (by.get(c.name)?.count ?? 0) + 1 });
    return { nums: [[r.roster.length, "characters"], [new Set(r.roster.map(x => x.member.id)).size, "players", "cyan"]], empty: "No characters yet", split: [...by.values()].sort((a, b) => b.count - a.count),
      rows: [...r.roster].sort((a, b) => (b.gs ?? 0) - (a.gs ?? 0)).slice(0, 5).map(x => ({ name: x.character, value: x.gs ? `GS ${x.gs}` : "–", dot: x.classRole?.color ?? "off" })) };
  }],
  lfg: [["/lfg/groups", "/lfg/recurring"], (g, r) => ({ nums: [[g.length, "active groups"], [`${Math.round(100 * sum(g, x => x.filled) / Math.max(1, sum(g, x => x.size)))}%`, "of places taken", "cyan"]], rows: byStart(g).map(fill), empty: "No groups right now", more: r.length ? `${n(r.filter(x => x.enabled).length, "recurring group")} on` : null })],
  guild: [["/guild/attendance?days=30"], a => { const came = sum(a.rows, x => x.came), missed = sum(a.rows, x => x.noShow); return { nums: [[a.groups, "groups in 30 days"], [came + missed ? `${Math.round(100 * came / (came + missed))}%` : "–", "attendance", "ok"]], empty: "No past groups yet",
    rows: [...a.rows].sort((x, y) => y.came - x.came).slice(0, 5).map(x => ({ name: x.member.name, value: `${x.came} of ${x.groups}`, bar: x.came / Math.max(1, x.groups), dot: "ok" })) }; }],
  welcome: [["/welcome"], w => ({ nums: [[w.server.members, "members"]], rows: [{ name: "Greeting in the channel", on: !!(w.channelId && w.channel.enabled) }, { name: "Greeting by message", on: w.dm.enabled }, { name: "Application button", on: w.applyButton }, { name: "Role on joining", value: w.autoRoleMode === "off" ? "Off" : w.autoRoles.map(r => r.name).join(", ") || "None", dot: w.autoRoleMode === "off" ? "off" : "ok" }] })],
  roles: [["/roles/panels"], ({ panels }) => ({ nums: [[panels.length, panels.length === 1 ? "role panel" : "role panels"], [sum(panels, p => p.bindings.length), "roles to pick", "cyan"]], empty: "No role panels yet", rows: panels.map(p => ({ name: plain(p.title), value: p.channel ? `#${p.channel}` : "Not posted", dot: p.channel ? "ok" : "warn" })) })],
  tickets: [["/tickets/open"], t => { const open = t.filter(x => !x.inactiveAt).sort((a, b) => b.createdAt - a.createdAt); return { nums: [[open.length, "open tickets", open.length ? "warn" : "ok"]], rows: open.map(x => ({ name: x.applicant.name, value: ago(x.createdAt), dot: x.approvedBy ? "ok" : "warn" })), empty: "Nobody is waiting" }; }],
  voice: [["/voice/rooms"], r => ({ nums: [[r.length, "rooms"], [sum(r, x => x.inside.length), "people inside", "cyan"]], rows: r.map(x => ({ name: x.name, value: `${x.inside.length}${x.limit ? ` / ${x.limit}` : ""}${x.locked ? " · locked" : ""}`, dot: x.locked ? "bad" : "ok" })), empty: "No rooms right now" })],
  birthdays: [["/birthdays"], b => { const p = [...b.people].filter(x => x.inDays !== null).sort((x, y) => x.inDays - y.inDays); return { nums: [[b.count, "birthdays"], [p.filter(x => x.inDays <= 30).length, "in 30 days", "cyan"]], empty: "No birthdays yet",
    rows: p.slice(0, 5).map(x => ({ name: x.member.name, value: x.inDays === 0 ? "Today" : x.inDays === 1 ? "Tomorrow" : `in ${x.inDays} days`, dot: x.inDays <= 1 ? "warn" : "acc" })) }; }],
  pages: [["/pages"], ({ pages }) => ({ nums: [[pages.length, "pages"], [pages.filter(p => p.published).length, "published", "ok"]], rows: pages.map(p => ({ name: p.name, value: p.published ? `#${p.channel}` : "Draft", dot: p.published ? "ok" : "warn" })), empty: "No pages yet" })],
  announce: [["/announce"], a => ({ nums: [[a.scheduled.length, "scheduled", "cyan"], [a.sent.length, "sent"]], empty: "Nothing planned", rows: [...a.scheduled.map(x => ({ name: firstLine(x.content), value: when(x.sendAt), dot: "cyan" })), ...a.sent.map(x => ({ name: firstLine(x.content), value: ago(x.sentAt), dot: "ok" }))] })],
  content: [["/texts", "/posts/panels"], (t, p) => ({ nums: [[t.length, "texts"], [sum(p ?? [], x => x.messages.length), "panels posted", "cyan"]], rows: t.map(x => ({ name: x.name, value: x.title || x.description ? "Own text" : "Standard text", dot: x.title || x.description ? "ok" : "off" })) })],
  media: [["/media"], m => ({ nums: [[m.items.length, m.items.length === 1 ? "picture" : "pictures"]], rows: m.items.map(x => ({ name: x.name, value: `${x.gif ? "GIF, " : ""}${x.width} × ${x.height}`, dot: "cyan" })), empty: m.channelId ? "No pictures yet" : "No media channel set" })],
  overview: [["/me/summary", "/dashboard?days=30"], (s, d) => ({ nums: [[d.members.now, "members"], [d.members.active7, "active this week", "ok"]], spark: d.members.series.map(x => x.members), sparkLabel: "30 days",
    rows: [{ name: "Bot", value: live.online ? "Online" : "Offline", dot: live.online ? "ok" : "bad" }, { name: "Open tickets", value: String(s.openTickets), dot: s.openTickets ? "warn" : "ok" }, { name: "Groups recruiting", value: String(s.recruiting), dot: "cyan" }] })],
  log: [["/log?take=5"], l => ({ nums: [], rows: l.entries.map(x => ({ name: x.action, value: `${x.actorName}, ${ago(x.at)}`, dot: x.source === "site" ? "acc" : "cyan" })), empty: "Nothing recorded yet" })],
  settings: [["/member-roles", "/dm-prefs", "/lfg/prefs"], (r, dm, p) => ({ nums: [[Object.values(dm).filter(Boolean).length, `of ${Object.keys(dm).length} messages on`]],
    rows: [{ name: "Member role", value: r.map(x => x.name).join(", ") || "Not set", dot: r.length ? "ok" : "warn" }, { name: "Moved into the group", on: dm.lfgPromoted }, { name: "Ticket result", on: dm.ticketResult }, { name: "New group", on: dm.lfgNewGroup }, ...(p ? [{ name: "Ready check", on: p.readyCheck }] : [])] })],
  access: [["/api/access"], a => ({ nums: [[a.grants.length, "people with access"]], empty: "Only the owner", rows: [{ name: a.owner?.name ?? "Owner", value: "Owner", dot: "warn" }, ...a.grants.map(g => ({ name: g.user.name, value: g.permissions.length > 2 ? n(g.permissions.length, "section") : g.permissions.map(p => PERMS[p] ?? p).join(", "), dot: "acc" }))] })],
  voicenow: [["/voice-now"], v => ({ nums: [[v.total, "in voice now", "ok"], [v.channels.length, "channels"]], rows: v.channels.map(c => ({ name: c.name, value: n(c.users.length, "person", "people"), dot: c.tempRoom ? "acc" : "cyan" })), empty: "Nobody is talking" })],
  mascot: [["/me/achievements"], a => { const every = live.guild.mascotSeconds; return { nums: [[a.caught, "robots caught"], [a.escaped, "got away", "bad"]], rows: [{ name: "Flying robot", value: every ? `Every ${every < 60 ? `${every} s` : `${Math.round(every / 60)} min`}` : "Off", dot: every ? "ok" : "off" }, ...a.spells.filter(s => s.count).sort((x, y) => y.count - x.count).slice(0, 4).map(s => ({ name: s.name, value: n(s.count, "time"), dot: "acc" }))] }; }],
  armoryauto: [["/armory-auto"], a => ({ nums: [[a.on ? "On" : "Off", "automatic update", a.on ? "ok" : "mut"]], rows: [{ name: "Starts at", value: a.time, dot: "cyan" }, { name: "Repeats", value: `Every ${a.hours} h`, dot: "cyan" }, { name: "Last run", value: a.lastRun ? ago(a.lastRun) : "Never", dot: a.lastRun ? "ok" : "off" }, ...(a.on && a.next ? [{ name: "Next run", value: when(a.next), dot: "acc" }] : [])] })]
};

/** Loads the summaries of these sections. A failed one is marked and does not stop the rest. */
export async function refresh(ids) {
  const { guild } = live, asked = new Map(); if (!guild) return;
  const ask = p => { if (!asked.has(p)) asked.set(p, get(p.startsWith("/api") ? p : `/api/guilds/${guild.id}${p}`)); return asked.get(p); };
  const results = {};
  await Promise.all(ids.filter(canSee).map(async id => {
    const [paths, sum] = summaries[id];
    try {
      const [first, ...rest] = paths.map(ask);
      results[id] = sum(await first, ...await Promise.all(rest.map(p => p.catch(() => null))));
    } catch (e) { console.warn(`Summary of ${id}:`, e.message); results[id] = { failed: true, nums: [], rows: [] }; }
  }));
  // the visitor may have switched the view while the answers were on their way
  if (live.guild === guild) Object.assign(live.data, results);
}
