using System.Collections.Generic;

namespace UnityEngine
{
    // Headless runs keep preferences in memory and never alter the game install.
    public class PlayerPrefs
    {
        private static readonly Dictionary<string, object> Values = new();

        public static void SetInt(string key, int value) => Values[key] = value;
        public static int GetInt(string key, int defaultValue) => Values.TryGetValue(key, out var value) && value is int result ? result : defaultValue;
        public static int GetInt(string key) => GetInt(key, 0);
        public static void SetFloat(string key, float value) => Values[key] = value;
        public static float GetFloat(string key, float defaultValue) => Values.TryGetValue(key, out var value) && value is float result ? result : defaultValue;
        public static float GetFloat(string key) => GetFloat(key, 0f);
        public static void SetString(string key, string value) => Values[key] = value;
        public static string GetString(string key, string defaultValue) => Values.TryGetValue(key, out var value) && value is string result ? result : defaultValue;
        public static string GetString(string key) => GetString(key, "");
        public static bool HasKey(string key) => Values.ContainsKey(key);
        public static void DeleteKey(string key) => Values.Remove(key);
        public static void DeleteAll() => Values.Clear();
        public static void Save() { }
    }
}
