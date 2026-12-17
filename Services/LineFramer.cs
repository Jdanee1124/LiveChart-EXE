using System;
using System.Collections.Generic;
using System.Text;

namespace LineChart.Services
{
    /// <summary>
    /// 报文分行器：把网络/串口“读一次拿到的一段文本”还原成一条条完整报文。
    ///
    /// 【为什么需要】：TCP 与串口都是连续字节流，不保证“对方发一次 = 本机读一次”。
    /// 读到的一段可能是一条完整报文、几条连在一起，或是一条被拆成两半。
    /// 如果把半截数据当成完整报文交给上层，一个数值会被记成两个错误的数值。
    ///
    /// 【判定规则】：
    /// 1. 遇到换行符（CR / LF）：一条报文结束，立刻发出；
    /// 2. 末尾停在逗号、分号、空格、Tab 之后：最后一个数值已完整，立刻发出；
    /// 3. 末尾停在数值中间（例如只收到 "30.1"，真实值是 "30.125"）：先扣留，等待后续数据；
    /// 4. 扣留超过 <see cref="IdleFlushTimeout"/> 仍无新数据：按一条完整报文发出，
    ///    兼容“一条报文不带换行”的设备，避免残片被无限期扣留；
    /// 5. 扣留长度超过上限：强制发出，防止没有任何分隔符的设备把数据永久扣住。
    ///
    /// 【仍然无法识别的唯一情况】：对端把一个数值从中间拆开，并且两次发送之间停顿超过
    /// <see cref="IdleFlushTimeout"/>。此时任何接收端都无法判断它是否完整，需要对端改为整条发送。
    /// </summary>
    internal sealed class LineFramer
    {
        // 残片最多扣留时间：超过即按完整报文发出
        public static readonly TimeSpan IdleFlushTimeout = TimeSpan.FromMilliseconds(80);

        // 残片长度安全上限：超过即强制发出
        private const int MaxPendingLength = 2048;

        private readonly object _sync = new();
        private readonly StringBuilder _pending = new();
        private DateTime _lastAppendUtc = DateTime.MinValue;

        // 是否还有扣留中的残片
        public bool HasPending
        {
            get { lock (_sync) return _pending.Length > 0; }
        }

        /// <summary>
        /// 追加一段新到达的文本，返回本次可以立刻确定的完整报文（可能为空列表）
        /// </summary>
        public List<string> Append(string? chunk)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(chunk)) return lines;

            lock (_sync)
            {
                _lastAppendUtc = DateTime.UtcNow;

                foreach (char c in chunk)
                {
                    if (c == '\n' || c == '\r')
                    {
                        TakePendingLocked(lines);
                    }
                    else
                    {
                        _pending.Append(c);
                    }
                }

                // 末尾停在分隔符之后：最后一个数值已完整，无需扣留
                if (_pending.Length > 0 && IsValueDelimiter(_pending[^1]))
                {
                    TakePendingLocked(lines);
                }
                else if (_pending.Length >= MaxPendingLength)
                {
                    // 没有任何分隔符的设备：长度到上限就强制发出，避免数据被永久扣住
                    TakePendingLocked(lines);
                }
            }

            return lines;
        }

        /// <summary>
        /// 取出扣留中的残片，不等待（连接关闭等收尾场景使用）
        /// </summary>
        public bool TryTakePending(out string line)
        {
            var lines = new List<string>(1);
            lock (_sync)
            {
                TakePendingLocked(lines);
            }

            if (lines.Count == 0)
            {
                line = "";
                return false;
            }

            line = lines[0];
            return true;
        }

        /// <summary>
        /// 仅当残片已扣留满 <see cref="IdleFlushTimeout"/> 且期间没有新数据到达时取出（延时兜底任务使用）
        /// </summary>
        public bool TryTakePendingIfIdle(out string line)
        {
            var lines = new List<string>(1);
            lock (_sync)
            {
                if (_pending.Length == 0 || DateTime.UtcNow - _lastAppendUtc < IdleFlushTimeout)
                {
                    line = "";
                    return false;
                }

                TakePendingLocked(lines);
            }

            if (lines.Count == 0)
            {
                line = "";
                return false;
            }

            line = lines[0];
            return true;
        }

        /// <summary>
        /// 丢弃扣留中的残片（重新打开端口前的内部清理使用）
        /// </summary>
        public void Reset()
        {
            lock (_sync)
            {
                _pending.Clear();
            }
        }

        // 取出并清空残片；空白内容直接丢弃，不向上层抛出空报文
        private void TakePendingLocked(List<string> output)
        {
            if (_pending.Length == 0) return;

            string text = _pending.ToString().Trim();
            _pending.Clear();

            if (text.Length > 0) output.Add(text);
        }

        // 与上层数值解析一致的分隔符：逗号、分号、空格、Tab
        private static bool IsValueDelimiter(char c) => c == ',' || c == ';' || c == ' ' || c == '\t';
    }
}
