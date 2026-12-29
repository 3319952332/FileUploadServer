using System.IO.Pipelines;
using System.Security.Cryptography;
using FileUploadServer.Core.Interfaces;
using FileUploadServer.Infrastructure.Encryption;
using FileUploadServer.Web.Middleware;
using FileUploadServer.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileUploadServer.Tests.Web;

/// <summary>
/// WS 流式下载链路单元测试：
/// - AesGcmDecryptStream 在非 Seek / 不规则小块读取下的异步解密与 leaveOpen 生命周期
/// - WsDownloadSession / WsDownloadStream 首块即读、0 字节、错误传递、背压与提前取消清理
/// - WebSocketHandlerMiddleware 二进制帧分片重组与零拷贝快路径
/// </summary>
public class StreamingDownloadTests
{
    private const int TestBlockSize = 1024 * 1024; // 1MB

    private static byte[] EncryptBytes(byte[] plaintext, byte[] masterKey, ushort keyVersion = 1, int blockSize = TestBlockSize)
    {
        using var cipherStream = new MemoryStream();
        using (var encryptStream = new AesGcmEncryptStream(cipherStream, masterKey, keyVersion, blockSize))
        {
            if (plaintext.Length > 0)
            {
                encryptStream.Write(plaintext, 0, plaintext.Length);
            }
            encryptStream.Flush();
        }
        return cipherStream.ToArray();
    }

    // ------------------------------------------------------------ AesGcmDecryptStream

    [Theory]
    [InlineData(0)]                       // 空文件
    [InlineData(512)]                     // 小于 1 块
    [InlineData(TestBlockSize)]           // 恰好 1 块
    [InlineData(2 * TestBlockSize + 123)] // 多块（>2MB 非对齐）
    public async Task AesGcmDecryptStream_AsyncNonSeekableFragmentedReads_DecryptsExactPlaintext(int plaintextLength)
    {
        var masterKey = RandomNumberGenerator.GetBytes(32);
        var keyProvider = new FakeKeyProvider(masterKey, keyVersion: 1);
        var plaintext = RandomNumberGenerator.GetBytes(plaintextLength);
        var ciphertext = EncryptBytes(plaintext, masterKey, keyVersion: 1, blockSize: TestBlockSize);

        var pipe = new Pipe();
        var writerTask = Task.Run(async () =>
        {
            // 故意以 13 / 17 字节交替写入，强制切开 48B 文件头、12B Nonce 与 16B AuthTag
            var offset = 0;
            var toggle = false;
            while (offset < ciphertext.Length)
            {
                var step = toggle ? 17 : 13;
                toggle = !toggle;
                var count = Math.Min(step, ciphertext.Length - offset);
                var mem = pipe.Writer.GetMemory(count);
                ciphertext.AsSpan(offset, count).CopyTo(mem.Span);
                pipe.Writer.Advance(count);
                await pipe.Writer.FlushAsync();
                offset += count;
            }
            await pipe.Writer.CompleteAsync();
        });

        await using var decryptStream = new AesGcmDecryptStream(pipe.Reader.AsStream(), keyProvider, leaveOpen: false);
        using var output = new MemoryStream();
        await decryptStream.CopyToAsync(output);
        await writerTask;

        Assert.Equal(plaintext, output.ToArray());
    }

    [Fact]
    public async Task AesGcmDecryptStream_LeaveOpenFalse_DisposesInnerStream()
    {
        var masterKey = RandomNumberGenerator.GetBytes(32);
        var keyProvider = new FakeKeyProvider(masterKey, keyVersion: 1);
        var trackingInner = new TrackingMemoryStream(EncryptBytes(new byte[] { 1, 2, 3 }, masterKey));

        var decryptStream = new AesGcmDecryptStream(trackingInner, keyProvider, leaveOpen: false);
        await decryptStream.DisposeAsync();

        Assert.True(trackingInner.Disposed);
    }

    [Fact]
    public async Task AesGcmDecryptStream_DefaultLeaveOpenTrue_KeepsInnerStreamOpen()
    {
        var masterKey = RandomNumberGenerator.GetBytes(32);
        var keyProvider = new FakeKeyProvider(masterKey, keyVersion: 1);
        var trackingInner = new TrackingMemoryStream(EncryptBytes(new byte[] { 1, 2, 3 }, masterKey));

        var decryptStream = new AesGcmDecryptStream(trackingInner, keyProvider);
        await decryptStream.DisposeAsync();

        Assert.False(trackingInner.Disposed);
    }

    // ------------------------------------------------------------ WsDownloadSession / WsDownloadStream

    [Fact]
    public async Task WsDownloadSession_StreamsFirstChunkBeforeComplete()
    {
        var requestId = Guid.NewGuid().ToString();
        var session = new WsDownloadSession("node-1", requestId);
        WebSocketHandlerMiddleware.PendingDownloads[requestId] = session;

        try
        {
            var chunk1 = RandomNumberGenerator.GetBytes(1024);
            var chunk2 = RandomNumberGenerator.GetBytes(2048);

            // 仅写入第 1 块，不发送 download_complete
            Assert.True(await session.WriteChunkAsync(chunk1));
            Assert.True(session.FirstDataOrTerminalTcs.Task.IsCompletedSuccessfully);

            await using var stream = new WsDownloadStream(session);
            var readBuf = new byte[chunk1.Length];
            var firstRead = await stream.ReadAsync(readBuf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(chunk1.Length, firstRead);
            Assert.Equal(chunk1, readBuf);

            // 随后写入第 2 块并完成
            Assert.True(await session.WriteChunkAsync(chunk2));
            WebSocketHandlerMiddleware.PendingDownloads.TryRemove(requestId, out _);
            await session.CompleteSuccessAsync();

            using var rest = new MemoryStream();
            await stream.CopyToAsync(rest).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(chunk2, rest.ToArray());
        }
        finally
        {
            WebSocketHandlerMiddleware.PendingDownloads.TryRemove(requestId, out _);
        }
    }

    [Fact]
    public async Task WsDownloadSession_FailBeforeFirstChunk_PropagatesFileNotFoundException()
    {
        var requestId = Guid.NewGuid().ToString();
        var session = new WsDownloadSession("node-1", requestId);

        await session.FailAsync(new FileNotFoundException("File not found: /missing.bin"));

        await Assert.ThrowsAsync<FileNotFoundException>(
            async () => await session.FirstDataOrTerminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WsDownloadSession_ZeroByteFile_CompletesWithEmptyStream()
    {
        var requestId = Guid.NewGuid().ToString();
        var session = new WsDownloadSession("node-1", requestId);

        await session.CompleteSuccessAsync();
        await session.FirstDataOrTerminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var stream = new WsDownloadStream(session);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task WsDownloadSession_MidStreamFailure_ThrowsIOExceptionToReader()
    {
        var requestId = Guid.NewGuid().ToString();
        var session = new WsDownloadSession("node-1", requestId);

        var chunk1 = new byte[] { 10, 20, 30, 40 };
        Assert.True(await session.WriteChunkAsync(chunk1));

        await using var stream = new WsDownloadStream(session);
        var readBuf = new byte[chunk1.Length];
        Assert.Equal(chunk1.Length, await stream.ReadAsync(readBuf).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(chunk1, readBuf);

        var readTask = Task.Run(async () =>
        {
            var nextBuf = new byte[64];
            return await stream.ReadAsync(nextBuf);
        });

        await Task.Delay(50);
        await session.FailAsync(new IOException("WS client disconnected during download"));

        await Assert.ThrowsAsync<IOException>(async () => await readTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WsDownloadStream_EarlyDispose_RemovesPendingAndUnblocksWriter()
    {
        var requestId = Guid.NewGuid().ToString();
        // 使用极小阈值以验证读端提前释放后写端不会阻塞在背压上
        var session = new WsDownloadSession(
            "node-1",
            requestId,
            pauseWriterThreshold: 128,
            resumeWriterThreshold: 64,
            backpressureTimeout: TimeSpan.FromSeconds(5));
        WebSocketHandlerMiddleware.PendingDownloads[requestId] = session;

        var stream = new WsDownloadStream(session);
        await stream.DisposeAsync();

        Assert.False(WebSocketHandlerMiddleware.PendingDownloads.ContainsKey(requestId));

        var wrote = await session.WriteChunkAsync(RandomNumberGenerator.GetBytes(512))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(wrote);
    }

    // ------------------------------------------------------------ Binary frame reassembly

    [Fact]
    public void AccumulateBinaryFrame_ReassemblesFragmented64KbPlus24BFrame()
    {
        var payload = RandomNumberGenerator.GetBytes(64 * 1024);
        var requestId = Guid.NewGuid();
        var fullFrame = WebSocketHandlerMiddleware.BuildBinaryFrame(requestId, 0, 1, payload);

        using var accumulator = new MemoryStream();

        // 拆成 3 段：跨过缓冲区边界
        var r1 = WebSocketHandlerMiddleware.AccumulateBinaryFrame(
            fullFrame.AsMemory(0, 30000), endOfMessage: false, accumulator);
        var r2 = WebSocketHandlerMiddleware.AccumulateBinaryFrame(
            fullFrame.AsMemory(30000, 35536), endOfMessage: false, accumulator);
        var r3 = WebSocketHandlerMiddleware.AccumulateBinaryFrame(
            fullFrame.AsMemory(65536, fullFrame.Length - 65536), endOfMessage: true, accumulator);

        Assert.Null(r1);
        Assert.Null(r2);
        Assert.NotNull(r3);
        Assert.Equal(fullFrame, r3.Value.ToArray());
    }

    [Fact]
    public void AccumulateBinaryFrame_SingleCompleteFrame_ReturnsDirectView()
    {
        var frame = RandomNumberGenerator.GetBytes(128);
        using var accumulator = new MemoryStream();

        var result = WebSocketHandlerMiddleware.AccumulateBinaryFrame(
            frame.AsMemory(), endOfMessage: true, accumulator);

        Assert.NotNull(result);
        Assert.Equal(0, accumulator.Length);
        Assert.Equal(frame, result.Value.ToArray());
    }

    // ------------------------------------------------------------ KeyProvider defensive copy regression

    [Fact]
    public void KeyProvider_GetMasterKey_ReturnsDefensiveCopy_ClearingDoesNotMutateSingleton()
    {
        var tempKeyFile = Path.Combine(Path.GetTempPath(), $"fus-test-key-{Guid.NewGuid():N}.key");
        try
        {
            var expectedKey = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(tempKeyFile, Convert.ToBase64String(expectedKey));

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Encryption:KeyFilePath"] = tempKeyFile,
                })
                .Build();

            var provider = new KeyProvider(config, NullLogger<KeyProvider>.Instance);

            var copy = provider.GetMasterKey(1);
            Assert.Equal(expectedKey, copy);

            Array.Clear(copy, 0, copy.Length);

            var afterClear = provider.GetMasterKey(1);
            Assert.Equal(expectedKey, afterClear);
            Assert.Contains(afterClear, b => b != 0);
        }
        finally
        {
            if (File.Exists(tempKeyFile)) File.Delete(tempKeyFile);
        }
    }

    [Fact]
    public async Task KeyProvider_WithAesGcmDecryptStream_MultipleSequentialDecrypts_PreservesMasterKey()
    {
        var tempKeyFile = Path.Combine(Path.GetTempPath(), $"fus-test-key-{Guid.NewGuid():N}.key");
        try
        {
            var expectedKey = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(tempKeyFile, Convert.ToBase64String(expectedKey));

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Encryption:KeyFilePath"] = tempKeyFile,
                })
                .Build();

            var provider = new KeyProvider(config, NullLogger<KeyProvider>.Instance);
            var plaintext = RandomNumberGenerator.GetBytes(64 * 1024 + 37);
            var ciphertext = EncryptBytes(plaintext, provider.GetMasterKey(1));

            // 1. Dispose()
            using (var ms1 = new MemoryStream(ciphertext))
            using (var dec1 = new AesGcmDecryptStream(ms1, provider))
            using (var out1 = new MemoryStream())
            {
                dec1.CopyTo(out1);
                Assert.Equal(plaintext, out1.ToArray());
            }

            // 2. DisposeAsync()
            await using (var ms2 = new MemoryStream(ciphertext))
            await using (var dec2 = new AesGcmDecryptStream(ms2, provider, leaveOpen: false))
            using (var out2 = new MemoryStream())
            {
                await dec2.CopyToAsync(out2);
                Assert.Equal(plaintext, out2.ToArray());
            }

            // 3. Third decrypt still uses intact master key
            await using (var ms3 = new MemoryStream(ciphertext))
            await using (var dec3 = new AesGcmDecryptStream(ms3, provider, leaveOpen: false))
            using (var out3 = new MemoryStream())
            {
                await dec3.CopyToAsync(out3);
                Assert.Equal(plaintext, out3.ToArray());
            }

            Assert.Equal(expectedKey, provider.GetMasterKey(1));
        }
        finally
        {
            if (File.Exists(tempKeyFile)) File.Delete(tempKeyFile);
        }
    }

    // ------------------------------------------------------------ Helpers

    private sealed class FakeKeyProvider : IKeyProvider
    {
        private readonly byte[] _masterKey;
        private readonly ushort _keyVersion;

        public FakeKeyProvider(byte[] masterKey, ushort keyVersion)
        {
            _masterKey = (byte[])masterKey.Clone();
            _keyVersion = keyVersion;
        }

        public ushort CurrentKeyVersion => _keyVersion;
        public byte[] GetMasterKey() => (byte[])_masterKey.Clone();
        public byte[] GetMasterKey(ushort version) =>
            version == _keyVersion ? (byte[])_masterKey.Clone() : throw new KeyNotFoundException($"Unknown key version {version}");
        public bool SupportsKeyVersion(ushort version) => version == _keyVersion;
        public byte[] RotateKey(ushort newVersion) => throw new NotSupportedException();
    }

    private sealed class TrackingMemoryStream : MemoryStream
    {
        public bool Disposed { get; private set; }

        public TrackingMemoryStream(byte[] buffer) : base(buffer) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return base.DisposeAsync();
        }
    }
}
