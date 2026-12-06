using System.Security.Claims;
using Bank.Services.Interfaces;
using Bank.Services.Interfaces.ILiveCheck;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bank.API.Hubs;

/// <summary>
/// كل اتصال Flutter بيعمله هنا بيمر بالمراحل: StartSession → SendAudioChunk*
/// (وUpdateLocation* بالتوازي) → StopSession (أو انقطاع مفاجئ بيتعامل معاه OnDisconnectedAsync).
///
/// ملحوظة أداء/تصميم مهمة: SignalR بيعمل instance جديدة من الكلاس ده لكل
/// استدعاء method، فمينفعش نخزّن حالة (زي اتصال الـ AI المفتوح) كـ instance
/// field عادي — عشان كده استخدمنا ILiveCheckConnectionManager (singleton)
/// بيمسك الحالة دي مربوطة بـ Context.ConnectionId.
/// </summary>
[Authorize]
public class LiveCheckHub : Hub
{
    private readonly ILiveCheckSessionService _sessionService;
    private readonly ILiveCheckAiConnector _aiConnector;
    private readonly ILiveCheckConnectionManager _connections;
    private readonly IPermissionService _permissions;
    private readonly IHubContext<LiveCheckHub> _hubContext;
    private readonly ILogger<LiveCheckHub> _logger;
    private readonly IServiceScopeFactory _scopeFactory;

    private static readonly TimeSpan AiStopTimeout = TimeSpan.FromSeconds(5);

    public LiveCheckHub(
        ILiveCheckSessionService sessionService, ILiveCheckAiConnector aiConnector,
        ILiveCheckConnectionManager connections, IPermissionService permissions,
        IHubContext<LiveCheckHub> hubContext, ILogger<LiveCheckHub> logger,
        IServiceScopeFactory scopeFactory)
    {
        _sessionService = sessionService;
        _aiConnector = aiConnector;
        _connections = connections;
        _permissions = permissions;
        _hubContext = hubContext;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    public override async Task OnConnectedAsync()
    {
        if (!await _permissions.CanCheckAsync(GetUserId(), Context.ConnectionAborted))
            throw new HubException("ليس لديك صلاحية التشييك.");

        await base.OnConnectedAsync();
    }

    // اسم المسجل والحي والشارع اختياريين — الموبايل يقدر يبعت null أو "".
    public async Task StartSession(string? recorderName, string? district, string? street, string? excelSheetName)
    {
        var userId = GetUserId();
        if (!await _permissions.CanCheckAsync(userId, Context.ConnectionAborted))
            throw new HubException("ليس لديك صلاحية التشييك.");

        // لو فيه جلسة قديمة لسه مفتوحة على نفس الاتصال (مثلاً Start اتنادت من غير Stop)، نقفلها بنظافة الأول
        if (_connections.TryRemove(Context.ConnectionId, out var existingState) && existingState is not null)
        {
            _logger.LogWarning(
                "Connection {ConnectionId} called StartSession while CheckSession {SessionId} was still active — finalizing old session first",
                Context.ConnectionId, existingState.SessionId);
            await FinalizeSessionAsync(Context.ConnectionId, existingState);
        }

        Guid? createdSessionId = null;
        ILiveCheckAiSession? aiSession = null;
        LiveCheckConnectionState? state = null;
        try
        {
            var (session, checkFileId) = await _sessionService.CreateSessionAsync(userId, recorderName, district, street, excelSheetName);
            createdSessionId = session.Id;

            aiSession = await _aiConnector.StartSessionAsync(Context.ConnectionAborted);

            state = new LiveCheckConnectionState
            {
                SessionId = session.Id,
                UserId = userId,
                GroupId = session.GroupId,
                CheckFileId = checkFileId,
                District = session.District,
                Street = session.Street,
                AiSession = aiSession
            };

            _connections.Add(Context.ConnectionId, state);
            state.ListenTask = ListenForDetectionsAsync(Context.ConnectionId, state);

            await Clients.Caller.SendAsync("SessionStarted", new
            {
                sessionId = session.Id,
                displayName = session.DisplayName,
                recorderName = session.RecorderName,
                District = session.District,
                Street = session.Street
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start live check session for user {UserId}", userId);

            if (createdSessionId.HasValue)
            {
                try
                {
                    await _sessionService.MarkSessionFailedAsync(
                        createdSessionId.Value,
                        "تعذّر الاتصال بخدمة الـ AI أثناء بدء الجلسة.",
                        CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogError(rollbackEx, "Failed to rollback/clean up CheckSession {SessionId}", createdSessionId.Value);
                }
            }

            if (state is not null && _connections.RemoveIfSame(Context.ConnectionId, state))
            {
                state.Failed = true;
                await FinalizeSessionAsync(Context.ConnectionId, state);
            }
            else if (state is null && aiSession is not null)
            {
                await aiSession.DisposeAsync();
            }

            try
            {
                await Clients.Caller.SendAsync("Error", new { message = "تعذّر بدء جلسة التشييك." });
            }
            catch (Exception notifyEx)
            {
                _logger.LogDebug(notifyEx, "Failed to notify caller of StartSession error for connection {ConnectionId}", Context.ConnectionId);
            }
        }
    }

    public async Task SendAudioChunk(byte[] chunk)
    {
        var state = _connections.Get(Context.ConnectionId);
        if (state is null) return;

        try
        {
            await state.AiSession.SendAudioChunkAsync(chunk, Context.ConnectionAborted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to forward audio chunk for connection {ConnectionId}", Context.ConnectionId);
        }
    }

    public Task UpdateLocation(double latitude, double longitude)
    {
        var state = _connections.Get(Context.ConnectionId);
        if (state is not null)
        {
            state.LastLatitude = latitude;
            state.LastLongitude = longitude;
        }
        return Task.CompletedTask;
    }

    public async Task StopSession()
    {
        // سحب ذرّي: لو اتسحبت هنا، OnDisconnectedAsync مش هيلاقيها، وأي SendAudioChunk بعدها هتتجاهل بهدوء
        if (!_connections.TryRemove(Context.ConnectionId, out var state) || state is null) return;

        await FinalizeSessionAsync(Context.ConnectionId, state);
        await Clients.Caller.SendAsync("SessionStopped", new { sessionId = state.SessionId });
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (_connections.TryRemove(Context.ConnectionId, out var state) && state is not null)
        {
            _logger.LogInformation("Connection {ConnectionId} dropped unexpectedly — finalizing CheckSession {SessionId}", Context.ConnectionId, state.SessionId);
            await FinalizeSessionAsync(Context.ConnectionId, state);
        }

        await base.OnDisconnectedAsync(exception);
    }

    private async Task ListenForDetectionsAsync(string connectionId, LiveCheckConnectionState state)
    {
        try
        {
            await foreach (var plateEvent in state.AiSession.ReadDetectionsAsync(state.ListenCts.Token))
            {
                // الـ loop ده عايش طول الجلسة، بعد ما scope الـ StartSession (والـ DbContext بتاعه)
                // اتقفل — فكل حدث بياخد scope جديد بدل _sessionService بتاع الـ Hub.
                using var scope = _scopeFactory.CreateScope();
                var sessionService = scope.ServiceProvider.GetRequiredService<ILiveCheckSessionService>();

                // الـ ٣ أنواع بترجع نفس شكل الـ DTO (LiveCheckPlateResultDto) وبتتبعت
                // كلهم تحت نفس إيفنت "PlateChecked" — الفلاتر بيعمل upsert بالـ Id
                // اللي جوّه النتيجة: Id جديد = صف جديد، Id موجود قبل كده = تحديث لصف
                // ظاهر بالفعل (ده حال الـ correction والـ replacement).
                var result = plateEvent switch
                {
                    PlateDetectedEvent detected => await sessionService.ProcessDetectionAsync(
                        state.SessionId, state.UserId, state.GroupId, state.CheckFileId, state.District, state.Street,
                        state.LastLatitude, state.LastLongitude,
                        new AiPlateDetectedEvent(detected.PlateNumber, detected.VehicleType, detected.TimestampMs),
                        Bank.Shared.Enums.CheckType.Live, CancellationToken.None),

                    PlateCorrectionEvent correction => await sessionService.ProcessCorrectionAsync(
                        state.SessionId, state.CheckFileId, correction.NewPlateNumber, correction.VehicleType, CancellationToken.None),

                    PlateReplacementEvent replacement => await sessionService.ProcessReplacementAsync(
                        state.SessionId, state.CheckFileId, replacement.OldPlateNumber, replacement.NewPlateNumber,
                        replacement.VehicleType, CancellationToken.None),

                    _ => null
                };

                if (result is null)
                {
                    // الـ Service بيسجّل اللوج بنفسه لو رفض الحدث (مثلًا تصحيح وصل
                    // من غير اكتشاف سابق، أو replacement للوحة مش موجودة في الجلسة).
                    continue;
                }

                await _hubContext.Clients.Client(connectionId).SendAsync("PlateChecked", result);
            }
        }
        catch (OperationCanceledException)
        {
            // متوقع لما StopSession/Disconnect يلغي الـ CancellationToken — مش error حقيقي
        }
        catch (Exception ex) when (state.ListenCts.IsCancellationRequested)
        {
            // الإلغاء ممكن يوصل من الـ DB driver كـ exception تاني غير OperationCanceledException
            _logger.LogWarning(ex, "AI listen loop interrupted by stop for connection {ConnectionId}", connectionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI listen loop failed for connection {ConnectionId}", connectionId);
            state.Failed = true;
            await _hubContext.Clients.Client(connectionId).SendAsync("AiDisconnected", new { message = ex.Message });
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ILiveCheckSessionService>()
                .MarkSessionFailedAsync(state.SessionId, ex.Message, CancellationToken.None);
            _connections.RemoveIfSame(connectionId, state);
        }
    }

    private async Task FinalizeSessionAsync(string connectionId, LiveCheckConnectionState state)
    {
        try
        {
            // 1) إرسال stop وانتظار الـ flush بنفس الـ timeout الموحّد
            try
            {
                using var stopCts = new CancellationTokenSource(AiStopTimeout);
                await state.AiSession.SendStopAsync(stopCts.Token);
                if (state.ListenTask is not null)
                    await state.ListenTask.WaitAsync(stopCts.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("AI stop flush timed out after {Timeout} for connection {ConnectionId}", AiStopTimeout, connectionId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during AI stop flush for connection {ConnectionId}", connectionId);
            }

            // 2) إيقاف اللوب بحد أقصى ثانيتين
            state.ListenCts.Cancel();
            if (state.ListenTask is not null)
            {
                try
                {
                    using var cancelWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await state.ListenTask.WaitAsync(cancelWaitCts.Token);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "AI listen loop ended with error/timeout for connection {ConnectionId}", connectionId);
                }
            }

            // 3) إغلاق الـ WebSocket بـ timeout (بدل CancellationToken.None)
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await state.AiSession.CloseAsync(closeCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing AI session for connection {ConnectionId}", connectionId);
            }

            // 4) تحديث حالة الجلسة في الداتابيز
            if (!state.Failed)
                await _sessionService.CompleteSessionAsync(state.SessionId, CancellationToken.None);
        }
        finally
        {
            _connections.RemoveIfSame(connectionId, state);
            await state.AiSession.DisposeAsync();
            if (state.ListenTask is null || state.ListenTask.IsCompleted)
                state.ListenCts.Dispose();
        }
    }

    private Guid GetUserId() => Guid.Parse(Context.User!.FindFirst(ClaimTypes.NameIdentifier)!.Value);
}
