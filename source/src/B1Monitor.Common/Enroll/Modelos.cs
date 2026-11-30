using System.Text.Json.Serialization;

namespace B1Monitor.Common.Enroll;

/// <summary>Qué falló en el alta. Sirve para que el instalador decida qué decirle a la persona.</summary>
public enum TipoErrorAlta
{
    /// <summary>El certificado del servidor no coincide con la huella de la cadena: no se envió el código.</summary>
    HuellaNoCoincide,

    /// <summary>No se pudo hablar con el servidor (apagado, puerto cerrado, cortafuegos...).</summary>
    SinConexion,

    /// <summary>401: el código no existe, caducó o ya se usó (el servidor no distingue cuál).</summary>
    CodigoInvalido,

    /// <summary>409: ya hay un detector con ese nombre.</summary>
    NombreEnUso,

    /// <summary>429: demasiados intentos y se agotaron los reintentos (o la espera pedida era demasiado larga).</summary>
    DemasiadosIntentos,

    /// <summary>El servidor respondió algo que este cliente no entiende.</summary>
    RespuestaInesperada,
}

/// <summary>Fallo del alta. El mensaje está en español, es presentable y nunca contiene el código ni el token.</summary>
public sealed class EnrollException(TipoErrorAlta tipo, string mensaje, TimeSpan? reintentarEn = null, Exception? causa = null)
    : Exception(mensaje, causa)
{
    public TipoErrorAlta Tipo { get; } = tipo;

    /// <summary>Espera que pidió el servidor (<c>Retry-After</c>) en un 429, si la indicó.</summary>
    public TimeSpan? ReintentarEn { get; } = reintentarEn;
}

/// <summary>Resultado de <c>POST /api/enroll</c>. <see cref="ToString"/> no muestra el token.</summary>
public sealed record RespuestaAlta(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("ingest_url")] string IngestUrl)
{
    public override string ToString() => $"RespuestaAlta {{ Name = {Name}, IngestUrl = {IngestUrl}, Token = ******** }}";
}

/// <summary>Cuerpo de <c>POST /api/enroll</c>.</summary>
internal sealed record PeticionAlta(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("services")] IReadOnlyCollection<string>? Services);

/// <summary>Cuerpo de <c>POST /api/enroll/check</c>.</summary>
internal sealed record PeticionComprobacion([property: JsonPropertyName("code")] string Code);

/// <summary>Opciones del cliente de alta. La espera es inyectable para probar los reintentos sin tardar.</summary>
public sealed class OpcionesEnroll
{
    /// <summary>Reintentos máximos tras un 429 (además del primer intento).</summary>
    public int MaxReintentos { get; init; } = 3;

    /// <summary>Si el servidor pide esperar más que esto, no se espera: se informa del tiempo.</summary>
    public TimeSpan MaxEsperaPorReintento { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Espera usada si el 429 no trae <c>Retry-After</c>.</summary>
    public TimeSpan EsperaPorDefecto { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan TiempoLimitePeticion { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Cómo se espera entre reintentos; por defecto <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public Func<TimeSpan, CancellationToken, Task> Esperar { get; init; } = Task.Delay;

    /// <summary>Reloj para interpretar un <c>Retry-After</c> con fecha.</summary>
    public TimeProvider Reloj { get; init; } = TimeProvider.System;
}
