using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using B1Monitor.Backend.Core.Avisos;
using B1Monitor.Backend.Tests.ApiHttp;
using B1Monitor.Backend.Tests.Store;

namespace B1Monitor.Backend.Tests.Avisos;

/// <summary>
/// Servidor SMTP en proceso, sin red externa: texto plano, SSL implicito (<c>implicito</c>) y/o STARTTLS, y AUTH PLAIN.
/// Certificado autofirmado generado al vuelo (los clientes de prueba lo aceptan con <see cref="AceptaTodo"/>).
/// </summary>
public sealed class SmtpFalso : IDisposable
{
    public static bool AceptaTodo(object s, X509Certificate? c, X509Chain? ch, SslPolicyErrors e) => true;

    private static readonly Lazy<X509Certificate2> Cert = new(() =>
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
    });

    private readonly TcpListener _l = new(IPAddress.Loopback, 0);
    private readonly bool _implicito, _starttls;
    public List<string> Mensajes { get; } = [];
    public List<string> Auth { get; } = [];
    public int Puerto => ((IPEndPoint)_l.LocalEndpoint).Port;

    public SmtpFalso(bool implicito = false, bool starttls = false)
    {
        (_implicito, _starttls) = (implicito, starttls);
        _l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await _l.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(() => Atender(c));
            }
        });
    }

    private void Atender(TcpClient c)
    {
        try
        {
            using var _ = c;
            Stream s = c.GetStream();
            if (_implicito)
            {
                var ssl = new SslStream(s);
                ssl.AuthenticateAsServer(Cert.Value);
                s = ssl;
            }
            var r = new StreamReader(s, Encoding.UTF8);
            var w = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            w.WriteLine("220 falso");
            while (r.ReadLine() is { } linea)
            {
                if (linea.StartsWith("EHLO", StringComparison.Ordinal))
                {
                    w.WriteLine("250-falso");
                    if (_starttls && s is not SslStream)
                    {
                        w.WriteLine("250-STARTTLS");
                    }
                    w.WriteLine("250 AUTH PLAIN");
                }
                else if (linea.StartsWith("STARTTLS", StringComparison.Ordinal))
                {
                    w.WriteLine("220 listo");
                    var ssl = new SslStream(s);
                    ssl.AuthenticateAsServer(Cert.Value);
                    s = ssl;
                    r = new StreamReader(s, Encoding.UTF8);
                    w = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                }
                else if (linea.StartsWith("AUTH PLAIN", StringComparison.Ordinal))
                {
                    string carga;
                    if (linea.Length > 11) { carga = linea[11..]; } else { w.WriteLine("334 "); carga = r.ReadLine()!; }
                    lock (Auth) { Auth.Add(Encoding.UTF8.GetString(Convert.FromBase64String(carga)).Replace('\0', '|')); }
                    w.WriteLine("235 ok");
                }
                else if (linea.StartsWith("DATA", StringComparison.Ordinal))
                {
                    w.WriteLine("354 ok");
                    var sb = new StringBuilder();
                    while (r.ReadLine() is { } l && l != ".")
                    {
                        sb.AppendLine(l);
                    }
                    lock (Mensajes) { Mensajes.Add(sb.ToString()); }
                    w.WriteLine("250 ok");
                }
                else if (linea.StartsWith("QUIT", StringComparison.Ordinal))
                {
                    w.WriteLine("221 adios");
                    return;
                }
                else
                {
                    w.WriteLine("250 ok");
                }
            }
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
        {
            // el cliente cerro o rechazo el certificado: la prueba lo comprueba por su lado
        }
    }

    public void Dispose() => _l.Stop();
}
public sealed class CorreoGrabado : IEnviadorCorreo
{
    public List<(string[] Para, string Asunto, string Cuerpo)> Enviados { get; } = [];

    public Task EnviarAsync(SmtpAjustes smtp, IEnumerable<string> para, string asunto, string cuerpo)
    {
        Enviados.Add(([.. para], asunto, cuerpo));
        return Task.CompletedTask;
    }
}

public sealed class CorreoFallon(bool transitorio, int fallos) : IEnviadorCorreo
{
    public int Intentos { get; private set; }

    public Task EnviarAsync(SmtpAjustes smtp, IEnumerable<string> para, string asunto, string cuerpo) =>
        ++Intentos <= fallos ? Task.FromException(new EnvioFallidoException("falla", transitorio)) : Task.CompletedTask;
}

public class AvisosTests
{
    private static readonly double N = AlmacenPrueba.Ahora;

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static JsonElement Snap(double t, bool up, string k = "servicelayer:50003") =>
        Json($"{{\"t\":{t.ToString("R", System.Globalization.CultureInfo.InvariantCulture)},\"targets\":[{{\"k\":\"{k}\",\"svc\":\"servicelayer\",\"label\":\"{k}\",\"up\":{(up ? "true" : "false")}}}]}}");

    private static (AvisosStore, string) Config(string carpeta, bool restablecido)
    {
        var ruta = Path.Combine(carpeta, "avisos.json");
        var a = new AvisosStore(ruta);
        a.GuardarSmtp(new SmtpAjustes("localhost", 25, "none", "", "mon@x.es", null));
        a.GuardarDestinatarios(Json($"{{\"notify_recovery\":{(restablecido ? "true" : "false")},\"recipients\":[{{\"email\":\"a@x.es\",\"downtime\":true,\"high_usage\":false}},{{\"email\":\"b@x.es\",\"downtime\":true,\"high_usage\":false}},{{\"email\":\"u@x.es\",\"downtime\":false,\"high_usage\":true}}]}}"));
        return (a, ruta);
    }

    private static Avisador Cablear(AlmacenPrueba bd, AvisosStore a, CorreoGrabado c)
    {
        var av = new Avisador(a, c, bd.Store.AvisoMarcar, id => bd.Store.AvisoHecho(id, "down"), d => d, _ => { });
        bd.Store.AlCambioDisponibilidad = cs => av.Procesar(cs).GetAwaiter().GetResult();
        return av;
    }

    [Fact]
    public void UnAvisoPorCaidaYSinDuplicadosTrasReiniciar()
    {
        using var bd = new AlmacenPrueba();
        var (a, _) = Config(bd.Carpeta, restablecido: false);
        var c = new CorreoGrabado();
        using (Cablear(bd, a, c))
        {
            bd.Store.AvailApply("d1", Snap(N - 20, true));
            bd.Store.AvailApply("d1", Snap(N - 15, false));
            bd.Store.AvailApply("d1", Snap(N - 10, false));   // sigue caído: nada nuevo
            bd.Store.AvailApply("d1", Snap(N - 5, true));     // restablecido, casilla apagada: nada
        }
        Assert.Single(c.Enviados);
        Assert.Equal(["a@x.es", "b@x.es"], c.Enviados[0].Para);
        Assert.Contains("servicelayer:50003", c.Enviados[0].Asunto);

        // Reinicio con la caída aún abierta: no se vuelve a avisar.
        bd.Store.AvailApply("d1", Snap(N - 4, false));        // nueva caída (otro intervalo): 1 aviso
        Assert.Equal(2, c.Enviados.Count);
        bd.Reabrir();
        using (Cablear(bd, a, c))
        {
            bd.Store.AvailApply("d1", Snap(N - 3, false));
        }
        Assert.Equal(2, c.Enviados.Count);
    }

    [Fact]
    public void RestablecidoSoloConLaCasillaYUnHuecoNoEsCaida()
    {
        using var bd = new AlmacenPrueba();
        var (a, _) = Config(bd.Carpeta, restablecido: true);
        var c = new CorreoGrabado();
        using var av = Cablear(bd, a, c);
        bd.Store.AvailApply("d1", Snap(N - 200, true));
        bd.Store.AvailApply("d1", Snap(N - 100, true));       // hueco > 30 s: nodata, sin correo
        Assert.Empty(c.Enviados);
        bd.Store.AvailApply("d1", Snap(N - 60, false));
        bd.Store.AvailApply("d1", Snap(N - 30, true));
        Assert.Equal(2, c.Enviados.Count);
        Assert.Contains("Restored", c.Enviados[1].Asunto);
        Assert.Contains("30 s", c.Enviados[1].Cuerpo);
    }

    [Fact]
    public void UnaCaidaQueSigueTrasUnHuecoNodataNoSeAvisaDeNuevo()
    {
        using var bd = new AlmacenPrueba();
        var (a, _) = Config(bd.Carpeta, restablecido: true);
        var c = new CorreoGrabado();
        using var av = Cablear(bd, a, c);
        bd.Store.AvailApply("d1", Snap(N - 400, true));
        bd.Store.AvailApply("d1", Snap(N - 390, false));      // caida: 1 aviso
        bd.Store.AvailApply("d1", Snap(N - 200, false));      // hueco > 30 s y sigue caido: misma caida
        Assert.Single(c.Enviados);
        bd.Store.AvailApply("d1", Snap(N - 190, false));
        Assert.Single(c.Enviados);
        bd.Store.AvailApply("d1", Snap(N - 180, true));       // recuperacion real observada: restablecido
        Assert.Equal(2, c.Enviados.Count);
        bd.Store.AvailApply("d1", Snap(N - 170, false));      // nueva caida: aviso nuevo
        Assert.Equal(3, c.Enviados.Count);
    }

    [Fact]
    public async Task UnFalloTransitorioSeReintentaUnaVezYUnoPermanenteNo()
    {
        using var bd = new AlmacenPrueba();
        var (a, _) = Config(bd.Carpeta, restablecido: false);
        var log = new List<string>();
        var c = new CorreoFallon(transitorio: true, fallos: 1);
        using (var av = new Avisador(a, c, bd.Store.AvisoMarcar, id => bd.Store.AvisoHecho(id, "down"), d => d, log.Add, TimeSpan.Zero))
        {
            await av.Procesar([new("down", 1, "d1", "k", "svc", "Servicio", N, 0)]);
        }
        Assert.Equal(2, c.Intentos);                          // 1 fallo + 1 reintento
        Assert.Empty(log);
        var p = new CorreoFallon(transitorio: false, fallos: 5);
        using (var av = new Avisador(a, p, bd.Store.AvisoMarcar, id => bd.Store.AvisoHecho(id, "down"), d => d, log.Add, TimeSpan.Zero))
        {
            await av.Procesar([new("down", 2, "d1", "k", "svc", "Servicio", N, 0)]);
        }
        Assert.Equal(1, p.Intentos);
        Assert.Single(log);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("starttls")]
    [InlineData("ssl")]
    public async Task SmtpRealContraServidorFalsoConLasTresSeguridades(string seguridad)
    {
        using var srv = new SmtpFalso(implicito: seguridad == "ssl", starttls: seguridad == "starttls");
        var smtp = new SmtpAjustes("127.0.0.1", srv.Puerto, seguridad, seguridad == "none" ? "" : "usr", "Monitor SAP B1 <mon@x.es>", "pw-prueba");
        await new EnviadorSmtp(SmtpFalso.AceptaTodo).EnviarAsync(smtp, ["a@x.es", "b@x.es"], "Prueba ñ caída", "cuerpo con ñ y\n.punto inicial\n");
        var m = Assert.Single(srv.Mensajes);
        Assert.Contains("From: Monitor SAP B1 <mon@x.es>", m);
        Assert.Contains("Subject: Prueba =?utf-8?b?", m);             // cabecera no ASCII codificada
        Assert.Contains("\n..punto inicial", m);              // dot-stuffing en el cable (el servidor falso no lo deshace)
        Assert.Equal(seguridad == "none" ? 0 : 1, srv.Auth.Count);
        if (seguridad != "none")
        {
            Assert.Equal("|usr|pw-prueba", srv.Auth[0]);
        }
    }

    [Fact]
    public async Task ConCertificadoNoConfiableFallaConMensajeLegibleYSeguridadIncorrectaTambien()
    {
        using var srv = new SmtpFalso(implicito: true);
        var ok = new SmtpAjustes("127.0.0.1", srv.Puerto, "ssl", "", "mon@x.es", null);
        var e = await Assert.ThrowsAsync<EnvioFallidoException>(() => new EnviadorSmtp().EnviarAsync(ok, ["a@x.es"], "x", "y"));
        Assert.Contains("TLS", e.Message);                    // autofirmado y sin validador de prueba
        Assert.False(e.Transitorio);
        var mal = await Assert.ThrowsAsync<EnvioFallidoException>(() =>
            new EnviadorSmtp(SmtpFalso.AceptaTodo).EnviarAsync(ok with { Seguridad = "none" }, ["a@x.es"], "x", "y"));
        Assert.NotEmpty(mal.Message);
    }

    [Fact]
    public async Task ErrorLegibleSiElPuertoEstaCerrado()
    {
        var libre = new TcpListener(IPAddress.Loopback, 0);
        libre.Start();
        var cerrado = ((IPEndPoint)libre.LocalEndpoint).Port;
        libre.Stop();
        var e = await Assert.ThrowsAsync<EnvioFallidoException>(() =>
            new EnviadorSmtp().EnviarAsync(new SmtpAjustes("127.0.0.1", cerrado, "none", "", "mon@x.es", null), ["a@x.es"], "x", "y"));
        Assert.Contains("server", e.Message);
        Assert.True(e.Transitorio);
    }
    [Fact]
    public async Task GuardarSmtpExigeEnvioCorrectoYNoExponeNadaDelSmtp()
    {
        using var smtp = new SmtpFalso();
        using var s = new ServidorPrueba();
        object Cuerpo(int puerto, string pass = "secreto-xyz") => new
        {
            smtp = new { host = "127.0.0.1", port = puerto, security = "none", user = "usuario-abc", sender = "Monitor <mon@x.es>", password = pass },
            test_to = "dest@x.es",
        };
        var mal = await s.Enviar("PUT", "/api/alerts/smtp", Cuerpo(1));
        Assert.Equal(422, mal.Codigo);
        Assert.False((await s.GetJson("/api/alerts")).GetProperty("smtp").GetProperty("configured").GetBoolean());
        Assert.Equal(400, (await s.Enviar("PUT", "/api/alerts/smtp", Cuerpo(smtp.Puerto, ""))).Codigo);   // sin contrasena (validacion: 400): no conserva ninguna

        var bien = await s.Enviar("PUT", "/api/alerts/smtp", Cuerpo(smtp.Puerto));
        Assert.Equal(200, bien.Codigo);
        Assert.Single(smtp.Mensajes);
        var vista = await s.Get("/api/alerts");
        foreach (var secreto in new[] { "secreto-xyz", "usuario-abc", "127.0.0.1", "has_password", "\"host\"", "\"port\"", "\"user\"", "\"security\"" })
        {
            Assert.DoesNotContain(secreto, vista.Texto + bien.Texto);
        }
        Assert.True(vista.Json.GetProperty("smtp").GetProperty("configured").GetBoolean());
        Assert.Equal("Monitor <mon@x.es>", vista.Json.GetProperty("smtp").GetProperty("sender").GetString());
        Assert.DoesNotContain("secreto-xyz", File.ReadAllText(Path.Combine(s.Carpeta, "avisos.json")));

        var malos = new { recipients = new[] { new { email = "no-es-email", downtime = true, high_usage = false } }, notify_recovery = true };
        Assert.Equal(400, (await s.Enviar("PUT", "/api/alerts/recipients", malos)).Codigo);
        var g = await s.Enviar("PUT", "/api/alerts/recipients", new
        {
            notify_recovery = true,
            recipients = new[] { new { email = "a@x.es", downtime = true, high_usage = false }, new { email = "A@x.es", downtime = false, high_usage = true } },
        });
        Assert.Equal(200, g.Codigo);
        var r = g.Json.GetProperty("recipients");
        Assert.True(r[0].GetProperty("recovery").GetBoolean());                                             // hereda el notify_recovery del cuerpo
        Assert.Equal(1, r.GetArrayLength());                                                                // duplicado fusionado
        Assert.True(r[0].GetProperty("downtime").GetBoolean() && r[0].GetProperty("high_usage").GetBoolean());
        Assert.Equal(404, (await s.Enviar("PUT", "/api/alerts/groups", new { })).Codigo);                   // los grupos ya no existen
    }

    [Fact]
    public void RecoveryEsPorDestinatario()
    {
        using var bd = new AlmacenPrueba();
        var a = new AvisosStore(Path.Combine(bd.Carpeta, "avisos.json"));
        a.GuardarDestinatarios(Json("{\"recipients\":[{\"email\":\"a@x.es\",\"downtime\":true,\"high_usage\":false,\"recovery\":true},{\"email\":\"b@x.es\",\"downtime\":true,\"high_usage\":false,\"recovery\":false}]}"));
        Assert.Equal([true, false], a.Destinatarios.Select(d => d.Recovery));
        Assert.Equal([true, false], new AvisosStore(Path.Combine(bd.Carpeta, "avisos.json")).Destinatarios.Select(d => d.Recovery)); // persiste
    }

    [Fact]
    public void UnAvisosJsonAntiguoConGruposSeAplanaADestinatariosDeCaida()
    {
        using var bd = new AlmacenPrueba();
        var ruta = Path.Combine(bd.Carpeta, "avisos.json");
        File.WriteAllText(ruta, """
            {"notify_restore":true,"groups":[{"id":"1","name":"G1","emails":["a@x.es","b@x.es"]},{"id":"2","name":"G2","emails":["B@x.es","c@x.es"]}],
             "smtp":{"host":"h","port":25,"security":"none","user":"","from":"m@x.es","password_dpapi":""}}
            """);
        var a = new AvisosStore(ruta);
        Assert.Equal(["a@x.es", "b@x.es", "c@x.es"], a.Destinatarios.Select(d => d.Email));
        Assert.All(a.Destinatarios, d => Assert.True(d.Downtime && !d.HighUsage));
        Assert.All(a.Destinatarios, d => Assert.True(d.Recovery));                                          // la casilla global pasa a cada uno
        Assert.NotNull(a.Smtp);
        a.GuardarSmtp(a.Smtp!);                                                                            // reescribe en el formato nuevo
        var texto = File.ReadAllText(ruta);
        Assert.DoesNotContain("groups", texto);
        Assert.Equal(3, new AvisosStore(ruta).Destinatarios.Count);
    }

    // ---- High resource usage (reloj = tiempo de las muestras; sin esperas reales) ----

    private static (Avisador, CorreoGrabado, AvisosStore, Func<(Avisador, CorreoGrabado)>) Uso(AlmacenPrueba bd, bool recuperacion = true)
    {
        var (a, _) = Config(bd.Carpeta, recuperacion);
        var c = new CorreoGrabado();
        (Avisador, CorreoGrabado) Nuevo() => (new Avisador(a, c, bd.Store.AvisoMarcar, id => bd.Store.AvisoHecho(id, "down"), d => "SRV-" + d, _ => { }, null,
            bd.Store.UsoAvisado, bd.Store.UsoMarcar), c);
        var (av, _) = Nuevo();
        return (av, c, a, Nuevo);
    }

    [Fact]
    public async Task UsoAltoUnSoloCorreoPorEpisodioHisteresisYReinicioSinDuplicar()
    {
        using var bd = new AlmacenPrueba();
        var (av, c, _, nuevo) = Uso(bd);
        var t = N;
        for (; t < N + 180; t += 10)
        {
            await av.AlMuestra("d1", t, 95, 10);                    // 170 s sostenidos: aun no
        }
        Assert.Empty(c.Enviados);
        await av.AlMuestra("d1", t, 95, 10);                        // 180 s: se abre
        t += 10;
        var m = Assert.Single(c.Enviados);
        Assert.Equal(["u@x.es"], m.Para);                           // solo quien tiene high_usage
        Assert.Contains("High resource usage: CPU on SRV-d1", m.Asunto);
        Assert.StartsWith("[B1 Web Client Monitor - ENV] ", m.Asunto);
        Assert.Contains("95%", m.Cuerpo);
        Assert.Contains("(UTC", m.Cuerpo);
        for (var k = 0; k < 30; k++, t += 10)
        {
            await av.AlMuestra("d1", t, 99, 10);                    // sigue alto: sin tormenta
        }
        await av.AlMuestra("d1", t, 85, 10);                        // entre 80 y 90: sigue el episodio
        t += 10;
        Assert.Single(c.Enviados);
        av.Dispose();
        var (av2, _) = nuevo();                                     // reinicio del backend con el episodio abierto
        using (av2)
        {
            for (var k = 0; k < 30; k++, t += 10)
            {
                await av2.AlMuestra("d1", t, 96, 10);
            }
            Assert.Single(c.Enviados);                              // sin duplicado
            await av2.AlMuestra("d1", t, 70, 10);                   // < 80: normalizado
            t += 10;
            Assert.Equal(2, c.Enviados.Count);
            Assert.Contains("Back to normal: CPU", c.Enviados[1].Asunto);
            for (var k = 0; k < 19; k++, t += 10)
            {
                await av2.AlMuestra("d1", t, 95, 10);               // nuevo episodio tras 190 s
            }
            Assert.Equal(3, c.Enviados.Count);
        }
    }

    [Fact]
    public async Task UsoAltoUnHuecoNoAbreNiCierraYLaMemoriaYElAvisoDeRecuperacionSonIndependientes()
    {
        using var bd = new AlmacenPrueba();
        var (av, c, _, _) = Uso(bd, recuperacion: false);
        using var _ = av;
        await av.AlMuestra("d1", N, 95, 95);
        await av.AlMuestra("d1", N + 100, 95, 95);                  // hueco de 100 s: no cuenta como sostenido
        await av.AlMuestra("d1", N + 200, 95, 95);
        Assert.Empty(c.Enviados);
        for (var t = N + 210; t <= N + 400; t += 10)
        {
            await av.AlMuestra("d1", t, 95, 95);
        }
        Assert.Equal(2, c.Enviados.Count);                          // CPU y Memory, un correo cada una
        Assert.Contains(c.Enviados, e => e.Asunto.Contains("Memory on"));
        Assert.True(bd.Store.UsoAvisado("d1", "CPU"));              // 600 s sin muestras: el hueco no cierra el episodio
        await av.AlMuestra("d1", N + 1000, 10, 10);                 // la primera muestra real baja cierra, sin correo (notify_recovery apagado)
        Assert.False(bd.Store.UsoAvisado("d1", "CPU"));
        Assert.Equal(2, c.Enviados.Count);
        await av.AlMuestra("d2", N, 95, null);                      // otro servidor / sin memoria: no rompe nada
    }

    [Fact]
    public async Task LaCaidaSoloVaAQuienTieneDowntime()
    {
        using var bd = new AlmacenPrueba();
        var (a, _) = Config(bd.Carpeta, false);
        var c = new CorreoGrabado();
        using var av = Cablear(bd, a, c);
        bd.Store.AvailApply("d1", Snap(N - 20, true));
        bd.Store.AvailApply("d1", Snap(N - 15, false));
        Assert.Equal(["a@x.es", "b@x.es"], Assert.Single(c.Enviados).Para);
        await Task.CompletedTask;
    }
}
