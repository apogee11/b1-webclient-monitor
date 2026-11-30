using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Validacion;
using B1Monitor.Contracts;
using B1Monitor.Detector.Core.Config;

namespace B1Monitor.Detector.Core.Instalacion;

/// <summary>Dónde deja cada cosa el detector instalado, derivado de las rutas del fichero de respuestas.</summary>
public sealed record RutasDetector(string Instalacion, string Datos, string Logs)
{
    public const string NombreDll = "B1Monitor.Detector.dll";

    /// <summary>Runtime .NET privado del paquete (dotnet.exe y sus bibliotecas, todo firmado por Microsoft).</summary>
    public string Dotnet => Path.Combine(Instalacion, "runtime", "dotnet.exe");

    /// <summary>Ensamblado gestionado del producto: se ejecuta con <see cref="Dotnet"/> (no hay .exe propio).</summary>
    public string Dll => Path.Combine(Instalacion, "app", NombreDll);

    public string Config => Path.Combine(Datos, "config.json");

    public string Token => Path.Combine(Datos, "detector.token");

    public string BaseDatos => Path.Combine(Datos, "detector.sqlite");

    public static RutasDetector Desde(Respuestas r) => new(r.RutaInstalacion, r.RutaDatos, r.RutaLogs);
}

/// <summary>
/// Traduce el fichero de respuestas al <c>config.json</c> del detector (PLAN A17). El catálogo contiene SOLO los servicios
/// elegidos con los puertos elegidos (no se autodetecta nada); <c>servicelayer</c> agrupa el balanceador y la lista de nodos.
/// El config no lleva token: <c>alta</c> lo guarda aparte y <c>install.token_file</c> apunta a él.
/// </summary>
public static class ConfigDesdeRespuestas
{
    private static readonly Dictionary<string, (string Proto, string Desc)> Conocidos = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gate"] = ("tls", "Reverse proxy / entry point (browser)"),
        ["auth"] = ("http", "Login and session"),
        ["tcli"] = ("http", "Backend principal"),
        ["anly"] = ("http", "Analytics"),
        ["extn"] = ("http", "UI extensions"),
        ["noti"] = ("http", "Notifications + websocket"),
        ["rept"] = ("http", "Reports"),
        ["servicelayer"] = ("tls", "Service Layer (Apache b1s, HTTPS)"),
        ["sld"] = ("tls", "SLD (HTTPS)"),
        ["keycloak"] = ("tls", "Keycloak / Server Tools Authentication (HTTPS)"),
        ["licenseservice"] = ("tls", "License Service (HTTPS)"),
        ["jobservice"] = ("tls", "Job Service (HTTPS)"),
    };

    /// <summary>Aplica las respuestas (ya validadas) sobre <paramref name="cfg"/>, conservando todo lo que no toca.</summary>
    public static void Aplicar(DetectorConfig cfg, Respuestas r, RutasDetector rutas)
    {
        cfg.Name = r.Nombre;
        cfg.ListenHost = "127.0.0.1";
        cfg.ListenPort = int.Parse(r.ApiPuerto);
        cfg.StorePath = rutas.BaseDatos;
        cfg.StoreMaxEvents = int.Parse(r.StoreMaxEvents);
        if (r.RutaLogsWebClient.Length > 0)
        {
            cfg.WebclientLogs = r.RutaLogsWebClient;
        }
        cfg.Capture.Sniffer = r.ConSniffer;            // por defecto NO (modo logs); sniffer solo con sniffer=1
        cfg.Install ??= new InstallConfig();
        cfg.Install.TokenFile = rutas.Token;

        var inseguro = r.BackendInseguro == "1";
        var huella = r.BackendHuella.Length > 0 ? Common.Tls.ValidacionTls.NormalizarHuella(r.BackendHuella) : null;
        cfg.Push.BackendUrl = $"{(inseguro ? "http" : "https")}://{r.BackendHost}:{r.BackendPuerto}/api/ingest";
        cfg.Push.PinnedSha256 = huella;
        cfg.Push.AllowInsecureHttp = inseguro;

        cfg.Services = Catalogo(r);
    }

    /// <summary>Nombres de los servicios del catálogo, en el orden del fichero (para el alta).</summary>
    public static IReadOnlyList<string> NombresServicios(Respuestas r) => [.. Catalogo(r).Keys];

    private static Dictionary<string, ServicioCatalogo> Catalogo(Respuestas r)
    {
        var res = new Dictionary<string, ServicioCatalogo>(StringComparer.OrdinalIgnoreCase);
        var nodos = r.NodosSl.Length > 0 ? Validadores.ValidarListaPuertos("nodos_sl.puertos", r.NodosSl).Puertos : [];
        foreach (var (nombre, valor) in r.Servicios)
        {
            if (nombre.Equals("sql", StringComparison.OrdinalIgnoreCase))
            {
                continue;                                  // SQL Server no se monitoriza (respuestas de instalaciones antiguas)
            }
            var puertos = new List<int> { int.Parse(valor.Trim()) };
            if (nombre.Equals("servicelayer", StringComparison.OrdinalIgnoreCase))
            {
                puertos.AddRange(nodos);
            }
            res[nombre] = Entrada(nombre, puertos);
        }
        if (nodos.Count > 0 && !res.ContainsKey("servicelayer"))
        {
            res["servicelayer"] = Entrada("servicelayer", [.. nodos]);
        }
        return res;
    }

    private static ServicioCatalogo Entrada(string nombre, List<int> puertos)
    {
        var (proto, desc) = Conocidos.TryGetValue(nombre, out var c) ? c : ("http", nombre);
        return new ServicioCatalogo { Ports = puertos, Proto = proto, Desc = desc };
    }
}
