using System.Globalization;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Filtros comunes de <c>series</c> y <c>window</c> (los mismos que la tabla de Tráfico). Réplica de <c>Filters</c> de <c>eventstore.py</c>.</summary>
public sealed class Filters
{
    private static readonly int[] ClasesValidas = [0, 2, 3, 4, 5];
    private static readonly int[] ClasesError = [4, 5, 0];

    /// <param name="services">Servicios; vacío o <c>null</c> = todos.</param>
    /// <param name="cls">Clases de estado (0, 2..5); <c>null</c> = todas, conjunto vacío = ninguna.</param>
    /// <param name="kinds">Tipos de evento (http, flow, ws); vacío o <c>null</c> = todos.</param>
    /// <param name="q">Texto que debe contener la URL.</param>
    /// <param name="trace">Traza exacta.</param>
    /// <param name="sess">Sesión exacta.</param>
    public Filters(IEnumerable<string>? services = null, IEnumerable<int>? cls = null, IEnumerable<string>? kinds = null,
        string? q = null, string? trace = null, string? sess = null)
    {
        var s = services?.ToList();
        Services = s is { Count: > 0 } ? s : null;
        Cls = cls is null ? null : new SortedSet<int>(cls);
        var k = kinds?.ToList();
        Kinds = k is { Count: > 0 } ? k : null;
        Q = string.IsNullOrEmpty(q) ? null : q;
        Trace = string.IsNullOrEmpty(trace) ? null : trace;
        Sess = string.IsNullOrEmpty(sess) ? null : sess;
    }

    public IReadOnlyList<string>? Services { get; }

    /// <summary>Clases de estado ordenadas; <c>null</c> = todas, vacío = ninguna.</summary>
    public IReadOnlySet<int>? Cls { get; }

    public IReadOnlyList<string>? Kinds { get; }

    public string? Q { get; }

    public string? Trace { get; }

    public string? Sess { get; }

    /// <summary>Los filtros que se pueden resolver con los agregados (sin texto, traza ni sesión).</summary>
    public bool Aggregable => Q is null && Trace is null && Sess is null;

    /// <summary>
    /// Filtros desde los parámetros de una URL con la semántica de <c>urllib.parse.parse_qs</c>: los valores vacíos no
    /// existen, así que de cada parámetro vale su primera ocurrencia NO vacía. <paramref name="qs"/> lleva todas las
    /// ocurrencias de cada nombre, en orden.
    /// </summary>
    public static Filters DesdeQs(IReadOnlyDictionary<string, string[]> qs)
    {
        string? Primero(string nombre) =>
            qs.TryGetValue(nombre, out var v) ? v.FirstOrDefault(x => x.Length > 0) : null;

        List<string>? Csv(string nombre)
        {
            var v = Primero(nombre);
            return v is null ? null : v.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }

        SortedSet<int>? clases = null;
        var st = Csv("status");
        if (st is { Count: > 0 })
        {
            clases = [];
            foreach (var x in st)
            {
                if (long.TryParse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
                {
                    var c = v >= 100 ? v / 100 : v;       // acepta 200/404/... como su clase
                    if (c is >= 0 and <= 5)
                    {
                        clases.Add((int)c);
                    }
                }
            }
            clases.IntersectWith(ClasesValidas);
        }
        if (Primero("err") is "1" or "true")
        {
            if (clases is null)
            {
                clases = [.. ClasesError];
            }
            else
            {
                clases.IntersectWith(ClasesError);
            }
        }
        return new Filters(Csv("service"), clases, Csv("kind"), Primero("q"), Primero("trace"), Primero("sess"));
    }

    /// <summary>Condición SQL sobre <c>events</c> (partes unidas con AND) y sus argumentos.</summary>
    public (List<string> W, List<object?> A) EventsWhere()
    {
        var (w, a) = AggWhere(true);
        // el orden de las condiciones del Python: service, cls, kind, q, trace, sess
        if (Q is not null)
        {
            var esc = Q.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            w.Add("url LIKE ? ESCAPE '\\'");
            a.Add("%" + esc + "%");
        }
        if (Trace is not null)
        {
            w.Add("trace=?");
            a.Add(Trace);
        }
        if (Sess is not null)
        {
            w.Add("sess=?");
            a.Add(Sess);
        }
        return (w, a);
    }

    /// <summary>Condición SQL sobre las tablas <c>agg_n*</c>/<c>agg_h*</c> (estas últimas no distinguen el tipo: <paramref name="conKind"/> = false).</summary>
    public (List<string> W, List<object?> A) AggWhere(bool conKind = true)
    {
        var w = new List<string>();
        var a = new List<object?>();
        if (Services is not null)
        {
            w.Add($"service IN ({string.Join(",", Services.Select(_ => "?"))})");
            a.AddRange(Services);
        }
        if (Cls is not null)
        {
            if (Cls.Count == 0)
            {
                w.Add("0");
            }
            else
            {
                w.Add($"cls IN ({string.Join(",", Cls.Select(_ => "?"))})");
                a.AddRange(Cls.Select(c => (object?)(long)c));
            }
        }
        if (conKind && Kinds is not null)
        {
            w.Add($"kind IN ({string.Join(",", Kinds.Select(_ => "?"))})");
            a.AddRange(Kinds);
        }
        return (w, a);
    }
}
