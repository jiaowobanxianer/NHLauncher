using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace LauncherPacker;

public class ProgressStreamContent : HttpContent
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);
    private readonly Stream _stream;
    private readonly long _totalBytes;
    private readonly Action<ProgressArgs> _onProgress;
    private readonly int _bufferSize;

    public ProgressStreamContent(Stream stream, Action<ProgressArgs> onProgress, int bufferSize = 64 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        _stream = stream;
        _totalBytes = stream.Length - stream.Position;
        _onProgress = onProgress;
        _bufferSize = bufferSize;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Report(0);
        if (_totalBytes == 0) return;

        var buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
        long uploaded = 0;
        long lastReport = Stopwatch.GetTimestamp();
        try
        {
            while (uploaded < _totalBytes)
            {
                var count = (int)Math.Min(_totalBytes - uploaded, _bufferSize);
                int read = await _stream.ReadAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("上传文件已被截短，请重新生成清单。");

                await stream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                uploaded += read;
                if (uploaded == _totalBytes || Stopwatch.GetElapsedTime(lastReport) >= ReportInterval)
                {
                    Report(uploaded);
                    lastReport = Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Report(long bytes)
        => _onProgress(new ProgressArgs { Transferred = bytes, Total = _totalBytes });

    protected override bool TryComputeLength(out long length)
    {
        length = _totalBytes;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _stream.Dispose();
        base.Dispose(disposing);
    }
}
