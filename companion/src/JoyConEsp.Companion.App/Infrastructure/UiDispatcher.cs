using System.Windows;
using System.Windows.Threading;

namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>Marshals work to the WPF UI thread. Service events arrive on background threads.</summary>
public interface IUiDispatcher
{
    bool CheckAccess();

    /// <summary>Runs <paramref name="action"/> on the UI thread without waiting.</summary>
    void Post(Action action);

    Task InvokeAsync(Action action);

    Task<T> InvokeAsync<T>(Func<T> func);
}

public sealed class UiDispatcher : IUiDispatcher
{
    private static Dispatcher Dispatcher => Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public bool CheckAccess() => Dispatcher.CheckAccess();

    public void Post(Action action)
    {
        var d = Dispatcher;
        if (d.HasShutdownStarted) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action, DispatcherPriority.Normal);
    }

    public Task InvokeAsync(Action action)
    {
        var d = Dispatcher;
        if (d.HasShutdownStarted) return Task.CompletedTask;
        if (d.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return d.InvokeAsync(action).Task;
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        var d = Dispatcher;
        if (d.CheckAccess()) return Task.FromResult(func());
        return d.InvokeAsync(func).Task;
    }
}
