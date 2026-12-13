namespace Openza.Tasks.Desktop.ViewModels;

public sealed class BatchProgressViewModel : ObservableObject
{
    private CancellationTokenSource? _cancellation;
    private int _total;
    private int _completed;

    public bool IsRunning => _cancellation is not null;
    public bool CanStop => _cancellation is { IsCancellationRequested: false };
    public int Total => _total;
    public int Completed => _completed;

    public bool TryStart(int total, out CancellationToken cancellationToken)
    {
        cancellationToken = default;
        if (IsRunning || total <= 0)
        {
            return false;
        }

        _cancellation = new();
        cancellationToken = _cancellation.Token;
        _total = total;
        _completed = 0;
        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(Completed));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanStop));
        return true;
    }

    public void Advance(int count)
    {
        _completed += count;
        OnPropertyChanged(nameof(Completed));
    }

    public void Stop()
    {
        if (CanStop)
        {
            _cancellation!.Cancel();
            OnPropertyChanged(nameof(CanStop));
        }
    }

    public void Finish()
    {
        _cancellation?.Dispose();
        _cancellation = null;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanStop));
    }
}
