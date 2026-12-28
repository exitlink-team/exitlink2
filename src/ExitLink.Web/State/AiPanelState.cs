using ExitLink.Web.Services;

namespace ExitLink.Web.State;

/// <summary>
/// 站内 AI 浮窗的会话状态。Scoped（每个浏览器连接一份）：
/// 切到别的页面再回来，聊天记录、拖动位置、待确认操作都还在。
/// </summary>
public sealed class AiPanelState
{
    public bool Open { get; private set; }
    public bool Busy { get; set; }
    public string Draft { get; set; } = string.Empty;
    public string? Error { get; set; }
    public AiPending? Pending { get; set; }

    /// <summary>当前页面聚焦的节点 / 时间窗，代理日志页会写进来。</summary>
    public long? EntryId { get; set; }
    public string? EntryName { get; set; }
    public int? Minutes { get; set; }

    public List<AiChat> Messages { get; } = new();
    public List<AiTrace> LastTraces { get; } = new();

    public void SetTraces(IEnumerable<AiTrace> traces)
    {
        LastTraces.Clear();
        LastTraces.AddRange(traces);
    }

    public event Action? Changed;

    public void OpenPanel()
    {
        Open = true;
        Notify();
    }

    public void ClosePanel()
    {
        Open = false;
        Notify();
    }

    public void Reset()
    {
        Messages.Clear();
        LastTraces.Clear();
        Pending = null;
        Error = null;
        Draft = string.Empty;
        Busy = false;
        Notify();
    }

    /// <summary>离开代理日志页时把「节点 / 时间窗」清掉，聊天记录和待确认操作保留。</summary>
    public void ClearLogContext()
    {
        if (EntryId is null && EntryName is null && Minutes is null) return;
        EntryId = null;
        EntryName = null;
        Minutes = null;
        Notify();
    }

    public void Context(long? entryId, string? entryName, int? minutes)
    {
        EntryId = entryId;
        EntryName = entryName;
        Minutes = minutes;
    }

    public AiContext Snapshot() => new(EntryId, EntryName, Minutes);

    public void Notify() => Changed?.Invoke();
}
