using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

public enum EventDispatchMode { Default = 0, SingleShot = 1 }

public delegate void EventDelegate(IEvent iEvent);

public interface IEvent
{
    string type { get; set; }
    object sender { get; set; }
}

public class BaseEvent : IEvent
{
    public string type { get; set; }
    public object sender { get; set; }

    public BaseEvent(string eventType) { type = eventType; }
}

public class GeneralEvent : BaseEvent
{
    public object data { get; set; }
    public GeneralEvent(string type) : base(type) { }
    public GeneralEvent(string type, object data) : base(type) { this.data = data; }
}

public class GeneralEventWithReturnData : GeneralEvent
{
    public int returnInt { get; set; }
    public object returnData { get; set; }
    public GeneralEventWithReturnData(string type) : base(type) { }
    public GeneralEventWithReturnData(string type, object data) : base(type, data) { }
}

public interface IEventDispatcher
{
    bool AddEventListener(string eventType, EventDelegate listener);
    bool AddEventListener(string eventType, EventDelegate listener, EventDispatchMode mode);
    bool HasEventListener(string eventType, EventDelegate listener);
    bool RemoveEventListener(string eventType, EventDelegate listener);
    bool RemoveAllEventListeners();
    bool DispatchEvent(IEvent evt);
}

public class EventDispatcher : IEventDispatcher
{
    private sealed class EventListenerData
    {
        public string EventName;
        public EventDelegate Delegate;
        public EventDispatchMode Mode;
    }

    private readonly struct PendingOp
    {
        public readonly bool IsAdd;
        public readonly string EventName;
        public readonly EventDelegate Delegate;
        public readonly EventDispatchMode Mode;

        public PendingOp(bool isAdd, string eventName, EventDelegate del, EventDispatchMode mode)
        {
            IsAdd = isAdd;
            EventName = eventName;
            Delegate = del;
            Mode = mode;
        }
    }

    private sealed class EventDelegateComparer : IEqualityComparer<EventDelegate>
    {
        public static readonly EventDelegateComparer Instance = new();

        public bool Equals(EventDelegate x, EventDelegate y) => Delegate.Equals(x, y);

        public int GetHashCode(EventDelegate obj)
        {
            if (obj == null) return 0;
            int hash = obj.Method.GetHashCode();
            if (obj.Target != null)
                hash = HashCode.Combine(hash, RuntimeHelpers.GetHashCode(obj.Target));
            return hash;
        }
    }

    private readonly Dictionary<string, Dictionary<EventDelegate, EventListenerData>> _listeners = new();
    private readonly List<PendingOp> _pending = new();
    private readonly HashSet<string> _dispatchingTypes = new();
    private int _dispatchCallRC;
    public bool enabledUniquenessDispatch;

    public bool AddEventListener(string eventType, EventDelegate listener)
        => AddEventListener(eventType, listener, EventDispatchMode.Default);

    public bool AddEventListener(string eventType, EventDelegate listener, EventDispatchMode mode)
    {
        if (string.IsNullOrEmpty(eventType) || listener == null) return false;
        if (_dispatchCallRC > 0)
        {
            _pending.Add(new PendingOp(true, eventType, listener, mode));
            return true;
        }
        return InternalAdd(eventType, listener, mode);
    }

    private bool InternalAdd(string eventType, EventDelegate listener, EventDispatchMode mode)
    {
        if (!_listeners.TryGetValue(eventType, out var map))
            _listeners[eventType] = map = new Dictionary<EventDelegate, EventListenerData>(EventDelegateComparer.Instance);
        if (map.ContainsKey(listener))
        {
            Debug.LogWarning($"Duplicate event listener for {eventType}");
            return false;
        }
        map[listener] = new EventListenerData { EventName = eventType, Delegate = listener, Mode = mode };
        return true;
    }

    public bool HasEventListener(string eventType, EventDelegate listener)
    {
        if (string.IsNullOrEmpty(eventType) || listener == null) return false;
        return _listeners.TryGetValue(eventType, out var map) && map.ContainsKey(listener);
    }

    public bool RemoveEventListener(string eventType, EventDelegate listener)
    {
        if (string.IsNullOrEmpty(eventType) || listener == null) return false;
        if (_dispatchCallRC > 0)
        {
            _pending.Add(new PendingOp(false, eventType, listener, EventDispatchMode.Default));
            return true;
        }
        return InternalRemove(eventType, listener);
    }

    private bool InternalRemove(string eventType, EventDelegate listener)
    {
        if (!_listeners.TryGetValue(eventType, out var map)) return false;
        bool removed = map.Remove(listener);
        if (map.Count == 0) _listeners.Remove(eventType);
        return removed;
    }

    public bool RemoveAllEventListeners()
    {
        _listeners.Clear();
        _pending.Clear();
        return true;
    }

    public bool DispatchEvent(IEvent evt)
    {
        if (evt == null || string.IsNullOrEmpty(evt.type)) return false;
        if (enabledUniquenessDispatch && !_dispatchingTypes.Add(evt.type))
        {
            Debug.LogWarning($"Re-entrant dispatch blocked for {evt.type}");
            return false;
        }

        if (!_listeners.TryGetValue(evt.type, out var map) || map.Count == 0)
        {
            if (enabledUniquenessDispatch) _dispatchingTypes.Remove(evt.type);
            return false;
        }

        bool invoked = false;
        List<EventListenerData> singleShots = null;
        _dispatchCallRC++;
        try
        {
            foreach (var entry in map.Values)
            {
                entry.Delegate?.Invoke(evt);
                invoked = true;
                if (entry.Mode == EventDispatchMode.SingleShot)
                    (singleShots ??= new List<EventListenerData>()).Add(entry);
            }
            if (singleShots != null)
            {
                for (int i = singleShots.Count - 1; i >= 0; i--)
                    RemoveEventListener(singleShots[i].EventName, singleShots[i].Delegate);
            }
        }
        finally
        {
            _dispatchCallRC--;
            if (enabledUniquenessDispatch) _dispatchingTypes.Remove(evt.type);
            if (_dispatchCallRC == 0 && _pending.Count > 0)
            {
                for (int i = 0; i < _pending.Count; i++)
                {
                    var op = _pending[i];
                    if (op.IsAdd) InternalAdd(op.EventName, op.Delegate, op.Mode);
                    else InternalRemove(op.EventName, op.Delegate);
                }
                _pending.Clear();
            }
        }
        return invoked;
    }

    public bool DispatchEventWithData(string eventType, object sender, object data = null)
        => DispatchEvent(new GeneralEvent(eventType, data) { sender = sender });

    public bool DispatchEventWithReturnData(string eventType, object sender, object data, out int returnInt, out object returnData)
    {
        var evt = new GeneralEventWithReturnData(eventType, data) { sender = sender };
        bool res = DispatchEvent(evt);
        returnInt = evt.returnInt;
        returnData = evt.returnData;
        return res;
    }
}

public sealed class EventDispatchManager : Singleton<EventDispatchManager>, IEventDispatcher, IDisposable
{
    private readonly EventDispatcher _dispatcher = new();

    public bool AddEventListener(string eventType, EventDelegate listener, EventDispatchMode mode = EventDispatchMode.Default)
        => _dispatcher.AddEventListener(eventType, listener, mode);

    public bool AddEventListener(string eventType, EventDelegate listener)
        => _dispatcher.AddEventListener(eventType, listener, EventDispatchMode.Default);

    public bool HasEventListener(string eventType, EventDelegate listener) => _dispatcher.HasEventListener(eventType, listener);
    public bool RemoveEventListener(string eventType, EventDelegate listener) => _dispatcher.RemoveEventListener(eventType, listener);
    public bool RemoveAllEventListeners() => _dispatcher.RemoveAllEventListeners();
    public bool DispatchEvent(IEvent evt) => _dispatcher.DispatchEvent(evt);
    public bool DispatchEventWithData(string eventType, object sender, object data = null) => _dispatcher.DispatchEventWithData(eventType, sender, data);
    public bool DispatchEventWithReturnData(string eventType, object sender, object data, out int returnInt, out object returnData)
        => _dispatcher.DispatchEventWithReturnData(eventType, sender, data, out returnInt, out returnData);

    public void Dispose()
    {
        _dispatcher.RemoveAllEventListeners();
        g_instance = null;
    }
}
