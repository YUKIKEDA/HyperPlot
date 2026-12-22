using System.Numerics;

namespace HyperPlot.Tests;

/// <summary>An exact fraction, for references that must not round.</summary>
internal readonly struct Fraction : IComparable<Fraction>
{
    private readonly BigInteger _over;
    private readonly BigInteger _under;

    private Fraction(BigInteger over, BigInteger under)
    {
        var divisor = BigInteger.GreatestCommonDivisor(over, under) * under.Sign;
        (_over, _under) = (over / divisor, under / divisor);
    }

    public int Sign => _over.Sign;

    public static Fraction operator +(Fraction a, Fraction b) => new((a._over * b._under) + (b._over * a._under), a._under * b._under);

    public static Fraction operator -(Fraction a, Fraction b) => new((a._over * b._under) - (b._over * a._under), a._under * b._under);

    public static Fraction operator *(Fraction a, Fraction b) => new(a._over * b._over, a._under * b._under);

    public static Fraction operator /(Fraction a, Fraction b) => new(a._over * b._under, a._under * b._over);

    public static bool operator <(Fraction a, Fraction b) => a.CompareTo(b) < 0;

    public static bool operator >(Fraction a, Fraction b) => a.CompareTo(b) > 0;

    public static explicit operator double(Fraction a) => (double)a._over / (double)a._under;

    /// <summary>Returns a multiple of 1/1,024 as it is.</summary>
    public static Fraction Of(double value)
    {
        Assert.True(double.IsInteger(value * 1024), $"{value} is not a multiple of 1/1,024");
        return new Fraction((BigInteger)(value * 1024), 1024);
    }

    public int CompareTo(Fraction other) => (_over * other._under).CompareTo(other._over * _under);
}
