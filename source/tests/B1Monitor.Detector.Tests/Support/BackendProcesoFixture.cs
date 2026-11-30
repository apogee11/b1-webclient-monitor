using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace B1Monitor.Detector.Tests.Support;

/// <summary>
/// Arranca el backend .NET compilado (<c>src/B1Monitor.Backend/bin/&lt;config&gt;/…/B1Monitor.Backend.dll</c>, ejecutado con dotnet.exe) en HTTP plano,
/// en un puerto 18xxx con configuración, BD y topología TEMPORALES (detector "det-test", token "test-token-0001"), y garantiza
/// su cierre al desechar. Hace falta haber compilado la solución (<c>build.ps1</c>).
/// </summary>
public sealed class BackendProcesoFixture : IDisposable
{
    public const string Token = "test-token-0001";
    public const string Detector = "det-test";

    private readonly Process _proceso;
    private readonly StringBuilder _salida = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public int Puerto { get; }
    public string Directorio { get; }
    public string BaseUrl => $"http://127.0.0.1:{Puerto}";
    public string IngestUrl => BaseUrl + "/api/ingest";
    public int Pid => _proceso.Id;

    public static string RutaExe()
    {
        var configuracion = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;       // Debug o Release
        return Path.Combine(RepoPaths.Raiz, "src", "B1Monitor.Backend", "bin", configuracion, "net10.0", "win-x64", "B1Monitor.Backend.dll");
    }

    public BackendProcesoFixture(int espera = 30)
    {
        var exe = RutaExe();
        if (!File.Exists(exe))
        {
            throw new FileNotFoundException($"No está el backend compilado: {exe}. Ejecuta build.ps1.");
        }
        Puerto = PuertosLibres.Obtener();
        Directorio = Path.Combine(Path.GetTempPath(), "b1mon_be_" + Guid.NewGuid().ToString("N")[..8]);
        var datos = Path.Combine(Directorio, "data");
        Directory.CreateDirectory(datos);

        var cfgPath = Path.Combine(Directorio, "config.json");
        File.WriteAllText(cfgPath, new JsonObject
        {
            ["data_dir"] = datos.Replace('\\', '/'),
            ["listen_host"] = "127.0.0.1",
            ["listen_port"] = Puerto,
        }.ToJsonString());
        File.WriteAllText(Path.Combine(datos, "topology.json"), JsonSerializer.Serialize(new[] { new { name = Detector, token = Token } }));

        var psi = LanzadorDotnet.Crear(exe);
        psi.WorkingDirectory = Directorio;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        foreach (var a in new[] { "run", "--config", cfgPath, "--http" })
        {
            psi.ArgumentList.Add(a);
        }
        _proceso = Process.Start(psi) ?? throw new InvalidOperationException("No arranca el backend.");
        _proceso.OutputDataReceived += (_, e) => Anotar(e.Data);
        _proceso.ErrorDataReceived += (_, e) => Anotar(e.Data);
        _proceso.BeginOutputReadLine();
        _proceso.BeginErrorReadLine();

        var limite = DateTime.UtcNow.AddSeconds(espera);
        while (DateTime.UtcNow < limite)
        {
            if (_proceso.HasExited)
            {
                break;
            }
            try
            {
                if (_http.GetAsync(BaseUrl + "/api/version").GetAwaiter().GetResult().IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                Thread.Sleep(200);
            }
        }
        var log = Registro();
        Dispose();
        throw new InvalidOperationException("El backend de pruebas no arrancó. Registro: " + log);
    }

    private void Anotar(string? linea)
    {
        if (linea is null)
        {
            return;
        }
        lock (_salida)
        {
            if (_salida.Length < 20000)
            {
                _salida.AppendLine(linea);
            }
        }
    }

    public string Registro()
    {
        lock (_salida)
        {
            return _salida.ToString();
        }
    }

    public async Task<JsonNode?> GetJsonAsync(string ruta)
    {
        var texto = await _http.GetStringAsync(BaseUrl + ruta);
        return JsonNode.Parse(texto);
    }

    public bool HaTerminado => _proceso.HasExited;

    public void Dispose()
    {
        try
        {
            if (!_proceso.HasExited)
            {
                _proceso.Kill(entireProcessTree: true);
                _proceso.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // ya terminó
        }
        _proceso.Dispose();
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
                Thread.Sleep(300);                   // el SQLite puede tardar en liberarse; el directorio es temporal
            }
        }
    }
}
