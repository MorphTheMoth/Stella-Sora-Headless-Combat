using System;
using System.Collections.Generic;
using UnityEngine;

public class Timer
{
    public enum TimerType { Dymanic = 0, Fixed = 1 }
    public delegate void TimerEvent(Timer timer);

    public TimerType type;
    public float interval;
    public int repeatCount;
    public int remainingRepeatCount;
    public bool deleteWhenComplete;
    public bool isRuning;
    public bool isLoop;
    public float lastUpdateTime;
    public TimerEvent eventCallback;
    public TimerEvent eventCompleteCallback;

    public Timer(TimerType type, float interval, int repeatCount, bool deleteWhenComplete)
    {
        this.type = type;
        this.interval = interval;
        this.repeatCount = repeatCount;
        this.remainingRepeatCount = repeatCount;
        this.deleteWhenComplete = deleteWhenComplete;
    }

    public void CreateTimerCompleteEventListener(TimerEvent cb) => eventCompleteCallback += cb;

    public void Start()
    {
        lastUpdateTime = type == TimerType.Dymanic ? Time.time : Time.fixedTime;
        isRuning = true;
        isLoop = repeatCount == 0;
        if (repeatCount == 0) deleteWhenComplete = false;
    }

    public void ReStart()
    {
        remainingRepeatCount = repeatCount;
        Start();
    }

    public void Stop() => isRuning = false;

    internal void Update(float now)
    {
        while (isRuning && interval > 0f && now - lastUpdateTime >= interval)
        {
            if (!isLoop)
            {
                remainingRepeatCount--;
                if (remainingRepeatCount <= 0)
                {
                    eventCallback?.Invoke(this);
                    eventCompleteCallback?.Invoke(this);
                    lastUpdateTime += interval;
                    if (deleteWhenComplete) TimerManager.Instance?.DeleteTimer(this);
                    else Stop();
                    return;
                }
                eventCallback?.Invoke(this);
                lastUpdateTime += interval;
            }
            else
            {
                eventCallback?.Invoke(this);
                eventCompleteCallback?.Invoke(this);
                lastUpdateTime += interval;
            }
        }
    }
}

public class TimerManager : MonoSingleton<TimerManager>
{
    private readonly List<Timer> _timers = new();
    private readonly List<Timer> _fixedTimers = new();

    public Timer CreateFixedTimer(float interval, int repeatCount = 0, bool deleteWhenComplete = true)
    {
        var t = new Timer(Timer.TimerType.Fixed, interval, repeatCount, deleteWhenComplete);
        _fixedTimers.Add(t);
        return t;
    }

    public void DeleteTimer(Timer t)
    {
        _timers.Remove(t);
        _fixedTimers.Remove(t);
    }

    public void StepFixedTimers()
    {
        float now = Time.fixedTime;
        for (int i = _fixedTimers.Count - 1; i >= 0; i--)
            _fixedTimers[i].Update(now);
    }
}
