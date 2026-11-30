namespace B1Monitor.Common.Sistema;

public enum EstadoServicio
{
    NoExiste,
    Detenido,
    EnEjecucion,
}

/// <summary>
/// Cómo se registra el «servicio» del producto: una tarea del Programador de tareas (ver <c>TareaProgramadaReal</c>) que lanza
/// <see cref="RutaExe"/> (el <c>dotnet.exe</c> firmado por Microsoft) con <see cref="Argumentos"/> (la dll del producto y <c>run</c>).
/// <see cref="Cuenta"/>: SYSTEM, NT AUTHORITY\LOCAL SERVICE o NT AUTHORITY\NETWORK SERVICE.
/// </summary>
public sealed record ServicioSpec(
    string Nombre,
    string NombreMostrado,
    string RutaExe,
    string Argumentos,
    string Cuenta,
    bool ReiniciarTrasFallo = true,
    string? CarpetaTrabajo = null);

/// <summary>Gestión de las tareas programadas del producto. La implementación real usa el Programador de tareas; las pruebas usan <c>FakeServiceManager</c>.</summary>
public interface IServiceManager
{
    EstadoServicio Estado(string nombre);

    void Instalar(ServicioSpec spec);

    void Iniciar(string nombre);

    void Detener(string nombre);

    void Eliminar(string nombre);
}

/// <summary>Acceso al sistema de ficheros, para poder probar los subcomandos sin tocar el disco.</summary>
public interface IFileSystem
{
    bool ExisteFichero(string ruta);

    bool ExisteDirectorio(string ruta);

    long TamanoFichero(string ruta);

    string LeerTexto(string ruta);

    void EscribirTexto(string ruta, string contenido);

    void CrearDirectorio(string ruta);

    void BorrarFichero(string ruta);

    void BorrarDirectorio(string ruta, bool recursivo);

    /// <summary>Nombres (sin ruta) de lo que hay directamente dentro de la carpeta; vacío si no existe.</summary>
    IReadOnlyList<string> NombresEnDirectorio(string ruta);

    /// <summary>Deja la ruta accesible solo a SYSTEM y Administradores (los secretos y los datos viven ahí).</summary>
    void RestringirAcceso(string ruta);

    /// <summary>Añade a la ruta (carpeta o fichero) el permiso de <paramref name="cuenta"/> (p. ej. <c>NT SERVICE\SeidorB1MonitorBackend</c>), heredable en carpetas.</summary>
    void ConcederAcceso(string ruta, string cuenta, DerechoAcceso derecho);

    /// <summary>
    /// ¿La <paramref name="cuenta"/> ya puede leer la carpeta (ACE propio o de Todos/Usuarios/Usuarios autenticados, heredado o no)?
    /// Sirve para no tocar el ACL de carpetas ajenas (los logs de SAP) cuando no hace falta.
    /// </summary>
    bool CuentaPuedeLeer(string ruta, string cuenta);

    /// <summary>Quita las reglas explícitas de <paramref name="cuenta"/> sobre la ruta (deshace <see cref="ConcederAcceso"/>). No falla si no había.</summary>
    void RevocarAcceso(string ruta, string cuenta);

    /// <summary>
    /// ¿Se puede escribir en la carpeta, o en la primera carpeta existente por encima si aún no existe? Crea y borra un fichero
    /// temporal al probarlo: no deja nada.
    /// </summary>
    bool PuedeEscribir(string ruta);

    /// <summary>Bytes libres del disco donde está (o estaría) la ruta; null si no se puede saber.</summary>
    long? EspacioLibre(string ruta);
}

/// <summary>Permiso que se concede a una cuenta de servicio sobre una carpeta o fichero.</summary>
public enum DerechoAcceso
{
    Lectura,
    Modificacion,
}

/// <summary>Salida de consola (stdout/stderr) abstraída para capturarla en las pruebas.</summary>
public interface IConsole
{
    void EscribirLinea(string texto);

    void EscribirError(string texto);
}

/// <summary>
/// El perfil que Windows crea para la cuenta virtual de un servicio (<c>C:\Windows\ServiceProfiles\&lt;servicio&gt;</c>): sobrevive a
/// «sc delete» y guarda claves privadas del certificado y temporales. La desinstalación lo elimina.
/// </summary>
public interface IPerfilServicio
{
    /// <summary>Borra el perfil de la cuenta virtual del servicio si existe. Devuelve true si lo había y se borró.</summary>
    bool Eliminar(string nombreServicio);
}
