using System;
using System.Collections;
using System.Collections.Generic;

namespace Unity.Collections
{
    public enum Allocator { Invalid = 0, None = 1, Temp = 2, TempJob = 3, Persistent = 4, AudioKernel = 5, FirstUserIndex = 64 }
    public enum NativeArrayOptions { UninitializedMemory = 0, ClearMemory = 1 }

    // Managed backing for the Unity collection API used by headless runtime dependencies.
    public struct NativeArray<T> : IDisposable, IEnumerable<T>, IEquatable<NativeArray<T>> where T : struct
    {
        private T[] _items;
        private int _offset;
        private int _length;

        public NativeArray(int length, Allocator allocator, NativeArrayOptions options = NativeArrayOptions.ClearMemory)
        {
            _items = new T[length];
            _offset = 0;
            _length = length;
        }

        public NativeArray(T[] array, Allocator allocator)
        {
            _items = (T[])array.Clone();
            _offset = 0;
            _length = array.Length;
        }

        public int Length => _length;
        public bool IsCreated => _items != null;
        public T this[int index]
        {
            get { CheckIndex(index); return _items[_offset + index]; }
            set { CheckIndex(index); _items[_offset + index] = value; }
        }

        private void CheckIndex(int index)
        {
            if (_items == null) throw new ObjectDisposedException(nameof(NativeArray<T>));
            if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException();
        }

        public void Dispose() { _items = null; _offset = 0; _length = 0; }
        public void CopyFrom(NativeArray<T> source) => Copy(source, this);
        public T[] ToArray() { var result = new T[_length]; if (_length > 0) Array.Copy(_items, _offset, result, 0, _length); return result; }
        public NativeArray<T> GetSubArray(int start, int length)
        {
            if (_items == null) throw new ObjectDisposedException(nameof(NativeArray<T>));
            if (start < 0 || length < 0 || start > _length - length) throw new ArgumentOutOfRangeException();
            return new NativeArray<T> { _items = _items, _offset = _offset + start, _length = length };
        }
        public Enumerator GetEnumerator() => new(ref this);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool Equals(NativeArray<T> other) => ReferenceEquals(_items, other._items) && _offset == other._offset && _length == other._length;
        public override bool Equals(object obj) => obj is NativeArray<T> other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(_items, _offset, _length);

        public static void Copy(NativeArray<T> src, NativeArray<T> dst) => Copy(src, 0, dst, 0, src.Length);
        public static void Copy(T[] src, NativeArray<T> dst) => Copy(src, 0, dst, 0, src.Length);
        public static void Copy(NativeArray<T> src, NativeArray<T> dst, int length) => Copy(src, 0, dst, 0, length);
        public static void Copy(NativeArray<T> src, T[] dst, int length) => Copy(src, 0, dst, 0, length);
        public static void Copy(NativeArray<T> src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            ValidateRange(src, srcIndex, length); ValidateRange(dst, dstIndex, length);
            Array.Copy(src._items, src._offset + srcIndex, dst._items, dst._offset + dstIndex, length);
        }
        public static void Copy(T[] src, int srcIndex, NativeArray<T> dst, int dstIndex, int length)
        {
            ValidateRange(dst, dstIndex, length); Array.Copy(src, srcIndex, dst._items, dst._offset + dstIndex, length);
        }
        public static void Copy(NativeArray<T> src, int srcIndex, T[] dst, int dstIndex, int length)
        {
            ValidateRange(src, srcIndex, length); Array.Copy(src._items, src._offset + srcIndex, dst, dstIndex, length);
        }
        private static void ValidateRange(NativeArray<T> array, int index, int length)
        {
            if (!array.IsCreated) throw new ObjectDisposedException(nameof(NativeArray<T>));
            if (index < 0 || length < 0 || index > array.Length - length) throw new ArgumentOutOfRangeException();
        }

        public struct Enumerator : IEnumerator<T>
        {
            private readonly NativeArray<T> _array;
            private int _index;
            public Enumerator(ref NativeArray<T> array) { _array = array; _index = -1; }
            public T Current => _array[_index];
            object IEnumerator.Current => Current;
            public bool MoveNext() => ++_index < _array.Length;
            public void Reset() => _index = -1;
            public void Dispose() { }
        }
    }
}
