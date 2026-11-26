using System.Diagnostics;

namespace B1Monitor.Install.Tests.Support;

/// <summary>
/// Lo que deja una prueba real y cómo se deshace. Solo tareas
/// <c>TestSeidor*</c>, la carpeta de pruebas bajo %TEMP% y procesos <c>dotnet.exe</c> que corran desde ella. Nunca la raíz de C:\
/// (está protegida contra borrado).
/// </summary>
public static class LimpiezaPruebas
{
    public static readonly string Raiz = Path.Combine(Path.GetTempPath(), "B1MonitorTest");
    public const string Servicio = "TestSeidorB1MonitorDetector";

    public static void Limpiar()
    {
        Ejecutar("schtasks.exe", "/End", "/TN", Servicio);
        EsperarSinProcesos();
        Ejecutar("schtasks.exe", "/Delete", "/TN", Servicio, "/F");
        MatarProcesosDePrueba();
        for (var i = 0; i < 20 && Directory.Exists(Raiz); i++)
        {
            try
            {
                Directory.Delete(Raiz, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    public static bool ServicioExiste() => Ejecutar("schtasks.exe", "/Query", "/TN", Servicio) == 0;

    /// <summary>Procesos (dotnet.exe) que se están ejecutando desde la carpeta de pruebas.</summary>
    public static List<Process> ProcesosDePrueba() =>
        Process.GetProcessesByName("dotnet").Where(EsDePruebas).ToList();

    private static void MatarProcesosDePrueba()
    {
        foreach (var p in Process.GetProcessesByName("dotnet"))
        {
            if (EsDePruebas(p))
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(10_000);
            }
            p.Dispose();
        }
    }

    private static bool EsDePruebas(Process p)
    {
        try
        {
            return p.MainModule?.FileName.Contains(@"B1MonitorTest\", StringComparison.OrdinalIgnoreCase) == true;   // %TEMP% puede venir en formato 8.3 y la ruta del proceso en largo
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void EsperarSinProcesos()
    {
        for (var i = 0; i < 20 && ProcesosDePrueba().Count > 0; i++)
        {
            Thread.Sleep(500);
        }
    }

    private static int Ejecutar(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
