using System.Text;
using B1Monitor.Common.Conexion;

namespace B1Monitor.Common.Configuracion;

/// <summary>El fichero de respuestas tiene una línea que no se puede interpretar.</summary>
public sealed class RespuestasInvalidasException(string mensaje) : FormatException(mensaje);

/// <summary>
/// Fichero de respuestas (<c>respuestas.ini</c>) que el instalador escribe y los subcomandos leen (ADR 0008, PLAN §1.3).
/// Todos los valores son texto tal cual los escribió la persona: la validación (puertos, rutas...) la hace
/// <see cref="Validacion.ValidadorRespuestas"/>, no la lectura. Una clave vacía o ausente es «sin valor».
/// <code>
/// [general]    rol=detector|backend, nombre, nombre_servicio, ruta_instalacion, ruta_datos, ruta_logs (opcional: por defecto &lt;ruta_datos&gt;logs),
///              api_puerto, ruta_logs_webclient, store_max_events (opcional: 15000), sniffer=0|1 (1 = sniffer con raw sockets, SYSTEM; defecto 0 = modo logs)
/// [backend]    host, puerto, huella, codigo, modo=cadena|manual, inseguro=0|1   (detector: a dónde empuja y con qué código de alta)
/// [servidor]   puerto, certificado=autofirmado|pfx, ruta_pfx, retencion_dias, host_publico   (instalador del backend; la contraseña del .pfx va por stdin, nunca aquí)
/// [servicios]  &lt;servicio&gt;=&lt;puerto&gt;, una línea por servicio vigilado (gate, auth, tcli... servicelayer)
/// [nodos_sl]   puertos=50001,50002,...             (lista separada por comas, sin rangos)
/// </code>
/// </summary>
public sealed class Respuestas
{
    public const string Detector = "detector";
    public const string Backend = "backend";
    public const string AutoFirmado = "autofirmado";
    public const string Pfx = "pfx";
    public const string ModoCadena = "cadena";
    public const string ModoManual = "manual";

    /// <summary>Catálogo de servicios del detector y su puerto por defecto (PLAN C4).</summary>
    public static readonly IReadOnlyDictionary<string, int> PuertosPorDefecto = new Dictionary<string, int>
    {
        ["gate"] = 4433,
        ["auth"] = 9901,
        ["tcli"] = 9902,
        ["anly"] = 9903,
        ["extn"] = 9904,
        ["noti"] = 9905,
        ["rept"] = 9910,
        ["sld"] = 40000,
        ["keycloak"] = 40020,
        ["licenseservice"] = 40002,
        ["jobservice"] = 40004,
        ["servicelayer"] = 50000,
    };

    private static readonly Dictionary<string, string[]> Esquema = new(StringComparer.OrdinalIgnoreCase)
    {
        ["general"] = ["rol", "nombre", "nombre_servicio", "ruta_instalacion", "ruta_datos", "ruta_logs", "api_puerto", "ruta_logs_webclient", "store_max_events", "sniffer"],
        ["backend"] = ["host", "puerto", "huella", "codigo", "modo", "inseguro"],
        ["servidor"] = ["puerto", "certificado", "ruta_pfx", "retencion_dias", "host_publico"],
        ["nodos_sl"] = ["puertos"],
    };

    // [general]
    public string Rol { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string NombreServicio { get; set; } = "";
    public string RutaInstalacion { get; set; } = "";
    public string RutaDatos { get; set; } = "";
    private string _rutaLogs = "";
    private string _storeMaxEvents = "";

    /// <summary>Carpeta de logs; si no se indica, <c>logs</c> dentro de la carpeta de datos (el instalador solo pide instalación y datos).</summary>
    public string RutaLogs
    {
        get => _rutaLogs.Length > 0 || RutaDatos.Length == 0 ? _rutaLogs : Path.Combine(RutaDatos, "logs");
        set => _rutaLogs = value;
    }
    public string ApiPuerto { get; set; } = "";
    public string RutaLogsWebClient { get; set; } = "";
    /// <summary>Tamaño de la cola durable en eventos; 15000 si no se indica (no se pregunta en el instalador).</summary>
    public string StoreMaxEvents
    {
        get => _storeMaxEvents.Length > 0 ? _storeMaxEvents : "15000";
        set => _storeMaxEvents = value;
    }

    /// <summary>
    /// <c>0</c> o vacío (por defecto) = modo logs (LOCAL SERVICE, sin raw sockets: el detector atribuye las llamadas con los
    /// perf-trace del Web Client); <c>1</c> = sniffer (raw sockets: exige SYSTEM y puede disparar el EDR). Ver ADR 0004.
    /// </summary>
    public string Sniffer { get; set; } = "";

    public bool ConSniffer => Sniffer == "1";   // vacío = modo logs: el sniffer solo va si se pide expresamente

    // [backend]
    public string BackendHost { get; set; } = "";
    public string BackendPuerto { get; set; } = "";
    public string BackendHuella { get; set; } = "";
    public string BackendCodigo { get; set; } = "";

    /// <summary><c>cadena</c> (por defecto: alta con código) o <c>manual</c> (token entregado a mano; backend Python heredado).</summary>
    public string BackendModo { get; set; } = "";

    /// <summary><c>1</c> permite http:// sin huella; solo se admite hacia el propio equipo (pruebas).</summary>
    public string BackendInseguro { get; set; } = "";

    /// <summary>Alta con token manual (backend heredado) en lugar de código de alta.</summary>
    public bool EsModoManual => BackendModo.Equals(ModoManual, StringComparison.OrdinalIgnoreCase);

    // [servidor]
    public string ServidorPuerto { get; set; } = "";
    public string ServidorCertificado { get; set; } = "";
    public string ServidorRutaPfx { get; set; } = "";
    public string ServidorRetencionDias { get; set; } = "";

    /// <summary>Nombre o IP con el que los detectores llegan a este servidor (va en el certificado y en la cadena de conexión). Vacío = nombre del equipo.</summary>
    public string ServidorHostPublico { get; set; } = "";

    // [servicios] y [nodos_sl]
    public Dictionary<string, string> Servicios { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string NodosSl { get; set; } = "";

    /// <summary>Claves que se leyeron pero no son del esquema (<c>seccion.clave</c>); se ignoran, no se reescriben.</summary>
    public IReadOnlyList<string> ClavesDesconocidas { get; private set; } = [];

    /// <summary>Rellena los datos de [backend] desde una cadena de conexión.</summary>
    public void UsarCadena(CadenaConexion cadena)
    {
        BackendHost = cadena.Host;
        BackendPuerto = cadena.Puerto.ToString();
        BackendHuella = cadena.Huella;
        BackendCodigo = cadena.Codigo;
    }

    public static Respuestas Leer(string texto)
    {
        var r = new Respuestas();
        var desconocidas = new List<string>();
        var seccion = "";
        var numero = 0;
        foreach (var bruto in texto.TrimStart('﻿').Split('\n'))
        {
            numero++;
            var linea = bruto.Trim();
            if (linea.Length == 0 || linea[0] is ';' or '#')
            {
                continue;
            }
            if (linea[0] == '[')
            {
                if (!linea.EndsWith(']') || linea.Length < 3)
                {
                    throw new RespuestasInvalidasException($"Line {numero}: malformed section.");
                }
                seccion = linea[1..^1].Trim().ToLowerInvariant();
                continue;
            }
            var i = linea.IndexOf('=');
            if (i <= 0)
            {
                throw new RespuestasInvalidasException($"Line {numero}: expected key=value.");
            }
            if (seccion.Length == 0)
            {
                throw new RespuestasInvalidasException($"Line {numero}: the key is outside a section.");
            }
            var clave = linea[..i].Trim().ToLowerInvariant();
            var valor = linea[(i + 1)..].Trim();
            if (seccion == "servicios")
            {
                r.Servicios[clave] = valor;
            }
            else if (!r.Asignar(seccion, clave, valor))
            {
                desconocidas.Add($"{seccion}.{clave}");
            }
        }
        r.ClavesDesconocidas = desconocidas;
        return r;
    }

    /// <summary>Texto del .ini: solo escribe las claves con valor (y las secciones no vacías).</summary>
    public string Escribir()
    {
        var sb = new StringBuilder();
        Seccion(sb, "general", [("rol", Rol), ("nombre", Nombre), ("nombre_servicio", NombreServicio), ("ruta_instalacion", RutaInstalacion),
            ("ruta_datos", RutaDatos), ("ruta_logs", RutaLogs), ("api_puerto", ApiPuerto), ("ruta_logs_webclient", RutaLogsWebClient),
            ("store_max_events", StoreMaxEvents), ("sniffer", Sniffer)]);
        Seccion(sb, "backend", [("host", BackendHost), ("puerto", BackendPuerto), ("huella", BackendHuella), ("codigo", BackendCodigo),
            ("modo", BackendModo), ("inseguro", BackendInseguro)]);
        Seccion(sb, "servidor", [("puerto", ServidorPuerto), ("certificado", ServidorCertificado), ("ruta_pfx", ServidorRutaPfx),
            ("retencion_dias", ServidorRetencionDias), ("host_publico", ServidorHostPublico)]);
        Seccion(sb, "servicios", Servicios.Select(s => (s.Key, s.Value)));
        Seccion(sb, "nodos_sl", [("puertos", NodosSl)]);
        return sb.ToString();
    }

    /// <summary>Nunca vuelca el contenido: lleva el código de alta.</summary>
    public override string ToString() => $"Respuestas(rol={Rol})";

    private bool Asignar(string seccion, string clave, string valor)
    {
        if (!Esquema.TryGetValue(seccion, out var claves) || !claves.Contains(clave))
        {
            return false;
        }
        switch (seccion, clave)
        {
            case ("general", "rol"): Rol = valor; break;
            case ("general", "nombre"): Nombre = valor; break;
            case ("general", "nombre_servicio"): NombreServicio = valor; break;
            case ("general", "ruta_instalacion"): RutaInstalacion = valor; break;
            case ("general", "ruta_datos"): RutaDatos = valor; break;
            case ("general", "ruta_logs"): RutaLogs = valor; break;
            case ("general", "api_puerto"): ApiPuerto = valor; break;
            case ("general", "ruta_logs_webclient"): RutaLogsWebClient = valor; break;
            case ("general", "store_max_events"): StoreMaxEvents = valor; break;
            case ("general", "sniffer"): Sniffer = valor; break;
            case ("backend", "host"): BackendHost = valor; break;
            case ("backend", "puerto"): BackendPuerto = valor; break;
            case ("backend", "huella"): BackendHuella = valor; break;
            case ("backend", "codigo"): BackendCodigo = valor; break;
            case ("backend", "modo"): BackendModo = valor; break;
            case ("backend", "inseguro"): BackendInseguro = valor; break;
            case ("servidor", "puerto"): ServidorPuerto = valor; break;
            case ("servidor", "certificado"): ServidorCertificado = valor; break;
            case ("servidor", "ruta_pfx"): ServidorRutaPfx = valor; break;
            case ("servidor", "retencion_dias"): ServidorRetencionDias = valor; break;
            case ("servidor", "host_publico"): ServidorHostPublico = valor; break;
            default: NodosSl = valor; break;
        }
        return true;
    }

    private static void Seccion(StringBuilder sb, string nombre, IEnumerable<(string Clave, string Valor)> pares)
    {
        var con = pares.Where(p => p.Valor.Length > 0).ToList();
        if (con.Count == 0)
        {
            return;
        }
        if (sb.Length > 0)
        {
            sb.Append("\r\n");
        }
        sb.Append('[').Append(nombre).Append("]\r\n");
        foreach (var (clave, valor) in con)
        {
            sb.Append(clave).Append('=').Append(valor).Append("\r\n");
        }
    }
}
