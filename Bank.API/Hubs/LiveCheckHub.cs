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
    private const string SessionNotActiveEvent = "SessionNotActive";
    private const string SessionNotActiveSentKey = "SessionNotActiveSent";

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
        var userId = GetUserId();
        if (!await _permissions.CanCheckAsync(userId, Context.ConnectionAborted))
        {
            _logger.LogWarning("[LiveCheck] Connection rejected (no permission): User={UserId} Conn={ConnId}", userId, Context.ConnectionId);
            throw new HubException("ليس لديك صلاحية التشييك.");
        }

        _logger.LogInformation("[LiveCheck] Connected: User={UserId} Conn={ConnId}", userId, Context.ConnectionId);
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
                "[LiveCheck] Connection {ConnId} called StartSession while Session={SessionId} was still active — finalizing old session first",
                Context.ConnectionId, existingState.SessionId);
            existingState.StopRequested = true;
            await FinalizeSessionAsync(Context.ConnectionId, existingState, closeReason: "ReplacedByNewStartSession");
        }

        Guid? createdSessionId = null;
        ILiveCheckAiSession? aiSession = null;
        LiveCheckConnectionState? state = null;
        try
        {
            var (session, checkFileId) = await _sessionService.CreateSessionAsync(userId, recorderName, district, street, excelSheetName);
            createdSessionId = session.Id;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            aiSession = await _aiConnector.StartSessionAsync(session.Id, Context.ConnectionAborted);
            sw.Stop();

            _logger.LogInformation(
                "[LiveCheck] Session started: Session={SessionId} User={UserId} Conn={ConnId} CheckFile={CheckFileId} AiConnectMs={Ms}",
                session.Id, userId, Context.ConnectionId, checkFileId, sw.ElapsedMilliseconds);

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
            Context.Items.Remove(SessionNotActiveSentKey);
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
            _logger.LogError(ex, "[LiveCheck] Failed to start session for User={UserId} Conn={ConnId} Session={SessionId}", userId, Context.ConnectionId, createdSessionId);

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
                    _logger.LogError(rollbackEx, "[LiveCheck] Failed to rollback/clean up Session={SessionId}", createdSessionId.Value);
                }
            }

            if (state is not null && _connections.RemoveIfSame(Context.ConnectionId, state))
            {
                state.Failed = true;
                state.StopRequested = true;
                await FinalizeSessionAsync(Context.ConnectionId, state, closeReason: "StartSessionFailed");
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
        if (state is null)
        {
            if (!Context.Items.ContainsKey(SessionNotActiveSentKey))
            {
                Context.Items[SessionNotActiveSentKey] = true;
                _logger.LogWarning(
                    "[LiveCheck] Audio received with NO active session (likely silent reconnect): Conn={ConnId} Bytes={Bytes}",
                    Context.ConnectionId, chunk?.Length ?? 0);

                await Clients.Caller.SendAsync(SessionNotActiveEvent, new
                {
                    message = "انتهت جلسة التشييك أو انقطع الاتصال، يرجى إعادة البدء."
                });
            }
            return;
        }

        if (chunk is null || chunk.Length == 0) return;

        var count = Interlocked.Increment(ref state.ChunksReceived);
        Interlocked.Add(ref state.TotalAudioBytes, chunk.Length);
        var now = DateTime.UtcNow;
        state.LastChunkAt = now;

        if (count == 1)
        {
            state.FirstChunkAt = now;
            _logger.LogInformation(
                "[LiveCheck] First audio chunk received: Session={SessionId} Conn={ConnId} Bytes={Bytes}",
                state.SessionId, Context.ConnectionId, chunk.Length);
        }

        try
        {
            await state.AiSession.SendAudioChunkAsync(chunk, Context.ConnectionAborted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[LiveCheck] Failed forwarding audio chunk #{ChunkNo} ({Bytes}B): Session={SessionId} Conn={ConnId}",
                count, chunk.Length, state.SessionId, Context.ConnectionId);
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
        if (!_connections.TryRemove(Context.ConnectionId, out var state) || state is null)
        {
            _logger.LogWarning("[LiveCheck] StopSession called but no active session found: Conn={ConnId}", Context.ConnectionId);
            return;
        }

        state.StopRequested = true;
        Context.Items[SessionNotActiveSentKey] = true;

        await FinalizeSessionAsync(Context.ConnectionId, state, closeReason: "ClientStopSession");
        await Clients.Caller.SendAsync("SessionStopped", new { sessionId = state.SessionId });
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var hasActiveSession = _connections.TryRemove(Context.ConnectionId, out var state) && state is not null;

        // لو exception != null يبقى النت رمش أو عدّى الـ ClientTimeout؛ لو null يبقى فلاتر قفل الاتصال بنفسه
        _logger.LogWarning(
            exception,
            "[LiveCheck] Disconnected: Conn={ConnId} HadActiveSession={HasSession} Session={SessionId} Clean={IsClean} Reason={Error}",
            Context.ConnectionId, hasActiveSession, state?.SessionId, exception is null, exception?.Message ?? "ClientClosed");

        if (hasActiveSession)
        {
            state!.StopRequested = true;
            await FinalizeSessionAsync(
                Context.ConnectionId,
                state,
                closeReason: exception is null ? "ClientDisconnectedClean" : "ClientNetworkDrop");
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

                var plateCount = Interlocked.Increment(ref state.PlatesSentCount);
                state.LastPlateAt = DateTime.UtcNow;
                if (plateCount == 1)
                {
                    _logger.LogInformation("[LiveCheck] First plate detected: Session={SessionId} Plate={Plate}", state.SessionId, result.NormalizedPlate);
                }
            }

            // لو اللوب خلص واليوزر أصلاً ما عملش Stop ولا فصل نت -> الـ AI هو اللي قفل علينا فجأة!
            if (!state.StopRequested && !state.ListenCts.IsCancellationRequested)
            {
                _logger.LogError(
                    "[LiveCheck] AI closed WebSocket UNEXPECTEDLY mid-session: Session={SessionId} Conn={ConnId} Chunks={Chunks} Plates={Plates}",
                    state.SessionId, connectionId, state.ChunksReceived, state.PlatesSentCount);

                state.Failed = true;
                var removedByListener = _connections.RemoveIfSame(connectionId, state);

                try
                {
                    await _hubContext.Clients.Client(connectionId).SendAsync("AiDisconnected", new
                    {
                        message = "انقطع الاتصال بخدمة التحليل الصوتي، يرجى إعادة البدء."
                    });
                }
                catch (Exception notifyEx)
                {
                    _logger.LogDebug(notifyEx, "[LiveCheck] Failed to notify client of unexpected AI close: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
                }

                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ILiveCheckSessionService>()
                    .MarkSessionFailedAsync(state.SessionId, "سيرفر الـ AI أغلق الاتصال بشكل مفاجئ أثناء الجلسة.", CancellationToken.None);

                if (removedByListener)
                {
                    await state.AiSession.DisposeAsync();
                    state.ListenCts.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // متوقع لما StopSession/Disconnect يلغي الـ CancellationToken — مش error حقيقي
        }
        catch (Exception ex) when (state.ListenCts.IsCancellationRequested)
        {
            // الإلغاء ممكن يوصل من الـ DB driver كـ exception تاني غير OperationCanceledException
            _logger.LogWarning(ex, "[LiveCheck] AI listen loop interrupted by stop: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[LiveCheck] AI listen loop failed: Session={SessionId} Conn={ConnId} Chunks={Chunks} Plates={Plates}",
                state.SessionId, connectionId, state.ChunksReceived, state.PlatesSentCount);
            state.Failed = true;
            var removedByListener = _connections.RemoveIfSame(connectionId, state);

            try
            {
                await _hubContext.Clients.Client(connectionId).SendAsync("AiDisconnected", new { message = ex.Message });
            }
            catch (Exception notifyEx)
            {
                _logger.LogDebug(notifyEx, "[LiveCheck] Failed to notify client of AI error: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
            }

            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ILiveCheckSessionService>()
                .MarkSessionFailedAsync(state.SessionId, ex.Message, CancellationToken.None);

            if (removedByListener)
            {
                await state.AiSession.DisposeAsync();
                state.ListenCts.Dispose();
            }
        }
    }

    private async Task FinalizeSessionAsync(string connectionId, LiveCheckConnectionState state, string closeReason = "Unknown")
    {
        var flushTimedOut = false;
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
                flushTimedOut = true;
                _logger.LogWarning("[LiveCheck] AI stop flush timed out after {Timeout}: Session={SessionId} Conn={ConnId}", AiStopTimeout, state.SessionId, connectionId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[LiveCheck] Error during AI stop flush: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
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
                    _logger.LogWarning(ex, "[LiveCheck] AI listen loop ended with error/timeout: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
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
                _logger.LogWarning(ex, "[LiveCheck] Error closing AI session: Session={SessionId} Conn={ConnId}", state.SessionId, connectionId);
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

            var durationSec = (DateTime.UtcNow - state.StartedAt).TotalSeconds;
            var audioKb = state.TotalAudioBytes / 1024.0;
            var sinceLastChunkSec = state.LastChunkAt.HasValue ? (DateTime.UtcNow - state.LastChunkAt.Value).TotalSeconds : -1;
            var sinceLastPlateSec = state.LastPlateAt.HasValue ? (DateTime.UtcNow - state.LastPlateAt.Value).TotalSeconds : -1;

            _logger.LogInformation(
                "[LiveCheck] Session finalized: Session={SessionId} User={UserId} Conn={ConnId} Reason={Reason} " +
                "DurationSec={Duration:F1} Chunks={Chunks} AudioKB={AudioKB:F1} Plates={Plates} " +
                "LastChunkAgoSec={LastChunkAgo:F1} LastPlateAgoSec={LastPlateAgo:F1} FlushTimedOut={TimedOut} Failed={Failed}",
                state.SessionId, state.UserId, connectionId, closeReason,
                durationSec, state.ChunksReceived, audioKb, state.PlatesSentCount,
                sinceLastChunkSec, sinceLastPlateSec, flushTimedOut, state.Failed);
        }
    }

    private Guid GetUserId() => Guid.Parse(Context.User!.FindFirst(ClaimTypes.NameIdentifier)!.Value);
}
