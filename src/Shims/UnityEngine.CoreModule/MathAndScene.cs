using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace UnityEngine
{
    public static class Mathf
    {
        public const float PI = 3.14159274f;
        public const float Deg2Rad = PI / 180f;
        public const float Rad2Deg = 180f / PI;
        public static readonly float Epsilon = 1.4012985E-45f;

        public static float Abs(float f) => MathF.Abs(f);
        public static int Abs(int v) => Math.Abs(v);
        public static float Acos(float f) => MathF.Acos(f);
        public static float Atan2(float y, float x) => MathF.Atan2(y, x);
        public static float Cos(float f) => MathF.Cos(f);
        public static float Sin(float f) => MathF.Sin(f);
        public static float Tan(float f) => MathF.Tan(f);
        public static float Sqrt(float f) => MathF.Sqrt(f);
        public static float Pow(float f, float p) => MathF.Pow(f, p);
        public static float Floor(float f) => MathF.Floor(f);
        public static int FloorToInt(float f) => (int)MathF.Floor(f);
        public static int CeilToInt(float f) => (int)MathF.Ceiling(f);
        public static float Round(float f) => MathF.Round(f);
        public static int RoundToInt(float f) => (int)MathF.Round(f);
        public static float Sign(float f) => f >= 0f ? 1f : -1f;
        public static float Min(float a, float b) => a < b ? a : b;
        public static int Min(int a, int b) => a < b ? a : b;
        public static float Max(float a, float b) => a > b ? a : b;
        public static int Max(int a, int b) => a > b ? a : b;
        public static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
        public static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
        public static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);
        public static float Repeat(float t, float length) => Clamp(t - Floor(t / length) * length, 0f, length);
        public static float DeltaAngle(float current, float target)
        {
            float d = Repeat(target - current, 360f);
            if (d > 180f) d -= 360f;
            return d;
        }
        public static float MoveTowards(float current, float target, float maxDelta)
            => Abs(target - current) <= maxDelta ? target : current + Sign(target - current) * maxDelta;
        public static float MoveTowardsAngle(float current, float target, float maxDelta)
        {
            float d = DeltaAngle(current, target);
            if (-maxDelta < d && d < maxDelta) return target;
            return MoveTowards(current, current + d, maxDelta);
        }
        public static bool Approximately(float a, float b)
            => Abs(b - a) < Max(1E-06f * Max(Abs(a), Abs(b)), Epsilon * 8f);
        public static float SmoothDamp(float current, float target, ref float currentVelocity, float smoothTime)
            => SmoothDamp(current, target, ref currentVelocity, smoothTime, float.PositiveInfinity, Time.deltaTime);
        public static float SmoothDamp(float current, float target, ref float currentVelocity, float smoothTime, float maxSpeed, float deltaTime)
        {
            smoothTime = Max(0.0001f, smoothTime);
            float omega = 2f / smoothTime;
            float x = omega * deltaTime;
            float exp = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
            float change = Clamp(current - target, -maxSpeed * smoothTime, maxSpeed * smoothTime);
            float origTarget = target;
            target = current - change;
            float temp = (currentVelocity + omega * change) * deltaTime;
            currentVelocity = (currentVelocity - omega * temp) * exp;
            float output = target + (change + temp) * exp;
            if ((origTarget - current > 0f) == (output > origTarget))
            {
                output = origTarget;
                currentVelocity = deltaTime > 0f ? (output - origTarget) / deltaTime : 0f;
            }
            return output;
        }
    }

    [Serializable]
    public struct Vector2 : IEquatable<Vector2>
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
        public static Vector2 zero => new(0f, 0f);
        public static Vector2 one => new(1f, 1f);
        public static Vector2 up => new(0f, 1f);
        public static Vector2 down => new(0f, -1f);
        public static Vector2 left => new(-1f, 0f);
        public static Vector2 right => new(1f, 0f);
        public float sqrMagnitude => x * x + y * y;
        public float magnitude => MathF.Sqrt(sqrMagnitude);
        public Vector2 normalized { get { float m = magnitude; return m > 1e-5f ? this / m : zero; } }
        public void Normalize() { this = normalized; }
        public static float Dot(Vector2 a, Vector2 b) => a.x * b.x + a.y * b.y;
        public static float Distance(Vector2 a, Vector2 b) => (a - b).magnitude;
        public static float Angle(Vector2 from, Vector2 to)
        {
            float d = MathF.Sqrt(from.sqrMagnitude * to.sqrMagnitude);
            if (d < 1e-15f) return 0f;
            return MathF.Acos(Mathf.Clamp(Dot(from, to) / d, -1f, 1f)) * Mathf.Rad2Deg;
        }
        public static float SignedAngle(Vector2 from, Vector2 to)
            => Angle(from, to) * MathF.Sign(from.x * to.y - from.y * to.x);
        public bool Equals(Vector2 other) => x == other.x && y == other.y;
        public override bool Equals(object obj) => obj is Vector2 v && Equals(v);
        public override int GetHashCode() => HashCode.Combine(x, y);
        public static Vector2 operator +(Vector2 a, Vector2 b) => new(a.x + b.x, a.y + b.y);
        public static Vector2 operator -(Vector2 a, Vector2 b) => new(a.x - b.x, a.y - b.y);
        public static Vector2 operator -(Vector2 a) => new(-a.x, -a.y);
        public static Vector2 operator *(Vector2 a, float d) => new(a.x * d, a.y * d);
        public static Vector2 operator *(float d, Vector2 a) => new(a.x * d, a.y * d);
        public static Vector2 operator /(Vector2 a, float d) => new(a.x / d, a.y / d);
        public static bool operator ==(Vector2 a, Vector2 b) => (a - b).sqrMagnitude < 9.99999944E-11f;
        public static bool operator !=(Vector2 a, Vector2 b) => !(a == b);
        public static implicit operator Vector3(Vector2 v) => new(v.x, v.y, 0f);
        public static implicit operator Vector2(Vector3 v) => new(v.x, v.y);
    }

    [Serializable]
    public struct Vector2Int : IEquatable<Vector2Int>
    {
        public int x, y;
        public Vector2Int(int x, int y) { this.x = x; this.y = y; }
        public static Vector2Int zero => new(0, 0);
        public static Vector2Int one => new(1, 1);
        public bool Equals(Vector2Int other) => x == other.x && y == other.y;
        public override bool Equals(object obj) => obj is Vector2Int v && Equals(v);
        public override int GetHashCode() => HashCode.Combine(x, y);
        public static bool operator ==(Vector2Int a, Vector2Int b) => a.x == b.x && a.y == b.y;
        public static bool operator !=(Vector2Int a, Vector2Int b) => !(a == b);
    }

    public enum KeyCode { None = 0 }

    [Serializable]
    public struct Vector3 : IEquatable<Vector3>
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public Vector3(float x, float y) : this(x, y, 0f) { }
        public static Vector3 zero => new(0f, 0f, 0f);
        public static Vector3 one => new(1f, 1f, 1f);
        public static Vector3 up => new(0f, 1f, 0f);
        public static Vector3 down => new(0f, -1f, 0f);
        public static Vector3 left => new(-1f, 0f, 0f);
        public static Vector3 right => new(1f, 0f, 0f);
        public static Vector3 forward => new(0f, 0f, 1f);
        public static Vector3 back => new(0f, 0f, -1f);
        public float sqrMagnitude => x * x + y * y + z * z;
        public float magnitude => MathF.Sqrt(sqrMagnitude);
        public Vector3 normalized { get { float m = magnitude; return m > 1e-5f ? this / m : zero; } }
        public void Normalize() { this = normalized; }
        public static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Vector3 Cross(Vector3 a, Vector3 b) => new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public static float Distance(Vector3 a, Vector3 b) => (a - b).magnitude;
        public static Vector3 Lerp(Vector3 a, Vector3 b, float t) { t = Mathf.Clamp01(t); return a + (b - a) * t; }
        public static Vector3 MoveTowards(Vector3 current, Vector3 target, float maxDelta)
        {
            Vector3 d = target - current;
            float dist = d.magnitude;
            return dist <= maxDelta || dist == 0f ? target : current + d / dist * maxDelta;
        }
        public static Vector3 Reflect(Vector3 dir, Vector3 normal) => dir - 2f * Dot(normal, dir) * normal;
        public static Vector3 SmoothDamp(Vector3 current, Vector3 target, ref Vector3 vel, float smoothTime)
            => SmoothDamp(current, target, ref vel, smoothTime, float.PositiveInfinity, Time.deltaTime);
        public static Vector3 SmoothDamp(Vector3 current, Vector3 target, ref Vector3 vel, float smoothTime, float maxSpeed)
            => SmoothDamp(current, target, ref vel, smoothTime, maxSpeed, Time.deltaTime);
        public static Vector3 SmoothDamp(Vector3 current, Vector3 target, ref Vector3 vel, float smoothTime, float maxSpeed, float dt)
        {
            float vx = vel.x, vy = vel.y, vz = vel.z;
            float ox = Mathf.SmoothDamp(current.x, target.x, ref vx, smoothTime, maxSpeed, dt);
            float oy = Mathf.SmoothDamp(current.y, target.y, ref vy, smoothTime, maxSpeed, dt);
            float oz = Mathf.SmoothDamp(current.z, target.z, ref vz, smoothTime, maxSpeed, dt);
            vel = new Vector3(vx, vy, vz);
            return new Vector3(ox, oy, oz);
        }
        public bool Equals(Vector3 other) => x == other.x && y == other.y && z == other.z;
        public override bool Equals(object obj) => obj is Vector3 v && Equals(v);
        public override int GetHashCode() => HashCode.Combine(x, y, z);
        public static Vector3 operator +(Vector3 a, Vector3 b) => new(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vector3 operator -(Vector3 a) => new(-a.x, -a.y, -a.z);
        public static Vector3 operator *(Vector3 a, float d) => new(a.x * d, a.y * d, a.z * d);
        public static Vector3 operator *(float d, Vector3 a) => new(a.x * d, a.y * d, a.z * d);
        public static Vector3 operator /(Vector3 a, float d) => new(a.x / d, a.y / d, a.z / d);
        public static bool operator ==(Vector3 a, Vector3 b) => (a - b).sqrMagnitude < 9.99999944E-11f;
        public static bool operator !=(Vector3 a, Vector3 b) => !(a == b);
    }

    [Serializable]
    public struct Vector4
    {
        public float x, y, z, w;
        public Vector4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Vector4 zero => new(0f, 0f, 0f, 0f);
        public static implicit operator Vector4(Vector2 v) => new(v.x, v.y, 0f, 0f);
        public static implicit operator Vector4(Vector3 v) => new(v.x, v.y, v.z, 0f);
    }

    [Serializable]
    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Quaternion identity => new(0f, 0f, 0f, 1f);
        public static float Dot(Quaternion a, Quaternion b) => a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        public static Quaternion Inverse(Quaternion q)
        {
            float n = Dot(q, q);
            if (n < 1e-12f) return identity;
            float inv = 1f / n;
            return new Quaternion(-q.x * inv, -q.y * inv, -q.z * inv, q.w * inv);
        }
        public static Quaternion AngleAxis(float angleDeg, Vector3 axis)
        {
            var n = axis.normalized;
            float half = angleDeg * Mathf.Deg2Rad * 0.5f;
            float s = MathF.Sin(half);
            return new Quaternion(n.x * s, n.y * s, n.z * s, MathF.Cos(half));
        }
        public static Quaternion Euler(float x, float y, float z)
        {
            // Unity YXZ order
            return AngleAxis(y, Vector3.up) * AngleAxis(x, Vector3.right) * AngleAxis(z, Vector3.forward);
        }
        public static Quaternion Euler(Vector3 euler) => Euler(euler.x, euler.y, euler.z);
        public Vector3 eulerAngles
        {
            get
            {
                float sinp = 2f * (w * x - y * z);
                float pitch = MathF.Abs(sinp) >= 1f ? MathF.CopySign(MathF.PI / 2f, sinp) : MathF.Asin(sinp);
                float yaw = MathF.Atan2(2f * (w * y + x * z), 1f - 2f * (x * x + y * y));
                float roll = MathF.Atan2(2f * (w * z + x * y), 1f - 2f * (x * x + z * z));
                return new Vector3(pitch * Mathf.Rad2Deg, yaw * Mathf.Rad2Deg, roll * Mathf.Rad2Deg);
            }
        }
        public static Quaternion LookRotation(Vector3 forward) => LookRotation(forward, Vector3.up);
        public static Quaternion LookRotation(Vector3 forward, Vector3 upwards)
        {
            var z = forward.normalized;
            if (z.sqrMagnitude < 1e-12f) return identity;
            var x = Vector3.Cross(upwards, z).normalized;
            if (x.sqrMagnitude < 1e-12f) return identity;
            var y = Vector3.Cross(z, x);
            float m00 = x.x, m01 = y.x, m02 = z.x;
            float m10 = x.y, m11 = y.y, m12 = z.y;
            float m20 = x.z, m21 = y.z, m22 = z.z;
            float num8 = m00 + m11 + m22;
            Quaternion q = default;
            if (num8 > 0f)
            {
                float num = MathF.Sqrt(num8 + 1f);
                q.w = num * 0.5f;
                num = 0.5f / num;
                q.x = (m21 - m12) * num;
                q.y = (m02 - m20) * num;
                q.z = (m10 - m01) * num;
                return q;
            }
            if (m00 >= m11 && m00 >= m22)
            {
                float num7 = MathF.Sqrt(1f + m00 - m11 - m22);
                float num4 = 0.5f / num7;
                q.x = 0.5f * num7; q.y = (m01 + m10) * num4; q.z = (m02 + m20) * num4; q.w = (m21 - m12) * num4;
                return q;
            }
            if (m11 > m22)
            {
                float num6 = MathF.Sqrt(1f + m11 - m00 - m22);
                float num3 = 0.5f / num6;
                q.x = (m10 + m01) * num3; q.y = 0.5f * num6; q.z = (m21 + m12) * num3; q.w = (m02 - m20) * num3;
                return q;
            }
            float num5 = MathF.Sqrt(1f + m22 - m00 - m11);
            float num2 = 0.5f / num5;
            q.x = (m20 + m02) * num2; q.y = (m21 + m12) * num2; q.z = 0.5f * num5; q.w = (m10 - m01) * num2;
            return q;
        }
        public static Quaternion SlerpUnclamped(Quaternion a, Quaternion b, float t)
        {
            float cos = Dot(a, b);
            if (cos < 0f) { b = new Quaternion(-b.x, -b.y, -b.z, -b.w); cos = -cos; }
            float k0, k1;
            if (cos > 0.9995f) { k0 = 1f - t; k1 = t; }
            else
            {
                float sin = MathF.Sqrt(1f - cos * cos);
                float angle = MathF.Atan2(sin, cos);
                k0 = MathF.Sin((1f - t) * angle) / sin;
                k1 = MathF.Sin(t * angle) / sin;
            }
            return new Quaternion(a.x * k0 + b.x * k1, a.y * k0 + b.y * k1, a.z * k0 + b.z * k1, a.w * k0 + b.w * k1);
        }
        public static Quaternion Slerp(Quaternion a, Quaternion b, float t) => SlerpUnclamped(a, b, Mathf.Clamp01(t));
        public static Quaternion RotateTowards(Quaternion from, Quaternion to, float maxDegreesDelta)
        {
            float dot = MathF.Min(MathF.Abs(Dot(from, to)), 1f);
            float angle = MathF.Acos(dot) * 2f * Mathf.Rad2Deg;
            if (angle <= 1e-6f) return to;
            return SlerpUnclamped(from, to, MathF.Min(1f, maxDegreesDelta / angle));
        }
        public static Quaternion operator *(Quaternion a, Quaternion b) => new(
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y + a.y * b.w + a.z * b.x - a.x * b.z,
            a.w * b.z + a.z * b.w + a.x * b.y - a.y * b.x,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
        public static Vector3 operator *(Quaternion q, Vector3 v)
        {
            float x = q.x * 2f, y = q.y * 2f, z = q.z * 2f;
            float xx = q.x * x, yy = q.y * y, zz = q.z * z;
            float xy = q.x * y, xz = q.x * z, yz = q.y * z;
            float wx = q.w * x, wy = q.w * y, wz = q.w * z;
            return new Vector3(
                (1f - (yy + zz)) * v.x + (xy - wz) * v.y + (xz + wy) * v.z,
                (xy + wz) * v.x + (1f - (xx + zz)) * v.y + (yz - wx) * v.z,
                (xz - wy) * v.x + (yz + wx) * v.y + (1f - (xx + yy)) * v.z);
        }
    }

    public struct Matrix4x4
    {
        public float m00, m10, m20, m30;
        public float m01, m11, m21, m31;
        public float m02, m12, m22, m32;
        public float m03, m13, m23, m33;

        public static Matrix4x4 TRS(Vector3 pos, Quaternion q, Vector3 s)
        {
            float x = q.x * 2f, y = q.y * 2f, z = q.z * 2f;
            float xx = q.x * x, yy = q.y * y, zz = q.z * z;
            float xy = q.x * y, xz = q.x * z, yz = q.y * z;
            float wx = q.w * x, wy = q.w * y, wz = q.w * z;
            return new Matrix4x4
            {
                m00 = (1f - (yy + zz)) * s.x, m01 = (xy - wz) * s.y, m02 = (xz + wy) * s.z, m03 = pos.x,
                m10 = (xy + wz) * s.x, m11 = (1f - (xx + zz)) * s.y, m12 = (yz - wx) * s.z, m13 = pos.y,
                m20 = (xz - wy) * s.x, m21 = (yz + wx) * s.y, m22 = (1f - (xx + yy)) * s.z, m23 = pos.z,
                m30 = 0f, m31 = 0f, m32 = 0f, m33 = 1f
            };
        }

        public Vector3 MultiplyPoint3x4(Vector3 point) => new(
            m00 * point.x + m01 * point.y + m02 * point.z + m03,
            m10 * point.x + m11 * point.y + m12 * point.z + m13,
            m20 * point.x + m21 * point.y + m22 * point.z + m23);

        public Vector3 MultiplyPoint(Vector3 point) => MultiplyPoint3x4(point);
    }

    public struct Bounds
    {
        private Vector3 m_Center;
        private Vector3 m_Extents;
        public Bounds(Vector3 center, Vector3 size) { m_Center = center; m_Extents = size * 0.5f; }
        public Vector3 center { get => m_Center; set => m_Center = value; }
        public Vector3 extents { get => m_Extents; set => m_Extents = value; }
        public Vector3 size { get => extents * 2f; set => extents = value * 0.5f; }
        public Vector3 min => center - extents;
        public Vector3 max => center + extents;
    }

    public struct Ray
    {
        public Vector3 origin;
        public Vector3 direction;
        public Ray(Vector3 origin, Vector3 direction) { this.origin = origin; this.direction = direction.normalized; }
    }

    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float width, float height) { this.x = x; this.y = y; this.width = width; this.height = height; }
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct Color32
    {
        [FieldOffset(0)] public int rgba;
        [FieldOffset(0)] public byte r;
        [FieldOffset(1)] public byte g;
        [FieldOffset(2)] public byte b;
        [FieldOffset(3)] public byte a;
        public Color32(byte r, byte g, byte b, byte a) { rgba = 0; this.r = r; this.g = g; this.b = b; this.a = a; }
    }

    [Serializable]
    public struct Color
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public Color(float r, float g, float b) : this(r, g, b, 1f) { }
        public static Color white => new(1f, 1f, 1f, 1f);
        public static Color black => new(0f, 0f, 0f, 1f);
        public static Color red => new(1f, 0f, 0f, 1f);
        public static Color green => new(0f, 1f, 0f, 1f);
        public static Color blue => new(0f, 0f, 1f, 1f);
        public static Color yellow => new(1f, 0.92156863f, 0.015686275f, 1f);
    }

    public struct LayerMask
    {
        private int m_Mask;
        public int value { get => m_Mask; set => m_Mask = value; }
        public static implicit operator int(LayerMask mask) => mask.m_Mask;
        public static implicit operator LayerMask(int intVal) => new LayerMask { m_Mask = intVal };
        public static int NameToLayer(string layerName) => layerName switch
        {
            "Default" => 0,
            "TransparentFX" => 1,
            "Ignore Raycast" => 2,
            "Water" => 4,
            "UI" => 5,
            "Actor" => 8,
            "Walkable" => 11,
            "Obstacle" => 12,
            _ => 0
        };
        public static int GetMask(params string[] layerNames)
        {
            int mask = 0;
            if (layerNames != null)
                foreach (var n in layerNames)
                    mask |= 1 << NameToLayer(n);
            return mask;
        }
    }

    public enum WrapMode
    {
        Once = 1,
        Loop = 2,
        PingPong = 4,
        Default = 0,
        ClampForever = 8,
        Clamp = 1
    }

    public enum PrimitiveType { Sphere = 0, Capsule = 1, Cylinder = 2, Cube = 3, Plane = 4, Quad = 5 }
    public enum FindObjectsInactive { Exclude = 0, Include = 1 }
    public enum FindObjectsSortMode { None = 0, InstanceID = 1 }

    public interface ISerializationCallbackReceiver
    {
        void OnBeforeSerialize();
        void OnAfterDeserialize();
    }

    public sealed class SerializeField : Attribute { }
    public abstract class PropertyAttribute : Attribute { public int order { get; set; } }
    public class Mesh : Object { }

    public static class Time
    {
        public static float time { get; set; }
        public static float unscaledTime { get; set; }
        public static float deltaTime { get; set; } = 0.0333f;
        public static float unscaledDeltaTime { get; set; } = 0.0333f;
        public static float fixedDeltaTime { get; set; } = 0.0333f;
        public static float fixedTime { get; set; }
        public static float maximumDeltaTime { get; set; } = 0.1f;
        public static float timeScale { get; set; } = 1f;
        public static int frameCount { get; set; }
        public static float realtimeSinceStartup { get; set; }
        public static double realtimeSinceStartupAsDouble { get; set; }
        public static float smoothDeltaTime => deltaTime;
        public static float captureDeltaTime { get; set; }
    }

    public static class Debug
    {
        public static Action<string> LogHandler;
        public static void Log(object message) => LogHandler?.Invoke("[Unity] " + message);
        public static void Log(object message, Object context) => Log(message);
        public static void LogWarning(object message) => LogHandler?.Invoke("[Unity WARN] " + message);
        public static void LogWarning(object message, Object context) => LogWarning(message);
        public static void LogError(object message) => LogHandler?.Invoke("[Unity ERROR] " + message);
        public static void LogError(object message, Object context) => LogError(message);
        public static void LogErrorFormat(string format, params object[] args) => LogError(string.Format(format, args));
        public static void LogException(Exception exception) => LogError(exception?.ToString());
    }

    public static class Random
    {
        private static readonly System.Random _rng = new(42);
        public static float value => (float)_rng.NextDouble();
        public static float Range(float min, float max) => min + (max - min) * (float)_rng.NextDouble();
        public static int Range(int min, int max) => min >= max ? min : _rng.Next(min, max);

        public static Vector2 insideUnitCircle
        {
            get
            {
                float r = MathF.Sqrt((float)_rng.NextDouble());
                float angle = (float)(_rng.NextDouble() * Math.PI * 2.0);
                return new Vector2(MathF.Cos(angle) * r, MathF.Sin(angle) * r);
            }
        }

        public static Vector3 onUnitSphere
        {
            get
            {
                float z = (float)(_rng.NextDouble() * 2.0 - 1.0);
                float a = (float)(_rng.NextDouble() * Math.PI * 2.0);
                float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
                return new Vector3(r * MathF.Cos(a), r * MathF.Sin(a), z);
            }
        }
    }

    public sealed class Resources
    {
        public static Object[] FindObjectsOfTypeAll(Type type)
        {
            if (type == null) return Array.Empty<Object>();
            var list = new List<Object>();
            var all = Object.AllLiveObjects;
            for (int i = 0; i < all.Count; i++)
            {
                var obj = all[i];
                if (!obj._destroyed && type.IsInstanceOfType(obj))
                    list.Add(obj);
            }
            return list.ToArray();
        }

        public static T[] FindObjectsOfTypeAll<T>() where T : Object
        {
            var list = new List<T>();
            var all = Object.AllLiveObjects;
            for (int i = 0; i < all.Count; i++)
            {
                var obj = all[i];
                if (!obj._destroyed && obj is T t)
                    list.Add(t);
            }
            return list.ToArray();
        }
    }

    public static class Application
    {
        public static string dataPath => AppContext.BaseDirectory;
        public static string persistentDataPath => AppContext.BaseDirectory;
        public static string streamingAssetsPath => AppContext.BaseDirectory;
        public static bool isPlaying => true;
        public static bool isMobilePlatform => false;
    }

    public static class Screen
    {
        public static int sleepTimeout { get; set; }
        public static int width { get; set; } = 1920;
        public static int height { get; set; } = 1080;
    }

    public class Camera : Behaviour
    {
        public static Camera main { get; set; }
        public static Camera[] allCameras => FindObjectsOfType<Camera>();
        public float fieldOfView { get; set; } = 60f;
        public float orthographicSize { get; set; } = 5f;
        public bool orthographic { get; set; }
        public float nearClipPlane { get; set; } = 0.3f;
        public float farClipPlane { get; set; } = 1000f;
        public int cullingMask { get; set; } = -1;
        public int depth { get; set; }
        public float aspect { get; set; } = 16f / 9f;

        public Vector3 WorldToScreenPoint(Vector3 position) => position;
        public Vector3 WorldToViewportPoint(Vector3 position) => new(0.5f, 0.5f, position.z);
        public Vector3 ScreenToWorldPoint(Vector3 position) => position;
        public Ray ScreenPointToRay(Vector3 pos) => new(pos, Vector3.forward);
    }
}

namespace UnityEngine.SceneManagement
{
    public enum LoadSceneMode { Single = 0, Additive = 1 }
    public enum LocalPhysicsMode { None = 0, Physics2D = 1, Physics3D = 2 }
    public enum UnloadSceneOptions { None = 0, UnloadAllEmbeddedSceneObjects = 1 }

    public struct Scene
    {
        private string _name;
        private static readonly Dictionary<string, List<GameObject>> SceneRoots = new(StringComparer.OrdinalIgnoreCase);

        internal Scene(string name)
        {
            _name = name ?? "DefaultScene";
            if (!SceneRoots.ContainsKey(_name))
                SceneRoots[_name] = new List<GameObject>();
        }

        public string name => _name ?? string.Empty;
        public bool isLoaded => !string.IsNullOrEmpty(_name);
        public bool IsValid() => !string.IsNullOrEmpty(_name);

        internal void RegisterRootInternal(GameObject go)
        {
            if (string.IsNullOrEmpty(_name)) return;
            if (!SceneRoots.TryGetValue(_name, out var list))
                SceneRoots[_name] = list = new List<GameObject>();
            if (!list.Contains(go)) list.Add(go);
        }

        internal void UnregisterRootInternal(GameObject go)
        {
            if (string.IsNullOrEmpty(_name)) return;
            if (SceneRoots.TryGetValue(_name, out var list))
                list.Remove(go);
        }

        public GameObject[] GetRootGameObjects()
        {
            if (string.IsNullOrEmpty(_name) || !SceneRoots.TryGetValue(_name, out var list))
                return Array.Empty<GameObject>();
            return list.ToArray();
        }

        public static bool operator ==(Scene lhs, Scene rhs) => string.Equals(lhs._name, rhs._name, StringComparison.OrdinalIgnoreCase);
        public static bool operator !=(Scene lhs, Scene rhs) => !(lhs == rhs);
        public override bool Equals(object obj) => obj is Scene s && this == s;
        public override int GetHashCode() => (_name ?? string.Empty).ToLowerInvariant().GetHashCode();
    }

    public static class SceneManager
    {
        private static readonly Dictionary<string, Scene> Scenes = new(StringComparer.OrdinalIgnoreCase);
        internal static Scene ActiveSceneInternal = CreateOrGetScene("DefaultScene");

        public static Scene CreateOrGetScene(string name)
        {
            if (!Scenes.TryGetValue(name, out var s))
            {
                s = new Scene(name);
                Scenes[name] = s;
            }
            return s;
        }

        public static Scene GetSceneByName(string name)
            => Scenes.TryGetValue(name, out var s) ? s : default;

        public static bool SetActiveScene(Scene scene)
        {
            if (!scene.IsValid()) return false;
            ActiveSceneInternal = scene;
            return true;
        }

        public static void MoveGameObjectToScene(GameObject go, Scene scene)
        {
            if (go == null || !scene.IsValid()) return;
            go._scene.UnregisterRootInternal(go);
            go._scene = scene;
            if (go.transform.parent == null)
                scene.RegisterRootInternal(go);
        }
    }
}
