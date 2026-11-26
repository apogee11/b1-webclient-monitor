using System.Text;

namespace B1Monitor.Detector.Core.Logs;

/// <summary>
/// Seguimiento incremental (tail) de un fichero de texto que otro proceso sigue escribiendo: lee solo lo nuevo, devuelve
/// líneas completas (el resto sin <c>\n</c> espera al siguiente barrido), detecta truncados y se abre con
/// <see cref="FileShare.ReadWrite"/>|<see cref="FileShare.Delete"/> para no estorbar al escritor. Solo lectura.
/// </summary>
internal sealed class ColaFichero
{
    public const int TrozoMaximo = 4 * 1024 * 1024;

    public required string Ruta { get; init; }

    public long Pos { get; set; }

    public byte[] Resto { get; set; } = Array.Empty<byte>();

    /// <summary>Tras empezar a mitad de fichero (backfill) la primera línea puede estar cortada: se descarta.</summary>
    public bool DescartarPrimeraLinea { get; set; }

    public List<string> LeerLineas()
    {
        var vacio = new List<string>();
        byte[] trozo;
        try
        {
            var tam = new FileInfo(Ruta).Length;
            if (tam < Pos)
            {
                Pos = 0;
                Resto = Array.Empty<byte>();
                DescartarPrimeraLinea = false;
            }
            if (tam == Pos)
            {
                return vacio;
            }
            using var f = new FileStream(Ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(Pos, SeekOrigin.Begin);
            var buf = new byte[(int)Math.Min(TrozoMaximo, tam - Pos)];
            var n = f.Read(buf, 0, buf.Length);
            trozo = buf.AsSpan(0, n).ToArray();
            Pos += n;
        }
        catch (IOException)
        {
            return vacio;
        }
        catch (UnauthorizedAccessException)
        {
            return vacio;
        }
        var datos = new byte[Resto.Length + trozo.Length];
        Resto.CopyTo(datos, 0);
        trozo.CopyTo(datos, Resto.Length);
        var lineas = new List<string>();
        var ini = 0;
        for (var i = 0; i < datos.Length; i++)
        {
            if (datos[i] == (byte)'\n')
            {
                if (DescartarPrimeraLinea)
                {
                    DescartarPrimeraLinea = false;
                }
                else
                {
                    lineas.Add(Decodificar(datos.AsSpan(ini, i - ini)));
                }
                ini = i + 1;
            }
        }
        Resto = datos.AsSpan(ini).ToArray();
        return lineas;
    }

    private static string Decodificar(ReadOnlySpan<byte> bytes) =>
        new UTF8Encoding(false, false).GetString(bytes).TrimEnd('\r');
}
