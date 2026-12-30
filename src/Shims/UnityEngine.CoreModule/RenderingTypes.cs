using System;

namespace UnityEngine
{
    public class Renderer : Component
    {
        public bool enabled { get; set; } = true;
        public Material sharedMaterial { get; set; }
        public Material[] sharedMaterials { get; set; } = Array.Empty<Material>();
        public Material material { get; set; }
        public Material[] materials { get; set; } = Array.Empty<Material>();
        public Bounds bounds => default;
    }

    public class Material : Object
    {
        public string[] shaderKeywords { get; set; } = Array.Empty<string>();

        public Material() { }
        public Material(Shader shader) { }
        public Material(Material source) { }
    }

    public sealed class MaterialPropertyBlock
    {
        public MaterialPropertyBlock() { }
        public void Clear() { }
    }

    public class Gradient : IEquatable<Gradient>
    {
        public Gradient() { }
        public Color Evaluate(float time) => Color.white;
        public bool Equals(Gradient other) => ReferenceEquals(this, other);
    }
}
