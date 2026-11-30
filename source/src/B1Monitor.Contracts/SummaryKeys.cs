namespace B1Monitor.Contracts;

/// <summary>
/// Claves del resumen de un evento, en orden fijo. Es también el <c>schema</c> de <c>GET /api/events</c> del
/// detector y de los lotes que se empujan al backend (CONTRATOS §1).
/// </summary>
public static class SummaryKeys
{
    public static readonly IReadOnlyList<string> Todas = new[]
    {
        "id", "rev", "kind", "ts", "te", "service", "port", "src", "src_proc", "src_remote", "dst",
        "proto", "method", "url", "status", "status_text", "req_size", "res_size", "dur", "ttfb",
        "trace", "flow", "reqn", "host", "sni", "note", "state", "dir",
        "sql_n", "sess", "err", "err_msg", "err_via",      // sql_n: legado del contrato (columna posicional), ya no se emite
    };

    /// <summary>Longitud máxima de la URL en un resumen; lo que sobra se sustituye por «…».</summary>
    public const int UrlMax = 160;
}
