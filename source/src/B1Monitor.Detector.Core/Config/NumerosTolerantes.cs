using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace B1Monitor.Detector.Core.Config;

/// <summary>
/// Lectura de números del <c>config.json</c> igual de permisiva que <c>int()</c>/<c>float()</c> de Python: aceptan un entero,
/// un decimal (los enteros lo truncan, como <c>int(500.0)</c>) o una cadena numérica (<c>"2"</c>). Escriben el número normal.
/// </summary>
internal static class LecturaNumerica
{
    public static double Decimal(ref Utf8JsonReader lector, string destino)
    {
        if (lector.TokenType == JsonTokenType.Number)
        {
            return lector.GetDouble();
        }
        if (lector.TokenType == JsonTokenType.String
            && double.TryParse(lector.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            return v;
        }
        throw new JsonException($"Se esperaba un número ({destino}) y llegó {lector.TokenType}.");
    }

    public static long Entero(ref Utf8JsonReader lector, string destino)
    {
        if (lector.TokenType == JsonTokenType.Number && lector.TryGetInt64(out var n))
        {
            return n;
        }
        if (lector.TokenType == JsonTokenType.String)
        {
            // como int("2"): una cadena con decimales ("2.5") es un error también en Python
            return long.TryParse(lector.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                ? s
                : throw new JsonException($"Se esperaba un entero ({destino}) y llegó una cadena que no lo es.");
        }
        var d = Decimal(ref lector, destino);
        return double.IsFinite(d) && Math.Abs(d) < 9e18 ? (long)Math.Truncate(d) : throw new JsonException($"El número {destino} está fuera de rango.");
    }
}

internal sealed class EnteroTolerante : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        LecturaNumerica.Entero(ref reader, "entero") is var n && n is >= int.MinValue and <= int.MaxValue
            ? (int)n
            : throw new JsonException("El entero está fuera de rango.");

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}

internal sealed class EnteroLargoTolerante : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        LecturaNumerica.Entero(ref reader, "entero");

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}

internal sealed class DecimalTolerante : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        LecturaNumerica.Decimal(ref reader, "decimal");

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
