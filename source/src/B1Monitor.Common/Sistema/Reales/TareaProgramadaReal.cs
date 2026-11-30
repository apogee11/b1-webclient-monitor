using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Common.Sistema.Reales;

/// <summary>
/// «Servicio» del producto = tarea del Programador de tareas de Windows (API COM <c>Schedule.Service</c>), no un servicio de
/// Windows. Así no hay ningún ejecutable propio que registrar: la tarea lanza el <c>dotnet.exe</c> firmado por Microsoft con
/// el ensamblado del producto. Se arranca con el equipo (disparador de inicio), como SYSTEM o la cuenta de servicio indicada,
/// sin límite de tiempo y con reinicio automático ante fallo. Solo toca tareas cuyo nombre empieza por «Seidor» o
/// «TestSeidor» (<see cref="ValidadorRespuestas.NombreServicioValido"/>): nunca una tarea de SAP ni del sistema.
/// </summary>
public sealed class TareaProgramadaReal : IServiceManager
{
    private const int ErrorNoEncontrado = unchecked((int)0x80070002);     // ERROR_FILE_NOT_FOUND: la tarea no existe
    private const int ErrorRutaNoEncontrada = unchecked((int)0x80070003);
    private const int TareaCrearOActualizar = 6;
    private const int TareaLogonCuentaDeServicio = 5;
    private const int TareaEstadoEnCola = 2;
    private const int TareaEstadoEjecutando = 4;
    private static readonly TimeSpan EsperaMaxima = TimeSpan.FromSeconds(40);

    public EstadoServicio Estado(string nombre)
    {
        Comprobar(nombre);
        var estado = Consultar(nombre);
        return estado switch
        {
            null => EstadoServicio.NoExiste,
            TareaEstadoEjecutando or TareaEstadoEnCola => EstadoServicio.EnEjecucion,
            _ => EstadoServicio.Detenido,
        };
    }

    public void Instalar(ServicioSpec spec)
    {
        Comprobar(spec.Nombre);
        var xml = Xml(spec);
        try
        {
            dynamic carpeta = Carpeta();
            // La cuenta (SID de SYSTEM / LOCAL SERVICE) va en el XML; la tarea se registra como de «cuenta de servicio» (sin contraseña).
            carpeta.RegisterTask(spec.Nombre, xml, TareaCrearOActualizar, null, null, TareaLogonCuentaDeServicio, null);
        }
        catch (Exception e) when (EsErrorDelProgramador(e))
        {
            throw new InvalidOperationException($"Could not create the scheduled task {spec.Nombre}: {e.Message.Trim()}", e);
        }
    }

    public void Iniciar(string nombre)
    {
        Comprobar(nombre);
        try
        {
            dynamic tarea = Tarea(nombre) ?? throw new InvalidOperationException($"The scheduled task {nombre} does not exist.");
            if (tarea.State != TareaEstadoEjecutando)
            {
                tarea.Run(null);
            }
        }
        catch (Exception e) when (EsErrorDelProgramador(e))
        {
            throw new InvalidOperationException($"Could not start the task {nombre}: {e.Message.Trim()}", e);
        }
        Esperar(nombre, e => e == TareaEstadoEjecutando, $"The task {nombre} never reached the running state.");
    }

    public void Detener(string nombre)
    {
        Comprobar(nombre);
        string? exe = null;
        try
        {
            dynamic? tarea = Tarea(nombre);
            exe = tarea is null ? null : (string?)tarea.Definition.Actions.Item(1).Path;     // las colecciones COM empiezan en 1
            tarea?.Stop(0);
        }
        catch (Exception e) when (EsErrorDelProgramador(e))
        {
            throw new InvalidOperationException($"Could not stop the task {nombre}: {e.Message.Trim()}", e);
        }
        Esperar(nombre, e => e is not (TareaEstadoEjecutando or TareaEstadoEnCola), $"The task {nombre} never stopped.");
        EsperarFinDeProcesos(exe);
    }

    /// <summary>
    /// El Programador marca la tarea como parada antes de que el proceso haya terminado del todo (puede seguir con ficheros abiertos, p. ej. la
    /// BD). Se espera a que acaben los procesos de ESE ejecutable (el dotnet.exe del runtime privado de la instalación, que es único por
    /// producto) y, pasado un margen, se terminan. Nunca se toca el propio proceso que está desinstalando.
    /// </summary>
    private static void EsperarFinDeProcesos(string? exe)
    {
        if (string.IsNullOrEmpty(exe))
        {
            return;
        }
        var limite = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var vivos = ProcesosDe(exe);
            try
            {
                if (vivos.Count == 0)
                {
                    return;
                }
                if (DateTime.UtcNow >= limite)
                {
                    foreach (var p in vivos)
                    {
                        try
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(5000);
                        }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            // ya había terminado
                        }
                    }
                    return;
                }
            }
            finally
            {
                foreach (var p in vivos)
                {
                    p.Dispose();
                }
            }
            Thread.Sleep(300);
        }
    }

    private static List<Process> ProcesosDe(string exe)
    {
        var res = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try
            {
                if (p.Id != Environment.ProcessId && string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                {
                    res.Add(p);
                    continue;
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // proceso ajeno o que acaba de terminar: no es de este producto
            }
            p.Dispose();
        }
        return res;
    }

    public void Eliminar(string nombre)
    {
        Comprobar(nombre);
        try
        {
            dynamic carpeta = Carpeta();
            if (Tarea(nombre) is not null)
            {
                carpeta.DeleteTask(nombre, 0);
            }
        }
        catch (Exception e) when (EsErrorDelProgramador(e) && e.HResult is not (ErrorNoEncontrado or ErrorRutaNoEncontrada))
        {
            throw new InvalidOperationException($"Could not delete the task {nombre}: {e.Message.Trim()}", e);
        }
        Esperar(nombre, _ => false, $"The task {nombre} is still registered.", hastaQueNoExista: true);
    }

    /// <summary>.NET convierte algunos HRESULT de COM en IOException, UnauthorizedAccessException...: todos son fallos del Programador.</summary>
    private static bool EsErrorDelProgramador(Exception e) =>
        e is COMException or IOException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static void Comprobar(string nombre)
    {
        if (!ValidadorRespuestas.NombreServicioValido(nombre))
        {
            throw new ArgumentException($"Task name not allowed: '{nombre}'. It must start with Seidor or TestSeidor.", nameof(nombre));
        }
    }

    private static dynamic Carpeta()
    {
        var tipo = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("This Windows has no Task Scheduler (Schedule.Service).");
        dynamic servicio = Activator.CreateInstance(tipo)!;
        servicio.Connect();
        return servicio.GetFolder("\\");
    }

    /// <summary>La tarea o null si no existe.</summary>
    private static dynamic? Tarea(string nombre)
    {
        try
        {
            dynamic carpeta = Carpeta();
            return carpeta.GetTask(nombre);
        }
        catch (Exception e) when (e.HResult is ErrorNoEncontrado or ErrorRutaNoEncontrada)
        {
            return null;
        }
    }

    /// <summary>Estado en bruto del Programador (1 deshabilitada, 2 en cola, 3 lista, 4 ejecutándose) o null si no existe.</summary>
    private static int? Consultar(string nombre)
    {
        try
        {
            dynamic? tarea = Tarea(nombre);
            return tarea is null ? null : (int)tarea.State;
        }
        catch (Exception e) when (EsErrorDelProgramador(e))
        {
            throw new InvalidOperationException($"Could not query the task {nombre}: {e.Message.Trim()}", e);
        }
    }

    private static void Esperar(string nombre, Func<int, bool> cumple, string mensaje, bool hastaQueNoExista = false)
    {
        var limite = DateTime.UtcNow + EsperaMaxima;
        while (DateTime.UtcNow < limite)
        {
            var estado = Consultar(nombre);
            if (hastaQueNoExista ? estado is null : estado is { } e && cumple(e))
            {
                return;
            }
            Thread.Sleep(300);
        }
        throw new TimeoutException(mensaje);
    }

    /// <summary>SID de la cuenta con la que corre la tarea. Solo SYSTEM, LOCAL SERVICE y NETWORK SERVICE (sin contraseña).</summary>
    public static string SidDeCuenta(string cuenta) => cuenta.Trim().ToUpperInvariant() switch
    {
        "SYSTEM" or "LOCALSYSTEM" or @"NT AUTHORITY\SYSTEM" => "S-1-5-18",
        "LOCAL SERVICE" or "LOCALSERVICE" or @"NT AUTHORITY\LOCAL SERVICE" or @"NT AUTHORITY\LOCALSERVICE" => "S-1-5-19",
        "NETWORK SERVICE" or "NETWORKSERVICE" or @"NT AUTHORITY\NETWORK SERVICE" or @"NT AUTHORITY\NETWORKSERVICE" => "S-1-5-20",
        _ => throw new ArgumentException($"Account not supported for the task: '{cuenta}'. Use SYSTEM, NT AUTHORITY\\LOCAL SERVICE or NT AUTHORITY\\NETWORK SERVICE.", nameof(cuenta)),
    };

    /// <summary>Definición de la tarea (esquema 1.4 del Programador de tareas).</summary>
    public static string Xml(ServicioSpec s)
    {
        var sid = SidDeCuenta(s.Cuenta);
        var trabajo = s.CarpetaTrabajo is { Length: > 0 } c ? $"<WorkingDirectory>{SecurityElement.Escape(c)}</WorkingDirectory>" : "";
        // RestartOnFailure solo cubre un fallo al ARRANCAR la tarea: si el proceso muere después (error, taskkill, antivirus) el Programador no
        // lo reinicia. Por eso, además, un disparador repetido (cada 2 min, indefinido) que lanza la tarea si no está en marcha;
        // con IgnoreNew no hace nada mientras el proceso vive. Consecuencia: una parada manual dura como mucho 2 min (para parar de
        // verdad: deshabilitar la tarea o desinstalar).
        var vigilante = s.ReiniciarTrasFallo
            ? "<TimeTrigger><Repetition><Interval>PT2M</Interval></Repetition><StartBoundary>2000-01-01T00:00:00</StartBoundary><Enabled>true</Enabled></TimeTrigger>"
            : "";
        var reinicio = s.ReiniciarTrasFallo ? "<RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>" : "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>Seidor</Author>
                <Description>{SecurityElement.Escape(s.NombreMostrado)}</Description>
              </RegistrationInfo>
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                  <Delay>PT30S</Delay>
                </BootTrigger>
                {vigilante}
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{sid}</UserId>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>6</Priority>
                {reinicio}
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(s.RutaExe)}</Command>
                  <Arguments>{SecurityElement.Escape(s.Argumentos)}</Arguments>
                  {trabajo}
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
