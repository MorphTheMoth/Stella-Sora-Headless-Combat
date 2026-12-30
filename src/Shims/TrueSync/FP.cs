using System;
using System.Numerics;
using UnityEngine;

namespace TrueSync
{
    [Serializable]
    public struct FP : IEquatable<FP>, IComparable<FP>
    {
        [SerializeField] public long _serializedValue;

        public const long MAX_VALUE = long.MaxValue;
        public const long MIN_VALUE = long.MinValue;
        public const int NUM_BITS = 64;
        public const int FRACTIONAL_PLACES = 32;
        public const long ONE = 1L << 32;
        public const long TEN = 10L << 32;
        public const long HALF = 1L << 31;
        public const long PI_TIMES_2 = 26986075409L;
        public const long PI = 13493037704L;
        public const long PI_OVER_2 = 6746518852L;
        public const long LN2 = 2977044471L;
        public const long LOG2MAX = 133143986176L;
        public const long LOG2MIN = -137438953472L;
        public const int LUT_SIZE = 205887;
        public const long E_ = 11674931200L;

        public static readonly decimal Precision = (decimal)new FP(1L);
        public static readonly FP MaxValue = new FP(MAX_VALUE - 1);
        public static readonly FP MinValue = new FP(MIN_VALUE + 2);
        public static readonly FP IMaxValue = new FP(0x7FFFFFFF00000000L);
        public static readonly FP IMinValue = new FP(MIN_VALUE);
        public static readonly FP One = new FP(ONE);
        public static readonly FP Ten = new FP(TEN);
        public static readonly FP Half = new FP(HALF);
        public static readonly FP Zero = new FP(0L);
        public static readonly FP PositiveInfinity = new FP(MAX_VALUE);
        public static readonly FP NegativeInfinity = new FP(MIN_VALUE + 1);
        public static readonly FP NaN = new FP(MIN_VALUE);
        public static readonly FP EN1 = One / (FP)10;
        public static readonly FP EN2 = One / (FP)100;
        public static readonly FP EN3 = One / (FP)1000;
        public static readonly FP EN4 = One / (FP)10000;
        public static readonly FP EN5 = One / (FP)100000;
        public static readonly FP EN6 = One / (FP)1000000;
        public static readonly FP EN7 = One / (FP)10000000;
        public static readonly FP EN8 = One / (FP)100000000;
        public static readonly FP Epsilon = EN3;
        public static readonly FP Pi = new FP(PI);
        public static readonly FP PiOver2 = new FP(PI_OVER_2);
        public static readonly FP PiTimes2 = new FP(PI_TIMES_2);
        public static readonly FP PiInv = new FP(1367130551L);
        public static readonly FP PiOver2Inv = new FP(2734261102L);
        public static readonly FP Deg2Rad = Pi / (FP)180;
        public static readonly FP Rad2Deg = (FP)180 / Pi;
        public static readonly FP Log2Max = new FP(LOG2MAX);
        public static readonly FP Log2Min = new FP(LOG2MIN);
        public static readonly FP Ln2 = new FP(LN2);
        public static readonly FP E = new FP(E_);

        private static readonly FP LutInterval = (FP)(LUT_SIZE - 1) / PiOver2;
        private static readonly long[] SinLut;
        private static readonly long[] TanLut;

        static FP()
        {
            SinLut = new long[LUT_SIZE];
            TanLut = new long[LUT_SIZE];
            double maxD = (double)MaxValue;
            for (int i = 0; i < LUT_SIZE; i++)
            {
                double angle = i * Math.PI * 0.5 / (LUT_SIZE - 1);
                SinLut[i] = (long)(Math.Sin(angle) * 4294967296.0);
                double t = Math.Tan(angle);
                TanLut[i] = (t > maxD || t < 0.0) ? MAX_VALUE : (long)(t * 4294967296.0);
            }
        }

        public long RawValue => _serializedValue;

        public FP(int value) => _serializedValue = (long)value << FRACTIONAL_PLACES;
        public FP(long rawValue) => _serializedValue = rawValue;

        public static FP FromRaw(long rawValue) => new FP(rawValue);
        public static FP FromFloat(float v) => new FP((long)(v * 4294967296f));
        public static FP FromDouble(double v) => new FP((long)(v * 4294967296.0));
        public static FP FromConfigFloat(float v)
        {
            long scaled = (long)Math.Round((decimal)v * 10000m, MidpointRounding.AwayFromZero);
            return new FP((long)Math.Round(((decimal)scaled / 10000m) * 4294967296m, MidpointRounding.AwayFromZero));
        }
        public static FP FromMyriad(long v)
            => new FP((long)Math.Round(((decimal)v / 10000m) * 4294967296m, MidpointRounding.AwayFromZero));
        public static FP FromPercent(long v)
            => new FP((long)Math.Round(((decimal)v / 100m) * 4294967296m, MidpointRounding.AwayFromZero));

        public long AsLong() => _serializedValue >> FRACTIONAL_PLACES;
        public int AsInt() => (int)(_serializedValue >> FRACTIONAL_PLACES);
        public float AsFloat() => (float)_serializedValue * (1f / 4294967296f);
        public double AsDouble() => (double)_serializedValue * (1.0 / 4294967296.0);
        public static float ToFloat(FP value) => value.AsFloat();
        public int ToInt() => AsInt();

        public static bool IsInfinity(FP x) => x._serializedValue == PositiveInfinity._serializedValue || x._serializedValue == NegativeInfinity._serializedValue;
        public static bool IsNaN(FP x) => x._serializedValue == NaN._serializedValue;

        public static int Sign(FP value) => value._serializedValue < 0 ? -1 : (value._serializedValue > 0 ? 1 : 0);

        public static FP Abs(FP value)
        {
            if (value._serializedValue == MIN_VALUE) return MaxValue;
            long mask = value._serializedValue >> 63;
            return new FP((value._serializedValue + mask) ^ mask);
        }

        public static FP FastAbs(FP value)
        {
            long mask = value._serializedValue >> 63;
            return new FP((value._serializedValue + mask) ^ mask);
        }

        public static FP Floor(FP value) => new FP(value._serializedValue & unchecked((long)0xFFFFFFFF00000000UL));

        public static FP Ceiling(FP value)
        {
            bool hasFrac = (value._serializedValue & 0xFFFFFFFFL) != 0;
            return hasFrac ? new FP((value._serializedValue & unchecked((long)0xFFFFFFFF00000000UL)) + ONE) : value;
        }

        public static FP Round(FP value)
        {
            long frac = value._serializedValue & 0xFFFFFFFFL;
            FP floor = Floor(value);
            if (frac < HALF) return floor;
            if (frac > HALF) return floor + One;
            return (floor._serializedValue & ONE) == 0 ? floor : floor + One;
        }

        public static bool Approximately(FP a, FP b) => Abs(a - b) < Epsilon;

        public static FP operator +(FP x, FP y) => new FP(unchecked(x._serializedValue + y._serializedValue));
        public static FP operator -(FP x, FP y) => new FP(unchecked(x._serializedValue - y._serializedValue));
        public static FP operator -(FP x) => x._serializedValue == MIN_VALUE ? MaxValue : new FP(-x._serializedValue);

        public static FP operator *(FP x, FP y)
        {
            return new FP(unchecked((long)(((Int128)x._serializedValue * y._serializedValue) >> 32)));
        }

        public static FP FastMul(FP x, FP y) => x * y;

        public static FP operator /(FP x, FP y)
        {
            long xl = x._serializedValue;
            long yl = y._serializedValue;
            if (yl == 0) return new FP(-ONE); // exact game quirk: returns -1, never throws

            ulong rem = (ulong)(xl < 0 ? -xl : xl);
            ulong div = (ulong)(yl < 0 ? -yl : yl);
            ulong q = 0UL;
            int bitPos = 33;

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
                if ((d & ~(0xFFFFFFFFFFFFFFFFUL >> bitPos)) != 0UL)
                    return ((xl ^ yl) & MIN_VALUE) == 0 ? MaxValue : MinValue;
                rem <<= 1;
                --bitPos;
            }

            ++q;
            long res = (long)(q >> 1);
            if (((xl ^ yl) & MIN_VALUE) != 0) res = -res;
            return new FP(res);
        }

        public static FP operator %(FP x, FP y)
            => (x._serializedValue == MIN_VALUE && y._serializedValue == -1) ? Zero : new FP(x._serializedValue % y._serializedValue);

        public static bool operator ==(FP x, FP y) => x._serializedValue == y._serializedValue;
        public static bool operator !=(FP x, FP y) => x._serializedValue != y._serializedValue;
        public static bool operator >(FP x, FP y) => x._serializedValue > y._serializedValue;
        public static bool operator <(FP x, FP y) => x._serializedValue < y._serializedValue;
        public static bool operator >=(FP x, FP y) => x._serializedValue >= y._serializedValue;
        public static bool operator <=(FP x, FP y) => x._serializedValue <= y._serializedValue;

        public static implicit operator FP(int v) => new FP((long)v << FRACTIONAL_PLACES);
        public static implicit operator FP(long v) => new FP(v << FRACTIONAL_PLACES);
        public static implicit operator FP(float v) => FromFloat(v);
        public static implicit operator FP(double v) => FromDouble(v);
        public static explicit operator FP(decimal v) => new FP((long)Math.Round(v * 4294967296m));
        public static explicit operator long(FP v) => v.AsLong();
        public static explicit operator float(FP v) => v.AsFloat();
        public static explicit operator double(FP v) => v.AsDouble();
        public static explicit operator decimal(FP v) => (decimal)v._serializedValue / 4294967296m;

        public static FP Sqrt(FP x)
        {
            long xl = x._serializedValue;
            if (xl < 0) return Zero;
            if (xl == 0) return Zero;
            UInt128 num = ((UInt128)(ulong)xl) << FRACTIONAL_PLACES;
            UInt128 res = UInt128.Zero;
            UInt128 bit = UInt128.One << 94;
            while (bit > num) bit >>= 2;
            while (bit != UInt128.Zero)
            {
                if (num >= res + bit)
                {
                    num -= res + bit;
                    res = (res >> 1) + bit;
                }
                else
                {
                    res >>= 1;
                }
                bit >>= 2;
            }
            if (num > res) res++;
            return new FP((long)(ulong)res);
        }

        private static long ClampSinValue(long angle, out bool flipHorizontal, out bool flipVertical)
        {
            long clamped2Pi = angle % PI_TIMES_2;
            if (angle < 0) clamped2Pi += PI_TIMES_2;
            flipVertical = clamped2Pi >= PI;
            long clampedPi = flipVertical ? clamped2Pi - PI : clamped2Pi;
            flipHorizontal = clampedPi >= PI_OVER_2;
            long clampedPi2 = flipHorizontal ? clampedPi - PI_OVER_2 : clampedPi;
            return clampedPi2;
        }

        public static FP Sin(FP x)
        {
            long clamped = ClampSinValue(x._serializedValue, out bool flipH, out bool flipV);
            int idx = (int)Round(new FP(clamped) * LutInterval).AsLong();
            if (idx >= LUT_SIZE) idx = LUT_SIZE - 1;
            if (idx < 0) idx = 0;
            long val = SinLut[flipH ? (LUT_SIZE - 1 - idx) : idx];
            return new FP(flipV ? -val : val);
        }

        public static FP Cos(FP x)
        {
            long xl = x._serializedValue;
            long shifted = xl + (xl > 0 ? -3L * PI_OVER_2 : PI_OVER_2);
            return Sin(new FP(shifted));
        }

        public static FP Tan(FP x)
        {
            long clampedPi = x._serializedValue % PI;
            bool flip = false;
            if (clampedPi < 0)
            {
                clampedPi = -clampedPi;
                flip = true;
            }
            if (clampedPi > PI_OVER_2)
            {
                flip = !flip;
                clampedPi = PI - clampedPi;
            }
            FP rawIdx = new FP(clampedPi) * LutInterval;
            int idx = (int)Round(rawIdx).AsLong();
            if (idx >= LUT_SIZE) idx = LUT_SIZE - 1;
            if (idx < 0) idx = 0;
            FP delta = rawIdx - (FP)idx;
            int sIdx = Math.Clamp(idx + Sign(delta), 0, LUT_SIZE - 1);
            FP n = new FP(TanLut[idx]);
            FP s = new FP(TanLut[sIdx]);
            FP val = n + Abs(n - s) * delta;
            return flip ? -val : val;
        }

        public static FP Atan(FP z)
        {
            if (z == Zero) return Zero;
            bool neg = z < Zero;
            if (neg) z = -z;
            bool inv = z > One;
            if (inv) z = One / z;
            FP zSq = z * z;
            FP d = One + zSq;
            FP term = z / d;
            FP sum = term;
            for (int n = 1; n < 30; n++)
            {
                term = term * (FP)(2 * n) * zSq / ((FP)(2 * n + 1) * d);
                sum += term;
                if (Abs(term) < Epsilon) break;
            }
            if (inv) sum = PiOver2 - sum;
            return neg ? -sum : sum;
        }

        public static FP Atan2(FP y, FP x)
        {
            if (Abs(x) < Epsilon)
            {
                if (y > Epsilon) return PiOver2;
                if (y < Epsilon) return -PiOver2; // exact upstream game quirk
                return Zero;
            }
            FP z = y / x;
            FP c = (FP)28 * EN2;
            if (One + c * z * z == MaxValue) return y < Zero ? -PiOver2 : PiOver2;
            FP res;
            if (Abs(z) < One)
            {
                res = z / (One + c * z * z);
                if (x < Zero) res += (y < Zero ? -Pi : Pi);
            }
            else
            {
                res = PiOver2 - z / (z * z + c);
                if (y < Zero) res -= Pi;
            }
            return res;
        }

        public static FP Acos(FP x)
        {
            if (Abs(x) < Epsilon) return PiOver2;
            FP a = Atan(Sqrt(One - x * x) / x);
            return x < Zero ? a + Pi : a;
        }

        public static FP Asin(FP x) => PiOver2 - Acos(x);

        public bool Equals(FP other) => _serializedValue == other._serializedValue;
        public override bool Equals(object obj) => obj is FP other && Equals(other);
        public override int GetHashCode() => _serializedValue.GetHashCode();
        public int CompareTo(FP other) => _serializedValue.CompareTo(other._serializedValue);
        public override string ToString() => AsFloat().ToString();
    }
}
