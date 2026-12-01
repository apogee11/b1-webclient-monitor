using System.Diagnostics;
using System.Text;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Install.Tests.Support;

/// <summary>Ejecuta un trozo de PowerShell 5.1 (el de Windows Server 2019) desde las pruebas, guardado como .ps1 con BOM como los instaladores.</summary>
public static class PowerShellEjecutor
{
    public static string CarpetaInstaladores => Path.Combine(RepoPaths.Raiz, "..", "installer");

    public static string CarpetaLib => Path.Combine(CarpetaInstaladores, "lib");

    public static string CarpetaBranding => Path.Combine(CarpetaLib, "assets");

    /// <summary>Carpeta del ensamblado del detector compilado (no es el publicado: es la salida normal de <c>dotnet build</c>).</summary>
    public static string CarpetaDetectorCompilado()
    {
        var configuracion = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;       // Debug o Release
        return Path.Combine(RepoPaths.Raiz, "src", "B1Monitor.Detector", "bin", configuracion, "net10.0", "win-x64");
    }

    public static string DllDetectorCompilado => Path.Combine(CarpetaDetectorCompilado(), "B1Monitor.Detector.dll");

    /// <summary>Corre <paramref name="script"/> (texto) y devuelve (código de salida, stdout, stderr). Nunca eleva ni toca el sistema por sí mismo.</summary>
    public static (int Codigo, string Salida, string Errores) Ejecutar(string script, TimeSpan? limite = null, params string[] argumentos)
    {
        var carpeta = Path.Combine(Path.GetTempPath(), "b1mon_ps_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(carpeta);
        try
        {
            var ruta = Path.Combine(carpeta, "prueba.ps1");
            File.WriteAllText(ruta, "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\r\n" + script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", ruta }.Concat(argumentos))
            {
                psi.ArgumentList.Add(a);
            }
            using var p = Process.Start(psi)!;
            var salida = p.StandardOutput.ReadToEndAsync();
            var errores = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(limite ?? TimeSpan.FromMinutes(3)))
            {
                p.Kill(entireProcessTree: true);
                throw new TimeoutException("PowerShell no terminó a tiempo.");
            }
            return (p.ExitCode, salida.GetAwaiter().GetResult(), errores.GetAwaiter().GetResult());
        }
        finally
        {
            try
            {
                Directory.Delete(carpeta, recursive: true);
            }
            catch (IOException)
            {
                // carpeta temporal del sistema: no importa
            }
        }
    }
}
