using System.Text.Json;
using System.Text.Json.Serialization;

namespace B1Monitor.Contracts;

/// <summary>Muestra de recursos (CONTRATOS §4).</summary>
public sealed class MuestraRecursos
{
    [JsonPropertyName("t")]
    public double T { get; set; }

    [JsonPropertyName("sys")]
    public RecursosSistema Sys { get; set; } = new();

    [JsonPropertyName("svc")]
    public Dictionary<string, RecursosServicio> Svc { get; set; } = new();

    [JsonPropertyName("slnodes")]
    public Dictionary<string, NodoServiceLayer> SlNodes { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class RecursosSistema
{
    [JsonPropertyName("cpu")]
    public double Cpu { get; set; }

    [JsonPropertyName("mem_used")]
    public long MemUsed { get; set; }

    [JsonPropertyName("mem_total")]
    public long MemTotal { get; set; }

    [JsonPropertyName("ncpu")]
    public int Ncpu { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class RecursosServicio
{
    /// <summary>% de la máquina.</summary>
    [JsonPropertyName("cpu")]
    public double Cpu { get; set; }

    /// <summary>% de un núcleo.</summary>
    [JsonPropertyName("cpu_core")]
    public double CpuCore { get; set; }

    [JsonPropertyName("ws")]
    public long Ws { get; set; }

    [JsonPropertyName("priv")]
    public long Priv { get; set; }

    [JsonPropertyName("thr")]
    public long Thr { get; set; }

    [JsonPropertyName("hnd")]
    public long Hnd { get; set; }

    [JsonPropertyName("ior")]
    public long Ior { get; set; }

    [JsonPropertyName("iow")]
    public long Iow { get; set; }

    [JsonPropertyName("conn")]
    public long Conn { get; set; }

    [JsonPropertyName("n")]
    public long N { get; set; }

    /// <summary>Segundos desde que arrancó el proceso más antiguo del árbol.</summary>
    [JsonPropertyName("up")]
    public long Up { get; set; }

    [JsonPropertyName("pids")]
    public List<long> Pids { get; set; } = new();

    [JsonPropertyName("rx")]
    public long Rx { get; set; }

    [JsonPropertyName("tx")]
    public long Tx { get; set; }

    [JsonPropertyName("rps")]
    public double Rps { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class NodoServiceLayer
{
    [JsonPropertyName("up")]
    public bool Up { get; set; }

    [JsonPropertyName("n")]
    public long N { get; set; }

    [JsonPropertyName("cpu")]
    public double Cpu { get; set; }

    [JsonPropertyName("ws")]
    public long Ws { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Instantánea de disponibilidad de puertos (<c>avail</c> del lote, CONTRATOS §1).</summary>
public sealed class AvailSnapshot
{
    [JsonPropertyName("t")]
    public double T { get; set; }

    [JsonPropertyName("interval")]
    public double Interval { get; set; }

    [JsonPropertyName("targets")]
    public List<AvailTarget> Targets { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class AvailTarget
{
    [JsonPropertyName("k")]
    public string K { get; set; } = "";

    [JsonPropertyName("svc")]
    public string Svc { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; }

    /// <summary><c>null</c> = puerto local (tabla de escucha); texto = objetivo remoto (connect TCP).</summary>
    [JsonPropertyName("host")]
    public string? Host { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("up")]
    public bool Up { get; set; }

    [JsonPropertyName("since")]
    public double Since { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Entrada del catálogo de servicios que el detector envía en cada lote (<c>services</c>).</summary>
public sealed class ServicioCatalogo
{
    [JsonPropertyName("ports")]
    public List<int> Ports { get; set; } = new();

    [JsonPropertyName("proto")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Proto { get; set; }

    [JsonPropertyName("desc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Desc { get; set; }

    /// <summary><c>false</c> = la sonda de disponibilidad ignora este servicio (no corre en esta máquina).</summary>
    [JsonPropertyName("probe")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Probe { get; set; }

    /// <summary>Claves del <c>config.json</c> que no conoce el contrato: se conservan.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Cuerpo de <c>POST /api/ingest</c> (CONTRATOS §1).</summary>
public sealed class IngestRequest
{
    [JsonPropertyName("events")]
    public List<Evento> Events { get; set; } = new();

    [JsonPropertyName("res")]
    public List<MuestraRecursos> Res { get; set; } = new();

    [JsonPropertyName("services")]
    public Dictionary<string, ServicioCatalogo> Services { get; set; } = new();

    [JsonPropertyName("avail")]
    public AvailSnapshot? Avail { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Respuesta 200 de <c>POST /api/ingest</c>.</summary>
public sealed class IngestResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("received")]
    public int Received { get; set; }

    [JsonPropertyName("res_received")]
    public int ResReceived { get; set; }

    /// <summary>Cada cuántos segundos debe empujar el detector (ajuste del backend). Ausente = el valor local del detector.</summary>
    [JsonPropertyName("push_interval_seconds")]
    public double? PushIntervalSeconds { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Cuerpo de error de la API (<c>{"error": "..."}</c>).</summary>
public sealed class ErrorApi
{
    [JsonPropertyName("error")]
    public string Error { get; set; } = "";
}
