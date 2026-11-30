using System.IO.Compression;

namespace B1Monitor.Detector.Core.Http;

/// <summary>Callback por mensaje WebSocket completo (equivale a <c>on_msg(op, payload, size, note, ts)</c>).</summary>
/// <param name="op">Nombre del opcode: cont, text, binary, close, ping, pong o el número como texto.</param>
/// <param name="payload">Contenido ya descomprimido y recortado a <c>maxBody</c>.</param>
/// <param name="size">Tamaño real del contenido (antes de recortar).</param>
/// <param name="note">Aviso (p. ej. fallo de permessage-deflate) o null.</param>
/// <param name="ts">Marca de tiempo del último trozo alimentado.</param>
public delegate void WebSocketMessageHandler(string op, byte[] payload, long size, string? note, double ts);

/// <summary>
/// Parser de UN sentido de una conexión WebSocket (frames RFC 6455 + permessage-deflate RFC 7692).
/// Port de <c>httpparse.WsSide</c>; replica sus rarezas: cada mensaje comprimido se descomprime con un
/// contexto NUEVO (sin compartir ventana entre mensajes) y los frames de control se emiten sin descomprimir.
/// </summary>
public sealed class WebSocketSide
{
    private const long LongitudMaxima = 64L * 1024 * 1024;
    private static readonly byte[] ColaDeflate = [0x00, 0x00, 0xFF, 0xFF];

    private readonly WebSocketMessageHandler _onMsg;
    private readonly int _maxBody;
    private readonly bool _deflate;
    private byte[] _buf = new byte[256];
    private int _ini;
    private int _fin;
    private int? _fragOp;
    private readonly MemoryStream _frag = new();
    private bool _fragRsv1;
    private bool _dead;

    public WebSocketSide(WebSocketMessageHandler onMsg, int maxBody, bool deflate)
    {
        _onMsg = onMsg;
        _maxBody = maxBody;
        _deflate = deflate;
    }

    /// <summary>Nombre del opcode como en <c>OPS</c> de Python; los demás, su número.</summary>
    public static string OpName(int op) => op switch
    {
        0 => "cont",
        1 => "text",
        2 => "binary",
        8 => "close",
        9 => "ping",
        10 => "pong",
        _ => op.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Alimenta bytes del flujo; emite cada mensaje completo. Tras un frame absurdo (&gt;64 MiB) queda muerto.</summary>
    public void Feed(ReadOnlySpan<byte> data, double ts)
    {
        if (_dead)
        {
            return;
        }
        Append(data);
        while (true)
        {
            var b = new ReadOnlySpan<byte>(_buf, _ini, _fin - _ini);
            if (b.Length < 2)
            {
                return;
            }
            var fin = (b[0] & 0x80) != 0;
            var rsv1 = (b[0] & 0x40) != 0;
            var op = b[0] & 0x0F;
            var masked = (b[1] & 0x80) != 0;
            ulong ln = (uint)(b[1] & 0x7F);
            var pos = 2;
            if (ln == 126)
            {
                if (b.Length < 4)
                {
                    return;
                }
                ln = (ulong)((b[2] << 8) | b[3]);
                pos = 4;
            }
            else if (ln == 127)
            {
                if (b.Length < 10)
                {
                    return;
                }
                ln = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b.Slice(2, 8));
                pos = 10;
            }
            ReadOnlySpan<byte> key = default;
            if (masked)
            {
                if (b.Length < pos + 4)
                {
                    return;
                }
                key = b.Slice(pos, 4);
                pos += 4;
            }
            if (ln > LongitudMaxima)
            {
                _dead = true;
                return;
            }
            if ((ulong)(b.Length - pos) < ln)
            {
                return;
            }
            var payload = b.Slice(pos, (int)ln).ToArray();
            if (masked)
            {
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= key[i & 3];
                }
            }
            _ini += pos + (int)ln;
            if (_ini == _fin)
            {
                _ini = _fin = 0;
            }
            if (op >= 8)
            {
                Emit(op, payload, false, ts);
                continue;
            }
            if (op != 0)
            {
                _fragOp = op;
                _frag.SetLength(0);
                _fragRsv1 = rsv1;
            }
            _frag.Write(payload);
            if (fin)
            {
                // «frag_op or 1»: una continuación sin inicio previo se emite como texto.
                Emit(_fragOp ?? 1, _frag.ToArray(), _fragRsv1, ts);
                _fragOp = null;
                _frag.SetLength(0);
            }
        }
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (_fin + data.Length > _buf.Length)
        {
            var vivos = _fin - _ini;
            var nuevo = vivos + data.Length > _buf.Length ? new byte[Math.Max(_buf.Length * 2, vivos + data.Length)] : _buf;
            Buffer.BlockCopy(_buf, _ini, nuevo, 0, vivos);
            _buf = nuevo;
            _ini = 0;
            _fin = vivos;
        }
        data.CopyTo(_buf.AsSpan(_fin));
        _fin += data.Length;
    }

    private void Emit(int op, byte[] payload, bool compressed, double ts)
    {
        string? note = null;
        if (compressed && _deflate)
        {
            try
            {
                payload = Descomprimir(payload);
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException)
            {
                note = "permessage-deflate: could not decompress";
            }
        }
        var corte = Math.Min(payload.Length, Math.Max(_maxBody, 0));
        _onMsg(OpName(op), payload.AsSpan(0, corte).ToArray(), payload.Length, note, ts);
    }

    /// <summary>Raw deflate de un mensaje: se le añade 00 00 ff ff (RFC 7692 §7.2.2) y se descomprime con contexto nuevo.</summary>
    private static byte[] Descomprimir(byte[] payload)
    {
        var entrada = new byte[payload.Length + ColaDeflate.Length];
        payload.CopyTo(entrada, 0);
        ColaDeflate.CopyTo(entrada, payload.Length);
        using var origen = new MemoryStream(entrada);
        using var deflate = new DeflateStream(origen, CompressionMode.Decompress);
        using var salida = new MemoryStream();
        deflate.CopyTo(salida);
        return salida.ToArray();
    }
}
