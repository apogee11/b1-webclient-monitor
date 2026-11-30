using System.Globalization;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Http;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>Estado de una conexión TCP observada (cliente -&gt; servicio).</summary>
public sealed class Flow
{
    public Flow(long id, uint cip, int cport, uint sip, int sport, string svc, double t0)
    {
        Id = id;
        Cip = cip;
        Cport = cport;
        Sip = sip;
        Sport = sport;
        Svc = svc;
        T0 = t0;
        Last = t0;
    }

    public long Id { get; }

    public uint Cip { get; }

    public int Cport { get; }

    public uint Sip { get; }

    public int Sport { get; }

    public string Svc { get; }

    public double T0 { get; }

    public double Last { get; set; }

    public TcpStream C2S { get; } = new();

    public TcpStream S2C { get; } = new();

    public string? Proto { get; set; }

    public long BytesC { get; set; }

    public long BytesS { get; set; }

    public long Pkts { get; set; }

    public string? Proc { get; set; }

    public int? Pid { get; set; }

    public bool FinC { get; set; }

    public bool FinS { get; set; }

    public HttpSide? Req { get; set; }

    public HttpSide? Res { get; set; }

    public Queue<Evento> Pending { get; } = new();

    public long ReqN { get; set; }

    public WsAdapter[]? Ws { get; set; }

    public Evento? Ev { get; set; }

    public bool Dirty { get; set; }

    public string? Sni { get; set; }

    public bool Closed { get; set; }
}

/// <summary>Adaptador de un sentido de WebSocket: cada mensaje decodificado se publica como evento <c>ws</c>.</summary>
public sealed class WsAdapter
{
    private readonly FlowEngine _motor;
    private readonly Flow _flujo;
    private readonly Evento _upgrade;
    private readonly string _dir;
    private readonly WebSocketSide _lado;

    public WsAdapter(FlowEngine motor, Flow flujo, Evento upgrade, string dir, bool deflate)
    {
        _motor = motor;
        _flujo = flujo;
        _upgrade = upgrade;
        _dir = dir;
        _lado = new WebSocketSide(AlMensaje, motor.MaxBody, deflate);
    }

    public void Feed(ReadOnlySpan<byte> datos, double ts) => _lado.Feed(datos, ts);

    private void AlMensaje(string op, byte[] carga, long tam, string? nota, double ts)
    {
        var c2s = _dir == "c2s";
        var ev = new Evento
        {
            ["id"] = _motor.Destino.NewId(), ["kind"] = "ws", ["ts"] = ts, ["te"] = ts, ["state"] = "msg", ["proto"] = "WebSocket",
            ["method"] = "WS " + (c2s ? "->" : "<-"), ["url"] = _upgrade["url"], ["status"] = op, ["dir"] = _dir,
            ["parent"] = _upgrade["id"], ["trace"] = _upgrade.TryGetValue("trace", out var tr) ? tr : null, ["note"] = nota,
            ["req_size"] = c2s ? tam : null, ["res_size"] = c2s ? null : tam,
            ["msg_body"] = BodyView.Crear(carga, null, tam, tam > carga.Length),
        };
        _motor.AnadirOrigen(ev, _flujo);
        _motor.Destino.Publish(ev);
    }
}

/// <summary>Configuración del motor: catálogo de servicios y límite de cuerpos.</summary>
public sealed class FlowEngineOptions
{
    public int MaxBodyBytes { get; set; } = 262144;

    public Dictionary<string, ServicioCatalogo> Services { get; set; } = new();
}

/// <summary>
/// Motor de flujos: de segmentos TCP sueltos a eventos <c>http</c>, <c>flow</c> y <c>ws</c>. Port de <c>engine.Engine</c> sin
/// la parte de sockets (esa vive en la capa Windows). No es seguro entre hilos por sí mismo: el anfitrión lo alimenta desde un solo hilo.
/// </summary>
public sealed class FlowEngine : IServiceCounters
{
    private static readonly string[] CabecerasTraza =
        { "x-b1-correlationid", "x-correlation-id", "x-request-id", "traceparent", "x-b3-traceid" };

    private readonly Dictionary<int, string> _puertoServicio = new();
    private readonly Dictionary<int, string?> _puertoProto = new();
    private readonly Dictionary<(uint, int, uint, int), Flow> _flujos = new();
    private readonly Dictionary<string, (long In, long Out, long Resp)> _statsServicio = new();
    private readonly object _cerrojo = new();
    private HashSet<uint> _ipsLocales = new() { PacketParser.TextoAIp("127.0.0.1") };
    private long _idFlujo;

    public FlowEngine(FlowEngineOptions opciones, IEventSink destino, IConnectionTable procesos, Func<double>? reloj = null)
    {
        MaxBody = opciones.MaxBodyBytes;
        Servicios = opciones.Services;
        Destino = destino;
        Procesos = procesos;
        Reloj = reloj ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        foreach (var (nombre, s) in opciones.Services)
        {
            foreach (var p in s.Ports)
            {
                _puertoServicio[p] = nombre;
                _puertoProto[p] = s.Proto;
            }
        }
        Iniciado = Reloj();
    }

    public int MaxBody { get; }

    public IReadOnlyDictionary<string, ServicioCatalogo> Servicios { get; }

    public IEventSink Destino { get; }

    public IConnectionTable Procesos { get; }

    public Func<double> Reloj { get; }

    public double Iniciado { get; }

    public long Paquetes { get; private set; }

    public long Coincidentes { get; private set; }

    public long Errores { get; private set; }

    public long Huecos { get; private set; }

    public string? UltimoError { get; set; }

    public List<string> Sockets { get; } = new();

    public IReadOnlySet<int> PuertosVigilados => _puertoServicio.Keys.ToHashSet();

    public int NumFlujos
    {
        get
        {
            lock (_cerrojo)
            {
                return _flujos.Count;
            }
        }
    }

    public void FijarIpsLocales(IEnumerable<string> ips)
    {
        lock (_cerrojo)
        {
            _ipsLocales = ips.Select(ip => System.Net.IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? PacketParser.TextoAIp(a.ToString()) : (uint?)null).Where(x => x is not null).Select(x => x!.Value).ToHashSet();
        }
    }

    public (long BytesIn, long BytesOut, long Responses) Get(string servicio)
    {
        lock (_cerrojo)
        {
            return _statsServicio.TryGetValue(servicio, out var s) ? s : (0, 0, 0);
        }
    }

    // ------------------------------------------------------------------ procesado de paquetes
    /// <summary>Procesa un paquete IPv4 capturado en el instante <paramref name="ts"/> (epoch en segundos).</summary>
    public void Packet(double ts, ReadOnlySpan<byte> paquete)
    {
        lock (_cerrojo)
        {
            try
            {
                ProcesarPaquete(ts, paquete);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Errores++;
                UltimoError = e.ToString();
            }
        }
    }

    private void ProcesarPaquete(double ts, ReadOnlySpan<byte> d)
    {
        Paquetes++;
        if (!PacketParser.TryParse(d, out var seg))
        {
            return;
        }
        bool c2s;
        uint cip, sip;
        int cport, sport;
        var p = Procesos;
        var origenLocal = _ipsLocales.Contains(seg.Origen);
        var destinoLocal = _ipsLocales.Contains(seg.Destino);
        var dpVig = _puertoServicio.ContainsKey(seg.PuertoDestino);
        var spVig = _puertoServicio.ContainsKey(seg.PuertoOrigen);
        if (dpVig && destinoLocal && p.IsListener(seg.PuertoDestino))
        {
            (c2s, cip, cport, sip, sport) = (true, seg.Origen, seg.PuertoOrigen, seg.Destino, seg.PuertoDestino);
        }
        else if (spVig && origenLocal && p.IsListener(seg.PuertoOrigen))
        {
            (c2s, cip, cport, sip, sport) = (false, seg.Destino, seg.PuertoDestino, seg.Origen, seg.PuertoOrigen);
        }
        else if (dpVig && ((seg.Syn && !seg.Ack) || !spVig))
        {
            (c2s, cip, cport, sip, sport) = (true, seg.Origen, seg.PuertoOrigen, seg.Destino, seg.PuertoDestino);
        }
        else if (spVig && !dpVig)
        {
            (c2s, cip, cport, sip, sport) = (false, seg.Destino, seg.PuertoDestino, seg.Origen, seg.PuertoOrigen);
        }
        else
        {
            return;
        }
        Coincidentes++;

        var clave = (cip, cport, sip, sport);
        _flujos.TryGetValue(clave, out var fl);
        if (fl is null || (seg.Syn && c2s && !seg.Ack && fl.Closed))
        {
            if (fl is not null)
            {
                CerrarFlujo(fl, ts, false);
            }
            if (seg.Carga.IsEmpty && !seg.Syn)
            {
                return;
            }
            fl = new Flow(++_idFlujo, cip, cport, sip, sport, _puertoServicio.GetValueOrDefault(sport) ?? sport.ToString(CultureInfo.InvariantCulture), ts);
            _flujos[clave] = fl;
            if (_ipsLocales.Contains(cip))
            {
                (fl.Proc, fl.Pid) = p.Owner(PacketParser.IpATexto(cip), cport);
            }
        }
        fl.Last = ts;
        fl.Pkts++;
        var st = c2s ? fl.C2S : fl.S2C;
        var datos = st.Accept(seg.Seq, seg.Carga, seg.Syn, out var hueco);
        if (hueco)
        {
            Huecos++;
            var lado = c2s ? fl.Req : fl.Res;
            lado?.Gap();
        }
        if (!datos.IsEmpty)
        {
            Alimentar(fl, c2s, datos, ts);
        }
        if (seg.Rst)
        {
            CerrarFlujo(fl, ts, true);
        }
        else if (seg.Fin)
        {
            if (c2s)
            {
                fl.FinC = true;
            }
            else
            {
                fl.FinS = true;
            }
            if ((fl.FinC && fl.FinS) || !c2s)
            {
                CerrarFlujo(fl, ts, false);
            }
        }
    }

    // ------------------------------------------------------------------ alimentar el flujo
    private string Detectar(Flow fl, ReadOnlySpan<byte> datos)
    {
        _puertoProto.TryGetValue(fl.Sport, out var pista);
        var offTls = TlsHello.FindTls(datos);
        var esTls = offTls >= 0 && (offTls == 0 || AllZero(datos[..offTls]));
        if (HttpDetect.LooksHttpRequest(datos) || HttpDetect.LooksHttpResponse(datos))
        {
            return "http";
        }
        if (esTls)
        {
            return "tls";
        }
        return pista ?? "tcp";
    }

    private static bool AllZero(ReadOnlySpan<byte> s)
    {
        foreach (var b in s)
        {
            if (b != 0)
            {
                return false;
            }
        }
        return true;
    }

    private void Alimentar(Flow fl, bool c2s, ReadOnlySpan<byte> datos, double ts)
    {
        if (c2s)
        {
            fl.BytesC += datos.Length;
        }
        else
        {
            fl.BytesS += datos.Length;
        }
        var s = _statsServicio.TryGetValue(fl.Svc, out var v) ? v : (In: 0L, Out: 0L, Resp: 0L);
        _statsServicio[fl.Svc] = c2s ? (s.In + datos.Length, s.Out, s.Resp) : (s.In, s.Out + datos.Length, s.Resp);

        if (fl.Proto is null)
        {
            fl.Proto = Detectar(fl, datos);
            if (fl.Proto == "http")
            {
                fl.Req = new HttpSide(true, MaxBody, m => AlPeticion(fl, m));
                fl.Res = new HttpSide(false, MaxBody, m => AlRespuesta(fl, m));
            }
            if (fl.Proto == "tls" && c2s)
            {
                var info = TlsHello.ClientHelloInfo(datos);
                if (info is not null)
                {
                    fl.Sni = info.Sni;
                }
            }
        }
        if (fl.Proto == "http")
        {
            if (fl.Ws is not null)
            {
                fl.Ws[c2s ? 0 : 1].Feed(datos, ts);
            }
            else if (c2s)
            {
                fl.Req!.Feed(datos, ts);
            }
            else
            {
                fl.Res!.MethodForRes = fl.Pending.Count > 0 ? fl.Pending.Peek().Method : null;
                fl.Res.Feed(datos, ts);
            }
        }
        else
        {
            if (fl.Ev is null)
            {
                EventoFlujo(fl, ts);
            }
            fl.Dirty = true;
        }
    }

    internal void AnadirOrigen(Evento ev, Flow fl)
    {
        var remoto = !_ipsLocales.Contains(fl.Cip);
        ev["src"] = PacketParser.IpATexto(fl.Cip) + ":" + fl.Cport.ToString(CultureInfo.InvariantCulture);
        ev["src_proc"] = fl.Proc;
        ev["src_remote"] = remoto;
        ev["dst"] = PacketParser.IpATexto(fl.Sip) + ":" + fl.Sport.ToString(CultureInfo.InvariantCulture);
        ev["service"] = fl.Svc;
        ev["port"] = (long)fl.Sport;
        ev["flow"] = fl.Id;
    }

    private void EventoFlujo(Flow fl, double ts)
    {
        var etiqueta = fl.Proto switch { "tls" => "TLS", "tcp" => "TCP", _ => (fl.Proto ?? "tcp").ToUpperInvariant() };
        var metodo = fl.Proto == "tls" ? "CONNECT" : "STREAM";
        var ev = new Evento
        {
            ["id"] = Destino.NewId(), ["kind"] = "flow", ["ts"] = fl.T0, ["te"] = null, ["state"] = "open", ["proto"] = etiqueta,
            ["req_size"] = 0L, ["res_size"] = 0L, ["sni"] = fl.Sni, ["method"] = metodo,
            ["url"] = !string.IsNullOrEmpty(fl.Sni) ? fl.Sni : PacketParser.IpATexto(fl.Sip) + ":" + fl.Sport.ToString(CultureInfo.InvariantCulture),
            ["note"] = NotaFlujo(fl),
        };
        AnadirOrigen(ev, fl);
        fl.Ev = ev;
        Destino.Publish(ev);
    }

    private static string? NotaFlujo(Flow fl)
    {
        if (fl.Proto != "tls")
        {
            return null;
        }
        if (fl.Svc == "servicelayer" && fl.Sport == 50000)
        {
            return "Encrypted leg client -> Apache balancer (50000). The clear content appears as HTTP rows " +
                   "on nodes 50001-50010 (balancer -> node hop, no TLS).";
        }
        if (fl.Svc == "gate")
        {
            return "Encrypted leg browser -> gate (4433). The clear content appears as HTTP rows " +
                   "on the target service (tcli, auth, noti...), which is the next hop.";
        }
        return "Cifrado (TLS): solo metadatos";
    }

    // ------------------------------------------------------------------ HTTP
    private static List<object?> Cabeceras(IReadOnlyList<KeyValuePair<string, string>> h) =>
        h.Select(kv => (object?)new List<object?> { kv.Key, kv.Value }).ToList();

    private static string? Traza(IReadOnlyList<KeyValuePair<string, string>> hdrs)
    {
        foreach (var h in CabecerasTraza)
        {
            var v = HttpHeaders.Get(hdrs, h);
            if (!string.IsNullOrEmpty(v))
            {
                return v.ToLowerInvariant();
            }
        }
        return null;
    }

    private void AlPeticion(Flow fl, HttpMsg m)
    {
        var partes = m.Start.Split(' ', 3);
        var metodo = partes[0];
        var url = partes.Length > 1 ? partes[1] : "";
        fl.ReqN++;
        var ev = new Evento
        {
            ["id"] = Destino.NewId(), ["kind"] = "http", ["ts"] = m.TsStart, ["te"] = null, ["state"] = "pending",
            ["proto"] = partes.Length > 2 ? partes[2] : "HTTP/1.1", ["method"] = metodo, ["url"] = url,
            ["host"] = HttpHeaders.Get(m.Hdrs, "host"), ["status"] = null, ["req_size"] = m.BodySize, ["res_size"] = null,
            ["trace"] = Traza(m.Hdrs), ["reqn"] = fl.ReqN, ["req_headers"] = Cabeceras(m.Hdrs), ["res_headers"] = new List<object?>(),
            ["req_body"] = BodyView.Crear(m.Body, m.Hdrs, m.BodySize, m.Trunc), ["_t_req_end"] = m.TsEnd,
        };
        AnadirOrigen(ev, fl);
        AplicarOrigenDeclarado(ev, m.Hdrs);
        fl.Pending.Enqueue(ev);
        Destino.Publish(ev);
    }

    /// <summary>
    /// Las llamadas a Service Layer que llegan al nodo (:5000N) por el balanceador salen del socket de <c>httpd.exe</c>, pero el cliente
    /// de tcli/auth declara quién es en <c>X-B1-OriginComponent</c> (Tcli, Auth...). Es una cabecera observada, no una deducción: si el
    /// proceso del socket es desconocido o es el balanceador (<c>httpd.exe</c>) se usa como origen; el proceso medido se conserva en
    /// <c>src_hop</c>. Un valor raro (no es un nombre corto) se ignora.
    /// </summary>
    public static void AplicarOrigenDeclarado(Evento ev, IReadOnlyList<KeyValuePair<string, string>> hdrs)
    {
        var declarado = HttpHeaders.Get(hdrs, "x-b1-origincomponent")?.Trim();
        if (string.IsNullOrEmpty(declarado) || declarado.Length > 24 || !declarado.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            return;
        }
        var actual = ev.Texto("src_proc");
        if (!string.IsNullOrEmpty(actual) && !actual.Equals("httpd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!string.IsNullOrEmpty(actual))
        {
            ev["src_hop"] = actual;
        }
        ev["src_proc"] = declarado.ToLowerInvariant();
        ev["origin_via"] = "X-B1-OriginComponent";
    }

    private void AlRespuesta(Flow fl, HttpMsg m)
    {
        Evento ev;
        if (fl.Pending.Count > 0)
        {
            ev = fl.Pending.Dequeue();
        }
        else
        {
            // respuesta sin petición vista (captura iniciada a mitad de conexión)
            ev = new Evento
            {
                ["id"] = Destino.NewId(), ["kind"] = "http", ["ts"] = m.TsStart, ["method"] = "?", ["url"] = "(request not captured)",
                ["req_size"] = null, ["reqn"] = null, ["req_headers"] = new List<object?>(), ["_t_req_end"] = m.TsStart,
                ["trace"] = null, ["proto"] = "HTTP/1.1",
            };
            AnadirOrigen(ev, fl);
        }
        var partes = m.Start.Split(' ', 3);
        long estado = 0;
        if (partes.Length > 1 && long.TryParse(partes[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
        {
            estado = e;
        }
        var ts = ev.Real("ts") ?? 0;
        var tReqEnd = ev.Real("_t_req_end") ?? 0;
        ev["status"] = estado;
        ev["te"] = m.TsEnd;
        ev["state"] = "done";
        ev["res_size"] = m.BodySize;
        ev["res_headers"] = Cabeceras(m.Hdrs);
        ev["status_text"] = partes.Length > 2 ? partes[2] : "";
        ev["res_body"] = BodyView.Crear(m.Body, m.Hdrs, m.BodySize, m.Trunc);
        ev["dur"] = Detector.Core.Resources.PyMath.Round((m.TsEnd - ts) * 1000, 2);
        ev["ttfb"] = Detector.Core.Resources.PyMath.Round((m.TsStart - tReqEnd) * 1000, 2);
        if (string.IsNullOrEmpty(ev.Texto("trace")))
        {
            ev["trace"] = Traza(m.Hdrs);
        }
        var s = _statsServicio.TryGetValue(fl.Svc, out var v) ? v : (In: 0L, Out: 0L, Resp: 0L);
        _statsServicio[fl.Svc] = (s.In, s.Out, s.Resp + 1);
        Destino.Publish(ev);
        if (estado == 101 && (HttpHeaders.Get(m.Hdrs, "upgrade") ?? "").Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            IniciarWs(fl, ev, m);
        }
    }

    private void IniciarWs(Flow fl, Evento upgrade, HttpMsg m)
    {
        var deflate = (HttpHeaders.Get(m.Hdrs, "sec-websocket-extensions") ?? "").Contains("permessage-deflate", StringComparison.Ordinal);
        fl.Req!.Dead = true;
        fl.Res!.Dead = true;
        fl.Ws = new[]
        {
            new WsAdapter(this, fl, upgrade, "c2s", deflate),
            new WsAdapter(this, fl, upgrade, "s2c", deflate),
        };
        var lados = new[] { fl.Req, fl.Res };
        for (var i = 0; i < 2; i++)
        {
            if (lados[i].PendingLength > 0)
            {
                fl.Ws[i].Feed(lados[i].TakePending(), m.TsEnd);
            }
        }
    }

    // ------------------------------------------------------------------ cierre y mantenimiento
    private void CerrarFlujo(Flow fl, double ts, bool abortado)
    {
        if (fl.Closed)
        {
            return;
        }
        fl.Closed = true;
        fl.Req?.Close(ts);
        fl.Res?.Close(ts);
        foreach (var ev in fl.Pending.ToList())      // peticiones sin respuesta
        {
            ev["state"] = "aborted";
            ev["te"] = ts;
            ev["note"] = "Connection closed without a captured response";
            ev["dur"] = Detector.Core.Resources.PyMath.Round((ts - (ev.Real("ts") ?? 0)) * 1000, 2);
            Destino.Publish(ev);
        }
        fl.Pending.Clear();
        if (fl.Ev is not null)
        {
            fl.Ev["state"] = abortado ? "aborted" : "closed";
            fl.Ev["te"] = ts;
            fl.Ev["req_size"] = fl.BytesC;
            fl.Ev["res_size"] = fl.BytesS;
            fl.Ev["dur"] = Detector.Core.Resources.PyMath.Round((ts - fl.T0) * 1000, 2);
            fl.Ev["sni"] = fl.Sni;
            Destino.Publish(fl.Ev);
        }
        if (fl.Ws is not null)
        {
            Destino.Broadcast("wsclose", new Dictionary<string, object?> { ["flow"] = fl.Id });
        }
        _flujos.Remove((fl.Cip, fl.Cport, fl.Sip, fl.Sport));
    }

    /// <summary>Mantenimiento periódico (1 s): vuelca flujos «sucios», cierra los inactivos más de 600 s y difunde el estado.</summary>
    public void Housekeeping(double ahora)
    {
        lock (_cerrojo)
        {
            try
            {
                foreach (var fl in _flujos.Values.ToList())
                {
                    if (fl.Ev is not null && fl.Dirty)
                    {
                        fl.Dirty = false;
                        fl.Ev["req_size"] = fl.BytesC;
                        fl.Ev["res_size"] = fl.BytesS;
                        fl.Ev["dur"] = Detector.Core.Resources.PyMath.Round((ahora - fl.T0) * 1000, 2);
                        fl.Ev["sni"] = fl.Sni;
                        fl.Ev["url"] = !string.IsNullOrEmpty(fl.Sni) ? fl.Sni : fl.Ev["url"];
                        Destino.Publish(fl.Ev);
                    }
                    if (ahora - fl.Last > 600)
                    {
                        CerrarFlujo(fl, ahora, false);
                    }
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Errores++;
                UltimoError = e.ToString();
            }
        }
    }

    /// <summary>Estado del motor (parte de <c>GET /api/status</c>). El anfitrión añade <c>queue</c> y los datos del almacén.</summary>
    public Dictionary<string, object?> Status()
    {
        lock (_cerrojo)
        {
            return new Dictionary<string, object?>
            {
                ["packets"] = Paquetes, ["matched"] = Coincidentes, ["errors"] = Errores, ["gaps"] = Huecos,
                ["sockets"] = Sockets.Cast<object?>().ToList(), ["started"] = Iniciado, ["last_error"] = UltimoError,
                ["flows"] = (long)_flujos.Count, ["uptime"] = Detector.Core.Resources.PyMath.RoundInt(Reloj() - Iniciado),
            };
        }
    }
}
