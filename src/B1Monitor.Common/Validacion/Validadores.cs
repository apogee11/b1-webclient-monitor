namespace B1Monitor.Common.Validacion;

/// <summary>Resultado de validar una lista de puertos escrita a mano.</summary>
public sealed record ResultadoLista(IReadOnlyList<int> Puertos, IReadOnlyList<Hallazgo> Hallazgos)
{
    /// <summary>«10 nodos», «1 nodo»...</summary>
    public string Recuento => Validadores.Recuento(Puertos.Count);

    public bool TieneErrores => Hallazgos.Any(h => h.Nivel == NivelValidacion.Error);
}

/// <summary>Reglas de validación compartidas por los instaladores y los subcomandos (sin interfaz).</summary>
public static class Validadores
{
    public const string TextoSinRangos = "No ranges: type each port, separated by commas";

    public static string Recuento(int n) => n == 1 ? "1 node" : $"{n} nodes";

    /// <summary>Un puerto TCP: entero entre 1 y 65535.</summary>
    public static Hallazgo ValidarPuerto(string campo, string? texto)
    {
        var t = (texto ?? "").Trim();
        if (t.Length == 0)
        {
            return Hallazgo.Error(campo, "Port is missing.");
        }
        return t.Length <= 5 && t.All(char.IsAsciiDigit) && int.Parse(t) is >= 1 and <= 65535
            ? Hallazgo.Ok(campo)
            : Hallazgo.Error(campo, "The port must be a number between 1 and 65535.");
    }

    /// <summary>Lista de puertos separados por comas. Rechaza rangos, valores no numéricos y repetidos.</summary>
    public static ResultadoLista ValidarListaPuertos(string campo, string? texto)
    {
        var hallazgos = new List<Hallazgo>();
        var puertos = new List<int>();
        var partes = (texto ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (partes.All(p => p.Length == 0))
        {
            hallazgos.Add(Hallazgo.Error(campo, "Enter at least one port."));
            return new ResultadoLista(puertos, hallazgos);
        }
        foreach (var p in partes)
        {
            if (p.Length == 0)
            {
                hallazgos.Add(Hallazgo.Error(campo, "Extra comma: a port is missing between commas."));
            }
            else if (p.Contains('-'))
            {
                hallazgos.Add(Hallazgo.Error(campo, TextoSinRangos));
            }
            else if (ValidarPuerto(campo, p).Nivel != NivelValidacion.Ok)
            {
                hallazgos.Add(Hallazgo.Error(campo, $"'{p}' is not a valid port (1-65535)."));
            }
            else
            {
                var n = int.Parse(p);
                if (puertos.Contains(n))
                {
                    hallazgos.Add(Hallazgo.Error(campo, $"Port {n} is repeated."));
                }
                else
                {
                    puertos.Add(n);
                }
            }
        }
        if (hallazgos.Count == 0)
        {
            hallazgos.Add(Hallazgo.Ok(campo, Recuento(puertos.Count)));
        }
        return new ResultadoLista(puertos, hallazgos);
    }

    /// <summary>
    /// Puertos repetidos entre los servicios y los nodos de la máquina (bloquea). Cada elemento es (nombre, puerto);
    /// el nombre sale en el mensaje para saber quién choca con quién.
    /// </summary>
    public static IReadOnlyList<Hallazgo> ValidarDuplicados(IEnumerable<(string Nombre, int Puerto)> usos)
    {
        var res = new List<Hallazgo>();
        foreach (var g in usos.GroupBy(u => u.Puerto).Where(g => g.Count() > 1).OrderBy(g => g.Key))
        {
            var quienes = string.Join(" and ", g.Select(u => u.Nombre));
            res.Add(Hallazgo.Error(g.First().Nombre, $"Port {g.Key} is used twice, by {quienes}."));
        }
        return res;
    }

    /// <summary>Aviso (no bloquea) si nada escucha en el puerto: puede que el servicio aún no esté arrancado.</summary>
    public static Hallazgo ComprobarEscucha(string campo, int puerto, IPortProbe sonda) =>
        sonda.Escucha(puerto)
            ? Hallazgo.Ok(campo, $"Port {puerto} is listening.")
            : Hallazgo.Aviso(campo, $"Nothing is listening on port {puerto} of this machine.");
}
