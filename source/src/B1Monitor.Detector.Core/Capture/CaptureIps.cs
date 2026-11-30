using System.Text.Json;
using System.Text.Json.Serialization;
using B1Monitor.Detector.Core.Processes;

namespace B1Monitor.Detector.Core.Capture;

/// <summary>Sección <c>capture</c> del <c>config.json</c> (más <c>extra_interfaces</c>).</summary>
public sealed class CaptureOptions
{
    /// <summary>
    /// ¿Abrir raw sockets (sniffer)? Por defecto NO (ADR 0004): un EDR alerta de los raw sockets y el sniffer obliga a correr como SYSTEM.
    /// Sin sniffer el detector atribuye las llamadas con los <c>perf-trace</c> del Web Client.
    /// </summary>
    [JsonPropertyName("sniffer")]
    public bool Sniffer { get; set; } = false;

    /// <summary><c>auto</c> (descubre las interfaces locales) o <c>explicit</c> (solo las listadas).</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "auto";

    [JsonPropertyName("interfaces")]
    public List<string> Interfaces { get; set; } = new();

    [JsonPropertyName("allow_loopback")]
    public bool AllowLoopback { get; set; } = true;

    /// <summary>IPs adicionales a vigilar en modo <c>auto</c> (viene de <c>extra_interfaces</c>, en la raíz del config).</summary>
    [JsonIgnore]
    public List<string> ExtraInterfaces { get; set; } = new();

    /// <summary>Claves de <c>capture</c> que este programa no conoce: se conservan al reescribir el fichero.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Decide en qué IPs locales se abre un raw socket (equivale a <c>Engine.discover_ips</c>).</summary>
public static class CaptureIps
{
    /// <summary>-&gt; (IPs ordenadas como texto, error si el modo explícito quedó vacío).</summary>
    public static (List<string> Ips, string? Error) Descubrir(CaptureOptions opciones, ITablaTcpSistema tabla, IEnumerable<string> ipsDelEquipo)
    {
        if (opciones.Mode == "explicit")
        {
            var ips = new HashSet<string>(opciones.Interfaces);
            if (opciones.AllowLoopback)
            {
                ips.Add("127.0.0.1");
            }
            if (ips.Count == 0)
            {
                return (new List<string>(), "ERROR: capture.mode='explicit' but capture.interfaces is empty in config.json; " +
                                             "no socket is opened (so it does not fall back to autodiscovery by accident).");
            }
            return (ips.Order(StringComparer.Ordinal).ToList(), null);
        }
        var auto = new HashSet<string> { "127.0.0.1" };
        auto.UnionWith(opciones.ExtraInterfaces);
        auto.UnionWith(ipsDelEquipo);
        try
        {
            foreach (var f in tabla.LeerTabla())
            {
                if (f.IpLocal != "0.0.0.0" && !f.IpLocal.StartsWith("169.254", StringComparison.Ordinal))
                {
                    auto.Add(f.IpLocal);
                }
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // sin tabla: se queda con las IPs conocidas
        }
        return (auto.Order(StringComparer.Ordinal).ToList(), null);
    }
}
