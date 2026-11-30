using System.Net;
using B1Monitor.Detector.Core.Push;
using Xunit;

namespace B1Monitor.Detector.Tests;

/// <summary>El backend dicta la cadencia de envío en la respuesta de /api/ingest; el detector la aplica y tolera su ausencia.</summary>
public class PusherIntervaloTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "b1mon_pint_" + Guid.NewGuid().ToString("N")[..8]);

    public PusherIntervaloTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    private sealed class Respuesta(string cuerpo) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(cuerpo) });
    }

    private async Task<double> IntervaloTras(string cuerpo, double local = 1.5)
    {
        using var almacen = new B1Monitor.Detector.Core.Store.EventStore(Path.Combine(_tmp, Guid.NewGuid().ToString("N") + ".sqlite"), 100);
        using var pusher = new Pusher("det", almacen, "t", new Dictionary<string, B1Monitor.Contracts.ServicioCatalogo>(), new PushOptions { BackendUrl = "https://b/api/ingest", IntervalSeconds = local },
            "1.0", manejador: new Respuesta(cuerpo));
        Assert.True(await pusher.EmpujarUnaVezAsync());
        return pusher.IntervaloActual;
    }

    [Fact]
    public async Task AplicaElIntervaloQueDictaElBackend() =>
        Assert.Equal(500.0, await IntervaloTras("""{"ok":true,"received":0,"res_received":0,"push_interval_seconds":500}"""));

    [Theory]
    [InlineData("""{"ok":true,"received":0,"res_received":0}""")]          // backend antiguo
    [InlineData("")]                                                         // sin cuerpo
    [InlineData("""{"push_interval_seconds":0.01}""")]                       // absurdo: se ignora
    [InlineData("""{"push_interval_seconds":999999}""")]
    public async Task SinValorValidoSeQuedaElLocal(string cuerpo) => Assert.Equal(1.5, await IntervaloTras(cuerpo));
}
