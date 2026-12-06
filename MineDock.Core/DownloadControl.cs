namespace MineDock.Core;

public enum DownloadState { None, Downloading, Pausing, Paused }

public sealed class DownloadControl
{
    private readonly object _sync = new();
    private TaskCompletionSource? _pause;
    private TaskCompletionSource? _resume;

    public bool Pause()
    {
        lock (_sync) return _pause?.TrySetResult() == true;
    }

    public bool Resume()
    {
        lock (_sync) return _resume?.TrySetResult() == true;
    }

    internal async Task Run(Func<CancellationToken, Task> download, Action<DownloadState> report, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                lock (_sync) _pause = pause;
                try
                {
                    report(DownloadState.Downloading);
                    var work = download(attempt.Token);
                    await Task.WhenAny(work, pause.Task);
                    bool pausing;
                    lock (_sync)
                    {
                        pausing = pause.Task.IsCompleted;
                        _pause = null;
                    }
                    if (!pausing)
                    {
                        await work;
                        return;
                    }

                    // Unwind the HTTP streams and flush partial files before allowing resume.
                    report(DownloadState.Pausing);
                    await attempt.CancelAsync();
                    try { await work; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                finally { lock (_sync) _pause = null; }
            }

            ct.ThrowIfCancellationRequested();
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync) _resume = resume;
            try
            {
                report(DownloadState.Paused);
                await resume.Task.WaitAsync(ct);
            }
            finally { lock (_sync) _resume = null; }
        }
    }
}
