namespace B1Monitor.Install.Tests.Support;

/// <summary>
/// Copia el runtime .NET de este equipo (<c>dotnet.exe</c>, <c>host\fxr</c> y los dos frameworks compartidos) a una carpeta: es lo
/// que lleva el paquete como <c>runtime\</c>. Todo es de Microsoft y viene firmado; aquí solo se usa para las pruebas reales.
/// </summary>
public static class RuntimePrivado
{
    public static void Copiar(string destino)
    {
        var origen = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        Directory.CreateDirectory(destino);
        File.Copy(Path.Combine(origen, "dotnet.exe"), Path.Combine(destino, "dotnet.exe"), overwrite: true);
        CopiarVersion(Path.Combine(origen, "host", "fxr"), Path.Combine(destino, "host", "fxr"), null);
        foreach (var marco in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
        {
            CopiarVersion(Path.Combine(origen, "shared", marco), Path.Combine(destino, "shared", marco), null);
        }
    }

    private static void CopiarVersion(string origen, string destino, string? version)
    {
        var elegida = version ?? Path.GetFileName(Directory.GetDirectories(origen, $"{Environment.Version.Major}.*").OrderBy(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0)).Last());
        CopiarCarpeta(Path.Combine(origen, elegida), Path.Combine(destino, elegida));
    }

    public static void CopiarCarpeta(string origen, string destino)
    {
        Directory.CreateDirectory(destino);
        foreach (var f in Directory.GetFiles(origen))
        {
            File.Copy(f, Path.Combine(destino, Path.GetFileName(f)), overwrite: true);
        }
        foreach (var d in Directory.GetDirectories(origen))
        {
            CopiarCarpeta(d, Path.Combine(destino, Path.GetFileName(d)));
        }
    }
}
