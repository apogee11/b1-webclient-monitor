using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Contracts;

namespace B1Monitor.Interop.Tests.Support;

/// <summary>
/// Cliente HTTP propio que imita al <c>Pusher</c> de un detector: un lote cada <c>intervalo</c> (por defecto 1,5 s) con eventos nuevos
/// (http done, http pending que en un lote posterior se reenvían como done con la misma identidad, flow y ws), una muestra de
/// recursos cada 10 s y la disponibilidad en cada lote. Lleva la contabilidad de lo enviado para comprobar que no hay pérdida.
/// </summary>
public sealed class DetectorSimulado
{
    private static readonly (string Svc, int Puerto, string Origen)[] Servicios =
    [
        ("tcli", 9902, "gate"), ("auth", 9901, "gate"), ("noti", 9905, "gate"), ("extn", 9904, "gate"),
        ("servicelayer", 50003, "httpd.exe"), ("servicelayer", 50007, "httpd.exe"), ("tcli", 9902, "gate"),
    ];

    private static readonly string[] Metodos = ["GET", "GET", "GET", "POST", "POST", "PUT", "DELETE"];
    private static readonly int[] Estados = [200, 200, 200, 200, 200, 200, 200, 204, 304, 400, 404, 500];

    private readonly string _nombre;
    private readonly string _token;
    private readonly HttpClient _http;
    private readonly string _urlIngest;
    private readonly Random _azar;
    private readonly int _porLote;
    private readonly double _intervalo;
    private readonly List<(long Id, JsonObject Ev)> _pendientes = [];
    private long _siguienteId;
    private double _ultimoRes = -1000;

    // contabilidad
    public long Identidades;               // identidades distintas creadas (local_id)
    public long Reenvios;                  // eventos reenviados con rev+1 (pending -> done)
    public long ItemsEnviados;             // items de lotes confirmados con 200
    public long ReceivedSuma;              // suma de «received» devuelto por el backend
    public long Lotes;
    public long Errores;                   // POST que no devolvieron 200 (o received != items)
    public long MuestrasRecursos;
    public long MuestrasRecursosRecibidas;
    public readonly List<double> LatenciasMs = [];
    public readonly List<string> MensajesError = [];

    public DetectorSimulado(string nombre, string token, HttpClient http, string urlIngest, int semilla, double eventosPorSegundo, double intervaloS)
    {
        _nombre = nombre;
        _token = token;
        _http = http;
        _urlIngest = urlIngest;
        _azar = new Random(semilla);
        _intervalo = intervaloS;
        _porLote = Math.Max(1, (int)Math.Round(eventosPorSegundo * intervaloS));
    }

    public async Task EjecutarAsync(DateTime hasta, CancellationToken ct)
    {
        var proximo = DateTime.UtcNow;
        while (DateTime.UtcNow < hasta && !ct.IsCancellationRequested)
        {
            await EnviarLoteAsync(final: false, ct);
            proximo = proximo.AddSeconds(_intervalo);
            var espera = proximo - DateTime.UtcNow;
            if (espera > TimeSpan.Zero)
            {
                await Task.Delay(espera, ct);
            }
        }
        // lote final: cierra los pending que queden (sin eventos nuevos)
        await EnviarLoteAsync(final: true, ct);
    }

    private async Task EnviarLoteAsync(bool final, CancellationToken ct)
    {
        var ahora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var items = new JsonArray();
        var nuevosPendientes = new List<(long, JsonObject)>();
        var reenvios = 0;

        // 1) los pending del lote anterior se reenvían ya terminados
        foreach (var (id, ev) in _pendientes)
        {
            var hecho = (JsonObject)ev.DeepClone();
            Terminar(hecho, ahora);
            items.Add(hecho);
            reenvios++;
        }
        _pendientes.Clear();

        // 2) eventos nuevos repartidos en el intervalo
        if (!final)
        {
            for (var i = 0; i < _porLote; i++)
            {
                var ts = ahora - _intervalo + _intervalo * (i + _azar.NextDouble() * 0.9) / _porLote;
                var (ev, pend) = NuevoEvento(++_siguienteId, ts);
                items.Add(ev);
                if (pend)
                {
                    nuevosPendientes.Add((_siguienteId, ev));
                }
            }
        }

        var res = new JsonArray();
        if (!final && ahora - _ultimoRes >= 10)
        {
            _ultimoRes = ahora;
            res.Add(Muestra(ahora));
        }
        var cuerpo = new JsonObject
        {
            ["events"] = items,
            ["res"] = res,
            ["services"] = new JsonObject { ["tcli"] = new JsonObject { ["ports"] = new JsonArray(9902), ["proto"] = "http", ["desc"] = "backend", ["probe"] = false } },
            ["avail"] = Disponibilidad(ahora),
        };
        var bytes = System.Text.Encoding.UTF8.GetBytes(cuerpo.ToJsonString());

        for (var intento = 0; intento < 3; intento++)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, _urlIngest) { Content = new ByteArrayContent(bytes) };
            m.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            m.Headers.TryAddWithoutValidation("X-Monitor-Contract", ContratoVersion.Actual.ToString(CultureInfo.InvariantCulture));
            m.Headers.TryAddWithoutValidation("X-Detector-Version", "sim-carga");
            var sw = Stopwatch.StartNew();
            try
            {
                using var r = await _http.SendAsync(m, ct);
                var texto = await r.Content.ReadAsStringAsync(ct);
                sw.Stop();
                lock (LatenciasMs)
                {
                    LatenciasMs.Add(sw.Elapsed.TotalMilliseconds);
                }
                if ((int)r.StatusCode == 200)
                {
                    var j = JsonNode.Parse(texto)!;
                    var recibidos = j["received"]!.GetValue<long>();
                    Lotes++;
                    ItemsEnviados += items.Count;
                    ReceivedSuma += recibidos;
                    MuestrasRecursos += res.Count;
                    MuestrasRecursosRecibidas += j["res_received"]?.GetValue<long>() ?? 0;
                    if (recibidos != items.Count)
                    {
                        Errores++;
                        Anotar($"received={recibidos} != items={items.Count}");
                    }
                    Identidades += final ? 0 : _porLote;
                    Reenvios += reenvios;
                    _pendientes.AddRange(nuevosPendientes);
                    return;
                }
                Errores++;
                Anotar($"HTTP {(int)r.StatusCode}: {texto[..Math.Min(200, texto.Length)]}");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Errores++;
                Anotar(e.GetType().Name + ": " + e.Message);
            }
            await Task.Delay(500, ct);   // reintenta el MISMO lote (como el Pusher): la identidad evita duplicados
        }
        // lote perdido tras 3 intentos: se anota (no se cuenta como enviado)
        Anotar("lote descartado tras 3 intentos");
    }

    private void Anotar(string m)
    {
        lock (MensajesError)
        {
            if (MensajesError.Count < 20)
            {
                MensajesError.Add($"{_nombre}: {m}");
            }
        }
    }

    private (JsonObject Ev, bool Pendiente) NuevoEvento(long id, double ts)
    {
        var dado = _azar.NextDouble();
        var (svc, puerto, origen) = Servicios[_azar.Next(Servicios.Length)];
        var puertoOrigen = 50000 + _azar.Next(10000);
        var traza = _azar.NextDouble() < 0.6 ? Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant() : null;
        var ev = new JsonObject
        {
            ["kind"] = "http",
            ["ts"] = Math.Round(ts, 4),
            ["te"] = null,
            ["service"] = svc,
            ["port"] = puerto,
            ["src"] = $"127.0.0.1:{puertoOrigen}",
            ["src_proc"] = origen,
            ["src_remote"] = false,
            ["dst"] = $"127.0.0.1:{puerto}",
            ["proto"] = "HTTP/1.1",
            ["trace"] = traza,
            ["flow"] = id / 4 + 1,
            ["reqn"] = id % 4 + 1,
            ["host"] = $"127.0.0.1:{puerto}",
            ["detector"] = _nombre,
            ["local_id"] = id,
        };
        if (dado < 0.80)
        {
            var pendiente = dado >= 0.65;     // 15 %: llegan en curso y terminan en el lote siguiente
            ev["method"] = Metodos[_azar.Next(Metodos.Length)];
            ev["url"] = $"/{svc}/co/detail/{(char)('A' + _azar.Next(26))}{_azar.Next(1000)}/Bo.Action?n={id}&u={_azar.Next(50)}";
            ev["req_size"] = _azar.Next(0, 24000);
            if (pendiente)
            {
                ev["status"] = null;
                ev["res_size"] = null;
                ev["state"] = "pending";
                return (ev, true);
            }
            Terminar(ev, ts + 0.01 + _azar.NextDouble() * 0.3);
            return (ev, false);
        }
        if (dado < 0.93)
        {
            ev["kind"] = "flow";
            ev["service"] = "gate";
            ev["port"] = 4433;
            ev["dst"] = "127.0.0.1:4433";
            ev["proto"] = "TLS";
            ev["method"] = "CONNECT";
            ev["src_proc"] = "chrome.exe";
            ev["url"] = "127.0.0.1:4433";
            ev["req_size"] = _azar.Next(100, 900);
            ev["res_size"] = _azar.Next(30, 40000);
            ev["dur"] = Math.Round(_azar.NextDouble() * 60, 2);
            ev["te"] = Math.Round(ts + (double)ev["dur"]!.GetValue<double>() / 1000, 4);
            ev["note"] = "Cifrado (TLS): solo metadatos";
            ev["state"] = "closed";
            return (ev, false);
        }
        ev["kind"] = "ws";
        ev["service"] = "noti";
        ev["port"] = 9905;
        ev["dst"] = "127.0.0.1:9905";
        ev["proto"] = "WebSocket";
        ev["method"] = _azar.NextDouble() < 0.5 ? "WS <-" : "WS ->";
        ev["url"] = "/noti/ws";
        ev["status"] = "text";
        ev["req_size"] = null;
        ev["res_size"] = _azar.Next(8, 400);
        ev["te"] = Math.Round(ts, 4);
        ev["state"] = "msg";
        ev["dir"] = "s2c";
        return (ev, false);
    }

    private void Terminar(JsonObject ev, double te)
    {
        var estado = Estados[_azar.Next(Estados.Length)];
        var ts = ev["ts"]!.GetValue<double>();
        ev["te"] = Math.Round(te, 4);
        ev["status"] = estado;
        ev["status_text"] = estado == 200 ? "OK" : "X";
        ev["res_size"] = _azar.Next(0, 300000);
        ev["dur"] = Math.Round(Math.Max(0.5, (te - ts) * 1000), 2);
        ev["ttfb"] = Math.Round(Math.Max(0.2, (te - ts) * 600), 2);
        ev["state"] = "done";
    }

    private JsonObject Muestra(double t) => new()
    {
        ["t"] = Math.Round(t, 3),
        ["sys"] = new JsonObject { ["cpu"] = Math.Round(_azar.NextDouble() * 40, 1), ["mem_used"] = 8_589_934_592L, ["mem_total"] = 17_179_869_184L, ["ncpu"] = 8 },
        ["svc"] = new JsonObject
        {
            ["tcli"] = Servicio(), ["auth"] = Servicio(), ["noti"] = Servicio(), ["gate"] = Servicio(),
        },
        ["slnodes"] = new JsonObject { ["50001"] = new JsonObject { ["up"] = true, ["n"] = 2, ["cpu"] = 0.5, ["ws"] = 1_000_000 } },
    };

    private JsonObject Servicio() => new()
    {
        ["cpu"] = Math.Round(_azar.NextDouble() * 5, 2), ["ws"] = 100_000_000 + _azar.Next(50_000_000), ["priv"] = 90_000_000, ["thr"] = 60,
        ["hnd"] = 800, ["ior"] = 1024, ["iow"] = 0, ["conn"] = 4, ["n"] = 1, ["up"] = 86400, ["cpu_core"] = Math.Round(_azar.NextDouble() * 20, 2),
        ["pids"] = new JsonArray(4321), ["rx"] = 5120, ["tx"] = 20480, ["rps"] = 1.5,
    };

    private static JsonObject Disponibilidad(double t) => new()
    {
        ["t"] = Math.Round(t, 3),
        ["interval"] = 5.0,
        ["targets"] = new JsonArray
        {
            new JsonObject { ["k"] = "tcli:9902@local", ["svc"] = "tcli", ["port"] = 9902, ["host"] = null, ["label"] = "tcli (local)", ["since"] = t - 100, ["up"] = true },
            new JsonObject { ["k"] = "auth:9901@local", ["svc"] = "auth", ["port"] = 9901, ["host"] = null, ["label"] = "auth (local)", ["since"] = t - 100, ["up"] = true },
        },
    };
}
