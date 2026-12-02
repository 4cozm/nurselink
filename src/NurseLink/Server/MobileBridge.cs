using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Protocol;
using NurseLink.Models;

namespace NurseLink.Server;

/// <summary>클라우드 MQTT 브로커 접속 정보 (appsettings.local.json 의 Mqtt* 값)</summary>
public sealed record MqttConfig(string Host, int Port, bool UseTls, string? Username, string? Password, string TopicPrefix);

/// <summary>
/// 모바일 페이지(GitHub Pages)와 호스트 보드를 잇는 다리. 휴대폰은 브라우저라 SignalR(LAN) 대신 클라우드 MQTT 로 붙습니다.
///  - {prefix}/board          : 호스트 → 휴대폰. 보드 전체(가볍게 줄인 것). retained 라 접속하자마자 받음
///  - {prefix}/host           : "online" / "offline" (retained, 끊기면 브로커가 offline 을 대신 보냄)
///  - {prefix}/cmd            : 휴대폰 → 호스트. 로그인 확인 · 상태 변경(확인/시작/완료/취소/다시 열기)
///  - {prefix}/reply/{client} : 호스트 → 그 휴대폰. 명령 결과
/// 판정은 전부 호스트가 함 (PC 보드와 같은 규칙: 미확인으로 되돌리기 불가, 담당만 확인 등).
/// </summary>
public sealed partial class MobileBridge(MqttConfig cfg, TaskStore store, IHubContext<NurseHub> hub, PushService push) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxClosedTasks = 40;

    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private IMqttClient? _client;
    private int _publishPending;

    /// <summary>화면 표시용 (보드 머리말의 📱 표시)</summary>
    public static bool IsConnected { get; private set; }
    public static string? LastError { get; private set; }
    public static event Action? StatusChanged;

    private string T(string sub) => $"{cfg.TopicPrefix.TrimEnd('/')}/{sub}";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        store.Changed += OnStoreChanged;
        store.Added += push.NotifyNewTask;
        var factory = new MqttClientFactory();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = factory.CreateMqttClient();
                try
                {
                    client.ApplicationMessageReceivedAsync += e => HandleAsync(client, e);
                    var b = new MqttClientOptionsBuilder()
                        .WithTcpServer(cfg.Host, cfg.Port)
                        .WithClientId("nurselink-host-" + Guid.NewGuid().ToString("N")[..8])
                        .WithCleanSession()
                        .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
                        .WithWillTopic(T("host"))
                        .WithWillPayload("offline")
                        .WithWillRetain()
                        .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
                    if (!string.IsNullOrEmpty(cfg.Username)) b = b.WithCredentials(cfg.Username, cfg.Password);
                    if (cfg.UseTls) b = b.WithTlsOptions(o => o.UseTls());

                    var result = await client.ConnectAsync(b.Build(), ct);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                        throw new InvalidOperationException(result.ResultCode == MqttClientConnectResultCode.NotAuthorized
                            ? "브로커 계정(사용자 이름·비밀번호)이 틀려요"
                            : $"브로커 연결 거부: {result.ResultCode} {result.ReasonString}");
                    await client.SubscribeAsync(factory.CreateSubscribeOptionsBuilder()
                        .WithTopicFilter(T("cmd"), MqttQualityOfServiceLevel.AtLeastOnce).Build(), ct);
                    _client = client;
                    SetStatus(true, null);
                    await PublishAsync(T("host"), "online", retain: true);
                    await PublishBoardAsync();

                    while (client.IsConnected && !ct.IsCancellationRequested)
                        await Task.Delay(1000, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus(false, ex.Message);
                }
                _client = null;
                SetStatus(false, LastError);
                await Task.Delay(5000, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
        finally
        {
            store.Changed -= OnStoreChanged;
            store.Added -= push.NotifyNewTask;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_client is { IsConnected: true } c)
        {
            try
            {
                await PublishAsync(T("host"), "offline", retain: true);
                await c.DisconnectAsync(cancellationToken: cancellationToken);
            }
            catch { /* 종료 중 */ }
        }
        await base.StopAsync(cancellationToken);
        SetStatus(false, null);
    }

    private static void SetStatus(bool connected, string? error)
    {
        if (IsConnected == connected && LastError == error) return;
        IsConnected = connected;
        LastError = error;
        StatusChanged?.Invoke();
    }

    // ───────── 호스트 → 휴대폰 ─────────

    /// <summary>업무가 연달아 바뀌어도 0.25초에 한 번만 보냄</summary>
    private void OnStoreChanged()
    {
        if (Interlocked.Exchange(ref _publishPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(250);
            Interlocked.Exchange(ref _publishPending, 0);
            try { await PublishBoardAsync(); } catch { /* 다음 변경 때 다시 */ }
        });
    }

    private Task PublishBoardAsync()
    {
        var all = store.Snapshot();
        var closed = all.Where(t => t.IsClosed).OrderByDescending(t => t.UpdatedAt).Take(MaxClosedTasks);
        var tasks = all.Where(t => t.IsOpen).Concat(closed).Select(t => new
        {
            id = t.Id,
            text = t.Text,
            state = (int)t.State,
            from = t.FromUser,
            fromRole = (int)t.FromRole,
            createdAt = t.CreatedAt,
            updatedAt = t.UpdatedAt,
            updatedBy = t.UpdatedBy,
            sortOrder = t.SortOrder,
            needsReview = t.NeedsReview,
            assignees = t.Assignees.Select(a => new { role = (int)a.Role, priority = a.Priority }),
            acks = t.Acks.Select(a => new { role = (int)a.Role, user = a.User, at = a.At }),
            segments = t.Segments.Select(s => new { text = s.Text, roles = s.Roles.Select(r => (int)r) }),
            timePhrases = t.TimePhrases,
            comments = t.Comments.Count,
        });
        var json = JsonSerializer.Serialize(new { v = 1, at = DateTimeOffset.Now, tasks }, Json);
        return PublishAsync(T("board"), json, retain: true);
    }

    private async Task PublishAsync(string topic, string payload, bool retain)
    {
        if (_client is not { IsConnected: true } c) return;
        var msg = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Encoding.UTF8.GetBytes(payload))
            .WithContentType("application/json")
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        await _publishGate.WaitAsync();
        try { await c.PublishAsync(msg); }
        finally { _publishGate.Release(); }
    }

    // ───────── 휴대폰 → 호스트 ─────────

    private sealed record PushKeys(string? P256dh, string? Auth);
    private sealed record PushSub(string? Endpoint, PushKeys? Keys);
    private sealed record MobileCommand(string? Id, string? ClientId, string? Account, string? Password, string? Action, Guid? Task, PushSub? Subscription);

    [GeneratedRegex("^[A-Za-z0-9_-]{4,48}$")]
    private static partial Regex ClientIdPattern();

    private async Task HandleAsync(IMqttClient client, MqttApplicationMessageReceivedEventArgs e)
    {
        MobileCommand? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<MobileCommand>(e.ApplicationMessage.ConvertPayloadToString(), Json);
        }
        catch
        {
            return; // 형식이 틀린 메시지는 무시
        }
        // 답장 토픽에 들어가므로 '/', '+', '#' 같은 글자는 받지 않음
        if (cmd?.ClientId is not { } clientId || !ClientIdPattern().IsMatch(clientId)) return;

        object reply;
        try
        {
            reply = await ExecuteAsync(cmd);
        }
        catch (HubException ex)
        {
            reply = new { id = cmd.Id, ok = false, error = ex.Message };
        }
        catch (Exception ex)
        {
            reply = new { id = cmd.Id, ok = false, error = "처리하지 못했어요: " + ex.Message };
        }
        await PublishAsync(T("reply/" + clientId), JsonSerializer.Serialize(reply, Json), retain: false);
    }

    private async Task<object> ExecuteAsync(MobileCommand cmd)
    {
        var account = DemoAccounts.Find(cmd.Account ?? "", cmd.Password ?? "");
        if (account == null) throw new HubException("아이디 또는 비밀번호가 틀려요.");

        if (cmd.Action == "login")
            return new { id = cmd.Id, ok = true, name = account.DisplayName, role = (int)account.Role, vapidKey = push.PublicKey };

        if (cmd.Action == "push-subscribe")
        {
            if (cmd.Subscription is not { Endpoint: { } ep, Keys: { P256dh: { } p256dh, Auth: { } auth } } || !PushService.IsAllowedEndpoint(ep))
                throw new HubException("알림 구독 정보가 올바르지 않아요.");
            var sub = new PushSubscription(ep, p256dh, auth, (int)account.Role, account.DisplayName, DateTimeOffset.Now);
            push.Subscribe(sub);
            var sent = await push.SendAsync(sub, "NurseLink 알림 켜짐", $"{account.DisplayName} 님, 새 업무가 오면 여기로 알려 드릴게요.", "welcome");
            if (!sent) throw new HubException("알림 등록은 했지만 시험 알림을 보내지 못했어요: " + push.LastError);
            return new { id = cmd.Id, ok = true };
        }
        if (cmd.Action == "push-unsubscribe")
        {
            if (cmd.Subscription?.Endpoint is { } ep) push.Unsubscribe(ep);
            return new { id = cmd.Id, ok = true };
        }

        if (cmd.Task is not { } taskId) throw new HubException("업무가 지정되지 않았어요.");
        var (user, role) = (account.DisplayName, account.Role);

        Action<NurseTask> mutate = cmd.Action switch
        {
            "ack" => t => NurseHub.ApplyAck(t, user, role),
            "start" => t => NurseHub.ApplySetState(t, TaskState.InProgress, user, role),
            "done" => t => NurseHub.ApplySetState(t, TaskState.Done, user, role),
            "cancel" => t => NurseHub.ApplySetState(t, TaskState.Canceled, user, role),
            "reopen" => t =>
            {
                if (!t.IsClosed) throw new HubException("종료된 업무만 다시 열 수 있어요.");
                NurseHub.ApplySetState(t, TaskState.Acknowledged, user, role);
            },
            _ => throw new HubException("모바일에서는 상태 변경만 할 수 있어요."),
        };

        var task = store.Update(taskId, mutate, moveToTop: cmd.Action != "ack")
                   ?? throw new HubException("이미 삭제된 업무예요.");
        await hub.Clients.All.SendAsync(NurseHub.TaskUpserted, task);
        return new { id = cmd.Id, ok = true };
    }
}
