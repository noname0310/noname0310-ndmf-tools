using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;

namespace Noname.AvatarTools.Editor
{
    // NDMF's scheduler can throttle continuations, but not a single long
    // Instantiate call. Bound the number of simultaneous live surface
    // graphs and give the scheduler control at phase boundaries.
    internal readonly struct PreviewWork : IDisposable
    {
        // NDMF dispatches on EditorApplication.update, but the ambient context
        // of its callbacks may be Unity's PlayerLoop. Preserve the editor queue
        // across all nested awaits, including the return from a worker thread.
        private sealed class EditorQueue : SynchronizationContext
        {
            internal static readonly EditorQueue Instance = new();

            internal Task<T> Start<T>(Func<Task<T>> action)
            {
                var prior = Current;
                SetSynchronizationContext(this);
                try { return action(); }
                finally { SetSynchronizationContext(prior); }
            }

            public override void Post(SendOrPostCallback callback, object state)
            {
                NDMFSyncContext.Context.Post(arg =>
                {
                    var prior = Current;
                    SetSynchronizationContext(this);
                    try { callback(arg); }
                    finally { SetSynchronizationContext(prior); }
                }, state);
            }
        }

        internal static Task<T> Schedule<T>(Func<Task<T>> action) => EditorQueue.Instance.Start(action);

        private static readonly SemaphoreSlim Slot = new(1, 1);
        private readonly ComputeContext context;
        private readonly Stopwatch clock;

        private PreviewWork(ComputeContext context)
        {
            this.context = context;
            clock = Stopwatch.StartNew();
        }

        internal static async ValueTask<PreviewWork> Enter(ComputeContext context)
        {
            // Builds and direct (synchronous) preview callers never need an
            // editor tick to finish. Only NDMF owns the setup proxy lifetime.
            if (SynchronizationContext.Current != EditorQueue.Instance)
                return default;
            await Slot.WaitAsync();
            return new PreviewWork(context);
        }

        internal ValueTask Checkpoint() =>
            clock != null && clock.ElapsedMilliseconds >= 8 ? Yield() : default;

        internal bool Enabled => clock != null;

        // Only pass detached data here. NDMF owns the proxies and all Unity
        // object access must stay on the editor queue. Tools that call the
        // processor synchronously never need to pump that queue.
        internal async ValueTask<T> Run<T>(Func<T> compute)
        {
            if (!Enabled)
                return compute();
            CheckValidity();
            var result = await Task.Run(compute);
            CheckValidity();
            return result;
        }

        private async ValueTask Yield()
        {
            await Task.Yield();
            CheckValidity();
        }

        internal void CheckValidity()
        {
            if (context.IsInvalidated)
                throw new OperationCanceledException();
            clock.Restart();
        }

        public void Dispose()
        {
            if (clock != null)
                Slot.Release();
        }
    }
}
