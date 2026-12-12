namespace ArtisanLogbook.Runtime;

/// <summary>
/// Notifies that a runtime-admitted local import committed canonical history changes. Imports performed by
/// synchronization itself do not pass through the runtime import path, so they never signal and cannot feed back.
/// </summary>
public sealed class HistoryChangeSignal
{
    public event Action? Changed;

    internal void Notify() => Changed?.Invoke();
}
