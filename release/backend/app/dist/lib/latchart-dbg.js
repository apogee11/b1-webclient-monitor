"use strict";
/*
 * Gráfica «Tiempo de respuesta» (sección Actividad, entre la gráfica de peticiones y la de caídas).
 *   - Una línea con el p95 de la duración de las peticiones HTTP de cada intervalo: cuanto MÁS tardan, MÁS arriba;
 *     cuanto menos, más abajo (escala lineal desde 0 ms).
 *   - Usa los mismos datos agregados que Actividad (campo `p95` de GET /api/series): no pide nada más al servidor.
 *   - Comparte vista (zoom), cursor y línea de seguimiento con Actividad (mismos gestos: arrastre = zoom,
 *     clic = cursor, doble clic = deshacer zoom).
 *
 * API pública: window.LatChart { mount, isMounted, setData, setView, setCursor, setOptions, resize, destroy }.
 * Nada toca el DOM al cargar (el script va en <head>).
 */
(() => {
  const H = 150;
  const pad = n => String(n).padStart(2, "0");
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; };
  const fmtClock = (t, withDate) => { const d = new Date(t * 1000); const h = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; return withDate ? `${pad(d.getDate())}/${pad(d.getMonth() + 1)} ${h}` : h; };
  const fmtMs = v => {
    if (v == null) return "–";
    if (v >= 60000) return (v / 60000).toFixed(1) + " min";
    if (v >= 1000) return (v / 1000).toFixed(v >= 10000 ? 0 : 1) + " s";
    return Math.round(v) + " ms";
  };

  let root = null, handlers = {}, u = null, ro = null, parts = {};
  let data = null;                       // {t0, step, n, p95[]}
  let view = { from: 0, to: 1 };
  let cur = { mode: "live", ts: null, sel: null };
  let sync = true, themeSig = "", clickTimer = 0, down = null, ownDrag = false;

  const css = (name, fb) => { const v = root ? getComputedStyle(root).getPropertyValue(name).trim() : ""; return v || fb; };
  const theme = () => document.documentElement.className.indexOf("dark") >= 0 ? "d" : "l";

  function arrays() {
    const d = data, n = d ? d.n : 0;
    if (!d || n < 1) return { arr: [[view.from, view.to], [null, null], [null, null], [null, null]], n: 0 };
    const m = Math.max(n, 2);
    const xs = new Array(m), hi = new Array(m).fill(null), av = new Array(m).fill(null), lo = new Array(m).fill(null);
    for (let i = 0; i < n; i++) {
      xs[i] = d.t0 + (i + 0.5) * d.step;        // vértice en el centro del intervalo, bajo su barra
      hi[i] = d.p95 && d.p95[i] != null ? d.p95[i] : null;
      av[i] = d.avg && d.avg[i] != null ? d.avg[i] : null;
      lo[i] = d.p05 && d.p05[i] != null ? d.p05[i] : null;
    }
    if (n === 1) xs[1] = xs[0] + d.step;
    return { arr: [xs, hi, av, lo], n: hi.filter(v => v != null).length + av.filter(v => v != null).length };
  }

  function mount(el_, h) {
    if (!el_ || !window.uPlot) return false;
    if (root === el_ && parts.plot && el_.contains(parts.plot)) return true;
    destroy();
    root = el_; handlers = h || {};
    root.classList.add("actChart", "latChart");
    root.innerHTML = "";
    parts.plot = el("div", "latPlot");
    root.append(parts.plot);
    ro = new ResizeObserver(() => resize());
    ro.observe(root);
    build();
    return true;
  }

  function isMounted() { return !!(root && parts.plot && root.isConnected); }

  function destroy() {
    if (ro) { ro.disconnect(); ro = null; }
    if (u) { u.destroy(); u = null; }
    clearTimeout(clickTimer);
    parts = {}; root = null;
  }

  function build() {
    if (!parts.plot || !window.uPlot) return;
    if (u) { u.destroy(); u = null; }
    parts.plot.innerHTML = "";
    themeSig = theme();
    const axis = css("--act-axis", "#5b6573"), grid = css("--act-grid", "rgba(120,130,145,.22)");
    const dark = theme() === "d";
    const cAvg = css("--act-lat", dark ? "#f0a93b" : "#c9770a");
    const cHi = css("--act-lat-hi", dark ? "#ff6b63" : "#d3322f");
    const cLo = css("--act-lat-lo", dark ? "#5cc98a" : "#2e9e5b");
    const w = Math.max(320, parts.plot.clientWidth || root.clientWidth || 640);
    const A = arrays();
    const o = {
      width: w, height: H,
      padding: [10, 6, 0, 0],
      legend: { show: false },
      cursor: {
        drag: { x: true, y: false, setScale: false, dist: 4 },
        points: { show: false },
        sync: sync ? { key: "monitor-sync", scales: ["x", null], setSeries: false } : undefined,
      },
      select: { show: true },
      scales: {
        x: { time: true, range: () => [view.from, view.to] },
        ms: { range: (_u, _mn, mx) => [0, Math.max(50, (mx || 0) * 1.15)] },
      },
      axes: [
        {
          stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 }, size: 28, space: 70,
          font: "11px '72', Arial, sans-serif",
          values: (_u, splits, _ai, _fs, incr) => splits.map(v => {
            const d = new Date(v * 1000);
            if (incr >= 86400) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            const hm = `${pad(d.getHours())}:${pad(d.getMinutes())}`;
            if (view.to - view.from > 6 * 3600 && d.getHours() === 0 && d.getMinutes() === 0) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            return incr < 60 ? `${hm}:${pad(d.getSeconds())}` : hm;
          }),
        },
        {
          scale: "ms", stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { show: false }, size: 46,
          font: "11px '72', Arial, sans-serif", values: (_u, sp) => sp.map(fmtMs),
        },
      ],
      series: [
        {},
        { label: "p95", scale: "ms", stroke: cHi, width: 1, spanGaps: false, points: { show: false } },
        { label: "avg", scale: "ms", stroke: cAvg, width: 2, spanGaps: false, points: { show: false } },
        { label: "p5", scale: "ms", stroke: cLo, width: 1, spanGaps: false, points: { show: false } },
      ],
      bands: [{ series: [1, 3], fill: cAvg + "22" }],   // franja entre el percentil 5 y el 95
      hooks: {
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
        draw: [paintMarks],
      },
    };
    u = new uPlot(o, A.arr, parts.plot);
    parts.tip = el("div", "actTip"); parts.tip.hidden = true;
    parts.line = el("div", "actCurLine"); parts.line.hidden = true;
    parts.band = el("div", "actSelBand"); parts.band.hidden = true;
    parts.empty = el("div", "actEmpty", "No response times in this range"); parts.empty.hidden = A.n > 0;
    u.over.append(parts.band, parts.line, parts.tip, parts.empty);
    wireGestures(u.over);
    paintMarks();
  }

  function wireGestures(over) {
    over.addEventListener("mousedown", ev => { down = { x: ev.clientX, y: ev.clientY }; ownDrag = true; });
    over.addEventListener("mouseup", ev => {
      if (!down || !u) return;
      const moved = Math.hypot(ev.clientX - down.x, ev.clientY - down.y);
      down = null;
      if (moved >= 4) return;
      const ts = u.posToVal(ev.clientX - over.getBoundingClientRect().left, "x");
      clearTimeout(clickTimer);
      clickTimer = setTimeout(() => { handlers.onClick && handlers.onClick(ts); }, 230);
    });
    over.addEventListener("dblclick", () => { clearTimeout(clickTimer); handlers.onDblClick && handlers.onDblClick(); });
    over.addEventListener("mouseleave", () => { down = null; });
  }

  function paintMarks() {
    if (!u || !parts.line) return;
    const pos = t => u.valToPos(t, "x");
    const inView = t => t != null && t >= view.from && t <= view.to;
    if (cur.mode !== "live" && inView(cur.ts)) {
      parts.line.hidden = false; parts.line.style.left = pos(cur.ts) + "px";
      parts.line.classList.toggle("paused", cur.mode === "paused");
    } else parts.line.hidden = true;
    const selFrac = cur.sel ? (Math.min(cur.sel.to, view.to) - Math.max(cur.sel.from, view.from)) / Math.max(1e-6, view.to - view.from) : 0;
    if (cur.sel && selFrac > 0 && selFrac < 0.95) {
      const a = Math.max(0, pos(Math.max(cur.sel.from, view.from))), b = pos(Math.min(cur.sel.to, view.to));
      parts.band.hidden = false; parts.band.style.left = a + "px"; parts.band.style.width = Math.max(2, b - a) + "px";
    } else parts.band.hidden = true;
  }

  function paintTip(uu) {
    const tip = parts.tip;
    if (!tip || !data) return;
    const left = uu.cursor.left;
    // El intervalo que CONTIENE el puntero (cubre [t, t+step)); cursor.idx de uPlot da el más cercano y salta a media barra.
    const idx = left >= 0 ? Math.floor((uu.posToVal(left, "x") - data.t0) / data.step) : -1;
    if (idx < 0 || idx >= data.n) { tip.hidden = true; return; }
    const g = k => data[k] ? data[k][idx] : null;
    if (g("avg") == null && g("p95") == null) { tip.hidden = true; return; }
    const t = data.t0 + idx * data.step;
    const row = (txt, v) => `<span class="actTipRow">${txt}<em>${fmtMs(v)}</em></span>`;
    tip.innerHTML = `<b>${fmtClock(t, data.step >= 3600 || view.to - view.from > 86400)}</b>` +
      row("Slowest (p95)", g("p95")) + row("Average", g("avg")) + row("Fastest (p5)", g("p05"));
    tip.hidden = false;
    const ow = uu.over.clientWidth, tw = tip.offsetWidth || 150;
    tip.style.left = Math.min(Math.max(0, left + 14), Math.max(0, ow - tw - 4)) + "px";
    tip.style.top = "6px";
  }

  function setData(d) {
    data = d;
    if (!u) return;
    if (theme() !== themeSig) { build(); return; }
    const A = arrays();
    u.setData(A.arr, true);
    if (parts.empty) parts.empty.hidden = A.n > 0;
    paintMarks();
  }
  function setView(v) { view = { from: v.from, to: v.to }; if (u) u.setData(u.data, true); paintMarks(); }
  function setCursor(c) { cur = { mode: c.mode, ts: c.ts, sel: c.sel || null }; paintMarks(); }
  function setOptions(o) { if (o && o.sync !== undefined && o.sync !== sync) { sync = !!o.sync; build(); } }
  function resize() {
    if (!u || !parts.plot) return;
    const w = parts.plot.clientWidth;
    if (w > 50 && Math.abs(w - u.width) > 1) { u.setSize({ width: w, height: H }); paintMarks(); }
  }

  window.LatChart = { mount, isMounted, setData, setView, setCursor, setOptions, resize, destroy };
})();
