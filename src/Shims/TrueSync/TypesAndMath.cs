using System;
using System.Collections.Generic;
using UnityEngine;

namespace TrueSync
{
    public static class TSMath
    {
        public static readonly FP Pi = FP.Pi;
        public static readonly FP PiOver2 = FP.PiOver2;
        public static readonly FP Epsilon = FP.Epsilon;
        public static readonly FP Deg2Rad = FP.Deg2Rad;
        public static readonly FP Rad2Deg = FP.Rad2Deg;

        public static FP Abs(FP v) => FP.Abs(v);
        public static FP Sin(FP v) => FP.Sin(v);
        public static FP Cos(FP v) => FP.Cos(v);
        public static FP Tan(FP v) => FP.Tan(v);
        public static FP Asin(FP v) => FP.Asin(v);
        public static FP Acos(FP v) => FP.Acos(v);
        public static FP Sqrt(FP v) => FP.Sqrt(v);
        public static FP Floor(FP v) => FP.Floor(v);
        public static int FloorToInt(FP v) => (int)(v._serializedValue >> 32);
        public static int CeilToInt(FP v) => (int)(FP.Ceiling(v)._serializedValue >> 32);
        public static int RoundToInt(FP v) => (int)(FP.Round(v)._serializedValue >> 32);
        public static int Sign(FP v) => v._serializedValue < 0 ? -1 : (v._serializedValue > 0 ? 1 : 0);
        public static FP Min(FP a, FP b) => b <= a ? b : a;
        public static FP Max(FP a, FP b) => a <= b ? b : a;
        public static FP Clamp(FP v, FP min, FP max) => v < min ? min : (v > max ? max : v);
        public static FP Clamp01(FP v) => Clamp(v, FP.Zero, FP.One);
        public static FP Lerp(FP a, FP b, FP t) => a + (b - a) * Clamp01(t);
        public static FP Repeat(FP t, FP len) => Clamp(t - Floor(t / len) * len, FP.Zero, len);

        public static FP Pow(FP b, FP exp)
        {
            if (b == FP.One || exp == FP.Zero) return FP.One;
            if (b == FP.Zero) return exp < FP.Zero ? FP.PositiveInfinity : FP.Zero;
            return Pow2(exp * Log2(b));
        }

        private static FP Log2(FP x)
        {
            if (x <= FP.Zero) return FP.MinValue;
            long raw = x._serializedValue;
            long b = 1L << 31;
            long y = 0;
            while (raw < FP.ONE) { raw <<= 1; y -= FP.ONE; }
            while (raw >= (FP.ONE << 1)) { raw >>= 1; y += FP.ONE; }
            ulong z = (ulong)raw;
            for (int i = 0; i < 32; i++)
            {
                z = (ulong)(((UInt128)z * z) >> 32);
                if (z >= ((ulong)FP.ONE << 1))
                {
                    z >>= 1;
                    y += b;
                }
                b >>= 1;
            }
            return new FP(y);
        }

        private static FP Pow2(FP x)
        {
            if (x._serializedValue == 0) return FP.One;
            if (x > FP.Log2Max) return FP.MaxValue;
            if (x < FP.Log2Min) return FP.Zero;
            FP intPart = Floor(x);
            int shift = (int)intPart.AsLong();
            FP frac = x - intPart;
            FP t = frac * FP.Ln2;
            FP res = FP.One;
            FP term = FP.One;
            for (int i = 1; i <= 7; i++)
            {
                term = term * t / (FP)i;
                res += term;
            }
            return shift >= 0 ? new FP(res._serializedValue << shift) : new FP(res._serializedValue >> -shift);
        }

        public static FP SmoothDamp(FP current, FP target, ref FP currentVelocity, FP smoothTime, FP maxSpeed, FP deltaTime)
        {
            smoothTime = Max((FP)0.0001f, smoothTime);
            FP omega = (FP)2 / smoothTime;
            FP x = omega * deltaTime;
            FP exp = FP.One / (FP.One + x + (FP)0.48f * x * x + (FP)0.235f * x * x * x);
            FP change = Clamp(current - target, -maxSpeed * smoothTime, maxSpeed * smoothTime);
            FP origTarget = target;
            target = current - change;
            FP temp = (currentVelocity + omega * change) * deltaTime;
            currentVelocity = (currentVelocity - omega * temp) * exp;
            FP output = target + (change + temp) * exp;
            if ((origTarget - current > FP.Zero) == (output > origTarget))
            {
                output = origTarget;
                currentVelocity = (output - origTarget) / deltaTime;
            }
            return output;
        }
    }

    [Serializable]
    public struct TSVector : IEquatable<TSVector>
    {
        public FP x, y, z;
        public static readonly TSVector zero = new(FP.Zero, FP.Zero, FP.Zero);
        public static readonly TSVector one = new(FP.One, FP.One, FP.One);
        public static readonly TSVector up = new(FP.Zero, FP.One, FP.Zero);
        public static readonly TSVector down = new(FP.Zero, -FP.One, FP.Zero);
        public static readonly TSVector left = new(-FP.One, FP.Zero, FP.Zero);
        public static readonly TSVector right = new(FP.One, FP.Zero, FP.Zero);
        public static readonly TSVector forward = new(FP.Zero, FP.Zero, FP.One);
        public static readonly TSVector back = new(FP.Zero, FP.Zero, -FP.One);

        public TSVector(FP x, FP y, FP z) { this.x = x; this.y = y; this.z = z; }
        public TSVector(int x, int y, int z) { this.x = (FP)x; this.y = (FP)y; this.z = (FP)z; }

        public FP sqrMagnitude => x * x + y * y + z * z;
        public FP magnitude => FP.Sqrt(sqrMagnitude);
        public TSVector normalized { get { var c = this; c.Normalize(); return c; } }

        public void Normalize()
        {
            FP num = x * x + y * y + z * z;
            if (num != FP.Zero)
            {
                FP inv = FP.One / FP.Sqrt(num);
                x *= inv; y *= inv; z *= inv;
            }
        }

        public static FP Dot(TSVector a, TSVector b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static TSVector Cross(TSVector a, TSVector b) => new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public static FP Distance(TSVector a, TSVector b) => (a - b).magnitude;
        public static TSVector Lerp(TSVector a, TSVector b, FP t) => a + (b - a) * t; // unclamped

        public static TSVector operator +(TSVector a, TSVector b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
        public static TSVector operator -(TSVector a, TSVector b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
        public static TSVector operator -(TSVector a) => new(-a.x, -a.y, -a.z);
        public static TSVector operator *(FP d, TSVector a) => new(a.x * d, a.y * d, a.z * d);
        public static TSVector operator *(TSVector a, FP d) => new(a.x * d, a.y * d, a.z * d);
        public static TSVector operator /(TSVector a, FP d) => new(a.x / d, a.y / d, a.z / d);
        public static bool operator ==(TSVector a, TSVector b) => a.x == b.x && a.y == b.y && a.z == b.z;
        public static bool operator !=(TSVector a, TSVector b) => !(a == b);

        public bool Equals(TSVector other) => this == other;
        public override bool Equals(object obj) => obj is TSVector v && Equals(v);
        public override int GetHashCode() => HashCode.Combine(x, y, z);
        public override string ToString() => $"({x}, {y}, {z})";
    }

    [Serializable]
    public struct TSVector2 : IEquatable<TSVector2>
    {
        public FP x, y;

        public static TSVector2 zero => new(FP.Zero, FP.Zero);
        public static TSVector2 one => new(FP.One, FP.One);
        public static TSVector2 right => new(FP.One, FP.Zero);
        public static TSVector2 left => new(-FP.One, FP.Zero);
        public static TSVector2 up => new(FP.Zero, FP.One);
        public static TSVector2 down => new(FP.Zero, -FP.One);

        public TSVector2(FP x, FP y) { this.x = x; this.y = y; }
        public void Set(FP x, FP y) { this.x = x; this.y = y; }

        public FP LengthSquared() => x * x + y * y;
        public FP magnitude => FP.Sqrt(LengthSquared());
        public TSVector2 normalized { get { var c = this; c.Normalize(); return c; } }

        public void Normalize()
        {
            FP num = LengthSquared();
            if (num != FP.Zero)
            {
                FP inv = FP.One / FP.Sqrt(num);
                x *= inv; y *= inv;
            }
        }

        public static TSVector2 Normalize(TSVector2 v) { v.Normalize(); return v; }
        public static FP Dot(TSVector2 a, TSVector2 b) => a.x * b.x + a.y * b.y;
        public static FP DistanceSquared(FP x1, FP y1, FP x2, FP y2) { FP dx = x1 - x2; FP dy = y1 - y2; return dx * dx + dy * dy; }
        public static FP DistanceSquared(TSVector2 a, TSVector2 b) => DistanceSquared(a.x, a.y, b.x, b.y);
        public static FP Distance(TSVector2 a, TSVector2 b) => FP.Sqrt(DistanceSquared(a, b));
        public static TSVector2 Lerp(TSVector2 a, TSVector2 b, FP t)
        {
            t = TSMath.Clamp01(t);
            return new TSVector2(TSMath.Lerp(a.x, b.x, t), TSMath.Lerp(a.y, b.y, t));
        }
        public static TSVector2 ClampMagnitude(TSVector2 v, FP maxLen)
            => v.LengthSquared() > maxLen * maxLen ? v.normalized * maxLen : v;
        public static TSVector2 Min(TSVector2 a, TSVector2 b) => new(TSMath.Min(a.x, b.x), TSMath.Min(a.y, b.y));
        public static TSVector2 Max(TSVector2 a, TSVector2 b) => new(TSMath.Max(a.x, b.x), TSMath.Max(a.y, b.y));
        public static TSVector2 Reflect(TSVector2 dir, TSVector2 n) => dir - (FP)2 * Dot(dir, n) * n;
        public static TSVector2 Rotate(TSVector2 v, FP angleDegrees)
        {
            FP angleRad = angleDegrees * FP.Deg2Rad;
            FP c = FP.Cos(angleRad);
            FP s = FP.Sin(angleRad);
            return new TSVector2(v.x * c - v.y * s, v.x * s + v.y * c);
        }
        public FP GetAngle() => FP.Atan2(-x, y) * FP.Rad2Deg;
        public static FP Angle(TSVector2 from, TSVector2 to)
            => TSMath.Acos(TSMath.Clamp(Dot(from.normalized, to.normalized), -FP.One, FP.One)) * FP.Rad2Deg;
        public static FP SignedAngle(TSVector2 from, TSVector2 to)
        {
            FP ang = Angle(from, to);
            FP cross = from.x * to.y - from.y * to.x;
            return cross < FP.Zero ? -ang : ang;
        }
        public TSVector ToTSVector() => new(x, y, FP.Zero);

        public static TSVector2 operator +(TSVector2 a, TSVector2 b) => new(a.x + b.x, a.y + b.y);
        public static TSVector2 operator -(TSVector2 a, TSVector2 b) => new(a.x - b.x, a.y - b.y);
        public static TSVector2 operator -(TSVector2 a) => new(-a.x, -a.y);
        public static TSVector2 operator *(FP d, TSVector2 a) => new(a.x * d, a.y * d);
        public static TSVector2 operator *(TSVector2 a, FP d) => new(a.x * d, a.y * d);
        public static TSVector2 operator /(TSVector2 a, FP d) => new(a.x / d, a.y / d);
        public static bool operator ==(TSVector2 a, TSVector2 b) => a.x == b.x && a.y == b.y;
        public static bool operator !=(TSVector2 a, TSVector2 b) => !(a == b);

        public bool Equals(TSVector2 other) => this == other;
        public override bool Equals(object obj) => obj is TSVector2 v && Equals(v);
        public override int GetHashCode() => HashCode.Combine(x, y);
        public override string ToString() => $"({x}, {y})";
    }

    [Serializable]
    public struct TSQuaternion : IEquatable<TSQuaternion>
    {
        public FP x, y, z, w;
        public static readonly TSQuaternion identity = new(FP.Zero, FP.Zero, FP.Zero, FP.One);

        public TSQuaternion(FP x, FP y, FP z, FP w) { this.x = x; this.y = y; this.z = z; this.w = w; }

        public static FP Dot(TSQuaternion a, TSQuaternion b) => a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;

        public static TSQuaternion Inverse(TSQuaternion q)
        {
            FP inv = FP.One / (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            return new TSQuaternion(-q.x * inv, -q.y * inv, -q.z * inv, q.w * inv);
        }

        public static TSQuaternion AngleAxis(FP angleDeg, TSVector axis)
        {
            axis.Normalize();
            FP half = angleDeg * FP.Deg2Rad * FP.Half;
            FP s = FP.Sin(half);
            return new TSQuaternion(axis.x * s, axis.y * s, axis.z * s, FP.Cos(half));
        }

        public static TSQuaternion LookRotation(TSVector forward) => LookRotation(forward, TSVector.up);

        public static TSQuaternion LookRotation(TSVector forward, TSVector upwards)
        {
            TSVector z = forward.normalized;
            if (z.sqrMagnitude == FP.Zero) return identity;
            TSVector x = TSVector.Cross(upwards, z).normalized;
            if (x.sqrMagnitude == FP.Zero) return identity;
            TSVector y = TSVector.Cross(z, x);

            FP m11 = x.x, m12 = x.y, m13 = x.z;
            FP m21 = y.x, m22 = y.y, m23 = y.z;
            FP m31 = z.x, m32 = z.y, m33 = z.z;
            FP trace = m11 + m22 + m33;
            TSQuaternion q = default;
            if (trace > FP.Zero)
            {
                FP s = FP.Sqrt(trace + FP.One);
                q.w = s * FP.Half;
                FP inv = FP.Half / s;
                q.x = (m23 - m32) * inv;
                q.y = (m31 - m13) * inv;
                q.z = (m12 - m21) * inv;
                return q;
            }
            if (m11 >= m22 && m11 >= m33)
            {
                FP s = FP.Sqrt(FP.One + m11 - m22 - m33);
                FP inv = FP.Half / s;
                q.x = s * FP.Half;
                q.y = (m12 + m21) * inv;
                q.z = (m13 + m31) * inv;
                q.w = (m23 - m32) * inv;
                return q;
            }
            if (m22 > m33)
            {
                FP s = FP.Sqrt(FP.One + m22 - m11 - m33);
                FP inv = FP.Half / s;
                q.x = (m21 + m12) * inv;
                q.y = s * FP.Half;
                q.z = (m32 + m23) * inv;
                q.w = (m31 - m13) * inv;
                return q;
            }
            FP s2 = FP.Sqrt(FP.One + m33 - m11 - m22);
            FP inv2 = FP.Half / s2;
            q.x = (m31 + m13) * inv2;
            q.y = (m32 + m23) * inv2;
            q.z = s2 * FP.Half;
            q.w = (m12 - m21) * inv2;
            return q;
        }

        public static TSQuaternion SlerpUnclamped(TSQuaternion a, TSQuaternion b, FP t)
        {
            FP cos = Dot(a, b);
            if (cos < FP.Zero) { b = new TSQuaternion(-b.x, -b.y, -b.z, -b.w); cos = -cos; }
            FP k0, k1;
            if (cos > (FP)0.9995f) { k0 = FP.One - t; k1 = t; }
            else
            {
                FP sin = FP.Sqrt(FP.One - cos * cos);
                FP angle = FP.Atan2(sin, cos);
                k0 = FP.Sin((FP.One - t) * angle) / sin;
                k1 = FP.Sin(t * angle) / sin;
            }
            return new TSQuaternion(a.x * k0 + b.x * k1, a.y * k0 + b.y * k1, a.z * k0 + b.z * k1, a.w * k0 + b.w * k1);
        }

        public static TSQuaternion RotateTowards(TSQuaternion from, TSQuaternion to, FP maxDegreesDelta)
        {
            FP dot = TSMath.Min(FP.Abs(Dot(from, to)), FP.One);
            FP angle = TSMath.Acos(dot) * (FP)2 * FP.Rad2Deg;
            if (angle == FP.Zero) return to;
            return SlerpUnclamped(from, to, TSMath.Min(FP.One, maxDegreesDelta / angle));
        }

        public TSVector eulerAngles
        {
            get
            {
                FP m00 = FP.One - (FP)2 * (y * y + z * z);
                FP m01 = (FP)2 * (x * y - w * z);
                FP m02 = TSMath.Clamp(-(FP)2 * (x * z + w * y), -FP.One, FP.One);
                FP m12 = (FP)2 * (y * z - w * x);
                FP m22 = FP.One - (FP)2 * (x * x + y * y);
                return new TSVector(
                    -(FP.Atan2(m12, m22) * FP.Rad2Deg),
                    -(TSMath.Asin(m02) * FP.Rad2Deg),
                    -(FP.Atan2(m01, m00) * FP.Rad2Deg));
            }
        }

        public static TSVector operator *(TSQuaternion q, TSVector v)
        {
            FP x2 = q.x * (FP)2, y2 = q.y * (FP)2, z2 = q.z * (FP)2;
            FP xx = q.x * x2, yy = q.y * y2, zz = q.z * z2;
            FP xy = q.x * y2, xz = q.x * z2, yz = q.y * z2;
            FP wx = q.w * x2, wy = q.w * y2, wz = q.w * z2;
            return new TSVector(
                (FP.One - (yy + zz)) * v.x + (xy - wz) * v.y + (xz + wy) * v.z,
                (xy + wz) * v.x + (FP.One - (xx + zz)) * v.y + (yz - wx) * v.z,
                (xz - wy) * v.x + (yz + wx) * v.y + (FP.One - (xx + yy)) * v.z);
        }

        public bool Equals(TSQuaternion other) => x == other.x && y == other.y && z == other.z && w == other.w;
        public override bool Equals(object obj) => obj is TSQuaternion q && Equals(q);
        public override int GetHashCode() => HashCode.Combine(x, y, z, w);
    }

    public struct TSRect : IEquatable<TSRect>
    {
        private FP m_XMin, m_YMin, m_Width, m_Height;
        public TSRect(FP x, FP y, FP width, FP height) { m_XMin = x; m_YMin = y; m_Width = width; m_Height = height; }
        public TSRect(TSVector2 position, TSVector2 size) : this(position.x, position.y, size.x, size.y) { }
        public FP width => m_Width;
        public FP height => m_Height;
        public bool Contains(TSVector2 point)
            => point.x >= m_XMin && point.x < m_XMin + m_Width && point.y >= m_YMin && point.y < m_YMin + m_Height;
        public bool Equals(TSRect other) => m_XMin == other.m_XMin && m_YMin == other.m_YMin && m_Width == other.m_Width && m_Height == other.m_Height;
        public override bool Equals(object obj) => obj is TSRect r && Equals(r);
        public override int GetHashCode() => HashCode.Combine(m_XMin, m_YMin, m_Width, m_Height);
    }

    [Serializable]
    public struct TSKeyframe
    {
        [SerializeField] private FP m_Time;
        [SerializeField] private FP m_Value;
        [SerializeField] private FP m_InTangent;
        [SerializeField] private FP m_OutTangent;

        public TSKeyframe(FP time, FP value, FP inTangent, FP outTangent)
        {
            m_Time = time;
            m_Value = value;
            m_InTangent = inTangent;
            m_OutTangent = outTangent;
        }
        public FP time => m_Time;
        public FP value => m_Value;
        public FP inTangent => m_InTangent;
        public FP outTangent => m_OutTangent;
    }

    [Serializable]
    public sealed class TSAnimationCurve
    {
        [SerializeField] private List<TSKeyframe> m_keys = new();
        [SerializeField] private WrapMode m_preWrapMode = WrapMode.ClampForever;
        [SerializeField] private WrapMode m_postWrapMode = WrapMode.ClampForever;

        public static TSAnimationCurve Linear(FP tStart, FP vStart, FP tEnd, FP vEnd)
        {
            FP slope = (vEnd - vStart) / (tEnd - tStart);
            return new TSAnimationCurve
            {
                m_keys = new List<TSKeyframe>
                {
                    new(tStart, vStart, FP.Zero, slope),
                    new(tEnd, vEnd, slope, FP.Zero)
                },
                m_preWrapMode = WrapMode.ClampForever,
                m_postWrapMode = WrapMode.ClampForever
            };
        }

        public FP Evaluate(FP time)
        {
            if (m_keys == null || m_keys.Count == 0) return FP.Zero;
            if (m_keys.Count == 1) return m_keys[0].value;
            FP t0 = m_keys[0].time;
            FP tN = m_keys[m_keys.Count - 1].time;
            if (time < t0)
            {
                if (m_preWrapMode == WrapMode.Loop) time = t0 + TSMath.Repeat(time - t0, tN - t0);
                else return m_keys[0].value;
            }
            else if (time > tN)
            {
                if (m_postWrapMode == WrapMode.Loop) time = t0 + TSMath.Repeat(time - t0, tN - t0);
                else return m_keys[m_keys.Count - 1].value;
            }
            for (int i = 0; i < m_keys.Count - 1; i++)
            {
                var k0 = m_keys[i];
                var k1 = m_keys[i + 1];
                if (time >= k0.time && time <= k1.time)
                {
                    if (FP.IsInfinity(k0.outTangent) || FP.IsInfinity(k1.inTangent)) return k0.value;
                    FP dt = k1.time - k0.time;
                    if (dt == FP.Zero) return k0.value;
                    FP t = (time - k0.time) / dt;
                    FP t2 = t * t;
                    FP t3 = t2 * t;
                    return ((FP)2 * t3 - (FP)3 * t2 + FP.One) * k0.value
                         + (t3 - (FP)2 * t2 + t) * k0.outTangent * dt
                         + (-(FP)2 * t3 + (FP)3 * t2) * k1.value
                         + (t3 - t2) * k1.inTangent * dt;
                }
            }
            return m_keys[m_keys.Count - 1].value;
        }
    }

    public static class TSBezierCurve2D
    {
        public static TSVector2 CalcPoint(TSVector2 p0, TSVector2 p1, TSVector2 p2, TSVector2 p3, FP t)
        {
            FP u = FP.One - t;
            FP uu = u * u;
            FP tt = t * t;
            return (uu * u) * p0 + ((FP)3 * uu * t) * p1 + ((FP)3 * u * tt) * p2 + (tt * t) * p3;
        }
    }

    public sealed class TSFPRangeAttribute : PropertyAttribute
    {
        public float min;
        public float max;
        public TSFPRangeAttribute(float min, float max) { this.min = min; this.max = max; }
    }

    public static class TSFloatEase
    {
        public enum EaseType
        {
            Linear = 0, EaseInQuad = 1, EaseOutQuad = 2, EaseInOutQuad = 3,
            EaseInCubic = 4, EaseOutCubic = 5, EaseInOutCubic = 6,
            EaseInQuart = 7, EaseOutQuart = 8, EaseInOutQuart = 9,
            EaseInQuint = 10, EaseOutQuint = 11, EaseInOutQuint = 12,
            EaseInSine = 13, EaseOutSine = 14, EaseInOutSine = 15,
            EaseInExpo = 16, EaseOutExpo = 17, EaseInOutExpo = 18,
            EaseInCirc = 19, EaseOutCirc = 20, EaseInOutCirc = 21,
            EaseInBounce = 22, EaseOutBounce = 23, EaseInOutBounce = 24,
            EaseInBack = 25, EaseOutBack = 26, EaseInOutBack = 27,
            EaseInElastic = 28, EaseOutElastic = 29, EaseInOutElastic = 30,
            Spring = 31, Punch = 32, Clerp = 33
        }

        public static FP Easing(EaseType type, FP start, FP end, FP t)
        {
            FP d = end - start;
            switch (type)
            {
                case EaseType.EaseInQuad: return d * t * t + start;
                case EaseType.EaseOutQuad: return -d * t * (t - (FP)2) + start;
                case EaseType.EaseInOutQuad:
                    t /= FP.Half;
                    if (t < FP.One) return d * FP.Half * t * t + start;
                    t -= FP.One;
                    return -d * FP.Half * (t * (t - (FP)2) - FP.One) + start;
                case EaseType.EaseInCubic: return d * t * t * t + start;
                case EaseType.EaseOutCubic: t -= FP.One; return d * (t * t * t + FP.One) + start;
                case EaseType.EaseInOutCubic:
                    t /= FP.Half;
                    if (t < FP.One) return d * FP.Half * t * t * t + start;
                    t -= (FP)2;
                    return d * FP.Half * (t * t * t + (FP)2) + start;
                case EaseType.EaseInSine: return -d * FP.Cos(t * FP.PiOver2) + d + start;
                case EaseType.EaseOutSine: return d * FP.Sin(t * FP.PiOver2) + start;
                case EaseType.EaseInOutSine: return -d * FP.Half * (FP.Cos(FP.Pi * t) - FP.One) + start;
                case EaseType.Linear:
                case EaseType.Punch:
                default:
                    return TSMath.Lerp(start, end, t);
            }
        }
    }
}

public static class TrueSyncExtensions
{
    public static Vector3 ToVector(this TrueSync.TSVector v) => new(v.x.AsFloat(), v.y.AsFloat(), v.z.AsFloat());
    public static Vector2 ToVector2(this TrueSync.TSVector2 v) => new(v.x.AsFloat(), v.y.AsFloat());
    public static Quaternion ToQuaternion(this TrueSync.TSQuaternion q) => new(q.x.AsFloat(), q.y.AsFloat(), q.z.AsFloat(), q.w.AsFloat());
    public static TrueSync.TSVector ToTSVector(this Vector3 v) => new(v.x, v.y, v.z);
    public static TrueSync.TSVector2 ToTSVector2(this Vector2 v) => new(v.x, v.y);
    public static TrueSync.TSQuaternion ToTSQuaternion(this Quaternion q) => new(q.x, q.y, q.z, q.w);

    public static TrueSync.TSVector2 RotateTowards(this TrueSync.TSVector2 from, TrueSync.TSVector2 to, TrueSync.FP maxDegreesDelta)
    {
        TrueSync.FP ang = TrueSync.TSVector2.SignedAngle(from, to);
        TrueSync.FP clamped = TrueSync.TSMath.Clamp(ang, -maxDegreesDelta, maxDegreesDelta);
        return TrueSync.TSVector2.Rotate(from, clamped);
    }

    public static TrueSync.TSVector2 RandomPointInsideFan(TrueSync.TSVector2 center, TrueSync.FP innerRadius, TrueSync.FP outerRadius, TrueSync.FP angleBase, TrueSync.FP angleRange)
    {
        TrueSync.FP r = TrueSync.FP.Sqrt(TrueSync.TSRandom.Range(innerRadius * innerRadius, outerRadius * outerRadius));
        TrueSync.FP half = angleRange * TrueSync.FP.Half;
        TrueSync.FP a = (angleBase + TrueSync.TSRandom.Range(-half, half)) * TrueSync.FP.Deg2Rad;
        return center + new TrueSync.TSVector2(TrueSync.FP.Cos(a) * r, TrueSync.FP.Sin(a) * r);
    }

    public static TrueSync.TSVector2 RandomPointInsideRing(TrueSync.TSVector2 center, TrueSync.FP innerRadius, TrueSync.FP outerRadius)
        => RandomPointInsideFan(center, innerRadius, outerRadius, TrueSync.FP.Zero, (TrueSync.FP)360);

    public static TrueSync.TSVector2 RandomPointInsideRectangle(TrueSync.TSVector2 center, TrueSync.FP width, TrueSync.FP length, TrueSync.FP angle)
    {
        TrueSync.FP dx = TrueSync.TSRandom.Range(-width * TrueSync.FP.Half, width * TrueSync.FP.Half);
        TrueSync.FP dy = TrueSync.TSRandom.Range(-length * TrueSync.FP.Half, length * TrueSync.FP.Half);
        return center + TrueSync.TSVector2.Rotate(new TrueSync.TSVector2(dx, dy), angle);
    }
}
