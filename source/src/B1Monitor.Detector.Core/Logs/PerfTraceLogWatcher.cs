using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;
using B1Monitor.Detector.Core.Config;

namespace B1Monitor.Detector.Core.Logs;

/// <summary>Sección <c>perf_trace</c> del <c>config.json</c> del detector.</summary>
public sealed class PerfTraceOptions
{
    /// <summary>Seguir los <c>perf-trace-*.log</c> del Web Client (por defecto sí: es la fuente principal sin sniffer).</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Al arrancar, cuántos segundos hacia atrás releer de cada fichero (0 = empezar desde el final, sin histórico).</summary>
    [JsonPropertyName("backfill_seconds")]
    public int BackfillSeconds { get; set; }

    /// <summary>Seguir también <c>tcli-*.log</c> y <c>auth-*.log</c> para marcar los errores de Service Layer (por defecto sí).</summary>
    [JsonPropertyName("errors")]
    public bool Errors { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
}

/// <summary>
/// Seguimiento (tail) de los <c>perf-trace-&lt;Svc&gt;-AAAA-MM-DD-N.log</c> del Web Client: cada servicio escribe ahí, con
/// milisegundos y la traza de 32 hex, las llamadas que hace o recibe:
/// <c>ts [traza] [Tcli --&gt; Svcl] --- Tcli:&gt; Start executing function: Method=X(), URL=GET /ruta</c> y su
/// <c>Finished ... in [ N ]ms</c>. Las parejas inicio/fin se casan por traza + salto + tipo + nombre (FIFO). Cada pareja
/// completa es un evento <c>http</c> con <c>proto = "perf-trace (log)"</c>.
/// <para>
/// <b>Origen cierto</b>: lo escribe el propio servicio ("Tcli --&gt; Svcl" lo dice Tcli), no se infiere. Lo que NO hay es
/// cabeceras ni cuerpos ni IPs: solo método/URL enmascarada, duración y traza. Las llamadas a la base de datos
/// (<c>[Tcli --&gt; DB]</c>) se ignoran: el monitor no da soporte a SQL.
/// </para>
/// <para>
/// <b>Qué se emite</b> (para no duplicar y no inventar): llamadas a Service Layer, Crystal y las peticiones gate-&gt;servicio. Se omite Page-&gt;Gate (ya lo da el
/// access log de gate) y el mismo salto escrito por el lado servidor (Tcli-&gt;Extn aparece en el log de Extn y en el de Tcli:
/// se emite el del cliente). Con el sniffer activo además se omiten los saltos por HTTP plano que él ya ve (a tcli, auth,
/// extn, noti, anly, rept): quedan Service Layer (TLS en :50000, con origen real que el sniffer solo ve en el nodo) y Crystal.
/// </para>
/// Entradas multilínea: las líneas sin marca de tiempo se unen a la entrada anterior. Una entrada abierta se publica al
/// llegar la siguiente o tras 1 s sin crecer. Solo lee.
/// </summary>
public sealed partial class PerfTraceLogWatcher : IDisposable
{
    public const double VentanaHoras = 36;
    public const string Proto = "perf-trace (log)";
    public const string Fuente = "perf-trace-log";
    private const long BytesBackfillMax = 16L * 1024 * 1024;
    private const double ExpiraPendientes = 600;

    private static readonly HashSet<string> HttpPlano = new(StringComparer.Ordinal) { "tcli", "auth", "extn", "noti", "anly", "rept" };

    [GeneratedRegex(@"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<trace>[0-9a-fA-F]{32})\] \[(?<a>[A-Za-z]+) *(?<dir>-->|<--) *(?<b>[A-Za-z]+) *\] --- (?<w>[A-Za-z]+):> (?<msg>.*)$", RegexOptions.Singleline)]
    private static partial Regex CabezaRe();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[")]
    private static partial Regex InicioEntradaRe();

    [GeneratedRegex(@"\s+in \[\s*(?<n>\d+)\s*\]ms\s*$")]
    private static partial Regex DuracionRe();

    [GeneratedRegex(@"^Method=(?<m>[\w.$<>]+\([^)]*\))(?:,\s*(?<k>URL|Args)=(?<v>.*))?", RegexOptions.Singleline)]
    private static partial Regex MetodoRe();

    [GeneratedRegex(@"^(?<m>[A-Z]+) (?<u>\S+)")]
    private static partial Regex MetodoUrlRe();

    [GeneratedRegex(@"\]ms\s*$")]
    private static partial Regex TerminaEnMsRe();

    private enum Tipo { Peticion, Funcion, Envio }

    private sealed record Inicio(double Ts, string De, string A, Tipo Tipo, string Texto, string? Metodo, string? Url, string Escritor);

    private sealed class EstadoFichero
    {
        public required ColaFichero Cola { get; init; }

        public string? Abierta { get; set; }

        public double AbiertaDesde { get; set; }
    }

    private readonly IEventSink _destino;
    private readonly string _carpeta;
    private readonly PerfTraceOptions _opc;
    private readonly IReadOnlyDictionary<string, ServicioCatalogo> _servicios;
    private readonly bool _snifferActivo;
    private readonly Func<double> _reloj;
    private readonly TimeZoneInfo _zona;
    private readonly Action<string> _registro;
    private readonly Dictionary<string, EstadoFichero> _ficheros = new();
    private readonly Dictionary<string, Queue<Inicio>> _pendientes = new(StringComparer.Ordinal);
    private bool _primerEscaneo = true;
    private double _corteBackfill;
    private double _ultimaLimpieza;
    private CancellationTokenSource? _parada;
    private Task? _tarea;

    public PerfTraceLogWatcher(IEventSink destino, string carpetaLogs, PerfTraceOptions? opciones = null,
        IReadOnlyDictionary<string, ServicioCatalogo>? servicios = null, bool snifferActivo = false,
        Func<double>? reloj = null, TimeZoneInfo? zona = null, Action<string>? registro = null)
    {
        _destino = destino;
        _carpeta = carpetaLogs;
        _opc = opciones ?? new PerfTraceOptions();
        _servicios = servicios ?? new Dictionary<string, ServicioCatalogo>();
        _snifferActivo = snifferActivo;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _zona = zona ?? TimeZoneInfo.Local;
        _registro = registro ?? (_ => { });
    }

    public int NumFicheros => _ficheros.Count;

    /// <summary>Eventos publicados.</summary>
    public long Eventos { get; private set; }

    /// <summary>Inicios que expiraron sin su fin y fines sin inicio visto (p. ej. porque empezó antes de arrancar el detector).</summary>
    public long SinPareja { get; private set; }

    public string? UltimoError { get; private set; }

    public bool SnifferActivo => _snifferActivo;

    public Dictionary<string, object?> Estado() => new()
    {
        ["enabled"] = true, ["files"] = (long)NumFicheros, ["events"] = Eventos, ["unpaired"] = SinPareja,
        ["pending"] = (long)_pendientes.Values.Sum(q => q.Count), ["last_error"] = UltimoError,
        ["svc_errors"] = ErroresMarcados, ["svc_errors_unmatched"] = ErroresSinTraza + ErroresSinEvento,
    };

    // ------------------------------------------------------------------ ficheros

    /// <summary>Un barrido: descubre ficheros recientes (incluida la rotación diaria y los <c>-N</c>) y procesa las líneas nuevas.</summary>
    public void Escanear()
    {
        if (!Directory.Exists(_carpeta))
        {
            return;
        }
        var ahora = _reloj();
        var corte = ahora - VentanaHoras * 3600;
        if (_primerEscaneo)
        {
            _corteBackfill = _opc.BackfillSeconds > 0 ? ahora - _opc.BackfillSeconds : 0;
        }
        foreach (var ruta in Directory.EnumerateFiles(_carpeta, "perf-trace-*.log"))
        {
            try
            {
                var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(ruta)).ToUnixTimeMilliseconds() / 1000.0;
                if (mtime < corte || _ficheros.ContainsKey(ruta))
                {
                    continue;
                }
                var tam = new FileInfo(ruta).Length;
                var cola = new ColaFichero { Ruta = ruta };
                if (_primerEscaneo)
                {
                    cola.Pos = _opc.BackfillSeconds > 0 ? Math.Max(0, tam - BytesBackfillMax) : tam;
                    cola.DescartarPrimeraLinea = cola.Pos > 0 && cola.Pos < tam;
                }
                _ficheros[ruta] = new EstadoFichero { Cola = cola };
            }
            catch (IOException)
            {
                // desapareció entre el listado y el acceso
            }
        }
        foreach (var f in _ficheros.Values.ToList())
        {
            foreach (var linea in f.Cola.LeerLineas())
            {
                AlimentarLinea(f, linea);
            }
            CerrarSiCaduca(f, ahora);
        }
        EscanearErrores(ahora);
        _primerEscaneo = false;
        if (ahora - _ultimaLimpieza > 30)
        {
            _ultimaLimpieza = ahora;
            LimpiarPendientes(ahora);
            LimpiarErrores(ahora);
        }
    }

    private void AlimentarLinea(EstadoFichero f, string linea)
    {
        if (InicioEntradaRe().IsMatch(linea))
        {
            CerrarEntrada(f);
            f.Abierta = linea;
            f.AbiertaDesde = _reloj();
        }
        else if (f.Abierta is not null)
        {
            f.Abierta += "\n" + linea;          // continuación (entrada multilínea)
            f.AbiertaDesde = _reloj();
        }
        if (f.Abierta is not null && TerminaEnMsRe().IsMatch(f.Abierta))
        {
            CerrarEntrada(f);                   // un «... in [ N ]ms» cierra la entrada: no hay que esperar a la siguiente
        }
    }

    private void CerrarSiCaduca(EstadoFichero f, double ahora)
    {
        if (f.Abierta is not null && ahora - f.AbiertaDesde >= 1.0)
        {
            CerrarEntrada(f);
        }
    }

    private void CerrarEntrada(EstadoFichero f)
    {
        if (f.Abierta is { } e)
        {
            f.Abierta = null;
            ProcesarEntrada(e);
        }
    }

    /// <summary>Publica lo que quede abierto (multilínea pendiente de cierre). Para pruebas y para la parada.</summary>
    public void Vaciar()
    {
        foreach (var f in _ficheros.Values)
        {
            CerrarEntrada(f);
        }
        VaciarErrores();
    }

    /// <summary>Procesa una línea suelta o un bloque ya unido (líneas separadas por <c>\n</c>) como entradas completas.</summary>
    public void ProcesarLinea(string linea)
    {
        EstadoFichero f = new() { Cola = new ColaFichero { Ruta = "" } };
        foreach (var l in linea.Split('\n'))
        {
            AlimentarLinea(f, l.TrimEnd('\r'));
        }
        CerrarEntrada(f);
    }

    // ------------------------------------------------------------------ entradas

    private double? AnalizarHora(string t)
    {
        if (!DateTime.TryParseExact(t, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }
        return new DateTimeOffset(local, _zona.GetUtcOffset(local)).ToUnixTimeMilliseconds() / 1000.0;
    }

    private void ProcesarEntrada(string entrada)
    {
        var m = CabezaRe().Match(entrada);
        if (!m.Success || AnalizarHora(m.Groups["ts"].Value) is not { } ts)
        {
            return;
        }
        if (_primerEscaneo && ts < _corteBackfill)
        {
            return;
        }
        var traza = m.Groups["trace"].Value.ToLowerInvariant();
        var a = m.Groups["a"].Value;
        var b = m.Groups["b"].Value;
        var msg = m.Groups["msg"].Value;
        var escritor = m.Groups["w"].Value;
        if (a == b || a == "DB" || b == "DB")
        {
            return;                                                // p. ej. [Extn --> Extn]: interno; y la base de datos no se monitoriza
        }
        if (m.Groups["dir"].Value == "-->")
        {
            var ini = ClasificarInicio(ts, a, b, escritor, msg);
            if (ini is null)
            {
                return;
            }
            var clave = Clave(traza, a, b, ini.Tipo, NombreClave(ini));
            if (!_pendientes.TryGetValue(clave, out var cola))
            {
                _pendientes[clave] = cola = new Queue<Inicio>();
            }
            cola.Enqueue(ini);
        }
        else
        {
            ProcesarFin(ts, traza, a, b, escritor, msg);
        }
    }

    private static Inicio? ClasificarInicio(double ts, string a, string b, string escritor, string msg)
    {
        const string pet = "Start processing request: ", fun = "Start executing function: ", env = "Start sending request: ";
        if (msg.StartsWith(pet, StringComparison.Ordinal))
        {
            var t = msg[pet.Length..].Trim();
            var mu = MetodoUrlRe().Match(t);
            return new Inicio(ts, a, b, Tipo.Peticion, t, mu.Success ? mu.Groups["m"].Value : null, mu.Success ? mu.Groups["u"].Value : t, escritor);
        }
        if (msg.StartsWith(fun, StringComparison.Ordinal))
        {
            var mm = MetodoRe().Match(msg[fun.Length..].Trim());
            if (!mm.Success)
            {
                return null;
            }
            var metodo = mm.Groups["m"].Value;
            string? url = null, vm = null;
            if (mm.Groups["k"].Success && mm.Groups["k"].Value == "URL")
            {
                var mu = MetodoUrlRe().Match(mm.Groups["v"].Value.Trim());
                vm = mu.Success ? mu.Groups["m"].Value : null;
                url = mu.Success ? mu.Groups["u"].Value : mm.Groups["v"].Value.Trim();
            }
            // Args=[...] se descarta aquí mismo: puede llevar valores de negocio.
            return new Inicio(ts, a, b, Tipo.Funcion, metodo, vm, url, escritor);
        }
        if (msg.StartsWith(env, StringComparison.Ordinal))
        {
            var t = msg[env.Length..].Trim();
            var mu = MetodoUrlRe().Match(t);
            return new Inicio(ts, a, b, Tipo.Envio, t, mu.Success ? mu.Groups["m"].Value : null, mu.Success ? mu.Groups["u"].Value : t, escritor);
        }
        return null;
    }

    private static string NombreClave(Inicio i) => i.Tipo switch
    {
        Tipo.Peticion => "",
        Tipo.Funcion => i.Texto,                                    // «X.y()»
        _ => i.Texto,
    };

    private static string Clave(string traza, string a, string b, Tipo t, string nombre) => $"{traza}|{a}|{b}|{(int)t}|{nombre}";

    private void ProcesarFin(double tsFin, string traza, string a, string b, string escritor, string msg)
    {
        const string pet = "Finished processing request", fun = "Finished executing function ", env = "Received response of request: ";
        var d = DuracionRe().Match(msg);
        if (!d.Success)
        {
            return;
        }
        var dur = double.Parse(d.Groups["n"].Value, CultureInfo.InvariantCulture);
        var cuerpo = msg[..d.Index];
        Tipo tipo;
        string nombre;
        if (msg.StartsWith(pet, StringComparison.Ordinal))
        {
            tipo = Tipo.Peticion;
            nombre = "";
        }
        else if (msg.StartsWith(fun, StringComparison.Ordinal))
        {
            tipo = Tipo.Funcion;
            nombre = cuerpo[fun.Length..].Trim();
        }
        else if (msg.StartsWith(env, StringComparison.Ordinal))
        {
            tipo = Tipo.Envio;
            nombre = cuerpo[env.Length..].Trim();
        }
        else
        {
            return;
        }
        var clave = Clave(traza, a, b, tipo, nombre);
        Inicio? ini = null;
        if (_pendientes.TryGetValue(clave, out var cola) && cola.Count > 0)
        {
            ini = cola.Dequeue();
            if (cola.Count == 0)
            {
                _pendientes.Remove(clave);
            }
        }
        if (ini is null)
        {
            SinPareja++;
            ini = tipo switch
            {
                Tipo.Funcion => new Inicio(tsFin - dur / 1000, a, b, tipo, nombre, null, null, escritor),
                Tipo.Envio => new Inicio(tsFin - dur / 1000, a, b, tipo, nombre, MetodoUrlRe().Match(nombre).Groups["m"].Value, MetodoUrlRe().Match(nombre).Groups["u"].Value, escritor),
                _ => new Inicio(tsFin - dur / 1000, a, b, tipo, "", null, null, escritor),
            };
        }
        if (!DebeEmitir(ini))
        {
            return;
        }
        Publicar(ini, traza, tsFin, dur);
    }

    private bool DebeEmitir(Inicio i)
    {
        if (i.De == "Page")
        {
            return false;                                          // navegador->gate: lo da el access log de gate
        }
        var destino = Servicio(i.A);
        return i.Tipo switch
        {
            Tipo.Peticion => i.De == "Gate" && !(_snifferActivo && HttpPlano.Contains(destino)),
            _ => !(_snifferActivo && HttpPlano.Contains(destino)),
        };
    }

    // ------------------------------------------------------------------ eventos

    private static string Servicio(string abreviatura) => abreviatura switch
    {
        "Svcl" => "servicelayer",
        _ => abreviatura.ToLowerInvariant(),
    };

    private long? PuertoDe(string servicio)
    {
        if (_servicios.TryGetValue(servicio, out var s) && s.Ports.Count > 0)
        {
            return s.Ports[0];
        }
        return servicio switch { "servicelayer" => 50000, _ => null };
    }

    private void Publicar(Inicio i, string traza, double tsFin, double dur)
    {
        var servicio = Servicio(i.A);
        var puerto = PuertoDe(servicio);
        string metodo;
        string url;
        string? fn = null;
        switch (i.Tipo)
        {
            case Tipo.Funcion:
                metodo = i.Metodo ?? "CALL";
                url = i.Url is { Length: > 0 } ? PerfTraceMask.Url(i.Url) : i.Texto;
                fn = i.Texto;
                break;
            default:
                metodo = i.Metodo ?? "";
                url = PerfTraceMask.Url(i.Url ?? i.Texto);
                break;
        }
        var nota = $"Source: perf-trace of {i.Escritor} (log). Origin {i.De} is certain: the service itself writes it, it is not inferred. " +
                   "No headers, bodies or IPs (only the sniffer gives those).";
        if (fn is not null)
        {
            nota += $" Method: {fn}.";
        }
        var te = Math.Max(tsFin, i.Ts + dur / 1000);
        var ev = new Evento
        {
            ["id"] = _destino.NewId(), ["kind"] = "http", ["ts"] = i.Ts, ["te"] = te, ["state"] = "done",
            ["proto"] = Proto, ["method"] = metodo, ["url"] = url, ["status"] = null,
            ["req_size"] = null, ["res_size"] = null, ["dur"] = dur, ["ttfb"] = null,
            ["trace"] = traza, ["src"] = null, ["src_proc"] = i.De.ToLowerInvariant(), ["src_remote"] = false,
            ["dst"] = puerto is { } p ? $"{servicio}:{p}" : servicio, ["service"] = servicio, ["port"] = puerto, ["flow"] = null,
            ["source"] = Fuente, ["req_headers"] = new List<object?>(), ["res_headers"] = new List<object?>(),
            ["note"] = nota,
        };
        if (fn is not null)
        {
            ev["fn"] = fn;
        }
        AplicarErroresPrevios(ev, traza);
        _destino.Publish(ev);
        RegistrarParaErrores(ev, traza);
        Eventos++;
    }

    private void LimpiarPendientes(double ahora)
    {
        foreach (var (clave, cola) in _pendientes.ToList())
        {
            while (cola.Count > 0 && ahora - cola.Peek().Ts > ExpiraPendientes)
            {
                cola.Dequeue();
                SinPareja++;
            }
            if (cola.Count == 0)
            {
                _pendientes.Remove(clave);
            }
        }
    }

    // ------------------------------------------------------------------ ciclo de vida

    public void Iniciar()
    {
        if (_tarea is not null)
        {
            return;
        }
        _parada = new CancellationTokenSource();
        var ct = _parada.Token;
        _tarea = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                EscanearProtegido();
                try
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, ct);
    }

    /// <summary>Un barrido que nunca propaga una excepción: la anota en <see cref="UltimoError"/> y el seguimiento continúa.</summary>
    public void EscanearProtegido()
    {
        try
        {
            Escanear();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var mensaje = $"Failed to follow the perf-trace logs: {e.Message}";
            if (mensaje != UltimoError)
            {
                _registro(mensaje);
            }
            UltimoError = mensaje;
        }
    }

    public void Detener()
    {
        _parada?.Cancel();
        try
        {
            _tarea?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // cancelación esperada
        }
    }

    public void Dispose()
    {
        Detener();
        _parada?.Dispose();
    }
}
