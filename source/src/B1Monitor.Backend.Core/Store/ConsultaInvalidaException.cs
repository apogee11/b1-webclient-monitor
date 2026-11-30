namespace B1Monitor.Backend.Core.Store;

/// <summary>
/// Parámetros de una consulta del histórico que no se pueden atender (el <c>ValueError</c> de <c>eventstore.py</c>): la
/// capa HTTP la convierte en un 400 con <c>{"error": mensaje}</c>. El mensaje es el mismo que el del Python.
/// </summary>
public sealed class ConsultaInvalidaException(string mensaje) : Exception(mensaje);
