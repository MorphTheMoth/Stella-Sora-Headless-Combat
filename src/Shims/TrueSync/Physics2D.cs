using System;
using System.Collections.Generic;

namespace TrueSync.Physics2D
{
    public static class Settings
    {
        public static readonly FP MaxFP = FP.MaxValue;
        public static readonly FP Epsilon = new FP(512L); // ~1.1920929e-7f
        public static readonly FP EpsilonSqr = Epsilon * Epsilon;
        public static readonly FP Pi = FP.Pi;
        public const int MaxPolygonVertices = 64;
        public const int MaxGJKIterations = 20;
        public static readonly FP LinearSlop = (FP)0.005f;
        public static readonly FP PolygonRadius = (FP)2f * LinearSlop;
        public static readonly FP AABBExtension = (FP)0.1f;
        public static readonly FP AABBMultiplier = (FP)2;
    }

    public struct Rot
    {
        public FP s, c;
        public Rot(FP angle) { s = FP.Sin(angle); c = FP.Cos(angle); }
        public FP GetAngle() => FP.Atan2(s, c);
    }

    public struct Transform
    {
        public TSVector2 p;
        public Rot q;
        public Transform(ref TSVector2 position, ref Rot rotation) { p = position; q = rotation; }
        public void SetIdentity() { p = TSVector2.zero; q.s = FP.Zero; q.c = FP.One; }
        public void Set(TSVector2 position, FP angle) { p = position; q.s = FP.Sin(angle); q.c = FP.Cos(angle); }
    }

    public static class MathUtils
    {
        public static int Clamp(int a, int low, int high) => Math.Max(low, Math.Min(a, high));
        public static TSVector2 Mul(ref Transform T, TSVector2 v)
            => new(T.q.c * v.x - T.q.s * v.y + T.p.x, T.q.s * v.x + T.q.c * v.y + T.p.y);
        public static TSVector2 Mul(ref Transform T, ref TSVector2 v)
            => new(T.q.c * v.x - T.q.s * v.y + T.p.x, T.q.s * v.x + T.q.c * v.y + T.p.y);
        public static TSVector2 MulT(ref Transform T, ref TSVector2 v)
        {
            FP px = v.x - T.p.x;
            FP py = v.y - T.p.y;
            return new TSVector2(T.q.c * px + T.q.s * py, -T.q.s * px + T.q.c * py);
        }
        public static TSVector2 Mul(Rot q, TSVector2 v) => new(q.c * v.x - q.s * v.y, q.s * v.x + q.c * v.y);
        public static TSVector2 MulT(Rot q, TSVector2 v) => new(q.c * v.x + q.s * v.y, -q.s * v.x + q.c * v.y);
        public static FP Cross(TSVector2 a, TSVector2 b) => a.x * b.y - a.y * b.x;
        public static TSVector2 Cross(TSVector2 a, FP s) => new(s * a.y, -s * a.x);
        public static TSVector2 Cross(FP s, TSVector2 a) => new(-s * a.y, s * a.x);
    }

    public struct RayCastInput
    {
        public FP MaxFraction;
        public TSVector2 Point1;
        public TSVector2 Point2;
    }

    public struct RayCastOutput
    {
        public FP Fraction;
        public TSVector2 Normal;
    }

    public struct AABB
    {
        public TSVector2 LowerBound;
        public TSVector2 UpperBound;

        public AABB(TSVector2 min, TSVector2 max) { LowerBound = min; UpperBound = max; }
        public AABB(TSVector2 center, FP width, FP height)
        {
            TSVector2 half = new(width * FP.Half, height * FP.Half);
            LowerBound = center - half;
            UpperBound = center + half;
        }

        public FP Width => UpperBound.x - LowerBound.x;
        public FP Height => UpperBound.y - LowerBound.y;
        public TSVector2 Center => (LowerBound + UpperBound) * FP.Half;

        public bool Contains(ref TSVector2 p)
            => LowerBound.x <= p.x && p.x <= UpperBound.x && LowerBound.y <= p.y && p.y <= UpperBound.y;

        public bool Contains(ref AABB aabb)
            => LowerBound.x <= aabb.LowerBound.x && LowerBound.y <= aabb.LowerBound.y
            && aabb.UpperBound.x <= UpperBound.x && aabb.UpperBound.y <= UpperBound.y;

        public static bool TestOverlap(ref AABB a, ref AABB b)
            => !(b.LowerBound.x - a.UpperBound.x > FP.Zero || b.LowerBound.y - a.UpperBound.y > FP.Zero
              || a.LowerBound.x - b.UpperBound.x > FP.Zero || a.LowerBound.y - b.UpperBound.y > FP.Zero);

        public bool RayCast(out RayCastOutput output, ref RayCastInput input, bool doInteriorCheck = true)
        {
            output = default;
            FP tmin = -Settings.MaxFP;
            FP tmax = Settings.MaxFP;
            TSVector2 p = input.Point1;
            TSVector2 d = input.Point2 - input.Point1;
            TSVector2 absD = new(FP.Abs(d.x), FP.Abs(d.y));
            TSVector2 normal = TSVector2.zero;

            for (int i = 0; i < 2; i++)
            {
                FP pi = i == 0 ? p.x : p.y;
                FP di = i == 0 ? d.x : d.y;
                FP absDi = i == 0 ? absD.x : absD.y;
                FP lo = i == 0 ? LowerBound.x : LowerBound.y;
                FP hi = i == 0 ? UpperBound.x : UpperBound.y;
                if (absDi < Settings.Epsilon)
                {
                    if (pi < lo || hi < pi) return false;
                }
                else
                {
                    FP invD = FP.One / di;
                    FP t1 = (lo - pi) * invD;
                    FP t2 = (hi - pi) * invD;
                    FP s = -FP.One;
                    if (t1 > t2) { (t1, t2) = (t2, t1); s = FP.One; }
                    if (t1 > tmin)
                    {
                        normal = i == 0 ? new TSVector2(s, FP.Zero) : new TSVector2(FP.Zero, s);
                        tmin = t1;
                    }
                    tmax = TSMath.Min(tmax, t2);
                    if (tmin > tmax) return false;
                }
            }
            if (tmin < FP.Zero || input.MaxFraction < tmin) return false;
            if (doInteriorCheck && tmin == FP.Zero) return false;
            output.Fraction = tmin;
            output.Normal = normal;
            return true;
        }

        public bool FastRayCast(ref TSVector2 p1, ref TSVector2 p2)
        {
            TSVector2 c = Center;
            TSVector2 e = UpperBound - c;
            TSVector2 d = (p2 - p1) * FP.Half;
            TSVector2 m = (p1 + p2) * FP.Half - c;
            FP adx = FP.Abs(d.x), ady = FP.Abs(d.y);
            if (FP.Abs(m.x) > e.x + adx) return false;
            if (FP.Abs(m.y) > e.y + ady) return false;
            if (FP.Abs(m.x * d.y - m.y * d.x) > e.x * ady + e.y * adx) return false;
            return true;
        }
    }

    public enum ShapeType { Unknown = -1, Circle = 0, Edge = 1, Polygon = 2, Chain = 3, TypeCount = 4 }

    public struct MassData { public FP Area; public TSVector2 Centroid; public FP Inertia; public FP Mass; }

    public class Vertices : List<TSVector2>
    {
        public Vertices() { }
        public Vertices(IEnumerable<TSVector2> verts) : base(verts) { }
        public FP GetSignedArea()
        {
            if (Count < 3) return FP.Zero;
            FP area = FP.Zero;
            for (int i = 0; i < Count; i++)
            {
                int j = (i + 1) % Count;
                area += this[i].x * this[j].y - this[i].y * this[j].x;
            }
            return area * FP.Half;
        }
        public bool IsCounterClockWise() => Count < 3 || GetSignedArea() > FP.Zero;
        public void ForceCounterClockWise() { if (!IsCounterClockWise()) Reverse(); }
        public void Translate(ref TSVector2 v) { for (int i = 0; i < Count; i++) this[i] += v; }
        public void Rotate(FP angle) { for (int i = 0; i < Count; i++) this[i] = TSVector2.Rotate(this[i], angle * FP.Rad2Deg); }
    }

    public static class PolygonTools
    {
        public static Vertices CreateRectangle(FP hx, FP hy, TSVector2 center, FP angle)
        {
            var v = new Vertices
            {
                new TSVector2(-hx, -hy),
                new TSVector2(hx, -hy),
                new TSVector2(hx, hy),
                new TSVector2(-hx, hy)
            };
            FP c = FP.Cos(angle), s = FP.Sin(angle);
            for (int i = 0; i < 4; i++)
            {
                FP vx = v[i].x, vy = v[i].y;
                v[i] = new TSVector2(c * vx - s * vy + center.x, s * vx + c * vy + center.y);
            }
            return v;
        }
    }

    public abstract class Shape
    {
        internal FP _density;
        internal FP _radius;
        internal FP _2radius;
        public MassData MassData;
        public ShapeType ShapeType { get; protected set; } = ShapeType.Unknown;

        public FP Radius
        {
            get => _radius;
            set { _radius = value; _2radius = value * value; ComputeProperties(); }
        }

        public abstract void ComputeAABB(out AABB aabb, ref Transform transform, int childIndex);
        public abstract bool TestPoint(ref Transform transform, ref TSVector2 point);
        public abstract bool RayCast(out RayCastOutput output, ref RayCastInput input, ref Transform transform, int childIndex);
        public abstract Shape Clone();
        protected abstract void ComputeProperties();
    }

    public class CircleShape : Shape
    {
        internal TSVector2 _position;

        public CircleShape(FP radius, FP density)
        {
            ShapeType = ShapeType.Circle;
            _radius = radius;
            _2radius = radius * radius;
            _density = density;
            ComputeProperties();
        }

        public TSVector2 Position
        {
            get => _position;
            set { _position = value; ComputeProperties(); }
        }

        public override void ComputeAABB(out AABB aabb, ref Transform transform, int childIndex)
        {
            TSVector2 p = transform.p + MathUtils.Mul(transform.q, _position);
            aabb = new AABB(new TSVector2(p.x - _radius, p.y - _radius), new TSVector2(p.x + _radius, p.y + _radius));
        }

        public override bool TestPoint(ref Transform transform, ref TSVector2 point)
        {
            TSVector2 d = point - (transform.p + MathUtils.Mul(transform.q, _position));
            return TSVector2.Dot(d, d) <= _2radius;
        }

        public override bool RayCast(out RayCastOutput output, ref RayCastInput input, ref Transform transform, int childIndex)
        {
            output = default;
            TSVector2 position = transform.p + MathUtils.Mul(transform.q, _position);
            TSVector2 s = input.Point1 - position;
            FP b = TSVector2.Dot(s, s) - _2radius;
            TSVector2 r = input.Point2 - input.Point1;
            FP c = TSVector2.Dot(s, r);
            FP rr = TSVector2.Dot(r, r);
            FP sigma = c * c - rr * b;
            if (sigma < FP.Zero || rr < Settings.Epsilon) return false;
            FP a = -(c + FP.Sqrt(sigma));
            if (FP.Zero <= a && a <= input.MaxFraction * rr)
            {
                a /= rr;
                output.Fraction = a;
                output.Normal = (s + a * r).normalized;
                return true;
            }
            return false;
        }

        public override Shape Clone() => new CircleShape(_radius, _density) { _position = _position, MassData = MassData };

        protected override void ComputeProperties()
        {
            MassData.Centroid = _position;
            MassData.Area = Settings.Pi * _2radius;
            MassData.Mass = _density * MassData.Area;
            MassData.Inertia = MassData.Mass * (FP.Half * _2radius + TSVector2.Dot(_position, _position));
        }
    }

    public class EdgeShape : Shape
    {
        internal TSVector2 _vertex1, _vertex2;
        public bool HasVertex0, HasVertex3;
        public TSVector2 Vertex0, Vertex3;

        public EdgeShape() { ShapeType = ShapeType.Edge; _radius = Settings.PolygonRadius; }

        public void Set(TSVector2 v1, TSVector2 v2)
        {
            _vertex1 = v1; _vertex2 = v2;
            HasVertex0 = HasVertex3 = false;
        }

        public override void ComputeAABB(out AABB aabb, ref Transform transform, int childIndex)
        {
            TSVector2 v1 = MathUtils.Mul(ref transform, ref _vertex1);
            TSVector2 v2 = MathUtils.Mul(ref transform, ref _vertex2);
            TSVector2 r = new(_radius, _radius);
            aabb = new AABB(TSVector2.Min(v1, v2) - r, TSVector2.Max(v1, v2) + r);
        }

        public override bool TestPoint(ref Transform transform, ref TSVector2 point) => false;

        public override bool RayCast(out RayCastOutput output, ref RayCastInput input, ref Transform transform, int childIndex)
        {
            output = default;
            TSVector2 p1 = MathUtils.MulT(ref transform, ref input.Point1);
            TSVector2 p2 = MathUtils.MulT(ref transform, ref input.Point2);
            TSVector2 d = p2 - p1;
            TSVector2 e = _vertex2 - _vertex1;
            TSVector2 normal = new(e.y, -e.x);
            normal.Normalize();
            FP numerator = TSVector2.Dot(normal, _vertex1 - p1);
            FP denominator = TSVector2.Dot(normal, d);
            if (denominator == FP.Zero) return false;
            FP t = numerator / denominator;
            if (t < FP.Zero || input.MaxFraction < t) return false;
            TSVector2 q = p1 + t * d;
            FP rr = TSVector2.Dot(e, e);
            if (rr == FP.Zero) return false;
            FP s = TSVector2.Dot(q - _vertex1, e) / rr;
            if (s < FP.Zero || FP.One < s) return false;
            output.Fraction = t;
            output.Normal = numerator > FP.Zero ? -normal : normal;
            return true;
        }

        public override Shape Clone() => new EdgeShape { _vertex1 = _vertex1, _vertex2 = _vertex2, _radius = _radius };
        protected override void ComputeProperties() { MassData = default; }
    }

    public class PolygonShape : Shape
    {
        internal Vertices _vertices = new();
        internal Vertices _normals = new();

        public PolygonShape(FP density)
        {
            ShapeType = ShapeType.Polygon;
            _radius = Settings.PolygonRadius;
            _density = density;
        }

        public PolygonShape(Vertices vertices, FP density) : this(density)
        {
            Vertices = vertices;
        }

        public Vertices Vertices
        {
            get => _vertices;
            set
            {
                _vertices = new Vertices(value);
                _vertices.ForceCounterClockWise();
                _normals = new Vertices();
                for (int i = 0; i < _vertices.Count; i++)
                {
                    int j = (i + 1) % _vertices.Count;
                    TSVector2 edge = _vertices[j] - _vertices[i];
                    TSVector2 n = MathUtils.Cross(edge, FP.One);
                    n.Normalize();
                    _normals.Add(n);
                }
                ComputeProperties();
            }
        }

        public override void ComputeAABB(out AABB aabb, ref Transform transform, int childIndex)
        {
            TSVector2 lo = MathUtils.Mul(ref transform, _vertices[0]);
            TSVector2 hi = lo;
            for (int i = 1; i < _vertices.Count; i++)
            {
                TSVector2 v = MathUtils.Mul(ref transform, _vertices[i]);
                lo = TSVector2.Min(lo, v);
                hi = TSVector2.Max(hi, v);
            }
            TSVector2 r = new(_radius, _radius);
            aabb = new AABB(lo - r, hi + r);
        }

        public override bool TestPoint(ref Transform transform, ref TSVector2 point)
        {
            TSVector2 pLocal = MathUtils.MulT(ref transform, ref point);
            for (int i = 0; i < _vertices.Count; i++)
            {
                if (TSVector2.Dot(_normals[i], pLocal - _vertices[i]) > FP.Zero)
                    return false;
            }
            return true;
        }

        public override bool RayCast(out RayCastOutput output, ref RayCastInput input, ref Transform transform, int childIndex)
        {
            output = default;
            TSVector2 p1 = MathUtils.MulT(ref transform, ref input.Point1);
            TSVector2 p2 = MathUtils.MulT(ref transform, ref input.Point2);
            TSVector2 d = p2 - p1;
            FP lower = FP.Zero, upper = input.MaxFraction;
            int index = -1;
            for (int i = 0; i < _vertices.Count; i++)
            {
                FP numerator = TSVector2.Dot(_normals[i], _vertices[i] - p1);
                FP denominator = TSVector2.Dot(_normals[i], d);
                if (denominator == FP.Zero)
                {
                    if (numerator < FP.Zero) return false;
                }
                else
                {
                    if (denominator < FP.Zero && numerator < lower * denominator)
                    {
                        lower = numerator / denominator;
                        index = i;
                    }
                    else if (denominator > FP.Zero && numerator < upper * denominator)
                    {
                        upper = numerator / denominator;
                    }
                }
                if (upper < lower) return false;
            }
            if (index >= 0)
            {
                output.Fraction = lower;
                output.Normal = MathUtils.Mul(transform.q, _normals[index]);
                return true;
            }
            return false;
        }

        public override Shape Clone() => new PolygonShape(_vertices, _density);
        protected override void ComputeProperties() { MassData = default; MassData.Area = _vertices.GetSignedArea(); }
    }

    public struct FixedArray3<T>
    {
        public T _value0, _value1, _value2;
        public T this[int index]
        {
            get => index == 0 ? _value0 : (index == 1 ? _value1 : _value2);
            set
            {
                if (index == 0) _value0 = value;
                else if (index == 1) _value1 = value;
                else _value2 = value;
            }
        }
    }

    public class DistanceProxy
    {
        internal FP Radius;
        internal Vertices Vertices = new();

        public void Set(Shape shape, int index)
        {
            Vertices = new Vertices();
            switch (shape)
            {
                case CircleShape c:
                    Vertices.Add(c._position);
                    Radius = c._radius;
                    break;
                case PolygonShape p:
                    Vertices = p._vertices;
                    Radius = p._radius;
                    break;
                case EdgeShape e:
                    Vertices.Add(e._vertex1);
                    Vertices.Add(e._vertex2);
                    Radius = e._radius;
                    break;
            }
        }

        public int GetSupport(TSVector2 d)
        {
            int bestIndex = 0;
            FP bestValue = TSVector2.Dot(Vertices[0], d);
            for (int i = 1; i < Vertices.Count; i++)
            {
                FP v = TSVector2.Dot(Vertices[i], d);
                if (v > bestValue) { bestIndex = i; bestValue = v; }
            }
            return bestIndex;
        }
    }

    public struct SimplexCache { public ushort Count; public FixedArray3<byte> IndexA, IndexB; public FP Metric; }
    public class DistanceInput
    {
        public DistanceProxy ProxyA = new();
        public DistanceProxy ProxyB = new();
        public Transform TransformA;
        public Transform TransformB;
        public bool UseRadii;
    }
    public struct DistanceOutput { public FP Distance; public int Iterations; public TSVector2 PointA, PointB; }

    public static class Distance
    {
        private struct SimplexVertex { public FP A; public int IndexA, IndexB; public TSVector2 W, WA, WB; }

        private struct Simplex
        {
            public int Count;
            public FixedArray3<SimplexVertex> V;

            public void ReadCache(ref SimplexCache cache, DistanceProxy pA, ref Transform tA, DistanceProxy pB, ref Transform tB)
            {
                Count = cache.Count;
                for (int i = 0; i < Count; i++)
                {
                    var v = V[i];
                    v.IndexA = cache.IndexA[i];
                    v.IndexB = cache.IndexB[i];
                    v.WA = MathUtils.Mul(ref tA, pA.Vertices[v.IndexA]);
                    v.WB = MathUtils.Mul(ref tB, pB.Vertices[v.IndexB]);
                    v.W = v.WB - v.WA;
                    v.A = FP.Zero;
                    V[i] = v;
                }
                if (Count > 1)
                {
                    FP m1 = cache.Metric;
                    FP m2 = GetMetric();
                    if (m2 < FP.Half * m1 || (FP)2 * m1 < m2 || m2 < Settings.Epsilon)
                        Count = 0;
                }
                if (Count == 0)
                {
                    var v = V[0];
                    v.IndexA = 0; v.IndexB = 0;
                    v.WA = MathUtils.Mul(ref tA, pA.Vertices[0]);
                    v.WB = MathUtils.Mul(ref tB, pB.Vertices[0]);
                    v.W = v.WB - v.WA;
                    v.A = FP.One;
                    V[0] = v;
                    Count = 1;
                }
            }

            public void WriteCache(ref SimplexCache cache)
            {
                cache.Metric = GetMetric();
                cache.Count = (ushort)Count;
                for (int i = 0; i < Count; i++)
                {
                    cache.IndexA[i] = (byte)V[i].IndexA;
                    cache.IndexB[i] = (byte)V[i].IndexB;
                }
            }

            public FP GetMetric() => Count switch
            {
                2 => (V[0].W - V[1].W).magnitude,
                3 => MathUtils.Cross(V[1].W - V[0].W, V[2].W - V[0].W),
                _ => FP.Zero
            };

            public TSVector2 GetSearchDirection()
            {
                if (Count == 1) return -V[0].W;
                TSVector2 e12 = V[1].W - V[0].W;
                return MathUtils.Cross(e12, -V[0].W) > FP.Zero ? MathUtils.Cross(FP.One, e12) : MathUtils.Cross(e12, FP.One);
            }

            public void GetWitnessPoints(out TSVector2 pA, out TSVector2 pB)
            {
                switch (Count)
                {
                    case 1: pA = V[0].WA; pB = V[0].WB; return;
                    case 2:
                        pA = V[0].A * V[0].WA + V[1].A * V[1].WA;
                        pB = V[0].A * V[0].WB + V[1].A * V[1].WB;
                        return;
                    case 3:
                        pA = V[0].A * V[0].WA + V[1].A * V[1].WA + V[2].A * V[2].WA;
                        pB = pA;
                        return;
                    default: pA = pB = TSVector2.zero; return;
                }
            }

            public void Solve2()
            {
                TSVector2 w1 = V[0].W, w2 = V[1].W, e12 = w2 - w1;
                FP d12_2 = -TSVector2.Dot(w1, e12);
                if (d12_2 <= FP.Zero) { var v0 = V[0]; v0.A = FP.One; V[0] = v0; Count = 1; return; }
                FP d12_1 = TSVector2.Dot(w2, e12);
                if (d12_1 <= FP.Zero) { var v1 = V[1]; v1.A = FP.One; V[0] = v1; Count = 1; return; }
                FP inv = FP.One / (d12_1 + d12_2);
                var a = V[0]; a.A = d12_1 * inv; V[0] = a;
                var b = V[1]; b.A = d12_2 * inv; V[1] = b;
                Count = 2;
            }

            public void Solve3()
            {
                TSVector2 w1 = V[0].W, w2 = V[1].W, w3 = V[2].W;
                TSVector2 e12 = w2 - w1;
                FP w1e12 = TSVector2.Dot(w1, e12), w2e12 = TSVector2.Dot(w2, e12);
                FP d12_1 = w2e12, d12_2 = -w1e12;
                TSVector2 e13 = w3 - w1;
                FP w1e13 = TSVector2.Dot(w1, e13), w3e13 = TSVector2.Dot(w3, e13);
                FP d13_1 = w3e13, d13_2 = -w1e13;
                TSVector2 e23 = w3 - w2;
                FP w2e23 = TSVector2.Dot(w2, e23), w3e23 = TSVector2.Dot(w3, e23);
                FP d23_1 = w3e23, d23_2 = -w2e23;
                FP n123 = MathUtils.Cross(e12, e13);
                FP d123_1 = n123 * MathUtils.Cross(w2, w3);
                FP d123_2 = n123 * MathUtils.Cross(w3, w1);
                FP d123_3 = n123 * MathUtils.Cross(w1, w2);

                if (d12_2 <= FP.Zero && d13_2 <= FP.Zero) { var v = V[0]; v.A = FP.One; V[0] = v; Count = 1; return; }
                if (d12_1 > FP.Zero && d12_2 > FP.Zero && d123_3 <= FP.Zero)
                {
                    FP inv = FP.One / (d12_1 + d12_2);
                    var a = V[0]; a.A = d12_1 * inv; V[0] = a;
                    var b = V[1]; b.A = d12_2 * inv; V[1] = b;
                    Count = 2; return;
                }
                if (d13_1 > FP.Zero && d13_2 > FP.Zero && d123_2 <= FP.Zero)
                {
                    FP inv = FP.One / (d13_1 + d13_2);
                    var a = V[0]; a.A = d13_1 * inv; V[0] = a;
                    var c = V[2]; c.A = d13_2 * inv; V[1] = c;
                    Count = 2; return;
                }
                if (d12_1 <= FP.Zero && d23_2 <= FP.Zero) { var v = V[1]; v.A = FP.One; V[0] = v; Count = 1; return; }
                if (d13_1 <= FP.Zero && d23_1 <= FP.Zero) { var v = V[2]; v.A = FP.One; V[0] = v; Count = 1; return; }
                if (d23_1 > FP.Zero && d23_2 > FP.Zero && d123_1 <= FP.Zero)
                {
                    FP inv = FP.One / (d23_1 + d23_2);
                    var b = V[1]; b.A = d23_1 * inv; V[0] = b;
                    var c = V[2]; c.A = d23_2 * inv; V[1] = c;
                    Count = 2; return;
                }
                FP inv123 = FP.One / (d123_1 + d123_2 + d123_3);
                var v0 = V[0]; v0.A = d123_1 * inv123; V[0] = v0;
                var v1 = V[1]; v1.A = d123_2 * inv123; V[1] = v1;
                var v2 = V[2]; v2.A = d123_3 * inv123; V[2] = v2;
                Count = 3;
            }
        }

        public static void ComputeDistance(out DistanceOutput output, out SimplexCache cache, DistanceInput input)
        {
            output = default;
            cache = default;
            Simplex simplex = default;
            simplex.ReadCache(ref cache, input.ProxyA, ref input.TransformA, input.ProxyB, ref input.TransformB);
            FixedArray3<int> saveA = default, saveB = default;

            int iter = 0;
            while (iter < Settings.MaxGJKIterations)
            {
                int saveCount = simplex.Count;
                for (int i = 0; i < saveCount; i++) { saveA[i] = simplex.V[i].IndexA; saveB[i] = simplex.V[i].IndexB; }
                if (simplex.Count == 2) simplex.Solve2();
                else if (simplex.Count == 3) simplex.Solve3();
                if (simplex.Count == 3) break;

                TSVector2 d = simplex.GetSearchDirection();
                if (TSVector2.Dot(d, d) < Settings.EpsilonSqr) break;

                var v = simplex.V[simplex.Count];
                v.IndexA = input.ProxyA.GetSupport(MathUtils.MulT(input.TransformA.q, -d));
                v.WA = MathUtils.Mul(ref input.TransformA, input.ProxyA.Vertices[v.IndexA]);
                v.IndexB = input.ProxyB.GetSupport(MathUtils.MulT(input.TransformB.q, d));
                v.WB = MathUtils.Mul(ref input.TransformB, input.ProxyB.Vertices[v.IndexB]);
                v.W = v.WB - v.WA;
                simplex.V[simplex.Count] = v;
                iter++;

                bool dup = false;
                for (int i = 0; i < saveCount; i++)
                    if (v.IndexA == saveA[i] && v.IndexB == saveB[i]) { dup = true; break; }
                if (dup) break;
                simplex.Count++;
            }

            output.Iterations = iter;
            simplex.GetWitnessPoints(out output.PointA, out output.PointB);
            output.Distance = (output.PointA - output.PointB).magnitude;
            simplex.WriteCache(ref cache);

            if (input.UseRadii)
            {
                FP rA = input.ProxyA.Radius, rB = input.ProxyB.Radius;
                if (output.Distance > rA + rB && output.Distance > Settings.Epsilon)
                {
                    output.Distance -= rA + rB;
                    TSVector2 n = (output.PointB - output.PointA).normalized;
                    output.PointA += rA * n;
                    output.PointB -= rB * n;
                }
                else
                {
                    TSVector2 p = (output.PointA + output.PointB) * FP.Half;
                    output.PointA = p;
                    output.PointB = p;
                    output.Distance = FP.Zero;
                }
            }
        }
    }
}
