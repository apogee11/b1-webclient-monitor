using System.Diagnostics;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using Xunit.Abstractions;

namespace B1Monitor.Backend.Tests.Store;

/// <summary>Una prueba de rendimiento: se omite salvo que la variable de entorno <c>B1M_RENDIMIENTO</c> valga <c>1</c>.</summary>
public sealed class FactRendimientoAttribute : FactAttribute
{
    public FactRendimientoAttribute()
    {
        if (Environment.GetEnvironmentVariable("B1M_RENDIMIENTO") != "1")
        {
            Skip = "Rendimiento: definir B1M_RENDIMIENTO=1 para ejecutarla (carga 300 000 eventos).";
        }
    }
}

/// <summary>
/// Criterio de aceptación de B3 con la carga de una semana: <c>series</c> de 7 d (res auto, 600 puntos) &lt; 500 ms y
/// <c>window</c> (limit 50) &lt; 50 ms sobre 300 000 eventos sintéticos. El conjunto es el mismo (aritmética de enteros,
/// sin azar) que genera <c>tools/golden/bench_backend_queries.py</c> para medir el Python.
/// Ejecutar con: <c>B1M_RENDIMIENTO=1 dotnet test --filter Categoria=Rendimiento --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Categoria", "Rendimiento")]
public class RendimientoConsultasTests(ITestOutputHelper salida)
{
    private const int NEventos = 300_000;
    private const double Ahora = 1_800_000_000.0;
    private static readonly string[] Servicios = ["tcli", "servicelayer", "gate", "auth", "noti"];
    private static readonly long[] Estados = [200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 200, 304, 304, 404, 404, 500, 503, 200];

    private static Evento Sintetico(long i)
    {
        var ts = Math.Round(Ahora - 7 * 86400 + 10 + i * ((7 * 86400 - 20.0) / NEventos) + (i * 7919 % 1000) / 1000.0, 3);
        var dur = 5 + (i * 2654435761L % 100000) / 100.0;
        return new Evento
        {
            ["kind"] = "http", ["ts"] = ts, ["te"] = Math.Round(ts + dur / 1000.0, 3), ["state"] = "done",
            ["service"] = Servicios[i * 31 % 5], ["port"] = 9902L, ["src"] = "127.0.0.1:" + (50000 + i % 5000),
            ["src_proc"] = "gate", ["src_remote"] = false, ["dst"] = "127.0.0.1:9902", ["proto"] = "HTTP/1.1",
            ["method"] = i % 3 == 0 ? "POST" : "GET", ["url"] = "/tcli/x/" + (i % 50), ["status"] = Estados[i * 17 % 20],
            ["dur"] = dur, ["trace"] = i.ToString("x32"),
        };
    }

    private static double Mediana(Func<Dictionary<string, object?>> consulta, out double primera)
    {
        var tiempos = new List<double>();
        for (var k = 0; k < 7; k++)
        {
            var t = Stopwatch.GetTimestamp();
            consulta();
            tiempos.Add((Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency);
        }
        primera = tiempos[0];
        tiempos.Sort();
        return tiempos[tiempos.Count / 2];
    }

    [FactRendimiento]
    public void SeriesDeUnaSemanaYWindowCumplenElPresupuesto()
    {
        using var bd = new AlmacenPrueba(Ahora);
        var cronometro = Stopwatch.StartNew();
        var lote = new List<(Evento, string?, long?)>(500);
        for (long i = 0; i < NEventos; i++)
        {
            lote.Add((Sintetico(i), "det", i + 1));
            if (lote.Count == 500)
            {
                bd.Store.PutMany(lote);
                lote.Clear();
            }
        }
        salida.WriteLine($"carga de {NEventos} eventos: {cronometro.Elapsed.TotalSeconds:F1} s");

        var series = Mediana(() => bd.Store.Series(Ahora - 7 * 86400, Ahora, 600, "auto", now: Ahora), out var seriesPrimera);
        var ventana = Mediana(() => bd.Store.Window(Ahora, limit: 50, now: Ahora), out var ventanaPrimera);
        var ventanaSinTotal = Mediana(() => bd.Store.Window(Ahora, limit: 50, wantTotal: false, now: Ahora), out _);
        salida.WriteLine($"series 7d auto 600 pts: mediana {series:F1} ms (primera {seriesPrimera:F1} ms)");
        salida.WriteLine($"window limit 50 (con total): mediana {ventana:F1} ms (primera {ventanaPrimera:F1} ms)");
        salida.WriteLine($"window limit 50 (sin total): mediana {ventanaSinTotal:F1} ms");

        Assert.True(series < 500, $"series de 7 d: {series:F1} ms");
        Assert.True(ventana < 50, $"window limit 50: {ventana:F1} ms");
    }
}
