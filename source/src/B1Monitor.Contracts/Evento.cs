using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace B1Monitor.Contracts;

/// <summary>
/// Un evento del monitor (http, flow o ws). Es un diccionario de campos porque en el contrato cada evento lleva
/// solo las claves que le aplican y distingue «ausente» de <c>null</c> (CONTRATOS §3). Las claves que empiezan por
/// «_» son internas y no se persisten ni se envían. Las propiedades desconocidas se conservan siempre.
/// </summary>
[JsonConverter(typeof(EventoConverter))]
public sealed class Evento : Dictionary<string, object?>
{
    public Evento() : base(StringComparer.Ordinal)
    {
    }

    public Evento(IEnumerable<KeyValuePair<string, object?>> campos) : base(campos, StringComparer.Ordinal)
    {
    }

    public long? Id => Entero("id");

    public string? Kind => Texto("kind");

    public string? State => Texto("state");

    public string? Service => Texto("service");

    public string? Method => Texto("method");

    public string? Url => Texto("url");

    public string? Texto(string clave) => TryGetValue(clave, out var v) ? v as string : null;

    public long? Entero(string clave) => TryGetValue(clave, out var v) ? ComoEntero(v) : null;

    public double? Real(string clave) => TryGetValue(clave, out var v) ? ComoReal(v) : null;

    public bool? Booleano(string clave) => TryGetValue(clave, out var v) ? v as bool? : null;

    public Evento Clonar()
    {
        var copia = new Evento();
        foreach (var kv in this)
        {
            copia[kv.Key] = ValorJson.Clonar(kv.Value);
        }
        return copia;
    }

    /// <summary>Copia sin los campos internos (los que empiezan por «_»).</summary>
    public Evento SinInternos()
    {
        var copia = new Evento();
        foreach (var kv in this)
        {
            if (!kv.Key.StartsWith('_'))
            {
                copia[kv.Key] = ValorJson.Clonar(kv.Value);
            }
        }
        return copia;
    }

    /// <summary>Solo las <see cref="SummaryKeys"/> presentes, SIN recortar la URL (el <c>_lean</c> del pusher Python).</summary>
    public Evento Lean()
    {
        var d = new Evento();
        foreach (var k in SummaryKeys.Todas)
        {
            if (TryGetValue(k, out var v))
            {
                d[k] = v;
            }
        }
        return d;
    }

    /// <summary>Resumen del evento: solo las <see cref="SummaryKeys"/> presentes, con la URL recortada.</summary>
    public Evento Resumen()
    {
        var d = new Evento();
        foreach (var k in SummaryKeys.Todas)
        {
            if (TryGetValue(k, out var v))
            {
                d[k] = v;
            }
        }
        if (d.TryGetValue("url", out var u) && u is string s)
        {
            d["url"] = RecortarUrl(s);
        }
        return d;
    }

    /// <summary>Fila alineada con <see cref="SummaryKeys.Todas"/> (<c>null</c> si falta), URL recortada.</summary>
    public List<object?> FilaResumen()
    {
        var fila = new List<object?>(SummaryKeys.Todas.Count);
        foreach (var k in SummaryKeys.Todas)
        {
            TryGetValue(k, out var v);
            if (k == "url" && v is string s)
            {
                v = RecortarUrl(s);
            }
            fila.Add(v);
        }
        return fila;
    }

    /// <summary>Recorta a <see cref="SummaryKeys.UrlMax"/> PUNTOS DE CÓDIGO (como <c>len()</c> de Python), sin partir pares sustitutos.</summary>
    internal static string RecortarUrl(string s)
    {
        if (s.Length <= SummaryKeys.UrlMax)
        {
            return s;
        }
        var puntos = 0;
        var pos = 0;
        var pos159 = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (puntos == SummaryKeys.UrlMax - 1)
            {
                pos159 = pos;
            }
            puntos++;
            pos += r.Utf16SequenceLength;
        }
        return puntos <= SummaryKeys.UrlMax ? s : string.Concat(s.AsSpan(0, pos159), "…");
    }

    internal static long? ComoEntero(object? v) => v switch
    {
        long l => l,
        int i => i,
        double d when d == Math.Floor(d) && Math.Abs(d) < 9e15 => (long)d,
        _ => null,
    };

    internal static double? ComoReal(object? v) => v switch
    {
        double d => d,
        long l => l,
        int i => i,
        float f => f,
        decimal m => (double)m,
        _ => null,
    };

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"Evento#{Id} {Kind} {State}");
}

public sealed class EventoConverter : JsonConverter<Evento>
{
    public override Evento Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Un evento debe ser un objeto JSON.");
        }
        var ev = new Evento();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            ev[p.Name] = ValorJson.Convertir(p.Value);
        }
        return ev;
    }

    public override void Write(Utf8JsonWriter writer, Evento value, JsonSerializerOptions options)
    {
        ValorJson.Escribir(writer, value);
    }
}
