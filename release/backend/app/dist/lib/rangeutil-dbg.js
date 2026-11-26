/* Lógica pura del rango de tiempo (sin DOM): resolución, validación y zoom con rueda.
   Global `window.RangeUtil` en el navegador y `module.exports` en node (tests/rangeutil.test.mjs). */
(function (root) {
  "use strict";
  // Espejo de AlmacenConstantes (src/B1Monitor.Backend.Core/Store/Util/AlmacenConstantes.cs) y de EventStore.Queries.cs::Series.
  const RES_CHOICES = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 3600];
  const TIERS = [60, 600, 3600];
  const AGG60_KEEP_S = 86400, EVENTS_MAX_WINDOW_S = 7200, EVENTS_PATH_MAX_S = 1800, MAX_POINTS_CAP = 2000;
  const MIN_SPAN_S = 10;

  /** max_points que pide la UI según el ancho (px) de la gráfica de Actividad. */
  function maxPointsFor(width) { return Math.max(120, Math.min(900, Math.round((width - 100) / 2.5))); }

  function auto(span, mp) {
    for (const x of RES_CHOICES) if (span / x <= mp) return x;
    return RES_CHOICES[RES_CHOICES.length - 1];
  }

  /** Segundos por punto que elegirá el backend (misma regla que `EventStore.Series` con res=auto). */
  function resolucion(from, to, now, maxPoints) {
    const mp = Math.max(10, Math.min(maxPoints || 600, MAX_POINTS_CAP));
    // Ventana pegada a «ahora»: el reloj del backend va unos segundos por delante al recibir la petición (medido: 2 h y 24 h exactas caen al otro lado del umbral).
    if (to >= now - 5) { to += 5; now += 5; }
    const span = to - from;
    let r = auto(span, mp);
    if ((r < 60 || span <= EVENTS_PATH_MAX_S) && span <= EVENTS_MAX_WINDOW_S) return r; // camino por eventos
    r = Math.max(r, 60);
    for (;;) {
      const tier = TIERS.slice().reverse().find(t => r % t === 0 && t <= r && (t !== 60 || from >= now - AGG60_KEEP_S));
      if (tier || r >= 3600) return tier ? r : 3600;
      r = RES_CHOICES.find(x => x > r);   // el agregado pedido está purgado: sube al siguiente
    }
  }

  function textoRes(s) {
    if (s >= 3600) return `${s / 3600} h`;
    if (s >= 60) return `${s / 60} min`;
    return `${s} s`;
  }
  function textoDur(s) {
    s = Math.round(s);
    if (s >= 86400 * 2 - 1) return `${+(s / 86400).toFixed(1)} days`;
    if (s >= 3600) return `${+(s / 3600).toFixed(1)} h`;
    if (s >= 60) return `${+(s / 60).toFixed(1)} min`;
    return `${s} s`;
  }
  const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
  const p2 = n => String(n).padStart(2, "0");
  /** «25/10 14:20 → 14:25» en hora local; con segundos si el rango es corto, con fecha en ambos si cruza de día. */
  function textoRango(from, to) {
    const a = new Date(from * 1000), b = new Date(to * 1000), sec = to - from <= 1800;
    const hm = d => `${p2(d.getHours())}:${p2(d.getMinutes())}${sec ? ":" + p2(d.getSeconds()) : ""}`;
    const dm = d => `${d.getDate()} ${MONTHS[d.getMonth()]}`;
    const sameDay = dm(a) === dm(b);
    return `${dm(a)} ${hm(a)} → ${sameDay ? "" : dm(b) + " "}${hm(b)}`;
  }

  /** Valida un Desde/Hasta (s epoch). Devuelve {ok, from, to, msg}; `retFrom` = inicio de lo que guarda el backend (0 = desconocido). */
  function validarRango(from, to, now, retFrom) {
    if (!(from > 0) || !(to > 0)) return { ok: false, msg: "Pick a start and an end date and time." };
    if (!(to > from)) return { ok: false, msg: "“To” must be after “From”." };
    if (from > now) return { ok: false, msg: "“From” is in the future: there is no data yet." };
    if (retFrom > 0 && to <= retFrom) return { ok: false, msg: "Outside the available history: the oldest is " + textoRango(retFrom, retFrom).split(" → ")[0] + "." };
    if (retFrom > 0 && from < retFrom) return { ok: false, msg: "“From” is outside the available history (the oldest is " + textoRango(retFrom, retFrom).split(" → ")[0] + ")." };
    if (Math.min(to, now) - from < 60) return { ok: false, msg: "The span must be at least 1 minute." };
    return { ok: true, from, to: Math.min(to, now), msg: to > now ? "“To” is set to now." : "" };
  }

  /** Factor de zoom de un paso de rueda (deltaY>0 aleja). Suave y proporcional al delta. */
  function factorRueda(deltaY, deltaMode) {
    const px = deltaMode === 1 ? deltaY * 16 : deltaMode === 2 ? deltaY * 400 : deltaY;
    return Math.exp(Math.max(-300, Math.min(300, px)) * 0.0015);
  }

  /** Nueva vista tras zoom por `factor` (<1 acerca) con el punto `frac` (0..1) del ancho fijo; acotada a [min, max]. */
  function zoomEnPuntero(view, factor, frac, min, max) {
    const span0 = view.to - view.from;
    const lim = max - min;
    const span = Math.max(MIN_SPAN_S, Math.min(span0 * factor, lim > MIN_SPAN_S ? lim : span0));
    const pivot = view.from + span0 * frac;
    let from = pivot - span * frac, to = from + span;
    if (to > max) { to = max; from = to - span; }
    if (from < min) { from = min; to = from + span; }
    return { from, to };
  }

  /** «Window: 5 min» / «Window: 7 days»: la duración de la ventana (no la resolución). */
  function textoVentana(span) { return "Window: " + textoDur(span); }
  /** «1 point = 10 s»: resolución de las series, aparte y discreta. */
  function textoPuntos(res) { return `1 point = ${textoRes(res)}`; }

  const api = { textoVentana, textoPuntos, RES_CHOICES, maxPointsFor, resolucion, textoRes, textoDur, textoRango, validarRango, factorRueda, zoomEnPuntero };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else root.RangeUtil = api;
})(typeof window !== "undefined" ? window : globalThis);
