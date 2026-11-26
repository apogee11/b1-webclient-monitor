using B1Monitor.Backend.Core.Comandos;
using B1Monitor.Backend.Core.Tls;
using B1Monitor.Common.Configuracion;
using B1Monitor.Common.Sistema.Fakes;

namespace B1Monitor.Install.Tests.Support;

/// <summary>Certificados falsos: recuerdan lo que se «generó» y fallan con una contraseña mala, sin tocar el disco.</summary>
public sealed class FakeCertificados : ICertificadosBackend
{
    public const string ContrasenaBuena = "pfx-buena";
    public static readonly string HuellaAutofirmado = new('a', 64);
    public static readonly string HuellaPfx = new('b', 64);

    private readonly Dictionary<string, (string Huella, DateTimeOffset Caduca)> _estado = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Llamadas { get; } = [];

    public int Generaciones { get; private set; }

    public EstadoCertificado Estado(string dirTls) =>
        _estado.TryGetValue(dirTls, out var e) ? new EstadoCertificado(true, e.Caduca, e.Huella) : new EstadoCertificado(false, null, null);

    public (string Huella, DateTimeOffset Caduca) Autofirmado(string dirTls, IEnumerable<string> nombres, IEnumerable<string> ips, string? cuenta, bool renovar)
    {
        Llamadas.Add($"autofirmado renovar={renovar} cuenta={cuenta ?? "-"} nombres={string.Join('|', nombres)} ips={string.Join('|', ips)}");
        if (renovar || !_estado.ContainsKey(dirTls))
        {
            Generaciones++;
            _estado[dirTls] = (renovar && _estado.ContainsKey(dirTls) ? new string('c', 64) : HuellaAutofirmado, DateTimeOffset.UtcNow.AddYears(5));
        }
        return _estado[dirTls];
    }

    public (string Huella, DateTimeOffset Caduca) ImportarPfx(string rutaPfx, string contrasena, string dirTls, string? cuenta)
    {
        Llamadas.Add($"importar {rutaPfx}");
        ComprobarPfx(rutaPfx, contrasena);
        _estado[dirTls] = (HuellaPfx, DateTimeOffset.UtcNow.AddYears(2));
        return _estado[dirTls];
    }

    public string ComprobarPfx(string rutaPfx, string contrasena) =>
        contrasena == ContrasenaBuena ? HuellaPfx : throw new CertificadoException("The .pfx password is incorrect.");

    public void Poner(string dirTls, string huella) => _estado[dirTls] = (huella, DateTimeOffset.UtcNow.AddYears(5));
}

/// <summary>API del backend falsa: responde con la huella que se le diga (o no responde).</summary>
public sealed class FakeApiBackend : IApiBackend
{
    public bool Responde { get; set; } = true;

    public string? HuellaQueSirve { get; set; }

    public (int, int)? Detectores { get; set; } = (3, 2);

    public int Consultas { get; private set; }

    public Task<RespuestaVersion?> VersionAsync(int puerto, string huellaEsperada, CancellationToken ct)
    {
        Consultas++;
        return Task.FromResult(Responde ? new RespuestaVersion("1.2.3-prueba", HuellaQueSirve ?? huellaEsperada) : null);
    }

    public Task<(int Total, int Activos)?> DetectoresAsync(int puerto, string huellaEsperada, CancellationToken ct) =>
        Task.FromResult(Detectores is { } d ? (d.Item1, d.Item2) : ((int, int)?)null);
}

/// <summary>Un backend «instalable» sobre dobles: sistema de ficheros, servicios, cortafuegos y consola en memoria.</summary>
public sealed class EscenarioBackend
{
    public const string RutaIni = @"C:\B1MonitorTest\respuestas-backend.ini";
    public const string RutaExeActual = @"C:\B1MonitorTest\paquete\B1Monitor.Backend.exe";

    public FakeFileSystem Fs { get; } = new();

    public FakeServiceManager Servicios { get; } = new();


    public FakePerfiles Perfiles { get; } = new();

    public FakeConsole Consola { get; } = new();

    public FakeApiBackend Api { get; } = new();

    public FakeCertificados Certificados { get; } = new();

    public Respuestas R { get; }

    public RutasBackend Rutas { get; }

    public string? EntradaEstandar { get; set; }

    public FakePortProbe Sonda { get; set; } = new();

    public EscenarioBackend(string puerto = "18500")
    {
        R = new Respuestas
        {
            Rol = Respuestas.Backend,
            NombreServicio = "TestSeidorB1MonitorBackend",
            RutaInstalacion = @"C:\B1MonitorTest\Backend\Instalacion",
            RutaDatos = @"C:\B1MonitorTest\Backend\Datos",
            RutaLogs = @"C:\B1MonitorTest\Backend\Datos\logs",
            ServidorPuerto = puerto,
            ServidorCertificado = Respuestas.AutoFirmado,
            ServidorRetencionDias = "7",
            ServidorHostPublico = "srv-central",
        };
        Rutas = RutasBackend.Desde(R);
        Fs.TamanosFalsos[RutaExeActual] = 49_700_000;
        Guardar();
    }

    public void Guardar() => Fs.EscribirTexto(RutaIni, R.Escribir());

    /// <summary>Pone el binario instalado (el script de instalar copia el exe a la carpeta de instalación).</summary>
    public void InstalarBinario()
    {
        Fs.TamanosFalsos[Rutas.Dll] = 49_700_000;
        Fs.TamanosFalsos[Rutas.Dotnet] = 150_000;
    }

    public ComandosBackend Comandos() => new(new EntornoBackend
    {
        Fs = Fs,
        Servicios = Servicios,
        Perfiles = Perfiles,
        Consola = Consola,
        Sonda = Sonda,
        Api = Api,
        Certificados = Certificados,
        Version = "1.2.3-prueba",
        RutaExeActual = RutaExeActual,
        LeerEntrada = () => EntradaEstandar,
        IntentosSalud = 3,
        EsperaSalud = TimeSpan.Zero,
        Esperar = (_, _) => Task.CompletedTask,
    });

    public Task<int> Ejecutar(string comando, params string[] extra) =>
        Comandos().EjecutarAsync([comando, "--respuestas", RutaIni, .. extra]);

    /// <summary>Instala hasta dejar el servicio en marcha (init + binario + install-service).</summary>
    public async Task InstalarTodoAsync()
    {
        Assert.Equal(0, await Ejecutar("init"));
        InstalarBinario();
        Assert.Equal(0, await Ejecutar("install-service"));
    }
}
