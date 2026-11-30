using System.Net.Http.Headers;
using System.Text.Json;

namespace B1Monitor.Detector.Core.Instalacion;

/// <summary>Cliente real de la API local del detector (siempre 127.0.0.1).</summary>
public sealed class ApiLocalHttp : IApiLocal
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };

    public async Task<bool> ComprobarDetectorAsync(int puerto, string token, string nombre, CancellationToken ct) =>
        await LeerAsync("/api/config", puerto, token, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.Object } config
        && config.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == nombre;

    public Task<JsonElement?> EstadoAsync(int puerto, string token, CancellationToken ct) => LeerAsync("/api/status", puerto, token, ct);

    private static async Task<JsonElement?> LeerAsync(string ruta, int puerto, string token, CancellationToken ct)
    {
        try
        {
            using var peticion = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{puerto}{ruta}");
            peticion.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var r = await Http.SendAsync(peticion, ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
            {
                return null;
            }
            using var doc = await JsonDocument.ParseAsync(await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }
}
