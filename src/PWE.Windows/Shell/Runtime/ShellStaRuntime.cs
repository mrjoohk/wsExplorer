using System.Windows.Threading;
using System.Runtime.InteropServices;

namespace PWE.Windows.Shell.Runtime;

/// <summary>Owns one apartment and pumps COM messages between serialized Shell calls.</summary>
public sealed class ShellStaRuntime : IDisposable
{
    private readonly Thread thread;
    private readonly TaskCompletionSource<Dispatcher> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;

    public ShellStaRuntime()
    {
        thread = new Thread(() =>
        {
            bool initialized = false;
            try
            {
                Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0x2 | 0x4));
                initialized = true;
                var dispatcher = Dispatcher.CurrentDispatcher;
                ready.SetResult(dispatcher);
                if (Volatile.Read(ref disposed) != 0) dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
            finally { if (initialized) CoUninitialize(); }
        }) { IsBackground = true, Name = "PWE Shell STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public async Task<T> InvokeAsync<T>(Func<T> action)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var dispatcher = await ready.Task.ConfigureAwait(false);
        return await dispatcher.InvokeAsync(action).Task.ConfigureAwait(false);
    }

    public T Invoke<T>(Func<T> action)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var dispatcher = ready.Task.GetAwaiter().GetResult();
        return dispatcher.CheckAccess() ? action() : dispatcher.Invoke(action);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (ready.Task.IsCompletedSuccessfully) ready.Task.Result.BeginInvokeShutdown(DispatcherPriority.Normal);
    }
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}
