using System.Threading;

namespace LiveShelf;

/// <summary>
/// One Nook per Windows session. A later launch asks the running one to show itself;
/// the installer asks it to exit (restoring its windows) by setting the Nook.Exit event.
/// The handles are deliberately never closed: Windows releases them only when the process is really gone.
/// </summary>
internal sealed class SingleInstance
{
    // packaging/Nook.iss uses the mutex and exit event names.
    private const string MutexName = "Nook.SingleInstance";
    private const string ShowEventName = "Nook.Show";
    private const string ExitEventName = "Nook.Exit";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show = new(false, EventResetMode.AutoReset, ShowEventName);
    private readonly EventWaitHandle _exit = new(false, EventResetMode.AutoReset, ExitEventName);

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>Returns null when another instance is already running.</summary>
    internal static SingleInstance? TryAcquire()
    {
        try
        {
            var mutex = new Mutex(false, MutexName, out var createdNew);
            if (createdNew)
            {
                return new SingleInstance(mutex);
            }

            mutex.Dispose();
        }
        catch (UnauthorizedAccessException)
        {
            // Held by an elevated Nook.
        }

        return null;
    }

    internal static void SignalShow()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var handle))
            {
                using (handle)
                {
                    handle.Set();
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated Nook cannot be signalled from a normal process.
        }
    }

    internal void Listen(Action show, Action exit)
    {
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(_exit, (_, _) => exit(), null, Timeout.Infinite, false);
    }
}
