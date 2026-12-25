// Neon cursors. The hot point of every arrow is its outer tip, so it also works right at the edge of the window.
const S = 48;
const svg = (body, x, y, fallback, color = "#33d0ff") => {
  const s = `<svg xmlns="http://www.w3.org/2000/svg" width="${S}" height="${S}" viewBox="0 0 48 48" fill="none" stroke-linejoin="round" stroke-linecap="round">`
    + `<g stroke="#07060f" stroke-width="7">${body}</g><g stroke="${color}" stroke-width="5" opacity=".45">${body}</g><g stroke="#fff" stroke-width="2" fill="${color}" fill-opacity=".55">${body}</g></svg>`;
  return `url("data:image/svg+xml,${encodeURIComponent(s)}") ${x} ${y}, ${fallback}`;
};
const arrow = "M24 4 42 23 31 23 31 40 17 40 17 23 6 23Z", turned = a => `<g transform="rotate(${a} 24 24)"><path d="${arrow}"/></g>`;
export const cursors = {
  forward: svg(turned(0), 24, 5, "n-resize"), back: svg(turned(180), 24, 43, "s-resize", "#9270ff"),
  left: svg(turned(-90), 5, 24, "w-resize"), right: svg(turned(90), 43, 24, "e-resize"),
  hand: svg('<path d="M17 26V8a3.500 3.500 0 0 1 7 0v11a3.300 3.300 0 0 1 6.500 0v2a3.200 3.200 0 0 1 6 0v2a3 3 0 0 1 5.500 0v9c0 7-5 12-12 12h-4c-5 0-8-2-11-7L8 27c-2-4 3-7 6-3Z"/>', 20, 6, "pointer", "#ffbb33"),
  lens: svg('<circle cx="20" cy="20" r="13"/><path d="M30 30 43 43" fill="none"/>', 20, 20, "zoom-in", "#2bd69a"),
  lock: svg('<path d="M15 22v-7a9 9 0 0 1 18 0v7" fill="none"/><rect x="9" y="22" width="30" height="21" rx="4"/><path d="M24 30v6"/>', 24, 24, "not-allowed", "#ff5468"),
  idle: svg('<circle cx="24" cy="24" r="7" fill="none"/><path d="M24 9v6M24 33v6M9 24h6M33 24h6" fill="none"/>', 24, 24, "crosshair", "#6f5bb8"),
  walk: svg('<circle cx="24" cy="24" r="4"/><circle cx="24" cy="24" r="12" fill="none" stroke-dasharray="4 7"/>', 24, 24, "progress", "#6f5bb8")
};
