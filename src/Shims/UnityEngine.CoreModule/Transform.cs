using System;
using System.Collections;
using System.Collections.Generic;

namespace UnityEngine
{
    public class Transform : Component, IEnumerable
    {
        private Transform _parent;
        private readonly List<Transform> _children = new();
        private Vector3 _localPosition = Vector3.zero;
        private Quaternion _localRotation = Quaternion.identity;
        private Vector3 _localScale = Vector3.one;

        public Transform parent
        {
            get => _parent;
            set => SetParent(value, worldPositionStays: true);
        }

        public Transform root
        {
            get
            {
                var r = this;
                while (r._parent != null) r = r._parent;
                return r;
            }
        }

        public int childCount => _children.Count;

        public Vector3 localPosition
        {
            get => _localPosition;
            set => _localPosition = value;
        }

        public Quaternion localRotation
        {
            get => _localRotation;
            set => _localRotation = value;
        }

        public Vector3 localScale
        {
            get => _localScale;
            set => _localScale = value;
        }

        public Vector3 localEulerAngles
        {
            get => _localRotation.eulerAngles;
            set => _localRotation = Quaternion.Euler(value);
        }

        public Vector3 position
        {
            get => _parent == null ? _localPosition : _parent.TransformPoint(_localPosition);
            set => _localPosition = _parent == null ? value : _parent.InverseTransformPoint(value);
        }

        public Quaternion rotation
        {
            get => _parent == null ? _localRotation : _parent.rotation * _localRotation;
            set => _localRotation = _parent == null ? value : Quaternion.Inverse(_parent.rotation) * value;
        }

        public Vector3 eulerAngles
        {
            get => rotation.eulerAngles;
            set => rotation = Quaternion.Euler(value);
        }

        public Vector3 lossyScale
        {
            get
            {
                if (_parent == null) return _localScale;
                var ps = _parent.lossyScale;
                return new Vector3(ps.x * _localScale.x, ps.y * _localScale.y, ps.z * _localScale.z);
            }
        }

        public Vector3 forward
        {
            get => rotation * Vector3.forward;
            set => rotation = Quaternion.LookRotation(value);
        }

        public Vector3 right => rotation * Vector3.right;
        public Vector3 up => rotation * Vector3.up;

        public Matrix4x4 localToWorldMatrix => Matrix4x4.TRS(position, rotation, lossyScale);

        public void SetParent(Transform p) => SetParent(p, worldPositionStays: true);

        public void SetParent(Transform p, bool worldPositionStays)
        {
            if (ReferenceEquals(_parent, p)) return;
            Vector3 wp = position;
            Quaternion wr = rotation;

            if (_parent != null)
                _parent._children.Remove(this);
            else if (gameObject != null)
                gameObject._scene.UnregisterRootInternal(gameObject);

            _parent = p;

            if (_parent != null)
                _parent._children.Add(this);
            else if (gameObject != null)
                gameObject._scene.RegisterRootInternal(gameObject);

            if (worldPositionStays)
            {
                position = wp;
                rotation = wr;
            }
        }

        public void SetPositionAndRotation(Vector3 pos, Quaternion rot)
        {
            position = pos;
            rotation = rot;
        }

        public void SetLocalPositionAndRotation(Vector3 pos, Quaternion rot)
        {
            _localPosition = pos;
            _localRotation = rot;
        }

        public void Rotate(Vector3 eulers)
        {
            _localRotation = _localRotation * Quaternion.Euler(eulers);
        }

        public void LookAt(Transform target)
        {
            if (target == null) return;
            Vector3 dir = target.position - position;
            if (dir.sqrMagnitude > 1e-12f)
                rotation = Quaternion.LookRotation(dir);
        }

        public Vector3 TransformPoint(Vector3 point)
        {
            var scaled = new Vector3(point.x * _localScale.x, point.y * _localScale.y, point.z * _localScale.z);
            var local = _localPosition + (_localRotation * scaled);
            return _parent == null ? local : _parent.TransformPoint(local);
        }

        public Vector3 InverseTransformPoint(Vector3 point)
        {
            var p = _parent == null ? point : _parent.InverseTransformPoint(point);
            var unrot = Quaternion.Inverse(_localRotation) * (p - _localPosition);
            return new Vector3(
                Mathf.Abs(_localScale.x) > 1e-8f ? unrot.x / _localScale.x : 0f,
                Mathf.Abs(_localScale.y) > 1e-8f ? unrot.y / _localScale.y : 0f,
                Mathf.Abs(_localScale.z) > 1e-8f ? unrot.z / _localScale.z : 0f);
        }

        public Vector3 InverseTransformDirection(Vector3 direction)
            => Quaternion.Inverse(rotation) * direction;

        public Transform GetChild(int index) => _children[index];

        public int GetSiblingIndex()
            => _parent == null ? 0 : _parent._children.IndexOf(this);

        public bool IsChildOf(Transform p)
        {
            var cur = this;
            while (cur != null)
            {
                if (ReferenceEquals(cur, p)) return true;
                cur = cur._parent;
            }
            return false;
        }

        public Transform Find(string n)
        {
            if (string.IsNullOrEmpty(n)) return this;
            int slash = n.IndexOf('/');
            string head = slash >= 0 ? n.Substring(0, slash) : n;
            string tail = slash >= 0 ? n.Substring(slash + 1) : null;
            for (int i = 0; i < _children.Count; i++)
            {
                var c = _children[i];
                if (c.gameObject.name == head)
                    return tail == null ? c : c.Find(tail);
            }
            return null;
        }

        public IEnumerator GetEnumerator() => _children.GetEnumerator();
    }
}
