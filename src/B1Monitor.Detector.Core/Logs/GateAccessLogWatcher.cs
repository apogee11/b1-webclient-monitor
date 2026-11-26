using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Capture;

namespace B1Monitor.Detector.Core.Logs;

/// <summary>
/// Seguimiento (tail) del access log de gate (<c>gate-access-*.log</c>) -&gt; eventos HTTP del lado navegador-&gt;gate.
/// Solo lee esos ficheros. La hora del log tiene resolución de 1 s y se escribe al terminar la petición: si la línea es
/// reciente (|ahora - (ts+dur)| &lt; 6 s) se toma <c>ts = ahora - 0,2 - dur</c>. Primer escaneo: desde el final de cada fichero.
/// </summary>
public sealed partial class GateAccessLogWatcher : IDisposable
{
    public const double VentanaHoras = 36;
    public const int TrozoMaximo = ColaFichero.TrozoMaximo;

    [GeneratedRegex(@"AccessLog - (?<ip>\S+) - (?<user>\S+) \[(?<t>[^\]]+)\] ""(?<m>\S+) (?<url>\S+) (?<proto>[^""]+)"" (?<status>\d{3}) (?<size>\S+) (?<dur>\d+)")]
    private static partial Regex AccessRe();

    [GeneratedRegex(@"^\S+ \S+\s+\[([0-9a-f]{32})\]")]
    private static partial Regex TraceRe();

    private readonly IEventSink _destino;
    private readonly string _carpeta;
    private readonly Func<double> _reloj;
    private readonly Dictionary<string, ColaFichero> _colas = new();
    private readonly Action<string> _registro;
    private bool _primerEscaneo = true;
    private CancellationTokenSource? _parada;
    private Task? _tarea;

    public GateAccessLogWatcher(IEventSink destino, string carpetaLogs, Func<double>? reloj = null, Action<string>? registro = null)
    {
        _registro = registro ?? (_ => { });
        _destino = destino;
        _carpeta = carpetaLogs;
        _reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
    }

    public int NumFicheros => _colas.Count;

    /// <summary>Último fallo inesperado de un barrido, o <c>null</c>.</summary>
    public string? UltimoError { get; private set; }

    /// <summary>Un barrido: descubre ficheros recientes y procesa las líneas nuevas.</summary>
    public void Escanear()
    {
        if (!Directory.Exists(_carpeta))
        {
            return;
        }
        var corte = _reloj() - VentanaHoras * 3600;
        foreach (var ruta in Directory.EnumerateFiles(_carpeta, "gate-access-*.log"))
        {
            try
            {
                var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(ruta)).ToUnixTimeMilliseconds() / 1000.0;
                if (mtime < corte)
                {
                    continue;
                }
                if (!_colas.ContainsKey(ruta))
                {
                    _colas[ruta] = new ColaFichero { Ruta = ruta, Pos = _primerEscaneo ? new FileInfo(ruta).Length : 0 };
                }
            }
            catch (IOException)
            {
                // el fichero desapareció entre el listado y el acceso
            }
        }
        _primerEscaneo = false;
        foreach (var cola in _colas.Values.ToList())
        {
            foreach (var linea in cola.LeerLineas())
            {
                ProcesarLinea(linea);
            }
        }
    }

    public void ProcesarLinea(string linea)
    {
        var m = AccessRe().Match(linea);
        if (!m.Success)
        {
            return;
        }
        var ahora = _reloj();
        var ts = AnalizarHora(m.Groups["t"].Value) ?? ahora;
        var dur = double.Parse(m.Groups["dur"].Value, CultureInfo.InvariantCulture);
        if (Math.Abs(ahora - (ts + dur / 1000)) < 6)
        {
            ts = ahora - 0.2 - dur / 1000;
        }
        var tm = TraceRe().Match(linea);
        var tam = m.Groups["size"].Value;
        object? size = tam.Length > 0 && tam.All(char.IsAsciiDigit) ? long.Parse(tam, CultureInfo.InvariantCulture) : null;
        var ev = new Evento
        {
            ["id"] = _destino.NewId(), ["kind"] = "http", ["ts"] = ts, ["te"] = ts + dur / 1000, ["state"] = "done",
            ["proto"] = "HTTPS (access log)", ["method"] = m.Groups["m"].Value, ["url"] = m.Groups["url"].Value,
            ["status"] = long.Parse(m.Groups["status"].Value, CultureInfo.InvariantCulture),
            ["req_size"] = null, ["res_size"] = size, ["dur"] = dur, ["ttfb"] = null,
            ["trace"] = tm.Success ? tm.Groups[1].Value : null, ["src"] = m.Groups["ip"].Value, ["src_proc"] = null,
            ["src_remote"] = true, ["dst"] = "gate:4433", ["service"] = "gate", ["port"] = 4433L, ["flow"] = null,
            ["source"] = "gate-access-log", ["req_headers"] = new List<object?>(), ["res_headers"] = new List<object?>(),
            ["note"] = "Entry to the gate over TLS: only what the access log records (no headers or body). " +
                       "Approximate time: the log only has whole seconds (log time: " + m.Groups["t"].Value + ").",
        };
        _destino.Publish(ev);
    }

    /// <summary>«dd/MMM/yyyy:HH:mm:ss +ZZZZ» (también «+HH:MM» y «Z») -&gt; epoch en segundos; null si no se entiende.</summary>
    public static double? AnalizarHora(string texto)
    {
        var partes = texto.Split(' ');
        if (partes.Length != 2)
        {
            return null;
        }
        if (!DateTime.TryParseExact(partes[0], "d/MMM/yyyy:H:m:s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }
        var z = partes[1];
        TimeSpan desfase;
        if (z == "Z")
        {
            desfase = TimeSpan.Zero;
        }
        else if (z.Length >= 5 && (z[0] is '+' or '-'))
        {
            var cuerpo = z[1..].Replace(":", "", StringComparison.Ordinal);
            if (cuerpo.Length is not (4 or 6) || !cuerpo.All(char.IsAsciiDigit))
            {
                return null;
            }
            desfase = new TimeSpan(int.Parse(cuerpo[..2], CultureInfo.InvariantCulture), int.Parse(cuerpo[2..4], CultureInfo.InvariantCulture),
                cuerpo.Length == 6 ? int.Parse(cuerpo[4..6], CultureInfo.InvariantCulture) : 0);
            if (z[0] == '-')
            {
                desfase = -desfase;
            }
        }
        else
        {
            return null;
        }
        return new DateTimeOffset(local, desfase).ToUnixTimeMilliseconds() / 1000.0;
    }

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

    /// <summary>
    /// Un barrido que nunca propaga una excepción (como <c>logtail.py</c>): la anota en <see cref="UltimoError"/> y en el
    /// registro y el seguimiento continúa en el siguiente barrido.
    /// </summary>
    public void EscanearProtegido()
    {
        try
        {
            Escanear();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var mensaje = $"Failed to follow the gate access log: {e.Message}";
            if (mensaje != UltimoError)
            {
                _registro(mensaje);       // un fallo persistente se anota una vez, no cada 0,4 s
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
