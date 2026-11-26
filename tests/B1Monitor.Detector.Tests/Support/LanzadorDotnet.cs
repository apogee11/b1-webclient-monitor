using System.Diagnostics;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>
/// El producto ya no tiene ningún .exe propio: detector y backend son ensamblados gestionados (<c>.dll</c>) que se ejecutan con el
/// <c>dotnet.exe</c> oficial. Las pruebas los lanzan igual. Si junto al ensamblado empaquetado hay un runtime privado
/// (<c>../runtime/dotnet.exe</c>, como en el paquete) se usa ese; si no, el <c>dotnet</c> del SDK que ejecuta las pruebas.
/// </summary>
public static class LanzadorDotnet
{
    public static string Dotnet(string dll)
    {
        var privado = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(dll)))!, "runtime", "dotnet.exe");
        if (File.Exists(privado))
        {
            return privado;
        }
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host))
        {
            return host;
        }
        var global = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        return File.Exists(global) ? global : "dotnet";
    }

    /// <summary>ProcessStartInfo que ejecuta <paramref name="dll"/> con <paramref name="argumentos"/> (el dll va el primero).</summary>
    public static ProcessStartInfo Crear(string dll, params string[] argumentos)
    {
        var psi = new ProcessStartInfo(Dotnet(dll));
        psi.ArgumentList.Add(dll);
        foreach (var a in argumentos)
        {
            psi.ArgumentList.Add(a);
        }
        return psi;
    }
}
