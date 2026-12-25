using System.Threading.Channels;

namespace ExitLink.Application.Common;

public enum EntryChangeKind
{
    Apply,
    Disable
}

public record EntryChange(long IpEntryId, EntryChangeKind Kind, IReadOnlyCollection<InboundUserRemoval>? InboundUserRemovals = null);

public record InboundUserRemoval(string InboundTag, IReadOnlyCollection<string> UserEmails);

public sealed class EntryChangeChannel
{
    // 不设上限：写入方（页面操作、后台任务）写完立即返回，不会因为 Xray 下发慢或暂时不可达被卡住。
    // 设上限的话写满要等待：全量同步会被下发速度拖住，消费循环异常退出后写入方会永久等待。
    // 积压只占少量内存，ReconcileWorker 按批合并消费。
    // 实际只有一个读者，但单读者实现不支持 Count，页面要显示积压数，所以不打开 SingleReader。
    private readonly Channel<EntryChange> _channel = Channel.CreateUnbounded<EntryChange>(new UnboundedChannelOptions
    {
        SingleReader = false,
        SingleWriter = false
    });

    /// <summary>还没被 ReconcileWorker 取走的下发任务数。</summary>
    public int PendingCount => _channel.Reader.CanCount ? _channel.Reader.Count : 0;

    public ValueTask EnqueueAsync(EntryChange c, CancellationToken ct) => _channel.Writer.WriteAsync(c, ct);

    public IAsyncEnumerable<EntryChange> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

    public async ValueTask<IReadOnlyList<EntryChange>> ReadBatchAsync(int maxBatchSize, CancellationToken ct)
        => await ReadBatchAsync(maxBatchSize, TimeSpan.Zero, ct);

    public async ValueTask<IReadOnlyList<EntryChange>> ReadBatchAsync(int maxBatchSize, TimeSpan batchWindow, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchSize, 1);

        var first = await _channel.Reader.ReadAsync(ct);
        var batch = new List<EntryChange> { first };

        if (batchWindow > TimeSpan.Zero && batch.Count < maxBatchSize)
        {
            try
            {
                await Task.Delay(batchWindow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
        }

        while (batch.Count < maxBatchSize && _channel.Reader.TryRead(out var next))
            batch.Add(next);

        return batch;
    }
}
