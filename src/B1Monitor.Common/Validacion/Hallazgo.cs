namespace B1Monitor.Common.Validacion;

public enum NivelValidacion
{
    Ok,
    Aviso,
    Error,
}

/// <summary>Resultado de validar un campo (contrato §1.3: <c>{campo, nivel, mensaje}</c>).</summary>
public sealed record Hallazgo(string Campo, NivelValidacion Nivel, string Mensaje)
{
    public static Hallazgo Ok(string campo, string mensaje = "") => new(campo, NivelValidacion.Ok, mensaje);

    public static Hallazgo Aviso(string campo, string mensaje) => new(campo, NivelValidacion.Aviso, mensaje);

    public static Hallazgo Error(string campo, string mensaje) => new(campo, NivelValidacion.Error, mensaje);
}
