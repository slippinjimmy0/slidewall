// Slide templates for slideshows built on the control page. Used in two places:
// the editor (index.html) draws previews with it, and SlideWall's hidden renderer (made.html) draws the
// pictures the screens show. Every slide is laid out at 1920×1080 and scaled down for previews.
(() => {
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

// ---------- numbers ----------
// Takes what people type or paste from Excel: "1,234", "$1,234.50", "21.9%", "(12)", "-3".
function num(v) {
  const t = String(v ?? '').trim().replace(/\s+/g, '');
  if (!t || !/^\(?[-−–+]?\$?[-−–]?(\d[\d,]*)?(\.\d+)?%?\)?$/.test(t) || !/\d/.test(t)) return null;
  const neg = /^\(.*\)$/.test(t) || /^[-−–]|^\$[-−–]/.test(t);
  const n = parseFloat(t.replace(/[^0-9.]/g, ''));
  return Number.isFinite(n) ? (neg ? -n : n) : null;
}
// How to write the numbers: from the format picked, or from how they were typed.
function numberStyle(cells, format) {
  const typed = cells.map(c => String(c ?? '').trim()).filter(c => num(c) !== null);
  const f = format && format !== 'auto' ? format
    : typed.some(c => c.includes('%')) ? 'percent' : typed.some(c => c.includes('$')) ? 'money' : 'number';
  const decimals = Math.min(2, Math.max(0, ...typed.map(c => (/\.(\d+)/.exec(c.replace(/[^0-9.]/g, '')) || [, ''])[1].length)));
  return { f, d: decimals };
}
// A value as it goes on a slide: as typed (keeps "+12.4%"), unless a number format was picked.
const shown = (raw, n, st, format) => !format || format === 'auto' ? String(raw ?? '').trim() : fmt(n, st);
function fmt(n, st) {
  if (n === null || n === undefined) return '';
  const s = Math.abs(n).toLocaleString('en-US', { minimumFractionDigits: st.d, maximumFractionDigits: st.d });
  const sign = n < 0 ? '-' : '';
  return st.f === 'money' ? `${sign}$${s}` : st.f === 'percent' ? `${sign}${s}%` : sign + s;
}
// Round chart scale steps (1, 2, 2.5, 5 × 10ⁿ).
function scale(lo, hi, count = 5) {
  if (lo === hi) { hi = lo + (lo === 0 ? 1 : Math.abs(lo) * .2); }
  const raw = (hi - lo) / count, mag = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 2, 2.5, 5, 10].map(m => m * mag).find(s => s >= raw - 1e-12);
  const a = Math.floor(lo / step + 1e-9) * step, b = Math.ceil(hi / step - 1e-9) * step;
  const ticks = []; for (let v = a; v <= b + step / 2; v += step) ticks.push(+v.toFixed(10));
  return { lo: a, hi: b, ticks };
}
const ymd = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
// The followed teams' upcoming games (from Live info), for One day slides. Fetched once a minute at most.
let gamesCache = null, gamesAt = 0;
async function teamGames() {
  if (gamesCache && Date.now() - gamesAt < 60000) return gamesCache;
  try { const d = await (await fetch('/live/data', { credentials: 'same-origin' })).json(); gamesCache = d.agendaGames || []; gamesAt = Date.now(); }
  catch { gamesCache = gamesCache || []; }
  return gamesCache;
}
const rowsWith = (rows, cols) => (rows || []).filter(r => r && r.slice(0, cols).some(c => String(c ?? '').trim() !== ''));

// ---------- look ----------
const CSS = `
@font-face { font-family: "SW Inter"; src: url(/live/fonts/Inter.ttf) format("truetype"); font-weight: 100 900; }
@font-face { font-family: "SW Nunito"; src: url(/live/fonts/Nunito.ttf) format("truetype"); font-weight: 200 1000; }
@font-face { font-family: "SW Oswald"; src: url(/live/fonts/Oswald.ttf) format("truetype"); font-weight: 200 700; }
@font-face { font-family: "SW Lora"; src: url(/live/fonts/Lora.ttf) format("truetype"); font-weight: 400 700; }
.swslide { position: absolute; left: 0; top: 0; width: 1920px; height: 1080px; overflow: hidden; transform-origin: 0 0;
  --body: "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif; --display: var(--body); --quote: Georgia, "Times New Roman", serif;
  font-family: var(--body); color: var(--ink); background: var(--bg); -webkit-font-smoothing: antialiased; text-align: left; line-height: 1.25; }
.swslide * { box-sizing: border-box; margin: 0; padding: 0; }
.swslide[data-font=modern] { --body: "SW Inter", "Segoe UI", sans-serif; }
.swslide[data-font=friendly] { --body: "SW Nunito", "Segoe UI", sans-serif; }
.swslide[data-font=bold] { --display: "SW Oswald", "Segoe UI", sans-serif; }
.swslide[data-font=classic] { --display: "SW Lora", Georgia, serif; --quote: "SW Lora", Georgia, serif; }
.swslide[data-look=light] { --bg: #f4f5f8; --panel: #ffffff; --ink: #172033; --muted: #5d6678; --line: #dfe3ea; --hi: var(--accent); --shadow: 0 4px 18px rgba(23,32,51,.07);
  --s1: var(--accent); --s2: #33435c; --s3: #a3adbd; --good: #18864b; --bad: #c8372d; }
.swslide[data-look=dark] { --bg: #0e1828; --panel: rgba(255,255,255,.06); --ink: #f3f6fa; --muted: #a5b1c4; --line: rgba(255,255,255,.13); --hi: var(--accent); --shadow: none;
  --s1: var(--accent); --s2: #d5deeb; --s3: #7f8ca2; --good: #4ade80; --bad: #f87171; }
/* Same as Live info: the colors come from the Live info theme (set on the element by render()). */
.swslide[data-look=theme] { --hi: var(--accent); --s1: var(--accent); --s2: var(--soft); --s3: color-mix(in srgb, var(--muted) 60%, var(--bg)); }
.swslide[data-look=theme][data-tone=light] { --panel: #ffffff; --line: rgba(20,33,61,.12); --shadow: 0 4px 18px rgba(20,33,61,.07); --good: #15803d; --bad: #dc2626;
  background: radial-gradient(55% 60% at 12% 18%, color-mix(in srgb, var(--accent) 10%, transparent), transparent 70%), linear-gradient(160deg, var(--bg2) 0%, var(--bg) 70%); }
.swslide[data-look=theme][data-tone=dark] { --panel: rgba(255,255,255,.07); --line: rgba(255,255,255,.12); --shadow: none; --good: #4ade80; --bad: #f87171;
  background: radial-gradient(55% 60% at 12% 18%, color-mix(in srgb, var(--accent) 18%, transparent), transparent 70%), linear-gradient(160deg, var(--bg2) 0%, var(--bg) 75%); }
.swslide[data-look=color] { --bg: var(--accent); --panel: rgba(255,255,255,.14); --ink: #ffffff; --muted: rgba(255,255,255,.82); --line: rgba(255,255,255,.28); --hi: #ffffff; --shadow: none;
  --s1: #ffffff; --s2: rgba(255,255,255,.62); --s3: rgba(255,255,255,.36); --good: #ffffff; --bad: #ffffff; }
.swslide[data-look=color] { background: radial-gradient(120% 120% at 0% 0%, color-mix(in srgb, var(--accent) 80%, #fff) 0%, var(--accent) 55%, color-mix(in srgb, var(--accent) 82%, #000) 100%); }
.swslide[data-look=dark] { background: radial-gradient(120% 120% at 0% 0%, #17263d 0%, #0e1828 60%); }
.swslide .pad { position: absolute; inset: 0; padding: 78px 96px 70px; display: flex; flex-direction: column; }
.swslide .head { display: flex; align-items: flex-start; gap: 40px; margin-bottom: 44px; flex: none; }
.swslide .head .tt { flex: 1; min-width: 0; }
.swslide .lbl { font-size: 27px; font-weight: 700; letter-spacing: .16em; text-transform: uppercase; color: var(--hi); margin-bottom: 12px; }
.swslide h1 { font-family: var(--display); font-size: 68px; font-weight: 700; line-height: 1.08; letter-spacing: -.01em; }
.swslide .logo { height: 76px; max-width: 300px; object-fit: contain; flex: none; }
.swslide[data-look=color] .logo, .swslide[data-look=dark] .logo { filter: brightness(0) invert(1); }
.swslide[data-look=light][data-logo=light] .logo, .swslide[data-tone=light][data-logo=light] .logo { filter: brightness(0); opacity: .82; }
.swslide[data-tone=dark][data-logo=dark] .logo { filter: brightness(0) invert(1); }
.swslide .legend { display: flex; gap: 34px; font-size: 28px; color: var(--muted); align-self: flex-end; flex: none; padding-bottom: 6px; }
.swslide .legend i { display: inline-block; width: 22px; height: 22px; border-radius: 6px; margin-right: 12px; vertical-align: -3px; }
.swslide .body { flex: 1; min-height: 0; position: relative; }
.swslide .empty { position: absolute; inset: 0; display: grid; place-items: center; color: var(--muted); font-size: 40px; text-align: center; }
/* title */
.swslide .titleslide { justify-content: center; align-items: center; text-align: center; }
.swslide .titleslide .lbl { font-size: 34px; margin-bottom: 26px; }
.swslide .titleslide h1 { font-size: 132px; max-width: 1650px; }
.swslide .titleslide .sub { font-size: 50px; color: var(--muted); margin-top: 34px; max-width: 1500px; white-space: pre-line; }
.swslide .titleslide .logo { position: absolute; top: 78px; right: 96px; }
.swslide .titleslide .rule { width: 120px; height: 8px; border-radius: 4px; background: var(--hi); margin: 44px auto 0; }
/* message */
.swslide .lines { position: absolute; inset: 0; font-size: 72px; overflow: hidden; display: flex; flex-direction: column; justify-content: center; }
.swslide .lines.top { justify-content: flex-start; }
.swslide .lines p { margin: 0 0 .5em; line-height: 1.25; white-space: pre-wrap; }
.swslide .lines p.b { padding-left: 1.15em; position: relative; }
.swslide .lines p.b::before { content: ""; position: absolute; left: .15em; top: .42em; width: .38em; height: .38em; border-radius: 50%; background: var(--hi); }
.swslide .lines p.gap { margin: 0 0 .35em; }
.swslide .lines.center { text-align: center; align-items: center; }
/* quote */
.swslide .quote { position: absolute; inset: 0; display: flex; flex-direction: column; justify-content: center; padding: 0 80px; }
.swslide .quote .mark { font-family: var(--quote); font-size: 300px; line-height: .6; height: 150px; color: var(--hi); }
.swslide .quote .q { font-family: var(--quote); font-size: 76px; line-height: 1.25; max-height: 640px; overflow: hidden; white-space: pre-wrap; }
.swslide .quote .who { font-size: 40px; color: var(--muted); margin-top: 44px; }
/* big numbers */
.swslide .tiles { position: absolute; inset: 0; display: grid; gap: 36px; }
.swslide .tile { background: var(--panel); border-radius: 28px; box-shadow: var(--shadow); padding: 44px 48px; display: flex; flex-direction: column; justify-content: center; min-width: 0; overflow: hidden; }
.swslide .tile .tl { font-size: 36px; color: var(--muted); font-weight: 600; }
.swslide .tile .tv { font-family: var(--display); font-weight: 700; line-height: 1.05; color: var(--hi); margin: 18px 0 10px; white-space: nowrap; font-variant-numeric: tabular-nums; }
.swslide .tile .tn { font-size: 32px; color: var(--muted); }
.swslide .tile .tn.up { color: var(--good); font-weight: 600; } .swslide .tile .tn.down { color: var(--bad); font-weight: 600; }
/* charts */
.swslide .chart { position: absolute; inset: 0; }
.swslide .axis { position: absolute; left: 0; right: 0; height: 0; border-top: 2px solid var(--line); }
.swslide .axis span { position: absolute; right: calc(100% + 18px); top: -18px; font-size: 26px; color: var(--muted); white-space: nowrap; font-variant-numeric: tabular-nums; }
.swslide .axis.zero { border-top-color: var(--muted); }
.swslide .goal { position: absolute; left: 0; right: 0; border-top: 4px dashed var(--ink); opacity: .75; z-index: 2; }
.swslide .goal span { position: absolute; left: calc(100% + 14px); top: -30px; font-size: 26px; font-weight: 700; line-height: 1.15; white-space: nowrap; }
.swslide .goal.v { top: 0; bottom: 0; left: auto; right: auto; border-top: 0; border-left: 4px dashed var(--ink); }
.swslide .goal.v span { bottom: auto; top: -46px; right: auto; left: -40px; white-space: nowrap; }
.swslide .cols { position: absolute; display: flex; }
.swslide .grp { flex: 1; display: flex; justify-content: center; align-items: flex-end; gap: 8px; position: relative; min-width: 0; }
.swslide .bar { position: absolute; border-radius: 10px 10px 0 0; }
.swslide .bar.neg { border-radius: 0 0 10px 10px; }
.swslide .bv { position: absolute; left: 50%; transform: translateX(-50%); font-weight: 700; white-space: nowrap; font-variant-numeric: tabular-nums; }
.swslide .names { position: absolute; display: flex; }
.swslide .names div { flex: 1; text-align: center; font-size: 28px; line-height: 1.15; padding: 0 6px; color: var(--ink); overflow: hidden; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; word-break: break-word; }
.swslide .hbars { position: absolute; inset: 0; display: grid; column-gap: 70px; }
.swslide .hrow { display: grid; grid-template-columns: var(--nw) 1fr; align-items: center; column-gap: 22px; min-height: 0; }
.swslide .hrow .hn { text-align: right; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.swslide .hrow .ht { position: relative; height: 100%; display: flex; flex-direction: column; justify-content: center; gap: 4px; }
.swslide .hrow .hb { position: relative; display: flex; align-items: center; min-height: 0; }
.swslide .hrow .hb i { display: block; height: 100%; border-radius: 0 8px 8px 0; flex: none; }
.swslide .hrow .hb b { margin-left: 14px; white-space: nowrap; font-variant-numeric: tabular-nums; }
/* top & bottom */
.swslide .tb { position: absolute; inset: 0; display: grid; grid-template-columns: 1fr 1fr; gap: 56px; }
.swslide .tbc { background: var(--panel); border-radius: 28px; box-shadow: var(--shadow); padding: 38px 44px; display: flex; flex-direction: column; min-height: 0; }
.swslide .tbc h2 { font-size: 40px; font-weight: 700; margin-bottom: 18px; display: flex; align-items: center; gap: 16px; }
.swslide .tbc h2 i { font-style: normal; display: grid; place-items: center; width: 54px; height: 54px; border-radius: 50%; font-size: 30px; color: #fff; }
.swslide .tbc.up h2 i { background: var(--good); } .swslide .tbc.down h2 i { background: var(--bad); }
.swslide[data-look=color] .tbc h2 i { background: rgba(255,255,255,.22); }
.swslide .tbr { flex: 1; display: grid; grid-template-columns: 70px 1fr auto; align-items: center; column-gap: 20px; border-top: 2px solid var(--line); min-height: 0; }
.swslide .tbr:first-of-type { border-top: 0; }
.swslide .tbr .rk { font-size: 30px; color: var(--muted); font-weight: 700; font-variant-numeric: tabular-nums; }
.swslide .tbr .nm { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.swslide .tbr .vl { font-family: var(--display); font-weight: 700; font-variant-numeric: tabular-nums; }
.swslide .tbc.up .vl { color: var(--good); } .swslide .tbc.down .vl { color: var(--bad); }
/* table */
.swslide table.t { width: 100%; border-collapse: separate; border-spacing: 0; background: var(--panel); border-radius: 24px; box-shadow: var(--shadow); overflow: hidden; }
.swslide table.t th { text-align: left; color: var(--muted); font-weight: 700; text-transform: uppercase; letter-spacing: .06em; border-bottom: 3px solid var(--line); }
.swslide table.t td { border-top: 2px solid var(--line); }
.swslide table.t tr:first-child td { border-top: 0; }
.swslide table.t th, .swslide table.t td { padding: .45em .8em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; max-width: 900px; }
.swslide table.t .n { text-align: right; font-variant-numeric: tabular-nums; }
.swslide table.t td:first-child { font-weight: 600; }
/* picture */
.swslide .pic { position: absolute; inset: 0; }
.swslide .pic img { width: 100%; height: 100%; object-fit: cover; display: block; }
.swslide .pic.contain { inset: 70px 96px 70px; }
.swslide .pic.contain img { object-fit: contain; }
.swslide .pic.withhead { top: 0; }
.swslide .cap { position: absolute; left: 0; right: 0; bottom: 0; padding: 120px 96px 64px; font-size: 54px; font-weight: 600; color: #fff; background: linear-gradient(transparent, rgba(0,0,0,.72)); white-space: pre-wrap; }
.swslide .cap.plain { position: static; background: none; color: var(--ink); padding: 26px 0 0; text-align: center; font-size: 46px; flex: none; }
.swslide .picwrap { flex: 1; min-height: 0; position: relative; }
.swslide .picwrap img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; }
.swslide .nopic { position: absolute; inset: 0; display: grid; place-items: center; font-size: 44px; color: var(--muted); border: 6px dashed var(--line); border-radius: 30px; }
/* one day */
.swslide .day { position: absolute; inset: 0; display: grid; grid-template-columns: 460px 1fr; gap: 64px; }
.swslide .dbox { background: var(--hi); color: #fff; border-radius: 32px; display: flex; flex-direction: column; justify-content: center; align-items: center; text-align: center; padding: 40px; }
.swslide[data-look=color] .dbox { background: rgba(255,255,255,.16); }
.swslide .dbox .dw { font-size: 52px; font-weight: 700; letter-spacing: .08em; text-transform: uppercase; opacity: .92; }
.swslide .dbox .dd { font-family: var(--display); font-size: 220px; font-weight: 800; line-height: 1; margin: 18px 0 8px; }
.swslide .dbox .dm { font-size: 56px; font-weight: 600; }
.swslide .dbox .dn { margin-top: 30px; font-size: 32px; font-weight: 700; background: rgba(255,255,255,.22); border-radius: 99px; padding: 6px 26px; }
.swslide .dmain { display: flex; flex-direction: column; justify-content: center; min-width: 0; gap: 34px; }
.swslide .dmain h1 { font-size: 92px; }
.swslide .dmain .lines { position: static; font-size: 58px; }
.swslide .dmain .lines p { margin-bottom: .35em; }
.swslide .games { display: flex; flex-direction: column; gap: 22px; }
.swslide .game { display: grid; grid-template-columns: 130px 1fr auto; align-items: center; gap: 30px; background: var(--panel); box-shadow: var(--shadow); border-radius: 26px; padding: 20px 34px; }
.swslide .game img, .swslide .game .ab { width: 130px; height: 110px; object-fit: contain; }
.swslide .game .ab { display: grid; place-items: center; font-size: 44px; font-weight: 800; color: var(--muted); }
.swslide .game .gv { font-size: 58px; font-weight: 700; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.swslide .game .gt { font-size: 46px; color: var(--muted); text-align: right; white-space: nowrap; }
.swslide .game .gt small { display: block; font-size: 32px; }
/* ranked list */
.swslide .rank { position: absolute; inset: 0; display: grid; grid-auto-flow: column; column-gap: 64px; }
.swslide .rrow { display: grid; grid-template-columns: auto 1fr auto; align-items: center; column-gap: 28px; border-bottom: 2px solid var(--line); min-height: 0; }
.swslide .rrow .rn { display: grid; place-items: center; border-radius: 50%; background: var(--panel); box-shadow: var(--shadow); font-weight: 800; font-variant-numeric: tabular-nums; color: var(--muted); }
.swslide .rrow.first .rn { background: var(--hi); color: #fff; }
.swslide[data-look=color] .rrow.first .rn { background: #fff; color: var(--accent); }
.swslide .rrow .rnm { min-width: 0; }
.swslide .rrow .rnm div { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-weight: 600; }
.swslide .rrow .rnm i { display: block; height: 12px; border-radius: 6px; background: var(--s1); opacity: .85; margin-top: 10px; }
.swslide .rrow .rv { font-family: var(--display); font-weight: 700; font-variant-numeric: tabular-nums; }
.swslide .rrow.first .rv { color: var(--hi); }
/* one big number */
.swslide .std { position: absolute; inset: 0; display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 80px; align-items: center; }
.swslide .std.solo { grid-template-columns: 1fr; text-align: center; }
.swslide .stdv { font-family: var(--display); font-weight: 800; color: var(--hi); line-height: 1; white-space: nowrap; text-align: center; }
.swslide .stdt { font-size: 64px; font-weight: 700; text-align: center; margin-top: 26px; }
.swslide .std .lines { position: static; font-size: 52px; }
.swslide .std .lines p { margin-bottom: .55em; }
/* shout-out */
.swslide .shout { position: absolute; inset: 0; display: grid; grid-template-columns: 640px 1fr; gap: 90px; align-items: center; padding: 0 120px; }
.swslide .shout.nophoto { grid-template-columns: 1fr; text-align: center; }
.swslide .ring { width: 640px; height: 640px; border-radius: 50%; padding: 18px; background: conic-gradient(from 200deg, var(--hi), color-mix(in srgb, var(--hi) 40%, transparent), var(--hi)); }
.swslide .ring img { width: 100%; height: 100%; border-radius: 50%; object-fit: cover; display: block; background: var(--panel); }
.swslide .shout .lbl { font-size: 36px; }
.swslide .shout .snm { font-family: var(--display); font-size: 140px; font-weight: 800; line-height: 1.02; margin: 10px 0 24px; }
.swslide .shout .swhat { font-size: 58px; font-weight: 700; color: var(--hi); }
.swslide .shout .smsg { font-size: 50px; color: var(--muted); margin-top: 36px; line-height: 1.35; white-space: pre-wrap; max-height: 340px; overflow: hidden; }
.swslide .confetti { position: absolute; inset: 0; pointer-events: none; }
.swslide .confetti i { position: absolute; width: 22px; height: 22px; border-radius: 5px; background: var(--hi); opacity: .35; }
/* live card */
.swslide iframe.live { position: absolute; inset: 0; width: 1920px; height: 1080px; border: 0; background: #0b1a33; pointer-events: none; }
.swslide .liveph { position: absolute; inset: 0; display: grid; place-items: center; background: #0e1828; color: #a5b1c4; font-size: 46px; text-align: center; }
`;

function ensureCss() {
  if (document.getElementById('sw-css')) return;
  const st = document.createElement('style'); st.id = 'sw-css'; st.textContent = CSS; document.head.appendChild(st);
}

// ---------- templates ----------
// fields drive the editor's form; grid columns: { name, num } (num: right-aligned numbers).
const FMT = { k: 'format', t: 'select', label: 'Numbers are', opts: [['auto', 'As typed'], ['number', 'Plain numbers'], ['money', 'Dollars ($)'], ['percent', 'Percent (%)']] };
const T = {
  title: {
    name: 'Title', desc: 'A big title, for the start of a slideshow or a new section',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. June 2027' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. Monthly numbers' },
      { k: 'sub', t: 'area', label: 'Under the title', rows: 2, ph: 'e.g. Leadership meeting' }],
    sample: () => ({ label: 'June 2027', title: 'Monthly numbers', sub: 'Leadership meeting' }),
  },
  message: {
    name: 'Message', desc: 'A heading and a few lines: news, reminders, an event, holiday hours',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Friday, Jan 1' }, { k: 'title', t: 'text', label: 'Heading', ph: 'e.g. New Year\'s Day' },
      { k: 'text', t: 'area', label: 'Lines (one per line)', rows: 6, ph: 'Regular store hours\nOnline orders open at 10 AM' },
      { k: 'bullets', t: 'select', label: 'Lines look like', opts: [['dots', '• Dots'], ['plain', 'Plain'], ['center', 'Plain, centered']] }],
    sample: () => ({ label: 'Friday, Jan 1', title: 'New Year\'s Day', text: 'Regular store hours\nOnline orders open at 10 AM\nThank you for a great year!', bullets: 'dots' }),
  },
  day: {
    name: 'One day', desc: "A date and what's happening: events, store hours, and your teams' games with logos",
    fields: [{ k: 'date', t: 'date', label: 'Day' }, { k: 'title', t: 'text', label: "What's happening (optional)", ph: 'e.g. Christmas Eve' },
      { k: 'text', t: 'area', label: 'Lines (one per line, optional)', rows: 4, ph: 'Stores close at 8 PM\nManagers Christmas party, 6:30 PM' },
      { k: 'games', t: 'select', label: "Our teams' games", opts: [['auto', 'Show them'], ['off', "Don't show them"]] },
      { k: 'after', t: 'select', label: 'When the day is over', opts: [['hide', 'Take it off'], ['keep', 'Keep showing it']] }],
    sample: () => ({ date: ymd(new Date(Date.now() + 864e5)), title: 'Christmas Eve', text: 'Stores close at 8 PM\nThank you for a great year!', games: 'auto', after: 'hide' }),
  },
  quote: {
    name: 'Quote', desc: 'A saying or a word from someone, in big type',
    fields: [{ k: 'text', t: 'area', label: 'Quote', rows: 4, ph: 'Whether you think you can, or you think you can\'t, you\'re right.' }, { k: 'who', t: 'text', label: 'Who said it', ph: 'Henry Ford' }],
    sample: () => ({ text: 'Whether you think you can, or you think you can\'t, you\'re right.', who: 'Henry Ford' }),
  },
  shoutout: {
    name: 'Shout-out', desc: 'A photo and a name: a job well done, an anniversary, a new manager',
    fields: [{ k: 'url', t: 'picture', label: 'Photo (optional)' }, { k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Shout-out' },
      { k: 'name', t: 'text', label: 'Name', ph: 'e.g. Maria Lopez' }, { k: 'what', t: 'text', label: 'For', ph: 'e.g. 10 years with us' },
      { k: 'text', t: 'area', label: 'A few words (optional)', rows: 3, ph: 'Thank you for everything you do!' }],
    sample: () => ({ label: 'Shout-out', name: 'Maria Lopez', what: '10 years with us', text: 'Thank you for everything you do!' }),
  },
  standard: {
    name: 'One big number', desc: 'A goal or a standard in huge type, with a few lines explaining it',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Our standard' }, { k: 'value', t: 'text', label: 'The number', ph: 'e.g. 1.5 / 48' },
      { k: 'title', t: 'text', label: 'What it is', ph: 'e.g. Dough' },
      { k: 'text', t: 'area', label: 'Lines (one per line, optional)', rows: 4, ph: 'Every walk-in has 1.5 days of dough at close\nMinimum shelf life is 48 hours' }],
    sample: () => ({ label: 'Our standard', value: '80%', title: 'Press-outs', text: 'Press out 80% of the day at open\nBurn off what is left at close' }),
  },
  numbers: {
    name: 'Big numbers', desc: 'Up to 6 numbers in tiles, each with a short note',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Week 24' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. This week at a glance' },
      { k: 'rows', t: 'grid', fixed: ['What', 'Number', 'Note (start with + or - to color it)'], max: 6, num: [1] }],
    sample: () => ({ label: 'Week 24', title: 'This week at a glance', rows: [['Sales', '$1,284,310', '+4.2% vs last year'], ['Orders', '61,452', '+1.8%'], ['Labor', '21.4%', '-0.6 pts']] }),
  },
  bars: {
    name: 'Bar chart', desc: 'Compare stores, markets or people. Up to 3 numbers each',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Period 12' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. Labor % by market' },
      { k: 'rows', t: 'grid', first: 'Name', series: 3, max: 80, num: [1, 2, 3] },
      FMT, { k: 'sort', t: 'select', label: 'Order', opts: [['', 'As entered'], ['desc', 'Highest first'], ['asc', 'Lowest first']] },
      { k: 'goal', t: 'text', label: 'Goal line (optional)', ph: 'e.g. 22%' }, { k: 'goalLabel', t: 'text', label: 'Goal line name', ph: 'Goal' }],
    sample: () => ({ label: 'Period 12', title: 'Labor % by market', cols: ['Name', 'Reported', 'Actual'], format: 'auto',
      rows: [['North', '21.9%', '22.6%'], ['South', '20.6%', '21.4%'], ['East', '21.4%', '21.9%'], ['West', '23.1%', '22.4%'], ['Metro', '22.2%', '23.4%']], goal: '22%', goalLabel: 'Goal' }),
  },
  topbottom: {
    name: 'Top & bottom', desc: 'Paste every store; it shows the best and the worst',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Week 24' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. Sales vs last year' },
      { k: 'rows', t: 'grid', fixed: ['Name', 'Number'], headEdit: [1], max: 200, num: [1] },
      FMT, { k: 'count', t: 'select', label: 'How many of each', opts: [['3', '3'], ['5', '5'], ['8', '8'], ['10', '10']] },
      { k: 'better', t: 'select', label: 'Best is', opts: [['high', 'The highest number'], ['low', 'The lowest number']] },
      { k: 'show', t: 'select', label: 'Show', opts: [['both', 'The top and the bottom'], ['top', 'Only the top'], ['bottom', 'Only the bottom']] }],
    sample: () => ({ label: 'Week 24', title: 'Sales vs last year', count: '5', better: 'high', cols: ['Name', 'Change'],
      rows: [['Store 101', '+12.4%'], ['Store 114', '+9.8%'], ['Store 122', '+8.1%'], ['Store 131', '+6.6%'], ['Store 108', '+5.9%'], ['Store 119', '+1.2%'],
        ['Store 103', '-2.1%'], ['Store 127', '-3.3%'], ['Store 110', '-4.0%'], ['Store 125', '-5.7%'], ['Store 116', '-8.2%']] }),
  },
  ranked: {
    name: 'Ranked list', desc: 'Number one on down, sorted for you (like sales by supervisor)',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Year to date' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. Sales by supervisor' },
      { k: 'rows', t: 'grid', fixed: ['Name', 'Number'], headEdit: [1], max: 60, num: [1] },
      FMT, { k: 'count', t: 'select', label: 'How many', opts: [['10', 'Top 10'], ['5', 'Top 5'], ['15', 'Top 15'], ['20', 'Top 20']] },
      { k: 'better', t: 'select', label: 'Number one is', opts: [['high', 'The highest number'], ['low', 'The lowest number']] }],
    sample: () => ({ label: 'Year to date', title: 'Sales by supervisor', count: '10', better: 'high', cols: ['Name', 'Sales'],
      rows: [['A. Smith', '$32,957'], ['B. Jones', '$24,527'], ['C. Lee', '$24,330'], ['D. Park', '$21,031'], ['E. Diaz', '$20,817'], ['F. Moore', '$20,486']] }),
  },
  line: {
    name: 'Line chart', desc: 'Weeks or months across, up to 3 lines (like this year vs last year)',
    fields: [{ k: 'label', t: 'text', label: 'Small line above', ph: 'e.g. Weekly sales' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. 2027 vs 2026 vs 2025' },
      { k: 'rows', t: 'grid', first: 'Week', series: 3, max: 120, num: [1, 2, 3] }, FMT],
    sample: () => ({ label: 'Weekly sales', title: 'This year vs last two', cols: ['Week', '2027', '2026', '2025'], format: 'money',
      rows: Array.from({ length: 24 }, (_, i) => [`Wk ${i + 1}`, i < 18 ? String(Math.round(1180 + 90 * Math.sin(i / 3) + i * 11)) : '', String(Math.round(1120 + 80 * Math.sin(i / 3 + .4) + i * 8)), String(Math.round(1060 + 70 * Math.sin(i / 3 + .9) + i * 6))]) }),
  },
  table: {
    name: 'Table', desc: 'Rows and columns, pasted from Excel',
    fields: [{ k: 'label', t: 'text', label: 'Small line above' }, { k: 'title', t: 'text', label: 'Title', ph: 'e.g. Store contests' },
      { k: 'rows', t: 'grid', table: 8, max: 30 }],
    sample: () => ({ title: 'Store contests', cols: ['Store', 'Manager', 'Sales', 'vs LY'], rows: [['Store 101', 'A. Smith', '$41,220', '+6.1%'], ['Store 114', 'B. Jones', '$39,870', '+4.4%'], ['Store 122', 'C. Lee', '$38,105', '+3.9%']] }),
  },
  picture: {
    name: 'Picture', desc: 'A photo or flyer, filling the screen or with a caption',
    fields: [{ k: 'url', t: 'picture', label: 'Picture' }, { k: 'title', t: 'text', label: 'Heading (optional)' }, { k: 'caption', t: 'text', label: 'Caption (optional)' },
      { k: 'fit', t: 'select', label: 'Fit', opts: [['cover', 'Fill the whole screen'], ['contain', 'Show the whole picture']] }],
    sample: () => ({ fit: 'contain' }),
  },
  live: {
    name: 'Live slide', desc: 'Weather, radar, news, scores… kept up to date on the screens',
    fields: [{ k: 'card', t: 'card', label: 'Card' }],
    sample: () => ({ card: 'weather' }),
  },
};

// ---------- drawing ----------
let SIZE = { w: 1728, h: 800 };   // room under the heading; measured before the charts are drawn
function head(s, L, extra = '') {
  const logo = L.logo ? `<img class="logo" src="/live/logo" alt="" onerror="this.remove()">` : '';
  if (!s.label && !s.title && !logo && !extra) return '';
  return `<div class="head"><div class="tt">${s.label ? `<div class="lbl">${esc(s.label)}</div>` : ''}${s.title ? `<h1>${esc(s.title)}</h1>` : ''}</div>${extra}${logo}</div>`;
}
const seriesCols = s => Math.max(1, Math.min(3, (s.cols?.length || 2) - 1));
const legend = (s, n) => n > 1 ? `<div class="legend">${Array.from({ length: n }, (_, i) => `<span><i style="background:var(--s${i + 1})"></i>${esc(s.cols?.[i + 1] || `Number ${i + 1}`)}</span>`).join('')}</div>` : '';

const titleSize = t => { const n = String(t || '').length; return n <= 16 ? 150 : n <= 24 ? 124 : n <= 36 ? 100 : n <= 60 ? 80 : 64; };
const draw = {
  title(s, L) {
    const logo = L.logo ? `<img class="logo" src="/live/logo" alt="" onerror="this.remove()">` : '';
    return `<div class="pad titleslide">${logo}${s.label ? `<div class="lbl">${esc(s.label)}</div>` : ''}<h1 style="font-size:${titleSize(s.title)}px">${esc(s.title || ' ')}</h1>
      <div class="rule"></div>${s.sub ? `<div class="sub">${esc(s.sub)}</div>` : ''}</div>`;
  },
  message(s, L) {
    const lines = String(s.text || '').split('\n');
    const style = s.bullets || 'dots';
    const ps = lines.map(l => l.trim() === '' ? '<p class="gap"></p>'
      : `<p class="${style === 'dots' ? 'b' : ''}">${esc(l.replace(/^\s*[-•*]\s+/, ''))}</p>`).join('');
    return `<div class="pad">${head(s, L)}<div class="body"><div class="lines fit ${style === 'center' ? 'center' : ''} ${s.title ? 'top' : ''}" data-min="26">${ps}</div></div></div>`;
  },
  quote(s, L) {
    return `<div class="pad">${L.logo ? head({}, L) : ''}<div class="body"><div class="quote"><div class="mark">“</div>
      <div class="q fit" data-min="34">${esc(s.text || '')}</div>${s.who ? `<div class="who">— ${esc(s.who)}</div>` : ''}</div></div></div>`;
  },
  numbers(s, L) {
    const rows = rowsWith(s.rows, 3).slice(0, 6);
    const n = rows.length;
    const cols = n <= 3 ? Math.max(1, n) : n === 4 ? 2 : 3;
    const size = n <= 1 ? 190 : n <= 3 ? 130 : 110;
    const tiles = rows.map(r => {
      const note = String(r[2] ?? '').trim();
      const cls = /^[+▲↑]/.test(note) ? 'up' : /^[-−–▼↓]/.test(note) ? 'down' : '';
      return `<div class="tile"><div class="tl">${esc(r[0])}</div><div class="tv fitw" style="font-size:${size}px">${esc(r[1])}</div>${note ? `<div class="tn ${cls}">${esc(note)}</div>` : ''}</div>`;
    }).join('');
    return `<div class="pad">${head(s, L)}<div class="body">${n ? `<div class="tiles" style="grid-template-columns:repeat(${cols},1fr);grid-auto-rows:${n <= 3 ? 'minmax(0,560px)' : '1fr'};align-content:center">${tiles}</div>` : '<div class="empty">Type the numbers on the left.</div>'}</div></div>`;
  },
  bars(s, L) {
    const k = seriesCols(s);
    let rows = rowsWith(s.rows, 1 + k).map(r => ({ name: r[0] ?? '', raw: r.slice(1, 1 + k), v: r.slice(1, 1 + k).map(num) }));
    if (s.sort === 'desc') rows.sort((a, b) => (b.v[0] ?? -Infinity) - (a.v[0] ?? -Infinity));
    if (s.sort === 'asc') rows.sort((a, b) => (a.v[0] ?? Infinity) - (b.v[0] ?? Infinity));
    const st = numberStyle([...rows.flatMap(r => r.raw), s.goal], s.format);
    const goal = num(s.goal);
    const vals = rows.flatMap(r => r.v).filter(v => v !== null);
    const body = !rows.length || !vals.length ? '<div class="empty">Type or paste the names and numbers on the left.</div>'
      : rows.length * k > 30 || rows.length > 14 ? hbars(rows, k, st, goal, s) : vbars(rows, k, st, goal, s);
    return `<div class="pad">${head(s, L, legend(s, k))}<div class="body">${body}</div></div>`;
  },
  topbottom(s, L) {
    const n = Number(s.count) || 5;
    const all = rowsWith(s.rows, 2).map(r => ({ name: r[0] ?? '', raw: r[1], v: num(r[1]) })).filter(r => r.v !== null);
    const st = numberStyle(all.map(r => r.raw), s.format);
    const high = (s.better || 'high') === 'high';
    all.sort((a, b) => high ? b.v - a.v : a.v - b.v);
    const show = s.show || 'both';
    const take = show === 'both' ? Math.min(n, Math.floor(all.length / 2) || all.length) : Math.min(n, all.length);
    let top = all.slice(0, take), bottom = all.length > take || show === 'bottom' ? all.slice(-take) : [];
    if (show === 'top') bottom = [];
    if (show === 'bottom') { top = []; bottom = bottom.slice().reverse(); }
    const fs = take <= 5 ? 46 : take <= 8 ? 38 : 32;
    const list = (arr, start) => arr.map((r, i) => `<div class="tbr" style="font-size:${fs}px"><span class="rk">#${start + i}</span><span class="nm">${esc(r.name)}</span><span class="vl">${esc(shown(r.raw, r.v, st, s.format))}</span></div>`).join('');
    const body = !all.length ? '<div class="empty">Paste every store and its number on the left. The best and worst are picked for you.</div>'
      : `<div class="tb" ${show !== 'both' ? 'style="grid-template-columns:minmax(0,1100px);justify-content:center"' : ''}>${top.length ? `<div class="tbc up"><h2><i>▲</i>Top ${take}</h2>${list(top, 1)}</div>` : ''}
         ${bottom.length ? `<div class="tbc down"><h2><i>▼</i>Bottom ${take}</h2>${show === 'bottom' ? bottom.map((r, i) => `<div class="tbr" style="font-size:${fs}px"><span class="rk">#${all.length - i}</span><span class="nm">${esc(r.name)}</span><span class="vl">${esc(shown(r.raw, r.v, st, s.format))}</span></div>`).join('') : list(bottom, all.length - take + 1)}</div>` : ''}</div>`;
    return `<div class="pad">${head(s, L)}<div class="body">${body}</div></div>`;
  },
  line(s, L) {
    const k = seriesCols(s);
    const rows = rowsWith(s.rows, 1 + k);
    const st = numberStyle(rows.flatMap(r => r.slice(1, 1 + k)), s.format);
    const series = Array.from({ length: k }, (_, j) => rows.map(r => num(r[1 + j])));
    const vals = series.flat().filter(v => v !== null);
    if (!rows.length || !vals.length) return `<div class="pad">${head(s, L)}<div class="body"><div class="empty">Paste the weeks (or months) and numbers on the left.</div></div></div>`;
    return `<div class="pad">${head(s, L, legend(s, k))}<div class="body">${lineChart(rows, series, st)}</div></div>`;
  },
  table(s, L) {
    const cols = Math.max(1, s.cols?.length || 3);
    const rows = rowsWith(s.rows, cols).slice(0, 30);
    const numeric = Array.from({ length: cols }, (_, c) => rows.length > 0 && rows.every(r => String(r[c] ?? '').trim() === '' || num(r[c]) !== null) && rows.some(r => String(r[c] ?? '').trim() !== ''));
    const fs = rows.length <= 6 ? 44 : rows.length <= 10 ? 36 : rows.length <= 14 ? 30 : rows.length <= 20 ? 24 : 19;
    const body = !rows.length ? '<div class="empty">Type or paste the table on the left.</div>'
      : `<table class="t" style="font-size:${fs}px"><thead><tr>${Array.from({ length: cols }, (_, c) => `<th class="${numeric[c] ? 'n' : ''}" style="font-size:${Math.round(fs * .62)}px">${esc(s.cols?.[c] || '')}</th>`).join('')}</tr></thead>
         <tbody>${rows.map(r => `<tr>${Array.from({ length: cols }, (_, c) => `<td class="${numeric[c] ? 'n' : ''}">${esc(r[c] ?? '')}</td>`).join('')}</tr>`).join('')}</tbody></table>`;
    return `<div class="pad">${head(s, L)}<div class="body">${body}</div></div>`;
  },
  picture(s, L) {
    const img = s.url ? `<img src="${esc(s.url)}" alt="">` : '';
    if ((s.fit || 'cover') === 'cover' && !s.title)
      return `<div class="pic">${img || '<div class="nopic">Choose a picture on the left.</div>'}</div>${s.caption ? `<div class="cap">${esc(s.caption)}</div>` : ''}`;
    return `<div class="pad">${head(s, L)}<div class="picwrap">${img || '<div class="nopic">Choose a picture on the left.</div>'}</div>${s.caption ? `<div class="cap plain">${esc(s.caption)}</div>` : ''}</div>`;
  },
  day(s, L) {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(s.date || '')) return `<div class="pad">${head({}, L)}<div class="body"><div class="empty">Pick the day on the left.</div></div></div>`;
    const d = new Date(s.date + 'T12:00'), today = ymd(new Date()), tomorrow = ymd(new Date(Date.now() + 864e5));
    const tag = s.date === today ? 'Today' : s.date === tomorrow ? 'Tomorrow' : '';
    const games = s.games === 'off' ? [] : (L.games || []).filter(g => ymd(new Date(g.date)) === s.date).slice(0, 4);
    const lines = String(s.text || '').split('\n').map(l => l.trim()).filter(Boolean);
    const logo = side => side.logo ? `<img src="${esc(side.logo)}" alt="">` : `<div class="ab">${esc(side.abbrev || '')}</div>`;
    const gm = games.map(g => {
      const us = g.home.id === g.teamId ? g.home : g.away, them = us === g.home ? g.away : g.home;
      const t = new Date(g.date).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
      return `<div class="game">${logo(us)}<div class="gv">${us === g.home ? 'vs' : 'at'} ${esc(them.name)}</div><div class="gt">${esc(t)}${g.tv ? `<small>${esc(g.tv)}</small>` : ''}</div></div>`;
    }).join('');
    const size = games.length > 2 || lines.length > 3 ? .8 : 1;
    return `<div class="pad">${L.logo ? head({}, L) : ''}<div class="body"><div class="day">
      <div class="dbox"><div class="dw">${esc(d.toLocaleDateString([], { weekday: 'long' }))}</div><div class="dd">${d.getDate()}</div><div class="dm">${esc(d.toLocaleDateString([], { month: 'long', year: 'numeric' }))}</div>${tag ? `<div class="dn">${tag}</div>` : ''}</div>
      <div class="dmain fit" data-min="20" style="zoom:${size}">${s.title ? `<h1>${esc(s.title)}</h1>` : ''}
        ${lines.length ? `<div class="lines">${lines.map(l => `<p class="b">${esc(l.replace(/^[-•*]\s+/, ''))}</p>`).join('')}</div>` : ''}
        ${gm ? `<div class="games">${gm}</div>` : ''}
        ${!s.title && !lines.length && !gm ? `<div class="empty" style="position:static;text-align:left">${s.games === 'off' ? 'Type what\'s happening on the left.' : 'No games that day. Type what\'s happening on the left.'}</div>` : ''}</div>
    </div></div></div>`;
  },
  ranked(s, L) {
    const n = Number(s.count) || 10;
    const all = rowsWith(s.rows, 2).map(r => ({ name: r[0] ?? '', raw: r[1], v: num(r[1]) })).filter(r => r.v !== null);
    const st = numberStyle(all.map(r => r.raw), s.format);
    const high = (s.better || 'high') === 'high';
    all.sort((a, b) => high ? b.v - a.v : a.v - b.v);
    const rows = all.slice(0, n);
    if (!rows.length) return `<div class="pad">${head(s, L)}<div class="body"><div class="empty">Paste the names and numbers on the left. They're put in order for you.</div></div></div>`;
    const cols = rows.length > 10 ? 2 : 1, per = Math.ceil(rows.length / cols);
    const rowH = SIZE.h / Math.max(per, 5);
    const fs = Math.min(54, rowH * .42), cs = Math.min(84, rowH * .72);
    const max = Math.max(...rows.map(r => Math.abs(r.v)), 1e-9), min = Math.min(...rows.map(r => Math.abs(r.v)));
    const w = v => high ? Math.abs(v) / max * 100 : (min || 1e-9) / Math.max(Math.abs(v), 1e-9) * 100;
    return `<div class="pad">${head(s, L)}<div class="body"><div class="rank" style="grid-template-rows:repeat(${per},${100 / Math.max(per, 5)}%);${cols === 1 ? 'padding:0 120px' : ''}">${rows.map((r, i) => `
      <div class="rrow ${i === 0 ? 'first' : ''}" style="font-size:${fs}px"><span class="rn" style="width:${cs}px;height:${cs}px;font-size:${fs * .8}px">${i + 1}</span>
        <div class="rnm"><div>${esc(r.name)}</div><i style="width:${Math.max(3, w(r.v))}%"></i></div><span class="rv">${esc(shown(r.raw, r.v, st, s.format))}</span></div>`).join('')}</div></div></div>`;
  },
  standard(s, L) {
    const lines = String(s.text || '').split('\n').map(l => l.trim()).filter(Boolean);
    const v = String(s.value || '').trim();
    if (!v && !s.title) return `<div class="pad">${head(s, L)}<div class="body"><div class="empty">Type the number on the left.</div></div></div>`;
    const vs = v.length <= 3 ? 400 : v.length <= 5 ? 320 : v.length <= 8 ? 240 : 180;
    return `<div class="pad">${head({ label: s.label }, L)}<div class="body"><div class="std ${lines.length ? '' : 'solo'}">
      <div><div class="stdv fitw" style="font-size:${lines.length ? vs : vs * 1.2}px">${esc(v)}</div>${s.title ? `<div class="stdt">${esc(s.title)}</div>` : ''}</div>
      ${lines.length ? `<div class="lines fit" data-min="24">${lines.map(l => `<p class="b">${esc(l.replace(/^[-•*]\s+/, ''))}</p>`).join('')}</div>` : ''}
    </div></div></div>`;
  },
  shoutout(s, L) {
    const spots = [[6, 12], [14, 78], [30, 6], [52, 90], [70, 14], [84, 70], [93, 30], [42, 82], [62, 4], [22, 40]];
    const conf = `<div class="confetti">${spots.map(([x, y], i) => `<i style="left:${x}%;top:${y}%;transform:rotate(${i * 37}deg);${i % 3 === 1 ? 'background:var(--s2);' : ''}${i % 4 === 2 ? 'border-radius:50%;' : ''}"></i>`).join('')}</div>`;
    const logo = L.logo ? `<img class="logo" src="/live/logo" alt="" onerror="this.remove()" style="position:absolute;top:78px;right:96px">` : '';
    return `${conf}${logo}<div class="shout ${s.url ? '' : 'nophoto'}">${s.url ? `<div class="ring"><img src="${esc(s.url)}" alt=""></div>` : ''}
      <div>${s.label ? `<div class="lbl">${esc(s.label)}</div>` : ''}<div class="snm fitw">${esc(s.name || 'Name')}</div>${s.what ? `<div class="swhat">${esc(s.what)}</div>` : ''}${s.text ? `<div class="smsg">${esc(s.text)}</div>` : ''}</div></div>`;
  },
  live(s) {
    return s.card ? `<iframe class="live" data-card="${esc(s.card)}" tabindex="-1" src="/live/?card=${encodeURIComponent(s.card)}&thumb=1" scrolling="no"></iframe>` : '<div class="liveph">Pick a Live info card on the left.</div>';
  },
};

// Up-and-down bars (up to 14 names).
function vbars(rows, k, st, goal, s) {
  const left = 120, top = 40, right = goal !== null ? 190 : 0, W = SIZE.w - left - right, H = SIZE.h - top - 96;   // room for the names under the bars
  const vals = rows.flatMap(r => r.v).filter(v => v !== null).concat(goal !== null ? [goal] : []);
  const sc = scale(Math.min(0, ...vals), Math.max(0, ...vals));
  const y = v => H - (v - sc.lo) / (sc.hi - sc.lo) * H;
  const gap = 10, gw = W / rows.length, bw = Math.min(150, (gw * .8 - gap * (k - 1)) / k);
  // Value labels as big as fits over their own bar.
  const longest = Math.max(...rows.flatMap(r => r.v.map((v, j) => shown(r.raw[j], v, st, s.format).length)), 3);
  const vs = Math.max(14, Math.min(34, (bw + gap - 4) / (longest * .6)));
  let html = `<div class="chart">`;
  for (const t of sc.ticks) html += `<div class="axis ${t === 0 ? 'zero' : ''}" style="top:${top + y(t)}px;left:${left}px"><span>${esc(fmt(t, { f: st.f, d: Math.min(st.d, t % 1 ? 2 : 0) }))}</span></div>`;
  rows.forEach((r, i) => {
    r.v.forEach((v, j) => {
      if (v === null) return;
      const x = left + gw * i + (gw - bw * k - gap * (k - 1)) / 2 + j * (bw + gap);
      const y0 = y(0), y1 = y(v);
      const h = Math.abs(y0 - y1), tp = Math.min(y0, y1);
      html += `<div class="bar ${v < 0 ? 'neg' : ''}" style="left:${x}px;top:${top + tp}px;width:${bw}px;height:${Math.max(2, h)}px;background:var(--s${j + 1})"></div>`;
      html += `<div class="bv" style="left:${x + bw / 2}px;top:${top + (v < 0 ? y1 + 8 : y1 - vs - 12)}px;font-size:${vs}px">${esc(shown(r.raw[j], v, st, s.format))}</div>`;
    });
  });
  if (goal !== null) html += `<div class="goal" style="top:${top + y(goal)}px;left:${left}px;right:${right - 20}px"><span>${esc(s.goalLabel || 'Goal')}<br>${esc(shown(s.goal, goal, st, s.format))}</span></div>`;
  html += `<div class="names" style="left:${left}px;width:${W}px;top:${top + H + 18}px">${rows.map(r => `<div>${esc(r.name)}</div>`).join('')}</div></div>`;
  return html;
}
// Side-to-side bars, for long lists (every store). Two columns past 16 names.
function hbars(rows, k, st, goal, s) {
  const colsN = rows.length > 16 ? 2 : 1;
  const per = Math.ceil(rows.length / colsN);
  const rowH = SIZE.h / per;
  const fs = Math.max(15, Math.min(34, rowH * (k > 1 ? .4 : .55)));
  const vals = rows.flatMap(r => r.v).filter(v => v !== null).concat(goal !== null ? [goal] : []);
  const max = Math.max(...vals.map(Math.abs), 1e-9);
  const nameW = Math.min(colsN === 2 ? 300 : 420, Math.max(...rows.map(r => String(r.name).length)) * fs * .6 + 10);
  const valW = fs * 5.2;   // room for the number after the longest bar
  const parts = [];
  for (let c = 0; c < colsN; c++) parts.push(rows.slice(c * per, (c + 1) * per));
  const bh = Math.max(4, (rowH * .7) / k - 4);
  const col = arr => `<div style="display:grid;grid-template-rows:repeat(${per},1fr);min-height:0;position:relative">${arr.map(r => `<div class="hrow" style="--nw:${nameW}px;font-size:${fs}px">
      <div class="hn">${esc(r.name)}</div><div class="ht">${r.v.map((v, j) => `<div class="hb" style="height:${bh}px"><i style="width:calc((100% - ${valW}px) * ${v === null ? 0 : Math.abs(v) / max});background:var(--s${j + 1})"></i><b style="font-size:${Math.min(fs, bh + 6)}px">${esc(shown(r.raw[j], v, st, s.format))}</b></div>`).join('')}</div></div>`).join('')}
      ${goal !== null ? `<div class="goal v" style="left:calc(${nameW + 22}px + (100% - ${nameW + 22}px - ${valW}px) * ${Math.abs(goal) / max})"><span>${esc(s.goalLabel || 'Goal')} ${esc(fmt(goal, st))}</span></div>` : ''}</div>`;
  return `<div class="hbars" style="grid-template-columns:repeat(${colsN},1fr)">${parts.map(col).join('')}</div>`;
}
function lineChart(rows, series, st) {
  const W = SIZE.w, H = SIZE.h, L = 130, R = 150, Tp = 30, B = 70;
  const pw = W - L - R, ph = H - Tp - B;
  const vals = series.flat().filter(v => v !== null);
  let lo = Math.min(...vals), hi = Math.max(...vals);
  const pad = (hi - lo) * .08 || Math.abs(hi) * .1 || 1;
  const sc = scale(lo >= 0 && lo - pad < 0 ? 0 : lo - pad, hi + pad);
  const x = i => L + (rows.length === 1 ? pw / 2 : i * pw / (rows.length - 1));
  const y = v => Tp + ph - (v - sc.lo) / (sc.hi - sc.lo) * ph;
  let svg = `<svg width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" style="position:absolute;inset:0;overflow:visible">`;
  for (const t of sc.ticks) svg += `<line x1="${L}" x2="${W - R}" y1="${y(t)}" y2="${y(t)}" stroke="var(--line)" stroke-width="2"/>
    <text x="${L - 18}" y="${y(t) + 9}" text-anchor="end" font-size="26" fill="var(--muted)">${esc(fmt(t, { f: st.f, d: Math.min(st.d, t % 1 ? 2 : 0) }))}</text>`;
  const every = Math.ceil(rows.length / 13);
  rows.forEach((r, i) => { if (i % every === 0 || i === rows.length - 1 && rows.length - 1 - i < every) svg += `<text x="${x(i)}" y="${H - 22}" text-anchor="middle" font-size="26" fill="var(--muted)">${esc(r[0] ?? '')}</text>`; });
  // Draw the first (newest) line last, so it's on top.
  for (let j = series.length - 1; j >= 0; j--) {
    const pts = series[j];
    let d = '', pen = false;
    pts.forEach((v, i) => { if (v === null) { pen = false; return; } d += `${pen ? 'L' : 'M'}${x(i).toFixed(1)},${y(v).toFixed(1)} `; pen = true; });
    const w = j === 0 ? 8 : 5;
    svg += `<path d="${d}" fill="none" stroke="var(--s${j + 1})" stroke-width="${w}" stroke-linejoin="round" stroke-linecap="round"/>`;
    if (rows.length <= 26) pts.forEach((v, i) => { if (v !== null) svg += `<circle cx="${x(i)}" cy="${y(v)}" r="${w + 2}" fill="var(--s${j + 1})"/>`; });
    // The last number of each line, at its end.
    let last = -1; pts.forEach((v, i) => { if (v !== null) last = i; });
    if (last >= 0) svg += `<text x="${x(last) + 18}" y="${y(pts[last]) + 10}" font-size="${j === 0 ? 32 : 26}" font-weight="700" fill="var(--s${j + 1})">${esc(fmt(pts[last], st))}</text>`;
  }
  return svg + '</svg>';
}

// Shrink text that doesn't fit its box.
function fitText(root) {
  root.querySelectorAll('.fit').forEach(el => {
    const min = Number(el.dataset.min) || 20;
    let size = parseFloat(getComputedStyle(el).fontSize);
    for (let i = 0; i < 40 && (el.scrollHeight > el.clientHeight + 2 || el.scrollWidth > el.clientWidth + 2) && size > min; i++) {
      size = Math.max(min, size * .93); el.style.fontSize = size + 'px';
    }
  });
  root.querySelectorAll('.fitw').forEach(el => {
    let size = parseFloat(getComputedStyle(el).fontSize);
    for (let i = 0; i < 40 && el.scrollWidth > el.clientWidth + 2 && size > 30; i++) { size *= .93; el.style.fontSize = size + 'px'; }
  });
}

/**
 * Draw a slide into el (which becomes a 1920×1080 slide). look: { look, accent, font, logo }.
 * Returns a promise that resolves once pictures and fonts are in (so a picture can be taken).
 */
async function render(el, slide, look) {
  ensureCss();
  const L = look || {};
  // A Live info card that's already showing stays as it is (reloading it on every redraw flickers and is slow).
  const live = el.querySelector(':scope > iframe.live');
  if (slide?.kind === 'live' && slide.card && live && live.dataset.card === slide.card) return;
  el.className = 'swslide';
  const th = L.look === 'theme' || !L.look ? L.theme : null;
  el.dataset.look = th ? 'theme' : (L.look === 'theme' ? 'light' : L.look || 'light');
  el.dataset.tone = th ? (th.light ? 'light' : 'dark') : '';
  el.dataset.font = L.font || 'standard';
  el.dataset.logo = L.logoLight ? 'light' : L.logoDark ? 'dark' : '';
  const hex = v => /^#[0-9a-f]{6}$/i.test(v || '') ? v : null;
  for (const k of ['bg', 'bg2', 'ink', 'muted', 'soft']) el.style.removeProperty('--' + k);
  if (th) {
    const v = { bg: th.bg1, bg2: th.bg2, ink: th.ink, muted: th.muted, soft: th.soft };
    for (const [k, c] of Object.entries(v)) if (hex(c)) el.style.setProperty('--' + k, c);
  }
  el.style.setProperty('--accent', (th ? hex(th.accent) : null) || hex(L.accent) || '#e8590c');
  if (slide?.kind === 'day' && slide.games !== 'off') L.games = await teamGames();
  const fn = draw[slide?.kind] || (() => '<div class="empty">Unknown slide</div>');
  el.innerHTML = fn(slide || {}, L);
  // Charts are drawn to fit the room under the heading.
  const body = el.querySelector('.body');
  if (body && /^(bars|line)$/.test(slide?.kind)) {
    const size = { w: body.clientWidth, h: body.clientHeight };
    if (size.w > 200 && size.h > 200 && (size.w !== SIZE.w || size.h !== SIZE.h)) { SIZE = size; el.innerHTML = fn(slide || {}, L); }
  }
  const fam = { modern: 'SW Inter', friendly: 'SW Nunito', bold: 'SW Oswald', classic: 'SW Lora' }[L.font];
  if (fam) await Promise.all(['400', '700'].map(w => document.fonts.load(`${w} 40px "${fam}"`))).catch(() => {});
  await document.fonts.ready;
  fitText(el);
  const waits = [...el.querySelectorAll('img')].map(img => img.complete ? null : new Promise(r => { img.onload = img.onerror = r; }));
  const frames = [...el.querySelectorAll('iframe')].map(f => new Promise(r => { f.addEventListener('load', () => setTimeout(r, 2500)); }));
  await Promise.race([Promise.all([...waits, ...frames]), new Promise(r => setTimeout(r, frames.length ? 7000 : 4000))]);
  fitText(el);
}

// A One day slide whose day is over (and that's set to come off the screens then).
const dayOver = s => s?.kind === 'day' && s.after !== 'keep' && /^\d{4}-\d{2}-\d{2}$/.test(s.date || '') && s.date < ymd(new Date());
window.SW = { TEMPLATES: T, render, num, esc, dayOver };
})();
