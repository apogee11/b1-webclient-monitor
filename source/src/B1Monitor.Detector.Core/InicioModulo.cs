using System.Runtime.CompilerServices;

namespace B1Monitor.Detector.Core;

internal static class InicioModulo
{
#pragma warning disable CA2255 // librería: SQLite debe estar listo antes del primer uso desde cualquier punto de entrada (exe y pruebas)
    [ModuleInitializer]
    internal static void Iniciar() => B1Monitor.Common.Sqlite.SqliteWindows.Asegurar();
}
#pragma warning restore CA2255
