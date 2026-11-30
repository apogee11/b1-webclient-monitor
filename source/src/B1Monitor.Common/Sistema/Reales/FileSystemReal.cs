using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace B1Monitor.Common.Sistema.Reales;

/// <summary>
/// Disco real. <see cref="RestringirAcceso"/> deja la ruta accesible solo a SYSTEM y Administradores (por SID, sin
/// depender del idioma de Windows): rompe la herencia y, en carpetas, la regla se hereda a lo que contenga.
/// </summary>
public sealed class FileSystemReal : IFileSystem
{
    private static readonly UTF8Encoding Utf8SinBom = new(false);

    public bool ExisteFichero(string ruta) => File.Exists(ruta);

    public bool ExisteDirectorio(string ruta) => Directory.Exists(ruta);

    public long TamanoFichero(string ruta) => new FileInfo(ruta).Length;

    public string LeerTexto(string ruta) => File.ReadAllText(ruta, Encoding.UTF8);

    public void EscribirTexto(string ruta, string contenido) => File.WriteAllText(ruta, contenido, Utf8SinBom);

    public void CrearDirectorio(string ruta) => Directory.CreateDirectory(ruta);

    public void BorrarFichero(string ruta) => File.Delete(ruta);

    public void BorrarDirectorio(string ruta, bool recursivo)
    {
        if (Directory.Exists(ruta))
        {
            Directory.Delete(ruta, recursivo);
        }
    }

    public IReadOnlyList<string> NombresEnDirectorio(string ruta) =>
        Directory.Exists(ruta) ? Directory.EnumerateFileSystemEntries(ruta).Select(e => Path.GetFileName(e)).ToList() : [];

    public void RestringirAcceso(string ruta)
    {
        var sistema = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administradores = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (Directory.Exists(ruta))
        {
            var seguridad = new DirectorySecurity();
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { sistema, administradores })
            {
                seguridad.AddAccessRule(new FileSystemAccessRule(
                    sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            // quien crea una carpeta puede cambiar sus permisos: se la queda Administradores (sin elevar no se puede, ni hace falta)
            using var yo = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(yo).IsInRole(WindowsBuiltInRole.Administrator))
            {
                seguridad.SetOwner(administradores);
            }
            new DirectoryInfo(ruta).SetAccessControl(seguridad);
        }
        else if (File.Exists(ruta))
        {
            var seguridad = new FileSecurity();
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { sistema, administradores })
            {
                seguridad.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            }
            new FileInfo(ruta).SetAccessControl(seguridad);
        }
        else
        {
            throw new FileNotFoundException("The path to restrict does not exist.", ruta);
        }
    }

    public void ConcederAcceso(string ruta, string cuenta, DerechoAcceso derecho)
    {
        SecurityIdentifier sid;
        try
        {
            sid = (SecurityIdentifier)new NTAccount(cuenta.Trim()).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            throw new InvalidOperationException($"The account '{cuenta}' does not exist on this machine.");
        }
        var derechos = derecho == DerechoAcceso.Lectura ? FileSystemRights.ReadAndExecute : FileSystemRights.Modify;
        if (Directory.Exists(ruta))
        {
            var info = new DirectoryInfo(ruta);
            var seguridad = info.GetAccessControl();
            seguridad.AddAccessRule(new FileSystemAccessRule(
                sid, derechos, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(seguridad);
        }
        else if (File.Exists(ruta))
        {
            var info = new FileInfo(ruta);
            var seguridad = info.GetAccessControl();
            seguridad.AddAccessRule(new FileSystemAccessRule(sid, derechos, AccessControlType.Allow));
            info.SetAccessControl(seguridad);
        }
        else
        {
            throw new FileNotFoundException("The path to grant access to does not exist.", ruta);
        }
    }

    private static SecurityIdentifier SidDe(string cuenta)
    {
        try
        {
            return (SecurityIdentifier)new NTAccount(cuenta.Trim()).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            throw new InvalidOperationException($"The account '{cuenta}' does not exist on this machine.");
        }
    }

    public bool CuentaPuedeLeer(string ruta, string cuenta)
    {
        var sid = SidDe(cuenta);
        var candidatos = new HashSet<SecurityIdentifier>
        {
            sid,
            new(WellKnownSidType.WorldSid, null),
            new(WellKnownSidType.AuthenticatedUserSid, null),
            new(WellKnownSidType.BuiltinUsersSid, null),
        };
        try
        {
            var seguridad = new DirectoryInfo(ruta).GetAccessControl();
            var lectura = FileSystemRights.ReadData | FileSystemRights.ListDirectory;
            var permitido = false;
            foreach (FileSystemAccessRule regla in seguridad.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (regla.IdentityReference is SecurityIdentifier quien && candidatos.Contains(quien) && (regla.FileSystemRights & lectura) != 0)
                {
                    if (regla.AccessControlType == AccessControlType.Deny)
                    {
                        return false;
                    }
                    permitido = true;
                }
            }
            return permitido;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void RevocarAcceso(string ruta, string cuenta)
    {
        var sid = SidDe(cuenta);
        if (!Directory.Exists(ruta))
        {
            return;
        }
        var info = new DirectoryInfo(ruta);
        var seguridad = info.GetAccessControl();
        seguridad.RemoveAccessRuleAll(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        info.SetAccessControl(seguridad);
    }

    public bool PuedeEscribir(string ruta)
    {
        var carpeta = PrimeraExistente(ruta);
        if (carpeta is null)
        {
            return false;
        }
        try
        {
            var prueba = Path.Combine(carpeta, ".b1monitor-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(prueba, [0]);
            File.Delete(prueba);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public long? EspacioLibre(string ruta)
    {
        var carpeta = PrimeraExistente(ruta);
        try
        {
            return carpeta is null ? null : new DriveInfo(Path.GetPathRoot(carpeta)!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? PrimeraExistente(string ruta)
    {
        try
        {
            for (var actual = Path.GetFullPath(ruta); actual is not null; actual = Path.GetDirectoryName(actual))
            {
                if (Directory.Exists(actual))
                {
                    return actual;
                }
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return null;
    }
}

/// <summary>Consola real: stdout para el progreso, stderr para los errores.</summary>
public sealed class ConsolaReal : IConsole
{
    public void EscribirLinea(string texto) => Console.Out.WriteLine(texto);

    public void EscribirError(string texto) => Console.Error.WriteLine(texto);
}
