/**
 * Cliente SSE del monitor:
 * - /api/stream/full → paquetes cada ~0.5 s (tabla, recursos, stats)
 * @namespace sei.monitor.wc.service
 */

export type SnapshotPayload = {
	events?: unknown[];
	schema?: string[];
	status?: MonitorStatus;
	res?: unknown[];
	channel?: string;
	full_interval?: number;
	server_time?: number;
};

export type MonitorStatus = {
	packets?: number;
	flows?: number;
	stored?: number;
	ring_mb?: number;
	sockets?: string[];
	gaps?: number;
	errors?: number;
	last_error?: string;
};

export type BatchItem = [string, unknown];

export type BatchPack = {
	t?: number;
	schema?: string[];
	items: BatchItem[];
};

/** `GET /api/series` (columnar, ya agregado): contadores por clase de estado por intervalo. */
export type SeriesResponse = {
	from: number;
	to: number;
	res: number;
	n: number;
	t0: number;
	step: number;
	/** Clave = clase de estado ("2","3","4","5","0" = sin respuesta); un valor por intervalo. */
	counts: Record<string, number[]>;
	/** El backend aún lo envía; la UI no lo usa. */
	p95?: (number | null)[];
	/** Con `lat=1`: media y percentil 5 (ms) por intervalo. */
	avg?: (number | null)[];
	p05?: (number | null)[];
	totals?: Record<string, number>;
	source?: string;
	exact?: boolean;
	truncated?: boolean;
	scanned_from?: number | null;
	partial_last?: boolean;
	clamped_from?: boolean;
	retention_from?: number;
	live_edge?: number;
	elapsed_ms?: number;
};

/** `GET /api/events/window` (keyset): página de eventos alrededor de un instante. Para la tabla en histórico. */
export type EventsWindow = {
	schema: string[];
	items: unknown[][];
	next: string | null;
	has_more: boolean;
	total?: number;
	total_exact?: boolean;
	partial?: boolean;
	scanned_to?: number | null;
	at?: number;
};

/** `GET /api/resources/at`. */
export type ResourcesAt = {
	ts: number;
	sample_ts?: number;
	age_s?: number;
	gap?: boolean;
	sample: Record<string, unknown> | null;
};

/** Estado de la purga que devuelve el backend en `/api/settings`. */
export type PurgeState = {
	state: "idle" | "running" | "done" | string;
	deleted?: number;
	cutoff?: number | null;
	reason?: string | null;
};

/** `GET /api/alerts`: avisos de caída por correo. La contraseña SMTP nunca viaja hacia la UI. */
export type AlertsConfig = {
	smtp: { configured: boolean; sender: string | null };
	recipients: { email: string; downtime: boolean; high_usage: boolean; recovery: boolean }[];
};

/** `GET`/`PUT /api/settings`: sondeo del poller y retención/purga de la SQLite central. */
export type MonitorSettings = {
	poll_interval_seconds: number;
	/** Cada cuántos segundos empujan los detectores al backend (1-3600; por defecto 1,5). */
	push_interval_seconds?: number;
	retention_seconds: number;
	purge_interval_seconds: number;
	/** Tope de tamaño de la BD en MB (0 = sin tope). */
	max_db_mb?: number;
	/** Alias visibles de los detectores (solo presentación), compartidos entre usuarios. */
	detector_aliases?: Record<string, string>;
	/** Título propio de la UI (p. ej. el entorno); ausente = el de por defecto. */
	central_server_name?: string;
	/** Solo en la respuesta: progreso de la purga y tamaño actual de la BD. */
	purge?: PurgeState;
	db_mb?: number;
	/** Solo en la respuesta: BD en uso + WAL, histórico desde (epoch s) y ubicaciones (solo lectura). */
	used_mb?: number;
	retention_from?: number | null;
	locations?: { store_path?: string; data_dir?: string; free_disk_mb?: number | null };
};

/** Un elemento de `GET /api/detectors`. Modelo push: el detector
 * empuja al backend (POST /api/ingest), asi que "salud" es "cuando empujo por ultima vez", no el
 * resultado de un sondeo del backend hacia el (ya no existe tal sondeo). */
export type DetectorStatus = {
	name: string;
	up: boolean;
	last_seen: number | null;
	events_total: number;
};

export type MonitorStreamHandlers = {
	onSnapshot?: (data: SnapshotPayload) => void;
	/** Paquete full; `meta.t` = reloj del servidor (s) al empaquetar, para alinear la tabla con el reloj del servidor. */
	onBatch?: (items: BatchItem[], meta?: { t?: number }) => void;
	onStatus?: (status: MonitorStatus) => void;
	onOpen?: () => void;
	onError?: () => void;
};

const FULL_STREAM = "/api/stream/full";
const RECONNECT_MS = 2000;

/**
 * Path relativo en same-origin (dist servido por el backend o proxy).
 * En `npm start` (:8908) o portproxy :80→:8908 apunta al API :8909 (CORS en el backend).
 */
export function apiUrl(path: string): string {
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
export function expandRow(row: unknown, schema?: string[] | null): Record<string, unknown> | null {
	if (row == null) {
		return null;
	}
	if (Array.isArray(row)) {
		if (!schema || !schema.length) {
			return null;
		}
		const o: Record<string, unknown> = {};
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
		return row as Record<string, unknown>;
	}
	return null;
}

type EsSlot = {
	es: EventSource | null;
	timer: ReturnType<typeof setTimeout> | null;
	open: boolean;
};

export default class MonitorStream {
	private readonly handlers: MonitorStreamHandlers;
	private readonly fullUrl: string;
	private stopped = false;
	private intentionalClose = false;
	private full: EsSlot = { es: null, timer: null, open: false };
	/** Schema del canal full (snapshot + cada batch). */
	private fullSchema: string[] | null = null;

	constructor(handlers: MonitorStreamHandlers) {
		this.handlers = handlers;
		this.fullUrl = apiUrl(FULL_STREAM);
	}

	/** Schema actual (para expandir filas fuera del stream). */
	public getSchema(): string[] | null {
		return this.fullSchema;
	}

	/** Abre (o reabre) las conexiones EventSource necesarias. */
	public connect(): void {
		this.stopped = false;
		this.intentionalClose = false;
		this._openSlot(this.full, this.fullUrl, "full");
	}

	/** Cierra sin reconectar. */
	public disconnect(): void {
		this.stopped = true;
		this.intentionalClose = true;
		this._closeSlot(this.full);
	}

	/** POST /api/clear con cabecera de monitor. */
	public async clear(): Promise<Response> {
		return fetch(apiUrl("/api/clear"), {
			method: "POST",
			headers: { "X-Monitor": "1" },
		});
	}

	/** GET /api/event/:id — detalle completo (cabeceras/cuerpos). */
	public async fetchEvent(id: number | string): Promise<unknown> {
		const r = await fetch(apiUrl("/api/event/" + id));
		if (!r.ok) {
			return {
				id,
				error: "The detail is no longer in memory (ring buffer full).",
			};
		}
		return r.json();
	}

	/** URL de exportación (abrir en ventana). */
	public exportUrl(): string {
		return apiUrl("/api/export");
	}

	/** GET /api/series — datos agregados para la gráfica (nunca eventos crudos). `qs` ya lleva from/to/res/filtros. */
	public async fetchSeries(qs: URLSearchParams, signal?: AbortSignal): Promise<SeriesResponse> {
		const r = await fetch(apiUrl("/api/series?" + qs.toString()), { signal });
		if (!r.ok) {
			throw new Error("Could not load the series (" + r.status + ")");
		}
		return (await r.json()) as SeriesResponse;
	}

	/** GET /api/events/window — eventos por ventana/keyset (tabla de Tráfico en modo histórico). */
	public async fetchEventsWindow(qs: URLSearchParams, signal?: AbortSignal): Promise<EventsWindow> {
		const r = await fetch(apiUrl("/api/events/window?" + qs.toString()), { signal });
		if (!r.ok) {
			throw new Error("Could not load the event window (" + r.status + ")");
		}
		return (await r.json()) as EventsWindow;
	}

	/** GET /api/resources/at — muestra de recursos más cercana (≤ ts). `sample` null + `gap` si no hay a menos de ~15 s. */
	public async fetchResourcesAt(ts: number, signal?: AbortSignal): Promise<ResourcesAt> {
		const r = await fetch(apiUrl("/api/resources/at?ts=" + ts.toFixed(3)), { signal });
		if (!r.ok) {
			throw new Error("Could not load the resource sample (" + r.status + ")");
		}
		return (await r.json()) as ResourcesAt;
	}

	/** GET /api/resources/chart — series por servidor y servicio para la gráfica de Recursos. */
	public async fetchResourcesChart(qs: URLSearchParams, signal?: AbortSignal): Promise<any> {
		const r = await fetch(apiUrl("/api/resources/chart?" + qs.toString()), { signal });
		if (!r.ok) {
			throw new Error("Could not load the resource chart (" + r.status + ")");
		}
		return r.json();
	}

	/** GET /api/availability — intervalos de caída de servicios (y tramos sin datos) del rango. */
	public async fetchAvailability(from: number, to: number, signal?: AbortSignal): Promise<any> {
		const r = await fetch(apiUrl(`/api/availability?from=${from.toFixed(3)}&to=${to.toFixed(3)}`), { signal });
		if (!r.ok) {
			throw new Error("Could not load availability (" + r.status + ")");
		}
		return r.json();
	}

	/** POST /api/history/clear — borra TODO el histórico guardado (eventos, agregados, recursos, sesiones). */
	public async clearHistory(): Promise<{ ok?: boolean; deleted_events?: number; freed_mb?: number }> {
		const r = await fetch(apiUrl("/api/history/clear"), {
			method: "POST",
			headers: { "X-Monitor": "1", "Content-Type": "application/json" },
			body: JSON.stringify({ confirm: true }),
		});
		if (!r.ok) {
			throw new Error("Could not delete the history (" + r.status + ")");
		}
		return r.json();
	}

	/** GET /api/settings. */
	public async getSettings(): Promise<MonitorSettings> {
		const r = await fetch(apiUrl("/api/settings"));
		if (!r.ok) {
			throw new Error("Could not read the settings (" + r.status + ")");
		}
		return (await r.json()) as MonitorSettings;
	}

	/** PUT /api/settings (cabecera X-Monitor: 1, igual convención que /api/clear). Devuelve el estado final aplicado. */
	public async updateSettings(partial: Partial<MonitorSettings>): Promise<MonitorSettings> {
		const r = await fetch(apiUrl("/api/settings"), {
			method: "PUT",
			headers: { "X-Monitor": "1", "Content-Type": "application/json" },
			body: JSON.stringify(partial),
		});
		if (!r.ok) {
			throw new Error((await r.text()) || "Could not save the settings (" + r.status + ")");
		}
		return (await r.json()) as MonitorSettings;
	}

	/** GET /api/alerts: SMTP (sin contraseña: solo `has_password`), grupos de destinatarios y casilla de «restablecido». */
	public async getAlerts(): Promise<AlertsConfig> {
		const r = await fetch(apiUrl("/api/alerts"));
		if (!r.ok) {
			throw new Error("Could not read the alert settings (" + r.status + ")");
		}
		return (await r.json()) as AlertsConfig;
	}

	/** PUT /api/alerts/{recipients|smtp}. El backend responde 422 con `error` legible si el correo de prueba no sale (y entonces no guarda). */
	public async saveAlerts(what: "recipients" | "smtp", body: unknown): Promise<AlertsConfig> {
		const r = await fetch(apiUrl("/api/alerts/" + what), {
			method: "PUT",
			headers: { "X-Monitor": "1", "Content-Type": "application/json" },
			body: JSON.stringify(body),
		});
		const j = (await r.json().catch(() => ({}))) as AlertsConfig & { error?: string };
		if (!r.ok) {
			throw new Error(j.error || "Could not save (" + r.status + ")");
		}
		return j;
	}

	/** GET /api/detectors — salud de cada detector sondeado por el poller. */
	public async fetchDetectors(): Promise<DetectorStatus[]> {
		const r = await fetch(apiUrl("/api/detectors"));
		if (!r.ok) {
			throw new Error("Could not get the detector status (" + r.status + ")");
		}
		const d = (await r.json()) as { detectors?: DetectorStatus[] };
		return d.detectors || [];
	}

	private _liveNotify(): void {
		if (this.full.open) {
			this.handlers.onOpen?.();
		} else {
			this.handlers.onError?.();
		}
	}

	private _openSlot(slot: EsSlot, url: string, kind: "full"): void {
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
			es.addEventListener("snapshot", (m: MessageEvent) => {
				try {
					const d = JSON.parse(m.data) as SnapshotPayload;
					if (d.schema) {
						this.fullSchema = d.schema;
					}
					if (Array.isArray(d.events) && d.schema) {
						d.events = d.events
							.map((row) => expandRow(row, d.schema))
							.filter((x): x is Record<string, unknown> => !!x);
					}
					this.handlers.onSnapshot?.(d);
					if (d.status) {
						this.handlers.onStatus?.(d.status);
					}
				} catch {
					/* snapshot malformado */
				}
			});
			es.addEventListener("batch", (m: MessageEvent) => {
				try {
					const raw = JSON.parse(m.data) as BatchPack | BatchItem[];
					let items: BatchItem[];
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
					const expanded: BatchItem[] = items.map(([k, p]) => {
						if (k === "ev") {
							const o = expandRow(p, schema);
							return o ? [k, o] : [k, p];
						}
						return [k, p];
					});
					this.handlers.onBatch?.(expanded, { t });
				} catch {
					/* batch malformado */
				}
			});
		}
	}

	private _scheduleReconnect(slot: EsSlot, url: string, kind: "full"): void {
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

	private _closeSlot(slot: EsSlot): void {
		if (slot.timer) {
			clearTimeout(slot.timer);
			slot.timer = null;
		}
		slot.open = false;
		this._closeEs(slot);
	}

	private _closeEs(slot: EsSlot): void {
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
