using System.Collections.Concurrent;
using System.Security.Cryptography;
using MineDock.Core;

internal static class DownloadFeatureChecks
{
    internal static async Task Run(string folder, Action<bool, string> check)
    {
        await PauseAndResume(Path.Combine(folder, "ordinary"), false, false, check);
        await PauseAndResume(Path.Combine(folder, "segmented"), true, false, check);
        await PauseAndResume(Path.Combine(folder, "no-range"), false, true, check);
        await CancelAndRetry(Path.Combine(folder, "unknown"), check);
    }

    private static async Task PauseAndResume(
        string folder, bool segmented, bool ignoreRanges, Action<bool, string> check)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var data = new byte[(segmented ? 17 : 1) * 1024 * 1024];
        new Random(42).NextBytes(data);
        using var fixture = new DownloadFixture(data) { Segmented = segmented, IgnoreRanges = ignoreRanges };
        using var network = new Network(fixture) { Source = SourceMode.Official };
        var engine = new InstallEngine(network) { CacheDirectory = Path.Combine(folder, "cache") };
        var plan = CreatePlan(folder, data);
        var file = plan.Files.Single();
        var control = new DownloadControl();
        var reports = new ConcurrentQueue<TransferProgress>();
        if (!segmented && !ignoreRanges)
            plan.Add(new PlannedFile
            {
                Url = file.Url, HashAlgorithm = file.HashAlgorithm, Hash = file.Hash, Size = file.Size,
                Label = file.Label, Destination = Path.Combine(folder, "duplicate.bin")
            });
        var running = engine.Execute(plan, new InlineProgress(reports.Enqueue), ct.Token, control);
        var connections = segmented ? 16 : 1;
        var prefix = DownloadFixture.PauseAt * connections;
        await Until(() => fixture.Blocked == connections && reports.Any(p => p.Bytes == prefix && p.BytesPerSecond > 0), ct.Token);
        var active = reports.Last(p => p.Bytes == prefix && p.BytesPerSecond > 0);
        check(active.Total == 1 && active.TotalBytes == data.Length &&
            active.RemainingSeconds == (long)Math.Ceiling((data.Length - prefix) / (double)active.BytesPerSecond),
            $"Download rate and ETA use only actual payload bytes, with one transfer per shared file ({connections} stream(s))");
        check(control.Pause(), $"Accept a pause during transfer ({connections} stream(s))");
        await Until(() => reports.Any(p => p.DownloadState == DownloadState.Paused), ct.Token);
        var paused = reports.Last();
        check(paused.DownloadState == DownloadState.Paused && paused.Bytes == prefix && paused.BytesPerSecond == 0 &&
            paused.RemainingSeconds is null && fixture.Blocked == 0 && fixture.Interrupted == connections &&
            Directory.EnumerateFiles(engine.CacheDirectory, "*.part*").Sum(path => new FileInfo(path).Length) == prefix &&
            !running.IsCompleted && File.ReadAllText(file.Destination) == "original",
            "Pause closes every active response, flushes partial files and defers destination writes");
        var requests = fixture.Requests.Count;
        await Task.Delay(450, ct.Token);
        check(fixture.Requests.Count == requests && reports.Last() == paused, "Paused download makes no additional requests or progress");
        fixture.Finish();
        check(control.Resume(), "A paused download can continue");
        await running;
        var resumed = fixture.Requests.Skip(requests).Where(request => request.From.HasValue).ToArray();
        var span = (data.Length + connections - 1) / connections;
        check(resumed.Select(request => request.From!.Value).Order().SequenceEqual(
                Enumerable.Range(0, connections).Select(index => (long)index * span + DownloadFixture.PauseAt)) &&
            File.ReadAllBytes(file.Destination).SequenceEqual(data) &&
            plan.Files.All(item => File.ReadAllBytes(item.Destination).SequenceEqual(data)) &&
            !Directory.EnumerateFiles(engine.CacheDirectory, "*.part*").Any(),
            ignoreRanges ? "A source ignoring Range restarts the file and commits only the verified full response"
                : "Resume requests the exact saved offsets and commits only the hash-verified result");
        check(reports.All(p => p.DownloadState == DownloadState.None || p.Bytes <= data.Length),
            "Progress does not double-count completed segments or repeated transfers");

        if (!segmented && !ignoreRanges)
        {
            requests = fixture.Requests.Count;
            reports.Clear();
            File.Delete(file.Destination);
            await engine.Execute(plan, new InlineProgress(reports.Enqueue), ct.Token);
            check(fixture.Requests.Count == requests && reports.All(update => update.BytesPerSecond == 0) &&
                await Network.Valid(file.Destination, file, ct.Token), "Verified cached data never appears as download speed");
        }
    }

    private static async Task CancelAndRetry(string folder, Action<bool, string> check)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct.Token);
        var data = new byte[512 * 1024];
        new Random(42).NextBytes(data);
        using var fixture = new DownloadFixture(data) { UnknownLength = true };
        using var network = new Network(fixture) { Source = SourceMode.Official };
        var engine = new InstallEngine(network) { CacheDirectory = Path.Combine(folder, "cache") };
        var plan = CreatePlan(folder, data);
        var file = plan.Files.Single();
        file.Size = 0;
        var reports = new ConcurrentQueue<TransferProgress>();
        var control = new DownloadControl();
        var running = engine.Execute(plan, new InlineProgress(reports.Enqueue), cancel.Token, control);
        await Until(() => reports.Any(p => p.BytesPerSecond > 0), ct.Token);
        check(reports.All(p => p.RemainingSeconds is null && p.TotalBytes == 0), "An unknown total omits ETA while still reporting speed");
        control.Pause();
        await Until(() => reports.Any(p => p.DownloadState == DownloadState.Paused), ct.Token);
        await cancel.CancelAsync();
        try { await running.WaitAsync(ct.Token); throw new InvalidOperationException("Cancellation was ignored."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        check(InstallEngine.History().Any(row => row.Id == plan.Id && row.Status == "已取消") &&
            !Directory.Exists(Path.Combine(Settings.DataDirectory, "transactions", plan.Id)) &&
            File.ReadAllText(file.Destination) == "original", "Cancel while paused unwinds the transaction without altering the target");
        var partial = Directory.EnumerateFiles(engine.CacheDirectory, "*.part").Single();
        using (var output = File.OpenWrite(partial)) output.WriteByte((byte)(data[0] ^ 0xFF));
        fixture.Finish();
        await engine.Execute(plan, null, ct.Token);
        check(fixture.Requests.Any(request => request.From == DownloadFixture.PauseAt) &&
            fixture.Requests.Last().From is null && await Network.Valid(file.Destination, file, ct.Token),
            "Retry reuses the saved offset and falls back to a full verified download if partial data was corrupted");
    }

    private static InstallPlan CreatePlan(string folder, byte[] data)
    {
        Directory.CreateDirectory(folder);
        var file = new PlannedFile
        {
            Url = "https://downloads.example.invalid/file.bin", Label = "Download sample",
            Destination = Path.Combine(folder, "target.bin"), Size = data.Length,
            HashAlgorithm = "SHA256", Hash = Convert.ToHexString(SHA256.HashData(data))
        };
        File.WriteAllText(file.Destination, "original");
        var plan = new InstallPlan { Title = "Download controls", Destination = file.Destination, Type = "仅下载" };
        plan.Add(file);
        return plan;
    }

    private static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(20, ct);
    }
}
