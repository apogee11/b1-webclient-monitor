using System.Globalization;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Salida;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Backend.Core.Comandos;

public sealed partial class ComandosBackend
{
    /// <summary>
    /// <c>install-service</c>: registra la tarea programada (arranca con el equipo, reinicio automático) que ejecuta
    /// <c>runtime\dotnet.exe app\B1Monitor.Backend.dll run</c> con la cuenta <c>NT AUTHORITY\LOCAL SERVICE</c> (sin privilegios
    /// de administrador), da a esa cuenta solo lo que necesita (datos y logs: modificar; carpeta de instalación y certificado: leer),
    /// la arranca y comprueba por HTTPS, con pinning de la huella de su propio certificado, que responde. Si algo falla tras
    /// registrarla, la para y la elimina (código 2); los datos se conservan.
    /// </summary>
    private async Task<CodigoSalida> InstalarServicioAsync(Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidarEmitiendo(r, s, todos: false, comprobarPfx: false))
        {
            s.Error("install-service", "Nothing was installed. Fix the errors above.");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasBackend.Desde(r);
        var requisitos = new (string Ruta, string Falta)[]
        {
            (rutas.Dotnet, $"Private runtime {rutas.Dotnet} not found (the package 'runtime' folder)."),
            (rutas.Dll, $"Assembly {rutas.Dll} not found."),
            (rutas.Config, $"{rutas.Config} is missing: run 'init' first."),
        };
        var faltan = requisitos.Where(q => !entorno.Fs.ExisteFichero(q.Ruta)).ToList();
        foreach (var (_, falta) in faltan)
        {
            s.Error("install-service", falta);
        }
        var estadoCert = entorno.Certificados.Estado(rutas.Tls);
        if (!estadoCert.Existe)
        {
            s.Error("install-service", $"No certificate in {rutas.Tls}. Run 'init' first.");
        }
        if (faltan.Count > 0 || !estadoCert.Existe)
        {
            return CodigoSalida.ErrorValidacion;
        }
        var puerto = int.Parse(r.ServidorPuerto.Trim(), CultureInfo.InvariantCulture);
        var cuenta = CuentaServicio(r);

        s.Inicio("servicio", $"Creating the scheduled task {r.NombreServicio} (account {cuenta}).");
        var mostrado = r.NombreServicio.StartsWith("Test", StringComparison.Ordinal) ? "[PRUEBA] " + NombreMostrado : NombreMostrado;
        entorno.Servicios.Instalar(new ServicioSpec(r.NombreServicio, mostrado, rutas.Dotnet, $"\"{rutas.Dll}\" run --config \"{rutas.Config}\"", cuenta,
            CarpetaTrabajo: Path.GetDirectoryName(rutas.Dll)));
        try
        {
            entorno.Fs.ConcederAcceso(rutas.Datos, cuenta, DerechoAcceso.Modificacion);
            entorno.Fs.ConcederAcceso(rutas.Logs, cuenta, DerechoAcceso.Modificacion);
            entorno.Fs.ConcederAcceso(rutas.Instalacion, cuenta, DerechoAcceso.Lectura);
            entorno.Fs.ConcederAcceso(rutas.Tls, cuenta, DerechoAcceso.Lectura);
            s.Ok("servicio", "Task created. It starts with the machine and restarts if it stops.");

            s.Inicio("arranque", "Starting the task.");
            entorno.Servicios.Iniciar(r.NombreServicio);
            s.Ok("arranque", "Task running.");
            s.Inicio("salud", $"Checking https://127.0.0.1:{puerto}/api/version.");
            var version = await EsperarSaludAsync(puerto, estadoCert.Huella!, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The server did not answer over HTTPS with the expected certificate in time (is another process using the port, or can the service not read the certificate?).");
            s.Ok("salud", $"The server answers over HTTPS (version {version.Version}).");
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            s.Error("install-service", $"{e.Message} Removing the task. Data is kept.");
            Deshacer(r.NombreServicio, s);
            return CodigoSalida.ErrorEjecucion;
        }
        return s.CodigoValidacion();
    }

    private async Task<RespuestaVersion?> EsperarSaludAsync(int puerto, string huella, CancellationToken ct)
    {
        for (var i = 0; i < entorno.IntentosSalud; i++)
        {
            var v = await entorno.Api.VersionAsync(puerto, huella, ct).ConfigureAwait(false);
            if (v is not null && v.Huella.Equals(huella, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
            await entorno.Esperar(entorno.EsperaSalud, ct).ConfigureAwait(false);
        }
        return null;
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
            entorno.Perfiles.Eliminar(nombre);
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException)
        {
            s.Aviso("install-service", $"Could not undo everything: {e.Message}");
        }
    }

    /// <summary>
    /// <c>uninstall</c>: para y elimina el servicio. Los datos (BD, ajustes, certificado) se
    /// conservan salvo con <c>--purge</c>. No toca la carpeta de instalación (la quita el script, que vive en ella).
    /// </summary>
    private CodigoSalida Desinstalar(ArgumentosBackend a, Respuestas r, SalidaPasos s)
    {
        if (!ValidadorRespuestas.NombreServicioValido(r.NombreServicio))
        {
            s.Error("general.nombre_servicio", "Must start with 'Seidor' (or 'TestSeidor' in tests).");
            return CodigoSalida.ErrorValidacion;
        }
        var rutas = RutasBackend.Desde(r);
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
        if (entorno.Perfiles.Eliminar(r.NombreServicio))
        {
            s.Ok("perfil", "Service account profile removed.");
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

    /// <summary>
    /// --purge solo borra lo que reconoce como suyo: la carpeta de datos debe estar vacía o contener alguno de los ficheros del
    /// servidor, y la de logs estar vacía o contener solo ficheros <c>.log</c>.
    /// </summary>
    private string? MotivoNoPurgable(RutasBackend rutas)
    {
        string[] marcasDatos = ["config.json", "monitor.sqlite", "runtime_settings.json", "tls", ".net"];
        var datos = entorno.Fs.NombresEnDirectorio(rutas.Datos);
        if (datos.Count > 0 && !datos.Any(n => marcasDatos.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            return $"The data folder {rutas.Datos} is not empty and does not look like the central server's (no config.json, monitor.sqlite or tls): not deleted.";
        }
        var logs = entorno.Fs.NombresEnDirectorio(rutas.Logs);
        if (!rutas.Logs.StartsWith(rutas.Datos.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            && logs.Any(n => !n.EndsWith(".log", StringComparison.OrdinalIgnoreCase)))
        {
            return $"The log folder {rutas.Logs} contains something other than .log files: not deleted.";
        }
        return null;
    }

    /// <summary><c>status</c>: servicio, versión, certificado y detectores (consultando el propio servicio por HTTPS con pinning).</summary>
    private async Task<CodigoSalida> EstadoAsync(Respuestas r, SalidaPasos s, CancellationToken ct)
    {
        if (!ValidadorRespuestas.NombreServicioValido(r.NombreServicio) || !int.TryParse(r.ServidorPuerto, out var puerto))
        {
            s.Error("status", "The answers file has no valid service name or port.");
            return CodigoSalida.ErrorValidacion;
        }
        s.Ok("version", $"B1Monitor.Backend {entorno.Version}");
        var rutas = RutasBackend.Desde(r);
        var cert = entorno.Certificados.Estado(rutas.Tls);
        if (cert.Existe)
        {
            s.Ok("certificado", $"Expires {cert.NotAfter!.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.");
        }
        else
        {
            s.Aviso("certificado", $"Certificate not found in {rutas.Tls}.");
        }
        switch (entorno.Servicios.Estado(r.NombreServicio))
        {
            case EstadoServicio.NoExiste:
                s.Error("servicio", $"The service {r.NombreServicio} is not installed.");
                return CodigoSalida.ErrorEjecucion;
            case EstadoServicio.Detenido:
                s.Aviso("servicio", $"{r.NombreServicio}: stopped.");
                return CodigoSalida.CorrectoConAvisos;
        }
        s.Ok("servicio", $"{r.NombreServicio}: running.");
        if (!cert.Existe)
        {
            return CodigoSalida.CorrectoConAvisos;
        }
        var v = await entorno.Api.VersionAsync(puerto, cert.Huella!, ct).ConfigureAwait(false);
        if (v is null)
        {
            s.Aviso("api", $"The server did not answer over HTTPS on port {puerto} with the expected certificate.");
            return CodigoSalida.CorrectoConAvisos;
        }
        s.Ok("api", $"Answers over HTTPS (version {v.Version}).");
        var d = await entorno.Api.DetectoresAsync(puerto, cert.Huella!, ct).ConfigureAwait(false);
        if (d is { } det)
        {
            s.Ok("detectores", $"{det.Total} detectors registered, {det.Activos} sending data.");
        }
        return s.CodigoValidacion();
    }
}
