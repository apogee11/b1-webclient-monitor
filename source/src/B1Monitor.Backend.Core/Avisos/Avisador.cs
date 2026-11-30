using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace B1Monitor.Backend.Core.Avisos;

/// <summary>Cambio de disponibilidad: <c>down</c> (servicio caído) o <c>up</c> (restablecido; <c>T1</c> = hora de vuelta).</summary>
public sealed record CambioDisp(string Tipo, long Id, string Detector, string K, string Svc, string Label, double T0, double T1);

/// <summary>Parametros fijos del aviso "High resource usage" (ADR 0008).</summary>
public static class HighUsage
{
    public const double Threshold = 90;
    public const double ResetBelow = 80;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(3);
    /// <summary>Sin muestras durante mas de esto = hueco: ni abre ni cierra episodios.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
}

/// <summary><paramref name="transitorio"/>: fallo de red/servidor que puede arreglarse solo (el Avisador reintenta una vez); credenciales o certificado, no.</summary>
public sealed class EnvioFallidoException(string mensaje, bool transitorio = false) : Exception(mensaje)
{
    public bool Transitorio { get; } = transitorio;
}

public interface IEnviadorCorreo
{
    /// <summary>Envía un correo de texto o lanza <see cref="EnvioFallidoException"/> con un motivo legible.</summary>
    Task EnviarAsync(SmtpAjustes smtp, IEnumerable<string> para, string asunto, string cuerpo);
}

/// <summary>
/// Convierte los cambios de disponibilidad en correos. Un correo por tanda (a todos los destinatarios con downtime) (un snapshot que tumba N servicios = 1 correo),
/// un reintento acotado si el fallo es transitorio (si no, se anota en el log y no se repite). Sin duplicados: <paramref name="marcar"/> es la marca persistente
/// (id de intervalo + tipo) que sobrevive a reinicios.
/// </summary>
public sealed class Avisador : IDisposable
{
    private readonly AvisosStore _avisos;
    private readonly IEnviadorCorreo _correo;
    private readonly Func<long, string, bool> _marcar;
    private readonly Func<long, bool> _caidaAvisada;
    private readonly Func<string, string> _servidor;
    private readonly Func<string> _nombre;
    private readonly Action<string> _log;
    private readonly Channel<IReadOnlyList<CambioDisp>> _cola = Channel.CreateUnbounded<IReadOnlyList<CambioDisp>>();
    private readonly Task _hilo;
    private readonly TimeSpan _espera;
    private readonly Func<string, string, bool> _usoAvisado;
    private readonly Action<string, string, bool> _usoMarcar;
    private readonly Dictionary<(string, string), (double? Desde, double Ultima)> _uso = [];
    private readonly object _usoLock = new();

    public Avisador(AvisosStore avisos, IEnviadorCorreo correo, Func<long, string, bool> marcar, Func<long, bool> caidaAvisada,
        Func<string, string> servidor, Action<string> log, TimeSpan? esperaReintento = null,
        Func<string, string, bool>? usoAvisado = null, Action<string, string, bool>? usoMarcar = null,
        Func<string>? nombre = null)
    {
        _nombre = nombre ?? (() => Settings.TituloDefecto);
        var mem = new HashSet<(string, string)>();
        _usoAvisado = usoAvisado ?? ((d, m) => mem.Contains((d, m)));
        _usoMarcar = usoMarcar ?? ((d, m, a) => { if (a) { mem.Add((d, m)); } else { mem.Remove((d, m)); } });
        (_avisos, _correo, _marcar, _caidaAvisada, _servidor, _log) = (avisos, correo, marcar, caidaAvisada, servidor, log);
        _espera = esperaReintento ?? TimeSpan.FromSeconds(5);
        _hilo = Task.Run(async () =>
        {
            await foreach (var tanda in _cola.Reader.ReadAllAsync())
            {
                await Procesar(tanda);
            }
        });
    }

    public void Encolar(IReadOnlyList<CambioDisp> cambios) => _cola.Writer.TryWrite(cambios);

    public async Task Procesar(IReadOnlyList<CambioDisp> cambios)
    {
        try
        {
            var smtp = _avisos.Smtp;
            var paraCaida = Para(d => d.Downtime);
            var paraUp = Para(d => d.Downtime && d.Recovery);
            foreach (var porDetector in cambios.GroupBy(c => (c.Detector, c.Tipo)))
            {
                // La marca se pone aunque no haya SMTP: lo que ya estaba caído al configurarlo no se avisa a posteriori.
                var nuevos = porDetector.Where(c => c.Tipo == "down" ? _marcar(c.Id, "down") : paraUp.Length > 0 && _caidaAvisada(c.Id) && _marcar(c.Id, "up")).ToList();
                var para = porDetector.Key.Tipo == "down" ? paraCaida : paraUp;
                if (nuevos.Count == 0 || smtp is null || para.Length == 0)
                {
                    continue;
                }
                var (asunto, cuerpo) = Redactar(porDetector.Key.Detector, porDetector.Key.Tipo, nuevos);
                await EnviarConUnReintento(smtp, para, asunto, cuerpo);
            }
        }
        catch (Exception e)
        {
            _log("Alerts: unexpected error: " + e.GetType().Name); // sin mensaje: podría arrastrar datos del SMTP
        }
    }

    private string[] Para(Func<Destinatario, bool> filtro) => [.. _avisos.Destinatarios.Where(filtro).Select(d => d.Email)];

    /// <summary>
    /// Una muestra de recursos (CPU y memoria de la maquina del detector, en %). Episodio por (servidor, metrica): se abre tras
    /// <see cref="HighUsage.Window"/> seguidos a >= umbral (el tiempo es el de las muestras) y se cierra al bajar de
    /// <see cref="HighUsage.ResetBelow"/>. Un hueco reinicia la ventana pero no cierra el episodio abierto. Nunca lanza.
    /// </summary>
    public async Task AlMuestra(string detector, double t, double cpu, double? mem)
    {
        try
        {
            foreach (var (metrica, v) in new[] { ("CPU", (double?)cpu), ("Memory", mem) })
            {
                if (v is null)
                {
                    continue;
                }
                var accion = DecidirUso(detector, metrica, t, v.Value);
                if (accion is not null)
                {
                    await EnviarUso(detector, metrica, v.Value, t, accion == "open");
                }
            }
        }
        catch (Exception e)
        {
            _log("Alerts: unexpected error: " + e.GetType().Name);
        }
    }

    private string? DecidirUso(string d, string m, double t, double v)
    {
        lock (_usoLock)
        {
            var (desde, ultima) = _uso.GetValueOrDefault((d, m), (null, double.MinValue));
            if (t <= ultima)
            {
                return null; // muestra repetida o atrasada
            }
            if (ultima != double.MinValue && t - ultima > HighUsage.MaxGap.TotalSeconds)
            {
                desde = null; // hueco: la ventana empieza de nuevo
            }
            string? accion = null;
            if (_usoAvisado(d, m))
            {
                if (v < HighUsage.ResetBelow)
                {
                    _usoMarcar(d, m, false);
                    desde = null;
                    accion = "close";
                }
            }
            else if (v >= HighUsage.Threshold)
            {
                desde ??= t;
                if (t - desde >= HighUsage.Window.TotalSeconds)
                {
                    _usoMarcar(d, m, true); // se marca antes de enviar: como mucho un aviso por episodio, aunque el envio falle
                    accion = "open";
                }
            }
            else
            {
                desde = null;
            }
            _uso[(d, m)] = (desde, t);
            return accion;
        }
    }

    private async Task EnviarUso(string detector, string metrica, double valor, double t, bool abre)
    {
        var smtp = _avisos.Smtp;
        var para = Para(x => x.HighUsage && (abre || x.Recovery));
        if (smtp is null || para.Length == 0)
        {
            return;
        }
        var srv = _servidor(detector);
        var pct = valor.ToString("0.#", CultureInfo.InvariantCulture);
        var asunto = $"[{_nombre()}] {(abre ? "High resource usage" : "Back to normal")}: {metrica} on {srv}";
        var cuerpo = abre
            ? $"Server: {srv}\nMetric: {metrica}\nValue: {pct}% (at or above {HighUsage.Threshold}% for {HighUsage.Window.TotalMinutes} min)\nTime: {Hora(t)}\n\nAutomatic alert from {_nombre()}."
            : $"Server: {srv}\nMetric: {metrica}\nValue: {pct}% (below {HighUsage.ResetBelow}%)\nTime: {Hora(t)}\n\nAutomatic alert from {_nombre()}.";
        await EnviarConUnReintento(smtp, para, asunto, cuerpo);
    }

    // Un único reintento tras una pausa corta y solo si el fallo parece transitorio (red/servidor); credenciales o TLS no se reintentan.
    private async Task EnviarConUnReintento(SmtpAjustes smtp, string[] para, string asunto, string cuerpo)
    {
        for (var intento = 1; ; intento++)
        {
            try
            {
                await _correo.EnviarAsync(smtp, para, asunto, cuerpo);
                return;
            }
            catch (EnvioFallidoException e)
            {
                if (e.Transitorio && intento == 1)
                {
                    await Task.Delay(_espera);
                    continue;
                }
                _log($"Alert not sent: {e.Message}");
                return;
            }
        }
    }

    internal (string Asunto, string Cuerpo) Redactar(string detector, string tipo, List<CambioDisp> items)
    {
        var srv = _servidor(detector);
        var caida = tipo == "down";
        var asunto = $"[{_nombre()}] {(caida ? "DOWN" : "Restored")}: " +
                     (items.Count == 1 ? $"{items[0].Label} on {srv}" : $"{items.Count} services on {srv}");
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Server: {srv}\n\n");
        foreach (var c in items)
        {
            var etiqueta = c.Label.Length > 0 ? c.Label : c.K;
            sb.Append(caida
                ? $"- {etiqueta}: down since {Hora(c.T0)}\n"
                : $"- {etiqueta}: restored at {Hora(c.T1)} (down for {Duracion(c.T1 - c.T0)})\n");
        }
        sb.Append('\n').Append("Automatic alert from ").Append(_nombre()).Append('.');
        return (asunto, sb.ToString());
    }

    private static string Hora(double t) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).ToLocalTime().ToString("yyyy-MM-dd HH:mm '(UTC'zzz')'", CultureInfo.InvariantCulture);

    private static string Duracion(double s)
    {
        var d = TimeSpan.FromSeconds(Math.Max(0, s));
        return d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{d.Seconds} s";
    }

    public void Dispose()
    {
        _cola.Writer.TryComplete();
        _hilo.Wait(TimeSpan.FromSeconds(3));
    }
}
