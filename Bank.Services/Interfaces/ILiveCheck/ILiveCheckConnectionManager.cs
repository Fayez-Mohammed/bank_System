using System.Diagnostics.CodeAnalysis;
using Bank.Services.Interfaces;

namespace Bank.Services.Interfaces;

/// <summary>
/// SignalR بيعمل instance جديدة من الـ Hub كل استدعاء method، فمش نقدر نخزن
/// حالة (زي اتصال الـ AI المفتوح) جوه الـ Hub نفسه. الحل القياسي: singleton
/// بيمسك الحالة دي مربوطة بـ ConnectionId.
/// </summary>
public class LiveCheckConnectionState
{
    public Guid SessionId { get; set; }
    public Guid UserId { get; set; }
    public Guid? GroupId { get; set; }
    public Guid? CheckFileId { get; set; }
    public string? District { get; set; }
    public string? Street { get; set; }
    public ILiveCheckAiSession AiSession { get; set; } = null!;
    public double? LastLatitude { get; set; }
    public double? LastLongitude { get; set; }
    public CancellationTokenSource ListenCts { get; set; } = new();
    // الـ Task بتاع ListenForDetectionsAsync — عشان عند الإيقاف نستنى آخر نتايج الـ AI قبل ما نقفل.
    public Task ListenTask { get; set; } = Task.CompletedTask;
    // بيتعلّم true لو الـ listen loop فشل وعلّم الجلسة Failed — عشان الإيقاف ميكتبش عليها Completed.
    public bool Failed { get; set; }

    // عدّادات تشخيص خفيفة في الميموري لملخص الجلسة عند الإغلاق.
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    public long ChunksReceived;
    public long TotalAudioBytes;
    public long PlatesSentCount;
    public DateTime? FirstChunkAt { get; set; }
    public DateTime? LastChunkAt { get; set; }
    public DateTime? LastPlateAt { get; set; }
    public volatile bool StopRequested;
}

public interface ILiveCheckConnectionManager
{
    void Add(string connectionId, LiveCheckConnectionState state);
    LiveCheckConnectionState? Get(string connectionId);
    void Remove(string connectionId);
    bool TryRemove(string connectionId, [NotNullWhen(true)] out LiveCheckConnectionState? state);
    bool RemoveIfSame(string connectionId, LiveCheckConnectionState state);
}
