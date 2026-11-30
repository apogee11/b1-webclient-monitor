using System.Net.NetworkInformation;

namespace B1Monitor.Common.Validacion;

/// <summary>Comprueba si algo escucha en un puerto TCP de esta máquina (no abre ninguna conexión).</summary>
public interface IPortProbe
{
    bool Escucha(int puerto);
}

/// <summary>Lee la tabla de puertos en escucha del sistema; cero tráfico.</summary>
public sealed class PortProbeLocal : IPortProbe
{
    public bool Escucha(int puerto) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == puerto);
}
