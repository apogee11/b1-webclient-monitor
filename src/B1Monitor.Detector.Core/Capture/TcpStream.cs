namespace B1Monitor.Detector.Core.Capture;

/// <summary>Reensamblado de un sentido de una conexión TCP: aritmética de secuencia de 32 bits envolvente, descarta retransmisiones.</summary>
public sealed class TcpStream
{
    private uint? _siguiente;

    /// <summary>
    /// Acepta un segmento. Devuelve los bytes NUEVOS (vacío si no hay datos que entregar) y si hubo un hueco previo.
    /// </summary>
    public ReadOnlySpan<byte> Accept(uint seq, ReadOnlySpan<byte> carga, bool syn, out bool hueco)
    {
        hueco = false;
        if (syn)
        {
            _siguiente = unchecked(seq + 1);
            return default;
        }
        if (carga.IsEmpty)
        {
            return default;
        }
        if (_siguiente is null)
        {
            _siguiente = unchecked(seq + (uint)carga.Length);
            return carga;
        }
        var diff = unchecked(seq - _siguiente.Value);
        if (diff == 0)
        {
            _siguiente = unchecked(_siguiente.Value + (uint)carga.Length);
            return carga;
        }
        if (diff < 0x80000000)                       // hueco
        {
            _siguiente = unchecked(seq + (uint)carga.Length);
            hueco = true;
            return carga;
        }
        var solape = unchecked(_siguiente.Value - seq);   // retransmisión
        if (solape >= carga.Length)
        {
            return default;
        }
        _siguiente = unchecked(_siguiente.Value + (uint)(carga.Length - solape));
        return carga[(int)solape..];
    }
}
