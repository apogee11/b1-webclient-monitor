namespace B1Monitor.Detector.Core.Http;

/// <summary>
/// Parser HTTP/1.x incremental de UN sentido de una conexión (peticiones o respuestas), sobre bytes ya reensamblados.
/// Port fiel de la clase <c>Side</c> del detector Python: keep-alive, Content-Length, chunked, hasta-cierre,
/// 1xx/204/304/HEAD, resincronización tras un hueco o al empezar a mitad de mensaje. No es seguro entre hilos.
/// </summary>
public sealed class HttpSide
{
    private enum Estado { Cabecera, Cuerpo }

    private enum Modo { Ninguno, Longitud, Chunked, HastaCierre }

    private const int MaxCabecera = 256 * 1024;
    private const int MaxChunkedPendiente = 64 * 1024 * 1024;
    private const int ColaResincronizacion = 64;

    private readonly bool _esPeticion;
    private readonly int _maxBody;
    private readonly Action<HttpMsg> _onMsg;

    // Búfer pendiente = _buf[_ini.._fin]; se consume avanzando _ini (sin recortar el arreglo en cada paso).
    private byte[] _buf = new byte[4096];
    private int _ini;
    private int _fin;

    private double? _primerTs;
    private Estado _estado = Estado.Cabecera;
    private Modo _modo = Modo.Ninguno;
    private bool _hayMensaje;
    private string _start = "";
    private List<KeyValuePair<string, string>> _hdrs = [];
    private double _tsStart;
    private long _restante;
    private byte[] _cuerpo = [];
    private int _cuerpoLen;
    private long _cuerpoSize;
    private bool _resyncPendiente;
    private readonly List<(int Off, int Len)> _segs = [];

    /// <param name="isRequest">Cierto si este sentido lleva peticiones (cliente a servidor); falso si lleva respuestas.</param>
    /// <param name="maxBody">Máximo de bytes de cuerpo que se conservan por mensaje.</param>
    /// <param name="onMsg">Se llama (síncronamente, dentro de <see cref="Feed"/>/<see cref="Close"/>) con cada mensaje completo.</param>
    public HttpSide(bool isRequest, int maxBody, Action<HttpMsg> onMsg)
    {
        _esPeticion = isRequest;
        _maxBody = maxBody;
        _onMsg = onMsg;
    }

    /// <summary>Tras un Upgrade (p. ej. WebSocket) se deja de parsear HTTP. Se puede poner desde <c>onMsg</c>.</summary>
    public bool Dead { get; set; }

    /// <summary>Método de la petición a la que responde este sentido (<c>HEAD</c> ⇒ respuesta sin cuerpo).</summary>
    public string? MethodForRes { get; set; }

    /// <summary>Bytes recibidos y aún sin consumir.</summary>
    public int PendingLength => _fin - _ini;

    /// <summary>Extrae y vacía los bytes pendientes (el motor los necesita al pasar a WebSocket; es <c>side.buf</c> del Python).</summary>
    public byte[] TakePending()
    {
        var r = _buf.AsSpan(_ini, _fin - _ini).ToArray();
        _ini = _fin = 0;
        return r;
    }

    /// <summary>Se perdieron datos: descarta lo parcial y busca el siguiente mensaje.</summary>
    public void Gap()
    {
        _ini = _fin = 0;
        _estado = Estado.Cabecera;
        _hayMensaje = false;
        _resyncPendiente = true;
    }

    /// <summary>Añade bytes (<paramref name="ts"/> = instante de llegada) y emite los mensajes que se completen.</summary>
    public void Feed(ReadOnlySpan<byte> data, double ts)
    {
        if (Dead)
        {
            return;
        }
        if (_fin == _ini)
        {
            _primerTs = ts;
        }
        Anadir(data);
        while (!Dead && Paso(ts))
        {
        }
    }

    /// <summary>Fin de conexión: cierra las respuestas «hasta cierre».</summary>
    public void Close(double ts)
    {
        if (_estado == Estado.Cuerpo && _hayMensaje && _modo == Modo.HastaCierre)
        {
            Terminar(ts);
        }
    }

    private void Anadir(ReadOnlySpan<byte> data)
    {
        if (_ini == _fin)
        {
            _ini = _fin = 0;
        }
        if (_fin + data.Length > _buf.Length)
        {
            var pendiente = _fin - _ini;
            if (pendiente + data.Length > _buf.Length)
            {
                var nuevo = new byte[Math.Max(_buf.Length * 2, pendiente + data.Length)];
                _buf.AsSpan(_ini, pendiente).CopyTo(nuevo);
                _buf = nuevo;
            }
            else
            {
                Buffer.BlockCopy(_buf, _ini, _buf, 0, pendiente);
            }
            _ini = 0;
            _fin = pendiente;
        }
        data.CopyTo(_buf.AsSpan(_fin));
        _fin += data.Length;
    }

    private ReadOnlySpan<byte> Pendiente => _buf.AsSpan(_ini, _fin - _ini);

    private void Consumir(int n) => _ini += n;

    private bool EmpiezaBien(ReadOnlySpan<byte> b) => _esPeticion ? HttpDetect.LooksHttpRequest(b) : HttpDetect.LooksHttpResponse(b);

    private bool Resincronizar()
    {
        var p = Pendiente;
        if (EmpiezaBien(p))
        {
            _resyncPendiente = false;
            return true;
        }
        var m = _esPeticion ? HttpDetect.FindRequest(p) : HttpDetect.FindResponse(p);
        if (m >= 0)
        {
            Consumir(m);
            _resyncPendiente = false;
            return true;
        }
        if (p.Length > ColaResincronizacion)
        {
            Consumir(p.Length - ColaResincronizacion);
        }
        return false;
    }

    private bool Paso(double ts)
    {
        if (_estado == Estado.Cabecera)
        {
            return PasoCabecera(ts);
        }
        return _estado == Estado.Cuerpo && PasoCuerpo(ts);
    }

    private bool PasoCabecera(double ts)
    {
        if (PendingLength == 0)
        {
            return false;
        }
        if (_resyncPendiente || !EmpiezaBien(Pendiente))
        {
            if (PendingLength < 16 && !_resyncPendiente)
            {
                return false;
            }
            if (!Resincronizar())
            {
                return false;
            }
        }
        var i = Pendiente.IndexOf("\r\n\r\n"u8);
        if (i < 0)
        {
            if (PendingLength > MaxCabecera)
            {
                _ini = _fin = 0;
            }
            return false;
        }
        var (start, hdrs) = HttpHeaders.ParseHead(Pendiente[..i]);
        Consumir(i + 4);
        _start = start;
        _hdrs = hdrs;
        _tsStart = _primerTs is { } p && p != 0 ? p : ts;
        _hayMensaje = true;
        _cuerpoLen = 0;
        _cuerpoSize = 0;
        var status = 0;
        if (!_esPeticion)
        {
            status = EstadoDe(start);
        }
        var te = (HttpHeaders.Get(hdrs, "transfer-encoding") ?? "").ToLowerInvariant();
        var cl = HttpHeaders.Get(hdrs, "content-length");
        if (!_esPeticion && status is >= 100 and < 200 and not 101)
        {
            _hayMensaje = false;
            _primerTs = ts;
            return true; // 100-continue: se ignora
        }
        if (!_esPeticion && (status is 101 or 204 or 304 || MethodForRes == "HEAD"))
        {
            _modo = Modo.Ninguno;
        }
        else if (te.Contains("chunked", StringComparison.Ordinal))
        {
            _modo = Modo.Chunked;
        }
        else if (cl is not null && TryLongitud(HttpHeaders.StripPy(cl), out var n))
        {
            _modo = n == 0 ? Modo.Ninguno : Modo.Longitud;
            _restante = n;
        }
        else
        {
            _modo = _esPeticion ? Modo.Ninguno : Modo.HastaCierre;
        }
        _estado = Estado.Cuerpo;
        return true;
    }

    /// <summary>Código de la línea de estado: segundo campo separado por espacios, 0 si no es un entero.</summary>
    private static int EstadoDe(string start)
    {
        var partes = start.Split(' ', 3);
        if (partes.Length < 2)
        {
            return 0;
        }
        var t = HttpHeaders.StripPy(partes[1]);
        return t.Length > 0 && t.All(static c => c is >= '0' and <= '9') && int.TryParse(t, out var v) ? v : 0;
    }

    /// <summary>Solo dígitos ASCII (el Python usa <c>isdigit</c>); desborda hacia <c>long.MaxValue</c>.</summary>
    private static bool TryLongitud(string s, out long n)
    {
        n = 0;
        if (s.Length == 0)
        {
            return false;
        }
        foreach (var c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
            var d = c - '0';
            n = n > (long.MaxValue - d) / 10 ? long.MaxValue : (n * 10) + d;
        }
        return true;
    }

    private bool PasoCuerpo(double ts)
    {
        switch (_modo)
        {
            case Modo.Ninguno:
                return Terminar(ts);
            case Modo.Longitud:
                var toma = (int)Math.Min(_restante, PendingLength);
                if (toma > 0)
                {
                    Agregar(_buf.AsSpan(_ini, toma));
                    Consumir(toma);
                    _restante -= toma;
                }
                return _restante == 0 && Terminar(ts);
            case Modo.Chunked:
                _segs.Clear();
                var est = HttpBody.ScanChunked(Pendiente, _segs, out var usado);
                if (est == ChunkedEstado.Incompleto)
                {
                    if (PendingLength > MaxChunkedPendiente)
                    {
                        _ini = _fin = 0;
                    }
                    return false;
                }
                foreach (var (off, len) in _segs)
                {
                    Agregar(_buf.AsSpan(_ini + off, len));
                }
                Consumir(usado);
                return Terminar(ts);
            case Modo.HastaCierre:
                if (PendingLength > 0)
                {
                    Agregar(Pendiente);
                    _ini = _fin = 0;
                }
                return false;
            default:
                return false;
        }
    }

    private void Agregar(ReadOnlySpan<byte> b)
    {
        _cuerpoSize += b.Length;
        var hueco = _maxBody - _cuerpoLen;
        if (hueco <= 0)
        {
            return;
        }
        var n = Math.Min(hueco, b.Length);
        if (_cuerpoLen + n > _cuerpo.Length)
        {
            Array.Resize(ref _cuerpo, (int)Math.Min(_maxBody, Math.Max((long)_cuerpo.Length * 2, Math.Max(256, _cuerpoLen + n))));
        }
        b[..n].CopyTo(_cuerpo.AsSpan(_cuerpoLen));
        _cuerpoLen += n;
    }

    private bool Terminar(double ts)
    {
        var msg = new HttpMsg(_start, _hdrs, _cuerpo.AsSpan(0, _cuerpoLen).ToArray(), _cuerpoSize, _cuerpoSize > _cuerpoLen, _tsStart, ts);
        _hayMensaje = false;
        _estado = Estado.Cabecera;
        if (PendingLength == 0)
        {
            _primerTs = null;
        }
        _onMsg(msg);
        return true;
    }
}
