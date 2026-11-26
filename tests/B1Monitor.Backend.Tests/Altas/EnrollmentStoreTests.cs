using System.Text.RegularExpressions;
using B1Monitor.Backend.Core;
using B1Monitor.Backend.Core.Enrollment;

namespace B1Monitor.Backend.Tests.Altas;

/// <summary>B12: códigos de alta de un solo uso (ADR 0006): formato, caducidad, un solo uso, solo hashes en la BD, auditoría sin secretos.</summary>
public sealed class EnrollmentStoreTests : IDisposable
{
    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "b1m_enr_" + Guid.NewGuid().ToString("N"));
    private double _ahora = 1_800_000_000.0;
    private readonly EnrollmentStore _e;

    public EnrollmentStoreTests()
    {
        Directory.CreateDirectory(_carpeta);
        Ruta = Path.Combine(_carpeta, "t.sqlite");
        _e = new EnrollmentStore(Ruta, () => _ahora);
    }

    private string Ruta { get; }

    public void Dispose()
    {
        _e.Dispose();
        try
        {
            Directory.Delete(_carpeta, true);
        }
        catch (IOException)
        {
            // temporal
        }
    }

    [Fact]
    public void ElCodigoTieneElFormatoCrockfordYNoSeRepite()
    {
        var codigos = Enumerable.Range(0, 200).Select(_ => _e.CrearCodigo().Codigo).ToList();
        Assert.All(codigos, c => Assert.Matches(new Regex("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$"), c));
        Assert.Equal(200, codigos.Distinct().Count());
    }

    [Fact]
    public void ElCodigoSeCanjeaUnaVezYLaBdSoloTieneHashes()
    {
        var c = _e.CrearCodigo(etiqueta: "sap-prod");
        Assert.True(_e.CodigoValido(c.Codigo));
        Assert.True(_e.CodigoValido(c.Codigo.ToLowerInvariant().Replace("-", " ")));
        var ok = _e.Canjear(c.Codigo, "srv-1", "1.0.0", "10.0.0.5");
        Assert.Equal(ResultadoCanje.Correcto, ok.Resultado);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", ok.Token!);
        Assert.Equal(ResultadoCanje.CodigoInvalido, _e.Canjear(c.Codigo, "srv-2", "1.0.0", "10.0.0.5").Resultado);
        Assert.False(_e.CodigoValido(c.Codigo));
        _e.Dispose();
        var bytes = File.ReadAllBytes(Ruta);
        foreach (var wal in new[] { Ruta + "-wal" }.Where(File.Exists))
        {
            bytes = [.. bytes, .. File.ReadAllBytes(wal)];
        }
        var texto = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain(c.Codigo, texto, StringComparison.Ordinal);
        Assert.DoesNotContain(ok.Token!, texto, StringComparison.Ordinal);
    }

    [Fact]
    public void InexistenteCaducadoYUsadoSeVenIgual()
    {
        var caducado = _e.CrearCodigo(TimeSpan.FromMinutes(10));
        var usado = _e.CrearCodigo();
        _e.Canjear(usado.Codigo, "a", null, null);
        _ahora += 11 * 60;
        var r = new[]
        {
            _e.Canjear("AAAA-BBBB-CCCC", "x", null, null),
            _e.Canjear(caducado.Codigo, "x", null, null),
            _e.Canjear(usado.Codigo, "x", null, null),
            _e.Canjear("mal", "x", null, null),
        };
        Assert.All(r, x => Assert.Equal(new CanjeAlta(ResultadoCanje.CodigoInvalido), x));
        Assert.False(_e.CodigoValido(caducado.Codigo));
    }

    [Fact]
    public void UnNombreEnUsoNoQuemaElCodigoYSePuedeRotarConUnCodigoDeReemplazo()
    {
        var primero = _e.Canjear(_e.CrearCodigo().Codigo, "srv", "1.0", null);
        var c = _e.CrearCodigo();
        Assert.Equal(ResultadoCanje.NombreEnUso, _e.Canjear(c.Codigo, "srv", "1.0", null).Resultado);
        Assert.True(_e.CodigoValido(c.Codigo));
        Assert.Equal(ResultadoCanje.Correcto, _e.Canjear(c.Codigo, "otro", "1.0", null).Resultado);

        var reemplazo = _e.CrearCodigo(reemplazar: true);
        var segundo = _e.Canjear(reemplazo.Codigo, "srv", "1.1", null);
        Assert.Equal(ResultadoCanje.Correcto, segundo.Resultado);
        Assert.NotEqual(primero.Token, segundo.Token);
        var reg = new DetectorRegistry(null, _e.Registrados);
        Assert.Equal("srv", reg.Resolver(segundo.Token));
        Assert.Null(reg.Resolver(primero.Token));
    }

    [Fact]
    public void LaCaducidadSeLimitaEntreDiezMinutosYSieteDias()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _e.CrearCodigo(TimeSpan.FromMinutes(9)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _e.CrearCodigo(TimeSpan.FromDays(8)));
        Assert.Equal(_ahora + 7 * 86400, _e.CrearCodigo(TimeSpan.FromDays(7)).ExpiraEn);
        Assert.Equal(_ahora + 86400, _e.CrearCodigo().ExpiraEn);
    }

    [Fact]
    public void RevocarQuitaElTokenYLaAuditoriaNoLlevaSecretos()
    {
        var c = _e.CrearCodigo(etiqueta: "x");
        var alta = _e.Canjear(c.Codigo, "srv", "1.0", "10.0.0.9");
        var reg = new DetectorRegistry(null, _e.Registrados);
        Assert.Equal("srv", reg.Resolver(alta.Token));
        Assert.True(_e.Revocar("srv", "127.0.0.1"));
        Assert.False(_e.Revocar("srv", "127.0.0.1"));
        reg.Recargar();
        Assert.Null(reg.Resolver(alta.Token));
        var auditoria = string.Join("\n", _e.UltimaAuditoria().Select(a => $"{a.Evento} {a.Detector} {a.Ip} {a.Detalle}"));
        Assert.Contains("alta", auditoria, StringComparison.Ordinal);
        Assert.Contains("revocado", auditoria, StringComparison.Ordinal);
        Assert.DoesNotContain(c.Codigo, auditoria, StringComparison.Ordinal);
        Assert.DoesNotContain(alta.Token!, auditoria, StringComparison.Ordinal);
    }

    [Fact]
    public void ElLimitadorBloqueaTrasCincoFallosPorIpYDesbloqueaAlMinuto()
    {
        var t = 1000.0;
        var l = new LimitadorIntentos(() => t);
        for (var i = 0; i < 4; i++)
        {
            l.RegistrarFallo("1.1.1.1");
        }
        Assert.Null(l.Bloqueo("1.1.1.1"));
        l.RegistrarFallo("1.1.1.1");
        Assert.Equal(60, l.Bloqueo("1.1.1.1"));
        Assert.Null(l.Bloqueo("2.2.2.2"));
        t += 61;
        Assert.Null(l.Bloqueo("1.1.1.1"));
    }

    [Fact]
    public void ElLimitadorGlobalBloqueaA30FallosEnDiezMinutos()
    {
        var t = 1000.0;
        var l = new LimitadorIntentos(() => t);
        for (var i = 0; i < 30; i++)
        {
            l.RegistrarFallo("10.0.0." + i);
            t += 1;
        }
        Assert.NotNull(l.Bloqueo("10.9.9.9"));
        t += 700;
        Assert.Null(l.Bloqueo("10.9.9.9"));
    }

    // ------------------------------------------------------------------ clave de alta compartida (UAT)

    [Fact]
    public void LaClavePermanenteSeReutilizaSinCaducarYRotaElTokenDelMismoNombre()
    {
        Assert.True(_e.AsegurarClavePermanente("se1d-0rb1-m0n1"));
        Assert.True(_e.AsegurarClavePermanente("SE1D-0RB1-M0N1"));           // idempotente
        _ahora += 365 * 86400.0;                                              // un año después sigue valiendo
        Assert.True(_e.CodigoValido("SE1D-0RB1-M0N1"));

        var a = _e.Canjear("SE1D-0RB1-M0N1", "srv-1", "1.0.0", "10.0.0.5");
        var b = _e.Canjear("SE1D-0RB1-M0N1", "srv-2", "1.0.0", "10.0.0.6");
        var c = _e.Canjear("SE1D-0RB1-M0N1", "srv-1", "1.0.1", "10.0.0.5");      // reinstalación: rota el token, no da 409
        Assert.All(new[] { a, b, c }, x => Assert.Equal(ResultadoCanje.Correcto, x.Resultado));
        Assert.NotEqual(a.Token, c.Token);
        Assert.True(_e.CodigoValido("SE1D-0RB1-M0N1"));                      // no se consume
        Assert.Contains(_e.Registrados(), d => d.Nombre == "srv-1");
        Assert.Equal(2, _e.Registrados().Count());
    }

    [Fact]
    public void CambiarLaClavePermanenteInvalidaLaAnteriorYNoTocaLosCodigosDeUnSoloUso()
    {
        var unico = _e.CrearCodigo();
        Assert.True(_e.AsegurarClavePermanente("AAAA-BBBB-CCCC"));
        Assert.True(_e.AsegurarClavePermanente("DDDD-EEEE-FFFF"));
        Assert.False(_e.CodigoValido("AAAA-BBBB-CCCC"));
        Assert.True(_e.CodigoValido("DDDD-EEEE-FFFF"));
        Assert.True(_e.CodigoValido(unico.Codigo));
        Assert.False(_e.AsegurarClavePermanente("corta"));
        Assert.False(_e.AsegurarClavePermanente("UUUU-UUUU-UUUU"));          // la U no está en el alfabeto
        Assert.False(_e.AsegurarClavePermanente(null));
    }

    [Fact]
    public void LaClavePermanenteSoloSeGuardaComoHash()
    {
        Assert.True(_e.AsegurarClavePermanente("SE1D-0RB1-M0N1"));
        _e.Dispose();
        var bytes = File.ReadAllBytes(Ruta);
        foreach (var wal in new[] { Ruta + "-wal" }.Where(File.Exists))
        {
            bytes = [.. bytes, .. File.ReadAllBytes(wal)];
        }
        var texto = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.DoesNotContain("SE1D-0RB1-M0N1", texto, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SE1D0RB1M0N1", texto, StringComparison.OrdinalIgnoreCase);
    }
}
