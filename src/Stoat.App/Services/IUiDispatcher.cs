using Avalonia.Threading;

namespace Stoat.App.Services;

/// <summary>Marshals work to the UI thread. View models take this so they can be tested without a window.</summary>
public interface IUiDispatcher
{
    /// <summary>Runs <paramref name="action"/> on the UI thread: inline when already there, otherwise queued.</summary>
    void Post(Action action);
}

/// <summary>The Avalonia UI thread.</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
