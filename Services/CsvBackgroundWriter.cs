using System;
using System.Collections.Generic;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace LineChart.Services
{
    /// <summary>
    /// CSV 后台存盘队列：界面线程只负责把测量批次放进队列，硬盘读写全部由单一后台线程完成。
    ///
    /// 【为什么需要】：存盘要打开文件、扫描目录、写盘，属于慢操作。
    /// 放在界面线程上做时，画面会在写盘期间停住。挪到后台后界面线程不再被写盘阻塞。
    ///
    /// 【顺序保证】：单消费者 + 先进先出队列，写入顺序与数据到达顺序完全一致。
    ///
    /// 【退出保证】：程序退出前必须调用 <see cref="Complete"/>，否则队列里尚未写出的批次会丢失。
    /// </summary>
    internal static class CsvBackgroundWriter
    {
        // 无界队列：单一消费者，允许界面线程随时写入
        private static readonly Channel<WriteRequest> _channel = Channel.CreateUnbounded<WriteRequest>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        private static readonly object _lifecycleLock = new();
        private static Task? _worker;
        private static bool _completed;

        /// <summary>
        /// 一批待存盘的测量数据。操作员在入队时刻确定，避免排队期间登录状态变化导致记录归属错误。
        /// </summary>
        internal sealed record WriteRequest(
            string WorkOrder,
            double StandardValue,
            double UpperLimit,
            double LowerLimit,
            List<double> Values,
            List<DateTime> Times,
            string OperatorName);

        /// <summary>
        /// 把一批测量数据放入存盘队列（界面线程调用，立即返回）。
        /// values 与 times 的所有权转交给队列，调用后不得再修改。
        /// </summary>
        public static void Enqueue(string? workOrder, double standardValue, double upperLimit, double lowerLimit,
                                   List<double> values, List<DateTime> times)
        {
            if (values == null || values.Count == 0) return;

            var request = new WriteRequest(
                workOrder ?? "",
                standardValue,
                upperLimit,
                lowerLimit,
                values,
                times,
                AuthService.IsLoggedIn ? AuthService.CurrentUser : "未登录");

            EnsureWorkerStarted();

            if (_channel.Writer.TryWrite(request)) return;

            // 队列已关闭（程序正在退出）：退回同步写盘，保证这批数据不丢
            WriteNow(request);
        }

        /// <summary>
        /// 停止接收新批次并等待队列全部写完（程序退出前调用）。
        /// 返回 false 表示超时，剩余数据可能丢失。
        /// </summary>
        public static bool Complete(TimeSpan timeout)
        {
            Task? worker;

            lock (_lifecycleLock)
            {
                if (_completed) return true;
                _completed = true;
                _channel.Writer.TryComplete();
                worker = _worker;
            }

            // 从未入队过：没有需要等待的后台任务
            if (worker == null) return true;

            try
            {
                if (worker.Wait(timeout)) return true;

                LogService.Warn($"后台存盘队列在 {timeout.TotalSeconds:F0} 秒内未写完，剩余数据可能丢失");
                return false;
            }
            catch (Exception ex)
            {
                LogService.Error($"等待后台存盘结束异常: {ex.Message}");
                return false;
            }
        }

        private static void EnsureWorkerStarted()
        {
            lock (_lifecycleLock)
            {
                if (_worker != null) return;
                _worker = Task.Run(WorkerLoopAsync);
            }
        }

        // 单一后台消费者：队列关闭且全部读完后自然结束
        private static async Task WorkerLoopAsync()
        {
            await foreach (WriteRequest request in _channel.Reader.ReadAllAsync())
            {
                WriteNow(request);
            }
        }

        private static void WriteNow(WriteRequest request)
        {
            try
            {
                CSVApi.AppendPointsCore(
                    request.WorkOrder,
                    request.StandardValue,
                    request.UpperLimit,
                    request.LowerLimit,
                    request.Values,
                    request.Times,
                    request.OperatorName);
            }
            catch (Exception ex)
            {
                // AppendPointsCore 内部已兜底，这里再兜一层，保证后台循环永不因单批异常而退出
                LogService.Error($"后台存盘异常: {ex.Message}");
            }
        }
    }
}
