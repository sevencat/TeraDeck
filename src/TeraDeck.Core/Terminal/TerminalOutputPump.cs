using System.Threading.Channels;

namespace TeraDeck.Core.Terminal;

/// <summary>
/// 每个会话的有界输出泵（§5.3）：后端回调线程只做 <see cref="Enqueue"/>（非阻塞，满时丢弃最旧块），
/// UI 帧在 <see cref="Drain"/> 中批量取出交给 <see cref="TerminalEmulator.Feed"/>，再统一重绘。
/// </summary>
public sealed class TerminalOutputPump
{
    public const int DefaultCapacity = 256;

    private readonly Channel<byte[]> _channel;
    private long _dropped;

    public TerminalOutputPump(int capacity = DefaultCapacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    }

    public int Capacity { get; }

    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>入队一块原始字节；容量满时由 Channel 丢弃最旧块。</summary>
    public void Enqueue(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) return;
        byte[] copy = data.ToArray();
        if (!_channel.Writer.TryWrite(copy))
        {
            // TryWrite 在 DropOldest 下总能成功，除非已完成；这里统计失败次数兜底。
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>批量取出已入队的数据（最多 64 块，返回总块数与总字节数）。</summary>
    public int Drain(TerminalEmulator emulator, int maxChunks = 64)
    {
        int chunks = 0;
        while (chunks < maxChunks && _channel.Reader.TryRead(out byte[]? chunk))
        {
            emulator.Feed(chunk);
            chunks++;
        }
        return chunks;
    }

    /// <summary>把已入队的数据全部取出并追加到缓冲区，返回字节数（测试与诊断用）。</summary>
    public int DrainTo(List<byte[]> chunks)
    {
        int count = 0;
        while (_channel.Reader.TryRead(out byte[]? chunk))
        {
            chunks.Add(chunk);
            count++;
        }
        return count;
    }

    public bool TryDequeue(out byte[]? chunk) => _channel.Reader.TryRead(out chunk);

    public void Complete() => _channel.Writer.TryComplete();
}
