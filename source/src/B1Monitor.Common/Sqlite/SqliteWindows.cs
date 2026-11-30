using SQLitePCL;

namespace B1Monitor.Common.Sqlite;

/// <summary>
/// SQLite del propio Windows. En vez de llevar <c>e_sqlite3.dll</c> (nativo, sin firma de Microsoft), el producto usa
/// <c>winsqlite3.dll</c> de System32, que firma Microsoft y se actualiza con Windows (Windows 10 / Server 2016 o posterior).
/// Hay que llamar a <see cref="Asegurar"/> antes del primer uso de SQLite; es idempotente y seguro entre hilos.
/// </summary>
public static class SqliteWindows
{
    /// <summary>Versión mínima de SQLite que necesita el producto (upserts <c>ON CONFLICT DO UPDATE</c>, 3.24).</summary>
    public const int VersionMinima = 3_024_000;

    private static readonly object Cerrojo = new();
    private static bool _listo;

    public static void Asegurar()
    {
        if (_listo)
        {
            return;
        }
        lock (Cerrojo)
        {
            if (_listo)
            {
                return;
            }
            raw.SetProvider(new SQLite3Provider_winsqlite3());
            var version = raw.sqlite3_libversion_number();
            if (version < VersionMinima)
            {
                throw new InvalidOperationException(
                    $"The winsqlite3.dll of this Windows is version {raw.sqlite3_libversion().utf8_to_string()} and 3.24 or later is required. Install the Windows updates.");
            }
            _listo = true;
        }
    }
}
