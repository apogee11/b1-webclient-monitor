using B1Monitor.Common.Conexion;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Salida;

namespace B1Monitor.Common.Validacion;

/// <summary>
/// Lo que hace <c>validar --respuestas</c>: comprueba todo el fichero de respuestas sin escribir nada.
/// Los errores bloquean (código 1); que un puerto no escuche solo avisa (código 3). Ningún mensaje contiene el código de alta.
/// </summary>
public static class ValidadorRespuestas
{
    public static IReadOnlyList<Hallazgo> Validar(Respuestas r, IPortProbe sonda)
    {
        var res = new List<Hallazgo>();
        switch (r.Rol)
        {
            case Respuestas.Detector:
                ValidarDetector(r, sonda, res);
                break;
            case Respuestas.Backend:
                ValidarBackend(r, sonda, res);
                break;
            default:
                res.Add(Hallazgo.Error("general.rol", "The role must be 'detector' or 'backend'."));
                break;
        }
        return res;
    }

    /// <summary>Código de salida de una validación: 1 si hay algún error, 3 si solo hay avisos, 0 si todo está bien.</summary>
    public static CodigoSalida Codigo(IEnumerable<Hallazgo> hallazgos)
    {
        var lista = hallazgos.ToList();
        return lista.Any(h => h.Nivel == NivelValidacion.Error) ? CodigoSalida.ErrorValidacion
            : lista.Any(h => h.Nivel == NivelValidacion.Aviso) ? CodigoSalida.CorrectoConAvisos
            : CodigoSalida.Correcto;
    }

    private static void ValidarDetector(Respuestas r, IPortProbe sonda, List<Hallazgo> res)
    {
        Requerido(res, "general.nombre", r.Nombre);
        ValidarNombreServicio(r, res);
        res.AddRange(ValidarCarpetas(r));
        res.Add(Validadores.ValidarPuerto("general.api_puerto", r.ApiPuerto));
        if (!int.TryParse(r.StoreMaxEvents, out var cola) || cola < 1)
        {
            res.Add(Hallazgo.Error("general.store_max_events", "Must be a number of events greater than 0."));
        }

        ValidarBackendDestino(r, res);

        var usos = new List<(string, int)>();
        var vigilados = new List<(string Campo, int Puerto)>();
        if (int.TryParse(r.ApiPuerto, out var api) && api is >= 1 and <= 65535)
        {
            usos.Add(("the local API", api));
        }
        foreach (var (servicio, valor) in r.Servicios)
        {
            var campo = $"servicios.{servicio}";
            var h = Validadores.ValidarPuerto(campo, valor);
            res.Add(h);
            if (h.Nivel == NivelValidacion.Ok)
            {
                var p = int.Parse(valor.Trim());
                usos.Add((servicio, p));
                vigilados.Add((campo, p));
            }
        }
        if (r.NodosSl.Length > 0)
        {
            var nodos = Validadores.ValidarListaPuertos("nodos_sl.puertos", r.NodosSl);
            res.AddRange(nodos.Hallazgos);
            foreach (var p in nodos.Puertos)
            {
                usos.Add(($"Service Layer node {p}", p));
                vigilados.Add(($"nodos_sl.{p}", p));
            }
        }
        res.AddRange(Validadores.ValidarDuplicados(usos));
        foreach (var (campo, puerto) in vigilados)
        {
            var h = Validadores.ComprobarEscucha(campo, puerto, sonda);
            if (h.Nivel == NivelValidacion.Aviso)
            {
                res.Add(h);
            }
        }
    }

    /// <summary>Conexión con el backend: se valida pieza a pieza para decir qué falla (sin repetir nunca el código).</summary>
    private static void ValidarBackendDestino(Respuestas r, List<Hallazgo> res)
    {
        Requerido(res, "backend.host", r.BackendHost);
        res.Add(Validadores.ValidarPuerto("backend.puerto", r.BackendPuerto));
        if (r.BackendModo.Length > 0 && !r.BackendModo.Equals(Respuestas.ModoCadena, StringComparison.OrdinalIgnoreCase) && !r.EsModoManual)
        {
            res.Add(Hallazgo.Error("backend.modo", "The mode must be 'cadena' or 'manual'."));
        }
        if (r.Sniffer is not ("" or "0" or "1"))
        {
            res.Add(Hallazgo.Error("general.sniffer", "Must be 0 (log mode, no privileges) or 1 (sniffer with raw sockets, SYSTEM)."));
        }
        if (r.BackendInseguro is not ("" or "0" or "1"))
        {
            res.Add(Hallazgo.Error("backend.inseguro", "Must be 0 or 1."));
        }
        var inseguro = r.BackendInseguro == "1";
        if (inseguro && !EsLoopback(r.BackendHost))
        {
            res.Add(Hallazgo.Error("backend.inseguro", "Unencrypted (http) is only allowed to this same machine (127.0.0.1 or localhost)."));
        }
        if (!r.EsModoManual)
        {
            if (CadenaConexion.ErrorHuella(r.BackendHuella) is { } errorHuella)
            {
                res.Add(Hallazgo.Error("backend.huella", errorHuella));
            }
            if (CadenaConexion.ErrorCodigo(r.BackendCodigo) is { } errorCodigo)
            {
                res.Add(Hallazgo.Error("backend.codigo", errorCodigo));
            }
            return;
        }
        // modo manual: el token se entrega aparte; sin huella solo vale http hacia el propio equipo
        if (r.BackendHuella.Length > 0)
        {
            if (CadenaConexion.ErrorHuella(r.BackendHuella) is { } errorHuella)
            {
                res.Add(Hallazgo.Error("backend.huella", errorHuella));
            }
        }
        else if (!inseguro)
        {
            res.Add(Hallazgo.Error("backend.huella", "Manual mode needs the certificate fingerprint (or inseguro=1 to this machine)."));
        }
    }

    public static bool EsLoopback(string host) => host.Trim().ToLowerInvariant() is "127.0.0.1" or "localhost" or "::1" or "[::1]";

    private static void ValidarBackend(Respuestas r, IPortProbe sonda, List<Hallazgo> res)
    {
        ValidarNombreServicio(r, res);
        res.AddRange(ValidarCarpetas(r));
        var puerto = Validadores.ValidarPuerto("servidor.puerto", r.ServidorPuerto);
        res.Add(puerto);
        if (puerto.Nivel == NivelValidacion.Ok && sonda.Escucha(int.Parse(r.ServidorPuerto.Trim())))
        {
            res.Add(Hallazgo.Error("servidor.puerto", $"Port {r.ServidorPuerto.Trim()} is already in use by another process. Pick another port."));
        }
        if (r.ServidorHostPublico.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(r.ServidorHostPublico, @"^[A-Za-z0-9][A-Za-z0-9._\-]*$|^\[[0-9A-Fa-f:]+\]$"))
        {
            res.Add(Hallazgo.Error("servidor.host_publico", "Must be a machine name, a DNS name or an IP address (no spaces or slashes)."));
        }
        switch (r.ServidorCertificado)
        {
            case Respuestas.AutoFirmado:
                break;
            case Respuestas.Pfx:
                Requerido(res, "servidor.ruta_pfx", r.ServidorRutaPfx);
                break;
            default:
                res.Add(Hallazgo.Error("servidor.certificado", "The certificate must be 'autofirmado' or 'pfx'."));
                break;
        }
        if (!int.TryParse(r.ServidorRetencionDias, out var dias) || dias is < 1 or > 30)
        {
            res.Add(Hallazgo.Error("servidor.retencion_dias", "Must be a number of days between 1 and 30 (the backend allows no more)."));
        }
    }

    /// <summary>
    /// El nombre del servicio sale del fichero de respuestas, pero debe empezar por «Seidor» (o «TestSeidor» en pruebas):
    /// así nunca se registra, arranca ni borra un servicio de SAP o del sistema por un error de escritura.
    /// </summary>
    private static void ValidarNombreServicio(Respuestas r, List<Hallazgo> res)
    {
        Requerido(res, "general.nombre_servicio", r.NombreServicio);
        if (!string.IsNullOrWhiteSpace(r.NombreServicio) && !NombreServicioValido(r.NombreServicio))
        {
            res.Add(Hallazgo.Error("general.nombre_servicio", "Must start with 'Seidor' (or 'TestSeidor' in tests) and contain only letters, digits and '_'."));
        }
    }

    public static bool NombreServicioValido(string nombre) =>
        System.Text.RegularExpressions.Regex.IsMatch(nombre, "^(Test)?Seidor[A-Za-z0-9_]*$");

    /// <summary>
    /// Las carpetas del servicio deben ser rutas absolutas, no la raíz de una unidad ni una carpeta del sistema (el borrado
    /// con --purge y la ACL restrictiva de <c>init</c> se apoyan en ello).
    /// </summary>
    private static void RutaAbsoluta(List<Hallazgo> res, string campo, string valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            res.Add(Hallazgo.Error(campo, "This value is missing."));
        }
        else if (!Path.IsPathFullyQualified(valor) || EsRaiz(valor))
        {
            res.Add(Hallazgo.Error(campo, "Must be an absolute folder path (not a drive root)."));
        }
        else if (MotivoCarpetaProtegida(valor) is { } motivo)
        {
            res.Add(Hallazgo.Error(campo, motivo));
        }
    }

    /// <summary>Errores de las tres carpetas del detector (cada una válida y sin solapes entre ellas); lista vacía si todo está bien.</summary>
    private static readonly string[] MarcasProducto =
        ["respuestas-instalacion.ini", "comun.ps1", @"runtime\dotnet.exe", "config.json", "runtime_settings.json", "detector.token", "detector.sqlite", "monitor.sqlite"];

    /// <summary>
    /// Carpetas de instalación o de datos que ya tienen contenido y nada del producto: el instalador les restringe los permisos a
    /// SYSTEM y Administradores, así que elegir una carpeta ajena (por ejemplo la de SAP) la rompería.
    /// </summary>
    public static IEnumerable<Hallazgo> CarpetasAjenas(Respuestas r) =>
        new[] { ("general.ruta_instalacion", r.RutaInstalacion), ("general.ruta_datos", r.RutaDatos) }
            // las carpetas propias (…\Seidor\B1WebClientMonitor\…) se admiten aunque quede en ellas algún fichero suelto
            .Where(c => CarpetaAbsolutaValida(c.Item2) && !c.Item2.Contains(@"\Seidor\B1WebClientMonitor\", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(c.Item2) && TieneSoloCosasAjenas(c.Item2))
            .Select(c => Hallazgo.Error(c.Item1, $"{c.Item2} already contains other files. Choose an empty or new folder."));

    private static bool TieneSoloCosasAjenas(string ruta)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(ruta).Any() && !MarcasProducto.Any(m => File.Exists(Path.Combine(ruta, m)));
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static IReadOnlyList<Hallazgo> ValidarCarpetas(Respuestas r)
    {
        var res = new List<Hallazgo>();
        RutaAbsoluta(res, "general.ruta_instalacion", r.RutaInstalacion);
        RutaAbsoluta(res, "general.ruta_datos", r.RutaDatos);
        RutaAbsoluta(res, "general.ruta_logs", r.RutaLogs);
        ValidarSolapes(res, r);
        return res;
    }

    /// <summary>
    /// Instalación no puede coincidir ni anidarse con datos o logs (purgar una borraría la otra o el propio exe), y datos y logs
    /// tampoco pueden ser la misma carpeta ni estar los datos dentro de los logs. Se permite UNA anidación: logs dentro de datos
    /// (es lo habitual y <c>--purge</c> la trata bien: al borrar los datos se lleva los logs).
    /// </summary>
    private static void ValidarSolapes(List<Hallazgo> res, Respuestas r)
    {
        var instalacion = ("general.ruta_instalacion", r.RutaInstalacion);
        var datos = ("general.ruta_datos", r.RutaDatos);
        var logs = ("general.ruta_logs", r.RutaLogs);
        foreach (var (a, b) in new[] { (instalacion, datos), (instalacion, logs) })
        {
            if (CarpetaAbsolutaValida(a.Item2) && CarpetaAbsolutaValida(b.Item2) && SonIgualesOAnidadas(a.Item2, b.Item2))
            {
                res.Add(Hallazgo.Error(b.Item1, $"Cannot be the same folder as {a.Item1}, nor inside it or contain it: " +
                                                "deleting one (--purge) or restricting its access would affect the other."));
            }
        }
        if (CarpetaAbsolutaValida(datos.Item2) && CarpetaAbsolutaValida(logs.Item2)
            && (Normalizar(datos.Item2).Equals(Normalizar(logs.Item2), StringComparison.OrdinalIgnoreCase) || EstaDentro(datos.Item2, logs.Item2)))
        {
            res.Add(Hallazgo.Error(logs.Item1, "Cannot be the same folder as general.ruta_datos nor contain it (logs may go inside the data folder, not the other way round)."));
        }
    }

    /// <summary>Ruta absoluta que no es la raíz de una unidad ni una carpeta protegida del sistema (ver <see cref="MotivoCarpetaProtegida"/>).</summary>
    public static bool CarpetaAbsolutaValida(string ruta) =>
        !string.IsNullOrWhiteSpace(ruta) && Path.IsPathFullyQualified(ruta) && !EsRaiz(ruta) && MotivoCarpetaProtegida(ruta) is null;

    /// <summary>
    /// Por qué la carpeta no puede usarse como datos, logs o instalación: es una carpeta del sistema (Windows, System32, Program
    /// Files, Program Files (x86), ProgramData, Users, el perfil del usuario) o contiene a una de ellas. Null si no hay problema.
    /// </summary>
    public static string? MotivoCarpetaProtegida(string ruta)
    {
        var candidata = Normalizar(ruta);
        foreach (var protegida in CarpetasProtegidas())
        {
            if (candidata.Equals(protegida, StringComparison.OrdinalIgnoreCase))
            {
                return $"This is a system folder ({protegida}); use a subfolder of your own.";
            }
            if (protegida.StartsWith(candidata + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return $"It contains a system folder ({protegida}); use a subfolder of your own.";
            }
        }
        return null;
    }

    private static string Normalizar(string ruta) =>
        Path.GetFullPath(ruta).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>¿<paramref name="hija"/> está estrictamente dentro de <paramref name="madre"/>?</summary>
    private static bool EstaDentro(string hija, string madre) =>
        Normalizar(hija).StartsWith(Normalizar(madre) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool SonIgualesOAnidadas(string a, string b)
    {
        var (na, nb) = (Normalizar(a), Normalizar(b));
        return na.Equals(nb, StringComparison.OrdinalIgnoreCase)
            || na.StartsWith(nb + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || nb.StartsWith(na + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> CarpetasProtegidas()
    {
        var unidad = (Environment.GetEnvironmentVariable("SystemDrive") is { Length: > 0 } d ? d : "C:") + Path.DirectorySeparatorChar;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var perfil = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidatas = new List<string?>
        {
            windows,
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            perfil,
            perfil.Length > 0 ? Path.GetDirectoryName(perfil) : null,
            Path.Combine(unidad, "Windows"),
            Path.Combine(unidad, "Windows", "System32"),
            Path.Combine(unidad, "Program Files"),
            Path.Combine(unidad, "Program Files (x86)"),
            Path.Combine(unidad, "ProgramData"),
            Path.Combine(unidad, "Users"),
        };
        return candidatas.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => Normalizar(c!)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool EsRaiz(string ruta)
    {
        char[] separadores = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
        return ruta.TrimEnd(separadores).Length <= (Path.GetPathRoot(ruta) ?? "").TrimEnd(separadores).Length;
    }

    private static void Requerido(List<Hallazgo> res, string campo, string valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            res.Add(Hallazgo.Error(campo, "This value is missing."));
        }
    }
}
