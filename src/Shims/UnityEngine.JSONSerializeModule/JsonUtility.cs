using Newtonsoft.Json;

namespace UnityEngine
{
    public static class JsonUtility
    {
        public static T FromJson<T>(string json)
            => string.IsNullOrEmpty(json) ? default : JsonConvert.DeserializeObject<T>(json);

        public static string ToJson(object obj)
            => obj == null ? string.Empty : JsonConvert.SerializeObject(obj);
    }
}
