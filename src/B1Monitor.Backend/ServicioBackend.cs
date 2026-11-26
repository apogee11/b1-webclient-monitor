using B1Monitor.Backend.Core.Http;
using Microsoft.Extensions.Hosting;

namespace B1Monitor.Backend;

/// <summary>Une el backend con el ciclo de vida del host genérico (Ctrl+C en consola, parar en el servicio de Windows).</summary>
public sealed class ServicioBackend(BackendApp backend) : IHostedService
{
    public Task StartAsync(CancellationToken cancelacion) => backend.Iniciar();

    public async Task StopAsync(CancellationToken cancelacion) => await backend.DisposeAsync().ConfigureAwait(false);
}
