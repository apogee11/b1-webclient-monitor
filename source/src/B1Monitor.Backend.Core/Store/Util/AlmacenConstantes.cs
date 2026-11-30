using B1Monitor.Contracts;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Constantes del almacén (las mismas que las de <c>eventstore.py</c>).</summary>
public static class AlmacenConstantes
{
    /// <summary>Campos que viven en columnas propias de <c>events</c>; el resto va en el array <c>data</c>.</summary>
    public static readonly IReadOnlySet<string> ColKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "rev", "ts", "te", "service", "kind", "ext", "dur", "url", "sess", "trace",
    };

    /// <summary>Claves de <see cref="SummaryKeys.Todas"/> que van en <c>data</c>, en este orden.</summary>
    public static readonly IReadOnlyList<string> DataKeys =
        SummaryKeys.Todas.Where(k => !ColKeys.Contains(k)).ToArray();

    /// <summary>Longitud de <c>data</c> antes de añadir las claves de error; por debajo de ella siempre se rellena con <c>null</c>.</summary>
    public const int DataLongitudBase = 20;

    public const int SchemaV = 2;
    public const int DataV = 1;
    public static readonly IReadOnlyList<int> Tiers = new[] { 60, 600, 3600 };
    public static readonly IReadOnlyList<int> ResChoices = new[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 3600 };
    public const int Agg60KeepS = 86400;
    public const double Res0Step = 10.0;
    public const int Res0KeepS = 86400;
    public const int Res1Step = 60;
    public const int EventsMaxWindowS = 7200;
    public const int EventsPathMaxS = 1800;
    public const int MaxPointsCap = 2000;
    public const int MaxScanRows = 500_000;
    public const int PurgeChunk = 5000;
    public const int RebuildMaxKept = 400_000;
    public const int RebuildMinDelete = 20_000;
    public const long WalPassiveBytes = 4L * 1024 * 1024;
    public const long WalRestartBytes = 48L * 1024 * 1024;
    public const int MaxDbMbDefecto = 1024;
    public const int UrlStoreMax = 400;
    public const int UrlSummaryMax = 160;
    public const long BigId = 1L << 62;
    public const int NBins = 64;
    public const double BinBaseMs = 0.5;
}
