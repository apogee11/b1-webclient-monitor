using System.Numerics;

namespace B1Monitor.Backend.Core.Store;

/// <summary>Redondeo idéntico al <c>round(x, nd)</c> de Python (mitad al par sobre el valor binario exacto del doble).</summary>
internal static class RedondeoPython
{
    /// <summary><c>round(x, nd)</c> con 0 &lt;= nd &lt;= 15.</summary>
    public static double Redondear(double x, int nd)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0)
        {
            return x;
        }
        var bits = BitConverter.DoubleToInt64Bits(x);
        var negativo = bits < 0;
        var exponente = (int)((bits >> 52) & 0x7FF);
        var fraccion = bits & 0xFFFFFFFFFFFFFL;
        BigInteger mantisa;
        int e2;
        if (exponente == 0)
        {
            mantisa = fraccion;
            e2 = -1074;
        }
        else
        {
            mantisa = fraccion | (1L << 52);
            e2 = exponente - 1075;
        }
        var numerador = mantisa * BigInteger.Pow(10, nd);
        BigInteger q;
        if (e2 >= 0)
        {
            q = numerador << e2;
        }
        else
        {
            var den = BigInteger.One << -e2;
            q = BigInteger.DivRem(numerador, den, out var resto);
            var cmp = (resto * 2).CompareTo(den);
            if (cmp > 0 || (cmp == 0 && !q.IsEven))
            {
                q += 1;
            }
        }
        if (negativo)
        {
            q = -q;
        }
        var r = (double)q / Math.Pow(10, nd);
        return r == 0 && x < 0 ? -0.0 : r;
    }
}
