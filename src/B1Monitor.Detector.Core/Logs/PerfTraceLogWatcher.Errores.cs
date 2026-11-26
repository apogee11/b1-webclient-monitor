using System.Text.RegularExpressions;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Core.Logs;

/// <summary>
/// Errores de Service Layer (ADR 0005). El <c>perf-trace</c> de una llamada Feign a Service Layer que FALLA es idéntico al de una
/// que va bien (<c>Finished executing function X in [ N ]ms</c>: no hay estado ni código). El fallo solo queda en el log normal
/// del servicio (<c>tcli-AAAA-MM-DD-N.log</c>, <c>auth-...</c>) como una excepción:
/// <code>
/// 2026-11-18 16:21:21.254 [] ERROR 7972 11555 --- [0.1-9902-exec-2] c.s.b1.web.core.WebExceptionHandler  : exception
/// java.lang.reflect.UndeclaredThrowableException
///     at jdk.proxy2/jdk.proxy2.$Proxy169.all(Unknown Source)
/// Caused by: com.sap.b1.svcl.client.ServiceLayerException: &lt;mensaje de SAP, en el idioma del usuario&gt;
/// </code>
/// La traza de la cabecera va <b>vacía</b> (<c>[]</c>): se pierde al tratar la excepción. Por eso se une a la petición por el
/// <b>hilo</b>: la línea <c>CommonsRequestLoggingFilter : Before request [...]</c> del mismo hilo sí lleva la traza, y la de
/// «After request» la libera. Si alguna vez el error trae traza, se usa tal cual. Se marca <c>err_via</c> = «traza» o «hilo»
/// (inferido por hilo + hora, no observado directamente). El código HTTP de Service Layer no se escribe en ningún log: solo hay
/// el texto de SAP (y, si lo trae, el código «(-NNNN)»). Solo lee.
/// </summary>
public sealed partial class PerfTraceLogWatcher
{
    private const double ExpiraErrores = 60;
    private const double ExpiraRecientes = 120;
    private const double CercaniaErrorS = 0.5;

    [GeneratedRegex(@"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<trace>[0-9a-fA-F]{32})?\] +(?<lvl>[A-Z]+) +\d+ +\d+ --- \[(?<th>[^\]]*)\] (?<lg>\S+) +: (?<msg>.*)$")]
    private static partial Regex CabezaSvcRe();

    [GeneratedRegex(@"^(?<svc>tcli|auth)-\d{4}-\d{2}-\d{2}-\d+\.log$", RegexOptions.IgnoreCase)]
    private static partial Regex FicheroSvcRe();

    [GeneratedRegex(@"^(?:Caused by: )?(?<c>[A-Za-z_][\w.$]*(?:Exception|Error))(?::\s?(?<m>.*))?$")]
    private static partial Regex ExcepcionRe();

    [GeneratedRegex(@"\$Proxy\d+\.(?<m>\w+)\(Unknown Source\)")]
    private static partial Regex ProxyRe();

    [GeneratedRegex(@"\((?<c>-?\d{1,6})\)\s*\.?\s*$")]
    private static partial Regex CodigoRe();

    private sealed class ErrorEnCurso
    {
        public double Ts { get; init; }

        public string? Traza { get; init; }

        public required string Hilo { get; init; }

        public string? Primera { get; set; }

        public List<string> Causas { get; } = new();

        public string? Proxy { get; set; }
    }

    private sealed class EstadoSvc
    {
        public required ColaFichero Cola { get; init; }

        public required string Servicio { get; init; }

        public Dictionary<string, (string Traza, double Ts)> Hilos { get; } = new(StringComparer.Ordinal);

        public ErrorEnCurso? Actual { get; set; }

        public double ActualDesde { get; set; }
    }

    private sealed class ErrorSvc
    {
        public required double Ts { get; init; }

        public required string Traza { get; init; }

        public required string Via { get; init; }

        public required string Hilo { get; init; }

        public required string Servicio { get; init; }

        public required bool EsSl { get; init; }

        public required string Corto { get; init; }

        public required string Mensaje { get; init; }

        public string? Metodo { get; init; }

        public double Visto { get; init; }

        public bool Aplicado { get; set; }

        public bool SlAplicado { get; set; }
    }

    private readonly Dictionary<string, EstadoSvc> _ficherosSvc = new();
    private readonly Dictionary<string, List<ErrorSvc>> _errores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(Evento Ev, double Visto)>> _recientes = new(StringComparer.Ordinal);

    /// <summary>Eventos marcados con <c>err</c>.</summary>
    public long ErroresMarcados { get; private set; }

    /// <summary>Errores del log que no se pudieron unir a ninguna petición (sin traza y sin petición abierta en ese hilo): no se marca nada.</summary>
    public long ErroresSinTraza { get; private set; }

    /// <summary>Errores con traza que no encontraron ninguna llamada compatible antes de caducar.</summary>
    public long ErroresSinEvento { get; private set; }

    // ------------------------------------------------------------------ ficheros

    private void EscanearErrores(double ahora)
    {
        if (!_opc.Errors || !Directory.Exists(_carpeta))
        {
            return;
        }
        var corte = ahora - VentanaHoras * 3600;
        foreach (var ruta in Directory.EnumerateFiles(_carpeta, "*.log"))
        {
            var m = FicheroSvcRe().Match(Path.GetFileName(ruta));
            if (!m.Success || _ficherosSvc.ContainsKey(ruta))
            {
                continue;
            }
            try
            {
                var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(ruta)).ToUnixTimeMilliseconds() / 1000.0;
                if (mtime < corte)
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
                _ficherosSvc[ruta] = new EstadoSvc { Cola = cola, Servicio = m.Groups["svc"].Value.ToLowerInvariant() };
            }
            catch (IOException)
            {
                // desapareció entre el listado y el acceso
            }
        }
        foreach (var f in _ficherosSvc.Values.ToList())
        {
            foreach (var linea in f.Cola.LeerLineas())
            {
                AlimentarLineaSvc(f, linea);
            }
            if (f.Actual is not null && ahora - f.ActualDesde >= 1.0)
            {
                CerrarErrorSvc(f);
            }
        }
    }

    private void AlimentarLineaSvc(EstadoSvc f, string linea)
    {
        if (InicioEntradaRe().IsMatch(linea))
        {
            CerrarErrorSvc(f);
            var m = CabezaSvcRe().Match(linea);
            if (!m.Success || AnalizarHora(m.Groups["ts"].Value) is not { } ts)
            {
                return;
            }
            var hilo = m.Groups["th"].Value;
            var traza = m.Groups["trace"].Success ? m.Groups["trace"].Value.ToLowerInvariant() : null;
            var nivel = m.Groups["lvl"].Value;
            if (nivel == "ERROR")
            {
                if (_primerEscaneo && ts < _corteBackfill)
                {
                    return;
                }
                f.Actual = new ErrorEnCurso { Ts = ts, Traza = traza, Hilo = hilo };
                f.ActualDesde = _reloj();
            }
            else if (m.Groups["lg"].Value.EndsWith("CommonsRequestLoggingFilter", StringComparison.Ordinal))
            {
                var msg = m.Groups["msg"].Value;
                if (msg.StartsWith("Before request", StringComparison.Ordinal) && traza is not null)
                {
                    f.Hilos[hilo] = (traza, ts);
                }
                else if (msg.StartsWith("After request", StringComparison.Ordinal))
                {
                    f.Hilos.Remove(hilo);
                }
            }
            return;
        }
        if (f.Actual is not { } e)
        {
            return;
        }
        f.ActualDesde = _reloj();
        var t = linea.TrimEnd('\r');
        if (e.Primera is null && t.Length > 0 && !t.StartsWith('\t') && !t.StartsWith(' '))
        {
            e.Primera = t;
        }
        else if (t.StartsWith("Caused by: ", StringComparison.Ordinal))
        {
            if (e.Causas.Count < 8)
            {
                e.Causas.Add(t);
            }
        }
        else if (e.Proxy is null && ProxyRe().Match(t) is { Success: true } p)
        {
            e.Proxy = p.Groups["m"].Value;
        }
    }

    private void CerrarErrorSvc(EstadoSvc f)
    {
        if (f.Actual is not { } e)
        {
            return;
        }
        f.Actual = null;
        ResolverError(f, e);
    }

    private void ResolverError(EstadoSvc f, ErrorEnCurso e)
    {
        var candidatos = new List<(string Clase, string? Msg)>();
        foreach (var l in new[] { e.Primera }.Concat(e.Causas))
        {
            if (l is not null && ExcepcionRe().Match(l) is { Success: true } x)
            {
                candidatos.Add((x.Groups["c"].Value, x.Groups["m"].Success ? x.Groups["m"].Value : null));
            }
        }
        if (candidatos.Count == 0)
        {
            return;                                                // un ERROR sin excepción: no es lo que se busca
        }
        string traza;
        string via;
        if (e.Traza is { Length: > 0 } t)
        {
            traza = t;
            via = "traza";
        }
        else if (f.Hilos.TryGetValue(e.Hilo, out var h) && e.Ts - h.Ts is >= -1 and <= 600)
        {
            traza = h.Traza;
            via = "hilo";
        }
        else
        {
            ErroresSinTraza++;                                     // p. ej. el exportador OTLP (hilo propio, sin petición): no se inventa
            return;
        }
        var sl = candidatos.FirstOrDefault(c => c.Clase.EndsWith("ServiceLayerException", StringComparison.Ordinal));
        var esSl = sl.Clase is not null;
        var raiz = candidatos[^1].Clase;
        var simple = raiz[(raiz.LastIndexOf('.') + 1)..];
        string corto;
        string mensaje;
        if (esSl)
        {
            var msg = PerfTraceMask.Mensaje(sl.Msg);
            var cod = CodigoRe().Match(sl.Msg ?? "");
            corto = cod.Success ? $"Service Layer {cod.Groups["c"].Value}" : "Service Layer";
            mensaje = msg;
        }
        else
        {
            corto = $"{f.Servicio}: {simple}";
            mensaje = raiz;                                        // solo la clase: el mensaje puede llevar el valor que escribió el usuario
        }
        var er = new ErrorSvc
        {
            Ts = e.Ts, Traza = traza, Via = via, Hilo = e.Hilo, Servicio = f.Servicio, EsSl = esSl, Corto = corto, Mensaje = mensaje,
            Metodo = esSl ? e.Proxy : null, Visto = _reloj(),
        };
        if (!_errores.TryGetValue(traza, out var lista))
        {
            _errores[traza] = lista = new List<ErrorSvc>();
        }
        lista.Add(er);
        if (_recientes.TryGetValue(traza, out var evs))
        {
            // de las llamadas a Service Layer compatibles solo se marca la más reciente (la que acaba justo antes del error)
            var candidatas = evs.Select(x => x.Ev).Where(ev => Compatible(ev, er)).ToList();
            var ultima = candidatas.Where(ev => ev.Texto("service") == "servicelayer").OrderByDescending(ev => ev.Real("te")).FirstOrDefault();
            foreach (var ev in candidatas)
            {
                if ((ev.Texto("service") != "servicelayer" || ev == ultima) && AplicarError(ev, er))
                {
                    _destino.Publish(ev);                          // misma id: actualización (rev+1)
                }
            }
        }
    }

    /// <summary>¿Corresponde este error a esta llamada/petición? (sin tocar nada)</summary>
    private static bool Compatible(Evento ev, ErrorSvc er)
    {
        if (ev.ContainsKey("err"))
        {
            return false;
        }
        var svc = ev.Texto("service");
        var src = ev.Texto("src_proc");
        var te = ev.Real("te") ?? 0;
        var ts = ev.Real("ts") ?? 0;
        var esSvcl = svc == "servicelayer" && src == er.Servicio;
        var esPeticion = svc == er.Servicio && src == "gate";
        if (esSvcl)
        {
            if (!er.EsSl || er.Ts - te is < -0.5 or > CercaniaErrorS)
            {
                return false;
            }
            if (er.Metodo is { Length: > 0 } mt && ev.Texto("fn") is { } fn && !fn.Contains("." + mt + "(", StringComparison.Ordinal))
            {
                return false;                                      // la pila nombra otra función Feign
            }
        }
        else if (esPeticion)
        {
            if (er.Ts < ts - 0.5 || er.Ts > te + 0.5)
            {
                return false;
            }
        }
        else
        {
            return false;
        }
        return true;
    }

    /// <summary>Marca el evento si el error le corresponde (una sola vez por evento). Devuelve si lo marcó.</summary>
    private bool AplicarError(Evento ev, ErrorSvc er)
    {
        if (!Compatible(ev, er))
        {
            return false;
        }
        var svc = ev.Texto("service");
        var src = ev.Texto("src_proc");
        var esSvcl = svc == "servicelayer" && src == er.Servicio;
        if (esSvcl && er.SlAplicado)
        {
            return false;
        }
        er.SlAplicado |= esSvcl;
        ev["err"] = er.Corto;
        ev["err_msg"] = er.Mensaje;
        ev["err_via"] = er.Via;
        var nota = er.Via == "traza"
            ? $" ERROR: read from the {er.Servicio} log (the error line carries the trace)."
            : $" ERROR inferred by thread: the {er.Servicio} error log has no trace; matched by thread '{er.Hilo}' (request open on that thread, " +
              "with the trace from its 'Before request' line) and by time.";
        if (er.EsSl)
        {
            nota += " The Service Layer HTTP code is not logged anywhere: only the SAP text.";
            if (esSvcl && er.Metodo is not null)
            {
                nota += $" Call chosen by the stack method ({er.Metodo}).";
            }
        }
        ev["note"] = (ev.Texto("note") ?? "") + nota;
        er.Aplicado = true;
        ErroresMarcados++;
        return true;
    }

    /// <summary>Antes de publicar un evento nuevo: aplica los errores de su traza que ya se habían leído (el log de errores llegó antes).</summary>
    private void AplicarErroresPrevios(Evento ev, string traza)
    {
        if (_opc.Errors && _errores.TryGetValue(traza, out var lista))
        {
            foreach (var er in lista)
            {
                if (AplicarError(ev, er))
                {
                    break;
                }
            }
        }
    }

    /// <summary>Tras publicar: recuerda las llamadas que un error posterior podría marcar.</summary>
    private void RegistrarParaErrores(Evento ev, string traza)
    {
        if (!_opc.Errors)
        {
            return;
        }
        var svc = ev.Texto("service");
        var src = ev.Texto("src_proc");
        var relevante = (svc == "servicelayer" && src is "tcli" or "auth") || (src == "gate" && svc is "tcli" or "auth");
        if (!relevante)
        {
            return;
        }
        if (!_recientes.TryGetValue(traza, out var l))
        {
            _recientes[traza] = l = new List<(Evento, double)>();
        }
        l.Add((ev, _reloj()));
    }

    private void LimpiarErrores(double ahora)
    {
        foreach (var (traza, lista) in _errores.ToList())
        {
            lista.RemoveAll(e =>
            {
                var caduca = ahora - e.Visto > ExpiraErrores;
                if (caduca && !e.Aplicado)
                {
                    ErroresSinEvento++;
                }
                return caduca;
            });
            if (lista.Count == 0)
            {
                _errores.Remove(traza);
            }
        }
        foreach (var (traza, lista) in _recientes.ToList())
        {
            lista.RemoveAll(x => ahora - x.Visto > ExpiraRecientes);
            if (lista.Count == 0)
            {
                _recientes.Remove(traza);
            }
        }
    }

    private void VaciarErrores()
    {
        foreach (var f in _ficherosSvc.Values)
        {
            CerrarErrorSvc(f);
        }
    }

    /// <summary>Procesa un bloque (líneas separadas por <c>\n</c>) como si fuera de <c>tcli-*.log</c> o <c>auth-*.log</c>. Para pruebas.</summary>
    public void ProcesarLineaServicio(string servicio, string bloque)
    {
        var clave = "<prueba>" + servicio;
        if (!_ficherosSvc.TryGetValue(clave, out var f))
        {
            _ficherosSvc[clave] = f = new EstadoSvc { Cola = new ColaFichero { Ruta = "" }, Servicio = servicio.ToLowerInvariant() };
        }
        foreach (var l in bloque.Split('\n'))
        {
            AlimentarLineaSvc(f, l.TrimEnd('\r'));
        }
        CerrarErrorSvc(f);
    }
}
