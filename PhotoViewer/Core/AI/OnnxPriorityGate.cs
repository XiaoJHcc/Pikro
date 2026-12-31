using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PhotoViewer.Core.AI;

/// <summary>
/// ONNX 推理优先级闸（AI-02 / AI-07）：全进程多会话共享同一推理临界区，
/// 交互请求优先于尚未开跑的批量后台请求；等待项取消即出队，授予/取消竞态下保证有且仅有一次释放。
/// </summary>
internal sealed class OnnxPriorityGate
{
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _foreground = new();
    private readonly LinkedList<Waiter> _background = new();
    private bool _busy;

    /// <summary>排队取闸；<paramref name="background"/> 为 true 的等待项排在任何交互等待项之后。</summary>
    public async Task<Lease> AcquireAsync(bool background, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Waiter? waiter = null;
        lock (_lock)
        {
            if (_busy)
            {
                waiter = new Waiter(background);
                waiter.Node = background ? _background.AddLast(waiter) : _foreground.AddLast(waiter);
            }
            else
            {
                _busy = true;
            }
        }
        if (waiter is null) return new Lease(this);

        // 取消注册在锁外建立与释放：回调只做"从队列摘掉自己"，与授予互斥。
        var pending = waiter;
        CancellationTokenRegistration registration = default;
        try
        {
            if (cancellationToken.CanBeCanceled)
                registration = cancellationToken.Register(() => CancelWaiter(pending, cancellationToken));
            await pending.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
        }
        return new Lease(this);
    }

    /// <summary>同步阻塞取闸：用于非 UI 线程显式卸载会话等同步路径。</summary>
    public Lease Acquire(CancellationToken cancellationToken)
        => AcquireAsync(background: false, cancellationToken).GetAwaiter().GetResult();

    /// <summary>闸空闲（无人持闸、无人排队）时立即进入；否则返回 null，不排队也不等待。</summary>
    public Lease? TryAcquireIdle()
    {
        lock (_lock)
        {
            if (_busy || _foreground.Count != 0 || _background.Count != 0) return null;
            _busy = true;
            return new Lease(this);
        }
    }

    private void Release()
    {
        Waiter? next;
        lock (_lock)
        {
            next = TakeLocked(_foreground) ?? TakeLocked(_background);
            // 有等待项时把持闸权直接交给它（_busy 保持 true），否则才回到空闲。
            if (next is null) _busy = false;
        }
        // 锁外唤醒：continuation 异步执行，推理不在锁内开跑。
        next?.Completion.TrySetResult(true);
    }

    private static Waiter? TakeLocked(LinkedList<Waiter> waiters)
    {
        while (waiters.First is { } node)
        {
            waiters.RemoveFirst();
            var waiter = node.Value;
            waiter.Node = null;
            if (waiter.Granted) continue;
            waiter.Granted = true;
            return waiter;
        }
        return null;
    }

    private void CancelWaiter(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var node = waiter.Node;
            // 已授予的等待项不在这里取消：释放归持闸方，保证有且仅有一次。
            if (waiter.Granted || node is null) return;
            (waiter.Background ? _background : _foreground).Remove(node);
            waiter.Node = null;
        }
        waiter.Completion.TrySetCanceled(cancellationToken);
    }

    /// <summary>持闸凭据；重复释放被忽略。</summary>
    public sealed class Lease : IDisposable
    {
        private OnnxPriorityGate? _gate;

        public Lease(OnnxPriorityGate gate) => _gate = gate;

        public void Release() => Interlocked.Exchange(ref _gate, null)?.Release();

        public void Dispose() => Release();
    }

    private sealed class Waiter(bool background)
    {
        public bool Background { get; } = background;

        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }

        public bool Granted { get; set; }
    }
}
