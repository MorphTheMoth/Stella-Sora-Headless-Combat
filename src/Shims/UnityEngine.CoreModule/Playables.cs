using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace UnityEngine.Playables
{
    public enum PlayState
    {
        Paused = 0,
        Playing = 1,
        Delayed = 2
    }

    public enum DirectorWrapMode
    {
        Hold = 0,
        Loop = 1,
        None = 2
    }

    public enum DirectorUpdateMode
    {
        DSPClock = 0,
        GameTime = 1,
        UnscaledGameTime = 2,
        Manual = 3
    }

    public struct PlayableHandle : IEquatable<PlayableHandle>
    {
        internal IntPtr m_Handle;
        internal uint m_Version;
        private static readonly PlayableHandle m_Null = default;

        public static PlayableHandle Null => m_Null;

        public bool Equals(PlayableHandle other) => m_Handle == other.m_Handle && m_Version == other.m_Version;
        public override bool Equals(object obj) => obj is PlayableHandle h && Equals(h);
        public override int GetHashCode() => HashCode.Combine(m_Handle, m_Version);
        public static bool operator ==(PlayableHandle x, PlayableHandle y) => x.Equals(y);
        public static bool operator !=(PlayableHandle x, PlayableHandle y) => !x.Equals(y);
    }

    public interface IPlayable
    {
        PlayableHandle GetHandle();
    }

    public struct Playable : IPlayable, IEquatable<Playable>
    {
        private PlayableHandle m_Handle;
        private static readonly Playable m_NullPlayable = default;

        public static Playable Null => m_NullPlayable;

        internal Playable(PlayableHandle handle) => m_Handle = handle;

        public PlayableHandle GetHandle() => m_Handle;
        public bool Equals(Playable other) => m_Handle == other.m_Handle;
        public override bool Equals(object obj) => obj is Playable p && Equals(p);
        public override int GetHashCode() => m_Handle.GetHashCode();
    }

    public struct PlayableGraph
    {
        internal IntPtr m_Handle;
        internal uint m_Version;
    }

    public interface IPlayableAsset
    {
        Playable CreatePlayable(PlayableGraph graph, GameObject owner);
        double duration { get; }
    }

    public struct PlayableBinding
    {
        public static readonly PlayableBinding[] None = Array.Empty<PlayableBinding>();
        public static readonly double DefaultDuration = 0.0;

        private string m_StreamName;
        private Object m_SourceObject;
        private Type m_SourceBindingType;

        public string streamName { get => m_StreamName; set => m_StreamName = value; }
        public Object sourceObject { get => m_SourceObject; set => m_SourceObject = value; }
        public Type outputTargetType => m_SourceBindingType;
    }

    public abstract class PlayableAsset : ScriptableObject, IPlayableAsset
    {
        public virtual double duration => PlayableBinding.DefaultDuration;
        public virtual IEnumerable<PlayableBinding> outputs => PlayableBinding.None;
        public abstract Playable CreatePlayable(PlayableGraph graph, GameObject owner);
    }

    /// <summary>
    /// Managed runtime state backing Tier-3 UnityEngine.Playables.PlayableDirector
    /// methods patched by DummyDllHygiene so timelines progress and fire stopped events cleanly.
    /// </summary>
    public static class PlayableDirectorBridge
    {
        private sealed class DirectorState
        {
            public PlayState State = PlayState.Paused;
            public DirectorWrapMode ExtrapolationMode = DirectorWrapMode.None;
            public DirectorUpdateMode TimeUpdateMode = DirectorUpdateMode.GameTime;
            public PlayableAsset Asset;
            public double Time;
            public double InitialTime;
            public double PlaySpeed = 1.0;
            public readonly Dictionary<Object, Object> Bindings = new();
            public readonly Dictionary<string, Object> NamedBindings = new(StringComparer.Ordinal);
            public readonly List<Delegate> PlayedHandlers = new();
            public readonly List<Delegate> PausedHandlers = new();
            public readonly List<Delegate> StoppedHandlers = new();
        }

        private static readonly ConditionalWeakTable<object, DirectorState> States = new();
        private static readonly List<WeakReference<object>> ActiveDirectors = new();

        private static DirectorState GetStateObj(object director)
            => States.GetOrCreateValue(director);

        private static void TrackActive(object director)
        {
            for (int i = ActiveDirectors.Count - 1; i >= 0; i--)
            {
                if (!ActiveDirectors[i].TryGetTarget(out var target))
                    ActiveDirectors.RemoveAt(i);
                else if (ReferenceEquals(target, director))
                    return;
            }
            ActiveDirectors.Add(new WeakReference<object>(director));
        }

        private static void InvokeHandlers(List<Delegate> handlers, object director)
        {
            if (handlers.Count == 0) return;
            var snapshot = handlers.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                try { snapshot[i]?.DynamicInvoke(director); }
                catch (Exception ex) { Debug.LogError($"[PlayableDirectorBridge] callback error: {ex.InnerException?.Message ?? ex.Message}"); }
            }
        }

        public static void ClearForReset() => ActiveDirectors.Clear();

        public static void StepActive(float dt, float unscaledDt)
        {
            for (int i = ActiveDirectors.Count - 1; i >= 0; i--)
            {
                if (!ActiveDirectors[i].TryGetTarget(out var director) || director == null)
                {
                    ActiveDirectors.RemoveAt(i);
                    continue;
                }
                if (director is Object uo && uo._destroyed)
                {
                    ActiveDirectors.RemoveAt(i);
                    continue;
                }
                var st = GetStateObj(director);
                if (st.State != PlayState.Playing)
                {
                    ActiveDirectors.RemoveAt(i);
                    continue;
                }
                double step = st.TimeUpdateMode switch
                {
                    DirectorUpdateMode.UnscaledGameTime => unscaledDt,
                    DirectorUpdateMode.Manual => 0.0,
                    _ => dt
                };
                st.Time += step * st.PlaySpeed;
                double dur = st.Asset != null ? st.Asset.duration : 0.0;
                if (dur > 0.0 && st.Time >= dur)
                {
                    if (st.ExtrapolationMode == DirectorWrapMode.Loop)
                        st.Time %= dur;
                    else if (st.ExtrapolationMode == DirectorWrapMode.None)
                        Stop(director);
                    else
                        st.Time = dur;
                }
            }
        }

        public static int GetState(object director) => director == null ? (int)PlayState.Paused : (int)GetStateObj(director).State;
        public static double GetDuration(object director) => director == null ? 0.0 : (GetStateObj(director).Asset?.duration ?? 0.0);
        public static double GetTime(object director) => director == null ? 0.0 : GetStateObj(director).Time;
        public static void SetTime(object director, double value) { if (director != null) GetStateObj(director).Time = value; }
        public static double GetInitialTime(object director) => director == null ? 0.0 : GetStateObj(director).InitialTime;
        public static void SetInitialTime(object director, double value) { if (director != null) GetStateObj(director).InitialTime = value; }
        public static int GetExtrapolationMode(object director) => director == null ? (int)DirectorWrapMode.None : (int)GetStateObj(director).ExtrapolationMode;
        public static void SetExtrapolationMode(object director, int value) { if (director != null) GetStateObj(director).ExtrapolationMode = (DirectorWrapMode)value; }
        public static int GetTimeUpdateMode(object director) => director == null ? (int)DirectorUpdateMode.GameTime : (int)GetStateObj(director).TimeUpdateMode;
        public static void SetTimeUpdateMode(object director, int value) { if (director != null) GetStateObj(director).TimeUpdateMode = (DirectorUpdateMode)value; }
        public static PlayableAsset GetPlayableAsset(object director) => director == null ? null : GetStateObj(director).Asset;
        public static void SetPlayableAsset(object director, PlayableAsset asset) { if (director != null) GetStateObj(director).Asset = asset; }
        public static void SetPlaySpeed(object director, double speed) { if (director != null) GetStateObj(director).PlaySpeed = speed; }

        public static void Play(object director)
        {
            if (director == null) return;
            var st = GetStateObj(director);
            st.State = PlayState.Playing;
            TrackActive(director);
            InvokeHandlers(st.PlayedHandlers, director);
        }

        public static void Pause(object director)
        {
            if (director == null) return;
            var st = GetStateObj(director);
            if (st.State == PlayState.Paused) return;
            st.State = PlayState.Paused;
            InvokeHandlers(st.PausedHandlers, director);
        }

        public static void Resume(object director)
        {
            if (director == null) return;
            var st = GetStateObj(director);
            st.State = PlayState.Playing;
            TrackActive(director);
            InvokeHandlers(st.PlayedHandlers, director);
        }

        public static void Stop(object director)
        {
            if (director == null) return;
            var st = GetStateObj(director);
            st.State = PlayState.Paused;
            st.Time = st.InitialTime;
            InvokeHandlers(st.StoppedHandlers, director);
        }

        public static void AddPlayed(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).PlayedHandlers.Add(handler);
        }

        public static void RemovePlayed(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).PlayedHandlers.Remove(handler);
        }

        public static void AddPaused(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).PausedHandlers.Add(handler);
        }

        public static void RemovePaused(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).PausedHandlers.Remove(handler);
        }

        public static void AddStopped(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).StoppedHandlers.Add(handler);
        }

        public static void RemoveStopped(object director, Delegate handler)
        {
            if (director != null && handler != null) GetStateObj(director).StoppedHandlers.Remove(handler);
        }

        public static void SetGenericBinding(object director, Object key, Object value)
        {
            if (director == null || key == null) return;
            GetStateObj(director).Bindings[key] = value;
        }

        public static Object GetGenericBinding(object director, Object key)
        {
            if (director == null || key == null) return null;
            return GetStateObj(director).Bindings.TryGetValue(key, out var val) ? val : null;
        }

        public static bool SetNamedGenericBinding(object director, string trackName, Object binding)
        {
            if (director == null || string.IsNullOrEmpty(trackName)) return false;
            var st = GetStateObj(director);
            st.NamedBindings[trackName] = binding;
            if (st.Asset?.outputs != null)
            {
                foreach (var output in st.Asset.outputs)
                {
                    if (output.streamName == trackName && output.sourceObject != null)
                    {
                        st.Bindings[output.sourceObject] = binding;
                        return true;
                    }
                }
            }
            return true;
        }
    }
}
