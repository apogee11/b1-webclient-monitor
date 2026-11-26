using System.Numerics;

namespace B1Monitor.Detector.Core.Resources;

/// <summary>Redondeo idéntico al <c>round()</c> de Python (mitad al par sobre el valor binario exacto del doble).</summary>
public static class PyMath
{
    /// <summary><c>round(x, nd)</c> con 0 &lt;= nd &lt;= 15.</summary>
    public static double Round(double x, int nd)
    {
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0)
        {
            return x;
        }
        var q = RedondearEscalado(x, nd);
        var r = (double)q / Math.Pow(10, nd);
        return r == 0 && x < 0 ? -0.0 : r;
    }

    /// <summary><c>round(x)</c> (entero, mitad al par).</summary>
    public static long RoundInt(double x) => (long)RedondearEscalado(x, 0);

    private static BigInteger RedondearEscalado(double x, int nd)
    {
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
            var doble = resto * 2;
            var cmp = doble.CompareTo(den);
            if (cmp > 0 || (cmp == 0 && !q.IsEven))
            {
                q += 1;
            }
        }
        return negativo ? -q : q;
    }
}
