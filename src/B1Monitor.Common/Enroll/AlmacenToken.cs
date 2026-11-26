using B1Monitor.Common.Sistema;

namespace B1Monitor.Common.Enroll;

/// <summary>
/// Guarda el token del detector en un fichero accesible solo a SYSTEM y Administradores. El fichero se crea vacío y
/// se restringe ANTES de escribir el token, para que nunca exista con permisos abiertos. No expone ni imprime el valor
/// salvo en <see cref="Leer"/>, que es para el propio detector.
/// </summary>
public sealed class AlmacenToken(IFileSystem fs, string ruta)
{
    public string Ruta { get; } = ruta;

    public bool Existe => fs.ExisteFichero(Ruta);

    /// <summary>
    /// Comprueba ANTES de canjear un código que el token se podrá escribir: crea la carpeta y un fichero vacío con ACL
    /// restringida (devuelve true: el llamante debe <see cref="Borrar"/> ese marcador si el alta no llega a completarse), o, si
    /// ya hay token, lo reescribe igual sin cambiarlo (devuelve false). Lanza IOException/UnauthorizedAccessException si no se puede.
    /// </summary>
    public bool Preparar()
    {
        if (Path.GetDirectoryName(Ruta) is { Length: > 0 } carpeta)
        {
            fs.CrearDirectorio(carpeta);
        }
        if (Existe)
        {
            fs.EscribirTexto(Ruta, fs.LeerTexto(Ruta));
            return false;
        }
        fs.EscribirTexto(Ruta, "");
        fs.RestringirAcceso(Ruta);
        return true;
    }

    public void Guardar(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("The token is empty.", nameof(token));
        }
        if (Path.GetDirectoryName(Ruta) is { Length: > 0 } carpeta)
        {
            fs.CrearDirectorio(carpeta);
        }
        fs.EscribirTexto(Ruta, "");
        fs.RestringirAcceso(Ruta);
        fs.EscribirTexto(Ruta, token.Trim());
    }

    /// <summary>El token guardado, o null si no hay fichero o está vacío.</summary>
    public string? Leer() => Existe && fs.LeerTexto(Ruta).Trim() is { Length: > 0 } t ? t : null;

    public void Borrar()
    {
        if (Existe)
        {
            fs.BorrarFichero(Ruta);
        }
    }

    public override string ToString() => $"AlmacenToken({Ruta})";
}
