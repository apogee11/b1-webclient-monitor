using System.Security.Cryptography.X509Certificates;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Configuración de arranque del backend (las claves de <c>config.json</c> del backend Python más las rutas propias).</summary>
public sealed class BackendOptions
{
    public string ListenHost { get; init; } = "127.0.0.1";
    public int ListenPort { get; init; } = 8899;

    /// <summary>Fichero SQLite (obligatorio).</summary>
    public required string StorePath { get; init; }

    /// <summary><c>runtime_settings.json</c> (obligatorio).</summary>
    public required string SettingsPath { get; init; }

    /// <summary><c>topology.json</c> heredado con los tokens en claro; null = sin heredados.</summary>
    public string? TopologyPath { get; init; }

    /// <summary>Carpeta <c>dist/</c> de la UI SAPUI5; null o inexistente = «UI no construida».</summary>
    public string? UiDist { get; init; }

    public int RingEvents { get; init; } = 800;
    public long RingBytesBudget { get; init; } = 5_000_000;
    public double FullFlushInterval { get; init; } = 0.5;
    public int UiSnapshotEvents { get; init; } = 700;
    public int ResourceSnapshot { get; init; } = 60;
    public int ResourceHistory { get; init; } = 200;
    public double PersistIntervalSeconds { get; init; } = 10;
    public int MaxScanRows { get; init; } = 500_000;
    public double ScanBudgetSeconds { get; init; } = 0.4;
    public int ExportMaxEvents { get; init; } = 4000;
    public string? SaveDir { get; init; }

    /// <summary>Nombre (o IP) con el que los detectores llegan a este servidor, para la cadena de conexión; null = nombre del equipo.</summary>
    public string? PublicHost { get; init; }

    /// <summary>Espera constante tras un código de alta inválido (ADR 0006: 200 ms) para frenar la fuerza bruta.</summary>
    public int RetardoFalloAltaMs { get; init; } = 200;

    /// <summary>Cada cuánto se envía <c>: ping</c> a un cliente SSE sin tráfico.</summary>
    public double SsePingSeconds { get; init; } = 10;

    /// <summary>Máximo de clientes SSE simultáneos (más -> 503).</summary>
    public int MaxSseClients { get; init; } = 64;

    /// <summary>Certificado HTTPS del servidor; null = HTTP plano (solo pruebas / loopback).</summary>
    public X509Certificate2? Certificado { get; init; }

    /// <summary>Reloj inyectable para pruebas (epoch en segundos); null = reloj del sistema.</summary>
    public Func<double>? Reloj { get; init; }

    /// <summary>Envío de correo inyectable para pruebas; null = SMTP real.</summary>
    public Avisos.IEnviadorCorreo? Correo { get; init; }

    /// <summary>Recibe avisos y errores de servicio (nunca con secretos).</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Loopback: se aplican las guardas estrictas de <c>Host</c> (como el Python escuchando en 127.0.0.1).</summary>
    public bool EscuchaEnLoopback => ListenHost is "127.0.0.1" or "localhost" or "::1";
}
