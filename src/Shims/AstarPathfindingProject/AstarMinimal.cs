using System;
using System.Collections;
using System.Collections.Generic;
using TrueSync;
using UnityEngine;

namespace Pathfinding
{
    public interface IVersionedMonoBehaviourInternal
    {
        void UpgradeFromUnityThread();
    }

    public abstract class VersionedMonoBehaviour : MonoBehaviour, ISerializationCallbackReceiver, IVersionedMonoBehaviourInternal
    {
        public virtual void OnBeforeSerialize() { }
        public virtual void OnAfterDeserialize() { }
        public virtual void UpgradeFromUnityThread() { }
    }

    public struct GraphMask
    {
        public int value;
        public bool Contains(int graphIndex) => ((value >> graphIndex) & 1) != 0;
        public static implicit operator GraphMask(int lhs) => new GraphMask { value = lhs };
    }

    public class NNConstraint
    {
        public int area = -1;
        public bool constrainArea;
        public bool constrainDistance = true;
        public bool constrainTags = true;
        public bool constrainWalkability = true;
        public bool distanceXZ;
        public GraphMask graphMask = -1;
        public int tags = -1;
        public bool walkable = true;

        public static NNConstraint Default => new();
        public static NNConstraint None => new()
        {
            constrainWalkability = false,
            constrainArea = false,
            constrainTags = false,
            constrainDistance = false,
            graphMask = -1
        };
    }

    public struct NNInfo
    {
        public GraphNode node;
        public TSVector position;
    }

    public struct NNInfoInternal
    {
        public GraphNode node;
        public TSVector clampedPosition;
    }

    public struct GraphHitInfo
    {
        public TSVector point;
        public TSVector tangent;
    }

    public class GraphNode
    {
        public bool Walkable { get; set; } = true;
        public uint Area { get; set; } = 1;
        public FP SurfaceArea() => FP.One;
    }

    namespace Util
    {
        public interface IMovementPlane
        {
            TSVector2 ToPlane(TSVector p);
            TSVector2 ToPlane(TSVector p, out FP elevation);
            TSVector ToWorld(TSVector2 p, FP elevation = default);
        }

        public sealed class SimpleMovementPlane : IMovementPlane
        {
            public static readonly SimpleMovementPlane XZ = new();
            public TSVector2 ToPlane(TSVector p) => new(p.x, p.z);
            public TSVector2 ToPlane(TSVector p, out FP elevation) { elevation = p.y; return new(p.x, p.z); }
            public TSVector ToWorld(TSVector2 p, FP elevation = default) => new(p.x, elevation, p.y);
        }

        public static class MovementUtilities
        {
            public static int CalcAccelCalls;
            public static TSVector2 LastCalcAccel;

            public static TSVector2 ClampVelocity(
                TSVector2 velocity,
                FP maxSpeed,
                FP slowdownFactor,
                bool slowWhenNotFacingTarget,
                TSVector2 forward)
            {
                FP currentMaxSpeed = maxSpeed * slowdownFactor;
                if (slowWhenNotFacingTarget && (forward.x != FP.Zero || forward.y != FP.Zero))
                {
                    TSVector2 dir = VectorMath.Normalize(velocity, out FP currentSpeed);
                    FP dot = TSVector2.Dot(dir, forward);
                    FP directionSpeedFactor = TSMath.Clamp(dot + (FP)0.707f, (FP)0.2f, FP.One);
                    FP targetSpeed = TSMath.Min(currentSpeed, currentMaxSpeed * directionSpeedFactor);
                    FP angle = TSMath.Acos(TSMath.Clamp(dot, -FP.One, FP.One));
                    FP maxAngle = ((FP)20f + (FP)180f * (FP.One - slowdownFactor * slowdownFactor)) * TSMath.Deg2Rad;
                    angle = TSMath.Min(angle, maxAngle);
                    FP sin = TSMath.Sin(angle);
                    FP cos = TSMath.Cos(angle);
                    FP cross = dir.x * forward.y - dir.y * forward.x;
                    sin *= TSMath.Sign(cross);
                    var rotated = new TSVector2(
                        forward.x * cos + forward.y * sin,
                        forward.y * cos - forward.x * sin);
                    return rotated * targetSpeed;
                }
                return TSVector2.ClampMagnitude(velocity, currentMaxSpeed);
            }

            public static TSVector2 CalculateAccelerationToReachPoint(
                TSVector2 deltaPosition,
                TSVector2 targetVelocity,
                TSVector2 currentVelocity,
                FP forwardsAcceleration,
                FP rotationSpeed,
                FP maxSpeed,
                TSVector2 forwardsVector)
            {
                CalcAccelCalls++;
                FP dist = deltaPosition.magnitude;
                if (dist <= FP.EN4)
                    return -currentVelocity;
                TSVector2 desired = deltaPosition / dist * maxSpeed;
                TSVector2 accel = (desired - currentVelocity) / (FP)0.0333f;
                FP mag = accel.magnitude;
                if (forwardsAcceleration > FP.Zero && mag > forwardsAcceleration)
                    accel = accel / mag * forwardsAcceleration;
                LastCalcAccel = accel;
                return accel;
            }
        }
    }

    public static class VectorMath
    {
        public static TSVector2 Normalize(TSVector2 v, out FP magnitude)
        {
            magnitude = v.magnitude;
            return magnitude > FP.EN4 ? v / magnitude : TSVector2.zero;
        }
    }

    /// <summary>
    /// Arena-aware navmesh clamp for Dummy 1 (ScoreBossLevel 1 / FloorId 1001001):
    /// main circular arena R = 14.725 m (Y ≈ 0.08) + south spawn corridor X ∈ [-2.0, 3.0], Z ∈ [-28.875, -14.5] (Y = 1.297).
    /// </summary>
    public class NavGraph
    {
        public static readonly FP MainArenaRadius = (FP)14.725f;
        public static readonly FP CorridorMinX = (FP)(-2.0f);
        public static readonly FP CorridorMaxX = (FP)3.0f;
        public static readonly FP CorridorMinZ = (FP)(-28.875f);
        public static readonly FP CorridorMaxZ = (FP)(-14.0f);
        public static readonly FP MainArenaY = (FP)0.08f;
        public static readonly FP CorridorY = (FP)1.297f;

        public virtual bool IsInsideArena(TSVector p)
        {
            if (p.z < CorridorMaxZ)
                return p.x >= CorridorMinX && p.x <= CorridorMaxX && p.z >= CorridorMinZ;
            return (p.x * p.x + p.z * p.z) <= MainArenaRadius * MainArenaRadius;
        }

        public virtual TSVector ClampToArena(TSVector p)
        {
            if (p.z < CorridorMaxZ && p.x >= CorridorMinX - (FP)1 && p.x <= CorridorMaxX + (FP)1)
            {
                FP cx = TSMath.Clamp(p.x, CorridorMinX, CorridorMaxX);
                FP cz = TSMath.Clamp(p.z, CorridorMinZ, CorridorMaxZ);
                return new TSVector(cx, CorridorY, cz);
            }
            FP r2 = p.x * p.x + p.z * p.z;
            FP maxR2 = MainArenaRadius * MainArenaRadius;
            if (r2 > maxR2)
            {
                FP r = FP.Sqrt(r2);
                FP s = MainArenaRadius / r;
                return new TSVector(p.x * s, MainArenaY, p.z * s);
            }
            return new TSVector(p.x, MainArenaY, p.z);
        }

        public virtual NNInfoInternal GetNearest(TSVector position, NNConstraint constraint)
            => new() { node = new GraphNode(), clampedPosition = ClampToArena(position) };
    }

    public class NavmeshBase : NavGraph
    {
        public virtual GraphNode PointOnNavmesh(TSVector position, NNConstraint constraint)
            => IsInsideArena(position) ? new GraphNode() : null;

        public virtual bool Linecast(TSVector origin, TSVector end, GraphNode hint, out GraphHitInfo hit)
        {
            hit = default;
            if (IsInsideArena(end))
                return false;
            hit.point = ClampToArena(end);
            TSVector d = end - origin;
            hit.tangent = new TSVector(-d.z, FP.Zero, d.x).normalized;
            return true;
        }
    }

    public class RecastGraph : NavmeshBase { }

    public class Path
    {
        public NNConstraint nnConstraint = NNConstraint.Default;
        public bool error { get; protected set; }
        public List<TSVector> vectorPath = new();
        public void BlockUntilCalculated() { }
        public void Claim(object o) { }
        public void Release(object o, bool silent = false) { }
    }

    public delegate void OnPathDelegate(Path p);

    public class ABPath : Path
    {
        public TSVector startPoint;
        public TSVector endPoint;

        public static ABPath Construct(TSVector start, TSVector end, OnPathDelegate callback = null)
        {
            var p = new ABPath { startPoint = start, endPoint = end };
            p.vectorPath.Add(start);
            p.vectorPath.Add(end);
            callback?.Invoke(p);
            return p;
        }
    }

    public abstract class RichPathPart
    {
        public abstract void OnEnterPool();
    }

    public class RichSpecial : RichPathPart
    {
        public override void OnEnterPool() { }
    }

    public class RichFunnel : RichPathPart
    {
        public TSVector ExactEnd { get; set; }
        public TSVector ExactStart { get; set; }
        public bool CheckForNextPart { get; set; }
        public TSVector Update(TSVector position, List<TSVector> buffer, int numCorners, out bool lastCorner, out bool requiresRepath)
        {
            buffer?.Clear();
            buffer?.Add(ExactEnd);
            lastCorner = true;
            requiresRepath = false;
            return ExactEnd;
        }
        public override void OnEnterPool() { }
    }

    public class RichPath
    {
        private int _currentPart;
        private readonly List<RichPathPart> _parts = new();
        public Seeker seeker;
        public TSVector Endpoint { get; private set; }
        public bool CompletedAllParts => _currentPart >= _parts.Count;
        public bool IsLastPart => _currentPart == _parts.Count - 1;

        public void Clear()
        {
            for (int i = 0; i < _parts.Count; i++)
                _parts[i]?.OnEnterPool();
            _parts.Clear();
            _currentPart = 0;
        }

        public void Initialize(Seeker seeker, Path path, bool mergePartEndpoints, bool simplificationMode)
        {
            Clear();
            this.seeker = seeker;
            if (path is ABPath ab)
            {
                Endpoint = ab.endPoint;
                _parts.Add(new RichFunnel { ExactStart = ab.startPoint, ExactEnd = ab.endPoint });
            }
            else if (path != null && path.vectorPath != null && path.vectorPath.Count > 0)
            {
                Endpoint = path.vectorPath[path.vectorPath.Count - 1];
                _parts.Add(new RichFunnel { ExactStart = path.vectorPath[0], ExactEnd = Endpoint });
            }
            _currentPart = 0;
        }

        public void NextPart()
        {
            _currentPart++;
        }

        public RichPathPart GetCurrentPart()
        {
            return (_currentPart >= 0 && _currentPart < _parts.Count) ? _parts[_currentPart] : null;
        }
    }

    public class Seeker : VersionedMonoBehaviour
    {
        public OnPathDelegate pathCallback;
        public Path StartPath(TSVector start, TSVector end)
            => StartPath(start, end, null, (GraphMask)(-1));
        public Path StartPath(TSVector start, TSVector end, OnPathDelegate callback)
            => StartPath(start, end, callback, (GraphMask)(-1));
        public Path StartPath(TSVector start, TSVector end, OnPathDelegate callback, GraphMask graphMask)
        {
            var p = ABPath.Construct(start, end, p2 =>
            {
                callback?.Invoke(p2);
                pathCallback?.Invoke(p2);
            });
            return p;
        }
        public Path StartPath(Path p, OnPathDelegate callback = null)
            => StartPath(p, callback, (GraphMask)(-1));
        public Path StartPath(Path p, OnPathDelegate callback, GraphMask graphMask)
        {
            callback?.Invoke(p);
            pathCallback?.Invoke(p);
            return p;
        }
        public void CancelCurrentPathRequest(bool pool = true) { }
        public bool IsDone() => true;
    }

    public abstract class AIBase : VersionedMonoBehaviour
    {
        public Util.IMovementPlane movementPlane = Util.SimpleMovementPlane.XZ;
        protected TSQuaternion simulatedRotation = TSQuaternion.identity;
        protected TSVector simulatedPosition;
        protected TSVector accumulatedMovementDelta;
        protected TSVector2 velocity2D;
        protected FP verticalVelocity;
        protected Seeker seeker;
        protected Transform tr;
        protected RVO.RVOController rvoController;
        protected TSVector prevPosition1;
        protected TSVector prevPosition2;
        protected bool waitingForPathCalculation;
        protected FP lastRepath;
        public bool updatePosition = true;
        public bool updateRotation = true;
        protected bool usingGravity { get; set; }
        public TSVector gravity = TSVector.zero;
        public LayerMask groundMask;
        public FP radius = (FP)0.5f;
        public FP height = (FP)2.0f;
        public FP _maxSpeed = (FP)6.0f;
        public FP maxSpeed { get => _maxSpeed; set => _maxSpeed = value; }
        public bool canMove = true;
        public bool canSearch = true;
        public bool enableRotation = true;
        public TSVector destination { get; set; } = new TSVector(FP.PositiveInfinity, FP.PositiveInfinity, FP.PositiveInfinity);
        public bool isStopped { get; set; }
        public Action onSearchPath { get; set; }
        public TSVector velocity { get; protected set; }
        public TSVector position => updatePosition && tr != null
            ? new TSVector(FP.FromFloat(tr.position.x), FP.FromFloat(tr.position.y), FP.FromFloat(tr.position.z))
            : simulatedPosition;
        public TSQuaternion rotation => updateRotation && tr != null
            ? new TSQuaternion(FP.FromFloat(tr.rotation.x), FP.FromFloat(tr.rotation.y), FP.FromFloat(tr.rotation.z), FP.FromFloat(tr.rotation.w))
            : simulatedRotation;
        public virtual bool reachedDestination =>
            (simulatedPosition - destination).sqrMagnitude < (FP)0.04f;

        private bool _pathCallbackRegistered;

        public virtual void FindComponents()
        {
            tr = transform;
            if (seeker == null)
                seeker = GetComponent<Seeker>() ?? gameObject.AddComponent<Seeker>();
            if (rvoController == null)
                rvoController = GetComponent<RVO.RVOController>();
        }

        protected virtual void OnEnable()
        {
            FindComponents();
            if (tr != null)
            {
                simulatedPosition = new TSVector(FP.FromFloat(tr.position.x), FP.FromFloat(tr.position.y), FP.FromFloat(tr.position.z));
                prevPosition1 = prevPosition2 = simulatedPosition;
                var q = tr.rotation;
                if (q.x == 0f && q.y == 0f && q.z == 0f && q.w == 0f)
                    simulatedRotation = TSQuaternion.identity;
                else
                    simulatedRotation = new TSQuaternion(FP.FromFloat(q.x), FP.FromFloat(q.y), FP.FromFloat(q.z), FP.FromFloat(q.w));
            }
            if (seeker != null && !_pathCallbackRegistered)
            {
                seeker.pathCallback += OnPathComplete;
                _pathCallbackRegistered = true;
            }
        }

        protected virtual void OnDisable()
        {
            if (seeker != null && _pathCallbackRegistered)
            {
                seeker.pathCallback -= OnPathComplete;
                _pathCallbackRegistered = false;
            }
        }

        protected virtual void Start()
        {
            FindComponents();
        }

        protected virtual void Update() { }
        protected virtual void FixedUpdate() { }

        public virtual TSVector GetFeetPosition() => simulatedPosition;

        protected virtual void CalculatePathRequestEndpoints(out TSVector start, out TSVector end)
        {
            start = GetFeetPosition();
            end = destination;
        }

        public virtual void SearchPath()
        {
            if (destination.x == FP.PositiveInfinity) return;
            FindComponents();
            onSearchPath?.Invoke();
            waitingForPathCalculation = true;
            seeker.CancelCurrentPathRequest();
            CalculatePathRequestEndpoints(out var start, out var end);
            seeker.StartPath(start, end).BlockUntilCalculated();
        }

        protected abstract void OnPathComplete(Path newPath);
        protected abstract void ClearPath();
        protected abstract void MovementUpdateInternal(FP deltaTime, out TSVector nextPosition, out TSQuaternion nextRotation);

        public virtual void SetPath(Path path)
        {
            if (path == null)
            {
                ClearPath();
            }
            else
            {
                waitingForPathCalculation = false;
                OnPathComplete(path);
            }
        }

        public static int MovementUpdateCalls;
        public static int FinalMovementCalls;
        public static TSVector LastFinalNextPos;
        public static TSVector2 LastFinalVel2D;

        public void MovementUpdate(FP deltaTime, out TSVector nextPosition, out TSQuaternion nextRotation)
        {
            MovementUpdateCalls++;
            MovementUpdateInternal(deltaTime, out nextPosition, out nextRotation);
        }

        public void Move(TSVector deltaPosition)
        {
            accumulatedMovementDelta += deltaPosition;
        }

        public virtual void FinalizeMovement(TSVector nextPosition, TSQuaternion nextRotation)
        {
            if (enableRotation)
                FinalizeRotation(nextRotation);
            simulatedPosition = nextPosition + accumulatedMovementDelta;
            accumulatedMovementDelta = TSVector.zero;
            UpdateVelocity();
        }

        protected void FinalizeRotation(TSQuaternion nextRotation)
        {
            simulatedRotation = nextRotation;
            if (updateRotation && tr != null)
                tr.rotation = new Quaternion(nextRotation.x.AsFloat(), nextRotation.y.AsFloat(), nextRotation.z.AsFloat(), nextRotation.w.AsFloat());
        }

        protected TSVector RaycastPosition(TSVector position, FP lastElevation) => position;

        protected virtual TSVector ClampToNavmesh(TSVector position, out bool positionChanged)
        {
            var graph = AstarPath.active?.data?.recastGraph;
            if (graph == null)
            {
                positionChanged = false;
                return position;
            }
            var clamped = graph.ClampToArena(position);
            positionChanged = (clamped - position).sqrMagnitude > FP.EN4;
            return clamped;
        }

        protected void UpdateVelocity()
        {
            var plane = movementPlane ?? Util.SimpleMovementPlane.XZ;
            velocity = plane.ToWorld(velocity2D, FP.Zero);
            if (updatePosition && tr != null)
                tr.position = new Vector3(simulatedPosition.x.AsFloat(), simulatedPosition.y.AsFloat(), simulatedPosition.z.AsFloat());
        }

        protected TSQuaternion SimulateRotationTowards(TSVector2 direction, FP maxDegrees)
        {
            if (direction.LengthSquared() <= FP.EN4)
                return simulatedRotation;
            TSVector dir3 = new TSVector(direction.x, FP.Zero, direction.y);
            TSQuaternion targetRot = TSQuaternion.LookRotation(dir3);
            if (maxDegrees <= FP.Zero)
                return simulatedRotation;
            return TSQuaternion.RotateTowards(simulatedRotation, targetRot, maxDegrees);
        }

        public virtual void Teleport(TSVector newPosition, bool clearPath = true)
        {
            simulatedPosition = prevPosition1 = prevPosition2 = newPosition;
            velocity2D = TSVector2.zero;
            if (clearPath) ClearPath();
            if (tr != null)
                tr.position = new Vector3(newPosition.x.AsFloat(), newPosition.y.AsFloat(), newPosition.z.AsFloat());
        }
    }

    public class RichAI : AIBase
    {
        public FP acceleration = (FP)20.0f;
        public FP rotationSpeed = (FP)360.0f;
        public FP endReachedDistance = (FP)0.2f;
        public FP slowdownTime = (FP)0.5f;
        public bool slowWhenNotFacingTarget = true;
        public Func<RichSpecial, IEnumerator> onTraverseOffMeshLink;
        protected readonly RichPath richPath = new();
        protected bool delayUpdatePath;
        protected bool lastCorner;
        protected FP distanceToSteeringTarget;
        public bool traversingOffMeshLink { get; protected set; }
        public TSVector steeringTarget { get; protected set; }
        public bool reachedEndOfPath => richPath.CompletedAllParts || reachedDestination;
        public bool hasPath => richPath.GetCurrentPart() != null;
        public bool pathPending => waitingForPathCalculation;

        public void GetRemainingPath(List<TSVector> buffer, out bool stale)
        {
            stale = false;
            if (buffer == null) return;
            buffer.Clear();
            buffer.Add(position);
            var part = richPath.GetCurrentPart();
            if (part is RichFunnel fn)
                buffer.Add(fn.ExactEnd);
            else if (destination.x != FP.PositiveInfinity)
                buffer.Add(destination);
        }

        protected override void OnPathComplete(Path p)
        {
            waitingForPathCalculation = false;
            if (p == null) return;
            if (!p.error)
            {
                FindComponents();
                richPath.Initialize(seeker, p, true, false);
            }
        }

        protected override TSVector ClampToNavmesh(TSVector position, out bool positionChanged)
            => base.ClampToNavmesh(position, out positionChanged);

        protected TSVector ClampToNavmesh(TSVector position)
        {
            ClampToNavmesh(position, out _);
            return position;
        }

        private bool ClampToNavmeshInternal(ref TSVector position)
        {
            position = ClampToNavmesh(position, out bool changed);
            return changed;
        }

        protected override void OnDisable()
        {
            ClearPath();
        }

        protected override void ClearPath()
        {
            richPath.Clear();
        }

        protected void NextPart()
        {
            richPath.NextPart();
        }

        protected virtual void OnTargetReached() { }

        protected virtual IEnumerator TraverseSpecial(RichSpecial link)
        {
            yield break;
        }

        protected IEnumerator TraverseOffMeshLinkFallback(RichSpecial link)
        {
            yield break;
        }

        protected void TraverseFunnel(RichFunnel fn, FP deltaTime, out TSVector nextPosition, out TSQuaternion nextRotation)
        {
            var plane = movementPlane ?? Util.SimpleMovementPlane.XZ;
            TSVector target = fn.ExactEnd;
            steeringTarget = target;
            TSVector2 pos2 = plane.ToPlane(simulatedPosition);
            TSVector2 toTarget = plane.ToPlane(target) - pos2;
            FP dist = toTarget.magnitude;
            distanceToSteeringTarget = dist;
            if (dist <= endReachedDistance)
            {
                velocity2D = TSVector2.zero;
                richPath.NextPart();
                OnTargetReached();
                nextPosition = simulatedPosition;
                nextRotation = simulatedRotation;
                return;
            }
            TSVector2 dir = toTarget / dist;
            TSVector2 desiredVel = dir * maxSpeed;
            TSVector2 accel = Util.MovementUtilities.CalculateAccelerationToReachPoint(
                toTarget, desiredVel, velocity2D, acceleration, rotationSpeed, maxSpeed,
                plane.ToPlane(simulatedRotation * TSVector.forward));
            velocity2D += accel * deltaTime;
            FP distanceToEndOfPath = distanceToSteeringTarget + TSVector.Distance(steeringTarget, fn.ExactEnd);
            FP slowdownDist = maxSpeed * slowdownTime;
            FP slowdownFactor = distanceToEndOfPath < slowdownDist && slowdownDist > FP.Zero
                ? TSMath.Sqrt(distanceToEndOfPath / slowdownDist)
                : FP.One;
            FinalMovement(simulatedPosition, deltaTime, distanceToEndOfPath, slowdownFactor, out nextPosition, out nextRotation);
        }

        protected void FinalMovement(TSVector position3D, FP deltaTime, FP distanceToEndOfPath, FP slowdownFactor, out TSVector nextPosition, out TSQuaternion nextRotation)
        {
            FinalMovementCalls++;
            var plane = movementPlane ?? Util.SimpleMovementPlane.XZ;
            TSVector2 forward = plane.ToPlane(simulatedRotation * TSVector.forward);
            velocity2D = Util.MovementUtilities.ClampVelocity(
                velocity2D,
                maxSpeed,
                slowdownFactor,
                slowWhenNotFacingTarget && enableRotation,
                forward);
            TSVector delta = plane.ToWorld(velocity2D * deltaTime, FP.Zero);
            nextPosition = position3D + delta;
            LastFinalNextPos = nextPosition;
            LastFinalVel2D = velocity2D;
            if (velocity2D.LengthSquared() > FP.EN4)
                nextRotation = SimulateRotationTowards(velocity2D, rotationSpeed * deltaTime);
            else
                nextRotation = simulatedRotation;
        }

        public static int RichAIMovUpdCalls;

        protected override void MovementUpdateInternal(FP deltaTime, out TSVector nextPosition, out TSQuaternion nextRotation)
        {
            RichAIMovUpdCalls++;
            var part = richPath.GetCurrentPart();
            if (part is RichFunnel fn && !isStopped)
            {
                TraverseFunnel(fn, deltaTime, out nextPosition, out nextRotation);
            }
            else
            {
                velocity2D -= TSVector2.ClampMagnitude(velocity2D, acceleration * deltaTime);
                FinalMovement(simulatedPosition, deltaTime, (FP)9999, FP.One, out nextPosition, out nextRotation);
                steeringTarget = nextPosition;
            }
        }
    }

    public class AstarData
    {
        public RecastGraph recastGraph { get; set; } = new();
    }

    public class NavmeshUpdates
    {
        public FP updateInterval = (FP)0.25f;
        public void ForceUpdate() { }
        public void ResetLastUpdateTime() { }
    }

    namespace RVO
    {
        public enum MovementPlane
        {
            XZ = 0,
            XY = 1
        }

        public interface IAgent
        {
            TSVector2 Position { get; set; }
            FP ElevationCoordinate { get; set; }
            TSVector2 CalculatedTargetPoint { get; }
            FP CalculatedSpeed { get; }
            FP Radius { get; set; }
            FP Height { get; set; }
            FP MaxNeighbours { get; set; }
            FP NeighbourDist { get; set; }
            FP AgentTimeHorizon { get; set; }
            FP ObstacleTimeHorizon { get; set; }
            bool Locked { get; set; }
            FP Priority { get; set; }
            void SetTarget(TSVector2 targetPoint, FP desiredSpeed, FP maxSpeed);
            void SetCollisionNormal(TSVector2 normal);
            void ForceSetVelocity(TSVector2 velocity);
        }

        public class SimpleAgent : IAgent
        {
            public TSVector2 Position { get; set; }
            public FP ElevationCoordinate { get; set; }
            public TSVector2 CalculatedTargetPoint { get; private set; }
            public FP CalculatedSpeed { get; private set; }
            public FP Radius { get; set; } = (FP)0.5f;
            public FP Height { get; set; } = (FP)2.0f;
            public FP MaxNeighbours { get; set; } = (FP)10;
            public FP NeighbourDist { get; set; } = (FP)5;
            public FP AgentTimeHorizon { get; set; } = (FP)1;
            public FP ObstacleTimeHorizon { get; set; } = (FP)1;
            public bool Locked { get; set; }
            public FP Priority { get; set; } = (FP)0.5f;

            public void SetTarget(TSVector2 targetPoint, FP desiredSpeed, FP maxSpeed)
            {
                CalculatedTargetPoint = targetPoint;
                CalculatedSpeed = TSMath.Min(desiredSpeed, maxSpeed);
            }
            public void SetCollisionNormal(TSVector2 normal) { }
            public void ForceSetVelocity(TSVector2 velocity) => CalculatedSpeed = velocity.magnitude;
        }

        public class Simulator
        {
            private readonly List<IAgent> _agents = new();
            public FP DesiredDeltaTime { get; set; } = (FP)0.0333f;
            public IAgent AddAgent(TSVector2 position, FP elevationCoordinate)
            {
                var a = new SimpleAgent { Position = position, ElevationCoordinate = elevationCoordinate };
                _agents.Add(a);
                return a;
            }
            public void RemoveAgent(IAgent agent) => _agents.Remove(agent);
            public void Update() { }
        }

        public class RVOController : VersionedMonoBehaviour
        {
            public FP radius = (FP)0.5f;
            public FP height = (FP)2.0f;
            public bool locked;
            public FP priority = (FP)0.5f;
            public MovementPlane movementPlane { get; protected set; } = MovementPlane.XZ;
            public IAgent rvoAgent { get; protected set; } = new SimpleAgent();
            public void SetTarget(TSVector target, FP speed, FP maxSpeed)
                => rvoAgent.SetTarget(new TSVector2(target.x, target.z), speed, maxSpeed);
            public void Move(TSVector vel)
                => rvoAgent.ForceSetVelocity(To2D(vel));
            public void SetCollisionNormal(TSVector normal)
                => rvoAgent.SetCollisionNormal(To2D(normal));
            public TSVector2 To2D(TSVector p) => To2D(p, out _);
            public TSVector2 To2D(TSVector p, out FP elevation)
            {
                if (movementPlane == MovementPlane.XY)
                {
                    elevation = p.z;
                    return new TSVector2(p.x, p.y);
                }
                elevation = p.y;
                return new TSVector2(p.x, p.z);
            }
            public TSVector To3D(TSVector2 p, FP elevationCoordinate)
                => movementPlane == MovementPlane.XY
                    ? new TSVector(p.x, p.y, elevationCoordinate)
                    : new TSVector(p.x, elevationCoordinate, p.y);
            public TSVector CalculateMovementDelta(TSVector position, FP deltaTime)
            {
                TSVector2 delta = rvoAgent.CalculatedTargetPoint - new TSVector2(position.x, position.z);
                FP d = delta.magnitude;
                if (d <= FP.EN4) return TSVector.zero;
                FP step = TSMath.Min(d, rvoAgent.CalculatedSpeed * deltaTime);
                return new TSVector(delta.x / d * step, FP.Zero, delta.y / d * step);
            }
        }

        public class RVOSimulator : VersionedMonoBehaviour
        {
            public static RVOSimulator active { get; set; }
            private readonly Simulator _sim = new();
            public Simulator GetSimulator() => _sim;
        }
    }
}

public class AstarPath : MonoBehaviour
{
    public static AstarPath active;
    public Pathfinding.AstarData data = new();
    public FP maxNearestNodeDistance = (FP)100;
    public Pathfinding.NavmeshUpdates navmeshUpdates = new();
    public Pathfinding.NavGraph[] graphs => new Pathfinding.NavGraph[] { data.recastGraph };

    protected void Awake()
    {
        if (active == null) active = this;
    }

    public Pathfinding.NNInfo GetNearest(TSVector position, Pathfinding.NNConstraint constraint)
    {
        var clamped = data.recastGraph.ClampToArena(position);
        return new Pathfinding.NNInfo { node = new Pathfinding.GraphNode(), position = clamped };
    }

    public static void StartPath(Pathfinding.Path path, bool pushToFront = false)
    {
        if (path is Pathfinding.ABPath ab)
        {
            ab.vectorPath.Clear();
            ab.vectorPath.Add(ab.startPoint);
            ab.vectorPath.Add(ab.endPoint);
        }
    }

    public void Scan(Pathfinding.NavGraph graphToScan = null) { }
    public void FlushGraphUpdates() { }
    public void FlushWorkItems() { }
}
