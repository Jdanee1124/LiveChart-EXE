using System;
using System.Collections;
using System.Collections.Generic;

namespace LineChart.Services
{
    /// <summary>
    /// 定长环形缓冲区：追加与裁剪都不搬移数组，只移动头指针。
    ///
    /// 【为什么需要】：实时波形要长期保留最近 N 个点。普通 List 在满载后每来一个新点，
    /// 都要用 RemoveRange(0, n) 把整个数组整体前移一遍，10 万点时每次要搬移几十万个元素。
    /// 环形缓冲区把“丢弃最老的数据”变成移动一个整数下标，代价与点数无关。
    ///
    /// 【下标语义】：逻辑下标 0 永远是最老的一个元素，Count-1 是最新的元素，与 List 完全一致，
    /// 因此渲染、回放、导出等按下标访问的代码不需要任何改动。
    /// </summary>
    public sealed class RingBuffer<T> : IReadOnlyList<T>
    {
        private readonly T[] _items;
        private int _head;   // 最老元素所在的物理下标
        private int _count;  // 当前有效元素个数

        public RingBuffer(int capacity)
        {
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "容量必须大于 0");
            }

            _items = new T[capacity];
        }

        // 容量（创建后固定）
        public int Capacity => _items.Length;

        // 当前元素个数
        public int Count => _count;

        /// <summary>
        /// 按逻辑下标读取：0 是最老的元素，Count-1 是最新的元素
        /// </summary>
        public T this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index), $"下标 {index} 超出范围（当前 {_count} 个元素）");
                }

                int physical = _head + index;
                if (physical >= _items.Length) physical -= _items.Length;
                return _items[physical];
            }
        }

        /// <summary>
        /// 追加一个元素。容量已满时覆盖最老的元素（头指针前移），不搬移数组
        /// </summary>
        public void Add(T item)
        {
            if (_count < _items.Length)
            {
                int physical = _head + _count;
                if (physical >= _items.Length) physical -= _items.Length;
                _items[physical] = item;
                _count++;
                return;
            }

            _items[_head] = item;
            _head++;
            if (_head == _items.Length) _head = 0;
        }

        /// <summary>
        /// 丢弃最老的 count 个元素（只移动头指针），返回实际丢弃的个数
        /// </summary>
        public int TrimOldest(int count)
        {
            int n = Math.Clamp(count, 0, _count);

            _head += n;
            if (_head >= _items.Length) _head -= _items.Length;
            _count -= n;

            return n;
        }

        /// <summary>
        /// 清空全部元素（引用类型元素同时释放引用）
        /// </summary>
        public void Clear()
        {
            Array.Clear(_items, 0, _items.Length);
            _head = 0;
            _count = 0;
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < _count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
