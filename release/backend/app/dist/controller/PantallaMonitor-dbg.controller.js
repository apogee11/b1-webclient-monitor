"use strict";

sap.ui.define(["sap/ui/core/mvc/Controller", "sap/ui/model/json/JSONModel", "../service/MonitorStream", "sap/m/MessageToast", "sap/m/Dialog", "sap/m/DateTimePicker", "sap/m/Button", "sap/m/Label", "sap/m/MessageStrip", "sap/m/VBox", "sap/m/Input", "sap/m/Select", "sap/m/MessageBox", "sap/ui/core/Item"], function (Controller, JSONModel, __MonitorStream, MessageToast, Dialog, DateTimePicker, Button, Label, MessageStrip, VBox, Input, Select, MessageBox, Item) {
  "use strict";

  function _interopRequireDefault(obj) {
    return obj && obj.__esModule && typeof obj.default !== "undefined" ? obj.default : obj;
  }
  const MonitorStream = _interopRequireDefault(__MonitorStream);
  const expandRow = __MonitorStream["expandRow"];
  const apiUrl = __MonitorStream["apiUrl"];
  const MAX_ROWS = 700;
  /** Cap duro del Map en el browser: solo lo que cabe en la tabla (nada más). */
  const EVENT_CAP = MAX_ROWS;
  /** Filas por página en Tráfico (paginación obligatoria; no growing/scroll infinito). */
  const TRAFFIC_PAGE_SIZE = 50;
  /** Cadencia del playout de la tabla: cada tick saca las filas cuya hora (ts + retardo) ya llegó. */
  const TICK_MS = 100;
  /** KPIs / chips de filtro: no más rápido que el stream. */
  const AUX_MS = 500;
  /** Usuarios conectados: cambia poco, no hace falta más ritmo que este. */
  const SESSIONS_MS = 5000;
  /** Retardo de reproducción de la tabla (ms), cada fila sale en `ts + retardo`. */
  const PLAYOUT_MIN = 700;
  const PLAYOUT_MAX = 1500;
  /** Duración del fundido de una fila nueva (ms); se cuenta desde que sale, no desde que UI5 la pinta. */
  const ROW_FRESH_MS = 1400;
  /** Si en un tick salen más filas que estas, no se animan (evita el parpadeo de una ráfaga tras reanudar). */
  const ROW_FRESH_MAX_BURST = 30;
  /** Si el cursor está a menos de esto (s) del borde del directo, se considera «en vivo». */
  const LIVE_SNAP_S = 1.5;
  /** Ventana por defecto de la gráfica en vivo (s). */
  const DEFAULT_SPAN_S = 900;
  /** `lib/rangeutil.js` (lógica pura del rango; la prueban los tests de node). */
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const RU = () => window.RangeUtil;
  /** Rangos rápidos de la gráfica (s): 5 min, 1 h, 6 h, 24 h, 7 d. */
  const RANGE_SPANS = [300, 3600, 21600, 86400, 604800, 2592000];
  const SENSITIVE_HEADER = /^(authorization|proxy-authorization|cookie|set-cookie|x-csrf-token|x-api-key|x-auth-token|x-sap-.*token|sessionid)$/i;

  /** Servicios conocidos del Web Client (orden fijo en el filtro). */
  const SVC_KEYS = ["gate", "tcli", "servicelayer", "auth", "noti", "anly", "extn", "rept", "sld", "keycloak", "licenseservice", "jobservice"];

  /** Sesión de Service Layer, tal como la expone GET /api/sessions. */

  /** Sesión de Web Client, tal como la expone GET /api/sessions. */

  /** Fila ya formateada: mismas columnas básicas en Web Client y Service Layer. */

  /** Una sesión individual (para el historial al desplegar el usuario). */

  /**
   * Fila visible en la tabla de usuarios.
   * Varias sesiones activas del mismo usuario se apilan; solo la de arriba lleva flecha.
   * `bucket` distingue las dos tablas al expandir el historial compartido.
   */

  /** Fila de la tabla de salud de detectores (servidor), a partir de GET /api/detectors. Modelo
   * push: "salud" = hace cuanto empujo por ultima vez este detector (ya no hay sondeo del backend). */

  /** Respuesta de `GET /api/resources/chart`. */

  /** Ajustes de las gráficas: por persona, en el navegador (localStorage). Alias de servidor: en el backend. */

  const GFX_KEY = "monitor.gfx";
  const GFX_DEFAULT = {
    syncZoom: true,
    syncCursor: true,
    cpuScale: "machine",
    topN: 8,
    fold: "extn,rept,sld,keycloak,licenseservice,jobservice",
    mode: "split",
    gaps: "break",
    server: "",
    maxPoints: 300
  };

  /** Motivo de aviso a los suscriptores del cursor (ver `cursorSubscribe`). */

  /** Estado público del cursor (`ts` null en live; `liveEdge` = ahora del servidor estimado). */

  /** Datos de la gráfica, columnares (de GET /api/series). */

  /** Muestra de recursos (backend): solo los campos que usa la cabecera. */
  /**
   * Pantalla principal del monitor B1 WebClient.
   * @namespace sei.monitor.wc.controller
   */
  const PantallaMonitor = Controller.extend("sei.monitor.wc.controller.PantallaMonitor", {
    constructor: function constructor() {
      Controller.prototype.constructor.apply(this, arguments);
      this._events = new Map();
      this._dirty = new Set();
      /** Ids ya visibles en la tabla (el resto espera a que llegue su hora en el playout). */
      this._revealedIds = new Set();
      /** performance.now() en que sale cada fila (ts + retardo) y en que se muestra su desenlace (te + retardo). */
      this._showAt = new Map();
      this._doneAt = new Map();
      /** Ids con algo pendiente de mostrar (salir o completarse). */
      this._sched = new Set();
      /** Filas ya construidas (id → clave de versión + fila): solo se rehace la que cambia. */
      this._rowCache = new Map();
      /** Momento (performance.now) en que salió cada fila: el fundido depende de su edad, no del pintado. */
      this._freshAt = new Map();
      this._freshRaf = 0;
      this._tableDom = null;
      this._tableMo = null;
      /** Reloj: desfase servidor→navegador (mínimo de las muestras) y retardo adaptativo. */
      this._offSamples = [];
      this._offMin = NaN;
      this._jitEma = 0;
      this._ivMs = 500;
      /** Servidor (s): hora del último paquete SSE con datos (= último envío de un detector). */
      this._horizon = 0;
      this._delay = 900;
      this._selected = null;
      /** Detalle visible (resumen lean o completo tras pedir Petición/Respuesta). */
      this._dcache = null;
      /** True cuando `_dcache` ya incluye cabeceras/cuerpos de GET /api/event. */
      this._dcacheFull = false;
      /** El evento del detalle viene de un log (sin cabeceras ni cuerpos): cambia el texto de «vacío». */
      this._detalleEsLog = false;
      /** Carga en curso del detalle completo (evita peticiones duplicadas). */
      this._dfullLoad = null;
      this._applyTimer = null;
      this._svcFilterTimer = null;
      this._lastRes = null;
      this._lastStatus = null;
      this._kpiTimer = null;
      this._sessionsTimer = null;
      this._lastSessions = null;
      /** Grupos de usuario desplegados (historial visible) en cada tabla. */
      this._sessionExpanded = {
        web: new Set(),
        sl: new Set()
      };
      /** Ajustes (Fase 3): salud de detectores, mismo patrón de polling que Usuarios. */
      this._detectorsTimer = null;
      /** Cursor global (ver sección «Cursor global de tiempo»). Fuente de verdad interna; `/cursor` en el modelo es su reflejo. */
      this._cur = {
        mode: "live",
        anchorWall: 0,
        anchorTs: 0,
        sel: null,
        win: {
          from: 0,
          to: 0,
          follow: "live",
          spanSec: DEFAULT_SPAN_S
        },
        gen: 0
      };
      this._cursorListeners = new Set();
      this._cursorTimer = null;
      this._cursorTickN = 0;
      /** Histórico (cursor no live): tabla de Tráfico paginada por keyset, recursos y usuarios en el instante `ts`. */
      this._hMode = "live";
      this._h = {
        events: [],
        next: null,
        hasMore: false,
        partial: false,
        loading: false
      };
      this._hReq = 0;
      this._hTickN = 0;
      this._hGap = false;
      this._hResReq = 0;
      this._hLeaveReq = 0;
      /** Gráfica de Actividad. */
      this._actRoot = null;
      this._chartData = null;
      this._chartGen = 0;
      this._chartAbort = null;
      this._chartDebounce = null;
      this._chartBusy = false;
      this._chartLastFetch = 0;
      this._chartTickN = 0;
      this._chartSig = "";
      this._zoomStack = [];
      /** Diálogo «Personalizado»: desde / hasta con minuto exacto. */
      this._rangeDlg = null;
      this._rangeFrom = null;
      this._rangeTo = null;
      this._rangeMsg = null;
      /** Rueda: ráfaga en curso (una sola entrada en «deshacer») y temporizador de cierre. */
      this._wheelBurst = false;
      this._wheelTimer = null;
      this._onWheel = null;
      /** Gráfica de Recursos
      (lib/reschart.js), enlazada a la vista y al cursor de Actividad. */
      this._resRoot = null;
      this._latRoot = null;
      this._downRoot = null;
      this._downPayload = null;
      this._downGen = 0;
      this._downAbort = null;
      this._resPayload = null;
      this._resGen = 0;
      this._resAbort = null;
      /** Ventana propia de la gráfica de Recursos; solo se usa con «Sincronizar zoom» desactivado. */
      this._resLocal = null;
      this._gfx = {
        ...GFX_DEFAULT
      };
      this._aliases = {};
      this._retentionFrom = 0;
      this._navigateAttached = false;
      this._onKeyDown = null;
      this._hand = false;
      this._onPanDown = null;
    },
    onInit: function _onInit() {
      const svcOff = this._loadSvcOff();
      this._model = new JSONModel({
        messageVisible: false,
        messageText: "",
        messageType: "Information",
        live: false,
        kpi: this._emptyKpi(),
        paused: false,
        pauseLabel: "Pausar",
        kind: {
          http: true,
          ws: true,
          flow: false
        },
        status: {
          s0: true,
          s2: true,
          s3: true,
          s4: true,
          s5: true
        },
        trafficTrace: "",
        trafficTraceLabel: "",
        trafficSess: "",
        trafficSessLabel: "",
        cnt: {
          http: 0,
          ws: 0,
          flow: 0,
          s0: 0,
          s2: 0,
          s3: 0,
          s4: 0,
          s5: 0,
          err: 0,
          total: 0
        },
        pendingLabel: "",
        emptyHint: "",
        detailVisible: false,
        detailTitle: "Detalle",
        detailTab: "summary",
        detailIsHttp: false,
        detailIsWs: false,
        detailMask: false,
        stats: {
          packets: 0,
          flows: 0,
          events: 0,
          connection: "disconnected"
        },
        trafficVisible: [],
        trafficCountLabel: "0 events",
        trafficPage: 1,
        trafficPageSize: TRAFFIC_PAGE_SIZE,
        trafficPageLabel: "Page 1 of 1",
        trafficPrevEnabled: false,
        trafficNextEnabled: false,
        svcFilters: [],
        svcOff,
        sessions: {
          webRows: [],
          slRows: [],
          webCountLabel: "No data",
          slCountLabel: "No data"
        },
        /** Sección «Retención y ubicaciones» (GET/PUT /api/settings). */
        retencion: {
          dias: 30,
          maxMb: 1024,
          dataDir: "",
          storePath: ""
        },
        /** Tarjeta «Detector data sending» (push_interval_seconds de /api/settings). */
        envio: {
          segundos: 1.5,
          editing: false
        },
        ajustes: {
          detectors: [],
          detectorsCountLabel: "No data"
        },
        /** Avisos de caída: SMTP (solo lectura hasta «Editar») y grupos de destinatarios. */
        alerts: {
          types: PantallaMonitor.ALERT_TYPES,
          editing: false,
          edit: {
            host: "",
            port: "587",
            security: "starttls",
            user: "",
            from: "",
            password: ""
          },
          configured: false,
          statusText: "Not configured",
          statusState: "Warning",
          sender: "",
          smtpMsg: "",
          smtpMsgType: "Information",
          recipients: []
        },
        /** Cursor global de tiempo (ver `_syncCursorModel`). */
        cursor: {
          mode: "live",
          view: "live",
          ts: null,
          anchorWall: 0,
          anchorTs: 0,
          liveEdge: 0,
          lagSec: 0,
          historic: false,
          sel: null,
          win: {
            from: 0,
            to: 0,
            follow: "live",
            spanSec: DEFAULT_SPAN_S
          },
          label: "Live",
          sub: "",
          selLabel: "",
          selRange: "",
          loading: false,
          gen: 0
        },
        gfx: {
          ...this._gfxLoad()
        },
        resChart: {
          serverItems: [{
            key: "",
            text: "All servers"
          }],
          info: ""
        },
        chart: {
          subtitle: "Requests per interval, stacked by status",
          info: "",
          range: "",
          hand: false,
          loading: false
        }
      });
      this.getView().setModel(this._model, "monitor");
      this._gfx = {
        ...this._model.getProperty("/gfx")
      };
      // El detalle es HTML inyectado: se repinta cada vez que UI5 renderiza el contenedor (p. ej. al hacerse visible el panel).
      this.byId("detailBody")?.addEventDelegate({
        onAfterRendering: () => this._paintDetail()
      });
      this._stream = new MonitorStream({
        onOpen: () => this._setLive(true),
        onError: () => this._setLive(false),
        onSnapshot: d => this._onSnapshot(d),
        onBatch: (items, meta) => this._onBatch(items, meta),
        onStatus: s => this._showStatus(s)
      });
      this._stream.connect();
      this._applyTimer = setInterval(() => this._tick(), TICK_MS);
      this.byId("trafficTable")?.addEventDelegate({
        onAfterRendering: () => this._observeTable()
      });
      this._svcFilterTimer = setInterval(() => this._refreshSvcFilters(), AUX_MS);
      this._kpiTimer = setInterval(() => this._refreshKpis(), AUX_MS);
      this._sessionsTimer = setInterval(() => this._refreshSessions(), SESSIONS_MS);
      this._detectorsTimer = setInterval(() => {
        this._refreshDetectors();
        void this._loadSettings();
      }, SESSIONS_MS);
      this._cursorTimer = setInterval(() => this._cursorClock(), 250);
      this.cursorSubscribe((c, reason) => this._onCursorChange(c, reason));
      window.__monitorCtl = this;
      this._syncCursorModel();
      this._refreshSvcFilters();
      this._refreshKpis();
      this._refreshSessions();
      this._refreshDetectors();
      void this._loadSettings();
      void this._loadAlerts();
      this._onKeyDown = ev => {
        if (ev.key === "Escape") {
          this._closeDetail();
        }
      };
      document.addEventListener("keydown", this._onKeyDown);
      this._onPanDown = ev => this._panStart(ev);
      document.addEventListener("pointerdown", this._onPanDown, true);
      this._onWheel = ev => this._wheelZoom(ev);
      document.addEventListener("wheel", this._onWheel, {
        capture: true,
        passive: false
      });
    },
    onAfterRendering: function _onAfterRendering() {
      this._ensureChart();
      // ObjectPage puede montar secciones con retraso.
      [200, 800, 2000].forEach(ms => {
        setTimeout(() => this._ensureChart(), ms);
      });
      if (!this._navigateAttached) {
        const opl = this.byId("monitorObjectPage");
        opl?.attachNavigate?.(() => this._ensureChart());
        this._navigateAttached = true;
      }
    },
    onExit: function _onExit() {
      if (this._onKeyDown) {
        document.removeEventListener("keydown", this._onKeyDown);
        this._onKeyDown = null;
      }
      if (this._onPanDown) {
        document.removeEventListener("pointerdown", this._onPanDown, true);
        this._onPanDown = null;
      }
      if (this._onWheel) {
        document.removeEventListener("wheel", this._onWheel, true);
        this._onWheel = null;
      }
      if (this._applyTimer) {
        clearInterval(this._applyTimer);
        this._applyTimer = null;
      }
      if (this._svcFilterTimer) {
        clearInterval(this._svcFilterTimer);
        this._svcFilterTimer = null;
      }
      if (this._kpiTimer) {
        clearInterval(this._kpiTimer);
        this._kpiTimer = null;
      }
      if (this._sessionsTimer) {
        clearInterval(this._sessionsTimer);
        this._sessionsTimer = null;
      }
      if (this._detectorsTimer) {
        clearInterval(this._detectorsTimer);
        this._detectorsTimer = null;
      }
      if (this._cursorTimer) {
        clearInterval(this._cursorTimer);
        this._cursorTimer = null;
      }
      for (const t of [this._chartDebounce]) {
        if (t) {
          clearTimeout(t);
        }
      }
      this._chartAbort?.abort();
      this._cursorListeners.clear();
      window.ActivityChart?.destroy();
      window.ResChart?.destroy();
      window.DownChart?.destroy();
      window.LatChart?.destroy();
      this._downAbort?.abort();
      this._tableMo?.disconnect();
      this._tableMo = null;
      if (this._freshRaf) {
        cancelAnimationFrame(this._freshRaf);
        this._freshRaf = 0;
      }
      this._stream?.disconnect();
      this._rangeDlg?.destroy();
      this._rangeDlg = null;
      this._rangeFrom = null;
      this._rangeTo = null;
    },
    onCloseMessageStrip: function _onCloseMessageStrip() {
      this._model.setProperty("/messageVisible", false);
    },
    /** Un solo «Pausar»: es el del cursor global (congela tabla, KPIs, Recursos y Usuarios en ese instante). */onPauseToggle: function _onPauseToggle() {
      this.onCursorPauseToggle();
    },
    /** «Limpiar» vacía SOLO la pantalla (tabla). */onClear: function _onClear() {
      this._events.clear();
      this._resetPlayout();
      this._selected = null;
      this._dcache = null;
      this._dcacheFull = false;
      this._dfullLoad = null;
      this._model.setProperty("/trafficVisible", []);
      this._model.setProperty("/trafficCountLabel", "0 eventos");
      this._model.setProperty("/trafficPage", 1);
      this._setTrafficPager(0, 1);
      this._model.setProperty("/detailVisible", false);
      this._model.setProperty("/cnt", {
        http: 0,
        ws: 0,
        flow: 0,
        s0: 0,
        s2: 0,
        s3: 0,
        s4: 0,
        s5: 0,
        err: 0,
        total: 0
      });
      this._ctl("trafficSplit")?.removeStyleClass("monitorDetailOpen");
      this._paintDetail();
      this._rerenderAll();
    },
    onFilterChange: function _onFilterChange() {
      this._model.setProperty("/trafficPage", 1);
      this._rerenderAll();
    },
    /** Página anterior de la tabla de Tráfico. */onTrafficPagePrev: function _onTrafficPagePrev() {
      const p = Math.max(1, this._model.getProperty("/trafficPage") - 1);
      this._model.setProperty("/trafficPage", p);
      this._rerenderAll();
      this._scrollTrafficTop();
    },
    /** Página siguiente de la tabla de Tráfico. */onTrafficPageNext: function _onTrafficPageNext() {
      const p = this._model.getProperty("/trafficPage") + 1;
      this._model.setProperty("/trafficPage", p);
      this._rerenderAll();
      this._scrollTrafficTop();
      if (this._cur.mode !== "live" && (p - 1) * TRAFFIC_PAGE_SIZE >= this._h.events.length - TRAFFIC_PAGE_SIZE && this._h.hasMore) {
        void this._histLoadTable(true); // keyset: la página siguiente (y la de después) se pide al llegar al final
      }
    },
    /** Vuelve a los filtros por defecto (HTTP + WS, sin conexiones TCP/TLS, todos los servicios). */onResetFilters: function _onResetFilters() {
      const m = this._model;
      // Propiedades sueltas (no reemplazar el objeto): los CheckBox TwoWay de /kind/*
      // a veces no se enteran si se sustituye el padre entero.
      m.setProperty("/kind/http", true);
      m.setProperty("/kind/ws", true);
      m.setProperty("/kind/flow", false);
      m.setProperty("/status/s0", true);
      m.setProperty("/status/s2", true);
      m.setProperty("/status/s3", true);
      m.setProperty("/status/s4", true);
      m.setProperty("/status/s5", true);
      m.setProperty("/trafficTrace", "");
      m.setProperty("/trafficTraceLabel", "");
      m.setProperty("/trafficSess", "");
      m.setProperty("/trafficSessLabel", "");
      m.setProperty("/trafficPage", 1);
      this._setSvcOff({});
      this._refreshSvcFilters();
      this._rerenderAll();
    },
    /** Marca o desmarca un servicio desde su CheckBox. */onSvcFilterSelect: function _onSvcFilterSelect(ev) {
      const cb = ev.getSource();
      const ctx = cb.getBindingContext("monitor");
      if (!ctx) {
        return;
      }
      const key = String(ctx.getProperty("key") || "");
      if (!key) {
        return;
      }
      // Preferir el parámetro del evento: con binding OneWay getSelected() puede
      // aún reflejar el valor viejo del modelo si el refresh pisa el control.
      const params = ev.getParameters();
      const on = typeof params.selected === "boolean" ? params.selected : cb.getSelected();
      const svcOff = {
        ...this._model.getProperty("/svcOff")
      };
      if (on) {
        delete svcOff[key];
      } else {
        svcOff[key] = true;
      }
      this._setSvcOff(svcOff);
      this._model.setProperty("/trafficPage", 1);
      this._refreshSvcFilters();
      this._rerenderAll();
    },
    /** Activa todos los servicios. */onSvcAll: function _onSvcAll() {
      this._setSvcOff({});
      this._model.setProperty("/trafficPage", 1);
      this._refreshSvcFilters();
      this._rerenderAll();
    },
    /** Desactiva todos los servicios. */onSvcNone: function _onSvcNone() {
      const svcOff = {};
      for (const k of this._svcKeys()) {
        svcOff[k] = true;
      }
      this._setSvcOff(svcOff);
      this._model.setProperty("/trafficPage", 1);
      this._refreshSvcFilters();
      this._rerenderAll();
    },
    /** Quita el filtro por traza (activado desde el detalle). */onTrafficTraceClear: function _onTrafficTraceClear() {
      this._model.setProperty("/trafficTrace", "");
      this._model.setProperty("/trafficTraceLabel", "");
      this._model.setProperty("/trafficPage", 1);
      this._rerenderAll();
    },
    /** Quita el filtro por sesión (activado desde Usuarios). */onTrafficSessClear: function _onTrafficSessClear() {
      this._model.setProperty("/trafficSess", "");
      this._model.setProperty("/trafficSessLabel", "");
      this._model.setProperty("/trafficPage", 1);
      this._rerenderAll();
    },
    onDetailClose: function _onDetailClose() {
      this._closeDetail();
    },
    onTrafficSelect: function _onTrafficSelect(ev) {
      const item = ev.getParameters().listItem;
      if (!item) {
        return;
      }
      const ctx = item.getBindingContext("monitor");
      if (!ctx) {
        return;
      }
      const id = ctx.getProperty("id");
      void this._select(id);
    },
    onDetailTabSelect: function _onDetailTabSelect(ev) {
      // selectionChange solo trae `item` (no `key`; eso iba en el evento `select` deprecado).
      const p = ev.getParameters();
      const fromItem = p.item && typeof p.item.getKey === "function" ? p.item.getKey() : "";
      const fromCtl = this.byId("detailTabs")?.getSelectedKey?.();
      const key = p.key || fromItem || fromCtl || "summary";
      this._model.setProperty("/detailTab", key);
      void this._onDetailTab(key);
    },
    _onDetailTab: async function _onDetailTab(key) {
      if (this._tabNeedsBodies(key)) {
        await this._ensureFullDetail();
      }
      this._paintDetail();
    },
    /** Pestañas que necesitan cabeceras/cuerpos (GET /api/event). */_tabNeedsBodies: function _tabNeedsBodies(tab) {
      return tab === "message";
    },
    /* ---------- stream ---------- */_onSnapshot: function _onSnapshot(d) {
      // El borde de las gráficas arranca en el último dato recibido, no en «ahora» (con envíos espaciados no llega otro en un rato).
      for (const x of d.res || []) {
        this._horizon = Math.max(this._horizon, x.t || 0);
      }
      for (const x of d.events || []) {
        this._horizon = Math.max(this._horizon, x.ts || 0);
      }
      if (this._cur.mode !== "live") {
        // Reconexión del SSE con el cursor atrás: la vista histórica no se toca (al volver a vivo se repuebla).
        if (d.status) {
          this._showStatus(d.status);
        }
        return;
      }
      this._events.clear();
      this._resetPlayout();
      if (typeof d.full_interval === "number" && d.full_interval > 0) {
        const ms = Math.max(TICK_MS, Math.round(d.full_interval * 1000));
        this._ivMs = ms;
        if (this._svcFilterTimer) {
          clearInterval(this._svcFilterTimer);
          this._svcFilterTimer = setInterval(() => this._refreshSvcFilters(), ms);
        }
        if (this._kpiTimer) {
          clearInterval(this._kpiTimer);
          this._kpiTimer = setInterval(() => this._refreshKpis(), ms);
        }
      }
      // Histórico: todo visible de golpe, sin playout.
      (d.events || []).forEach(e => this._ingest(e, true));
      this._dirty.clear();
      this._lastRes = (d.res || []).slice(-1)[0] || null;
      if (d.status) {
        this._showStatus(d.status);
      }
      this._rerenderAll();
      this._refreshSvcFilters();
    },
    _onBatch: function _onBatch(items, meta) {
      this._clockSample(meta?.t);
      if (meta?.t && items.some(([k]) => k === "ev" || k === "res")) {
        this._horizon = meta.t;
      }
      // Con el cursor atrás (pinned/paused) la tabla NO sigue al SSE en vivo (los alimenta el
      // histórico); recursos/estado (KPIs) siguen actualizándose igual, así que solo se filtra "ev".
      const historic = this._cur.mode !== "live";
      for (const [k, p] of items) {
        if (k === "ev") {
          if (historic) {
            continue;
          }
          this._ingest(p);
        } else if (k === "stat") {
          this._showStatus(p);
        } else if (k === "res") {
          if (historic) {
            continue; // KPIs de cabecera: muestra del instante del cursor
          }
          this._lastRes = p;
        }
      }
      // Las filas no se pintan al llegar el paquete: las saca el playout (`_tick`) en su hora real.
    },
    _ingest: function _ingest(e, historic = false) {
      if (e == null || e.id == null) {
        return;
      }
      const old = this._events.get(e.id);
      if (old && (old.rev || 0) > (e.rev || 0)) {
        return;
      }
      // Map orden de inserción: al actualizar, reinsertar al final (= más reciente).
      if (old) {
        this._events.delete(e.id);
      }
      this._events.set(e.id, e);
      if (historic) {
        this._revealedIds.add(e.id);
      } else {
        this._dirty.add(e.id);
        this._schedule(e);
      }
      while (this._events.size > EVENT_CAP) {
        const k = this._events.keys().next().value;
        if (k == null) {
          break;
        }
        this._events.delete(k);
        this._forget(k);
        if (this._selected === k) {
          this._closeDetail();
        }
      }
    },
    /* ---------- filtros / tabla ---------- */_isErr: function _isErr(e) {
      if (e.kind === "flow") {
        return false;
      }
      if (e.state === "aborted") {
        return true;
      }
      if (e.err) {
        return true;
      }
      return e.kind === "http" && typeof e.status === "number" && e.status >= 400;
    },
    _filters: function _filters() {
      const m = this._model;
      return {
        svcOff: m.getProperty("/svcOff") || {},
        kinds: new Set(Object.entries(m.getProperty("/kind") || {}).filter(([, v]) => v).map(([k]) => k)),
        sts: new Set(Object.entries(m.getProperty("/status") || {}).filter(([, v]) => v).map(([k]) => k)),
        trace: String(m.getProperty("/trafficTrace") || "").toLowerCase(),
        sess: String(m.getProperty("/trafficSess") || "")
      };
    },
    _passes: function _passes(e, f) {
      if (f.svcOff[e.service]) {
        return false;
      }
      if (!f.kinds.has(e.kind)) {
        return false;
      }
      if (e.kind === "http") {
        const b = this._stBucket(e);
        const key = b >= 2 && b <= 5 ? "s" + b : "s0";
        if (!f.sts.has(key)) {
          return false;
        }
      }
      if (f.trace && (e.trace || "").toLowerCase() !== f.trace) {
        return false;
      }
      if (f.sess && (e.sess || "") !== f.sess) {
        return false;
      }
      return true;
    },
    /** Texto del vacío de la tabla: explica el choque típico servicios ↔ tipo de evento. */_emptyHint: function _emptyHint(cnt, f) {
      if (cnt.total === 0) {
        return "No traffic captured yet. Check that the backend is running.";
      }
      if (this._svcKeys().every(k => f.svcOff[k])) {
        return `${cnt.total} events in memory, but all services are hidden. Click "All" or tick one.`;
      }
      if (!f.kinds.size) {
        return `${cnt.total} events in memory, but no type (HTTP / WebSocket / TCP) is ticked.`;
      }
      if (!f.kinds.has("flow") && cnt.flow > 0 && cnt.http + cnt.ws === 0) {
        return `${cnt.total} events (mostly TCP/TLS connections). Turn on the "TCP/TLS" type to see them.`;
      }
      return `${cnt.total} events in memory, but none match the active filters.`;
    },
    _eventTs: function _eventTs(e) {
      return typeof e.ts === "number" ? e.ts : 0;
    },
    /** Más reciente primero (ts desc, desempate por id). */_byTsDesc: function _byTsDesc(a, b) {
      const dt = this._eventTs(b) - this._eventTs(a);
      return dt !== 0 ? dt : (b.id || 0) - (a.id || 0);
    },
    /**
     * Versión que se muestra de un evento: un HTTP ya terminado sigue «en curso» hasta que su vuelta
     * llega en el playout (te + retardo).
     */
    _view: function _view(e, now) {
      const d = this._doneAt.get(e.id);
      if (d == null || d <= now || e.kind !== "http" || e.state === "pending") {
        return e;
      }
      return {
        ...e,
        state: "pending",
        status: undefined,
        status_text: undefined,
        dur: undefined,
        res_size: undefined,
        ttfb: undefined,
        te: undefined
      };
    },
    _rowFor: function _rowFor(e, v) {
      const k = `${e.rev || 0}|${v === e ? 0 : 1}|${e.id === this._selected ? 1 : 0}`;
      const c = this._rowCache.get(e.id);
      if (c && c.k === k) {
        return c.row;
      }
      const row = this._toRow(v);
      this._rowCache.set(e.id, {
        k,
        row
      });
      return row;
    },
    _rerenderAll: function _rerenderAll() {
      this._chartFilterWatch();
      if (this._cur.mode !== "live") {
        this._rerenderHist();
        return;
      }
      const m = this._model;
      const f = this._filters();
      const cnt = {
        http: 0,
        ws: 0,
        flow: 0,
        s0: 0,
        s2: 0,
        s3: 0,
        s4: 0,
        s5: 0,
        err: 0,
        err5: 0,
        abort: 0,
        total: 0
      };
      const visible = [];
      const now = performance.now();
      // La tabla solo muestra lo que cae dentro de la ventana de tiempo que se está viendo.
      const win = this._chartWindow();
      const winLive = this._cur.win.follow === "live";
      for (const e of this._events.values()) {
        // Solo lo que ya salió en el playout: los contadores y la tabla cuentan lo mismo.
        if (!this._revealedIds.has(e.id)) {
          continue;
        }
        if (e.ts < win.from || !winLive && e.ts > win.to) {
          continue;
        }
        const v = this._view(e, now);
        cnt.total++;
        if (v.kind === "http") {
          cnt.http++;
          const b = this._stBucket(v);
          if (b >= 2 && b <= 5) {
            cnt["s" + b]++;
          } else {
            cnt.s0++;
          }
        } else if (v.kind === "ws") {
          cnt.ws++;
        } else if (v.kind === "flow") {
          cnt.flow++;
        }
        if (this._isErr(v)) {
          cnt.err++;
          if (v.state === "aborted") {
            cnt.abort++;
          } else if (this._stBucket(v) === 5) {
            cnt.err5++;
          }
        }
        if (this._passes(v, f)) {
          visible.push({
            e,
            v
          });
        }
      }
      // Orden estable por tiempo real del evento (no por orden de inserción en el Map:
      // al actualizar rev se reinsertaba al final y la tabla quedaba revuelta).
      visible.sort((a, b) => this._byTsDesc(a.e, b.e));
      const capped = visible.length > MAX_ROWS ? visible.slice(0, MAX_ROWS) : visible;
      const pageSize = TRAFFIC_PAGE_SIZE;
      const totalPages = Math.max(1, Math.ceil(capped.length / pageSize) || 1);
      let page = Math.max(1, Number(m.getProperty("/trafficPage")) || 1);
      if (page > totalPages) {
        page = totalPages;
      }
      const start = (page - 1) * pageSize;
      const pageSlice = capped.slice(start, start + pageSize);
      const rows = [];
      for (const item of pageSlice) {
        rows.push(this._rowFor(item.e, item.v));
      }
      m.setProperty("/trafficPage", page);
      m.setProperty("/trafficVisible", rows);
      m.setProperty("/cnt", cnt);
      const from = capped.length ? start + 1 : 0;
      const to = Math.min(start + pageSize, capped.length);
      m.setProperty("/trafficCountLabel", capped.length ? `${from}–${to} of ${capped.length}` + (visible.length > MAX_ROWS ? ` (cap ${MAX_ROWS})` : "") : `0 of ${cnt.total} events`);
      this._setTrafficPager(capped.length, page);
      if (!rows.length) {
        m.setProperty("/emptyHint", this._emptyHint(cnt, f));
      } else if (m.getProperty("/emptyHint")) {
        m.setProperty("/emptyHint", "");
      }
      if (!m.getProperty("/paused")) {
        m.setProperty("/pendingLabel", "");
      }
      this._pruneFresh(now);
    },
    /** Actualiza etiqueta y enabled de los botones de paginación de Tráfico. */_setTrafficPager: function _setTrafficPager(filteredCount, page) {
      const pageSize = TRAFFIC_PAGE_SIZE;
      const totalPages = Math.max(1, Math.ceil(filteredCount / pageSize) || 1);
      const m = this._model;
      m.setProperty("/trafficPageLabel", `Page ${page} of ${totalPages} · ${pageSize}/page`);
      m.setProperty("/trafficPrevEnabled", page > 1);
      m.setProperty("/trafficNextEnabled", page < totalPages && filteredCount > 0);
    },
    /** Sube el scroll de la tabla al cambiar de página. */_scrollTrafficTop: function _scrollTrafficTop() {
      const sc = this.byId("trafficScroll");
      sc?.scrollTo?.(0, 0, 0);
    },
    /* ---------- playout: las filas salen en su hora real ---------- */
    /** Muestra de reloj de un paquete full: `t` (s, reloj del servidor) frente a performance.now(). */
    _clockSample: function _clockSample(t) {
      if (typeof t !== "number" || !(t > 0)) {
        return;
      }
      const s = performance.now() - t * 1000;
      this._offSamples.push(s);
      if (this._offSamples.length > 64) {
        this._offSamples.shift();
      }
      this._offMin = Math.min(...this._offSamples);
      this._jitEma = this._jitEma * 0.85 + Math.min(s - this._offMin, 3000) * 0.15;
      const tgt = Math.min(PLAYOUT_MAX, Math.max(PLAYOUT_MIN, this._ivMs + Math.max(250, 2 * this._jitEma + 100)));
      this._delay += Math.max(-20, Math.min(20, tgt - this._delay));
    },
    /** performance.now() en que toca mostrar el instante `t` (s de servidor); `now` si no hay reloj o el dato es absurdo. */_playAt: function _playAt(t, now) {
      if (typeof t !== "number" || !(t > 0) || isNaN(this._offMin)) {
        return now;
      }
      const at = t * 1000 + this._offMin + this._delay;
      return at > now - 8000 && at < now + 12000 ? at : now;
    },
    _schedule: function _schedule(e) {
      const now = performance.now();
      const id = e.id;
      if (!this._revealedIds.has(id) && !this._showAt.has(id)) {
        this._showAt.set(id, this._playAt(e.ts, now));
      }
      if (e.kind === "http" && e.te != null && e.state !== "pending") {
        const show = this._showAt.get(id) ?? now;
        let done = this._playAt(e.te, now);
        // Llamada casi instantánea: sale ya completa (un «…» de 100 ms solo parpadearía).
        if (done - show < 250) {
          done = show;
        }
        this._doneAt.set(id, done);
      } else {
        this._doneAt.delete(id);
      }
      this._sched.add(id);
    },
    _forget: function _forget(id) {
      this._dirty.delete(id);
      this._revealedIds.delete(id);
      this._showAt.delete(id);
      this._doneAt.delete(id);
      this._sched.delete(id);
      this._rowCache.delete(id);
      this._freshAt.delete(id);
    },
    _resetPlayout: function _resetPlayout() {
      this._dirty.clear();
      this._revealedIds.clear();
      this._showAt.clear();
      this._doneAt.clear();
      this._sched.clear();
      this._rowCache.clear();
      this._freshAt.clear();
    },
    /** Saca del playout lo que ya toca (filas nuevas y desenlaces) y repinta una sola vez. */_tick: function _tick() {
      const m = this._model;
      if (this._cur.mode !== "live") {
        return;
      }
      if (m.getProperty("/paused")) {
        const n = this._dirty.size;
        m.setProperty("/pendingLabel", n ? `Paused · ${n} ${n === 1 ? "change" : "changes"} not shown` : "Paused");
        return;
      }
      const now = performance.now();
      let changed = false;
      const entered = [];
      for (const id of this._sched) {
        if (!this._events.has(id)) {
          this._sched.delete(id);
          continue;
        }
        if (!this._revealedIds.has(id)) {
          if ((this._showAt.get(id) ?? 0) > now) {
            continue;
          }
          this._revealedIds.add(id);
          entered.push(id);
          changed = true;
        }
        const d = this._doneAt.get(id);
        if (d == null) {
          this._sched.delete(id);
        } else if (d <= now) {
          this._doneAt.delete(id);
          this._sched.delete(id);
          changed = true;
        }
      }
      if (this._dirty.size) {
        for (const id of this._dirty) {
          if (!changed && this._revealedIds.has(id)) {
            changed = true;
          }
          if (this._selected === id) {
            const e = this._events.get(id);
            if (e && this._dcache && this._dcache.id === e.id && (this._dcache.rev || 0) < (e.rev || 0)) {
              void this._select(id);
            }
          }
        }
        this._dirty.clear();
      }
      if (!changed) {
        return;
      }
      if (entered.length && entered.length <= ROW_FRESH_MAX_BURST) {
        for (const id of entered) {
          this._freshAt.set(id, now);
        }
      }
      this._rerenderAll();
    },
    /* ---------- fundido de filas nuevas (en el DOM, no en el modelo) ---------- */_pruneFresh: function _pruneFresh(now) {
      for (const [id, at] of this._freshAt) {
        if (now - at >= ROW_FRESH_MS) {
          this._freshAt.delete(id);
        }
      }
    },
    /** Vigila las filas que UI5 inserta para aplicarles el fundido, sea cual sea el momento en que las pinte. */_observeTable: function _observeTable() {
      const dom = this.byId("trafficTable")?.getDomRef();
      if (dom && dom !== this._tableDom) {
        this._tableMo?.disconnect();
        this._tableDom = dom;
        this._tableMo = new MutationObserver(() => this._scheduleFresh());
        this._tableMo.observe(dom, {
          childList: true,
          subtree: true
        });
      }
      this._scheduleFresh();
    },
    _scheduleFresh: function _scheduleFresh() {
      if (!this._freshAt.size || this._freshRaf) {
        return;
      }
      this._freshRaf = requestAnimationFrame(() => {
        this._freshRaf = 0;
        this._applyFresh();
      });
    },
    /**
     * Cada fila reciente lleva la clase `monitorRowNew` con un retardo negativo igual a su edad: si UI5 la
     * recrea o la pinta tarde, el fundido continúa donde iba (nunca se reinicia ni se queda a medias).
     */
    _applyFresh: function _applyFresh() {
      const dom = this._tableDom;
      if (!dom || !dom.isConnected) {
        return;
      }
      const now = performance.now();
      for (const [id, at] of this._freshAt) {
        const age = now - at;
        if (age >= ROW_FRESH_MS) {
          this._freshAt.delete(id);
          continue;
        }
        const el = dom.querySelector(`tr[data-rid="${id}"]`);
        if (el && !el.classList.contains("monitorRowNew")) {
          el.style.animationDelay = `${-Math.round(age)}ms`;
          el.classList.add("monitorRowNew");
        }
      }
    },
    /** ¿Viene de un log (perf-trace o access log de gate) y no del sniffer? Sin cabeceras ni cuerpos. */_isLog: function _isLog(e) {
      return !!e && /\((access )?log\)/i.test(e.proto || "");
    },
    _fuenteTexto: function _fuenteTexto(e) {
      if (/perf-trace/i.test(e.proto || "")) {
        return "log (the service's own perf-trace: origin is certain, no headers or body)";
      }
      if (/access log/i.test(e.proto || "")) {
        return "log (gate access log: no headers or body)";
      }
      return "sniffer (plain-text traffic captured)";
    },
    _srcLabel: function _srcLabel(e) {
      // Solo lo medido: el proceso dueño del socket, o la IP si es remota. Si no, no se adivina.
      // "cliente externo" es etiqueta inventada del access log antiguo; se ignora.
      let p = (e.src_proc || "").replace(/\.exe$/i, "");
      if (/^cliente externo$/i.test(p)) {
        p = "";
      }
      if (p) {
        return p;
      }
      const ip = e.src_remote ? (e.src || "").replace(/:\d+$/, "") : "";
      return ip || "Desconocido";
    },
    _toRow: function _toRow(e) {
      const stBase = e.kind === "ws" ? String(e.status ?? "") : e.status != null ? String(e.status) : e.state === "pending" ? "…" : e.state === "open" ? "abierta" : e.state === "aborted" ? "abortada" : e.state === "closed" ? "cerrada" : "";
      const st = e.err && !stBase ? "ERROR" : stBase;
      const isHttp = e.kind === "http";
      const bucket = this._stBucket(e);
      let stState = "None";
      if (isHttp && bucket === 2) {
        stState = "Success";
      } else if (isHttp && bucket === 3) {
        stState = "Information";
      } else if (isHttp && bucket === 4) {
        stState = "Warning";
      } else if (isHttp && bucket === 5) {
        stState = "Error";
      }
      if (e.state === "aborted") {
        stState = e.kind === "flow" ? "Warning" : "Error";
      }
      if (e.err) {
        stState = "Error";
      }
      const kindLabel = e.kind === "flow" ? e.proto || "TLS" : e.kind === "ws" ? "WS" : this._isLog(e) ? "LOG" : e.proto || "HTTP";
      const kindTip = e.kind === "flow" ? "TCP connection: bytes and duration only, content not decoded" : /perf-trace/i.test(e.proto || "") ? "Attributed by the service's own perf-trace (origin is certain, not inferred). No headers or body: not available in logs mode" : /access log/i.test(e.proto || "") ? "TLS entry to gate: only what its access log records (no headers or body)" : e.proto || "";
      const ms = e.dur;
      let msState = "None";
      if (isHttp && typeof ms === "number") {
        msState = ms >= 2000 ? "Error" : ms >= 500 ? "Warning" : "None";
      }
      const origin = this._srcLabel(e);
      const method = (e.method || "").replace("->", "→").replace("<-", "←");
      const endpoint = e.kind === "flow" ? e.dst || e.url || "" : e.url || "";
      const dash = v => v || "–";
      return {
        id: e.id,
        rid: String(e.id),
        time: this._fmtTime(e.ts),
        src: origin,
        srcTip: `${e.src_proc || "unknown origin"} · ${e.src || ""}${e.src_remote ? " (remote)" : ""}` + (this._isLog(e) ? " · declared by the service log" : ""),
        svc: e.service + (e.port != null ? " :" + e.port : ""),
        svcKey: e.service,
        svcTip: `${e.service}${e.dst ? " · " + e.dst : ""}`,
        kind: kindLabel,
        kindKey: e.kind,
        kindTip,
        method: e.kind === "flow" ? "" : method,
        endpoint,
        endpointTip: `${e.method && e.kind !== "flow" ? e.method + " " : ""}${endpoint}`,
        status: st,
        stState,
        stTip: e.err ? this._errTexto(e) : e.status_text ? `${e.status} ${e.status_text}` : st,
        up: dash(this._fmtBytes(e.req_size)),
        down: dash(this._fmtBytes(e.res_size)),
        ms: this._fmtMs(ms),
        msState,
        trace: e.trace ? e.trace.slice(0, 8) : "",
        traceFull: e.trace || "",
        sel: e.id === this._selected
      };
    },
    /* ---------- filtros de servicio ---------- */_svcKeys: function _svcKeys() {
      const seen = new Set(SVC_KEYS);
      for (const e of this._events.values()) {
        if (e.service) {
          seen.add(e.service);
        }
      }
      const extra = Array.from(seen).filter(k => !SVC_KEYS.includes(k)).sort();
      return [...SVC_KEYS, ...extra];
    },
    _setSvcOff: function _setSvcOff(svcOff) {
      this._model.setProperty("/svcOff", svcOff);
      try {
        localStorage.setItem("svcOff", JSON.stringify(Object.keys(svcOff)));
      } catch {
        /* sin almacenamiento */
      }
    },
    _refreshSvcFilters: function _refreshSvcFilters() {
      const now = Date.now() / 1000;
      const agg = {};
      for (const e of this._events.values()) {
        const a = agg[e.service] ||= {
          n: 0,
          err: 0,
          sum: 0,
          dn: 0,
          rate: 0
        };
        a.n++;
        if (e.kind === "flow") {
          continue;
        }
        if (this._isErr(e)) {
          a.err++;
        }
        if (typeof e.dur === "number" && e.kind === "http") {
          a.sum += e.dur;
          a.dn++;
        }
        if ((e.ts || 0) > now - 60) {
          a.rate++;
        }
      }
      const svcOff = this._model.getProperty("/svcOff") || {};
      const keys = this._svcKeys();
      const rows = keys.map(s => {
        const a = agg[s] || {
          n: 0,
          err: 0,
          sum: 0,
          dn: 0,
          rate: 0
        };
        const tip = [`${s}: ${a.n} events in memory`, `${a.rate} in the last minute`, a.dn ? `avg latency ${this._fmtMs(a.sum / a.dn)}` : "", a.err ? `${a.err} with errors` : ""].filter(Boolean).join("\n");
        return {
          key: s,
          text: a.n ? `${s} (${a.n})` : s,
          on: !svcOff[s],
          tip
        };
      });
      // Actualizar in-place si la lista de claves no cambia (evita recrear los CheckBox cada segundo).
      const prev = this._model.getProperty("/svcFilters") || [];
      const same = prev.length === rows.length && prev.every((r, i) => r.key === rows[i].key);
      if (same) {
        rows.forEach((r, i) => {
          const p = prev[i];
          if (p.text !== r.text) {
            this._model.setProperty(`/svcFilters/${i}/text`, r.text);
          }
          // Solo escribir `on` si cambia: un setProperty idéntico con TwoWay/OneWay
          // puede interferir con un click en curso del usuario.
          if (p.on !== r.on) {
            this._model.setProperty(`/svcFilters/${i}/on`, r.on);
          }
          if (p.tip !== r.tip) {
            this._model.setProperty(`/svcFilters/${i}/tip`, r.tip);
          }
        });
      } else {
        this._model.setProperty("/svcFilters", rows);
      }
    },
    /* ---------- detalle ---------- */
    /** Abre el panel con el resumen lean (SSE); cabeceras/cuerpos solo al pedir Petición/Respuesta. */
    _select: async function _select(id) {
      const changed = this._selected !== id;
      this._selected = id;
      this._model.setProperty("/detailVisible", true);
      this._ctl("trafficSplit")?.addStyleClass("monitorDetailOpen");
      const lean = this._events.get(id);
      const stale = !!lean && !!this._dcache && this._dcache.id === id && (this._dcache.rev || 0) < (lean.rev || 0);
      if (changed || !this._dcache || this._dcache.id !== id || stale) {
        this._dcache = lean ? {
          ...lean
        } : {
          id,
          kind: "http",
          service: "",
          error: "Event is no longer in memory."
        };
        this._dcacheFull = false;
        this._dfullLoad = null;
        this._paintDetail();
        if (changed) {
          this._rerenderAll();
        }
      }
      const ev = this._dcache;
      if (!ev) {
        return;
      }
      this._applyDetailFlags(ev);
      const tab = this._model.getProperty("/detailTab") || "summary";
      if (this._tabNeedsBodies(tab)) {
        await this._ensureFullDetail();
        if (this._selected === id) {
          this._paintDetail();
        }
      }
    },
    /** Marca visibilidad de pestañas según el evento (lean o completo). */_applyDetailFlags: function _applyDetailFlags(ev) {
      const isHttp = ev.kind === "http" && !ev.error;
      const isWs = ev.kind === "ws" && !ev.error;
      const m = this._model;
      m.setProperty("/detailIsHttp", isHttp);
      m.setProperty("/detailIsWs", isWs);
      let tab = m.getProperty("/detailTab") || "summary";
      if (tab === "request" || tab === "response") {
        tab = "summary";
      }
      if (tab === "message" && !isWs) {
        tab = "summary";
      }
      if (tab === "trace") {
        tab = "summary";
      }
      m.setProperty("/detailTab", tab);
    },
    /** GET /api/event solo cuando hace falta (Petición / Respuesta / Mensaje / cURL). */_ensureFullDetail: async function _ensureFullDetail() {
      const id = this._selected;
      if (id == null || this._dcacheFull) {
        return;
      }
      if (this._dfullLoad) {
        await this._dfullLoad;
        return;
      }
      const body = this._domOf("detailBody");
      if (body && this._tabNeedsBodies(this._model.getProperty("/detailTab") || "")) {
        body.innerHTML = '<div class="tdLoading">Loading headers and body…</div>';
      }
      this._dfullLoad = (async () => {
        let ev;
        try {
          ev = await this._stream.fetchEvent(id);
        } catch (err) {
          ev = {
            id,
            kind: "http",
            service: "",
            error: String(err)
          };
        }
        if (this._selected !== id) {
          return;
        }
        this._dcache = ev;
        this._dcacheFull = !ev.error;
        this._applyDetailFlags(ev);
      })();
      try {
        await this._dfullLoad;
      } finally {
        this._dfullLoad = null;
      }
    },
    _closeDetail: function _closeDetail() {
      this._selected = null;
      this._dcache = null;
      this._dcacheFull = false;
      this._dfullLoad = null;
      this._model.setProperty("/detailVisible", false);
      this._ctl("trafficSplit")?.removeStyleClass("monitorDetailOpen");
      this._paintDetail();
      this._rerenderAll();
    },
    _ctl: function _ctl(id) {
      return this.byId(id);
    },
    _domOf: function _domOf(id) {
      const ctrl = this.byId(id);
      return ctrl && ctrl.getDomRef() || null;
    },
    _paintDetail: function _paintDetail() {
      const head = this._domOf("detailHead");
      const body = this._domOf("detailBody");
      if (!head || !body) {
        return; // se pintará en onAfterRendering del cuerpo
      }
      const e = this._dcache;
      if (!e) {
        head.innerHTML = "";
        body.innerHTML = this._selected != null ? '<div class="tdLoading">Loading details…</div>' : "";
        return;
      }
      if (e.error) {
        head.innerHTML = "";
        body.innerHTML = `<div class="tdEmpty tdErr">${this._esc(e.error)}</div>`;
        return;
      }
      const mask = !!this._model.getProperty("/detailMask");
      this._detalleEsLog = this._isLog(e);
      head.innerHTML = this._htmlHead(e, mask);
      const tab = this._model.getProperty("/detailTab") || "summary";
      const keep = body.scrollTop;
      if (this._tabNeedsBodies(tab) && !this._dcacheFull && !e.error) {
        body.innerHTML = '<div class="tdLoading">Loading headers and body…</div>';
        void this._ensureFullDetail().then(() => {
          if (this._selected === e.id) {
            this._paintDetail();
          }
        });
        return;
      }
      if (tab === "summary") {
        body.innerHTML = this._htmlSummary(e, mask);
      } else if (tab === "message") {
        const dir = e.dir === "c2s" ? "client → server" : "server → client";
        body.innerHTML = `<h4 class="tdH">Message ${this._esc(dir)} <span class="tdCount">${this._esc(String(e.status ?? ""))}</span></h4>` + this._htmlBody(e.msg_body, mask, "msg");
      }
      body.scrollTop = keep;
      this._wireDetail(head, body, e, mask);
    },
    /** Texto largo del error observado en el log (para tooltip y detalle). */_errTexto: function _errTexto(e) {
      const via = e.err_via === "hilo" ? " (inferred from thread + time: the error log has no trace)" : e.err_via === "traza" ? " (matched by the log trace)" : "";
      return `${e.err || "Error"}${e.err_msg ? ": " + e.err_msg : ""}${via}`;
    },
    _stClass: function _stClass(e) {
      if (e.err) {
        return "tdSt5";
      }
      if (e.state === "aborted") {
        return "tdSt5";
      }
      const b = this._stBucket(e);
      return b >= 2 && b <= 5 ? "tdSt" + b : "tdSt0";
    },
    _htmlHead: function _htmlHead(e, mask) {
      const stText = e.kind === "http" && e.status != null ? `${e.status} ${e.status_text || ""}`.trim() : e.err ? "ERROR" : e.kind === "ws" ? `WS ${e.status ?? ""}`.trim() : e.state === "aborted" ? "abortada" : e.state === "open" ? "abierta" : e.state === "closed" ? "cerrada" : e.state === "pending" ? "pendiente" : e.state || "";
      const method = e.kind === "flow" ? e.proto || "TCP" : (e.method || "").replace("->", "→").replace("<-", "←");
      const url = e.kind === "flow" ? e.dst || e.url || "" : e.url || "";
      const shownUrl = mask ? this._maskUrl(url) : url;
      return '<div class="tdHeadTop">' + `<span class="tdBadge ${this._stClass(e)}">${this._esc(stText || "…")}</span>` + `<span class="tdMeth">${this._esc(method)}</span>` + (e.dur != null ? `<span class="tdDur">${this._esc(this._fmtMs(e.dur))}</span>` : "") + "</div>" + `<div class="tdUrl" title="${this._esc(shownUrl)}">${this._esc(shownUrl)}</div>` + '<div class="tdRoute">' + `<span class="tdDot" data-svc="${this._esc(e.service)}"></span>` + `<b>${this._esc(e.service)}${e.port != null ? " :" + e.port : ""}</b>` + `<span class="tdTs">${this._esc(this._fmtTime(e.ts))}</span>` + "</div>";
    },
    _kvGroup: function _kvGroup(title, rows) {
      const items = rows.filter(([, v]) => v !== "" && v != null);
      if (!items.length) {
        return "";
      }
      let html = `<h4 class="tdH">${this._esc(title)}</h4><dl class="tdKv">`;
      for (const [k, v, extra] of items) {
        html += `<dt>${this._esc(k)}</dt><dd${extra ? ` class="${extra}"` : ""}>${this._esc(v)}</dd>`;
      }
      return html + "</dl>";
    },
    _htmlSummary: function _htmlSummary(e, mask) {
      let html = "";
      if (e.note) {
        html += `<div class="tdNote">${this._esc(e.note)}</div>`;
      }
      // Barra de tiempos (espera vs transferencia)
      if (e.kind === "http" && typeof e.dur === "number" && e.dur > 0) {
        const wait = typeof e.ttfb === "number" ? Math.min(e.ttfb, e.dur) : 0;
        const recv = Math.max(e.dur - wait, 0);
        if (wait > 0) {
          html += '<h4 class="tdH">Timing</h4>' + '<div class="tdTiming">' + `<span class="tdTWait" style="width:${(wait / e.dur * 100).toFixed(1)}%"></span>` + `<span class="tdTRecv" style="width:${(recv / e.dur * 100).toFixed(1)}%"></span>` + "</div>" + `<div class="tdTLegend"><span><i class="tdTWait"></i>Server wait ${this._esc(this._fmtMs(wait))}</span><span><i class="tdTRecv"></i>Transfer ${this._esc(this._fmtMs(recv))}</span></div>`;
        }
      }
      if (e.err) {
        html += this._kvGroup("Error", [["Error", e.err], ["SAP message", e.err_msg || ""], ["Attribution", e.err_via === "hilo" ? "inferred from thread + time (the error log has no trace)" : e.err_via === "traza" ? "by the log trace" : ""]]);
      }
      html += this._kvGroup("General", [["Status", e.status_text ? `${e.status} ${e.status_text}` : String(e.status ?? e.state ?? "")], ["Start", this._fmtDate(e.ts)], ["End", this._fmtDate(e.te)], ["Duration", e.dur != null ? this._fmtMs(e.dur) : ""], ["Size ↑ / ↓", `${this._fmtBytes(e.req_size) || "?"} / ${this._fmtBytes(e.res_size) || "?"}`]]);
      html += this._kvGroup("Service", [["Service", `${e.service} (port ${e.port})`], ["Protocol", e.proto || ""], ["Source", this._fuenteTexto(e)], ["Method (log)", e.fn || ""], ["Origin", e.origin_via ? `${e.src_proc || ""} (header ${e.origin_via}; socket: ${e.src_hop || "?"})` : ""]]);
      html += '<h4 class="tdH">Correlation</h4><dl class="tdKv">';
      if (e.trace) {
        html += `<dt>Trace</dt><dd class="tdMono">${this._esc(e.trace)} ` + `<button type="button" class="tdLink" data-copy="${this._esc(e.trace)}">copy</button> ` + '<button type="button" class="tdLink" data-act="trace">filter table</button></dd>';
      }
      if (e.flow != null) {
        html += `<dt>TCP connection</dt><dd>#${e.flow}${e.reqn ? " · request no. " + e.reqn : ""}</dd>`;
      }
      html += "</dl>";
      if (!e.trace && e.flow == null) {
        html = html.replace('<h4 class="tdH">Correlation</h4><dl class="tdKv"></dl>', "");
      }
      return html;
    },
    _htmlHttpPart: function _htmlHttpPart(title, hs, b, mask) {
      return `<h4 class="tdH">${this._esc(title)} headers` + `<span class="tdCount">${hs ? hs.length : 0}</span></h4>` + this._htmlHeaders(hs, mask) + '<h4 class="tdH">Body</h4>' + this._htmlBody(b, mask, title === "Request" ? "req" : "res");
    },
    _htmlHeaders: function _htmlHeaders(hs, mask) {
      if (!hs || !hs.length) {
        return this._detalleEsLog ? '<div class="tdEmpty">(not available in logs mode: no headers without the sniffer)</div>' : '<div class="tdEmpty">(no headers)</div>';
      }
      let html = '<table class="tdHd"><tbody>';
      for (const [k, v] of hs) {
        const sens = SENSITIVE_HEADER.test(k);
        const val = mask && sens ? "•••••• (" + String(v).length + " chars)" : String(v);
        html += `<tr class="${sens ? "sens" : ""}"><td>${this._esc(k)}</td><td>${this._esc(val)}</td></tr>`;
      }
      return html + "</tbody></table>";
    },
    _prettyBody: function _prettyBody(b, mask) {
      let text = b.data || "";
      let json = false;
      if (/json/i.test(b.ctype || "") || /^\s*[[{]/.test(text)) {
        try {
          text = JSON.stringify(JSON.parse(text), null, 2);
          json = true;
        } catch {
          /* no era JSON válido: se deja tal cual */
        }
      }
      if (mask) {
        text = this._maskText(text);
      }
      let cut = "";
      if (text.length > 300000) {
        text = text.slice(0, 300000);
        cut = "\n… (trimmed on screen)";
      }
      const html = json ? this._hlJson(text) : this._esc(text);
      return {
        html: html + this._esc(cut),
        text,
        kind: json ? "JSON" : "texto"
      };
    },
    _htmlBody: function _htmlBody(b, mask, key) {
      if (!b) {
        return this._detalleEsLog ? '<div class="tdEmpty">(not available in logs mode: no bodies without the sniffer)</div>' : '<div class="tdEmpty">(no body)</div>';
      }
      if (b.size === 0) {
        return '<div class="tdEmpty">(empty body)</div>';
      }
      const info = [this._fmtBytes(b.size)];
      if (b.ctype) {
        info.push(this._esc(b.ctype));
      }
      if (b.encoding) {
        info.push(`${this._esc(b.encoding)} (decompressed)`);
      }
      let inner = "";
      let actions = "";
      if (b.enc_kind === "b64") {
        let hex = "";
        try {
          const bin = atob((b.data || "").slice(0, 4096 * 2));
          for (let i = 0; i < Math.min(bin.length, 2048); i += 16) {
            const ch = bin.slice(i, i + 16);
            hex += this._pad(i.toString(16), 6) + "  " + [...ch].map(c => this._pad(c.charCodeAt(0).toString(16))).join(" ").padEnd(48) + " " + ch.replace(/[^\x20-\x7e]/g, ".") + "\n";
          }
          hex = "(binary — first 2 KB)\n" + hex;
        } catch {
          hex = "(binary, not readable)";
        }
        inner = this._esc(hex);
        actions = `<button type="button" class="tdBtn" data-dl="${key}">Download</button>`;
        info.push("binario");
      } else {
        const p = this._prettyBody(b, mask);
        inner = p.html;
        info.push(p.kind);
        actions = `<button type="button" class="tdBtn" data-copybody="${key}">Copy</button>`;
      }
      if (mask && b.enc_kind !== "b64") {
        info.push("enmascarado");
      }
      return '<div class="tdBodyBar">' + `<span class="tdBodyInfo">${info.join(" · ")}${b.truncated ? ` · <span class="tdWarn">truncated (${b.shown} B stored)</span>` : ""}</span>${actions}</div>` + `<pre class="tdPre">${inner}</pre>`;
    },
    _hlJson: function _hlJson(raw) {
      const re = /"(?:[^"\\]|\\.)*"(\s*:)?|\b(?:true|false|null)\b|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g;
      let out = "";
      let last = 0;
      let m;
      while (m = re.exec(raw)) {
        out += this._esc(raw.slice(last, m.index));
        const t = m[0];
        let cls = "n";
        if (t[0] === '"') {
          cls = m[1] ? "k" : "s";
        } else if (t === "true" || t === "false") {
          cls = "b";
        } else if (t === "null") {
          cls = "z";
        }
        out += `<span class="tdj-${cls}">${this._esc(t)}</span>`;
        last = m.index + t.length;
      }
      return out + this._esc(raw.slice(last));
    },
    /** Enmascara valores sensibles habituales (no es una garantía: es una ayuda visual). */_maskText: function _maskText(s) {
      return s.replace(/"([^"\\]*(?:pass(?:word|wd)?|pwd|secret|token|authori[sz]ation|api[-_]?key|session|cookie|credential)[^"\\]*)"\s*:\s*"((?:[^"\\]|\\.)*)"/gi, '"$1": "••••••"').replace(/((?:^|[?&;\s])[^=&\s"]*(?:pass|pwd|secret|token|session|cookie|code_verifier)[^=&\s"]*)=([^&\s"]*)/gi, "$1=••••••").replace(/(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{8,}/g, "$1 ••••••").replace(/eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]*/g, "••••(jwt)••••");
    },
    _maskUrl: function _maskUrl(u) {
      return u.replace(/([?&;][^=&#]*(?:pass|pwd|secret|token|session|cookie|code|key)[^=&#]*)=([^&#]*)/gi, "$1=••••••");
    },
    _wireDetail: function _wireDetail(head, body, e, mask) {
      const toast = msg => MessageToast.show(msg, {
        duration: 1200
      });
      const copy = txt => {
        void navigator.clipboard?.writeText(txt).then(() => toast("Copiado"), () => toast("Could not copy"));
      };
      const bodyOf = key => key === "req" ? e.req_body : key === "res" ? e.res_body : e.msg_body;
      body.querySelectorAll("[data-copy]").forEach(b => b.addEventListener("click", () => copy(b.dataset.copy || "")));
      body.querySelectorAll("[data-act]").forEach(b => b.addEventListener("click", () => {
        if (b.dataset.act === "trace" && e.trace) {
          const t = e.trace.toLowerCase();
          this._model.setProperty("/trafficTrace", t);
          this._model.setProperty("/trafficTraceLabel", `Trace ${t.slice(0, 8)}…`);
          this._model.setProperty("/trafficPage", 1);
          this._rerenderAll();
        }
      }));
      body.querySelectorAll("[data-copybody]").forEach(b => b.addEventListener("click", () => {
        const bp = bodyOf(b.dataset.copybody || "");
        if (bp) {
          copy(this._prettyBody(bp, mask).text);
        }
      }));
      body.querySelectorAll("[data-dl]").forEach(b => b.addEventListener("click", () => {
        const bp = bodyOf(b.dataset.dl || "");
        if (bp?.data) {
          const a = document.createElement("a");
          a.href = "data:application/octet-stream;base64," + bp.data;
          a.download = "body.bin";
          a.click();
        }
      }));
      void head;
    },
    /* ---------- estado / recursos ---------- */_setLive: function _setLive(on) {
      const paused = !!this._model.getProperty("/paused");
      this._model.setProperty("/live", on);
      this._model.setProperty("/stats/connection", on ? paused ? "paused" : "connected" : "disconnected");
      this._refreshKpis();
    },
    /* ---------- KPIs de cabecera ---------- */_emptyKpi: function _emptyKpi() {
      return {
        memAvgNumber: "–",
        memAvgUnit: "",
        memAvgState: "None",
        memAvgSub: "Waiting for the backend…",
        cpuAvgNumber: "–",
        cpuAvgUnit: "",
        cpuAvgState: "None",
        cpuAvgSub: "Waiting for the backend…",
        usersNumber: "0",
        usersUnit: "",
        usersSub: "Waiting to connect"
      };
    },
    /** Media aritmética; `null` si no hay valores. */_mean: function _mean(xs) {
      return xs.length ? xs.reduce((a, b) => a + b, 0) / xs.length : null;
    },
    /** Umbral por % CPU (Recursos: atención ≥20, crítico ≥40). */_cpuState: function _cpuState(pct) {
      return pct >= 40 ? "Error" : pct >= 20 ? "Warning" : "None";
    },
    /** Umbral por % de RAM (Recursos memShare: atención ≥20, crítico ≥35). */_memState: function _memState(pct) {
      return pct >= 35 ? "Error" : pct >= 20 ? "Warning" : "None";
    },
    _fmtMb: function _fmtMb(bytes) {
      return `${Math.round(bytes / 1048576).toLocaleString("en-GB")} MB`;
    },
    _fmtPct: function _fmtPct(pct) {
      return pct.toLocaleString("en-GB", {
        maximumFractionDigits: 1
      });
    },
    /**
     * KPIs de cabecera: media por servicio (solo procesos vivos).
     * 1) Memoria / servicio — media de bytes privados → % de la RAM.
     * 2) CPU / servicio — media del % de máquina.
     * Escala mejor si el monitor pasa a ser distribuido (normalizado por servicio, no absoluto de un host).
     */
    _refreshKpis: function _refreshKpis() {
      const m = this._model;
      if (!m) {
        return;
      }
      const live = !!m.getProperty("/live");
      const offline = "No connection to the monitor";
      const noSample = this._cur.mode !== "live" && this._hGap ? "Gap: no resource sample at this moment" : "No resource sample";
      const rs = this._lastRes;
      const svcs = rs && rs.svc || {};
      const sys = rs && rs.sys;
      let memAvgNumber = "–";
      let memAvgUnit = "";
      let memAvgState = "None";
      let memAvgSub = live ? noSample : offline;
      let cpuAvgNumber = "–";
      let cpuAvgUnit = "";
      let cpuAvgState = "None";
      let cpuAvgSub = live ? noSample : offline;
      if (live && rs) {
        const alive = Object.values(svcs).filter(v => (v.n ?? 0) > 0);
        const n = alive.length;
        const avgMem = this._mean(alive.map(v => v.priv ?? v.ws ?? 0));
        const avgCpu = this._mean(alive.map(v => v.cpu ?? 0));
        if (avgMem != null && sys?.mem_total) {
          const pct = avgMem / sys.mem_total * 100;
          memAvgNumber = this._fmtPct(pct);
          memAvgUnit = "% RAM";
          memAvgState = this._memState(pct);
          memAvgSub = `${this._fmtMb(avgMem)} · ${n} services`;
        } else if (avgMem != null) {
          memAvgNumber = this._fmtMb(avgMem).replace(" MB", "");
          memAvgUnit = "MB";
          memAvgSub = `${n} services`;
        } else {
          memAvgSub = "No service with running processes";
        }
        if (avgCpu != null) {
          cpuAvgNumber = this._fmtPct(avgCpu);
          cpuAvgUnit = "% CPU";
          cpuAvgState = this._cpuState(avgCpu);
          cpuAvgSub = `${n} services · % of the machine`;
        } else {
          cpuAvgSub = "No service with running processes";
        }
      }
      m.setProperty("/kpi", {
        memAvgNumber,
        memAvgUnit,
        memAvgState,
        memAvgSub,
        cpuAvgNumber,
        cpuAvgUnit,
        cpuAvgState,
        cpuAvgSub,
        ...this._sessionsKpi(live)
      });
    },
    /** KPI "Usuarios activos" a partir del último snapshot de GET /api/sessions. */_sessionsKpi: function _sessionsKpi(live) {
      const snap = this._lastSessions;
      if (!live) {
        return {
          usersNumber: "0",
          usersUnit: "",
          usersSub: "No connection to the monitor"
        };
      }
      if (!snap) {
        return {
          usersNumber: "–",
          usersUnit: "",
          usersSub: "Waiting for /api/sessions…"
        };
      }
      const webActive = snap.webclient.filter(s => s.active).length;
      const slActive = snap.servicelayer.filter(s => s.active).length;
      return {
        usersNumber: String(webActive + slActive),
        usersUnit: "connected",
        usersSub: `${webActive} Web Client · ${slActive} Service Layer API`
      };
    },
    /** Motivo de fin de una sesión ya no activa: logout explícito (detectado en el tráfico) o caducidad por inactividad. */_endedLabel: function _endedLabel(endedReason) {
      return endedReason === "logout" ? "Logged out" : "Expired";
    },
    /** Duración legible (m:ss, o h:mm si pasa de una hora). */_fmtDur: function _fmtDur(seconds) {
      const s = Math.max(0, Math.round(seconds));
      const h = Math.floor(s / 3600);
      const m = Math.floor(s % 3600 / 60);
      const sec = s % 60;
      return h > 0 ? `${h}:${this._pad(m)}:${this._pad(sec)}` : `${m}:${this._pad(sec)}`;
    },
    /** Formatea una sesión cruda (WC o SL) a los campos comunes de la tabla. */_episodeFromSession: function _episodeFromSession(s, originText, sessionLabel) {
      const n = typeof s.req_count === "number" ? s.req_count : 0;
      return {
        user: s.user,
        company: s.company,
        active: s.active,
        login_ts: s.login_ts,
        last_seen: s.last_seen,
        loginLabel: this._fmtTime(s.login_ts),
        leftLabel: s.active ? this._fmtDur(s.seconds_left) : this._endedLabel(s.ended_reason),
        endedLabel: s.active || s.ended_at == null ? "--" : this._fmtTime(s.ended_at),
        stateText: s.active ? "Active" : this._endedLabel(s.ended_reason),
        stateState: s.active ? "Success" : "None",
        originText,
        sessionLabel,
        reqCountLabel: n > 0 ? String(n) : "–"
      };
    },
    /**
     * Agrupa por usuario (misma persona puede tener N activas: varias DB u orígenes).
     * Las activas se apilan por orden de entrada (más reciente arriba); solo la primera
     * lleva flecha y, al desplegar, todas comparten el mismo historial (cerradas/caducadas).
     */
    _buildSessionFlatRows: function _buildSessionFlatRows(bucket, episodes) {
      const byUser = new Map();
      for (const ep of episodes) {
        const key = ep.user || "?";
        const list = byUser.get(key);
        if (list) {
          list.push(ep);
        } else {
          byUser.set(key, [ep]);
        }
      }
      const groups = [];
      for (const [groupKey, list] of byUser) {
        // Más reciente arriba (= última entrada visible primero).
        const byLogin = (a, b) => b.login_ts - a.login_ts;
        const actives = list.filter(e => e.active).sort(byLogin);
        const inactives = list.filter(e => !e.active).sort(byLogin);
        groups.push({
          groupKey,
          actives,
          inactives,
          sortTs: Math.max(...list.map(e => e.last_seen))
        });
      }
      groups.sort((a, b) => {
        const aOn = a.actives.length > 0;
        const bOn = b.actives.length > 0;
        if (aOn !== bOn) {
          return aOn ? -1 : 1;
        }
        return b.sortTs - a.sortTs;
      });
      const expanded = this._sessionExpanded[bucket];
      const rows = [];
      for (const g of groups) {
        const isExpanded = expanded.has(g.groupKey);
        const total = g.actives.length + g.inactives.length;
        const hasHistory = g.inactives.length > 0;
        // Si no hay ninguna activa, la fila “viva” es la inactiva más reciente.
        const live = g.actives.length > 0 ? g.actives : g.inactives.slice(0, 1);
        const historyOnly = g.actives.length > 0 ? g.inactives : g.inactives.slice(1); // el [0] ya está como fila principal
        const showExpand = historyOnly.length > 0;
        live.forEach((ep, i) => {
          const isFirst = i === 0;
          rows.push({
            bucket,
            groupKey: g.groupKey,
            isHistory: false,
            isSibling: !isFirst,
            expandable: isFirst && showExpand,
            expanded: isFirst && isExpanded,
            active: ep.active,
            user: ep.user,
            company: ep.company,
            userLabel: isFirst && total > 1 ? `${ep.user || "?"} (${total})` : ep.user || "?",
            historyCount: total,
            loginLabel: ep.loginLabel,
            leftLabel: ep.leftLabel,
            endedLabel: ep.endedLabel,
            stateText: ep.stateText,
            stateState: ep.stateState,
            originText: ep.originText,
            sessionLabel: ep.sessionLabel,
            reqCountLabel: ep.reqCountLabel
          });
        });
        if (isExpanded && showExpand) {
          for (const ep of historyOnly) {
            rows.push({
              bucket,
              groupKey: g.groupKey,
              isHistory: true,
              isSibling: false,
              expandable: false,
              expanded: false,
              active: false,
              user: ep.user,
              company: ep.company,
              userLabel: "↳ session",
              historyCount: total,
              loginLabel: ep.loginLabel,
              leftLabel: ep.leftLabel,
              endedLabel: ep.endedLabel,
              stateText: ep.stateText,
              stateState: ep.stateState,
              originText: ep.originText,
              sessionLabel: ep.sessionLabel,
              reqCountLabel: ep.reqCountLabel
            });
          }
        }
      }
      return rows;
    },
    /** Desplegar / plegar el historial de conexiones de un usuario. */onToggleSessionHistory: function _onToggleSessionHistory(oEvent) {
      const src = oEvent.getSource();
      const ctx = src.getBindingContext("monitor");
      if (!ctx) {
        return;
      }
      const groupKey = ctx.getProperty("groupKey");
      const bucket = ctx.getProperty("bucket");
      const set = this._sessionExpanded[bucket];
      if (set.has(groupKey)) {
        set.delete(groupKey);
      } else {
        set.add(groupKey);
      }
      if (this._lastSessions) {
        this._applySessionRows(this._lastSessions);
      }
    },
    /** Escribe en el modelo las filas agrupadas (sin volver a pedir /api/sessions). */_applySessionRows: function _applySessionRows(snap) {
      const m = this._model;
      if (!m) {
        return;
      }
      const webEpisodes = snap.webclient.map(s => this._episodeFromSession(s, s.browser || "Browser", s.session_key));
      const slEpisodes = snap.servicelayer.map(s => this._episodeFromSession(s, "", s.session_id));
      const webRows = this._buildSessionFlatRows("web", webEpisodes);
      const slRows = this._buildSessionFlatRows("sl", slEpisodes);
      const webLive = webRows.filter(r => !r.isHistory);
      const slLive = slRows.filter(r => !r.isHistory);
      const webUsers = new Set(webLive.filter(r => r.active).map(r => r.groupKey)).size;
      const slUsers = new Set(slLive.filter(r => r.active).map(r => r.groupKey)).size;
      m.setProperty("/sessions", {
        webRows,
        slRows,
        webCountLabel: `${webUsers} active user${webUsers === 1 ? "" : "s"}`,
        slCountLabel: `${slUsers} active user${slUsers === 1 ? "" : "s"}`
      });
      this._refreshKpis();
    },
    /** GET /api/sessions: usuarios conectados en Web Client y en Service Layer (dos estados de sesión distintos). */_refreshSessions: async function _refreshSessions() {
      const m = this._model;
      if (!m) {
        return;
      }
      let snap;
      try {
        const gen0 = this._cur.gen;
        const mode0 = this._cur.mode;
        const at = mode0 === "live" ? "" : "?at=" + this._cursorTs().toFixed(3);
        const r = await fetch(apiUrl("/api/sessions" + at));
        if (!r.ok) {
          return;
        }
        snap = await r.json();
        if (gen0 !== this._cur.gen || mode0 === "live" !== (this._cur.mode === "live")) {
          return; // respuesta tardía de otro instante
        }
      } catch {
        return; // sin conexión: se deja el último dato mostrado en vez de vaciar la tabla
      }
      this._lastSessions = snap;
      this._applySessionRows(snap);
    },
    /* ---------- Avisos de caída: SMTP y destinatarios ---------- */_loadAlerts: async function _loadAlerts() {
      try {
        this._applyAlerts(await this._stream.getAlerts());
      } catch {
        /* backend caído o sin la API: la sección queda vacía */
      }
    },
    /** Lectura: solo remitente y estado (el backend ya no devuelve servidor/usuario/clave). */_applySmtp: function _applySmtp(a) {
      const m = this._model;
      m.setProperty("/alerts/configured", a.smtp.configured);
      m.setProperty("/alerts/statusText", a.smtp.configured ? "Configured" : "Not configured");
      m.setProperty("/alerts/statusState", a.smtp.configured ? "Success" : "Warning");
      m.setProperty("/alerts/sender", a.smtp.sender || "–");
      m.setProperty("/alerts/editing", false);
      m.setProperty("/alerts/edit", {
        ...PantallaMonitor.SMTP_EMPTY
      });
    },
    _applyRecipients: function _applyRecipients(a) {
      this._model.setProperty("/alerts/recipients", a.recipients.map(r => ({
        ...r,
        types: PantallaMonitor.ALERT_TYPES.filter(t => r[t.key]).map(t => t.key)
      })));
    },
    _applyAlerts: function _applyAlerts(a) {
      this._applySmtp(a);
      this._applyRecipients(a);
    },
    /**
     * Ventana emergente del SMTP: alta, cambio y borrado. Lo guardado nunca se muestra (hay que escribir todos los campos),
     * el correo de prueba sale desde la propia ventana y solo se guarda si se entrega. No toca la página de detrás.
     */
    onSmtpDialog: function _onSmtpDialog() {
      const m = this._model;
      const configured = !!m.getProperty("/alerts/configured");
      const std = {
        ssl: "465",
        starttls: "587",
        none: "25"
      };
      const host = new Input({
        width: "100%",
        placeholder: "smtp.example.com"
      });
      const port = new Input({
        width: "100%",
        type: "Number",
        value: "587"
      });
      const security = new Select({
        width: "100%",
        selectedKey: "starttls",
        items: [new Item({
          key: "ssl",
          text: "Implicit SSL/TLS (465)"
        }), new Item({
          key: "starttls",
          text: "STARTTLS (587)"
        }), new Item({
          key: "none",
          text: "None (25)"
        })],
        change: () => {
          if (Object.values(std).includes(port.getValue())) {
            port.setValue(std[security.getSelectedKey()]);
          }
        }
      });
      const user = new Input({
        width: "100%"
      });
      const password = new Input({
        width: "100%",
        type: "Password"
      });
      const sender = new Input({
        width: "100%",
        placeholder: "SAP B1 Monitor <monitor@example.com>"
      });
      const msg = new MessageStrip({
        showIcon: true,
        visible: false
      }).addStyleClass("sapUiTinyMarginBottom");
      const say = (text, type) => {
        msg.setText(text);
        msg.setType(type);
        msg.setVisible(true);
      };
      const field = (label, c) => [new Label({
        text: label,
        required: true
      }).addStyleClass("sapUiSmallMarginTop"), c];
      const busy = b => {
        save.setEnabled(!b);
        remove.setEnabled(!b);
      };
      /** Segundo pop-up: pide el destinatario de la prueba. Si falla, se cierra y se vuelve al primero con el error (sus datos siguen ahí). */
      const askTest = () => {
        const testTo = new Input({
          width: "100%",
          type: "Email",
          placeholder: "you@example.com"
        });
        const send = async () => {
          const to = testTo.getValue().trim();
          if (!to) {
            testTo.setValueState("Error");
            return;
          }
          const smtp = {
            host: host.getValue().trim(),
            port: Number(port.getValue()),
            security: security.getSelectedKey(),
            user: user.getValue().trim(),
            password: password.getValue(),
            sender: sender.getValue().trim()
          };
          sendBtn.setEnabled(false);
          sendBtn.setText("Sending…");
          try {
            this._applyAlerts(await this._stream.saveAlerts("smtp", {
              smtp,
              test_to: to
            }));
            testDlg.close();
            dlg.close();
            MessageToast.show("Test email sent to " + to + " and SMTP saved");
          } catch (err) {
            testDlg.close();
            say(err.message, "Error");
          }
        };
        const sendBtn = new Button({
          text: "Send test",
          type: "Emphasized",
          press: send
        });
        const testDlg = new Dialog({
          title: "Send a test email",
          contentWidth: "26rem",
          content: [new VBox({
            items: [...field("Send the test email to", testTo)]
          })],
          beginButton: sendBtn,
          endButton: new Button({
            text: "Back",
            press: () => testDlg.close()
          }),
          afterClose: () => testDlg.destroy()
        });
        testDlg.addStyleClass("sapUiContentPadding");
        this.getView().addDependent(testDlg);
        testDlg.open();
      };
      const save = new Button({
        text: "Save",
        type: "Emphasized",
        press: () => {
          if (![host, port, user, sender, password].every(i => i.getValue().trim())) {
            say("Fill in every field.", "Error");
            return;
          }
          msg.setVisible(false);
          askTest();
        }
      });
      const remove = new Button({
        text: "Remove configuration",
        type: "Reject",
        visible: configured,
        press: () => MessageBox.confirm("Remove the SMTP configuration? No alert emails will be sent until it is configured again.", {
          actions: ["Remove", MessageBox.Action.CANCEL],
          emphasizedAction: "Remove",
          onClose: async a => {
            if (a !== "Remove") {
              return;
            }
            busy(true);
            try {
              this._applyAlerts(await this._stream.saveAlerts("smtp", {
                remove: true
              }));
              dlg.close();
              MessageToast.show("SMTP configuration removed");
            } catch (err) {
              say(err.message, "Error");
              busy(false);
            }
          }
        })
      });
      const dlg = new Dialog({
        title: configured ? "SMTP email — change or remove" : "Configure SMTP email",
        contentWidth: "30rem",
        content: [new VBox({
          items: [new MessageStrip({
            showIcon: true,
            type: configured ? "Success" : "Warning",
            text: configured ? "Configured, sending as " + m.getProperty("/alerts/sender") + ". Saved settings are never shown again: to change them, enter every field." : "Not configured."
          }).addStyleClass("sapUiTinyMarginBottom"), msg, ...field("Server", host), ...field("Port", port), ...field("Security", security), ...field("User", user), ...field("Password", password), ...field("Sender", sender)]
        })],
        buttons: [save, remove, new Button({
          text: "Close",
          press: () => dlg.close()
        })],
        afterClose: () => dlg.destroy()
      });
      dlg.addStyleClass("sapUiContentPadding");
      this.getView().addDependent(dlg);
      dlg.open();
    },
    /** Pide el correo en un pop-up y lo da de alta al momento (el backend le avisa por email). */onRecipientAdd: function _onRecipientAdd() {
      const email = new Input({
        width: "100%",
        type: "Email",
        placeholder: "name@example.com"
      });
      const add = new Button({
        text: "Add",
        type: "Emphasized",
        press: async () => {
          if (!email.getValue().trim()) {
            email.setValueState("Error");
            return;
          }
          add.setEnabled(false);
          if (await this._saveRecipients([...this._recipientsFromModel(), {
            email: email.getValue().trim(),
            types: ["downtime"],
            recovery: false
          }])) {
            dlg.close();
          } else {
            add.setEnabled(true);
          }
        }
      });
      const dlg = new Dialog({
        title: "Add recipient",
        contentWidth: "24rem",
        content: [new VBox({
          items: [new Label({
            text: "Email",
            required: true
          }), email]
        })],
        beginButton: add,
        endButton: new Button({
          text: "Cancel",
          press: () => dlg.close()
        }),
        afterClose: () => dlg.destroy()
      });
      dlg.addStyleClass("sapUiContentPadding");
      this.getView().addDependent(dlg);
      dlg.open();
    },
    onRecipientDelete: function _onRecipientDelete(ev) {
      const src = ev.getSource();
      const idx = Number((src.getBindingContext("monitor")?.getPath() || "").split("/").pop());
      void this._saveRecipients(this._recipientsFromModel().filter((_, i) => i !== idx));
    },
    /** Cambiar tipos o «recovery» guarda al instante. */onTypesMultiComboBoxSelectionFinish: function _onTypesMultiComboBoxSelectionFinish() {
      void this._saveRecipients(this._recipientsFromModel());
    },
    onCheckBoxRecipientSelect: function _onCheckBoxRecipientSelect() {
      void this._saveRecipients(this._recipientsFromModel());
    },
    _recipientsFromModel: function _recipientsFromModel() {
      return this._model.getProperty("/alerts/recipients");
    },
    /** Guarda la lista completa; si falla, avisa y vuelve a pedir el estado real para que la tabla no mienta. */_saveRecipients: async function _saveRecipients(r) {
      try {
        const a = await this._stream.saveAlerts("recipients", {
          recipients: r.map(x => ({
            email: x.email.trim(),
            ...Object.fromEntries(PantallaMonitor.ALERT_TYPES.map(t => [t.key, x.types.includes(t.key)])),
            recovery: !!x.recovery
          }))
        });
        this._applyRecipients(a);
        return true;
      } catch (err) {
        MessageBox.error(err.message);
        void this._loadAlerts();
        return false;
      }
    },
    /* ---------- Salud de detectores y alias de servidor ---------- */_loadSettings: async function _loadSettings() {
      try {
        const s = await this._stream.getSettings();
        this._applySettingsToModel(s);
      } catch {
        /* backend caído: se dejan los valores por defecto hasta que responda */
      }
    },
    _applySettingsToModel: function _applySettingsToModel(s) {
      const m = this._model;
      this._fillRetencion(s);
      this._model.setProperty("/envio/segundos", s.push_interval_seconds ?? 1.5);
      m.setProperty("/centralServerName", s.central_server_name || "");
      document.title = s.central_server_name || "B1 Web Client Monitor - ENV";
      this._aliases = s.detector_aliases || {};
      window.ResChart?.setOptions({
        aliases: this._aliases
      });
      window.DownChart?.setOptions({
        aliases: this._aliases
      });
      const rows = m.getProperty("/ajustes/detectors") || [];
      rows.forEach(r => r.alias = this._aliases[r.name] || "");
      m.setProperty("/ajustes/detectors", rows);
      this._rebuildServers(rows.map(r => r.name));
    },
    _fillRetencion: function _fillRetencion(s) {
      const mb = s.max_db_mb ?? 0;
      const loc = s.locations || {};
      this._model.setProperty("/retencion", {
        editing: false,
        // sin esto queda undefined y UI5 deja visibles Save/Cancel
        dias: Math.round(s.retention_seconds / 86400 * 100) / 100,
        maxMb: mb,
        dataDir: loc.data_dir || "—",
        storePath: loc.store_path || "—"
      });
    },
    /** Ventana emergente única para retención del histórico y envío de los detectores; el backend valida y rechaza con 400. */onEditSettings: function _onEditSettings() {
      const m = this._model;
      const titulo = new Input({
        width: "100%",
        maxLength: 60,
        placeholder: "B1 Web Client Monitor - ENV",
        value: String(m.getProperty("/centralServerName") || "")
      });
      const dias = new Input({
        width: "100%",
        type: "Number",
        value: String(m.getProperty("/retencion/dias"))
      });
      const mb = new Input({
        width: "100%",
        type: "Number",
        value: String(m.getProperty("/retencion/maxMb"))
      });
      const seg = new Input({
        width: "100%",
        type: "Number",
        value: String(m.getProperty("/envio/segundos"))
      });
      const msg = new MessageStrip({
        showIcon: true,
        type: "Error",
        visible: false
      }).addStyleClass("sapUiTinyMarginBottom");
      const save = new Button({
        text: "Save",
        type: "Emphasized",
        press: async () => {
          const d = Number(dias.getValue());
          const size = Number(mb.getValue());
          const s = Number(seg.getValue());
          const bad = !(d >= 1 && d <= 365) ? "History retention: days between 1 and 365." : !(size >= 100) ? "Max size: at least 100 MB." : !(s >= 1 && s <= 3600) ? "Sending interval: seconds between 1 and 3600." : "";
          if (bad) {
            msg.setText(bad);
            msg.setVisible(true);
            return;
          }
          save.setEnabled(false);
          try {
            this._applySettingsToModel(await this._stream.updateSettings({
              retention_seconds: Math.round(d * 86400),
              max_db_mb: Math.round(size),
              push_interval_seconds: s,
              central_server_name: titulo.getValue().trim()
            }));
            dlg.close();
            MessageToast.show("Settings saved");
          } catch (e) {
            msg.setText(e.message);
            msg.setVisible(true);
            save.setEnabled(true);
          }
        }
      });
      const dlg = new Dialog({
        title: "Edit settings",
        contentWidth: "26rem",
        content: [new VBox({
          items: [msg, new Label({
            text: "Central server name (e.g. environment; empty = default)",
            wrapping: true
          }).addStyleClass("sapUiSmallMarginTop"), titulo, new Label({
            text: "History retention (days)"
          }).addStyleClass("sapUiSmallMarginTop"), dias, new Label({
            text: "Max size (MB)"
          }).addStyleClass("sapUiSmallMarginTop"), mb, new Label({
            text: "Detector data sending (seconds)"
          }).addStyleClass("sapUiSmallMarginTop"), seg]
        })],
        beginButton: save,
        endButton: new Button({
          text: "Cancel",
          press: () => dlg.close()
        }),
        afterClose: () => dlg.destroy()
      });
      dlg.addStyleClass("sapUiContentPadding");
      this.getView().addDependent(dlg);
      dlg.open();
    },
    /** GET /api/detectors: salud por detector, mismo patrón de polling que _refreshSessions. */_refreshDetectors: async function _refreshDetectors() {
      let list;
      try {
        list = await this._stream.fetchDetectors();
      } catch {
        return; // sin conexión: se deja la última tabla mostrada
      }
      const rows = list.map(d => ({
        name: d.name,
        alias: this._aliases[d.name] || "",
        upText: d.up ? "Up" : "Down",
        upState: d.up ? "Success" : "Error",
        lastSuccessLabel: d.last_seen ? this._relTime(d.last_seen) : "never",
        eventsTotal: d.events_total || 0
      }));
      const m = this._model;
      m.setProperty("/ajustes/detectors", rows);
      this._rebuildServers(rows.map(r => r.name));
      const up = rows.filter(r => r.upState === "Success").length;
      m.setProperty("/ajustes/detectorsCountLabel", rows.length ? `${up}/${rows.length} up` : "No detectors in topology.json");
    },
    /** "hace X s/min/h" relativo a ahora, para last_success de un detector. */_relTime: function _relTime(ts) {
      const diff = Date.now() / 1000 - ts;
      if (diff < 5) {
        return "just now";
      }
      if (diff < 60) {
        return `${Math.round(diff)} s ago`;
      }
      if (diff < 3600) {
        return `${Math.round(diff / 60)} min ago`;
      }
      return `${Math.round(diff / 3600)} h ago`;
    },
    /* ---------- Cursor global de tiempo (barra fija + gráfica "Actividad") ---------- */
    /*
     * Un único instante (o «en vivo») gobierna la interfaz. Estado en el modelo JSON `/cursor`:
     *   live    → sigue al directo (ts = null en el modelo).
     *   pinned  → el usuario lo colocó atrás: ts avanza a 1x con el reloj del servidor (_serverNow); el directo
     *             sigue por detrás (como un directo de YouTube); al alcanzar el borde pasa solo a live.
     *   paused  → ts congelado (también desde live: congela en el borde); Reanudar → pinned.
     * La ventana de la gráfica (`win`) es ortogonal: follow "live" | "cursor" | "none".
     *
     * Cómo engancharse (área D): `cursorSubscribe(fn)` recibe (estado, motivo) con motivo
     * "mode" (cambió live/pinned/paused), "seek" (el usuario movió el cursor), "sel" (cambió el tramo),
     * "win" (cambió la ventana de la gráfica), "tick" (cada ~1 s en histórico, para refrescos por REST).
     * `getCursor()` da el estado con el `ts` exacto; `_cursorTs()` el instante actual; `gen` sube con cada
     * cambio de modo/seek: descarta las respuestas REST con un `gen` anterior. Para actuar: `_setCursor(ts)`,
     * `_goLive()`, `_pauseCursor()`, `_resumeCursor()`, `_setSel(sel)`.
     */
    /** Reloj del servidor estimado (s): el mismo desfase mínimo que usa el playout (no `Date.now`, que va por su cuenta). */
    _serverNow: function _serverNow() {
      return isNaN(this._offMin) ? Date.now() / 1000 : (performance.now() - this._offMin) / 1000;
    },
    /** Instante (epoch s) que muestra ahora el cursor. En live, el borde del directo. */_cursorTs: function _cursorTs() {
      const c = this._cur;
      if (c.mode === "live") {
        return this._serverNow();
      }
      if (c.mode === "paused") {
        return c.anchorTs;
      }
      return c.anchorTs + (performance.now() - c.anchorWall) / 1000;
    },
    /** Estado del cursor para consumidores externos (copia; `ts` null en live, como en el modelo). */getCursor: function _getCursor() {
      const c = this._cur;
      const edge = this._serverNow();
      return {
        mode: c.mode,
        ts: c.mode === "live" ? null : this._cursorTs(),
        liveEdge: edge,
        historic: c.mode !== "live",
        sel: c.sel ? {
          ...c.sel
        } : null,
        win: {
          ...c.win
        },
        gen: c.gen
      };
    },
    cursorSubscribe: function _cursorSubscribe(fn) {
      this._cursorListeners.add(fn);
      return () => this._cursorListeners.delete(fn);
    },
    _cursorEmit: function _cursorEmit(reason) {
      const snap = this.getCursor();
      for (const fn of [...this._cursorListeners]) {
        try {
          fn(snap, reason);
        } catch {
          /* un consumidor roto no debe tumbar al resto */
        }
      }
      document.dispatchEvent(new CustomEvent("monitor:cursor", {
        detail: {
          reason,
          cursor: snap
        }
      }));
    },
    /** HH:MM:SS (sin milisegundos), con fecha si no es hoy. */_hms: function _hms(ts) {
      const d = new Date(ts * 1000);
      return `${this._pad(d.getHours())}:${this._pad(d.getMinutes())}:${this._pad(d.getSeconds())}`;
    },
    _fmtCursorTs: function _fmtCursorTs(ts) {
      const d = new Date(ts * 1000);
      const today = new Date(this._serverNow() * 1000);
      const sameDay = d.toDateString() === today.toDateString();
      return (sameDay ? "" : `${this._pad(d.getDate())}/${this._pad(d.getMonth() + 1)} `) + this._hms(ts);
    },
    /**
     * Estado que ve el usuario: «live» solo si el cursor es el directo Y la ventana termina en «ahora» (sigue al borde);
     * paneo, zoom con rueda, un rango pasado o un clic en la gráfica la dejan atrás → «past»; pausa → «paused».
     * Etiqueta, chip, botón y color de la barra salen de aquí.
     */
    _viewState: function _viewState() {
      const c = this._cur;
      if (c.mode === "live" && c.win.follow === "live") {
        return {
          view: "live",
          label: "Live",
          sub: ""
        };
      }
      const view = c.mode === "paused" ? "paused" : "past";
      // Hora real a la que mira: el cursor si no es el directo; si no, el final de la ventana.
      const ts = c.mode === "live" ? this._chartWindow().to : this._cursorTs();
      const lag = Math.max(0, this._serverNow() - ts);
      const lagTxt = lag >= 3600 ? `${(lag / 3600).toFixed(1)} h` : lag >= 90 ? `${Math.round(lag / 60)} min` : `${Math.round(lag)} s`;
      return {
        view,
        label: `${view === "paused" ? "Paused" : "Past"}: ${this._fmtCursorTs(ts)}`,
        sub: `${view === "paused" ? "paused · " : ""}live is ${lagTxt} ahead`
      };
    },
    /** Vuelca el estado interno al modelo `/cursor` (solo hojas: sin recrear el objeto, los bindings no parpadean). */_syncCursorModel: function _syncCursorModel() {
      const m = this._model;
      const c = this._cur;
      const edge = this._serverNow();
      const ts = c.mode === "live" ? null : this._cursorTs();
      const lag = ts == null ? 0 : Math.max(0, edge - ts);
      const {
        view,
        label,
        sub
      } = this._viewState();
      const set = (k, v) => m.setProperty("/cursor/" + k, v);
      set("mode", c.mode);
      set("view", view);
      set("ts", ts);
      set("anchorWall", c.anchorWall);
      set("anchorTs", c.anchorTs);
      set("liveEdge", edge);
      set("lagSec", lag);
      set("historic", c.mode !== "live");
      set("label", label);
      set("sub", sub);
      set("gen", c.gen);
      set("sel", c.sel ? {
        ...c.sel
      } : null);
      set("selRange", c.sel ? `${this._fmtCursorTs(c.sel.from)} – ${this._hms(c.sel.to)}` : "");
      set("selLabel", c.sel ? `Span ${this._hms(c.sel.from)}–${this._hms(c.sel.to)}` : "");
      set("win", {
        ...c.win
      });
    },
    /** Coloca el cursor en `ts` (clic en la gráfica, arrastre…). Cerca del borde equivale a volver a vivo. */_setCursor: function _setCursor(ts, opts = {}) {
      const c = this._cur;
      if (!(ts > 0)) {
        return;
      }
      if (ts >= this._serverNow() - LIVE_SNAP_S) {
        this._goLive();
        return;
      }
      // Si estaba en pausa se queda en pausa (como mover la barra de un vídeo pausado).
      const keepPaused = c.mode === "paused";
      const wasLive = c.win.follow === "live";
      if (wasLive) {
        // La ventana deja de deslizarse: se congela tal como está.
        const v = this._chartWindow();
        c.win = {
          from: v.from,
          to: v.to,
          follow: "none",
          spanSec: v.to - v.from
        };
      }
      c.mode = keepPaused ? "paused" : "pinned";
      c.anchorTs = ts;
      c.anchorWall = performance.now();
      c.gen++;
      if (opts.followWin !== false && c.win.follow !== "none") {
        c.win.follow = "cursor";
      }
      if (opts.followWin !== false && wasLive) {
        c.win.follow = "cursor";
      }
      this._syncCursorModel();
      this._cursorEmit("seek");
      this._chartSyncView();
    },
    /** «Volver a vivo»: el directo, la   y sin tramo. */_goLive: function _goLive() {
      const c = this._cur;
      const was = c.mode;
      c.mode = "live";
      c.sel = null;
      c.win.follow = "live";
      c.win.spanSec = c.win.spanSec > 0 ? c.win.spanSec : DEFAULT_SPAN_S;
      c.gen++;
      this._zoomStack = [];
      this._syncCursorModel();
      if (was !== "live") {
        this._cursorEmit("mode");
      }
      this._chartSyncView();
      this._chartSchedule(0);
    },
    /** Congela la vista en el instante actual (desde live: en el borde). */_pauseCursor: function _pauseCursor() {
      const c = this._cur;
      if (c.mode === "paused") {
        return;
      }
      c.anchorTs = this._cursorTs();
      c.anchorWall = performance.now();
      if (c.win.follow === "live") {
        // Sin esto la ventana seguía deslizándose con el reloj aunque estuviera en pausa.
        const v = this._chartWindow();
        c.win = {
          from: v.from,
          to: v.to,
          follow: "cursor",
          spanSec: v.to - v.from
        };
      }
      c.mode = "paused";
      c.gen++;
      this._syncCursorModel();
      this._cursorEmit("mode");
      this._chartSyncView();
    },
    /** Reanuda desde el instante congelado a 1x (si ya alcanza el borde, vuelve a vivo). */_resumeCursor: function _resumeCursor() {
      const c = this._cur;
      if (c.mode !== "paused") {
        return;
      }
      if (c.anchorTs >= this._serverNow() - LIVE_SNAP_S) {
        this._goLive();
        return;
      }
      c.mode = "pinned";
      c.anchorWall = performance.now();
      c.gen++;
      this._syncCursorModel();
      this._cursorEmit("mode");
    },
    onCursorPauseToggle: function _onCursorPauseToggle() {
      if (this._cur.mode === "paused") {
        this._resumeCursor();
      } else {
        this._pauseCursor();
      }
    },
    onCursorGoLive: function _onCursorGoLive() {
      this._goLive();
    },
    _setSel: function _setSel(sel) {
      this._cur.sel = sel;
      this._syncCursorModel();
      this._cursorEmit("sel");
      this._chartPaintCursor();
    },
    onCursorSelClear: function _onCursorSelClear() {
      this._setSel(null);
    },
    /** Reloj del cursor (250 ms): avanza `pinned` a 1x, pasa solo a live al alcanzar el borde y mantiene la ventana. */_cursorClock: function _cursorClock() {
      const c = this._cur;
      const edge = this._serverNow();
      if (c.mode === "pinned" && this._cursorTs() >= edge - LIVE_SNAP_S) {
        this._goLive();
        return;
      }
      if (c.mode !== "live") {
        this._syncCursorModel();
        this._cursorTickN++;
        if (this._cursorTickN % 4 === 0) {
          this._cursorEmit("tick");
        }
      } else {
        this._model.setProperty("/cursor/liveEdge", edge);
      }
      this._chartClock(edge);
    },
    /* ---------- Histórico: toda la interfaz obedece al cursor ---------- */
    /** Reacciona a los cambios del cursor global (live ↔ pinned/paused, saltos, tramo, reloj). */
    _onCursorChange: function _onCursorChange(c, reason) {
      const was = this._hMode;
      this._hMode = c.mode;
      const m = this._model;
      m.setProperty("/pauseLabel", c.mode === "paused" ? "Resume" : "Pause");
      if (c.mode === "live") {
        if (was !== "live") {
          this._histLeave();
        } else if (reason === "win") {
          this._rerenderAll(); // la tabla sigue la ventana (zoom, paneo, rango)
        }
        return;
      }
      if (was === "live" || reason === "seek") {
        this._histEnter();
        return;
      }
      if (reason === "win") {
        m.setProperty("/trafficPage", 1);
        void this._histLoadTable(false);
        void this._histLoadRes();
        return;
      }
      if (reason === "sel") {
        m.setProperty("/trafficPage", 1);
        void this._histLoadTable(false);
        return;
      }
      if (reason === "tick" && c.mode === "pinned") {
        this._hTickN++;
        // Tabla (solo si se mira la primera página y no hay tramo fijo): ~1 s; recursos/usuarios: ~3 s.
        // !loading: si la respuesta tarda más que el tick, relanzar la descartaría siempre y la tabla quedaría vacía.
        if (!c.sel && !this._h.loading && (m.getProperty("/trafficPage") || 1) <= 1 && this._h.events.length <= TRAFFIC_PAGE_SIZE) {
          void this._histLoadTable(false, true);
        }
        if (this._hTickN % 3 === 0) {
          void this._histLoadRes();
          void this._refreshSessions();
        }
      }
    },
    /** Entra en histórico (o salta a otro instante): recarga tabla, KPIs de recursos y usuarios. */_histEnter: function _histEnter() {
      this._h = {
        events: [],
        next: null,
        hasMore: false,
        partial: false,
        loading: false
      };
      this._model.setProperty("/trafficPage", 1);
      void this._histLoadTable(false);
      void this._histLoadRes();
      void this._refreshSessions();
      this._rerenderAll();
    },
    _histQs: function _histQs() {
      const qs = this._seriesQuery(0, null, null, null);
      if (!qs) {
        return null;
      }
      for (const k of ["from", "to", "max_points", "res", "since"]) {
        qs.delete(k);
      }
      return qs;
    },
    _toEvents: function _toEvents(r) {
      const out = [];
      for (const row of r.items || []) {
        const o = expandRow(row, r.schema);
        if (o) {
          out.push(o);
        }
      }
      return out;
    },
    /** Tabla de Tráfico en histórico: /api/events/window dir=back desde el cursor (o el final del tramo), 50 por página (keyset). */_histLoadTable: async function _histLoadTable(append, quiet = false) {
      const c = this._cur;
      const gen = c.gen;
      const qs = this._histQs();
      const h = this._h;
      if (!append) {
        this._hReq++;
      }
      const req = this._hReq;
      if (!qs) {
        this._h = {
          events: [],
          next: null,
          hasMore: false,
          total: 0,
          totalExact: true,
          partial: false,
          loading: false
        };
        this._rerenderAll();
        return;
      }
      qs.set("dir", "back");
      qs.set("limit", String(TRAFFIC_PAGE_SIZE));
      if (c.sel) {
        qs.set("ts", c.sel.to.toFixed(3));
        qs.set("from_ts", c.sel.from.toFixed(3));
      } else {
        const w = this._chartWindow();
        qs.set("ts", Math.min(this._cursorTs(), w.to).toFixed(3));
        qs.set("from_ts", w.from.toFixed(3));
      }
      if (append) {
        if (!h.next || h.loading) {
          return;
        }
        qs.set("after", h.next);
      }
      h.loading = true;
      try {
        const r = await this._stream.fetchEventsWindow(qs);
        if (gen !== this._cur.gen || req !== this._hReq || this._cur.mode === "live") {
          if (req === this._hReq) {
            h.loading = false; // pausa/reanudar cambian gen sin recargar: no dejar el tick bloqueado
          }
          return; // respuesta tardía de otro instante
        }
        const evs = this._toEvents(r);
        for (const e of evs) {
          this._ingest(e, true);
        }
        const base = append ? this._h.events : [];
        const prevFirst = this._h.events[0]?.id;
        this._h = {
          events: base.concat(evs),
          next: r.next ?? null,
          hasMore: !!r.has_more,
          total: r.total,
          totalExact: r.total_exact,
          partial: !!r.partial,
          loading: false
        };
        if (!quiet || append || evs[0]?.id !== prevFirst) {
          this._rerenderAll();
        }
      } catch {
        h.loading = false;
      }
    },
    /** Pinta la tabla en histórico a partir de lo cargado (los filtros ya los aplicó el servidor). */_rerenderHist: function _rerenderHist() {
      const m = this._model;
      const h = this._h;
      const cnt = {
        http: 0,
        ws: 0,
        flow: 0,
        s0: 0,
        s2: 0,
        s3: 0,
        s4: 0,
        s5: 0,
        err: 0,
        err5: 0,
        abort: 0,
        total: 0
      };
      for (const v of h.events) {
        cnt.total++;
        if (v.kind === "http") {
          cnt.http++;
          const b = this._stBucket(v);
          if (b >= 2 && b <= 5) {
            cnt["s" + b]++;
          } else {
            cnt.s0++;
          }
        } else if (v.kind === "ws") {
          cnt.ws++;
        } else if (v.kind === "flow") {
          cnt.flow++;
        }
        if (this._isErr(v)) {
          cnt.err++;
        }
      }
      const pageSize = TRAFFIC_PAGE_SIZE;
      const loaded = h.events.length;
      const totalPages = Math.max(1, Math.ceil(loaded / pageSize) || 1);
      let page = Math.max(1, Number(m.getProperty("/trafficPage")) || 1);
      if (page > totalPages) {
        page = totalPages;
      }
      const start = (page - 1) * pageSize;
      const rows = h.events.slice(start, start + pageSize).map(e => this._rowFor(e, e));
      m.setProperty("/trafficPage", page);
      m.setProperty("/trafficVisible", rows);
      m.setProperty("/cnt", cnt);
      const totalTxt = h.total != null ? `${h.total.toLocaleString("en-GB")}${h.totalExact === false ? "+" : ""}` : `${loaded}${h.hasMore ? "+" : ""}`;
      const scope = this._cur.sel ? "in the span" : "up to the cursor";
      m.setProperty("/trafficCountLabel", loaded ? `${start + 1}–${Math.min(start + pageSize, loaded)} of ${totalTxt} ${scope}${h.partial ? " · partial result" : ""}` : h.loading ? "Loading history…" : `0 events ${scope}`);
      m.setProperty("/trafficPageLabel", `Page ${page} of ${totalPages}${h.hasMore ? "+" : ""} · ${pageSize}/page`);
      m.setProperty("/trafficPrevEnabled", page > 1);
      m.setProperty("/trafficNextEnabled", page < totalPages || h.hasMore);
      if (!rows.length) {
        m.setProperty("/emptyHint", h.loading ? "Loading…" : "No events at this moment with the current filters.");
      } else if (m.getProperty("/emptyHint")) {
        m.setProperty("/emptyHint", "");
      }
      m.setProperty("/pendingLabel", "");
    },
    /** KPIs de cabecera en el instante del cursor (muestra `at` más cercana). */_histLoadRes: async function _histLoadRes() {
      const c = this._cur;
      const gen = c.gen;
      const req = ++this._hResReq;
      const ts = this._cursorTs();
      try {
        const at = await this._stream.fetchResourcesAt(ts);
        if (gen !== this._cur.gen || req !== this._hResReq || this._cur.mode === "live") {
          return;
        }
        this._lastRes = at.sample || null;
        this._hGap = !at.sample || !!at.gap;
        this._syncCursorModel();
        this._refreshKpis();
      } catch {
        /* se reintenta en el siguiente tick */
      }
    },
    /** «Volver a vivo»: repuebla la tabla con lo más reciente del servidor, limpia playouts y reanuda el SSE (duplicados por id/rev). */_histLeave: function _histLeave() {
      const req = ++this._hLeaveReq;
      this._hReq++;
      this._hResReq++;
      this._hGap = false;
      this._h = {
        events: [],
        next: null,
        hasMore: false,
        partial: false,
        loading: false
      };
      this._events.clear();
      this._resetPlayout();
      this._lastRes = null;
      this._model.setProperty("/trafficPage", 1);
      this._rerenderAll();
      void (async () => {
        try {
          const now = this._serverNow();
          const qs = new URLSearchParams({
            dir: "back",
            limit: "700",
            ts: now.toFixed(3),
            total: "0"
          });
          const [r, at] = await Promise.all([this._stream.fetchEventsWindow(qs), this._stream.fetchResourcesAt(now)]);
          if (req !== this._hLeaveReq || this._cur.mode !== "live") {
            return;
          }
          // Del más antiguo al más reciente, para que el orden de inserción coincida con el de llegada.
          for (const e of this._toEvents(r).reverse()) {
            this._ingest(e, true);
          }
          this._lastRes = at.sample || null;
          this._rerenderAll();
          this._refreshKpis();
          void this._refreshSessions();
        } catch {
          /* el SSE sigue alimentando la vista */
        }
      })();
    },
    /* ---------- Gráfica «Recursos
    » (enlazada a Actividad) y ajustes de gráficas ---------- */
    _gfxLoad: function _gfxLoad() {
      try {
        const raw = localStorage.getItem(GFX_KEY);
        const partial = raw ? JSON.parse(raw) : {};
        // Campos retirados (antes se elegía CPU/Memoria; ahora siempre las dos).
        delete partial.metric;
        delete partial.showCpu;
        delete partial.showMem;
        return {
          ...GFX_DEFAULT,
          ...partial
        };
      } catch {
        return {
          ...GFX_DEFAULT
        };
      }
    },
    /** Cualquier control de la barra de Recursos: guarda, aplica y recarga. */onGfxChange: function _onGfxChange() {
      const g = {
        ...GFX_DEFAULT,
        ...this._model.getProperty("/gfx")
      };
      g.topN = Math.max(1, Math.min(12, Number(g.topN) || GFX_DEFAULT.topN));
      g.maxPoints = Math.max(60, Math.min(1500, Number(g.maxPoints) || GFX_DEFAULT.maxPoints));
      this._gfx = g;
      this._model.setProperty("/gfx", {
        ...g
      });
      try {
        localStorage.setItem(GFX_KEY, JSON.stringify(g));
      } catch {
        /* modo privado o almacenamiento bloqueado: los ajustes valen solo en esta sesión */
      }
      if (g.syncZoom) {
        this._resLocal = null;
      }
      this._gfxApply();
      void this._resChartLoad();
    },
    _gfxApply: function _gfxApply() {
      const g = this._gfx;
      window.ResChart?.setOptions({
        cpuScale: g.cpuScale,
        topN: g.topN,
        fold: g.fold.split(",").map(x => x.trim().toLowerCase()).filter(Boolean),
        mode: g.mode,
        gaps: g.gaps,
        sync: g.syncCursor,
        aliases: this._aliases
      });
      window.ActivityChart?.setOptions({
        sync: g.syncCursor
      });
      window.LatChart?.setOptions({
        sync: g.syncCursor
      });
      window.DownChart?.setOptions({
        sync: g.syncCursor,
        aliases: this._aliases
      });
      window.ResChart?.setView(this._resView());
    },
    /** Lista del selector «Servidor»: Todos + un detector por fila (alias si lo hay). */_rebuildServers: function _rebuildServers(names) {
      const items = [{
        key: "",
        text: "All servers"
      }];
      for (const n of names) {
        items.push({
          key: n,
          text: this._aliases[n] || n
        });
      }
      this._model.setProperty("/resChart/serverItems", items);
      // Un servidor elegido que ya no existe vuelve a «Todos».
      if (this._gfx.server && !names.includes(this._gfx.server) && names.length) {
        this._gfx.server = "";
        this._model.setProperty("/gfx/server", "");
      }
    },
    /** Vista de la gráfica de Recursos
    : la de Actividad, salvo que se desactive «Sincronizar zoom» y se haya hecho zoom en ella. */
    _resView: function _resView() {
      return !this._gfx.syncZoom && this._resLocal ? this._resLocal : this._chartWindow();
    },
    _ensureResChart: function _ensureResChart() {
      const RC = window.ResChart;
      const root = document.getElementById("resChartRoot");
      if (!RC || !root || !window.uPlot) {
        return;
      }
      if (this._resRoot === root && RC.isMounted()) {
        return;
      }
      const ok = RC.mount(root, {
        onSelect: (from, to) => {
          if (this._gfx.syncZoom) {
            this._chartOnSelect(from, to);
            return;
          }
          to = Math.min(to, this._serverNow());
          if (to - from < 2) {
            return;
          }
          this._resLocal = {
            from,
            to
          };
          RC.setView(this._resLocal);
          void this._resChartLoad();
        },
        onClick: ts => this._chartOnClick(ts),
        onDblClick: () => {
          if (this._gfx.syncZoom) {
            this._chartUndoZoom();
            return;
          }
          this._resLocal = null;
          RC.setView(this._resView());
          void this._resChartLoad();
        }
      });
      if (!ok) {
        return;
      }
      this._resRoot = root;
      this._gfxApply();
      this._chartPaintCursor();
      if (this._resPayload) {
        RC.setData(this._resPayload);
      } else {
        void this._resChartLoad();
      }
    },
    /** Monta la gráfica de caídas en #downRoot (misma vista, cursor y gestos que Actividad). */_ensureDownChart: function _ensureDownChart() {
      const DC = window.DownChart;
      const root = document.getElementById("downRoot");
      if (!DC || !root || !window.uPlot) {
        return false;
      }
      if (this._downRoot === root && DC.isMounted()) {
        return false;
      }
      const ok = DC.mount(root, {
        onSelect: (from, to) => this._chartOnSelect(from, to),
        onClick: ts => this._chartOnClick(ts),
        onDblClick: () => this._chartUndoZoom()
      });
      if (!ok) {
        return false;
      }
      this._downRoot = root;
      DC.setOptions({
        sync: this._gfx.syncCursor,
        aliases: this._aliases
      });
      DC.setView(this._chartWindow());
      this._chartPaintCursor();
      if (this._downPayload) {
        DC.setData(this._downPayload);
      }
      return true;
    },
    _downLoad: async function _downLoad() {
      this._ensureDownChart();
      const DC = window.DownChart;
      if (!DC || !DC.isMounted()) {
        return;
      }
      const v = this._chartWindow();
      const gen = ++this._downGen;
      this._downAbort?.abort();
      const ctl = new AbortController();
      this._downAbort = ctl;
      try {
        const r = await this._stream.fetchAvailability(v.from, v.to, ctl.signal);
        if (gen !== this._downGen) {
          return;
        }
        this._downPayload = r;
        DC.setData(r);
      } catch (err) {
        if (err?.name === "AbortError" || gen !== this._downGen) {
          return;
        }
        /* backend sin /api/availability (versión anterior): la gráfica se queda como estaba */
      }
    },
    _resChartLoad: async function _resChartLoad() {
      void this._downLoad();
      const RC = window.ResChart;
      if (!RC || !RC.isMounted()) {
        return;
      }
      const v = this._resView();
      const gen = ++this._resGen;
      this._resAbort?.abort();
      const ctl = new AbortController();
      this._resAbort = ctl;
      const qs = new URLSearchParams({
        from: v.from.toFixed(3),
        to: v.to.toFixed(3),
        max_points: String(this._gfx.maxPoints)
      });
      if (this._gfx.server) {
        qs.set("detector", this._gfx.server);
      }
      try {
        const r = await this._stream.fetchResourcesChart(qs, ctl.signal);
        if (gen !== this._resGen) {
          return;
        }
        this._resPayload = r;
        RC.setData(r);
        const n = r.detectors.length;
        const resTxt = r.res >= 60 ? `${Math.round(r.res / 60)} min` : `${Math.round(r.res)} s`;
        this._model.setProperty("/resChart/info", n ? `${n} server${n === 1 ? "" : "s"} · interval ${resTxt} · ${this._gfx.cpuScale === "machine" ? "each service's % is relative to the whole server" : "each service's % is relative to one core"}` : "No resource samples in this range");
      } catch (err) {
        if (err?.name === "AbortError" || gen !== this._resGen) {
          return;
        }
        this._model.setProperty("/resChart/info", "No response from /api/resources/chart (backend without the new version?)");
      }
    },
    /* ---------- Gráfica «Actividad» ---------- */
    /** Monta la gráfica en #actRoot (el ObjectPage monta secciones con retraso: se reintenta desde onAfterRendering). */
    _ensureLatChart: function _ensureLatChart() {
      const LC = window.LatChart;
      const root = document.getElementById("latRoot");
      if (!LC || !root || !window.uPlot || this._latRoot === root && LC.isMounted()) {
        return;
      }
      const ok = LC.mount(root, {
        onSelect: (from, to) => this._chartOnSelect(from, to),
        onClick: ts => this._chartOnClick(ts),
        onDblClick: () => this._chartUndoZoom()
      });
      if (!ok) {
        return;
      }
      this._latRoot = root;
      LC.setOptions({
        sync: this._gfx.syncCursor
      });
      LC.setView(this._chartWindow());
      this._chartPaintCursor();
      if (this._chartData) {
        LC.setData(this._chartData);
      }
    },
    _ensureChart: function _ensureChart() {
      this._ensureResChart();
      this._ensureLatChart();
      if (this._ensureDownChart()) {
        void this._downLoad();
      }
      const AC = window.ActivityChart;
      const root = document.getElementById("actRoot");
      if (!AC || !root || !window.uPlot) {
        return;
      }
      if (this._actRoot === root && AC.isMounted()) {
        return;
      }
      const ok = AC.mount(root, {
        onSelect: (from, to) => this._chartOnSelect(from, to),
        onClick: ts => this._chartOnClick(ts),
        onDblClick: () => this._chartUndoZoom()
      });
      if (!ok) {
        return;
      }
      this._actRoot = root;
      this._chartSyncLegend();
      this._chartSyncView();
      this._chartPaintCursor();
      if (this._chartData) {
        AC.setData(this._chartData);
      } else {
        this._chartSchedule(0);
      }
    },
    /** Intervalo de envío de los detectores (s), ajuste del backend. */_pushS: function _pushS() {
      return Number(this._model.getProperty("/envio/segundos")) || 1.5;
    },
    /** Borde derecho de las gráficas en directo: lo ya recibido, no «ahora»; solo avanza cuando llegan datos de un detector. */
    // shortcut: borde único = el último envío de cualquier detector; con varios, los más lentos van detrás. Si molesta, usar el mínimo por detector.
    _chartEdge: function _chartEdge() {
      const now = this._serverNow();
      return this._horizon > 0 ? Math.min(now, this._horizon) : now;
    },
    /** Ventana efectiva (s): en live desliza con el borde del directo; si no, la fijada. */_chartWindow: function _chartWindow() {
      const w = this._cur.win;
      let from = w.from;
      let to = w.to;
      if (w.follow === "live") {
        to = this._chartEdge();
        from = to - w.spanSec;
      }
      // Nunca antes de lo que guarda el backend (la retención): evita una ventana casi vacía.
      if (this._retentionFrom > 0 && from < this._retentionFrom && to - this._retentionFrom > 5) {
        from = this._retentionFrom;
      }
      return {
        from,
        to
      };
    },
    _chartSyncView: function _chartSyncView() {
      const v = this._chartWindow();
      window.ActivityChart?.setView(v);
      window.LatChart?.setView(v);
      window.DownChart?.setView(v);
      window.ResChart?.setView(this._resView());
      const m = this._model;
      const span = Math.round(v.to - v.from);
      // Preset exacto → botón 5 min/1 h/…; ventana fija no-preset → «Personalizado».
      let range = "";
      if (RANGE_SPANS.includes(span)) {
        range = String(span);
      } else if (this._cur.win.follow === "none") {
        range = "custom";
      }
      m.setProperty("/chart/range", range);
      this._rangeLabelUpdate();
      this._chartPaintCursor();
    },
    _maxPoints: function _maxPoints() {
      return RU().maxPointsFor(document.getElementById("actRoot")?.clientWidth || 800);
    },
    /** «Window: 5 min · 25 Oct 14:20 → 14:25» + aparte «1 point = 10 s» (misma resolución que elige el backend). */_rangeLabelUpdate: function _rangeLabelUpdate() {
      const v = this._chartWindow();
      const edge = this._serverNow();
      const ru = RU();
      const res = ru.resolucion(v.from, v.to, edge, this._maxPoints());
      const m = this._model;
      const set = (k, val) => {
        if (m.getProperty(k) !== val) {
          m.setProperty(k, val);
        }
      };
      const [wf, wt] = ru.textoRango(v.from, v.to).split(" → ");
      set("/chart/winFrom", wf);
      // textoRango omite el día en «hasta» si es el mismo: aquí se muestra siempre.
      set("/chart/winTo", /^\d{1,2} [A-Z]/i.test(wt) ? wt : `${wf.split(" ").slice(0, 2).join(" ")} ${wt}`);
      set("/chart/resLabel", ru.textoPuntos(res).replace("1 point = ", "One data point every "));
      // El estado depende también de la ventana (paneo/zoom): se refresca aquí, no solo en los eventos del cursor.
      const st = this._viewState();
      set("/cursor/view", st.view);
      set("/cursor/label", st.label);
      set("/cursor/sub", st.sub);
    },
    _chartPaintCursor: function _chartPaintCursor() {
      const c = this._cur;
      const cc = {
        mode: c.mode,
        ts: c.mode === "live" ? null : this._cursorTs(),
        sel: c.sel
      };
      window.ActivityChart?.setCursor(cc);
      window.LatChart?.setCursor(cc);
      window.DownChart?.setCursor(cc);
      window.ResChart?.setCursor(cc);
    },
    /** Cada 250 ms: mueve la línea del cursor, desliza la ventana en vivo y mantiene el cursor a la vista. */_chartClock: function _chartClock(edge) {
      const c = this._cur;
      this._chartTickN++;
      // Recursos: relectura cada 5 s mientras la ventana toque el borde del directo.
      if (this._chartTickN % 20 === 0 && !document.hidden && (c.win.follow === "live" || c.win.to >= edge - 5)) {
        void this._resChartLoad();
      }
      if (c.mode !== "live" && this._chartTickN % 2 === 0) {
        this._chartPaintCursor();
      }
      if (this._chartTickN % 4 !== 0) {
        return;
      }
      this._rangeLabelUpdate();
      // Ventana deslizante en directo: las filas que salen por la izquierda se retiran (cada ~5 s).
      if (c.mode === "live" && c.win.follow === "live" && this._chartTickN % 20 === 0) {
        this._rerenderAll();
      }
      if (c.win.follow === "live") {
        window.ActivityChart?.setView(this._chartWindow());
        window.LatChart?.setView(this._chartWindow());
        window.DownChart?.setView(this._chartWindow());
        window.ResChart?.setView(this._resView());
      } else if (c.win.follow === "cursor" && c.mode !== "live") {
        // Solo recoloca la ventana cuando el cursor (que avanza a 1x) sale de ella.
        const ts = this._cursorTs();
        const span = c.win.to - c.win.from;
        if (ts > c.win.to || ts < c.win.from) {
          let from = ts - span * 0.25;
          let to = from + span;
          if (to > edge) {
            to = edge;
            from = to - span;
          }
          c.win.from = from;
          c.win.to = to;
          this._model.setProperty("/cursor/win", {
            ...c.win
          });
          this._chartSyncView();
          this._cursorEmit("win");
          this._chartSchedule(150);
        }
      }
      this._chartPollIfNeeded(edge);
    },
    _chartFilterSig: function _chartFilterSig() {
      const f = this._filters();
      return [Object.keys(f.svcOff).filter(k => f.svcOff[k]).sort().join(","), [...f.kinds].sort().join(","), [...f.sts].sort().join(","), f.trace, f.sess].join("|");
    },
    /** Llamado desde `_rerenderAll`: si cambió algún filtro compartido con la tabla, refresca la gráfica (con debounce). */_chartFilterWatch: function _chartFilterWatch() {
      const sig = this._chartFilterSig();
      if (sig === this._chartSig) {
        return;
      }
      this._chartSig = sig;
      this._chartSyncLegend();
      this._chartSchedule(250);
      if (this._cur.mode !== "live") {
        this._model.setProperty("/trafficPage", 1);
        void this._histLoadTable(false);
      }
    },
    /** Oculta en la gráfica las clases de estado desmarcadas en los CheckBox de Filtros. */_chartSyncLegend: function _chartSyncLegend() {
      const st = this._model.getProperty("/status") || {};
      window.ActivityChart?.setLegend({
        off: {
          "0": st.s0 === false,
          "2": st.s2 === false,
          "3": st.s3 === false,
          "4": st.s4 === false,
          "5": st.s5 === false
        }
      });
    },
    /** Arrastre: zoom al tramo y selección (cursor pinned en el inicio). */_chartOnSelect: function _chartOnSelect(from, to) {
      const edge = this._serverNow();
      to = Math.min(to, edge);
      if (to - from < 2) {
        return;
      }
      this._pushZoom();
      const c = this._cur;
      // El cursor se coloca en el inicio del tramo sin que la ventana lo persiga.
      this._setCursor(from, {
        followWin: false
      });
      if (c.mode === "pinned") {
        // Al hacer zoom todo se queda quieto: el cursor no avanza solo.
        c.mode = "paused";
        c.anchorTs = from;
        c.anchorWall = performance.now();
        c.gen++;
      }
      c.win = {
        from,
        to,
        follow: "none",
        spanSec: to - from
      };
      c.sel = {
        from,
        to
      };
      this._syncCursorModel();
      this._cursorEmit("sel");
      this._chartSyncView();
      this._chartSchedule(120);
    },
    _chartOnClick: function _chartOnClick(ts) {
      this._setCursor(ts);
    },
    _pushZoom: function _pushZoom() {
      this._zoomStack.push({
        ...this._cur.win
      });
      if (this._zoomStack.length > 20) {
        this._zoomStack.shift();
      }
    },
    /** Doble clic: deshace el último zoom y limpia el tramo. */_chartUndoZoom: function _chartUndoZoom() {
      const c = this._cur;
      const prev = this._zoomStack.pop();
      c.sel = null;
      if (prev) {
        c.win = prev;
      } else {
        c.win = this._defaultWin();
      }
      this._syncCursorModel();
      this._cursorEmit("sel");
      this._chartSyncView();
      this._chartSchedule(120);
    },
    _defaultWin: function _defaultWin() {
      const c = this._cur;
      const span = c.win.spanSec > 0 ? Math.min(c.win.spanSec, 30 * 86400) : DEFAULT_SPAN_S;
      if (c.mode === "live") {
        return {
          from: 0,
          to: 0,
          follow: "live",
          spanSec: DEFAULT_SPAN_S
        };
      }
      const edge = this._serverNow();
      const ts = this._cursorTs();
      const to = Math.min(edge, ts + span / 2);
      return {
        from: to - span,
        to,
        follow: "cursor",
        spanSec: span
      };
    },
    /** Rangos rápidos 5 min / 1 h / …: siempre desde «ahora» hacia atrás; si se estaba en el pasado o en pausa, vuelve al directo. */onChartRange: function _onChartRange(ev) {
      this._cur.win.spanSec = Number(ev.getSource().data("span")) || DEFAULT_SPAN_S;
      this._resLocal = null; // zoom propio de Recursos (sin sincronizar): también vuelve al rango pedido
      this._goLive();
      this._cursorEmit("win");
    },
    /** Abre el diálogo para elegir desde / hasta con fecha y minuto exactos. */onChartCustomRange: function _onChartCustomRange() {
      const dlg = this._ensureRangeDialog();
      this._rangeMsg?.setVisible(false);
      const v = this._chartWindow();
      const floorMin = ts => {
        const d = new Date(ts * 1000);
        d.setSeconds(0, 0);
        return d;
      };
      const edge = this._serverNow();
      const fromD = floorMin(v.from > 0 ? v.from : edge - DEFAULT_SPAN_S);
      const toD = floorMin(v.to > 0 ? Math.min(v.to, edge) : edge);
      this._rangeFrom?.setDateValue(fromD);
      this._rangeTo?.setDateValue(toD);
      const maxD = new Date(edge * 1000);
      const minD = this._retentionFrom > 0 ? new Date(this._retentionFrom * 1000) : undefined;
      for (const p of [this._rangeFrom, this._rangeTo]) {
        if (!p) {
          continue;
        }
        p.setMaxDate(maxD);
        if (minD) {
          p.setMinDate(minD);
        }
      }
      dlg.open();
    },
    _ensureRangeDialog: function _ensureRangeDialog() {
      if (this._rangeDlg) {
        return this._rangeDlg;
      }
      const mkPicker = () => new DateTimePicker({
        width: "100%",
        displayFormat: "dd/MM/yyyy HH:mm",
        secondsStep: 60,
        placeholder: "dd/MM/yyyy HH:mm"
      });
      this._rangeFrom = mkPicker();
      this._rangeTo = mkPicker();
      this._rangeMsg = new MessageStrip({
        visible: false,
        showIcon: true
      });
      this._rangeMsg.addStyleClass("sapUiTinyMarginTop");
      const toLabel = new Label({
        text: "To",
        labelFor: this._rangeTo.getId()
      });
      toLabel.addStyleClass("sapUiSmallMarginTop");
      this._rangeDlg = new Dialog({
        title: "Custom range",
        type: "Message",
        contentWidth: "22rem",
        content: [new VBox({
          width: "100%",
          items: [new Label({
            text: "From",
            labelFor: this._rangeFrom.getId()
          }), this._rangeFrom, toLabel, this._rangeTo, this._rangeMsg]
        })],
        beginButton: new Button({
          text: "Apply",
          type: "Emphasized",
          press: () => this._applyCustomRange()
        }),
        endButton: new Button({
          text: "Cancel",
          press: () => this._rangeDlg?.close()
        })
      });
      this.getView().addDependent(this._rangeDlg);
      return this._rangeDlg;
    },
    /** Aplica el tramo desde/hasta (minuto exacto): fija la ventana, selecciona el tramo y pone el cursor al inicio. */_applyCustomRange: function _applyCustomRange() {
      const fromD = this._rangeFrom?.getDateValue();
      const toD = this._rangeTo?.getDateValue();
      const strip = this._rangeMsg;
      const say = (t, type = "Error") => {
        strip?.setText(t);
        strip?.setType(type);
        strip?.setVisible(!!t);
      };
      if (!fromD || !toD) {
        say("Pick a start and end date and time.");
        return;
      }
      fromD.setSeconds(0, 0);
      toD.setSeconds(0, 0);
      const r = RU().validarRango(fromD.getTime() / 1000, toD.getTime() / 1000, this._serverNow(), this._retentionFrom);
      if (!r.ok) {
        say(r.msg);
        return;
      }
      say("");
      const from = r.from;
      const to = r.to;
      this._rangeDlg?.close();
      this._pushZoom();
      const c = this._cur;
      this._setCursor(from, {
        followWin: false
      });
      if (c.mode === "pinned") {
        // Al hacer zoom todo se queda quieto: el cursor no avanza solo.
        c.mode = "paused";
        c.anchorTs = from;
        c.anchorWall = performance.now();
        c.gen++;
      }
      c.win = {
        from,
        to,
        follow: "none",
        spanSec: to - from
      };
      c.sel = {
        from,
        to
      };
      this._syncCursorModel();
      this._cursorEmit("sel");
      this._chartSyncView();
      this._chartSchedule(120);
    },
    /** Mueve la ventana medio ancho (◀ ▶). Ventana fija (follow none). */onChartPan: function _onChartPan(ev) {
      const dir = Number(ev.getSource().data("dir")) || -1;
      const v = this._chartWindow();
      const span = v.to - v.from;
      const edge = this._serverNow();
      let from = v.from + dir * span / 2;
      let to = from + span;
      if (to > edge) {
        to = edge;
        from = to - span;
      }
      if (this._retentionFrom && from < this._retentionFrom) {
        from = this._retentionFrom;
        to = from + span;
      }
      this._setWinFixed(from, to);
    },
    /** Botón «Mano»: el arrastre con ratón mueve la ventana en vez de seleccionar un tramo (Mayús+arrastre o botón central también). */onChartHand: function _onChartHand(ev) {
      this._hand = !!ev.getSource().getPressed?.();
      document.body.classList.toggle("monitorHand", this._hand);
    },
    /** Arrastre = paneo en las 4 gráficas (delegado en `.u-over`: no toca el `mousedown` de uPlot, así no hay zoom ni `ownDrag`). Táctil: siempre. */_panStart: function _panStart(ev) {
      const over = ev.target?.closest?.(".u-over");
      const root = over?.closest("#actRoot,#latRoot,#downRoot,#resChartRoot");
      const touch = ev.pointerType === "touch";
      const mouse = ev.button === 1 || ev.button === 0 && (this._hand || ev.shiftKey);
      if (!over || !root || !ev.isPrimary || !(touch || mouse)) {
        return;
      }
      if (!touch) {
        ev.preventDefault(); // suprime los mouse* de compatibilidad: uPlot no empieza su selección
      }
      const res = root.id === "resChartRoot" && !this._gfx.syncZoom;
      const v0 = res ? this._resView() : this._chartWindow();
      const k = (v0.to - v0.from) / (over.clientWidth || 1);
      const x0 = ev.clientX;
      let cur = v0;
      let moved = false;
      over.setPointerCapture(ev.pointerId);
      over.classList.add("panning");
      const onMove = e => {
        moved = moved || Math.abs(e.clientX - x0) >= 3;
        if (moved) {
          cur = this._panClamp(v0, (x0 - e.clientX) * k);
          this._panApply(cur, res, false);
        }
      };
      const end = () => {
        over.removeEventListener("pointermove", onMove);
        over.removeEventListener("pointerup", end);
        over.removeEventListener("pointercancel", end);
        over.classList.remove("panning");
        if (moved) {
          this._panApply(cur, res, true);
        }
      };
      over.addEventListener("pointermove", onMove);
      over.addEventListener("pointerup", end);
      over.addEventListener("pointercancel", end);
    },
    /**
     * Rueda sobre cualquier gráfica: arriba acerca, abajo aleja, con el punto bajo el puntero fijo; acotado al histórico y a «ahora».
     * Solo se captura dentro de `.u-over` (fuera, el scroll de la página sigue normal). Ctrl+rueda se deja pasar: es el zoom del navegador.
     * Una ráfaga = una sola entrada en «deshacer» y una sola recarga de datos (al terminar, 180 ms sin rueda).
     */
    _wheelZoom: function _wheelZoom(ev) {
      const over = ev.target?.closest?.(".u-over");
      const root = over?.closest("#actRoot,#latRoot,#downRoot,#resChartRoot");
      if (!over || !root || ev.ctrlKey || ev.deltaY === 0) {
        return;
      }
      ev.preventDefault();
      const res = root.id === "resChartRoot" && !this._gfx.syncZoom;
      const v = res ? this._resView() : this._chartWindow();
      const rect = over.getBoundingClientRect();
      const frac = Math.max(0, Math.min(1, (ev.clientX - rect.left) / (rect.width || 1)));
      const edge = this._serverNow();
      const ru = RU();
      const next = ru.zoomEnPuntero(v, ru.factorRueda(ev.deltaY, ev.deltaMode), frac, this._retentionFrom > 0 ? this._retentionFrom : edge - 30 * 86400, edge);
      if (!this._wheelBurst) {
        this._wheelBurst = true;
        if (!res) {
          this._pushZoom();
        }
      }
      this._panApply(next, res, false);
      if (this._wheelTimer) {
        clearTimeout(this._wheelTimer);
      }
      this._wheelTimer = setTimeout(() => {
        this._wheelTimer = null;
        this._wheelBurst = false;
        this._panApply(res ? this._resView() : this._chartWindow(), res, true);
      }, 180);
    },
    /** Desplaza `dt` s sin pasar de «ahora» ni de la retención (mismos límites que ◀ ▶). */_panClamp: function _panClamp(v, dt) {
      const span = v.to - v.from;
      const edge = this._serverNow();
      let from = v.from + dt;
      if (from + span > edge) {
        from = edge - span;
      }
      if (this._retentionFrom && from < this._retentionFrom) {
        from = this._retentionFrom;
      }
      return {
        from,
        to: from + span
      };
    },
    /** Durante el arrastre solo repinta; al soltar confirma (y vuelve a directo si estaba en live y llega al presente). */_panApply: function _panApply(v, res, final) {
      if (res) {
        this._resLocal = v;
        window.ResChart?.setView(v);
        if (final) {
          void this._resChartLoad();
        }
        return;
      }
      const c = this._cur;
      const span = v.to - v.from;
      if (final && c.mode === "live" && v.to >= this._serverNow() - 1) {
        c.win = {
          from: 0,
          to: 0,
          follow: "live",
          spanSec: span
        };
      } else {
        c.win = {
          from: v.from,
          to: v.to,
          follow: "none",
          spanSec: span
        };
      }
      if (final) {
        this._model.setProperty("/cursor/win", {
          ...c.win
        });
        this._cursorEmit("win");
        this._chartSchedule(150);
      }
      this._chartSyncView();
    },
    /** Zoom −/+ (×2 / ÷2) alrededor del centro de la ventana. */onChartZoom: function _onChartZoom(ev) {
      const f = Number(ev.getSource().data("f")) || 2;
      const v = this._chartWindow();
      const edge = this._serverNow();
      const mid = (v.from + v.to) / 2;
      const span = Math.max(10, Math.min((v.to - v.from) * f, 30 * 86400));
      let from = mid - span / 2;
      let to = from + span;
      if (to > edge) {
        to = edge;
        from = to - span;
      }
      if (this._retentionFrom && from < this._retentionFrom) {
        from = this._retentionFrom;
        to = Math.min(edge, from + span);
      }
      this._pushZoom();
      this._setWinFixed(from, to);
    },
    _setWinFixed: function _setWinFixed(from, to) {
      const c = this._cur;
      // Un paneo/zoom que llega al borde derecho vuelve al directo.
      const atNow = c.mode === "live" && to >= this._serverNow() - 1;
      c.win = atNow ? {
        from: 0,
        to: 0,
        follow: "live",
        spanSec: to - from
      } : {
        from,
        to,
        follow: "none",
        spanSec: to - from
      };
      this._model.setProperty("/cursor/win", {
        ...c.win
      });
      this._cursorEmit("win");
      this._chartSyncView();
      this._chartSchedule(150);
    },
    /* --- carga de datos: solo /api/series (agregados), con debounce, gen y cancelación --- */_chartSchedule: function _chartSchedule(delay) {
      if (this._chartDebounce) {
        clearTimeout(this._chartDebounce);
      }
      this._chartDebounce = setTimeout(() => {
        this._chartDebounce = null;
        void this._chartLoad("full");
        void this._resChartLoad();
      }, delay);
    },
    /** Consulta periódica: en vivo, incremental con `since` cada max(res, 2) s; ventanas fijas que tocan el borde, completa cada 10 s. */_chartPollIfNeeded: function _chartPollIfNeeded(edge) {
      if (document.hidden || this._chartBusy) {
        return;
      }
      const d = this._chartData;
      const now = performance.now();
      const since = (now - this._chartLastFetch) / 1000;
      if (this._cur.win.follow === "live") {
        if (d && since >= Math.max(d.res, 2)) {
          void this._chartLoad("inc");
        }
        return;
      }
      const w = this._cur.win;
      if (since >= 10 && w.to >= edge - 5) {
        void this._chartLoad("full");
      }
    },
    _seriesQuery: function _seriesQuery(from, to, res, since) {
      const qs = new URLSearchParams();
      const f = this._filters();
      const keys = this._svcKeys();
      const on = keys.filter(k => !f.svcOff[k]);
      if (!on.length || !f.kinds.size) {
        return null; // nada seleccionado: serie vacía sin molestar al servidor
      }
      qs.set("from", from.toFixed(3));
      if (to != null) {
        qs.set("to", to.toFixed(3));
      }
      qs.set("max_points", String(this._maxPoints()));
      if (res) {
        qs.set("res", String(res));
      }
      if (since != null) {
        qs.set("since", since.toFixed(3));
      }
      if (on.length < keys.length) {
        qs.set("service", on.join(","));
      }
      qs.set("kind", [...f.kinds].join(","));
      qs.set("lat", "1");
      const cls = [];
      const st = this._model.getProperty("/status") || {};
      for (const k of ["0", "2", "3", "4", "5"]) {
        if (st["s" + k] !== false) {
          cls.push(k);
        }
      }
      if (cls.length < 5) {
        qs.set("status", cls.join(",") || "9");
      }
      if (f.trace) {
        qs.set("trace", f.trace);
      }
      if (f.sess) {
        qs.set("sess", f.sess);
      }
      return qs;
    },
    _chartLoad: async function _chartLoad(kind) {
      const AC = window.ActivityChart;
      if (!AC || !AC.isMounted()) {
        return;
      }
      const m = this._model;
      const w = this._cur.win;
      const view = this._chartWindow();
      const live = w.follow === "live";
      const d = this._chartData;
      const inc = kind === "inc" && !!d && live;
      const sinceTs = inc && d ? d.t0 + Math.max(0, d.n - 2) * d.step - (this._pushS() >= 10 ? this._pushS() + 5 : 0) : null; // los envíos espaciados traen eventos de cubos ya cerrados
      const qs = this._seriesQuery(view.from, live ? null : view.to, inc && d ? d.res : null, sinceTs);
      const gen = ++this._chartGen;
      if (this._chartAbort) {
        this._chartAbort.abort();
      }
      if (!qs) {
        this._chartData = null;
        this._chartBusy = false;
        AC.setData(null);
        window.LatChart?.setData(null);
        AC.setNotice("No services or types selected: nothing to plot.", "info");
        m.setProperty("/chart/info", "");
        return;
      }
      const ctl = new AbortController();
      this._chartAbort = ctl;
      this._chartBusy = true;
      this._chartLastFetch = performance.now();
      if (kind === "full") {
        m.setProperty("/chart/loading", true);
      }
      try {
        const r = await this._stream.fetchSeries(qs, ctl.signal);
        if (gen !== this._chartGen) {
          return; // respuesta tardía: ya hay una petición más nueva
        }
        if (r.retention_from) {
          this._retentionFrom = r.retention_from;
        }
        if (inc && d && r.step === d.step && this._chartMerge(r, view.from)) {
          /* incremental aplicado */
        } else {
          const counts = {};
          for (const k of ["2", "3", "4", "5", "0"]) {
            counts[k] = r.counts?.[k] ? r.counts[k].slice() : new Array(r.n).fill(0);
          }
          const p95 = Array.from({
            length: r.n
          }, (_, i) => r.p95?.[i] ?? null);
          const avg = Array.from({
            length: r.n
          }, (_, i) => r.avg?.[i] ?? null);
          const p05 = Array.from({
            length: r.n
          }, (_, i) => r.p05?.[i] ?? null);
          this._chartData = {
            t0: r.t0,
            step: r.step,
            n: r.n,
            res: r.res,
            counts,
            p95,
            avg,
            p05
          };
        }
        if (this._chartData) {
          AC.setData(this._chartData);
          window.LatChart?.setData(this._chartData);
        }
        this._chartInfo(r);
      } catch (err) {
        if (err?.name === "AbortError" || gen !== this._chartGen) {
          return;
        }
        m.setProperty("/chart/info", "No response from /api/series (backend down or without history support?)");
      } finally {
        if (gen === this._chartGen) {
          this._chartBusy = false;
          m.setProperty("/chart/loading", false);
        }
      }
    },
    /** Mezcla un tramo incremental (buckets ≥ since) en los datos locales y descarta lo que salió por la izquierda. */_chartMerge: function _chartMerge(r, from) {
      const d = this._chartData;
      if (!d || r.step !== d.step || r.res !== d.res) {
        return false;
      }
      const s = d.step;
      for (let j = 0; j < r.n; j++) {
        const idx = Math.round((r.t0 + j * s - d.t0) / s);
        if (idx < 0) {
          continue;
        }
        for (const k of ["2", "3", "4", "5", "0"]) {
          const a = d.counts[k];
          while (a.length <= idx) {
            a.push(0);
          }
          a[idx] = r.counts?.[k]?.[j] ?? 0;
        }
        for (const [arr, src] of [[d.p95, r.p95], [d.avg, r.avg], [d.p05, r.p05]]) {
          while (arr.length <= idx) {
            arr.push(null);
          }
          arr[idx] = src?.[j] ?? null;
        }
        if (idx + 1 > d.n) {
          d.n = idx + 1;
        }
      }
      const drop = Math.floor((from - d.t0) / s);
      if (drop > 0) {
        d.p95 = d.p95.slice(drop);
        d.avg = d.avg.slice(drop);
        d.p05 = d.p05.slice(drop);
        for (const k of Object.keys(d.counts)) {
          d.counts[k] = d.counts[k].slice(drop);
        }
        d.t0 += drop * s;
        d.n = Math.max(0, d.n - drop);
      }
      return true;
    },
    /** Línea de información + aviso (resultado parcial, recortado a la retención). */_chartInfo: function _chartInfo(r) {
      const m = this._model;
      const d = this._chartData;
      const resTxt = r.res >= 3600 ? `${r.res / 3600} h` : r.res >= 60 ? `${r.res / 60} min` : `${r.res} s`;
      let total = 0;
      if (d) {
        for (const k of Object.keys(d.counts)) {
          total += d.counts[k].reduce((a, b) => a + (b || 0), 0);
        }
      }
      m.setProperty("/chart/info", `Interval ${resTxt} · ${total.toLocaleString("en-GB")} requests in the window · ${r.elapsed_ms ?? "?"} ms`);
      let notice = "";
      let kind = "info";
      if (r.truncated) {
        notice = `Partial result: too many rows for this filter in such a large window${r.scanned_from ? ` (scanned from ${this._fmtCursorTs(r.scanned_from)})` : ""}. Shrink the window or remove the text/trace/session filter.`;
        kind = "warn";
      } else if (r.clamped_from) {
        notice = `The window starts before the retention limit: showing from ${r.retention_from ? this._fmtCursorTs(r.retention_from) : "the start of stored data"}.`;
      }
      window.ActivityChart?.setNotice(notice, kind);
    },
    _showStatus: function _showStatus(s) {
      if (!s) {
        return;
      }
      this._lastStatus = s;
      this._model.setProperty("/stats/packets", s.packets ?? 0);
      this._model.setProperty("/stats/flows", s.flows ?? 0);
      this._model.setProperty("/stats/events", s.stored ?? 0);
    },
    _loadSvcOff: function _loadSvcOff() {
      const raw = localStorage.getItem("svcOff");
      try {
        const arr = JSON.parse(raw || "[]");
        const o = {};
        for (const s of arr) {
          o[s] = true;
        }
        return o;
      } catch {
        return {};
      }
    },
    /* ---------- formatters ---------- */_pad: function _pad(n, l = 2) {
      return String(n).padStart(l, "0");
    },
    _fmtTime: function _fmtTime(ts) {
      if (!ts) {
        return "";
      }
      const d = new Date(ts * 1000);
      return `${this._pad(d.getHours())}:${this._pad(d.getMinutes())}:${this._pad(d.getSeconds())}.${this._pad(d.getMilliseconds(), 3)}`;
    },
    _fmtDate: function _fmtDate(ts) {
      return ts ? new Date(ts * 1000).toLocaleDateString("en-GB") + " " + this._fmtTime(ts) : "";
    },
    _fmtBytes: function _fmtBytes(n) {
      if (n === null || n === undefined) {
        return "";
      }
      if (n < 1024) {
        return n + " B";
      }
      if (n < 1048576) {
        return (n / 1024).toFixed(1) + " KB";
      }
      return (n / 1048576).toFixed(1) + " MB";
    },
    /** Duración en ms con unidad legible (ms / s / min). */_fmtMs: function _fmtMs(n) {
      if (n === null || n === undefined) {
        return "";
      }
      if (n < 1) {
        return "<1 ms";
      }
      if (n < 10) {
        return n.toFixed(1) + " ms";
      }
      if (n < 1000) {
        return Math.round(n) + " ms";
      }
      if (n < 60000) {
        return (n / 1000).toFixed(2) + " s";
      }
      const t = Math.round(n / 1000);
      return `${Math.floor(t / 60)} min ${t % 60} s`;
    },
    _stBucket: function _stBucket(e) {
      return typeof e.status === "number" && e.kind !== "ws" ? Math.floor(e.status / 100) : 0;
    },
    _esc: function _esc(s) {
      return String(s ?? "").replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
    }
  });
  PantallaMonitor.SMTP_EMPTY = {
    host: "",
    port: "587",
    security: "starttls",
    user: "",
    from: "",
    password: ""
  };
  /** Tipos de aviso: para añadir uno nuevo basta una entrada aquí (y el campo booleano del mismo nombre en el backend). */
  PantallaMonitor.ALERT_TYPES = [{
    key: "downtime",
    text: "Service downtime"
  }, {
    key: "high_usage",
    text: "High resource usage"
  }];
  return PantallaMonitor;
});