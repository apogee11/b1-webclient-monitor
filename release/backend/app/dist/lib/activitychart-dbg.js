"use strict";
/*
 * Sección "Actividad": gráfica temporal (uPlot, cargado como script global desde lib/vendor/).
 *   - Barras apiladas por clase de estado (2xx/3xx/4xx/5xx/sin respuesta).
 *   - Solo recibe datos YA AGREGADOS de /api/series (nunca eventos crudos). El controlador decide qué pedir;
 *     este módulo solo pinta y devuelve gestos: arrastre (tramo), clic (cursor), doble clic (deshacer zoom),
 *   - Cursor y banda de tramo son divs sobre el área de trazado (barato de mover cada 250 ms).
 *   - Los filtros de estado (2xx…/sin respuesta) viven en los CheckBox de la sección Filtros;
 *     setLegend({off}) solo oculta series en la gráfica.
 *
 * API pública: window.ActivityChart { mount, isMounted, setData, setView, setCursor, setLegend, setNotice, resize, destroy }.
 * Nada toca el DOM al cargar (el script va en <head>).
 */
(() => {
  const CLASSES = ["2", "3", "4", "5", "0"];            // orden de apilado, de abajo a arriba
  const LABEL = { "2": "2xx", "3": "3xx", "4": "4xx", "5": "5xx", "0": "No response" };
  const pad = n => String(n).padStart(2, "0");
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; };
  const fmtNum = v => v == null ? "–" : Math.round(v).toLocaleString("en-GB");
  const fmtCompact = v => v >= 1e6 ? (v / 1e6).toFixed(v >= 1e7 ? 0 : 1) + " M" : v >= 1e4 ? Math.round(v / 1e3) + " k" : v >= 1e3 ? (v / 1e3).toFixed(1) + " k" : String(Math.round(v * 10) / 10);
  const fmtClock = (t, withDate) => { const d = new Date(t * 1000); const h = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; return withDate ? `${pad(d.getDate())}/${pad(d.getMonth() + 1)} ${h}` : h; };

  let root = null, handlers = {}, u = null, ro = null;
  let data = null;                 // {t0, step, n, counts{cls:[]}}
  let view = { from: 0, to: 1 };
  let legend = { off: {} };        // off[cls]=true → serie oculta (viene de los CheckBox de Filtros)
  let cur = { mode: "live", ts: null, sel: null };
  let parts = {};                  // nodos propios: plot, notice, empty, tip, line, band
  let themeSig = "";
  let clickTimer = 0;
  let down = null, ownDrag = false;
  let sync = true;

  const css = (name, fb) => { const v = root ? getComputedStyle(root).getPropertyValue(name).trim() : ""; return v || fb; };
  const theme = () => document.documentElement.className.indexOf("dark") >= 0 ? "d" : "l";

  function colors() {
    return {
      "2": css("--act-c2", "#2e9e5b"), "3": css("--act-c3", "#4a7bd8"), "4": css("--act-c4", "#d99a1f"),
      "5": css("--act-c5", "#d6453d"), "0": css("--act-c0", "#8b95a3"),
      axis: css("--act-axis", "#6a7380"), grid: css("--act-grid", "rgba(120,130,145,.18)"),
    };
  }

  function mount(el_, h) {
    if (!el_ || !window.uPlot) return false;
    if (root === el_ && parts.plot && el_.contains(parts.plot)) {
      return true;
    }
    destroy();
    root = el_; handlers = h || {};
    root.classList.add("actChart");
    root.innerHTML = "";
    parts.notice = el("div", "actNotice"); parts.notice.hidden = true;
    parts.plot = el("div", "actPlot");
    root.append(parts.notice, parts.plot);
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

  // ------------------------------------------------------------------ datos -> series de uPlot
  function stacked() {
    // Acumulados de abajo a arriba; se dibujan de arriba (mayor) a abajo (menor) para que el menor tape al mayor.
    const d = data;
    const n = d ? d.n : 0;
    const xs = new Array(Math.max(n, 2));
    const rows = {};
    if (!d || n < 1) {
      xs[0] = view.from; xs[1] = view.to;
      return { xs, cum: CLASSES.map(() => [null, null]), n: 0 };
    }
    for (let i = 0; i < n; i++) xs[i] = d.t0 + i * d.step;
    if (n === 1) xs[1] = xs[0] + d.step;
    let acc = new Array(xs.length).fill(0);
    const cum = [];
    for (const k of CLASSES) {
      const src = d.counts[k] || [];
      const hidden = !!legend.off[k];
      const nxt = acc.slice();
      for (let i = 0; i < n; i++) nxt[i] = acc[i] + (hidden ? 0 : (src[i] || 0));
      cum.push(nxt); acc = nxt;
    }
    return { xs, cum, n };
  }

  function alignedData() {
    const s = stacked();
    // uPlot dibuja en el orden de series: primero el acumulado mayor (5xx+sin resp.)
    const arr = [s.xs];
    for (let i = CLASSES.length - 1; i >= 0; i--) arr.push(s.cum[i]);
    return { arr, n: s.n };
  }

  function build() {
    if (!parts.plot || !window.uPlot) return;
    if (u) { u.destroy(); u = null; }
    const C = colors();
    themeSig = theme();
    const w = Math.max(320, parts.plot.clientWidth || root.clientWidth || 640);
    const bars = uPlot.paths.bars({ size: [1, Infinity], align: 1, gap: 0 });
    const barSeries = k => ({
      label: LABEL[k], scale: "n", fill: C[k], stroke: C[k], width: 0, paths: bars, points: { show: false },
    });
    const A = alignedData();
    const opts = {
      width: w, height: 250,
      padding: [10, 6, 0, 0],
      legend: { show: false },
      cursor: {
        drag: { x: true, y: false, setScale: false, dist: 4 },
        points: { show: false },
        focus: { prox: -1 },
        sync: sync ? { key: "monitor-sync", scales: ["x", null], setSeries: false } : undefined,   // línea de seguimiento enlazada con Recursos
      },
      select: { show: true },
      scales: {
        x: { time: true, range: () => [view.from, view.to] },
        n: { range: (_u, _mn, mx) => [0, Math.max(2, (mx || 0) * 1.1)] },
      },
      axes: [
        {
          stroke: C.axis, grid: { stroke: C.grid, width: 1 }, ticks: { stroke: C.grid, width: 1 }, size: 34, space: 70,
          font: "11px '72', Arial, sans-serif",
          values: (_u, splits, _ai, _fs, incr) => splits.map(v => {
            const d = new Date(v * 1000);
            if (incr >= 86400) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            const span = view.to - view.from;
            const hm = `${pad(d.getHours())}:${pad(d.getMinutes())}`;
            const t = incr < 60 ? `${hm}:${pad(d.getSeconds())}` : hm;
            const midnight = d.getHours() === 0 && d.getMinutes() === 0;
            if (span > 6 * 3600 && midnight) return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}`;
            return t;
          }),
        },
        {
          scale: "n", stroke: C.axis, grid: { stroke: C.grid, width: 1 }, ticks: { show: false }, size: 46,
          font: "11px '72', Arial, sans-serif", values: (_u, sp) => sp.map(fmtCompact),
        },
      ],
      series: [
        {},
        ...CLASSES.slice().reverse().map(barSeries),
      ],
      hooks: {
        setSelect: [uu => {
          const s = uu.select;
          if (s.width >= 4) {
            const from = uu.posToVal(s.left, "x"), to = uu.posToVal(s.left + s.width, "x");
            uu.setSelect({ left: 0, top: 0, width: 0, height: 0 }, false);
            // Con cursor.sync uPlot replica el arrastre en la otra gráfica: solo actúa la que originó el gesto.
            const mine = ownDrag; ownDrag = false;
            if (mine && handlers.onSelect && to > from) handlers.onSelect(from, to);
          }
        }],
        setCursor: [uu => paintTip(uu)],
        draw: [() => paintMarks()],
      },
    };
    u = new uPlot(opts, A.arr, parts.plot);
    parts.tip = el("div", "actTip"); parts.tip.hidden = true;
    parts.line = el("div", "actCurLine"); parts.line.hidden = true;
    parts.band = el("div", "actSelBand"); parts.band.hidden = true;
    parts.empty = el("div", "actEmpty", "No data in this range"); parts.empty.hidden = true;
    u.over.append(parts.band, parts.line, parts.tip, parts.empty);
    wireGestures(u.over);
    paintMarks();
    parts.empty.hidden = A.n > 0;
  }

  function wireGestures(over) {
    over.addEventListener("mousedown", ev => { down = { x: ev.clientX, y: ev.clientY }; ownDrag = true; });
    over.addEventListener("mouseup", ev => {
      if (!down) return;
      const moved = Math.hypot(ev.clientX - down.x, ev.clientY - down.y);
      down = null;
      if (moved >= 4) return;                 // arrastre: lo trata setSelect
      const rect = over.getBoundingClientRect();
      const ts = u.posToVal(ev.clientX - rect.left, "x");
      clearTimeout(clickTimer);
      // Retraso para no colocar el cursor dos veces cuando es un doble clic (que deshace el zoom).
      clickTimer = setTimeout(() => { handlers.onClick && handlers.onClick(ts); }, 230);
    });
    over.addEventListener("dblclick", () => { clearTimeout(clickTimer); handlers.onDblClick && handlers.onDblClick(); });
    over.addEventListener("mouseleave", () => { down = null; });
  }

  // ------------------------------------------------------------------ marcas (cursor, tramo, tooltip)
  function paintMarks() {
    if (!u || !parts.line) return;
    const pos = t => u.valToPos(t, "x");
    const inView = t => t != null && t >= view.from && t <= view.to;
    if (cur.mode !== "live" && inView(cur.ts)) {
      parts.line.hidden = false; parts.line.style.left = pos(cur.ts) + "px";
      parts.line.classList.toggle("paused", cur.mode === "paused");
    } else parts.line.hidden = true;
    const selFrac = cur.sel ? (Math.min(cur.sel.to, view.to) - Math.max(cur.sel.from, view.from)) / Math.max(1e-6, view.to - view.from) : 0;
    if (cur.sel && selFrac > 0 && selFrac < 0.95) {   // si el tramo ocupa casi toda la vista (zoom al tramo), la banda sobra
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
    const t = data.t0 + idx * data.step;
    const lines = [`<b>${fmtClock(t, data.step >= 3600 || view.to - view.from > 86400)}</b> <span class="actTipStep">· ${stepLabel(data.step)}</span>`];
    let tot = 0;
    for (const k of CLASSES.slice().reverse()) {
      const v = (data.counts[k] || [])[idx] || 0;
      if (legend.off[k]) continue;
      tot += v;
      if (v) lines.push(`<span class="actTipRow"><i style="background:${colors()[k]}"></i>${LABEL[k]}<em>${fmtNum(v)}</em></span>`);
    }
    lines.splice(1, 0, `<span class="actTipRow">Peticiones<em>${fmtNum(tot)}</em></span>`);
    tip.innerHTML = lines.join("");
    tip.hidden = false;
    const ow = uu.over.clientWidth, tw = tip.offsetWidth || 150;
    tip.style.left = Math.min(Math.max(0, left + 14), Math.max(0, ow - tw - 4)) + "px";
    tip.style.top = "6px";
  }

  function stepLabel(s) { return s >= 3600 ? `${s / 3600} h/intervalo` : s >= 60 ? `${s / 60} min/intervalo` : `${s} s/intervalo`; }

  // ------------------------------------------------------------------ API
  function refreshData() {
    if (!u) return;
    if (theme() !== themeSig) { build(); return; }
    const A = alignedData();
    u.setData(A.arr, true);
    if (parts.empty) parts.empty.hidden = A.n > 0;
    paintMarks();
  }

  function setData(d) { data = d; refreshData(); }
  function setView(v) { view = { from: v.from, to: v.to }; if (u) u.setData(u.data, true); paintMarks(); }
  function setCursor(c) { cur = { mode: c.mode, ts: c.ts, sel: c.sel || null }; paintMarks(); }
  function setLegend(l) { legend = Object.assign({}, legend, l); refreshData(); }
  function setOptions(o) { if (o.sync !== undefined && o.sync !== sync) { sync = !!o.sync; build(); } }
  function setNotice(text, kind) {
    if (!parts.notice) return;
    parts.notice.hidden = !text; parts.notice.textContent = text || ""; parts.notice.dataset.kind = kind || "info";
  }
  function resize() {
    if (!u || !parts.plot) return;
    const w = parts.plot.clientWidth;
    if (w > 50 && Math.abs(w - u.width) > 1) { u.setSize({ width: w, height: 250 }); paintMarks(); }
  }

  window.ActivityChart = { getView: () => ({ from: view.from, to: view.to }), mount, isMounted, setData, setView, setCursor, setLegend, setNotice, setOptions, resize, destroy };
})();
