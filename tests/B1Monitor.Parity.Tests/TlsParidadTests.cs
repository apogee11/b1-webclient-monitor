using System.Text.Json;
using B1Monitor.Detector.Core.Http;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Parity.Tests;

/// <summary>Paridad de la detección TLS con los golden generados por <c>gen_tls.py</c> (Python real).</summary>
public class TlsParidadTests
{
    private static JsonElement Casos(string fichero)
    {
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Golden, "tls", fichero)));
        return doc.RootElement.GetProperty("casos");
    }

    public static IEnumerable<object[]> Ficheros() => new[] { "hellos.json", "truncados.json", "fuzz.json" }.Select(f => new object[] { f });

    [Theory]
    [MemberData(nameof(Ficheros))]
    public void ClientHelloInfoCoincideConPython(string fichero)
    {
        var n = 0;
        foreach (var caso in Casos(fichero).EnumerateArray())
        {
            var nombre = $"{fichero}/{caso.GetProperty("nombre").GetString()}";
            var r = TlsHello.ClientHelloInfo(Convert.FromHexString(caso.GetProperty("hex").GetString()!));
            var esperado = caso.GetProperty("esperado");
            if (esperado.ValueKind == JsonValueKind.Null)
            {
                Assert.True(r is null, nombre + ": debía ser null");
            }
            else
            {
                Assert.True(r is not null, nombre + ": no debía ser null");
                Assert.True(esperado.GetProperty("version").GetString() == r.Version, nombre + ": version");
                Assert.True(esperado.GetProperty("sni").GetString() == r.Sni, nombre + ": sni");
            }
            n++;
        }
        Assert.True(n > 0);
    }

    [Fact]
    public void IsTlsYFindTlsCoincidenConPython()
    {
        var n = 0;
        foreach (var caso in Casos("find_tls.json").EnumerateArray())
        {
            var nombre = caso.GetProperty("nombre").GetString();
            var datos = Convert.FromHexString(caso.GetProperty("hex").GetString()!);
            Assert.True(caso.GetProperty("is_tls").GetBoolean() == TlsHello.IsTls(datos), nombre + ": IsTls");
            Assert.True(caso.GetProperty("find_tls").GetInt32() == TlsHello.FindTls(datos), nombre + ": FindTls");
            n++;
        }
        Assert.True(n >= 30);
    }
}
