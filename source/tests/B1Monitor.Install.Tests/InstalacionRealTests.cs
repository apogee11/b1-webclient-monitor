using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Sistema;
using B1Monitor.Common.Sistema.Reales;
using B1Monitor.Detector.Core.Instalacion;
using B1Monitor.Detector.Tests.Support;
using B1Monitor.Install.Tests.Support;

namespace B1Monitor.Install.Tests;

/// <summary>
/// Pruebas REALES (consola de Administrador): servicio <c>TestSeidorB1MonitorDetector</c>, puertos 18xxx, carpeta
/// <c>C:\B1MonitorTest\</c>. Nunca tocan SAP ni los procesos del monitor que ya corran. Se limpian siempre en <c>finally</c>.
/// </summary>
[Collection("Real")]
public class InstalacionRealTests
{
    private const string Token = BackendProcesoFixture.Token;

    [Fact]
    [Trait("Real", "admin")]
    public void FileSystemReal_RestringeElAccesoASystemYAdministradores()
    {
        try
        {
            LimpiezaPruebas.Limpiar();
            var carpeta = Path.Combine(LimpiezaPruebas.Raiz, "acl");
            var fs = new FileSystemReal();
            fs.CrearDirectorio(carpeta);
            fs.RestringirAcceso(carpeta);
            var fichero = Path.Combine(carpeta, "secreto.txt");
            fs.EscribirTexto(fichero, "x");
            fs.RestringirAcceso(fichero);

            foreach (var ruta in new[] { carpeta, fichero })
            {
                var reglas = (Directory.Exists(ruta) ? (FileSystemSecurity)new DirectoryInfo(ruta).GetAccessControl() : new FileInfo(ruta).GetAccessControl())
                    .GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
                Assert.All(reglas, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
                Assert.Equivalent(
                    new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) },
                    reglas.Select(r => (SecurityIdentifier)r.IdentityReference).ToArray());
                Assert.All(reglas, r => Assert.Equal(FileSystemRights.FullControl, r.FileSystemRights));
                Assert.True((Directory.Exists(ruta) ? (FileSystemSecurity)new DirectoryInfo(ruta).GetAccessControl() : new FileInfo(ruta).GetAccessControl()).AreAccessRulesProtected);
            }
            Assert.Equal("x", fs.LeerTexto(fichero));
        }
        finally
        {
            LimpiezaPruebas.Limpiar();
        }
        Assert.False(Directory.Exists(LimpiezaPruebas.Raiz));
    }

    [Fact]
    [Trait("Real", "admin")]
    public async Task Detector_SeInstala_Arranca_EmpujaAlBackend_YSeDesinstala()
    {
        HttpListener? servidorGate = null;
        BackendProcesoFixture? backend = null;
        var pidBackend = -1;
        try
        {
            LimpiezaPruebas.Limpiar();
            var binario = Path.Combine(CarpetaBinario(), "B1Monitor.Detector.dll");
            Assert.True(File.Exists(binario), $"No está el ensamblado compilado: {binario}");

            backend = new BackendProcesoFixture();
            pidBackend = backend.Pid;
            var puertoApi = PuertosLibres.Obtener();
            var puertoGate = PuertosLibres.Obtener();
            var puertoSl = PuertosLibres.Obtener();
            var nodos = new[] { PuertosLibres.Obtener(), PuertosLibres.Obtener() };

            var r = new Respuestas
            {
                Rol = Respuestas.Detector,
                Nombre = BackendProcesoFixture.Detector,
                NombreServicio = LimpiezaPruebas.Servicio,
                RutaInstalacion = Path.Combine(LimpiezaPruebas.Raiz, "Detector"),
                RutaDatos = Path.Combine(LimpiezaPruebas.Raiz, "Datos"),
                RutaLogs = Path.Combine(LimpiezaPruebas.Raiz, "Logs"),
                ApiPuerto = puertoApi.ToString(),
                RutaLogsWebClient = Path.Combine(LimpiezaPruebas.Raiz, "WebLogs"),
                StoreMaxEvents = "2000",
                Sniffer = "1",                                    // esta prueba comprueba el sniffer (raw sockets, SYSTEM)
                BackendHost = "127.0.0.1",
                BackendPuerto = backend.Puerto.ToString(),
                BackendModo = Respuestas.ModoManual,
                BackendInseguro = "1",
                NodosSl = string.Join(',', nodos),
            };
            r.Servicios["gate"] = puertoGate.ToString();
            r.Servicios["servicelayer"] = puertoSl.ToString();

            Directory.CreateDirectory(r.RutaLogsWebClient);
            RuntimePrivado.CopiarCarpeta(CarpetaBinario(), Path.Combine(r.RutaInstalacion, "app"));
            RuntimePrivado.Copiar(Path.Combine(r.RutaInstalacion, "runtime"));
            var ini = Path.Combine(LimpiezaPruebas.Raiz, "respuestas.ini");
            File.WriteAllText(ini, r.Escribir());
            var rutas = RutasDetector.Desde(r);
            var exe = rutas.Dotnet;
            var dll = rutas.Dll;

            // un servidor HTTP propio en el puerto «gate» de prueba: lo único que el detector verá de verdad
            servidorGate = new HttpListener();
            servidorGate.Prefixes.Add($"http://127.0.0.1:{puertoGate}/");
            servidorGate.Start();
            _ = Task.Run(async () =>
            {
                while (servidorGate.IsListening)
                {
                    try
                    {
                        var ctx = await servidorGate.GetContextAsync();
                        ctx.Response.OutputStream.Write("ok"u8);
                        ctx.Response.Close();
                    }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                    {
                        return;
                    }
                }
            });

            var validar = Ejecutar(exe, null, dll, "validar", "--respuestas", ini, "--json");
            CodigoEs(3, validar);                                  // los nodos y servicelayer de prueba no escuchan: solo avisa
            Assert.Contains("\"estado\":\"aviso\"", validar.Salida);

            var init = Ejecutar(exe, null, dll, "init", "--respuestas", ini);
            CodigoEs(3, init);
            Assert.True(File.Exists(Path.Combine(r.RutaDatos, "config.json")));
            Assert.DoesNotContain(Token, File.ReadAllText(Path.Combine(r.RutaDatos, "config.json")));

            var probar = Ejecutar(exe, Token, dll, "probar-backend", "--respuestas", ini, "--token-stdin");
            CodigoEs(0, probar);
            Assert.Contains("accepts the token", probar.Salida);

            var alta = Ejecutar(exe, Token, dll, "alta", "--respuestas", ini, "--token-stdin");
            CodigoEs(0, alta);
            var ficheroToken = Path.Combine(r.RutaDatos, "detector.token");
            Assert.Equal(Token, File.ReadAllText(ficheroToken).Trim());
            Assert.All(new[] { validar, init, probar, alta }, x => Assert.DoesNotContain(Token, x.Salida));

            var instalar = Ejecutar(exe, null, dll, "install-service", "--respuestas", ini);
            Assert.True(instalar.Codigo is 0 or 3, instalar.Salida);
            Assert.DoesNotContain(Token, instalar.Salida);
            var gestor = new TareaProgramadaReal();
            Assert.Equal(EstadoServicio.EnEjecucion, gestor.Estado(LimpiezaPruebas.Servicio));

            // configuración real de la tarea en el Programador de tareas: SYSTEM, arranque con el equipo, reinicio tras fallo y el
            // dotnet.exe del runtime privado como único ejecutable
            var xml = Ejecutar("schtasks.exe", null, "/Query", "/TN", LimpiezaPruebas.Servicio, "/XML").Salida;
            Assert.Contains("S-1-5-18", xml);
            Assert.Contains("<BootTrigger>", xml);
            Assert.Contains("<RestartOnFailure>", xml);
            Assert.Contains(exe, xml);
            Assert.Contains(dll, xml);
            Assert.Contains("run --config", xml);
            AssertTokenConAclRestringida(ficheroToken);
            Assert.Contains(LimpiezaPruebas.ProcesosDePrueba(), p => p.MainModule?.FileName.Equals(exe, StringComparison.OrdinalIgnoreCase) == true);

            // la API local responde y el backend ve al detector empujando
            using var http = new HttpClient();
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"http://127.0.0.1:{puertoApi}/api/health")).StatusCode);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("ok", await http.GetStringAsync($"http://127.0.0.1:{puertoGate}/prueba/{i}"));
            }
            var (arriba, eventos) = await EsperarBackendAsync(backend);
            Assert.True(arriba, "El backend no marcó al detector como activo (up).");

            var estado = Ejecutar(exe, null, dll, "status", "--respuestas", ini);
            Assert.True(estado.Codigo is 0 or 3, estado.Salida);
            Assert.Contains("running", estado.Salida);
            Assert.Contains("Last successful push", estado.Salida);
            Assert.True(eventos >= 1, $"El backend no recibió eventos del tráfico de prueba (events_total={eventos}).");

            // desinstalar conservando datos, comprobarlo y luego con --purge
            CodigoEs(0, Ejecutar(exe, null, dll, "uninstall", "--respuestas", ini));
            Assert.Equal(EstadoServicio.NoExiste, gestor.Estado(LimpiezaPruebas.Servicio));
            Assert.True(File.Exists(Path.Combine(r.RutaDatos, "config.json")));
            Assert.True(File.Exists(ficheroToken));
            Assert.Empty(LimpiezaPruebas.ProcesosDePrueba());

            CodigoEs(3, Ejecutar(exe, null, dll, "uninstall", "--respuestas", ini, "--purge"));      // aviso: ya no estaba instalado
            Assert.False(Directory.Exists(r.RutaDatos));
            Assert.False(Directory.Exists(r.RutaLogs));
        }
        finally
        {
            servidorGate?.Close();
            backend?.Dispose();
            LimpiezaPruebas.Limpiar();
        }

        Assert.False(LimpiezaPruebas.ServicioExiste());
        Assert.False(Directory.Exists(LimpiezaPruebas.Raiz));
        Assert.Empty(LimpiezaPruebas.ProcesosDePrueba());
        Assert.DoesNotContain(Process.GetProcesses(), p => p.Id == pidBackend);
    }

    private static void CodigoEs(int esperado, (int Codigo, string Salida) resultado) =>
        Assert.True(resultado.Codigo == esperado, $"Código {resultado.Codigo} (se esperaba {esperado}). Salida: {resultado.Salida}");

    private static void AssertTokenConAclRestringida(string ruta)
    {
        var seguridad = new FileInfo(ruta).GetAccessControl();
        Assert.True(seguridad.AreAccessRulesProtected);
        var sids = seguridad.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(x => x.IdentityReference.Value).Order().ToArray();
        Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544" }.Order().ToArray(), sids);
    }

    private static async Task<(bool Arriba, long Eventos)> EsperarBackendAsync(BackendProcesoFixture backend)
    {
        var limite = DateTime.UtcNow.AddSeconds(45);
        var arriba = false;
        long eventos = 0;
        while (DateTime.UtcNow < limite)
        {
            var det = (await backend.GetJsonAsync("/api/detectors"))!["detectors"]![0]!;
            arriba = det["up"]!.GetValue<bool>();
            eventos = det["events_total"]!.GetValue<long>();
            if (arriba && eventos >= 1)
            {
                break;
            }
            await Task.Delay(1000);
        }
        return (arriba, eventos);
    }

    private static List<Process> ProcesosDePrueba() =>
        Process.GetProcessesByName("B1Monitor.Detector").Where(p =>
        {
            try
            {
                return p.MainModule?.FileName.StartsWith(LimpiezaPruebas.Raiz, StringComparison.OrdinalIgnoreCase) == true;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }).ToList();

    private static string CarpetaBinario()
    {
        var configuracion = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;       // Debug o Release
        return Path.Combine(RepoPaths.Raiz, "src", "B1Monitor.Detector", "bin", configuracion, "net10.0", "win-x64");
    }

    private static (int Codigo, string Salida) Ejecutar(string exe, string? entrada, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"No arranca {exe}.");
        var salida = p.StandardOutput.ReadToEndAsync();
        var errores = p.StandardError.ReadToEndAsync();
        if (entrada is not null)
        {
            p.StandardInput.WriteLine(entrada);
        }
        p.StandardInput.Close();
        if (!p.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(exe)} {string.Join(' ', args)} no terminó en 3 min.");
        }
        return (p.ExitCode, salida.GetAwaiter().GetResult() + errores.GetAwaiter().GetResult());
    }
}
