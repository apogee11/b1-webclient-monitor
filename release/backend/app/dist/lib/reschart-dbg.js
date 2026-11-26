"use strict";
/*
 * Sección "Recursos
" (ObjectPage propia, debajo de Actividad): gráfica de líneas (uPlot) por servicio y servidor.
 *   - Comparte VISTA (zoom) y CURSOR con la gráfica de Actividad: el controlador le pasa la misma ventana y
 *     recibe los mismos gestos (arrastre = zoom, clic = cursor, doble clic = deshacer zoom).
 *   - La línea de seguimiento se sincroniza con Actividad por el `cursor.sync` nativo de uPlot (misma clave).
 *   - Recibe la respuesta cruda de GET /api/resources/chart; aquí se alinea, pliega y colorea.
 *   - CPU y Memoria siempre a la vez (paneles apilados, cada uno con su eje).
 *
 * API pública: window.ResChart { mount, isMounted, setData, setView, setCursor, setOptions, setNotice, resize, destroy }.
 * Nada toca el DOM al cargar (el script va en <head>).
 */
(() => {
  const pad = n => String(n).padStart(2, "0");
  const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; };
  const fmtClock = (t, withDate) => { const d = new Date(t * 1000); const h = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; return withDate ? `${pad(d.getDate())}/${pad(d.getMonth() + 1)} ${h}` : h; };
  const fmtPct = v => (v < 10 ? v.toFixed(1) : v.toFixed(0)) + "%";
  const fmtBytes = v => v >= 1073741824 ? (v / 1073741824).toFixed(v >= 1.07e10 ? 1 : 2) + " GB" : v >= 1048576 ? (v / 1048576).toFixed(0) + " MB" : v >= 1024 ? (v / 1024).toFixed(0) + " KB" : Math.round(v) + " B";
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

  // Color = servicio (nunca rango). Los plegados comparten el gris de «otros».
  const PALETTE = ["#2a78d6", "#eb6834", "#1baf7a", "#eda100", "#e87ba4", "#008300", "#4a3aa7", "#8c98a4"];
  const SLOT = { gate: 1, tcli: 2, servicelayer: 3, auth: 5, noti: 6, anly: 7, otros: 8 };
  const NAMES = { servicelayer: "Service Layer", sld: "SLD", keycloak: "Keycloak", licenseservice: "License Service", jobservice: "Job Service" };
  const nameOf = k => NAMES[k] || k;
  const DASHES = [[], [8, 5], [2, 4], [10, 4, 2, 4]];       // un trazo por servidor cuando hay varios
  const SYNC_KEY = "monitor-sync";

  const DEFAULT_OPTS = {
    cpuScale: "machine",         // machine (% de la máquina) | core (% de un núcleo)
    topN: 8,                     // series visibles antes de agrupar el resto en «otros»
    fold: ["extn", "rept", "sld", "keycloak", "licenseservice", "jobservice"],
    mode: "split",               // split (una línea por servidor y servicio) | sum (servicios sumados entre servidores)
    gaps: "break",               // break (hueco) | join (unir)
    sync: true,                  // línea de seguimiento enlazada con Actividad
    aliases: {},                 // detector -> nombre visible
  };

  let root = null, handlers = {}, ro = null;
  let payload = null, opts = Object.assign({}, DEFAULT_OPTS);
  let view = { from: 0, to: 1 };
  let cur = { mode: "live", ts: null, sel: null };
  let parts = {}, shaped = { cpu: null, mem: null };
  let themeSig = "", clickTimer = 0, down = null, ownDrag = false;
  let plots = { cpu: null, mem: null };

  const css = (name, fb) => { const v = root ? getComputedStyle(root).getPropertyValue(name).trim() : ""; return v || fb; };
  const theme = () => document.documentElement.className.indexOf("dark") >= 0 ? "d" : "l";
  const colorOf = svc => PALETTE[(SLOT[svc] || 8) - 1];
  const label = d => opts.aliases[d] || d;
  const plotH = () => 170;

  // ------------------------------------------------------------------ datos -> series alineadas
  function shape(kind) {
    const p = payload;
    const unit = kind === "mem" ? "mem" : "cpu";
    if (!p || !p.detectors || !p.detectors.length) return { xs: [view.from, view.to], series: [], n: 0, multi: false, unit, res: 10 };
    const res = Math.max(1, p.res || 10);
    const t0 = Math.floor(p.from / res) * res;
    const n = Math.min(2500, Math.max(2, Math.floor((p.to - t0) / res) + 1));
    const xs = Array.from({ length: n }, (_, i) => t0 + i * res);
    const field = kind === "mem" ? "priv" : (opts.cpuScale === "core" ? "cpu_core" : "cpu");
    const multi = p.detectors.length > 1;
    const sum = opts.mode === "sum";
    const memTot = {};
    p.detectors.forEach(d => { memTot[d.name] = d.mem_total || 0; });
    const raw = new Map();               // clave -> {det, svc, vals}
    const add = (key, det, svc, vals) => {
      let e = raw.get(key);
      if (!e) { e = { key, det, svc, vals: new Array(n).fill(null) }; raw.set(key, e); }
      for (let i = 0; i < n; i++) if (vals[i] != null) e.vals[i] = (e.vals[i] || 0) + vals[i];
    };
    p.detectors.forEach(d => {
      for (const [svc, cols] of Object.entries(d.svc || {})) {
        const vals = new Array(n).fill(null);
        const src = cols[field] || [];
        for (let j = 0; j < d.t.length; j++) {
          const i = Math.round((d.t[j] - t0) / res);
          if (i >= 0 && i < n && src[j] != null) vals[i] = src[j];
        }
        const group = svc;
        add(sum ? group : d.name + "|" + group, sum ? "" : d.name, group, vals);
      }
    });
    let list = [...raw.values()];
    // Huecos cortos (1-2 muestras perdidas por redondeo) se interpolan; los largos quedan como hueco.
    for (const e of list) fillShort(e.vals, opts.gaps === "join" ? Infinity : 2);
    list.sort((a, b) => (SLOT[a.svc] || 8) - (SLOT[b.svc] || 8) || a.det.localeCompare(b.det));
    const dets = p.detectors.map(d => d.name).sort();
    list.forEach(e => {
      e.name = sum ? nameOf(e.svc) : label(e.det) + " · " + nameOf(e.svc);
      e.memTotal = sum ? 0 : memTot[e.det] || 0;
      e.color = colorOf(e.svc);
      e.dash = (sum || !multi) ? [] : DASHES[dets.indexOf(e.det) % DASHES.length];
    });
    return { xs, series: list, n, multi: multi && !sum, unit, res };
  }

  function fillShort(v, maxRun) {
    let last = -1;
    for (let i = 0; i < v.length; i++) {
      if (v[i] == null) continue;
      if (last >= 0 && i - last > 1 && i - last - 1 <= maxRun) {
        for (let k = last + 1; k < i; k++) v[k] = v[last] + (v[i] - v[last]) * (k - last) / (i - last);
      }
      last = i;
    }
  }

  const fmtVal = (v, mem) => v == null ? "–" : (mem ? fmtBytes(v) : fmtPct(v));

  // ------------------------------------------------------------------ montaje
  function mount(el_, h) {
    if (!el_ || !window.uPlot) return false;
    if (root === el_ && parts.plots && el_.contains(parts.plots)) return true;
    destroy();
    root = el_; handlers = h || {};
    root.classList.add("actChart", "resTsChart");
    root.innerHTML = "";
    parts.notice = el("div", "actNotice"); parts.notice.hidden = true;
    parts.plots = el("div", "resPlots");
    root.append(parts.notice, parts.plots);
    ro = new ResizeObserver(() => resize());
    ro.observe(root);
    build();
    return true;
  }

  function isMounted() { return !!(root && parts.plots && root.isConnected); }

  function destroyPlots() {
    for (const k of ["cpu", "mem"]) {
      if (plots[k]) { plots[k].destroy(); plots[k] = null; }
    }
  }

  function destroy() {
    if (ro) { ro.disconnect(); ro = null; }
    destroyPlots();
    clearTimeout(clickTimer);
    parts = {}; root = null;
  }

  function alignedData(sh) {
    return { arr: [sh.xs, ...sh.series.map(s => s.vals)], vis: sh.series };
  }

  function reshape() {
    shaped.cpu = shape("cpu");
    shaped.mem = shape("mem");
  }

  function buildOne(kind, host) {
    const sh = shaped[kind];
    if (!sh || !host || !window.uPlot) return null;
    const mem = kind === "mem";
    const A = alignedData(sh);
    const axis = css("--act-axis", "#5b6573"), grid = css("--act-grid", "rgba(120,130,145,.22)");
    const w = Math.max(320, host.clientWidth || root.clientWidth || 640);
    const h = plotH();
    const o = {
      width: w, height: h,
      padding: [10, 6, 0, 0],
      legend: { show: false },
      cursor: {
        drag: { x: true, y: false, setScale: false, dist: 4 },
        points: { show: false },
        focus: { prox: -1 },
        sync: opts.sync ? { key: SYNC_KEY, scales: ["x", null], setSeries: false } : undefined,
      },
      select: { show: true },
      scales: {
        x: { time: true, range: () => [view.from, view.to] },
        v: { range: (_u, _mn, mx) => [0, Math.max(mem ? 1048576 : 1, (mx || 0) * 1.15)] },
      },
      axes: [
        {
          stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 }, size: 34, space: 70,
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
          scale: "v", stroke: axis, grid: { stroke: grid, width: 1 }, ticks: { show: false }, size: 58,
          font: "11px '72', Arial, sans-serif", values: (_u, sp) => sp.map(v => mem ? fmtBytes(v) : (v < 10 ? v.toFixed(1) : Math.round(v)) + "%"),
        },
      ],
      series: [{}, ...A.vis.map(s => ({
        label: s.name, scale: "v", stroke: s.color, width: 1.6, dash: s.dash.length ? s.dash : undefined,
        points: { show: false }, spanGaps: opts.gaps === "join",
      }))],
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
        setCursor: [uu => paintTip(uu, kind)],
        draw: [() => paintMarks(kind)],
      },
    };
    const u = new uPlot(o, A.arr, host);
    const tip = el("div", "actTip"); tip.hidden = true;
    const line = el("div", "actCurLine"); line.hidden = true;
    const band = el("div", "actSelBand"); band.hidden = true;
    const empty = el("div", "actEmpty", "No resource data in this range"); empty.hidden = A.vis.length > 0;
    u.over.append(band, line, tip, empty);
    wireGestures(u.over);
    host._resUi = { tip, line, band, empty };
    return u;
  }

  function build() {
    if (!parts.plots || !window.uPlot) return;
    destroyPlots();
    themeSig = theme();
    reshape();
    root.classList.add("dual");
    parts.plots.innerHTML = "";
    parts.wrap = { cpu: null, mem: null };
    for (const kind of ["cpu", "mem"]) {
      const wrap = el("div", "resPlotWrap");
      wrap.dataset.kind = kind;
      wrap.append(el("div", "resPlotLabel", kind === "mem" ? "Memory" : "CPU"));
      const plot = el("div", "actPlot");
      wrap.append(plot);
      parts.plots.append(wrap);
      parts.wrap[kind] = { wrap, plot };
      plots[kind] = buildOne(kind, plot);
    }
    paintMarksAll();
  }

  function wireGestures(over) {
    over.addEventListener("mousedown", ev => { down = { x: ev.clientX, y: ev.clientY }; ownDrag = true; });
    over.addEventListener("mouseup", ev => {
      if (!down) return;
      const moved = Math.hypot(ev.clientX - down.x, ev.clientY - down.y);
      down = null;
      if (moved >= 4) return;
      // El over pertenece a un uPlot concreto: localizar cuál.
      const owner = Object.values(plots).find(p => p && p.over === over);
      if (!owner) return;
      const rect = over.getBoundingClientRect();
      const ts = owner.posToVal(ev.clientX - rect.left, "x");
      clearTimeout(clickTimer);
      clickTimer = setTimeout(() => { handlers.onClick && handlers.onClick(ts); }, 230);
    });
    over.addEventListener("dblclick", () => { clearTimeout(clickTimer); handlers.onDblClick && handlers.onDblClick(); });
    over.addEventListener("mouseleave", () => { down = null; });
  }

  // ------------------------------------------------------------------ marcas y tooltip
  function paintMarks(kind) {
    const u = plots[kind];
    const ui = parts.wrap && parts.wrap[kind] && parts.wrap[kind].plot && parts.wrap[kind].plot._resUi;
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

  function paintMarksAll() {
    paintMarks("cpu");
    paintMarks("mem");
  }

  function paintTip(uu, kind) {
    const ui = parts.wrap && parts.wrap[kind] && parts.wrap[kind].plot && parts.wrap[kind].plot._resUi;
    const sh = shaped[kind];
    const tip = ui && ui.tip;
    if (!tip || !sh) return;
    const idx = uu.cursor.idx, left = uu.cursor.left;
    if (idx == null || left == null || left < 0 || idx >= sh.n) { tip.hidden = true; return; }
    const t = sh.xs[idx];
    const mem = kind === "mem";
    const rows = sh.series.map(s => ({ s, v: s.vals[idx] })).filter(r => r.v != null).sort((a, b) => b.v - a.v);
    const head = `<div class="actTipHead"><b>${fmtClock(t, view.to - view.from > 86400)}</b> <span class="actTipStep">· ${mem ? "memory" : "CPU"}</span></div>`;
    const lines = [];
    if (!rows.length) lines.push(`<span class="actTipRow">No sample</span>`);
    rows.forEach(r => lines.push(`<span class="actTipRow"><i style="background:${r.s.color}"></i>${esc(r.s.name)}<em>${fmtVal(r.v, mem)}${mem && r.s.memTotal ? " · " + (r.v / r.s.memTotal * 100).toFixed(1) + "% RAM" : ""}</em></span>`));
    tip.classList.add("actTipCols");
    // Siempre dos columnas: las filas se reparten a mitades (la 1.ª columna se llena primero).
    tip.innerHTML = head + `<div class="actTipGrid" style="grid-template-rows:repeat(${Math.max(1, Math.ceil(lines.length / 2))},auto)">${lines.join("")}</div>`;
    tip.hidden = false;
    const ow = uu.over.clientWidth, tw = tip.offsetWidth || 170;
    // CPU a la izquierda del cursor y Memoria a la derecha, para que no se solapen al ir sincronizadas.
    const x = mem ? left + 14 : left - tw - 14;
    tip.style.left = Math.min(Math.max(0, x), Math.max(0, ow - tw - 4)) + "px";
    tip.style.top = "6px";
  }

  // ------------------------------------------------------------------ API
  let sig = "";
  function refresh(force) {
    if (!parts.plots) return;
    reshape();
    const keys = [
      opts.cpuScale,
      opts.sync,
      opts.gaps,
      theme(),
      shaped.cpu ? shaped.cpu.series.map(s => s.key + s.color + s.dash).join(",") : "",
    ].join("|");
    if (force || keys !== sig || !plots.cpu || !plots.mem) { sig = keys; build(); return; }
    // Mismas series: solo cambian los valores, se conserva el cursor y el tooltip.
    for (const kind of ["cpu", "mem"]) {
      const u = plots[kind], sh = shaped[kind];
      if (!u || !sh) continue;
      const A = alignedData(sh);
      u.setData(A.arr, true);
      const ui = parts.wrap[kind] && parts.wrap[kind].plot && parts.wrap[kind].plot._resUi;
      if (ui && ui.empty) ui.empty.hidden = A.vis.length > 0;
    }
    paintMarksAll();
  }

  function setData(p) { payload = p; refresh(); }
  function setView(v) {
    view = { from: v.from, to: v.to };
    for (const kind of ["cpu", "mem"]) {
      const u = plots[kind];
      if (u) u.setData(u.data, true);
    }
    paintMarksAll();
  }
  function setCursor(c) { cur = { mode: c.mode, ts: c.ts, sel: c.sel || null }; paintMarksAll(); }
  function setOptions(o) {
    const syncChanged = o && o.sync !== undefined && o.sync !== opts.sync;
    opts = Object.assign({}, opts, o);
    if (parts.plots) refresh(syncChanged);
  }
  function setNotice(text, kind) {
    if (!parts.notice) return;
    parts.notice.hidden = !text; parts.notice.textContent = text || ""; parts.notice.dataset.kind = kind || "info";
  }
  function resize() {
    const h = plotH();
    for (const kind of ["cpu", "mem"]) {
      const u = plots[kind];
      const host = parts.wrap && parts.wrap[kind] && parts.wrap[kind].plot;
      if (!u || !host) continue;
      const w = host.clientWidth;
      if (w > 50 && (Math.abs(w - u.width) > 1 || u.height !== h)) {
        u.setSize({ width: w, height: h });
      }
    }
    paintMarksAll();
  }

  window.ResChart = { getView: () => ({ from: view.from, to: view.to }), mount, isMounted, setData, setView, setCursor, setOptions, setNotice, resize, destroy, DEFAULT_OPTS };
})();
