using System.Globalization;
using System.Numerics;

namespace TokenScope.Core.Analytics.Joint;

// The input contract is the round-trip decimal spelling of each event value.
// Keep it exact through aggregation, pivoting and proof checks. In particular
// a small decimal difference cannot disappear in a double cumulative sum.
internal readonly struct Q : IComparable<Q>
{
    private readonly BigInteger _n;
    private readonly BigInteger _d;
    private BigInteger D => _d.IsZero ? BigInteger.One : _d;
    internal int Sign => _n.Sign;

    private Q(BigInteger n, BigInteger d)
    {
        if (d.IsZero) throw new DivideByZeroException();
        if (n.IsZero) { this = default; return; }
        if (d.Sign < 0) { n = -n; d = -d; }
        var g = d.IsOne ? BigInteger.One : BigInteger.GreatestCommonDivisor(n, d);
        _n = n / g;
        _d = d / g;
    }

    public static implicit operator Q(int value) => new(value, 1);
    internal static Q From(double x)
    {
        if (!double.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x));
        if (x >= int.MinValue && x <= int.MaxValue && x == (int)x) return (int)x;
        var s = x.ToString("R", CultureInfo.InvariantCulture);
        var exp = s.IndexOf('E');
        var power = exp < 0 ? 0 : int.Parse(s.AsSpan(exp + 1), CultureInfo.InvariantCulture);
        if (exp >= 0) s = s[..exp];
        var dot = s.IndexOf('.');
        if (dot >= 0) { power -= s.Length - dot - 1; s = s.Remove(dot, 1); }
        var n = BigInteger.Parse(s, CultureInfo.InvariantCulture);
        return power < 0 ? new(n, BigInteger.Pow(10, -power)) : new(n * BigInteger.Pow(10, power), 1);
    }

    private static Q Binary(double x)
    {
        var bits = BitConverter.DoubleToUInt64Bits(x);
        var exponent = (int)((bits >> 52) & 2047);
        var mantissa = (bits & ((1UL << 52) - 1)) | (exponent == 0 ? 0UL : 1UL << 52);
        var shift = Math.Max(1, exponent) - 1075;
        BigInteger n = x < 0 ? -(long)mantissa : (long)mantissa;
        return shift >= 0 ? new(n << shift, 1) : new(n, BigInteger.One << -shift);
    }

    internal double ToDouble()
    {
        var a = (int)Math.Max(0, _n.GetBitLength() - 62);
        var b = (int)Math.Max(0, D.GetBitLength() - 62);
        return Math.ScaleB((double)(_n >> a) / (double)(D >> b), a - b);
    }

    internal double Outward(bool upper)
    {
        var x = ToDouble();
        if (!double.IsFinite(x)) return upper ? x : double.MaxValue;
        while (upper ? Binary(x) < this : Binary(x) > this)
        {
            x = upper ? Math.BitIncrement(x) : Math.BitDecrement(x);
            if (!double.IsFinite(x)) break;
        }
        return x;
    }

    public int CompareTo(Q other) => _n.Sign != other._n.Sign ? _n.Sign.CompareTo(other._n.Sign)
        : D == other.D ? _n.CompareTo(other._n) : (_n * other.D).CompareTo(other._n * D);
    public static bool operator <(Q a, Q b) => a.CompareTo(b) < 0;
    public static bool operator >(Q a, Q b) => a.CompareTo(b) > 0;
    public static bool operator <=(Q a, Q b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Q a, Q b) => a.CompareTo(b) >= 0;
    public static Q operator +(Q a, Q b) => a.Sign == 0 ? b : b.Sign == 0 ? a :
        a.D == b.D ? new(a._n + b._n, a.D) : new(a._n * b.D + b._n * a.D, a.D * b.D);
    public static Q operator -(Q a) => new(-a._n, a.D);
    public static Q operator -(Q a, Q b) => a + -b;
    public static Q operator *(Q a, Q b) => a.Sign == 0 || b.Sign == 0 ? default :
        a._n.IsOne && a.D.IsOne ? b : b._n.IsOne && b.D.IsOne ? a : new(a._n * b._n, a.D * b.D);
    public static Q operator /(Q a, Q b) => new(a._n * b.D, a.D * b._n);
    internal Q Abs() => Sign < 0 ? -this : this;
    public override string ToString() => D.IsOne ? _n.ToString(CultureInfo.InvariantCulture) :
        string.Create(CultureInfo.InvariantCulture, $"{_n}/{D}");
}

internal sealed record LinearRow(Dictionary<int, Q> Terms, Q B, JointConstraint? Source = null)
{
    internal static LinearRow Dense(double[] a, double b) =>
        new(Enumerable.Range(0, a.Length).Where(i => a[i] != 0).ToDictionary(i => i, i => Q.From(a[i])), Q.From(b));

    internal static void Add(Dictionary<int, Q> terms, int i, Q value)
    {
        var sum = terms.GetValueOrDefault(i) + value;
        if (sum.Sign == 0) terms.Remove(i);
        else terms[i] = sum;
    }
}
