using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using B1Monitor.Common.Conexion;
using B1Monitor.Common.Tls;
using B1Monitor.Detector.Tests.Support;

namespace B1Monitor.Interop.Tests.Support;

/// <summary>
/// El EXE publicado del backend (<c>artifacts/backend/B1Monitor.Backend.dll (artifacts/backend/app)</c>) en un subproceso, con configuración,
/// BD y certificado TEMPORALES bajo <c>%TEMP%</c> y un puerto 184xx. Se mata el árbol de procesos al desechar.
/// </summary>
public sealed class BackendExe : IDisposable
{
    public static string RutaExe => Path.Combine(RepoPaths.Raiz, "artifacts", "backend", "app", "B1Monitor.Backend.dll");

    public static bool Disponible => File.Exists(RutaExe);

    private Process? _proceso;
    private readonly StringBuilder _salida = new();
    private readonly HttpClient _http;

    public BackendExe(bool http, string? topologiaJson = null, string? carpeta = null, int? puerto = null)
    {
        Http = http;
        Puerto = puerto ?? PuertosLibres.Obtener();
        Directorio = carpeta ?? Path.Combine(Path.GetTempPath(), "b1mon_exe_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Directorio);
        var datos = Path.Combine(Directorio, "data");
        Directory.CreateDirectory(datos);
        var cfg = new JsonObject
        {
            ["data_dir"] = datos.Replace('\\', '/'),
            ["listen_host"] = "127.0.0.1",
            ["listen_port"] = Puerto,
            ["public_host"] = "127.0.0.1",
            ["tls"] = new JsonObject { ["names"] = new JsonArray("localhost"), ["ips"] = new JsonArray("127.0.0.1") },
        };
        RutaConfig = Path.Combine(Directorio, "config.json");
        File.WriteAllText(RutaConfig, cfg.ToJsonString());
        if (topologiaJson is not null)
        {
            File.WriteAllText(Path.Combine(datos, "topology.json"), topologiaJson);
        }
        RutaBd = Path.Combine(datos, "monitor.sqlite");
        var manejador = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (!http)
        {
            // solo hacia nuestro propio subproceso: se acepta el certificado que el propio exe acaba de generar
            manejador.SslOptions.RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && (HuellaFijada is null || ValidacionTls.Huella(c) == HuellaFijada);
        }
        _http = new HttpClient(manejador) { BaseAddress = new Uri($"{(http ? "http" : "https")}://127.0.0.1:{Puerto}"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public bool Http { get; }
    public int Puerto { get; }
    public string Directorio { get; }
    public string RutaConfig { get; }
    public string RutaBd { get; }
    public string? HuellaFijada { get; private set; }
    public int Pid => _proceso?.Id ?? 0;
    public bool HaTerminado => _proceso is null || _proceso.HasExited;
    public string Esquema => Http ? "http" : "https";
    public string IngestUrl => $"{Esquema}://127.0.0.1:{Puerto}/api/ingest";
    public HttpClient Cliente => _http;

    public Process? Proceso => _proceso;

    public string Registro()
    {
        lock (_salida)
        {
            return _salida.ToString();
        }
    }

    /// <summary>Ejecuta <c>cadena --json</c> y devuelve la cadena de conexión (código de un solo uso nuevo).</summary>
    public CadenaConexion NuevaCadena(string? etiqueta = null)
    {
        var psi = LanzadorDotnet.Crear(RutaExe);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        foreach (var a in new[] { "cadena", "--config", RutaConfig, "--json", "--reemplazar" }.Concat(etiqueta is null ? [] : ["--etiqueta", etiqueta]))
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        var salida = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000))
        {
            p.Kill(true);
            throw new InvalidOperationException("`cadena` no terminó");
        }
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"`cadena` falló ({p.ExitCode}): {error.Result}");
        }
        var cadena = JsonDocument.Parse(salida.Result).RootElement.GetProperty("cadena").GetString()!;
        var c = CadenaConexion.Analizar(cadena);
        HuellaFijada ??= c.Huella;
        return c;
    }

    public void Iniciar(int espera = 30)
    {
        var psi = LanzadorDotnet.Crear(RutaExe);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        foreach (var a in new[] { "run", "--config", RutaConfig }.Concat(Http ? ["--http"] : []))
        {
            psi.ArgumentList.Add(a);
        }
        _proceso = Process.Start(psi) ?? throw new InvalidOperationException("No arranca el backend.");
        _proceso.OutputDataReceived += (_, e) => Anotar(e.Data);
        _proceso.ErrorDataReceived += (_, e) => Anotar(e.Data);
        _proceso.BeginOutputReadLine();
        _proceso.BeginErrorReadLine();
        var limite = DateTime.UtcNow.AddSeconds(espera);
        while (DateTime.UtcNow < limite && !_proceso.HasExited)
        {
            try
            {
                if (_http.GetAsync("/api/version").GetAwaiter().GetResult().IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // todavía no escucha
            }
            Thread.Sleep(150);
        }
        var log = Registro();
        Dispose();
        throw new InvalidOperationException("El backend .NET (exe) no arrancó. Registro: " + log);
    }

    private void Anotar(string? linea)
    {
        if (linea is null)
        {
            return;
        }
        lock (_salida)
        {
            if (_salida.Length < 30000)
            {
                _salida.AppendLine(linea);
            }
        }
    }

    public async Task<JsonNode?> GetJsonAsync(string ruta) => JsonNode.Parse(await _http.GetStringAsync(ruta));

    /// <summary>Petición con cabecera de gestión local (<c>X-Monitor: 1</c>).</summary>
    public async Task<HttpResponseMessage> EnviarAsync(HttpMethod metodo, string ruta, string? json = null, string? bearer = null)
    {
        using var m = new HttpRequestMessage(metodo, ruta);
        m.Headers.TryAddWithoutValidation("X-Monitor", "1");
        if (bearer is not null)
        {
            m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (json is not null)
        {
            m.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
            m.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        return await _http.SendAsync(m);
    }

    public void Dispose()
    {
        try
        {
            if (_proceso is { HasExited: false })
            {
                _proceso.Kill(entireProcessTree: true);
                _proceso.WaitForExit(8000);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // ya terminó
        }
        _proceso?.Dispose();
        _http.Dispose();
        for (var i = 0; i < 10; i++)
        {
            try
            {
                Directory.Delete(Directorio, recursive: true);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(300);
            }
        }
    }
}

/// <summary>Prueba que necesita el exe publicado del backend; se omite (con aviso) si no existe.</summary>
public sealed class FactBackendExeAttribute : FactAttribute
{
    public FactBackendExeAttribute()
    {
        if (!BackendExe.Disponible)
        {
            Skip = "Falta artifacts/backend/B1Monitor.Backend.dll (artifacts/backend/app): ejecuta build/publish-backend.ps1.";
        }
    }
}

/// <summary>Prueba de carga larga: solo con <c>B1M_CARGA=1</c> (y con el exe publicado).</summary>
public sealed class FactCargaAttribute : FactAttribute
{
    public FactCargaAttribute()
    {
        if (Environment.GetEnvironmentVariable("B1M_CARGA") != "1")
        {
            Skip = "Carga: definir B1M_CARGA=1 para ejecutarla (5 min, 50 ev/s, 3 detectores simulados).";
        }
        else if (!BackendExe.Disponible)
        {
            Skip = "Falta artifacts/backend/B1Monitor.Backend.dll (artifacts/backend/app): ejecuta build/publish-backend.ps1.";
        }
    }
}
