namespace MineDock.Core;

internal readonly record struct FileDownloadProgress(long Received, long? Length, long Transferred = 0);

internal sealed class InstallDownloads(
    Network network, string cache, IEnumerable<PlannedFile> files, IProgress<TransferProgress>? progress)
{
    private sealed class Transfer(PlannedFile[] files)
    {
        public PlannedFile[] Files { get; } = files;
        public long Received { get; set; }
        public long? Length { get; set; } = files[0].Size > 0 ? files[0].Size : null;
        public bool Complete { get; set; }
    }

    private readonly Transfer[] _transfers = files.Where(file => file.Action is FileAction.Download or FileAction.ExtractJava)
        .GroupBy(file => (file.Url, file.HashAlgorithm, file.Hash))
        .Select(group => new Transfer(group.ToArray())).ToArray();
    private readonly object _sync = new();
    private readonly Queue<(long Time, long Bytes)> _samples = new();
    private long _transferred;
    private DownloadState _state;

    internal async Task Run(DownloadControl control, CancellationToken ct)
    {
        if (_transfers.Length == 0) return;
        using var stopReporting = new CancellationTokenSource();
        var reporting = ReportPeriodically(stopReporting.Token);
        try { await control.Run(DownloadFiles, SetState, ct); }
        finally
        {
            await stopReporting.CancelAsync();
            await reporting;
        }
    }

    private Task DownloadFiles(CancellationToken ct) => Parallel.ForEachAsync(
        _transfers.Where(transfer => !transfer.Complete),
        new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
        async (transfer, token) =>
        {
            var first = transfer.Files[0];
            if (first.Action == FileAction.Download && File.Exists(first.Destination) &&
                await Network.Valid(first.Destination, first, token))
                first.CachePath = first.Destination;
            else
                await network.DownloadFile(first, cache, update =>
                {
                    lock (_sync)
                    {
                        transfer.Received = update.Received;
                        transfer.Length = update.Length;
                        _transferred += update.Transferred;
                    }
                }, token);

            var length = new FileInfo(first.CachePath).Length;
            lock (_sync)
            {
                foreach (var file in transfer.Files) file.CachePath = first.CachePath;
                transfer.Received = length;
                transfer.Length = length;
                transfer.Complete = true;
            }
        });

    private void SetState(DownloadState state)
    {
        lock (_sync)
        {
            _state = state;
            _samples.Clear();
            _samples.Enqueue((Environment.TickCount64, _transferred));
            Report(0);
        }
    }

    private async Task ReportPeriodically(CancellationToken ct)
    {
        if (progress is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                lock (_sync)
                {
                    if (_state != DownloadState.Downloading) continue;
                    var now = Environment.TickCount64;
                    _samples.Enqueue((now, _transferred));
                    while (now - _samples.Peek().Time > 2000) _samples.Dequeue();
                    var oldest = _samples.Peek();
                    var elapsed = now - oldest.Time;
                    var rate = elapsed > 0 ? (long)((_transferred - oldest.Bytes) * 1000d / elapsed) : 0;
                    Report(rate);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Report(long rate)
    {
        if (progress is null) return;
        var received = _transfers.Sum(file => file.Received);
        var total = _transfers.All(file => file.Length.HasValue) ? _transfers.Sum(file => file.Length!.Value) : 0;
        var remaining = total - received;
        var phase = _state switch
        {
            DownloadState.Pausing => "正在暂停",
            DownloadState.Paused => "已暂停",
            _ => "下载并校验"
        };
        progress.Report(new(phase, "", _transfers.Count(file => file.Complete), _transfers.Length, received, total)
        {
            DownloadState = _state,
            BytesPerSecond = rate,
            RemainingSeconds = rate > 0 && remaining > 0
                ? remaining / rate + (remaining % rate == 0 ? 0 : 1)
                : null
        });
    }
}
