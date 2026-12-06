using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Collections.Concurrent;

internal sealed class DownloadFixture(byte[] payload) : HttpMessageHandler
{
    public const int PauseAt = 128 * 1024;
    private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _blocked, _interrupted;
    public bool Segmented { get; init; }
    public bool IgnoreRanges { get; init; }
    public bool UnknownLength { get; init; }
    public int Blocked => Volatile.Read(ref _blocked);
    public int Interrupted => Volatile.Read(ref _interrupted);
    public ConcurrentQueue<(long? From, long? To)> Requests { get; } = new();

    public void Finish() => _finish.TrySetResult();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var range = request.Headers.Range?.Ranges.Single();
        Requests.Enqueue((range?.From, range?.To));
        var start = IgnoreRanges ? 0 : (int)(range?.From ?? 0);
        var end = IgnoreRanges ? payload.Length - 1 : (int)(range?.To ?? payload.Length - 1);
        var length = end - start + 1;
        var content = new StreamContent(new ControlledBody(this, payload.AsMemory(start, length)));
        if (!UnknownLength) content.Headers.ContentLength = length;
        var status = range is null || IgnoreRanges ? HttpStatusCode.OK : HttpStatusCode.PartialContent;
        if (status == HttpStatusCode.PartialContent)
            content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, payload.Length);
        var response = new HttpResponseMessage(status) { RequestMessage = request, Content = content };
        if (Segmented) response.Headers.AcceptRanges.Add("bytes");
        return Task.FromResult(response);
    }

    private sealed class ControlledBody(DownloadFixture fixture, ReadOnlyMemory<byte> bytes) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (_position >= bytes.Length) return 0;
            if (_position >= PauseAt && !fixture._finish.Task.IsCompleted)
            {
                Interlocked.Increment(ref fixture._blocked);
                try { await fixture._finish.Task.WaitAsync(ct); }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref fixture._interrupted);
                    throw;
                }
                finally { Interlocked.Decrement(ref fixture._blocked); }
            }
            var available = fixture._finish.Task.IsCompleted ? bytes.Length : Math.Min(bytes.Length, PauseAt);
            var count = Math.Min(buffer.Length, available - _position);
            bytes.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }
}
