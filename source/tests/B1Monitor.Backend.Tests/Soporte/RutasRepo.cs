namespace B1Monitor.Backend.Tests.Soporte;

/// <summary>Localiza la raíz del repositorio y los golden desde el directorio de pruebas.</summary>
public static class RutasRepo
{
    public static string Raiz { get; } = Buscar();

    public static string Golden => Path.Combine(Raiz, "tests", "golden");

    private static string Buscar()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "B1Monitor.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("No se encuentra la raíz del repositorio (B1Monitor.sln).");
    }
}
