"use strict";

sap.ui.define([], function () {
  "use strict";

  /**
   * Cliente SSE del monitor:
   * - /api/stream/full → paquetes cada ~0.5 s (tabla, recursos, stats)
   * @namespace sei.monitor.wc.service
   */

  /** `GET /api/series` (columnar, ya agregado): contadores por clase de estado por intervalo. */

  /** `GET /api/events/window` (keyset): página de eventos alrededor de un instante. Para la tabla en histórico. */

  /** `GET /api/resources/at`. */

  /** Estado de la purga que devuelve el backend en `/api/settings`. */

  /** `GET /api/alerts`: avisos de caída por correo. La contraseña SMTP nunca viaja hacia la UI. */

  /** `GET`/`PUT /api/settings`: sondeo del poller y retención/purga de la SQLite central. */

  /** Un elemento de `GET /api/detectors`. Modelo push: el detector
   * empuja al backend (POST /api/ingest), asi que "salud" es "cuando empujo por ultima vez", no el
   * resultado de un sondeo del backend hacia el (ya no existe tal sondeo). */

  const FULL_STREAM = "/api/stream/full";
  const RECONNECT_MS = 2000;

  /**
   * Path relativo en same-origin (dist servido por el backend o proxy).
   * En `npm start` (:8908) o portproxy :80→:8908 apunta al API :8909 (CORS en el backend).
   */
  function apiUrl(path) {
    if (typeof location === "undefined") {
      return path;
    }
    const p = location.port;
    // "" = puerto HTTP por defecto (80), p. ej. http://HOSTNAME/ vía portproxy
    if (p === "8908" || p === "80" || p === "") {
      return `${location.protocol}//${location.hostname}:8909${path}`;
    }
    return path;
  }

  /** Fila compacta (array + schema) → objeto. Objetos legacy se dejan igual. */
  function expandRow(row, schema) {
    if (row == null) {
      return null;
    }
    if (Array.isArray(row)) {
      if (!schema || !schema.length) {
        return null;
      }
      const o = {};
      const n = Math.min(row.length, schema.length);
      for (let i = 0; i < n; i++) {
        const v = row[i];
        if (v !== null && v !== undefined) {
          o[schema[i]] = v;
        }
      }
      return o;
    }
    if (typeof row === "object") {
      return row;
    }
    return null;
  }
  class MonitorStream {
    stopped = false;
    intentionalClose = false;
    full = {
      es: null,
      timer: null,
      open: false
    };
    /** Schema del canal full (snapshot + cada batch). */
    fullSchema = null;
    constructor(handlers) {
      this.handlers = handlers;
      this.fullUrl = apiUrl(FULL_STREAM);
    }

    /** Schema actual (para expandir filas fuera del stream). */
    getSchema() {
      return this.fullSchema;
    }

    /** Abre (o reabre) las conexiones EventSource necesarias. */
    connect() {
      this.stopped = false;
      this.intentionalClose = false;
      this._openSlot(this.full, this.fullUrl, "full");
    }

    /** Cierra sin reconectar. */
    disconnect() {
      this.stopped = true;
      this.intentionalClose = true;
      this._closeSlot(this.full);
    }

    /** POST /api/clear con cabecera de monitor. */
    async clear() {
      return fetch(apiUrl("/api/clear"), {
        method: "POST",
        headers: {
          "X-Monitor": "1"
        }
      });
    }

    /** GET /api/event/:id — detalle completo (cabeceras/cuerpos). */
    async fetchEvent(id) {
      const r = await fetch(apiUrl("/api/event/" + id));
      if (!r.ok) {
        return {
          id,
          error: "The detail is no longer in memory (ring buffer full)."
        };
      }
      return r.json();
    }

    /** URL de exportación (abrir en ventana). */
    exportUrl() {
      return apiUrl("/api/export");
    }

    /** GET /api/series — datos agregados para la gráfica (nunca eventos crudos). `qs` ya lleva from/to/res/filtros. */
    async fetchSeries(qs, signal) {
      const r = await fetch(apiUrl("/api/series?" + qs.toString()), {
        signal
      });
      if (!r.ok) {
        throw new Error("Could not load the series (" + r.status + ")");
      }
      return await r.json();
    }

    /** GET /api/events/window — eventos por ventana/keyset (tabla de Tráfico en modo histórico). */
    async fetchEventsWindow(qs, signal) {
      const r = await fetch(apiUrl("/api/events/window?" + qs.toString()), {
        signal
      });
      if (!r.ok) {
        throw new Error("Could not load the event window (" + r.status + ")");
      }
      return await r.json();
    }

    /** GET /api/resources/at — muestra de recursos más cercana (≤ ts). `sample` null + `gap` si no hay a menos de ~15 s. */
    async fetchResourcesAt(ts, signal) {
      const r = await fetch(apiUrl("/api/resources/at?ts=" + ts.toFixed(3)), {
        signal
      });
      if (!r.ok) {
        throw new Error("Could not load the resource sample (" + r.status + ")");
      }
      return await r.json();
    }

    /** GET /api/resources/chart — series por servidor y servicio para la gráfica de Recursos. */
    async fetchResourcesChart(qs, signal) {
      const r = await fetch(apiUrl("/api/resources/chart?" + qs.toString()), {
        signal
      });
      if (!r.ok) {
        throw new Error("Could not load the resource chart (" + r.status + ")");
      }
      return r.json();
    }

    /** GET /api/availability — intervalos de caída de servicios (y tramos sin datos) del rango. */
    async fetchAvailability(from, to, signal) {
      const r = await fetch(apiUrl(`/api/availability?from=${from.toFixed(3)}&to=${to.toFixed(3)}`), {
        signal
      });
      if (!r.ok) {
        throw new Error("Could not load availability (" + r.status + ")");
      }
      return r.json();
    }

    /** POST /api/history/clear — borra TODO el histórico guardado (eventos, agregados, recursos, sesiones). */
    async clearHistory() {
      const r = await fetch(apiUrl("/api/history/clear"), {
        method: "POST",
        headers: {
          "X-Monitor": "1",
          "Content-Type": "application/json"
        },
        body: JSON.stringify({
          confirm: true
        })
      });
      if (!r.ok) {
        throw new Error("Could not delete the history (" + r.status + ")");
      }
      return r.json();
    }

    /** GET /api/settings. */
    async getSettings() {
      const r = await fetch(apiUrl("/api/settings"));
      if (!r.ok) {
        throw new Error("Could not read the settings (" + r.status + ")");
      }
      return await r.json();
    }

    /** PUT /api/settings (cabecera X-Monitor: 1, igual convención que /api/clear). Devuelve el estado final aplicado. */
    async updateSettings(partial) {
      const r = await fetch(apiUrl("/api/settings"), {
        method: "PUT",
        headers: {
          "X-Monitor": "1",
          "Content-Type": "application/json"
        },
        body: JSON.stringify(partial)
      });
      if (!r.ok) {
        throw new Error((await r.text()) || "Could not save the settings (" + r.status + ")");
      }
      return await r.json();
    }

    /** GET /api/alerts: SMTP (sin contraseña: solo `has_password`), grupos de destinatarios y casilla de «restablecido». */
    async getAlerts() {
      const r = await fetch(apiUrl("/api/alerts"));
      if (!r.ok) {
        throw new Error("Could not read the alert settings (" + r.status + ")");
      }
      return await r.json();
    }

    /** PUT /api/alerts/{recipients|smtp}. El backend responde 422 con `error` legible si el correo de prueba no sale (y entonces no guarda). */
    async saveAlerts(what, body) {
      const r = await fetch(apiUrl("/api/alerts/" + what), {
        method: "PUT",
        headers: {
          "X-Monitor": "1",
          "Content-Type": "application/json"
        },
        body: JSON.stringify(body)
      });
      const j = await r.json().catch(() => ({}));
      if (!r.ok) {
        throw new Error(j.error || "Could not save (" + r.status + ")");
      }
      return j;
    }

    /** GET /api/detectors — salud de cada detector sondeado por el poller. */
    async fetchDetectors() {
      const r = await fetch(apiUrl("/api/detectors"));
      if (!r.ok) {
        throw new Error("Could not get the detector status (" + r.status + ")");
      }
      const d = await r.json();
      return d.detectors || [];
    }
    _liveNotify() {
      if (this.full.open) {
        this.handlers.onOpen?.();
      } else {
        this.handlers.onError?.();
      }
    }
    _openSlot(slot, url, kind) {
      this._closeEs(slot);
      if (this.stopped) {
        return;
      }
      const es = new EventSource(url);
      slot.es = es;
      es.addEventListener("open", () => {
        slot.open = true;
        this._liveNotify();
      });
      es.addEventListener("error", () => {
        slot.open = false;
        this._liveNotify();
        if (!this.intentionalClose && es.readyState === EventSource.CLOSED) {
          this._scheduleReconnect(slot, url, kind);
        }
      });
      if (kind === "full") {
        es.addEventListener("snapshot", m => {
          try {
            const d = JSON.parse(m.data);
            if (d.schema) {
              this.fullSchema = d.schema;
            }
            if (Array.isArray(d.events) && d.schema) {
              d.events = d.events.map(row => expandRow(row, d.schema)).filter(x => !!x);
            }
            this.handlers.onSnapshot?.(d);
            if (d.status) {
              this.handlers.onStatus?.(d.status);
            }
          } catch {
            /* snapshot malformado */
          }
        });
        es.addEventListener("batch", m => {
          try {
            const raw = JSON.parse(m.data);
            let items;
            let schema = this.fullSchema;
            const t = Array.isArray(raw) ? undefined : raw?.t;
            if (Array.isArray(raw)) {
              items = raw;
            } else if (raw && Array.isArray(raw.items)) {
              items = raw.items;
              if (raw.schema) {
                schema = raw.schema;
                this.fullSchema = raw.schema;
              }
            } else {
              return;
            }
            const expanded = items.map(([k, p]) => {
              if (k === "ev") {
                const o = expandRow(p, schema);
                return o ? [k, o] : [k, p];
              }
              return [k, p];
            });
            this.handlers.onBatch?.(expanded, {
              t
            });
          } catch {
            /* batch malformado */
          }
        });
      }
    }
    _scheduleReconnect(slot, url, kind) {
      if (this.stopped || slot.timer) {
        return;
      }
      slot.timer = setTimeout(() => {
        slot.timer = null;
        if (!this.stopped) {
          this._openSlot(slot, url, kind);
        }
      }, RECONNECT_MS);
    }
    _closeSlot(slot) {
      if (slot.timer) {
        clearTimeout(slot.timer);
        slot.timer = null;
      }
      slot.open = false;
      this._closeEs(slot);
    }
    _closeEs(slot) {
      if (slot.es) {
        try {
          slot.es.close();
        } catch {
          /* ignore */
        }
        slot.es = null;
      }
    }
  }
  MonitorStream.apiUrl = apiUrl;
  MonitorStream.expandRow = expandRow;
  return MonitorStream;
});