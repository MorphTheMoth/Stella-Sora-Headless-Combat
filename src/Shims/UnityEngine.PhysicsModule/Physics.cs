using System;

namespace UnityEngine
{
    public enum QueryTriggerInteraction { UseGlobal = 0, Ignore = 1, Collide = 2 }

    public class Collider : Component
    {
        public bool enabled { get; set; } = true;
        public bool isTrigger { get; set; }
        public Rigidbody attachedRigidbody => GetComponent<Rigidbody>();
        public virtual Bounds bounds => new(transform != null ? transform.position : Vector3.zero, Vector3.one);
        public virtual Vector3 ClosestPoint(Vector3 position) => transform != null ? transform.position : position;
    }

    public class BoxCollider : Collider
    {
        public Vector3 center { get; set; }
        public Vector3 size { get; set; } = Vector3.one;
    }

    public class CapsuleCollider : Collider
    {
        public Vector3 center { get; set; }
        public float radius { get; set; } = 0.5f;
        public float height { get; set; } = 2f;
        public int direction { get; set; } = 1;
    }

    public class SphereCollider : Collider
    {
        public Vector3 center { get; set; }
        public float radius { get; set; } = 0.5f;
    }

    [Flags]
    public enum MeshColliderCookingOptions
    {
        None = 0,
        InflateConvexMesh = 1,
        CookForFasterSimulation = 2,
        EnableMeshCleaning = 4,
        WeldColocatedVertices = 8,
        UseFastMidphase = 16
    }

    public class MeshCollider : Collider
    {
        public bool convex { get; set; }
        public Mesh sharedMesh { get; set; }
        public MeshColliderCookingOptions cookingOptions { get; set; }
    }

    public class Rigidbody : Component
    {
        public bool isKinematic { get; set; }
    }

    public struct RaycastHit
    {
        public Collider collider { get; internal set; }
        public float distance { get; internal set; }
        public Vector3 normal { get; internal set; }
        public Vector3 point { get; internal set; }
        public Transform transform => collider?.transform;
    }

    public static class Physics
    {
        public static float DefaultGroundY = 0f;
        public static Vector3 gravity { get; set; } = new(0f, -9.81f, 0f);

        public static void SyncTransforms() { }

        public static bool Raycast(Ray ray, out RaycastHit hitInfo, float maxDistance, int layerMask)
            => Raycast(ray.origin, ray.direction, out hitInfo, maxDistance, layerMask, QueryTriggerInteraction.UseGlobal);

        public static bool Raycast(Vector3 origin, Vector3 direction, out RaycastHit hitInfo, float maxDistance, int layerMask, QueryTriggerInteraction queryTriggerInteraction)
        {
            hitInfo = default;
            // Flat-arena ground raycast on Walkable (1<<11 = 2048) or Fly (1<<4 = 16).
            if ((layerMask & (2048 | 16)) != 0 && direction.y < -0.5f)
            {
                float t = (DefaultGroundY - origin.y) / direction.y;
                if (t >= 0f && t <= maxDistance)
                {
                    hitInfo = new RaycastHit
                    {
                        point = origin + direction * t,
                        normal = Vector3.up,
                        distance = t
                    };
                    return true;
                }
            }
            return false;
        }

        public static RaycastHit[] RaycastAll(Ray ray, float maxDistance, int layerMask)
            => RaycastAll(ray.origin, ray.direction, maxDistance, layerMask, QueryTriggerInteraction.UseGlobal);

        public static RaycastHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, int layerMask, QueryTriggerInteraction qti)
        {
            if (Raycast(origin, direction, out var hit, maxDistance, layerMask, qti))
                return new[] { hit };
            return Array.Empty<RaycastHit>();
        }
    }
}
