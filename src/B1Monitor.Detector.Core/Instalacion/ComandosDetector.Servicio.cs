using System.Globalization;
using System.Text.Json;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;
using B1Monitor.Detector.Core.Config;

namespace B1Monitor.Detector.Core.Instalacion;

public sealed partial class ComandosDetector
{
    /// <summary>
    /// <c>install-service</c>: registra la tarea programada (SYSTEM, arranca con el equipo, reinicio automático) que ejecuta «dotnet.exe B1Monitor.Detector.dll run» del runtime privado, la
    /// arranca y comprueba que responde su propia API local (<c>/api/config</c> con el token y el nombre de la instalación). Si algo falla tras registrarla, la para y la elimina (código 2); los datos se conservan.
    /// </summary>
    private async Task<CodigoSalida> InstalarServicioAsync(Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidarEmitiendo(r, s, todos: false))
        {
            s.Error("install-service", "Nothing was installed. Fix the errors above.");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasDetector.Desde(r);
        var requisitos = new (string Ruta, string Falta)[]
        {
            (rutas.Dotnet, $"Private runtime {rutas.Dotnet} not found (the package runtime folder)."),
            (rutas.Dll, $"Assembly {rutas.Dll} not found."),
            (rutas.Config, $"{rutas.Config} is missing: run 'init' first."),
            (rutas.Token, "The detector token is missing: run 'alta' first."),
        };
        var faltan = requisitos.Where(q => !entorno.Fs.ExisteFichero(q.Ruta)).ToList();
        var token = faltan.Count == 0 ? new AlmacenToken(entorno.Fs, rutas.Token).Leer() : null;
        if (faltan.Count == 0 && token is null)
        {
            s.Error("install-service", $"The token in {rutas.Token} is empty. Register the detector first.");
            return CodigoSalida.ErrorValidacion;
        }
        foreach (var (_, falta) in faltan)
        {
            s.Error("install-service", falta);
        }
        if (entorno.Servicios.Estado(r.NombreServicio) != EstadoServicio.NoExiste)
        {
            s.Error("install-service", $"The service {r.NombreServicio} already exists. Uninstall it first.");
            return CodigoSalida.ErrorValidacion;
        }
        if (faltan.Count > 0)
        {
            return CodigoSalida.ErrorValidacion;
        }
        if (entorno.Sonda.Escucha(int.Parse(r.ApiPuerto)))
        {
            s.Error("general.api_puerto", $"Local API port {r.ApiPuerto} is already in use by another process. Pick another port.");
            return CodigoSalida.ErrorValidacion;
        }
        var cfgDetector = DetectorConfig.Leer(entorno.Fs.LeerTexto(rutas.Config));
        var nombreDetector = cfgDetector.Name;
        var sniffer = cfgDetector.Capture.Sniffer;
        var cuenta = CuentaServicio(sniffer);

        s.Inicio("servicio", $"Creating the scheduled task {r.NombreServicio} (account {cuenta}).");
        var mostrado = r.NombreServicio.StartsWith("Test", StringComparison.Ordinal) ? "[PRUEBA] " + NombreMostrado : NombreMostrado;
        entorno.Servicios.Instalar(new ServicioSpec(r.NombreServicio, mostrado, rutas.Dotnet, $"\"{rutas.Dll}\" run --config \"{rutas.Config}\"", cuenta,
            CarpetaTrabajo: Path.GetDirectoryName(rutas.Dll)));
        if (sniffer)
        {
            s.Ok("servicio", "Task created. Runs as SYSTEM to capture network traffic (security software may flag it). Starts with the machine and restarts if it stops.");
        }
        else
        {
            s.Ok("servicio", "Task created. Runs as LOCAL SERVICE with no administrator rights and reads the Web Client logs. Starts with the machine and restarts if it stops.");
        }

        try
        {
            if (!sniffer)
            {
                ConcederAccesosModoLogs(cuenta, rutas, cfgDetector, s);
                entorno.Fs.EscribirTexto(rutas.Config, cfgDetector.Serializar());     // recuerda si se tocó el ACL de los logs de SAP
            }
            s.Inicio("arranque", "Starting the task.");
            entorno.Servicios.Iniciar(r.NombreServicio);
            s.Ok("arranque", "Task running.");
            s.Inicio("salud", $"Checking the local API on port {r.ApiPuerto}.");
            if (!await EsperarSaludAsync(int.Parse(r.ApiPuerto), token!, nombreDetector, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The detector did not answer /api/config in time (is another process using the local API port?).");
            }
            s.Ok("salud", "The detector answers.");
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException)
        {
            s.Error("install-service", $"{e.Message} Removing the task. Data is kept.");
            Deshacer(r.NombreServicio, s);
            QuitarAccesoLogsSap(rutas, r, s);
            return CodigoSalida.ErrorEjecucion;
        }
        return s.CodigoValidacion();
    }

    /// <summary>Cuenta de la tarea: SYSTEM solo con sniffer (raw sockets); sin él, LOCAL SERVICE (ADR 0004).</summary>
    public static string CuentaServicio(bool sniffer) => sniffer ? "SYSTEM" : @"NT AUTHORITY\LOCAL SERVICE";

    /// <summary>
    /// Permisos mínimos de la cuenta sin privilegios: modificar sus datos y logs, leer su instalación y leer los logs del Web Client.
    /// Estos últimos son de SAP: solo se toca su ACL si la cuenta NO podía leerlos ya (y se anota para quitarlo al desinstalar).
    /// </summary>
    private void ConcederAccesosModoLogs(string cuenta, RutasDetector rutas, DetectorConfig cfg, SalidaPasos s)
    {
        entorno.Fs.ConcederAcceso(rutas.Datos, cuenta, DerechoAcceso.Modificacion);
        entorno.Fs.ConcederAcceso(rutas.Logs, cuenta, DerechoAcceso.Modificacion);
        entorno.Fs.ConcederAcceso(rutas.Instalacion, cuenta, DerechoAcceso.Lectura);
        if (entorno.Fs.ExisteFichero(rutas.Token))
        {
            entorno.Fs.ConcederAcceso(rutas.Token, cuenta, DerechoAcceso.Lectura);        // el token tiene ACL propia (sin herencia): hay que dársela
        }
        var logsSap = cfg.WebclientLogs;
        if (!entorno.Fs.ExisteDirectorio(logsSap))
        {
            s.Aviso("logs_webclient", $"The Web Client logs folder ({logsSap}) does not exist. The detector sees no calls without it. " +
                                      "Fix the folder and install again.");
        }
        else if (entorno.Fs.CuentaPuedeLeer(logsSap, cuenta))
        {
            s.Ok("logs_webclient", $"The service account can already read {logsSap}. Permissions unchanged.");
        }
        else
        {
            entorno.Fs.ConcederAcceso(logsSap, cuenta, DerechoAcceso.Lectura);
            (cfg.Install ??= new InstallConfig()).WebclientLogsAclGranted = true;
            s.Aviso("logs_webclient", $"Granted read access on {logsSap} to {cuenta}. Uninstall removes it.");
        }
    }

    private async Task<bool> EsperarSaludAsync(int puerto, string token, string nombre, CancellationToken ct)
    {
        for (var i = 0; i < entorno.IntentosSalud; i++)
        {
            if (await entorno.ApiLocal.ComprobarDetectorAsync(puerto, token, nombre, ct).ConfigureAwait(false))
            {
                return true;
            }
            await entorno.Esperar(entorno.EsperaSalud, ct).ConfigureAwait(false);
        }
        return false;
    }

    private void Deshacer(string nombre, SalidaPasos s)
    {
        try
        {
            if (entorno.Servicios.Estado(nombre) == EstadoServicio.EnEjecucion)
            {
                entorno.Servicios.Detener(nombre);
            }
            entorno.Servicios.Eliminar(nombre);
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException)
        {
            s.Aviso("install-service", $"Could not undo everything: {e.Message}");
        }
    }

    /// <summary><c>uninstall</c>: para y elimina el servicio. Los datos (config, token, cola) se conservan salvo con <c>--purge</c>.</summary>
    private CodigoSalida Desinstalar(ArgumentosComando a, Respuestas r, SalidaPasos s)
    {
        if (!ValidadorRespuestas.NombreServicioValido(r.NombreServicio))
        {
            s.Error("general.nombre_servicio", "Must start with 'Seidor' (or 'TestSeidor' in tests).");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasDetector.Desde(r);
        if (a.Purge)
        {
            var errores = ValidadorRespuestas.ValidarCarpetas(r).Where(h => h.Nivel == NivelValidacion.Error).ToList();
            foreach (var h in errores)
            {
                s.Hallazgo(h);
            }
            if (errores.Count > 0)
            {
                s.Error("uninstall", "Cannot delete the data: the folders are not valid or they overlap. Nothing was done.");
                return CodigoSalida.ErrorValidacion;
            }
            if (MotivoNoPurgable(rutas) is { } motivo)
            {
                s.Error("uninstall", motivo + " Nothing was done.");
                return CodigoSalida.ErrorValidacion;
            }
        }

        QuitarAccesoLogsSap(rutas, r, s);
        switch (entorno.Servicios.Estado(r.NombreServicio))
        {
            case EstadoServicio.NoExiste:
                s.Aviso("servicio", $"The service {r.NombreServicio} is not installed.");
                break;
            case var estado:
                s.Inicio("servicio", $"Stopping and removing {r.NombreServicio}.");
                if (estado == EstadoServicio.EnEjecucion)
                {
                    entorno.Servicios.Detener(r.NombreServicio);
                }
                entorno.Servicios.Eliminar(r.NombreServicio);
                s.Ok("servicio", "Service removed.");
                break;
        }

        if (a.Purge)
        {
            s.Inicio("datos", "Deleting the data folder.");
            foreach (var carpeta in new[] { rutas.Datos, rutas.Logs })
            {
                entorno.Fs.BorrarDirectorio(carpeta, recursivo: true);
            }
            s.Ok("datos", $"Deleted {rutas.Datos}.");
        }
        else
        {
            s.Ok("datos", $"Data kept in {rutas.Datos}.");
        }
        return s.HuboAviso ? CodigoSalida.CorrectoConAvisos : CodigoSalida.Correcto;
    }

    /// <summary>Si la instalación concedió lectura sobre los logs de SAP a su cuenta, la quita (solo esa regla, solo si la puso ella).</summary>
    private void QuitarAccesoLogsSap(RutasDetector rutas, Respuestas r, SalidaPasos s)
    {
        if (!entorno.Fs.ExisteFichero(rutas.Config))
        {
            return;
        }
        try
        {
            var cfg = DetectorConfig.Leer(entorno.Fs.LeerTexto(rutas.Config));
            if (cfg.Install is { WebclientLogsAclGranted: true } && !cfg.Capture.Sniffer)
            {
                entorno.Fs.RevocarAcceso(cfg.WebclientLogs, CuentaServicio(false));
                cfg.Install.WebclientLogsAclGranted = false;
                entorno.Fs.EscribirTexto(rutas.Config, cfg.Serializar());
                s.Ok("logs_webclient", $"Removed the read access granted to {CuentaServicio(false)} on {cfg.WebclientLogs}.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            s.Aviso("logs_webclient", $"Could not remove the permission granted on the Web Client logs: {e.Message}");
        }
    }

    /// <summary>
    /// --purge solo borra lo que reconoce como suyo: la carpeta de datos debe estar vacía o contener alguno de los ficheros del
    /// detector, y la de logs estar vacía o contener solo ficheros <c>.log</c>. Si no, se niega sin borrar nada.
    /// </summary>
    private string? MotivoNoPurgable(RutasDetector rutas)
    {
        string[] marcasDatos = ["config.json", "detector.token", "detector.sqlite"];
        var datos = entorno.Fs.NombresEnDirectorio(rutas.Datos);
        if (datos.Count > 0 && !datos.Any(n => marcasDatos.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            return $"The data folder {rutas.Datos} is not empty and does not look like the detector's (no config.json, detector.token or detector.sqlite): not deleted.";
        }
        var logs = entorno.Fs.NombresEnDirectorio(rutas.Logs);
        if (logs.Any(n => !n.EndsWith(".log", StringComparison.OrdinalIgnoreCase)))
        {
            return $"The log folder {rutas.Logs} contains something other than .log files: not deleted.";
        }
        return null;
    }

    /// <summary><c>status</c>: servicio, versión, último push, cola y descartes (de la API local, con el token guardado).</summary>
    private async Task<CodigoSalida> EstadoAsync(Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidadorRespuestas.NombreServicioValido(r.NombreServicio) || !int.TryParse(r.ApiPuerto, out var puerto))
        {
            s.Error("status", "The answers file has no valid service name or API port.");
            return CodigoSalida.ErrorValidacion;
        }
        s.Ok("version", $"B1Monitor.Detector {entorno.Version}");
        var estado = entorno.Servicios.Estado(r.NombreServicio);
        switch (estado)
        {
            case EstadoServicio.NoExiste:
                s.Error("servicio", $"The service {r.NombreServicio} is not installed.");
                return CodigoSalida.ErrorEjecucion;
            case EstadoServicio.Detenido:
                s.Aviso("servicio", $"{r.NombreServicio}: stopped.");
                return CodigoSalida.CorrectoConAvisos;
        }
        s.Ok("servicio", $"{r.NombreServicio}: running.");

        var token = new AlmacenToken(entorno.Fs, RutasDetector.Desde(r).Token).Leer();
        var api = token is null ? null : await entorno.ApiLocal.EstadoAsync(puerto, token, ct).ConfigureAwait(false);
        if (api is not { } st)
        {
            s.Aviso("api", "The local API did not answer (or there is no token): cannot read the push status.");
            return CodigoSalida.CorrectoConAvisos;
        }

        var push = st.TryGetProperty("push", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;
        if (push is not { } pu || !(pu.TryGetProperty("enabled", out var hab) && hab.ValueKind == JsonValueKind.True))
        {
            s.Aviso("push", "Push to the backend is turned off.");
        }
        else if (pu.TryGetProperty("last_success", out var ultimo) && ultimo.ValueKind == JsonValueKind.Number)
        {
            var cuando = DateTimeOffset.FromUnixTimeSeconds((long)ultimo.GetDouble()).ToLocalTime();
            s.Ok("push", $"Last successful push: {cuando.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}.");
        }
        else
        {
            var motivo = pu.TryGetProperty("last_error", out var err) && err.ValueKind == JsonValueKind.String ? $" Last error: {err.GetString()}" : "";
            s.Aviso("push", "No successful push yet." + motivo);
        }
        s.Ok("cola", $"Events in the capture queue: {Numero(st, "queue")}.");
        var purgados = push is { } q ? Numero(q, "purged_unacked_total") : "0";
        var descartes = Numero(st, "dropped");
        if (descartes != "0" || purgados != "0")
        {
            s.Aviso("descartes", $"Packets dropped: {descartes}; events purged unsent: {purgados}.");
        }
        else
        {
            s.Ok("descartes", "No drops.");
        }
        return s.CodigoValidacion();
    }

    private static string Numero(JsonElement e, string clave) =>
        e.TryGetProperty(clave, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "0";
}
