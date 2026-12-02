using Microsoft.AspNetCore.SignalR;
using NurseLink.Models;

namespace NurseLink.Server;

/// <summary>
/// 모든 PC가 같은 보드를 보므로 변경은 전부 Clients.All 로 브로드캐스트합니다.
/// 알림(팝업)을 띄울지는 각 클라이언트가 Assignees 에 자기 역할이 있는지 보고 결정합니다.
/// </summary>
public sealed class NurseHub(TaskStore store, ReminderStore reminders) : Hub
{
    public const string TaskUpserted = "TaskUpserted";
    public const string TaskDeleted = "TaskDeleted";
    public const string RemindersChanged = "RemindersChanged";

    public List<NurseTask> Join(string user, NurseRole role)
    {
        Context.Items["user"] = user;
        Context.Items["role"] = role;
        return store.Snapshot();
    }

    public async Task<NurseTask> SendTask(string text, string? rawTranscript, string? audioId,
        List<Assignment>? assignees, bool needsReview, string? assignNote,
        List<TaskSegment>? segments = null, List<string>? timePhrases = null)
    {
        var (user, role) = Me();
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new HubException("빈 메시지는 보낼 수 없습니다.");
        assignees = Normalize(assignees);
        if (assignees.Count == 0) assignees = role.DefaultAssignees();

        var now = DateTimeOffset.Now;
        var task = new NurseTask
        {
            Id = Guid.NewGuid(),
            Text = text,
            RawTranscript = rawTranscript,
            FromUser = user,
            FromRole = role,
            ToRole = assignees[0].Role,
            Assignees = assignees,
            NeedsReview = needsReview,
            AssignNote = needsReview ? assignNote : null,
            Segments = (segments ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Text)).ToList(),
            TimePhrases = (timePhrases ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
            State = TaskState.Unread,
            AudioId = audioId,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = user,
        };
        store.Add(task);
        await Clients.All.SendAsync(TaskUpserted, task);
        return task;
    }

    /// <summary>사람이 담당을 고침 (우클릭 메뉴) — 사람이 확인했으므로 "배정 확인" 표시는 지움</summary>
    public async Task SetAssignees(Guid id, List<Assignment> assignees)
    {
        var (user, _) = Me();
        assignees = Normalize(assignees);
        if (assignees.Count == 0) throw new HubException("담당은 최소 1명 이상이어야 합니다.");
        var task = store.Update(id, t =>
        {
            t.Assignees = assignees;
            t.ToRole = assignees[0].Role;
            t.NeedsReview = false;
            t.AssignNote = null;
            t.UpdatedAt = DateTimeOffset.Now;
            t.UpdatedBy = user;
        });
        if (task != null) await Clients.All.SendAsync(TaskUpserted, task);
    }

    /// <summary>업무 삭제 — 모든 PC 의 보드에서 사라짐 (되돌릴 수 없음)</summary>
    public async Task DeleteTask(Guid id)
    {
        Me();
        if (store.Remove(id)) await Clients.All.SendAsync(TaskDeleted, id);
        if (reminders.RemoveForTask(id)) await BroadcastReminders(); // 연결된 알림도 함께 삭제
    }

    // ───────── 알림 (시간이 정해진 팔로우업·일정) ─────────

    public List<Reminder> GetReminders()
    {
        Me();
        return reminders.Snapshot();
    }

    /// <summary>알림 추가 (AI 가 찾은 것 또는 알림 관리 창에서 직접)</summary>
    public async Task<Reminder> AddReminder(Guid? taskId, string title, DateTimeOffset dueAt, List<NurseRole> roles)
    {
        var (user, role) = Me();
        var r = new Reminder
        {
            Id = Guid.NewGuid(),
            TaskId = taskId,
            Title = string.IsNullOrWhiteSpace(title) ? "알림" : title.Trim(),
            DueAt = dueAt,
            Roles = roles is { Count: > 0 } ? roles.Distinct().ToList() : [role],
            CreatedBy = user,
            CreatedAt = DateTimeOffset.Now,
        };
        reminders.Add(r);
        await BroadcastReminders();
        return r;
    }

    /// <summary>알림 관리 창에서 수정 (시간·내용·대상). 시간을 바꾸면 다시 울리도록 확인 상태를 풂.</summary>
    public async Task UpdateReminder(Guid id, string title, DateTimeOffset dueAt, List<NurseRole> roles)
    {
        Me();
        if (roles is not { Count: > 0 }) throw new HubException("알림 대상은 최소 1개 역할이어야 해요.");
        var ok = reminders.Update(id, r =>
        {
            if (r.DueAt != dueAt) r.Done = false;
            r.Title = string.IsNullOrWhiteSpace(title) ? r.Title : title.Trim();
            r.DueAt = dueAt;
            r.Roles = roles.Distinct().ToList();
        });
        if (ok) await BroadcastReminders();
    }

    public async Task DeleteReminder(Guid id)
    {
        Me();
        if (reminders.Remove(id)) await BroadcastReminders();
    }

    /// <summary>시간이 된 알림 확인 (대상 역할 중 누구든 확인하면 끝)</summary>
    public async Task AckReminder(Guid id)
    {
        var (user, _) = Me();
        var ok = reminders.Update(id, r =>
        {
            r.Done = true;
            r.DoneBy = user;
            r.DoneAt = DateTimeOffset.Now;
        });
        if (ok) await BroadcastReminders();
    }

    /// <summary>"N분 뒤 다시" — 지금부터 N분 뒤로 미룸</summary>
    public async Task SnoozeReminder(Guid id, int minutes)
    {
        Me();
        var ok = reminders.Update(id, r =>
        {
            r.DueAt = DateTimeOffset.Now.AddMinutes(Math.Clamp(minutes, 1, 240));
            r.Done = false;
        });
        if (ok) await BroadcastReminders();
    }

    private Task BroadcastReminders() => Clients.All.SendAsync(RemindersChanged, reminders.Snapshot());

    /// <summary>업무에 댓글 (추가 질문·메모)</summary>
    public async Task AddComment(Guid id, string text)
    {
        var (user, role) = Me();
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        var task = store.Update(id, t => t.Comments.Add(new TaskComment
        {
            Id = Guid.NewGuid(),
            Author = user,
            Role = role,
            Text = text,
            CreatedAt = DateTimeOffset.Now,
        }));
        if (task != null) await Clients.All.SendAsync(TaskUpserted, task);
    }

    /// <summary>같은 역할 중복 제거 (1순위 우선), 1순위 먼저 정렬</summary>
    private static List<Assignment> Normalize(List<Assignment>? list) =>
        (list ?? [])
            .Where(a => Enum.IsDefined(a.Role))
            .GroupBy(a => a.Role)
            .Select(g => new Assignment(g.Key, g.Min(a => a.Priority) <= 1 ? 1 : 2))
            .OrderBy(a => a.Priority).ThenBy(a => a.Role)
            .ToList();

    /// <summary>
    /// 내 역할로 확인. 확인은 역할별로 기록되고, 1순위 담당이 모두 확인하면 업무가 "확인함"으로 넘어감 (규칙 A).
    /// 이미 시작·완료·취소된 업무는 확인할 필요가 없으므로 무시.
    /// </summary>
    public async Task Ack(Guid id)
    {
        var (user, role) = Me();
        var task = store.Update(id, t => ApplyAck(t, user, role), moveToTop: false);
        if (task != null) await Clients.All.SendAsync(TaskUpserted, task);
    }

    internal static void ApplyAck(NurseTask t, string user, NurseRole role)
    {
        if (!t.Assignees.Any(a => a.Role == role)) throw new HubException("내 역할이 담당이 아니라서 확인할 수 없어요.");
        if (t.State is not (TaskState.Unread or TaskState.Acknowledged)) return;
        if (!t.IsAckedBy(role)) t.Acks.Add(new TaskAck { Role = role, User = user, At = DateTimeOffset.Now });
        if (t.State == TaskState.Unread && t.AllPrimaryAcked) t.State = TaskState.Acknowledged;
    }

    /// <summary>담당자가 확인 없이 바로 시작·완료·취소하면, 본 것이 분명하므로 그 역할의 확인으로도 기록</summary>
    private static void RecordImplicitAck(NurseTask t, string user, NurseRole role)
    {
        if (t.Assignees.Any(a => a.Role == role) && !t.IsAckedBy(role))
            t.Acks.Add(new TaskAck { Role = role, User = user, At = DateTimeOffset.Now });
    }

    /// <summary>버튼·메뉴로 상태 변경 (진행 중 / 완료 / 취소 / 되돌리기) — 바뀐 칸의 맨 위로. 미확인으로는 못 돌림.</summary>
    public async Task SetState(Guid id, TaskState state)
    {
        if (state == TaskState.Unread) throw new HubException("이미 확인된 업무는 미확인으로 되돌릴 수 없어요.");
        var (user, role) = Me();
        var task = store.Update(id, t => ApplySetState(t, state, user, role), moveToTop: true);
        if (task != null) await Clients.All.SendAsync(TaskUpserted, task);
    }

    /// <summary>상태 변경 규칙 (PC 보드와 모바일 페이지가 같이 씀)</summary>
    internal static void ApplySetState(NurseTask t, TaskState state, string user, NurseRole role)
    {
        if (state == TaskState.Unread) throw new HubException("이미 확인된 업무는 미확인으로 되돌릴 수 없어요.");
        if (t.State == state) return;
        if (state == TaskState.Acknowledged && t.State == TaskState.Unread)
        {
            ApplyAck(t, user, role); // 미확인 업무의 "확인"은 역할별 기록
            return;
        }
        // 그 외: 시작(진행 중) / 완료 / 취소 / 종료된 업무 되돌리기(→ 확인함)
        RecordImplicitAck(t, user, role);
        t.State = state;
        t.UpdatedAt = DateTimeOffset.Now;
        t.UpdatedBy = user;
    }

    /// <summary>드래그 앤 드롭 — 원하는 칸의 원하는 위치로 (sortOrder 는 위아래 카드 사이 값)</summary>
    public async Task Move(Guid id, TaskState state, double sortOrder)
    {
        var (user, role) = Me();
        var task = store.Update(id, t =>
        {
            // "확인함" 칸으로 끌기 = 내 역할로 확인 (역할별 기록). 전체 상태를 강제로 확인함으로 만들지 않음 —
            // 1순위 담당이 모두 확인해야 자동으로 확인함이 됨. 담당이 아니면 확인할 몫이 없으므로 거절.
            if (state == TaskState.Acknowledged && t.State is TaskState.Unread or TaskState.Acknowledged)
            {
                if (!t.IsAckedBy(role)) ApplyAck(t, user, role);
                t.SortOrder = sortOrder;
                return;
            }
            if (state == t.State || (t.IsClosed && state is TaskState.Done or TaskState.Canceled))
            {
                t.SortOrder = sortOrder; // 같은 칸 안에서 순서만 바꿈 → "누가 처리했는지"는 그대로
                return;
            }
            // 미확인으로 되돌리기는 막음. 진행 중·종료로는 누구든 옮길 수 있고 모두에게 적용
            // (끈 사람이 담당이면 그 역할의 확인도 함께 기록)
            if (state == TaskState.Unread)
                throw new HubException("이미 확인된 업무는 미확인으로 되돌릴 수 없어요.");
            RecordImplicitAck(t, user, role);
            t.State = state;
            t.SortOrder = sortOrder;
            t.UpdatedAt = DateTimeOffset.Now;
            t.UpdatedBy = user;
        });
        if (task != null) await Clients.All.SendAsync(TaskUpserted, task);
    }

    private (string User, NurseRole Role) Me()
    {
        if (Context.Items.TryGetValue("user", out var u) && Context.Items.TryGetValue("role", out var r))
            return ((string)u!, (NurseRole)r!);
        throw new HubException("Join 을 먼저 호출해야 합니다.");
    }
}
