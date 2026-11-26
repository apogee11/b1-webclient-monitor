using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace B1Monitor.Contracts;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(IngestRequest))]
[JsonSerializable(typeof(IngestResponse))]
[JsonSerializable(typeof(ErrorApi))]
[JsonSerializable(typeof(MuestraRecursos))]
[JsonSerializable(typeof(AvailSnapshot))]
[JsonSerializable(typeof(Evento))]
[JsonSerializable(typeof(List<Evento>))]
[JsonSerializable(typeof(Dictionary<string, ServicioCatalogo>))]
public partial class ContratoJsonContext : JsonSerializerContext
{
}

/// <summary>Opciones y utilidades JSON del contrato: UTF-8 sin escapar (como <c>ensure_ascii=False</c>), sin sangrías.</summary>
public static class JsonContrato
{
    public static JsonSerializerOptions Opciones { get; } = Crear();

    private static JsonSerializerOptions Crear()
    {
        var o = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = ContratoJsonContext.Default,
            WriteIndented = false,
        };
        o.MakeReadOnly();
        return o;
    }

    public static byte[] Serializar<T>(T valor) => JsonSerializer.SerializeToUtf8Bytes(valor, Opciones);

    public static T? Leer<T>(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<T>(json, Opciones);
}
