// Bundles the ship (three.js, textures, sounds) into Web/wwwroot/ship; the bot embeds that folder in its exe.
import { build } from "esbuild";
import { copyFileSync, mkdirSync, rmSync } from "node:fs";

const out = "../Web/wwwroot/ship";
rmSync(out, { recursive: true, force: true }); mkdirSync(out, { recursive: true });
await build({
  entryPoints: { ship: "src/game.js" }, outdir: out, bundle: true, format: "esm", target: "es2022", minify: true, legalComments: "inline",
  loader: { ".jpg": "file", ".ogg": "file" }, assetNames: "assets/[name]-[hash]", publicPath: "/ship", logLevel: "info"
});
for (const file of ["index.html", "ship.css"]) copyFileSync(`src/${file}`, `${out}/${file}`);
