using System;
using UnityEngine;

public abstract class Singleton<T> where T : class, new()
{
    protected static T g_instance;

    protected Singleton() { }

    public static T Instance => g_instance ?? (g_instance = Activator.CreateInstance<T>());

    public static void ClearInstanceForReset() => g_instance = null;
}

public abstract class SceneSingleton<T> : MonoBehaviour where T : SceneSingleton<T>
{
    protected static T g_instance;

    public static T Instance => g_instance;

    protected virtual void Awake()
    {
        if (g_instance != null)
        {
            Debug.LogError(typeof(T) + " more than one!");
            return;
        }
        g_instance = this as T;
    }

    protected virtual void OnDestroy()
    {
        if (g_instance == this)
            g_instance = null;
    }

    public static void ClearInstanceForReset() => g_instance = null;
}

public abstract class MonoSingleton<T> : MonoBehaviour where T : MonoSingleton<T>
{
    protected static T g_instance;

    protected virtual void Awake()
    {
        g_instance = this as T;
    }

    protected virtual void OnDestroy()
    {
        g_instance = null;
    }

    public static T Instance
    {
        get
        {
            if (g_instance == null)
            {
                var objs = FindObjectsByType<T>(FindObjectsSortMode.None);
                if (objs.Length == 1)
                {
                    g_instance = objs[0];
                }
                else if (objs.Length >= 2)
                {
                    Debug.LogError(typeof(T) + " more than one!");
                    g_instance = objs[0];
                }
            }
            return g_instance;
        }
    }

    public static void ClearInstanceForReset() => g_instance = null;
}
