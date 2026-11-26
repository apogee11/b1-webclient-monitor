"use strict";
/*
 * Gráfica «Caídas» (dentro de la sección Actividad, debajo de la gráfica de eventos): una línea horizontal por
 * servicio (y por nodo de Service Layer) que estuvo caído, en rojo mientras duró la caída. Un tramo en gris
 * («Sin datos») significa que el detector de ese servidor no informó: no sabemos si el servicio estaba bien.
 *   - Comparte VISTA (zoom), CURSOR y línea de seguimiento con Actividad (mismos gestos que ResChart:
 *     arrastre = zoom, clic = cursor, doble clic = deshacer zoom).
 *   - Recibe la respuesta cruda de GET /api/availability. Solo se dibujan los servicios que tuvieron alguna caída
 *     en el rango: el resto no ocupa sitio. Cada carril es una fila; el orden es por servidor y luego nombre.
 *   - Se dibuja con el hook `draw` de uPlot (rectángulos) para que una caída corta no desaparezca al alejar el zoom.
 *
 * API pública: window.DownChart { mount, isMounted, setData, setView, setCursor, setOptions, resize, destroy }.
 * Nada toca el DOM al cargar (el script va en <head>).
 */
(() => {
  const pad = n => String(n).padStart(2, "0");
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; };
  const fmtClock = (t, withDate) => { const d = new Date(t * 1000); const h = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; return withDate ? `${pad(d.getDate())}/${pad(d.getMonth() + 1)} ${h}` : h; };
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  const fmtDur = s => {
    s = Math.max(0, Math.round(s));
    if (s < 60) return s + " s";
    if (s < 3600) return Math.floor(s / 60) + " min " + (s % 60 ? (s % 60) + " s" : "");
    const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60);
    return h + " h" + (m ? " " + m + " min" : "");
  };
  const NAMES = { servicelayer: "Service Layer", sld: "SLD", keycloak: "Keycloak", licenseservice: "License Service", jobservice: "Job Service" };
  const SYNC_KEY = "monitor-sync";
  const ROW_H = 30, PAD_Y = 8, AXIS_X_H = 34, BAR_H = 7, MIN_BAR_PX = 3;

  const DEFAULT_OPTS = { sync: true, aliases: {} };

  let root = null, handlers = {}, ro = null, parts = {};
  let payload = null, lanes = [], byLane = new Map(), clockOff = 0;
  let opts = Object.assign({}, DEFAULT_OPTS);
  let view = { from: 0, to: 1 };
  let cur = { mode: "live", ts: null, sel: null };
  let u = null, ui = null, laneSig = "", themeSig = "";
  let clickTimer = 0, down = null, ownDrag = false;

  const css = (name, fb) => { const v = root ? getComputedStyle(root).getPropertyValue(name).trim() : ""; return v || fb; };
  const theme = () => document.documentElement.className.indexOf("dark") >= 0 ? "d" : "l";
  const nowS = () => Date.now() / 1000 + clockOff;
  const detLabel = d => opts.aliases[d] || d;
  const plotH = () => PAD_Y + (Math.max(1, lanes.length) + 0.45) * ROW_H;

  // ------------------------------------------------------------------ datos -> carriles
  function shape() {
    lanes = []; byLane = new Map();
    const p = payload;
    if (!p || !Array.isArray(p.intervals)) return;
    clockOff = (p.now || 0) ? p.now - Date.now() / 1000 : 0;
    const multi = (p.detectors || []).length > 1;
    const map = new Map();
    for (const iv of p.intervals) {
      const key = iv.detector + "|" + iv.k;
      let ln = map.get(key);
      if (!ln) {
        const nd = iv.state === "nodata";
        const base = nd ? "No data" : (iv.label || iv.k).replace(/^(\w+)/, (m) => NAMES[m] || m);
        ln = { key, det: iv.detector, nodata: nd, name: multi ? detLabel(iv.detector) + " · " + base : base, ivs: [] };
        map.set(key, ln);
      }
      ln.ivs.push(iv);
    }
    lanes = [...map.values()].sort((a, b) =>
      a.det.localeCompare(b.det) || (a.nodata === b.nodata ? 0 : a.nodata ? -1 : 1) ||
      a.name.localeCompare(b.name, undefined, { numeric: true }));
    lanes.forEach((ln, i) => { ln.i = i; byLane.set(ln.key, ln); });
  }

  const endOf = iv => iv.t1 == null ? Math.min(nowS(), Math.max(view.to, iv.t0)) : iv.t1;

  // ------------------------------------------------------------------ montaje
  function mount(el_, h) {
    if (!el_ || !window.uPlot) return false;
    if (root === el_ && parts.plot && el_.contains(parts.plot)) return true;
    destroy();
    root = el_; handlers = h || {};
    root.classList.add("actChart", "downChart");
    root.innerHTML = "";
    // downPlot (no actPlot): .actPlot tiene min-height 250px para Actividad y dejaba un hueco enorme aquí.
    parts.plot = el("div", "downPlot");
    root.append(parts.plot);
    ro = new ResizeObserver(() => resize());
    ro.observe(root);
    build();
    return true;
  }

  function isMounted() { return !!(root && parts.plot && root.isConnected); }

  function destroyPlot() { if (u) { u.destroy(); u = null; ui = null; } }

  function destroy() {
    if (ro) { ro.disconnect(); ro = null; }
    destroyPlot();
    clearTimeout(clickTimer);
    parts = {}; root = null;
  }

  function build() {
    if (!parts.plot || !window.uPlot) return;
    destroyPlot();
    themeSig = theme();
    laneSig = lanes.map(l => l.key).join(",");
    parts.plot.innerHTML = "";
    const axis = css("--act-axis", "#5b6573"), grid = css("--act-grid", "rgba(120,130,145,.22)");
    const w = Math.max(320, parts.plot.clientWidth || root.clientWidth || 640);
    const n = Math.max(1, lanes.length);
    const o = {
      width: w, height: plotH() + AXIS_X_H,
      padding: [0, 6, 0, 0],
      legend: { show: false },
      cursor: {
        drag: { x: true, y: false, setScale: false, dist: 4 },
        points: { show: false },
        sync: opts.sync ? { key: SYNC_KEY, scales: ["x", null], setSeries: false } : undefined,
      },
      select: { show: true },
      scales: {
        x: { time: true, range: () => [view.from, view.to] },
        y: { range: () => [-0.95, n - 0.5], dir: -1 },     // hueco arriba para el nombre del primer carril
      },
      axes: [
        {
          stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 }, size: AXIS_X_H, space: 70,
          font: "11px '72', Arial, sans-serif",
          values: (_u, splits, _ai, _fs, incr) => splits.map(v => {
            const d = new Date(v * 1000);
            if (incr >= 86400) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            const hm = `${pad(d.getHours())}:${pad(d.getMinutes())}`;
            const midnight = d.getHours() === 0 && d.getMinutes() === 0;
            if (view.to - view.from > 6 * 3600 && midnight) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            return incr < 60 ? `${hm}:${pad(d.getSeconds())}` : hm;
          }),
        },
        {
          // Sin etiquetas: el nombre de cada carril se pinta dentro del trazado (así el eje de tiempo queda alineado con Actividad).
          scale: "y", stroke: axis, grid: { show: false }, ticks: { show: false }, size: 46,
          values: (_u, sp) => sp.map(() => ""),
        },
      ],
      series: [{}, { label: "", scale: "y", stroke: "transparent", points: { show: false } }],
      hooks: {
        draw: [paintBars],
        setSelect: [uu => {
          const s = uu.select;
          if (s.width >= 4) {
            const from = uu.posToVal(s.left, "x"), to = uu.posToVal(s.left + s.width, "x");
            uu.setSelect({ left: 0, top: 0, width: 0, height: 0 }, false);
            const mine = ownDrag; ownDrag = false;
            if (mine && handlers.onSelect && to > from) handlers.onSelect(from, to);
          }
        }],
        setCursor: [paintTip],
      },
    };
    u = new uPlot(o, [[view.from, view.to], [null, null]], parts.plot);
    const tip = el("div", "actTip"); tip.hidden = true;
    const line = el("div", "actCurLine"); line.hidden = true;
    const band = el("div", "actSelBand"); band.hidden = true;
    const empty = el("div", "actEmpty", "No outages in this range"); empty.hidden = lanes.length > 0;
    u.over.append(band, line, tip, empty);
    ui = { tip, line, band, empty };
    wireGestures(u.over);
    paintMarks();
  }

  // ------------------------------------------------------------------ dibujo
  function paintBars(uu) {
    if (!lanes.length) return;
    const ctx = uu.ctx, dpr = window.devicePixelRatio || 1;
    const red = css("--act-down", theme() === "d" ? "#ff6b63" : "#d3322f");
    const gray = css("--act-nodata", theme() === "d" ? "rgba(160,170,185,.55)" : "rgba(120,130,145,.5)");
    const left = uu.bbox.left, right = uu.bbox.left + uu.bbox.width;
    ctx.save();
    ctx.beginPath(); ctx.rect(left, uu.bbox.top, uu.bbox.width, uu.bbox.height); ctx.clip();
    for (const ln of lanes) {
      const cy = uu.valToPos(ln.i, "y", true);
      const h = BAR_H * dpr;
      ctx.fillStyle = ln.nodata ? gray : red;
      for (const iv of ln.ivs) {
        const x0 = uu.valToPos(iv.t0, "x", true), x1 = uu.valToPos(endOf(iv), "x", true);
        if (x1 < left || x0 > right) continue;
        const a = Math.max(left, x0), b = Math.min(right, Math.max(x1, x0 + MIN_BAR_PX * dpr));
        ctx.fillRect(a, cy - h / 2, Math.max(MIN_BAR_PX * dpr, b - a), h);
      }
    }
    // Nombre del carril, encima de su barra y pegado al borde izquierdo (con halo para leerse sobre las barras).
    const fs = 11 * dpr;
    ctx.font = `${fs}px '72', Arial, sans-serif`;
    ctx.textBaseline = "alphabetic";
    ctx.textAlign = "left";
    ctx.lineJoin = "round";
    ctx.lineWidth = 3 * dpr;
    ctx.strokeStyle = css("--act-tip-bg", theme() === "d" ? "#1d232a" : "#ffffff");
    ctx.fillStyle = css("--act-axis", "#5b6573");
    for (const ln of lanes) {
      const y = uu.valToPos(ln.i, "y", true) - BAR_H * dpr / 2 - 4 * dpr;
      ctx.strokeText(ln.name, left + 4 * dpr, y);
      ctx.fillText(ln.name, left + 4 * dpr, y);
    }
    ctx.restore();
  }

  function paintMarks() {
    if (!u || !ui) return;
    const pos = t => u.valToPos(t, "x");
    const inView = t => t != null && t >= view.from && t <= view.to;
    if (cur.mode !== "live" && inView(cur.ts)) {
      ui.line.hidden = false; ui.line.style.left = pos(cur.ts) + "px";
      ui.line.classList.toggle("paused", cur.mode === "paused");
    } else ui.line.hidden = true;
    const selFrac = cur.sel ? (Math.min(cur.sel.to, view.to) - Math.max(cur.sel.from, view.from)) / Math.max(1e-6, view.to - view.from) : 0;
    if (cur.sel && selFrac > 0 && selFrac < 0.95) {
      const a = Math.max(0, pos(Math.max(cur.sel.from, view.from))), b = pos(Math.min(cur.sel.to, view.to));
      ui.band.hidden = false; ui.band.style.left = a + "px"; ui.band.style.width = Math.max(2, b - a) + "px";
    } else ui.band.hidden = true;
  }

  function paintTip(uu) {
    const tip = ui && ui.tip;
    if (!tip) return;
    const left = uu.cursor.left, top = uu.cursor.top;
    if (left == null || left < 0 || !lanes.length) { tip.hidden = true; return; }
    const t = uu.posToVal(left, "x");
    const tol = 4 * (view.to - view.from) / Math.max(1, uu.bbox.width / (window.devicePixelRatio || 1));
    // Con el ratón sobre un carril: ese carril. Si el cursor viene de otra gráfica (sin top): todos los carriles en ese instante.
    const laneIdx = top != null && top >= 0 ? Math.round(uu.posToVal(top, "y")) : null;
    const rows = [];
    for (const ln of lanes) {
      if (laneIdx != null && ln.i !== laneIdx) continue;
      for (const iv of ln.ivs) {
        if (t >= iv.t0 - tol && t <= endOf(iv) + tol) rows.push({ ln, iv });
      }
    }
    if (!rows.length) { tip.hidden = true; return; }
    const long = view.to - view.from > 86400;
    const lines = [`<b>${fmtClock(t, long)}</b>`];
    for (const r of rows.slice(0, 8)) {
      const iv = r.iv, open = iv.t1 == null;
      const what = r.ln.nodata ? "No data" : "Down";
      const dur = fmtDur(endOf(iv) - iv.t0);
      lines.push(`<span class="actTipRow"><i style="background:${r.ln.nodata ? "#8b95a3" : "#d3322f"}"></i>${esc(r.ln.name)}<em>${what} ${dur}</em></span>`);
      lines.push(`<span class="actTipRow actTipSub">${fmtClock(iv.t0, long)} → ${open ? (r.ln.nodata ? "now" : "still down") : fmtClock(iv.t1, long)}</span>`);
    }
    if (rows.length > 8) lines.push(`<span class="actTipRow">… and ${rows.length - 8} more</span>`);
    tip.innerHTML = lines.join("");
    tip.hidden = false;
    const ow = uu.over.clientWidth, tw = tip.offsetWidth || 200;
    tip.style.left = Math.min(Math.max(0, left + 14), Math.max(0, ow - tw - 4)) + "px";
    tip.style.top = "6px";
  }

  function wireGestures(over) {
    over.addEventListener("mousedown", ev => { down = { x: ev.clientX, y: ev.clientY }; ownDrag = true; });
    over.addEventListener("mouseup", ev => {
      if (!down || !u) return;
      const moved = Math.hypot(ev.clientX - down.x, ev.clientY - down.y);
      down = null;
      if (moved >= 4) return;
      const rect = over.getBoundingClientRect();
      const ts = u.posToVal(ev.clientX - rect.left, "x");
      clearTimeout(clickTimer);
      clickTimer = setTimeout(() => { handlers.onClick && handlers.onClick(ts); }, 230);
    });
    over.addEventListener("dblclick", () => { clearTimeout(clickTimer); handlers.onDblClick && handlers.onDblClick(); });
    over.addEventListener("mouseleave", () => { down = null; });
  }

  // ------------------------------------------------------------------ API
  function refresh(force) {
    if (!parts.plot) return;
    shape();
    const sig = lanes.map(l => l.key).join(",");
    if (force || sig !== laneSig || theme() !== themeSig || !u) { build(); return; }
    if (ui && ui.empty) ui.empty.hidden = lanes.length > 0;
    u.redraw(false);
    paintMarks();
  }

  function setData(p) { payload = p; refresh(); }
  function setView(v) {
    view = { from: v.from, to: v.to };
    if (u) u.setData(u.data, true);
    paintMarks();
  }
  function setCursor(c) { cur = { mode: c.mode, ts: c.ts, sel: c.sel || null }; paintMarks(); }
  function setOptions(o) {
    const syncChanged = o && o.sync !== undefined && o.sync !== opts.sync;
    const aliasChanged = o && o.aliases !== undefined && JSON.stringify(o.aliases) !== JSON.stringify(opts.aliases);
    opts = Object.assign({}, opts, o);
    if (parts.plot && (syncChanged || aliasChanged)) refresh(true);
  }
  function resize() {
    if (!u || !parts.plot) return;
    const w = parts.plot.clientWidth, h = plotH() + AXIS_X_H;
    if (w > 50 && (Math.abs(w - u.width) > 1 || u.height !== h)) u.setSize({ width: w, height: h });
    paintMarks();
  }

  window.DownChart = { getView: () => ({ from: view.from, to: view.to }), mount, isMounted, setData, setView, setCursor, setOptions, resize, destroy, DEFAULT_OPTS };
})();
