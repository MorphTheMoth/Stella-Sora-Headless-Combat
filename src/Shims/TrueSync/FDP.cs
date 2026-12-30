using System;
using System.Numerics;

namespace TrueSync
{
    public struct FDP : IEquatable<FDP>, IComparable<FDP>
    {
        public long _raw;

        public const int FRACTIONAL_BITS = 24;
        public const long ONE = 16777216L; // 1L << 24

        public static readonly FDP Zero = new FDP(0L);
        public static readonly FDP One = new FDP(ONE);
        public static readonly FDP MaxValue = new FDP(long.MaxValue);
        public static readonly FDP MinValue = new FDP(long.MinValue);
        public static readonly FDP EN1 = One / (FDP)10L;
        public static readonly FDP EN2 = One / (FDP)100L;
        public static readonly FDP EN3 = One / (FDP)1000L;
        public static readonly FDP EN4 = One / (FDP)10000L;
        public static readonly FDP Epsilon = EN3;
        public static readonly FDP HALF = One / (FDP)2L;

        public FDP(long raw) => _raw = raw;

        public static FDP FromLong(long v)
        {
            if (v > 0x7FFFFFFFFFL) return MaxValue;
            if (v < -0x8000000000L) return MinValue;
            return new FDP(v << FRACTIONAL_BITS);
        }

        public static FDP FromDouble(double v)
        {
            if (double.IsNaN(v)) return Zero;
            double d = v * 16777216.0;
            if (d >= long.MaxValue) return MaxValue;
            if (d <= long.MinValue) return MinValue;
            return new FDP((long)Math.Round(d, MidpointRounding.AwayFromZero));
        }

        public static FDP FromFloat(float v) => FromDouble(v);

        public static FDP FromDecimal(decimal v)
        {
            decimal d = Math.Round(v * 16777216m, MidpointRounding.AwayFromZero);
            if (d >= long.MaxValue) return MaxValue;
            if (d <= long.MinValue) return MinValue;
            return new FDP((long)d);
        }

        public static FDP FromMyriad(long v) => FromDecimal((decimal)v / 10000m);
        public static FDP FromPercent(long v) => FromDecimal((decimal)v / 100m);

        public static FDP FromConfigFloat(float v)
        {
            long s = (long)Math.Round((decimal)v * 10000m, MidpointRounding.AwayFromZero);
            return new FDP((long)Math.Round(((decimal)s / 10000m) * 16777216m, MidpointRounding.AwayFromZero));
        }

        public static FDP FromFP(FP fp) => new FDP(fp._serializedValue >> 8);

        public static FP ToFP(FDP fdp)
        {
            if (fdp._raw >= 0x80000000000000L) return FP.MaxValue;
            if (fdp._raw <= -0x80000000000001L) return FP.MinValue;
            return new FP(fdp._raw << 8);
        }

        public long AsLong()
        {
            long q = _raw >> FRACTIONAL_BITS;
            if (_raw < 0 && (_raw & 0xFFFFFFL) != 0) q++;
            return q;
        }

        public long ToLong() => AsLong();
        public double AsDouble() => _raw * (1.0 / 16777216.0);
        public float AsFloat() => (float)AsDouble();
        public float ToFloat() => AsFloat();

        public static FDP Min(FDP a, FDP b) => a._raw <= b._raw ? a : b;
        public static FDP Max(FDP a, FDP b) => a._raw >= b._raw ? a : b;
        public static FDP Clamp(FDP v, FDP min, FDP max) => v._raw < min._raw ? min : (v._raw > max._raw ? max : v);
        public static FDP Clamp(FDP v, long min, long max) => Clamp(v, FromLong(min), FromLong(max));

        public static FDP operator +(FDP x, FDP y)
        {
            Int128 sum = (Int128)x._raw + y._raw;
            if (sum > long.MaxValue) return MaxValue;
            if (sum < long.MinValue) return MinValue;
            return new FDP((long)sum);
        }

        public static FDP operator -(FDP x, FDP y)
        {
            Int128 diff = (Int128)x._raw - y._raw;
            if (diff > long.MaxValue) return MaxValue;
            if (diff < long.MinValue) return MinValue;
            return new FDP((long)diff);
        }

        public static FDP operator -(FDP x) => x._raw == long.MinValue ? MaxValue : new FDP(-x._raw);

        public static FDP operator *(FDP x, FDP y)
            => new FDP(unchecked((long)(((Int128)x._raw * y._raw) >> FRACTIONAL_BITS)));

        public static FDP operator /(FDP x, FDP y)
        {
            long xl = x._raw;
            long yl = y._raw;
            if (yl == 0) return xl < 0 ? MinValue : MaxValue;

            ulong rem = (ulong)(xl < 0 ? -xl : xl);
            ulong div = (ulong)(yl < 0 ? -yl : yl);
            ulong q = 0UL;
            int bitPos = 25;

            while ((div & 0xFUL) == 0UL && bitPos >= 4)
            {
                div >>= 4;
                bitPos -= 4;
            }

            while (rem != 0UL && bitPos >= 0)
            {
                int shift = BitOperations.LeadingZeroCount(rem);
                if (shift > bitPos) shift = bitPos;
                rem <<= shift;
                bitPos -= shift;
                ulong d = rem / div;
                rem %= div;
                q += d << bitPos;
                rem <<= 1;
                --bitPos;
            }

            ++q;
            long res = (long)(q >> 1);
            if (((xl ^ yl) & long.MinValue) != 0) res = -res;
            return new FDP(res);
        }

        public static bool operator ==(FDP a, FDP b) => a._raw == b._raw;
        public static bool operator !=(FDP a, FDP b) => a._raw != b._raw;
        public static bool operator >(FDP a, FDP b) => a._raw > b._raw;
        public static bool operator >=(FDP a, FDP b) => a._raw >= b._raw;
        public static bool operator <(FDP a, FDP b) => a._raw < b._raw;
        public static bool operator <=(FDP a, FDP b) => a._raw <= b._raw;

        public static bool operator >(FDP a, long b) => a._raw > FromLong(b)._raw;
        public static bool operator >=(FDP a, long b) => a._raw >= FromLong(b)._raw;
        public static bool operator <(FDP a, long b) => a._raw < FromLong(b)._raw;
        public static bool operator <=(FDP a, long b) => a._raw <= FromLong(b)._raw;

        public static implicit operator FDP(FP fp) => FromFP(fp);
        public static implicit operator FDP(int v) => FromLong(v);
        public static implicit operator FDP(long v) => FromLong(v);
        public static explicit operator FP(FDP v) => ToFP(v);
        public static explicit operator FDP(decimal v) => FromDecimal(v);
        public static explicit operator FDP(double v) => FromDouble(v);
        public static explicit operator FDP(float v) => FromFloat(v);
        public static explicit operator double(FDP v) => v.AsDouble();
        public static explicit operator float(FDP v) => v.AsFloat();
        public static explicit operator long(FDP v) => v.AsLong();

        public bool Equals(FDP other) => _raw == other._raw;
        public override bool Equals(object obj) => obj is FDP other && Equals(other);
        public override int GetHashCode() => _raw.GetHashCode();
        public int CompareTo(FDP other) => _raw.CompareTo(other._raw);
        public override string ToString() => AsDouble().ToString("G");
    }
}
