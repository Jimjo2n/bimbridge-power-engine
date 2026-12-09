// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Bimbridge.AcadAddin
{
    /// <summary>
    /// AutoCAD's API is only safe on its main thread. The dispatcher captured in Initialize (main thread) runs each job there;
    /// one job at a time, so two agents never write to the drawing at once. Jobs that wait longer than the deadline are
    /// abandoned before they start (AutoCAD busy in a command or a modal dialog).
    /// </summary>
    internal sealed class AcadMain
    {
        private readonly Dispatcher _dispatcher;
        private readonly SemaphoreSlim _one = new SemaphoreSlim(1, 1);

        public AcadMain(Dispatcher main) { _dispatcher = main; }

        public async Task<T> Run<T>(Func<T> work, TimeSpan wait, CancellationToken ct)
        {
            if (!await _one.WaitAsync(wait, ct).ConfigureAwait(false)) throw new TimeoutException("AutoCAD is busy with another BIMBRIDGE operation");
            try
            {
                var started = 0;
                var op = _dispatcher.InvokeAsync(() => { if (Interlocked.Exchange(ref started, 1) != 0) return default(T); return work(); }, DispatcherPriority.Background);
                var done = await Task.WhenAny(op.Task, Task.Delay(wait, ct)).ConfigureAwait(false);
                if (done != op.Task && Interlocked.Exchange(ref started, 1) == 0)
                {
                    op.Abort();
                    throw new TimeoutException("AutoCAD did not become free in " + (int)wait.TotalSeconds + " s (a command or dialog is open): nothing was done");
                }
                return await op.Task.ConfigureAwait(false);
            }
            finally { _one.Release(); }
        }
    }
}
