using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using NurseLink.Models;
using NurseLink.Server;

namespace NurseLink.Client;

/// <summary>호스트 서버와 통신. 이벤트는 백그라운드 스레드에서 올라오니 UI에선 Dispatcher로 넘기세요.</summary>
public sealed class LinkClient : IAsyncDisposable
{
    private HubConnection? _conn;
    private HttpClient? _http;
    private string _user = "";
    private NurseRole _role;

    public event Action<NurseTask>? TaskUpserted;
    public event Action<Guid>? TaskDeleted;
    public event Action<List<Reminder>>? RemindersChanged;
    public event Action<List<NurseTask>>? SnapshotReceived;
    public event Action<bool, string>? ConnectionChanged;

    public static string NormalizeBaseUrl(string host, int defaultPort)
    {
        host = host.Trim().TrimEnd('/');
        if (host.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return host;
        return host.Contains(':') ? $"http://{host}" : $"http://{host}:{defaultPort}";
    }

    public async Task<List<NurseTask>> ConnectAsync(string baseUrl, string user, NurseRole role, CancellationToken ct)
    {
        _user = user;
        _role = role;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(20) };
        _conn = new HubConnectionBuilder()
            .WithUrl(baseUrl + "/hub")
            .WithAutomaticReconnect(new ForeverRetry())
            .Build();

        _conn.On<NurseTask>(NurseHub.TaskUpserted, t => TaskUpserted?.Invoke(t));
        _conn.On<Guid>(NurseHub.TaskDeleted, id => TaskDeleted?.Invoke(id));
        _conn.On<List<Reminder>>(NurseHub.RemindersChanged, list => RemindersChanged?.Invoke(list));
        _conn.Reconnecting += _ =>
        {
            ConnectionChanged?.Invoke(false, "재연결 중…");
            return Task.CompletedTask;
        };
        _conn.Reconnected += async _ =>
        {
            SnapshotReceived?.Invoke(await JoinAsync());
            RemindersChanged?.Invoke(await GetRemindersAsync());
            ConnectionChanged?.Invoke(true, "연결됨");
        };
        _conn.Closed += _ =>
        {
            ConnectionChanged?.Invoke(false, "연결 끊김");
            return Task.CompletedTask;
        };

        await _conn.StartAsync(ct);
        return await JoinAsync();
    }

    private Task<List<NurseTask>> JoinAsync() =>
        _conn!.InvokeAsync<List<NurseTask>>(nameof(NurseHub.Join), _user, _role);

    public Task<NurseTask> SendTaskAsync(string text, string? rawTranscript, string? audioId,
        List<Assignment>? assignees = null, bool needsReview = false, string? assignNote = null,
        List<TaskSegment>? segments = null, List<string>? timePhrases = null) =>
        _conn!.InvokeAsync<NurseTask>(nameof(NurseHub.SendTask), text, rawTranscript, audioId, assignees, needsReview, assignNote,
            segments ?? [], timePhrases ?? []);

    // ───────── 알림 ─────────

    public Task<List<Reminder>> GetRemindersAsync() =>
        _conn!.InvokeAsync<List<Reminder>>(nameof(NurseHub.GetReminders));

    public Task<Reminder> AddReminderAsync(Guid? taskId, string title, DateTimeOffset dueAt, List<NurseRole> roles) =>
        _conn!.InvokeAsync<Reminder>(nameof(NurseHub.AddReminder), taskId, title, dueAt, roles);

    public Task UpdateReminderAsync(Guid id, string title, DateTimeOffset dueAt, List<NurseRole> roles) =>
        _conn!.InvokeAsync(nameof(NurseHub.UpdateReminder), id, title, dueAt, roles);

    public Task DeleteReminderAsync(Guid id) =>
        _conn!.InvokeAsync(nameof(NurseHub.DeleteReminder), id);

    public Task AckReminderAsync(Guid id) =>
        _conn!.InvokeAsync(nameof(NurseHub.AckReminder), id);

    public Task SnoozeReminderAsync(Guid id, int minutes) =>
        _conn!.InvokeAsync(nameof(NurseHub.SnoozeReminder), id, minutes);

    /// <summary>내 역할로 확인 (역할별 기록)</summary>
    public Task AckAsync(Guid id) =>
        _conn!.InvokeAsync(nameof(NurseHub.Ack), id);

    public Task DeleteTaskAsync(Guid id) =>
        _conn!.InvokeAsync(nameof(NurseHub.DeleteTask), id);

    public Task AddCommentAsync(Guid id, string text) =>
        _conn!.InvokeAsync(nameof(NurseHub.AddComment), id, text);

    public Task SetAssigneesAsync(Guid id, List<Assignment> assignees) =>
        _conn!.InvokeAsync(nameof(NurseHub.SetAssignees), id, assignees);

    public Task SetStateAsync(Guid id, TaskState state) =>
        _conn!.InvokeAsync(nameof(NurseHub.SetState), id, state);

    public Task MoveAsync(Guid id, TaskState state, double sortOrder) =>
        _conn!.InvokeAsync(nameof(NurseHub.Move), id, state, sortOrder);

    public async Task<string> UploadAudioAsync(byte[] wav)
    {
        using var content = new ByteArrayContent(wav);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var res = await _http!.PostAsync("audio", content);
        res.EnsureSuccessStatusCode();
        var result = await res.Content.ReadFromJsonAsync<AudioUploadResult>();
        return result!.Id;
    }

    public Task<byte[]> DownloadAudioAsync(string id) => _http!.GetByteArrayAsync($"audio/{id}");

    public async ValueTask DisposeAsync()
    {
        if (_conn != null) await _conn.DisposeAsync();
        _http?.Dispose();
    }

    /// <summary>호스트가 잠깐 꺼졌다 켜져도 계속 다시 붙도록.</summary>
    private sealed class ForeverRetry : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            TimeSpan.FromSeconds(context.PreviousRetryCount == 0 ? 0 : 3);
    }
}
