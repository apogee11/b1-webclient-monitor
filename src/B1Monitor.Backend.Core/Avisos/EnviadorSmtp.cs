using System.Net.Security;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace B1Monitor.Backend.Core.Avisos;

/// <summary>
/// Envío con MailKit (ADR 0007): SSL implícito (465), STARTTLS (587) o sin cifrar; AUTH (PLAIN/LOGIN/…) lo negocia MailKit.
/// Valida el certificado del servidor con el almacén de Windows; <paramref name="validador"/> solo lo usan las pruebas.
/// </summary>
public sealed class EnviadorSmtp(RemoteCertificateValidationCallback? validador = null) : IEnviadorCorreo
{
    public async Task EnviarAsync(SmtpAjustes smtp, IEnumerable<string> para, string asunto, string cuerpo)
    {
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(smtp.Remitente));
        msg.To.AddRange(para.Select(MailboxAddress.Parse));
        msg.Subject = asunto;
        msg.Body = new TextPart("plain") { Text = cuerpo };
        var opc = smtp.Seguridad switch
        {
            "ssl" => SecureSocketOptions.SslOnConnect,
            "starttls" => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.None,
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // tope global: Timeout de MailKit es por operación
        using var cli = new SmtpClient { Timeout = 20000, ServerCertificateValidationCallback = validador };
        try
        {
            await cli.ConnectAsync(smtp.Host, smtp.Port, opc, cts.Token);
            if (smtp.Usuario.Length > 0)
            {
                await cli.AuthenticateAsync(smtp.Usuario, smtp.Password ?? "", cts.Token);
            }
            await cli.SendAsync(msg, cts.Token);
            await cli.DisconnectAsync(true, cts.Token);
        }
        catch (Exception e) when (e is not EnvioFallidoException)
        {
            throw Traducir(e);
        }
    }

    private static EnvioFallidoException Traducir(Exception e)
    {
        var raiz = e;
        while (raiz.InnerException is not null)
        {
            raiz = raiz.InnerException;
        }
        if (e is OperationCanceledException or TimeoutException)
        {
            return new("timed out talking to the SMTP server.", true);
        }
        if (e is SslHandshakeException || raiz is System.Security.Authentication.AuthenticationException && e is not MailKit.Security.AuthenticationException)
        {
            return new("could not set up TLS with the server (untrusted certificate, or wrong security for that port: 465 = SSL, 587 = STARTTLS).");
        }
        if (e is MailKit.Security.AuthenticationException)
        {
            return new("username or password rejected (Gmail needs an app password).");
        }
        if (e is SmtpCommandException c)
        {
            return c.ErrorCode switch
            {
                SmtpErrorCode.RecipientNotAccepted => new("the server rejected a recipient."),
                SmtpErrorCode.SenderNotAccepted => new("the server rejected the sender (does it have to match the username?)."),
                _ => new($"the SMTP server rejected the message ({(int)c.StatusCode}).", (int)c.StatusCode is >= 400 and < 500),
            };
        }
        if (e is NotSupportedException or ServiceNotAuthenticatedException)
        {
            return new("the server requires authentication or STARTTLS: enter a username and password and pick the security it supports.");
        }
        if (raiz is SocketException s)
        {
            return s.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData => new("SMTP server not found (check the name)."),
                SocketError.ConnectionRefused => new("the server refused the connection (check port and security).", true),
                SocketError.TimedOut => new("timed out connecting to the SMTP server (firewall?).", true),
                _ => new($"network error ({s.SocketErrorCode}).", true),
            };
        }
        if (e is SmtpProtocolException or IOException)
        {
            return new("the server dropped the connection or sent an unexpected reply (check port and security).", true);
        }
        return new("could not send the email (" + raiz.GetType().Name + ").");
    }
}
