namespace UnityEngine
{
    public class Shader : Object
    {
        // IDs are only used to address shader properties within this process.
        public static int PropertyToID(string name)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in name ?? string.Empty)
                    hash = (hash ^ c) * 16777619;
                return (int)hash;
            }
        }
    }
}
