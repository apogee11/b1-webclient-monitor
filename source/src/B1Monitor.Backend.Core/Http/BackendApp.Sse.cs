using System.Text;
using B1Monitor.Backend.Core.Store;
using B1Monitor.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace B1Monitor.Backend.Core.Http;

/// <summary>Canal SSE <c>full</c> (<c>/api/stream</c>): <c>snapshot</c> y luego un <c>batch</c> por paquete, con ping cada 10 s.</summary>
public sealed partial class BackendApp
{
    private async Task Sse(HttpContext ctx)
    {
        if (!TrySseSlot())
        {
            await Enviar(ctx, 503, Error("too many SSE clients connected"));
            return;
        }
        SuscripcionFull? sus = null;
        try
        {
            var last = ctx.Request.Headers["Last-Event-ID"].ToString();
            long? lastId = long.TryParse(last, out var l) ? l : null;
            sus = Agregador.SuscribirFull(lastId);
            ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var r = ctx.Response;
            r.StatusCode = 200;
            r.ContentType = "text/event-stream";
            r.Headers.CacheControl = "no-store";
            CabecerasCors(ctx);
            var snapshot = new Dictionary<string, object?>
            {
                ["schema"] = sus.Schema,
                ["events"] = sus.Filas,
                ["res"] = Agregador.ResHistoria(),
                ["status"] = Estado(),
                ["server_time"] = Reloj(),
                ["channel"] = "full",
                ["full_interval"] = Agregador.FullInterval,
                ["resumed"] = sus.Reanudada,
                ["gap"] = sus.Hueco,
            };
            if (sus.Hwm > 0)
            {
                snapshot["hwm"] = sus.Hwm;
            }
            await Escribir(ctx, "snapshot", snapshot, sus.Hwm);
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                using var espera = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                espera.CancelAfter(TimeSpan.FromSeconds(Opciones.SsePingSeconds > 0 ? Opciones.SsePingSeconds : 10));
                try
                {
                    if (!await sus.Cola.WaitToReadAsync(espera.Token))
                    {
                        break; // el agregador nos dio de baja (cola llena) o se está parando
                    }
                    while (sus.Cola.TryRead(out var pack))
                    {
                        await Escribir(ctx, "batch", pack.ComoDiccionario(), pack.Hwm);
                    }
                }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
        }
        finally
        {
            if (sus is not null)
            {
                Agregador.Desuscribir(sus);
            }
            ReleaseSseSlot();
        }
    }

    private static async Task Escribir(HttpContext ctx, string evento, object? carga, long? id)
    {
        var sb = new StringBuilder();
        if (id is > 0)
        {
            sb.Append("id: ").Append(id.Value).Append('\n');
        }
        sb.Append("event: ").Append(evento).Append("\ndata: ").Append(JsonPython.Codificar(carga)).Append("\n\n");
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }
}
