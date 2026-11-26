using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Validacion;

namespace B1Monitor.Common.Salida;

/// <summary>Códigos de salida de los subcomandos (PLAN §1.3).</summary>
public enum CodigoSalida
{
    Correcto = 0,
    ErrorValidacion = 1,
    ErrorEjecucion = 2,
    CorrectoConAvisos = 3,
}

public enum EstadoPaso
{
    Inicio,
    Ok,
    Aviso,
    Error,
}

/// <summary>Una línea de progreso: <c>{"paso","estado","mensaje"}</c>.</summary>
public sealed record EventoPaso(
    [property: JsonPropertyName("paso")] string Paso,
    [property: JsonPropertyName("estado")] string Estado,
    [property: JsonPropertyName("mensaje")] string Mensaje);

/// <summary>
/// Escribe el progreso de un subcomando en la consola: una línea JSON por evento con <c>--json</c> o texto legible.
/// Los secretos registrados con <see cref="OcultarSecreto"/> (código de alta, token...) se sustituyen por «***» en cualquier mensaje.
/// </summary>
public sealed class SalidaPasos(IConsole consola, bool json)
{
    private static readonly JsonSerializerOptions OpcionesJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<string> _secretos = [];

    public bool HuboError { get; private set; }

    public bool HuboAviso { get; private set; }

    /// <summary>Registra un valor que no debe aparecer nunca en la salida.</summary>
    public void OcultarSecreto(string? secreto)
    {
        if (!string.IsNullOrEmpty(secreto) && !_secretos.Contains(secreto))
        {
            _secretos.Add(secreto);
        }
    }

    public void Inicio(string paso, string mensaje) => Emitir(paso, EstadoPaso.Inicio, mensaje);

    public void Ok(string paso, string mensaje) => Emitir(paso, EstadoPaso.Ok, mensaje);

    public void Aviso(string paso, string mensaje) => Emitir(paso, EstadoPaso.Aviso, mensaje);

    public void Error(string paso, string mensaje) => Emitir(paso, EstadoPaso.Error, mensaje);

    /// <summary>Emite un hallazgo de validación como paso (ok/aviso/error) con el campo como identificador.</summary>
    public void Hallazgo(Hallazgo h) => Emitir(
        h.Campo,
        h.Nivel switch { NivelValidacion.Error => EstadoPaso.Error, NivelValidacion.Aviso => EstadoPaso.Aviso, _ => EstadoPaso.Ok },
        h.Mensaje);

    /// <summary>Código de salida según lo emitido hasta ahora: error de validación, aviso o correcto.</summary>
    public CodigoSalida CodigoValidacion() =>
        HuboError ? CodigoSalida.ErrorValidacion : HuboAviso ? CodigoSalida.CorrectoConAvisos : CodigoSalida.Correcto;

    private void Emitir(string paso, EstadoPaso estado, string mensaje)
    {
        HuboError |= estado == EstadoPaso.Error;
        HuboAviso |= estado == EstadoPaso.Aviso;
        var limpio = _secretos.Aggregate(mensaje ?? "", (m, s) => m.Replace(s, "***", StringComparison.Ordinal));
        var nombre = estado switch
        {
            EstadoPaso.Inicio => "inicio",
            EstadoPaso.Ok => "ok",
            EstadoPaso.Aviso => "aviso",
            _ => "error",
        };
        if (json)
        {
            consola.EscribirLinea(JsonSerializer.Serialize(new EventoPaso(paso, nombre, limpio), OpcionesJson));
            return;
        }
        var linea = $"[{nombre}] {paso}: {limpio}";
        if (estado == EstadoPaso.Error)
        {
            consola.EscribirError(linea);
        }
        else
        {
            consola.EscribirLinea(linea);
        }
    }
}
