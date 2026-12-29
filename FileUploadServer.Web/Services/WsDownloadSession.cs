using System.IO.Pipelines;
using FileUploadServer.Web.Middleware;

namespace FileUploadServer.Web.Services;

/// <summary>
/// WS 流式下载会话。
/// <para>使用有界 <see cref="System.IO.Pipelines.Pipe"/> 在 WebSocket 接收循环（写端）与 HTTP 响应（读端）之间
/// 边收边发，并支持背压、超时与读端提前释放时的安全取消，避免整文件缓冲进 MemoryStream。</para>
/// </summary>
public sealed class WsDownloadSession
{
    public const int DefaultPauseWriterThreshold = 4 * 1024 * 1024;  // 4MB
    public const int DefaultResumeWriterThreshold = 2 * 1024 * 1024; // 2MB
    public static readonly TimeSpan DefaultBackpressureTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly CancellationTokenSource _abortCts = new();
    private readonly TimeSpan _backpressureTimeout;
    private int _writerCompleted;
    private int _readerCanceled;

    public string ClientId { get; }
    public string RequestId { get; }
    public Pipe Pipe { get; }

    /// <summary>
    /// 在首块数据写入（Flush 前）、0 字节文件完成或出错时触发，
    /// 让调用方立刻拿到可读流并在发送 HTTP 200 头前感知 404/503 错误。
    /// </summary>
    public TaskCompletionSource<bool> FirstDataOrTerminalTcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WsDownloadSession(
        string clientId,
        string requestId,
        long pauseWriterThreshold = DefaultPauseWriterThreshold,
        long resumeWriterThreshold = DefaultResumeWriterThreshold,
        TimeSpan? backpressureTimeout = null)
    {
        ClientId = clientId;
        RequestId = requestId;
        _backpressureTimeout = backpressureTimeout ?? DefaultBackpressureTimeout;
        Pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: pauseWriterThreshold,
            resumeWriterThreshold: resumeWriterThreshold,
            useSynchronizationContext: false));
    }

    /// <summary>
    /// 将一个二进制帧载荷写入管道。
    /// <para>返回 false 表示读端已取消或背压超时（会话已被清理），调用方应安全继续接收循环。</para>
    /// </summary>
    public async Task<bool> WriteChunkAsync(ReadOnlyMemory<byte> payload, CancellationToken wsDisconnectToken = default)
    {
        if (Volatile.Read(ref _writerCompleted) != 0 || Volatile.Read(ref _readerCanceled) != 0)
            return false;

        using var flushTimeoutCts = new CancellationTokenSource(_backpressureTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            _abortCts.Token, wsDisconnectToken, flushTimeoutCts.Token);

        await _writerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _writerCompleted) != 0 || Volatile.Read(ref _readerCanceled) != 0)
                return false;

            if (!payload.IsEmpty)
            {
                var destination = Pipe.Writer.GetMemory(payload.Length);
                payload.CopyTo(destination);
                Pipe.Writer.Advance(payload.Length);
            }

            // 必须在 FlushAsync 之前唤醒消费端，杜绝首块背压死锁
            FirstDataOrTerminalTcs.TrySetResult(true);

            var flushResult = await Pipe.Writer.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            if (flushResult.IsCompleted || flushResult.IsCanceled)
            {
                MarkWriterCompletedUnsafe();
                CancelByReaderNoWriterComplete();
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            // 读端提前释放、WS 断开或背压超时：清理会话但不抛出异常阻塞 WS 接收循环
            MarkWriterCompletedUnsafe();
            CancelByReaderNoWriterComplete();
            return false;
        }
        catch (InvalidOperationException)
        {
            // Pipe.Writer 已被完成
            return false;
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    /// 正常结束写入（兼容 0 字节文件）。
    /// </summary>
    public async Task CompleteSuccessAsync()
    {
        await _writerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            MarkWriterCompletedUnsafe();
            FirstDataOrTerminalTcs.TrySetResult(true);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    /// 异常结束写入，并通知等待中的消费端。
    /// </summary>
    public async Task FailAsync(Exception exception)
    {
        FirstDataOrTerminalTcs.TrySetException(exception);
        try { _abortCts.Cancel(); } catch { }

        await _writerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            MarkWriterCompletedUnsafe(exception);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    /// <summary>
    /// 由读端或超时路径触发取消：从 PendingDownloads 移除并解除写端背压阻塞。
    /// </summary>
    public void CancelByReader()
    {
        CancelByReaderNoWriterComplete();
        if (_writerGate.Wait(0))
        {
            try
            {
                MarkWriterCompletedUnsafe();
            }
            finally
            {
                _writerGate.Release();
            }
        }
    }

    private void CancelByReaderNoWriterComplete()
    {
        WebSocketHandlerMiddleware.PendingDownloads.TryRemove(
            new KeyValuePair<string, WsDownloadSession>(RequestId, this));

        if (Interlocked.Exchange(ref _readerCanceled, 1) == 0)
        {
            try { _abortCts.Cancel(); } catch { }
            try { Pipe.Reader.Complete(); } catch { }
            FirstDataOrTerminalTcs.TrySetCanceled();
        }
    }

    private void MarkWriterCompletedUnsafe(Exception? exception = null)
    {
        if (Interlocked.Exchange(ref _writerCompleted, 1) == 0)
        {
            try { Pipe.Writer.Complete(exception); } catch { }
        }
    }
}

/// <summary>
/// 封装 <see cref="WsDownloadSession"/> 读端的只读流，带单次读空闲超时。
/// </summary>
public sealed class WsDownloadStream : Stream
{
    public static readonly TimeSpan DefaultIdleReadTimeout = TimeSpan.FromSeconds(60);

    private readonly WsDownloadSession _session;
    private readonly Stream _inner;
    private readonly TimeSpan _idleReadTimeout;
    private int _disposed;

    public WsDownloadStream(WsDownloadSession session, TimeSpan? idleReadTimeout = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _inner = session.Pipe.Reader.AsStream();
        _idleReadTimeout = idleReadTimeout ?? DefaultIdleReadTimeout;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        using var timeoutCts = new CancellationTokenSource(_idleReadTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            return await _inner.ReadAsync(buffer, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _session.CancelByReader();
            throw new TimeoutException($"Timeout waiting for next chunk from WS client (idle > {_idleReadTimeout.TotalSeconds:0}s)");
        }
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _inner.Dispose(); } catch { }
            _session.CancelByReader();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { await _inner.DisposeAsync().ConfigureAwait(false); } catch { }
            _session.CancelByReader();
        }
        GC.SuppressFinalize(this);
    }
}
