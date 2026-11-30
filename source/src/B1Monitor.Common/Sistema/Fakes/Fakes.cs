using B1Monitor.Common.Validacion;

namespace B1Monitor.Common.Sistema.Fakes;

/// <summary>Servicios de Windows en memoria. Guarda el orden de las operaciones en <see cref="Operaciones"/>.</summary>
public sealed class FakeServiceManager : IServiceManager
{
    private readonly Dictionary<string, (ServicioSpec Spec, EstadoServicio Estado)> _servicios = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Operaciones { get; } = [];

    public ServicioSpec? Spec(string nombre) => _servicios.TryGetValue(nombre, out var s) ? s.Spec : null;

    public EstadoServicio Estado(string nombre) => _servicios.TryGetValue(nombre, out var s) ? s.Estado : EstadoServicio.NoExiste;

    public void Instalar(ServicioSpec spec)
    {
        if (_servicios.ContainsKey(spec.Nombre))
        {
            throw new InvalidOperationException($"El servicio {spec.Nombre} ya existe.");
        }
        Operaciones.Add($"instalar {spec.Nombre}");
        _servicios[spec.Nombre] = (spec, EstadoServicio.Detenido);
    }

    public void Iniciar(string nombre)
    {
        Operaciones.Add($"iniciar {nombre}");
        _servicios[nombre] = (Existente(nombre).Spec, EstadoServicio.EnEjecucion);
    }

    public void Detener(string nombre)
    {
        Operaciones.Add($"detener {nombre}");
        _servicios[nombre] = (Existente(nombre).Spec, EstadoServicio.Detenido);
    }

    public void Eliminar(string nombre)
    {
        Operaciones.Add($"eliminar {nombre}");
        Existente(nombre);
        _servicios.Remove(nombre);
    }

    private (ServicioSpec Spec, EstadoServicio Estado) Existente(string nombre) =>
        _servicios.TryGetValue(nombre, out var s) ? s : throw new InvalidOperationException($"El servicio {nombre} no existe.");
}

/// <summary>Sistema de ficheros en memoria. Las rutas no distinguen mayúsculas (como Windows).</summary>
public sealed class FakeFileSystem : IFileSystem
{
    private readonly Dictionary<string, string> _ficheros = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directorios = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rutas a las que se aplicó <see cref="RestringirAcceso"/>.</summary>
    public HashSet<string> Restringidos { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tamaños declarados para ficheros que no tienen contenido (p. ej. el binario).</summary>
    public Dictionary<string, long> TamanosFalsos { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Ficheros => _ficheros.Keys;

    public bool ExisteFichero(string ruta) => _ficheros.ContainsKey(ruta) || TamanosFalsos.ContainsKey(ruta);

    public bool ExisteDirectorio(string ruta) => _directorios.Contains(ruta);

    public long TamanoFichero(string ruta) =>
        TamanosFalsos.TryGetValue(ruta, out var t) ? t
        : _ficheros.TryGetValue(ruta, out var c) ? System.Text.Encoding.UTF8.GetByteCount(c)
        : throw new FileNotFoundException("No existe el fichero.", ruta);

    public string LeerTexto(string ruta) =>
        _ficheros.TryGetValue(ruta, out var c) ? c : throw new FileNotFoundException("No existe el fichero.", ruta);

    /// <summary>Para simular un disco que falla: si devuelve true para (ruta, contenido), la escritura lanza <see cref="IOException"/>.</summary>
    public Func<string, string, bool>? FallaEscritura { get; set; }

    public void EscribirTexto(string ruta, string contenido)
    {
        if (FallaEscritura?.Invoke(ruta, contenido) == true)
        {
            throw new IOException("No hay espacio suficiente en el disco.");
        }
        _ficheros[ruta] = contenido;
    }

    public void CrearDirectorio(string ruta) => _directorios.Add(ruta);

    public void BorrarFichero(string ruta) => _ficheros.Remove(ruta);

    public void BorrarDirectorio(string ruta, bool recursivo)
    {
        var prefijo = ruta.TrimEnd('\\', '/') + "\\";
        if (!recursivo && _ficheros.Keys.Any(f => f.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException("El directorio no está vacío.");
        }
        foreach (var f in _ficheros.Keys.Where(f => f.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _ficheros.Remove(f);
        }
        _directorios.RemoveWhere(d => d.Equals(ruta, StringComparison.OrdinalIgnoreCase) || d.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> NombresEnDirectorio(string ruta)
    {
        var prefijo = ruta.TrimEnd('\\', '/') + "\\";
        return _ficheros.Keys.Concat(_directorios)
            .Where(r => r.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase))
            .Select(r => r[prefijo.Length..].Split('\\', '/')[0])
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void RestringirAcceso(string ruta) => Restringidos.Add(ruta);

    /// <summary>Accesos concedidos con <see cref="ConcederAcceso"/>: (ruta, cuenta, derecho).</summary>
    public List<(string Ruta, string Cuenta, DerechoAcceso Derecho)> Concedidos { get; } = [];

    /// <summary>Rutas (o carpetas madre) donde <see cref="PuedeEscribir"/> devuelve false.</summary>
    public HashSet<string> SinEscritura { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Espacio libre que devuelve <see cref="EspacioLibre"/> (null = no se sabe).</summary>
    public long? EspacioLibreFalso { get; set; } = 500_000_000_000;

    public void ConcederAcceso(string ruta, string cuenta, DerechoAcceso derecho) => Concedidos.Add((ruta, cuenta, derecho));

    /// <summary>Carpetas que cualquier cuenta ya puede leer (<see cref="CuentaPuedeLeer"/>).</summary>
    public HashSet<string> LecturaLibre { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Accesos revocados con <see cref="RevocarAcceso"/>: (ruta, cuenta).</summary>
    public List<(string Ruta, string Cuenta)> Revocados { get; } = [];

    public bool CuentaPuedeLeer(string ruta, string cuenta) => LecturaLibre.Contains(ruta);

    public void RevocarAcceso(string ruta, string cuenta) => Revocados.Add((ruta, cuenta));

    public bool PuedeEscribir(string ruta) =>
        !SinEscritura.Any(s => ruta.Equals(s, StringComparison.OrdinalIgnoreCase)
            || ruta.StartsWith(s.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase));

    public long? EspacioLibre(string ruta) => EspacioLibreFalso;
}

/// <summary>Perfiles de cuentas virtuales en memoria: registra qué se pidió borrar.</summary>
public sealed class FakePerfiles : IPerfilServicio
{
    public HashSet<string> Existentes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Eliminados { get; } = [];

    public bool Eliminar(string nombreServicio)
    {
        Eliminados.Add(nombreServicio);
        return Existentes.Remove(nombreServicio);
    }
}

/// <summary>Captura lo que escribiría la consola.</summary>
public sealed class FakeConsole : IConsole
{
    public List<string> Salida { get; } = [];

    public List<string> Errores { get; } = [];

    /// <summary>Todo lo escrito (salida y errores) en un solo texto, para comprobar que no hay secretos.</summary>
    public string Todo => string.Join('\n', Salida.Concat(Errores));

    public void EscribirLinea(string texto) => Salida.Add(texto);

    public void EscribirError(string texto) => Errores.Add(texto);
}

/// <summary>Sonda de puertos con un conjunto fijo de puertos «en escucha».</summary>
public sealed class FakePortProbe(params int[] escuchando) : IPortProbe
{
    private readonly HashSet<int> _escuchando = [.. escuchando];

    public bool Escucha(int puerto) => _escuchando.Contains(puerto);
}
