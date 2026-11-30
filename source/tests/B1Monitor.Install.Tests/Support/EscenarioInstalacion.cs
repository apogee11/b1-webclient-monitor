using System.Text.Json;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Enroll;
using B1Monitor.Common.Sistema.Fakes;
using B1Monitor.Detector.Core.Instalacion;

namespace B1Monitor.Install.Tests.Support;

/// <summary>API local falsa: la comprobación de «es nuestro detector» sale según <see cref="Sana"/>; el estado es fijo.</summary>
public sealed class FakeApiLocal : IApiLocal
{
    public bool Sana { get; set; } = true;

    public int ComprobacionesSalud { get; private set; }

    public JsonElement? Estado { get; set; }

    /// <summary>Lo que recibió la última comprobación (para verificar que se pregunta con el token y el nombre de la instalación).</summary>
    public (string Token, string Nombre)? UltimaComprobacion { get; private set; }

    public Task<bool> ComprobarDetectorAsync(int puerto, string token, string nombre, CancellationToken ct)
    {
        ComprobacionesSalud++;
        UltimaComprobacion = (token, nombre);
        return Task.FromResult(Sana);
    }

    public Task<JsonElement?> EstadoAsync(int puerto, string token, CancellationToken ct) => Task.FromResult(Estado);
}

/// <summary>Un detector «instalable» sobre dobles: sistema de ficheros, servicios y consola en memoria.</summary>
public sealed class EscenarioInstalacion
{
    public const string Codigo = "AB12-CD34-EF56";
    public const string RutaIni = @"C:\B1MonitorTest\respuestas.ini";

    public FakeFileSystem Fs { get; } = new();

    public FakeServiceManager Servicios { get; } = new();

    public FakeConsole Consola { get; } = new();

    public FakeApiLocal Api { get; } = new();

    public Respuestas R { get; }

    public RutasDetector Rutas { get; }

    public string? EntradaEstandar { get; set; }

    /// <summary>Puertos que «escuchan» en el equipo falso (por defecto todos los de las respuestas).</summary>
    public FakePortProbe Sonda { get; private set; }

    public OpcionesEnroll OpcionesAlta { get; set; } = new() { MaxReintentos = 1, Esperar = (_, _) => Task.CompletedTask };

    public EscenarioInstalacion(string host = "127.0.0.1", int puerto = 8899, string huella = "")
    {
        R = new Respuestas
        {
            Rol = Respuestas.Detector,
            Nombre = "det-sap-1",
            NombreServicio = "TestSeidorB1MonitorDetector",
            RutaInstalacion = @"C:\B1MonitorTest\Detector",
            RutaDatos = @"C:\B1MonitorTest\Datos",
            RutaLogs = @"C:\B1MonitorTest\Logs",
            ApiPuerto = "18901",
            RutaLogsWebClient = @"C:\B1MonitorTest\WebLogs",
            StoreMaxEvents = "5000",
            BackendHost = host,
            BackendPuerto = puerto.ToString(),
            BackendHuella = huella.Length > 0 ? huella : new string('a', 64),
            BackendCodigo = Codigo,
            NodosSl = "18951,18952,18953",
        };
        R.Servicios["gate"] = "18941";
        R.Servicios["tcli"] = "18942";
        R.Servicios["servicelayer"] = "18950";
        Rutas = RutasDetector.Desde(R);
        Sonda = new FakePortProbe(18941, 18942, 18950, 18951, 18952, 18953);
        Fs.CrearDirectorio(R.RutaLogsWebClient);                 // los logs del Web Client existen y la cuenta ya los puede leer
        Fs.LecturaLibre.Add(R.RutaLogsWebClient);
        Fs.EscribirTexto(RutaIni, R.Escribir());
    }

    /// <summary>Reescribe el fichero de respuestas tras cambiar <see cref="R"/>.</summary>
    public void Guardar() => Fs.EscribirTexto(RutaIni, R.Escribir());

    /// <summary>Hace que además escuchen estos puertos (p. ej. otro proceso ocupando el de la API local).</summary>
    public void Escuchar(params int[] puertos) => Sonda = new FakePortProbe(new[] { 18941, 18942, 18950, 18951, 18952, 18953 }.Concat(puertos).ToArray());

    public void QuitarEscucha(params int[] puertos) => Sonda = new FakePortProbe(new[] { 18941, 18942, 18950, 18951, 18952, 18953 }.Except(puertos).ToArray());

    /// <summary>Pone el binario instalado (el instalador de Inno lo copia a la carpeta de instalación).</summary>
    public void InstalarBinario()
    {
        Fs.TamanosFalsos[Rutas.Dll] = 70_000_000;
        Fs.TamanosFalsos[Rutas.Dotnet] = 150_000;
    }

    public ComandosDetector Comandos() => new(new EntornoComando
    {
        Fs = Fs,
        Servicios = Servicios,
        Consola = Consola,
        Sonda = Sonda,
        ApiLocal = Api,
        Version = "1.2.3-prueba",
        RutaExeActual = Rutas.Dll,
        LeerEntrada = () => EntradaEstandar,
        OpcionesAlta = OpcionesAlta,
        IntentosSalud = 3,
        EsperaSalud = TimeSpan.Zero,
        Esperar = (_, _) => Task.CompletedTask,
    });

    public Task<int> Ejecutar(string comando, params string[] extra) =>
        Comandos().EjecutarAsync([comando, "--respuestas", RutaIni, .. extra]);

    public JsonElement ConfigEscrita() => JsonDocument.Parse(Fs.LeerTexto(Rutas.Config)).RootElement;
}
