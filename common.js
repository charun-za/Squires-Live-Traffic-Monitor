"use strict";
/* Shared helpers for the traffic monitor pages (live dashboard, history, settings).
 *
 * Loaded as a plain script before each page's own script, so everything here
 * is a global. Each page must define useBits(): true when speeds are shown in
 * bits per second, false for bytes per second.
 */

/** Blend a #rrggbb colour towards another by `amount` (0..1). */
function mixHex(hex, towards, amount) {
  const channel = (c, i) => parseInt(c.slice(1 + i * 2, 3 + i * 2), 16);
  return "#" + [0, 1, 2].map(i => Math.round(channel(hex, i) + (channel(towards, i) - channel(hex, i)) * amount)
                                      .toString(16).padStart(2, "0")).join("");
}

// --- theme ----------------------------------------------------------------
// Two colour sets, dark and light, the same as the desktop viewer's
// (desktop/Theme.cs). The CSS variables in common.css do the page itself;
// SLOTS and INK are what the canvas charts and inline swatches draw with.
// Both are filled in by applyTheme() and keep their identity, so code holding
// a reference to them sees the new colours.

/** Device colours, assigned in this fixed order: 30 slots, as Attix5 has.
 *  Eight base hues, then three more tiers of the same hues at other
 *  lightnesses. Neighbouring slots always differ in hue; slots eight apart
 *  share a hue, so the hover tooltip is the sure way to tell those apart.
 *  Devices beyond the 30th are folded into the grey "Other" band. */
const SLOTS = [];
/** Colours the charts draw with, read from the CSS variables of the current theme. */
const INK = {};
// ?theme=light or ?theme=dark in the address shows a page in that theme for
// this visit, whatever is saved. Handy for a link or a screenshot.
const THEME_IN_URL = new URLSearchParams(location.search).get("theme");
const THEME_HINT_KEY = "trafficMonitor.theme";   // remembered locally so a reload does not flash the wrong theme

function buildSlots(light) {
  // Each set uses the steps of the eight hues chosen for its own surface.
  // The order follows Attix5's list: the biggest user is green, the next
  // blue, then orange, yellow and so on.
  //                    green      blue       orange     yellow     violet     magenta    aqua       red
  const hues = light ? ["#008a17", "#257de0", "#f47230", "#f2a600", "#6a4ce2", "#ee7fac", "#00b894", "#ec4647"]
                     : ["#0aac23", "#338ced", "#e76624", "#d28e05", "#9887ef", "#e24d8b", "#00a888", "#eb6263"];
  // Pale tints vanish on white, so the light set leans darker instead.
  const tiers = light ? [["#000000", 0.35, 8], ["#ffffff", 0.40, 8], ["#000000", 0.60, 6]]
                      : [["#ffffff", 0.40, 8], ["#000000", 0.38, 8], ["#ffffff", 0.72, 6]];
  return hues.concat(...tiers.map(([towards, amount, count]) => hues.slice(0, count).map(c => mixHex(c, towards, amount))));
}

/** Switch every page colour to "light" or "dark" (anything else means dark).
 *  The caller redraws its charts and tables afterwards. */
function applyTheme(name) {
  const light = (THEME_IN_URL || name) === "light";
  document.documentElement.dataset.theme = light ? "light" : "dark";
  const css = getComputedStyle(document.documentElement);
  const read = variable => css.getPropertyValue(variable).trim();
  Object.assign(INK, { surface: read("--surface"), text: read("--text"), text2: read("--text-2"),
                       grid: read("--grid"), axis: read("--axis"), other: read("--other"),
                       gap: light ? "rgba(0, 0, 0, 0.07)" : "rgba(255, 255, 255, 0.06)" });   // shading where nothing was recorded
  SLOTS.splice(0, SLOTS.length, ...buildSlots(light));
  if (THEME_IN_URL) return;                     // a one-off view: do not remember it
  try { localStorage.setItem(THEME_HINT_KEY, light ? "light" : "dark"); } catch (e) { /* private browsing: only the hint is lost */ }
}
applyTheme((() => { try { return localStorage.getItem(THEME_HINT_KEY); } catch (e) { return null; } })());

/** Table marker for a device that is on the chart but folded into the grey "Other" band. */
const OTHER_SWATCH = '<span class="sw other" title="Shown on the graph as part of the grey Other band"></span>';
const FONT = "11px system-ui, 'Segoe UI', sans-serif";
const RX = 0, TX = 1;
const PAD = { l: 68, r: 8, t: 6, b: 20 };           // chart margins: axis labels left and below

const $ = id => document.getElementById(id);

// --- formatting -----------------------------------------------------------
// Byte figures use 1024-based units (1 MB = 1,048,576 bytes), as Attix5 does.
// Bit rates keep the networking convention of 1000 (a "100 Mbit" line).
function scale(v, units, base) {
  let i = 0;
  while (v >= base && i < units.length - 1) { v /= base; i++; }
  return (i === 0 ? v.toFixed(0) : v >= 100 ? v.toFixed(0) : v >= 10 ? v.toFixed(1) : v.toFixed(2)) + " " + units[i];
}
const unitBase = () => useBits() ? 1000 : 1024;
const fmtRate = bps => useBits() ? scale(bps * 8, ["bit/s", "kbit/s", "Mbit/s", "Gbit/s"], 1000)
                                 : scale(bps, ["B/s", "KB/s", "MB/s", "GB/s"], 1024);
const fmtBytes = n => scale(n, ["B", "KB", "MB", "GB", "TB"], 1024);
const fmtTime = t => new Date(t * 1000).toLocaleTimeString([], { hour12: false });
const esc = s => String(s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
/** A device label that the privacy blur can hide: its name, else its address. */
const deviceLabel = (ip, name) => name ? `<span class="host">${esc(name)}</span>` : `<span class="ip">${esc(ip)}</span>`;

/** Show or remove the "Demo data" badge at the start of the toolbar, so a page
 *  of simulated traffic (server.py --demo) is never mistaken for the real thing. */
function markDemo(on) {
  let badge = document.getElementById("demoBadge");
  if (on && !badge) {
    badge = document.createElement("span");
    badge.id = "demoBadge";
    badge.className = "demo";
    badge.textContent = "Demo data";
    badge.title = "Simulated devices and traffic. Nothing on this page comes from a real router.";
    const brand = document.querySelector(".toolbar .brand");      // the badge sits right after the product name
    if (brand) brand.after(badge); else document.querySelector(".toolbar").prepend(badge);
  } else if (!on && badge) {
    badge.remove();
  }
}

/** Apply the privacy blur choices to the whole page. */
function setBlur(names, ips) {
  document.body.classList.toggle("blur-names", Boolean(names));
  document.body.classList.toggle("blur-ips", Boolean(ips));
}

// --- chart scaffolding ----------------------------------------------------
/** Round a raw gridline spacing up to 1, 2, 2.5, 5 or 10 times a power of ten. */
function niceStep(raw) {
  const p = Math.pow(10, Math.floor(Math.log10(raw))), m = raw / p;
  return (m <= 1 ? 1 : m <= 2 ? 2 : m <= 2.5 ? 2.5 : m <= 5 ? 5 : 10) * p;
}
/** Size of the unit a value is displayed in (1, K, M, ...) for the given base,
 *  so that gridlines land on round numbers of that unit. */
function unitSize(v, base) {
  let size = 1;
  while (v >= size * base) size *= base;
  return size;
}
/** v split into roughly `parts` round steps of its own display unit. */
const niceIn = (v, parts, base) => { const u = unitSize(v, base); return niceStep(v / u / parts) * u; };

/** Size a canvas for the screen's pixel density and clear it. Returns the 2D
 *  context and the plot area's width and height, or null if it is too small. */
function prepare(cv) {
  const dpr = window.devicePixelRatio || 1, w = cv.clientWidth, h = cv.clientHeight;
  if (cv.width !== Math.round(w * dpr) || cv.height !== Math.round(h * dpr)) {
    cv.width = Math.round(w * dpr); cv.height = Math.round(h * dpr);
  }
  const g = cv.getContext("2d");
  g.setTransform(dpr, 0, 0, dpr, 0, 0);
  g.clearRect(0, 0, w, h);
  g.font = FONT;
  const pw = w - PAD.l - PAD.r, ph = h - PAD.t - PAD.b;
  return pw < 40 || ph < 30 ? null : { g, pw, ph };
}

function hLine(g, y, pw, color) {
  g.strokeStyle = color; g.lineWidth = 1;
  g.beginPath(); g.moveTo(PAD.l, Math.round(y) + 0.5); g.lineTo(PAD.l + pw, Math.round(y) + 0.5); g.stroke();
}

/** Vertical scale for a chart with download above zero and upload mirrored
 *  below, both in displayed units. The top edge is exactly the highest
 *  download in view, with no headroom, so the tallest point touches the top
 *  of the plot. Upload likewise gets exactly the room it needs, but never
 *  less than 12% of the height, so a quiet upload stays visible.
 *  Draws the gridlines and labels and returns yOf(displayed value). */
function mirroredAxis(g, pw, ph, downPeak, upPeak, base, fmt) {
  const top = Math.max(downPeak, base);
  const bottom = Math.max(top * 0.12, upPeak);
  const step = niceIn(Math.max(top, bottom), 5, base);
  const yOf = m => PAD.t + ph * (top - m) / (top + bottom);
  g.textBaseline = "middle"; g.textAlign = "right";
  const label = m => {
    hLine(g, yOf(m), pw, Math.abs(m) < step / 2 ? INK.axis : INK.grid);
    g.fillStyle = INK.text2;
    g.fillText(fmt(Math.abs(m)), PAD.l - 6, yOf(m));
  };
  const lowest = -Math.floor(bottom / step) * step;             // last gridline below zero
  let highest = lowest;                                         // last gridline at or below the top edge
  for (let m = lowest; m <= top + step * 1e-6; m += step) { label(m); highest = m; }
  if (yOf(-bottom) - yOf(lowest) > 16) label(-bottom);          // name the edges if there is room
  if (yOf(highest) - yOf(top) > 16) label(top);
  return yOf;
}

/** Place the hover tooltip near the pointer, kept inside the window. */
function placeTip(tip, ev, html) {
  tip.innerHTML = html;
  tip.style.display = "block";
  const tw = tip.offsetWidth, th = tip.offsetHeight;
  tip.style.left = Math.min(window.innerWidth - tw - 8, Math.max(8, ev.clientX + 14)) + "px";
  tip.style.top = Math.min(window.innerHeight - th - 8, Math.max(8, ev.clientY - th - 10)) + "px";
}

/** The server only accepts POSTs that carry this header (see server.py). */
const post = (path, body) => fetch(path, { method: "POST", headers: { "X-Traffic-Monitor": "1" }, body });
