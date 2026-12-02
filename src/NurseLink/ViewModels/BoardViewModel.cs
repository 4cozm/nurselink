using System.Collections.ObjectModel;
using System.Windows.Media;
using NurseLink.Models;

namespace NurseLink.ViewModels;

/// <summary>카드 구석 휘장 하나. Ack = 이 역할의 확인 표시 (미확인 빨강·흐림 / 확인 초록 / 시작 후엔 표시 없음)</summary>
public sealed record AssigneeVm(NurseRole Role, bool IsSecondary, Views.AckMark Ack = Views.AckMark.None, string? Detail = null);

/// <summary>댓글 하나</summary>
public sealed record CommentVm(string Author, NurseRole Role, string Text, string TimeText);

/// <summary>
/// 역할별 몫 한 줄 (D: 줄 나눔 + 왼쪽 역할색 막대). Dim = 남의 몫이라 흐리게, Bold = 내 몫이라 진하게 (E).
/// </summary>
public sealed record SegmentVm(string Text, IReadOnlyList<Brush> Bars, bool Dim, bool Bold, IReadOnlyList<string> Phrases)
{
    public double TextOpacity => Dim ? 0.42 : 1.0;
    public System.Windows.FontWeight Weight => Bold ? System.Windows.FontWeights.SemiBold : System.Windows.FontWeights.Normal;
}

/// <summary>시간이 돼서 떠 있는 알림 카드</summary>
public sealed record DueReminderVm(Guid Id, string Title, string Header, string? TaskText)
{
    public bool HasTaskText => !string.IsNullOrWhiteSpace(TaskText);
}

/// <summary>카드 아래 ⏰ 칩</summary>
public sealed record ReminderChipVm(string Text, bool Done)
{
    public double ChipOpacity => Done ? 0.5 : 1.0;
}

public sealed class TaskVm(NurseTask model, NurseRole me, string myName) : ObservableObject
{
    public NurseTask Model { get; private set; } = model;

    public void Update(NurseTask m)
    {
        Model = m;
        OnPropertyChanged(string.Empty); // 모든 바인딩 갱신
    }

    public Guid Id => Model.Id;
    public string Text => Model.Text;
    public TaskState State => Model.State;

    // ───────── 역할별 몫 (D + E) · 시간 강조 · 알림 칩 ─────────

    private bool _emphasizeMine;
    private IReadOnlyList<ReminderChipVm> _reminderChips = [];

    /// <summary>true 면 내 몫만 진하게, 남의 몫은 흐리게 (담당자 보드). 전체 보기(차팅 등)에선 false.</summary>
    public bool EmphasizeMine
    {
        get => _emphasizeMine;
        set
        {
            if (Set(ref _emphasizeMine, value)) OnPropertyChanged(nameof(Segments));
        }
    }

    public IReadOnlyList<string> TimePhrases => Model.TimePhrases;
    public bool HasSegments => Model.Segments.Count > 0;
    public bool HasNoSegments => !HasSegments;

    public IReadOnlyList<SegmentVm> Segments => Model.Segments.Select(s =>
    {
        var mine = s.Roles.Contains(me);
        var emphasize = _emphasizeMine && IsAssignedToMe;
        return new SegmentVm(
            s.Text,
            s.Roles.Select(Views.RoleStyle.SolidColor).ToList(),
            Dim: emphasize && !mine,
            Bold: emphasize && mine,
            Model.TimePhrases);
    }).ToList();

    /// <summary>우측 상단 알림 카드용: 내 몫만 (없으면 전체 문장)</summary>
    public string MyText
    {
        get
        {
            var mine = Model.Segments.Where(s => s.Roles.Contains(me)).Select(s => s.Text).ToList();
            return mine.Count > 0 ? string.Join(" / ", mine) : Model.Text;
        }
    }

    /// <summary>예: "외 1건 (액팅)"</summary>
    public string OthersNote
    {
        get
        {
            var others = Model.Segments.Where(s => s.Roles.Count > 0 && !s.Roles.Contains(me)).ToList();
            if (others.Count == 0 || !Model.Segments.Any(s => s.Roles.Contains(me))) return "";
            var roles = others.SelectMany(s => s.Roles).Distinct().Select(r => r.Label());
            return $"외 {others.Count}건 ({string.Join("·", roles)})";
        }
    }

    public bool HasOthersNote => OthersNote.Length > 0;

    public IReadOnlyList<ReminderChipVm> ReminderChips => _reminderChips;
    public bool HasReminderChips => _reminderChips.Count > 0;

    public void SetReminders(IEnumerable<Reminder> reminders)
    {
        _reminderChips = reminders.OrderBy(r => r.DueAt).Select(r => new ReminderChipVm(
            $"⏰ {r.DueAt.ToLocalTime():HH:mm} {r.Title} · {string.Join("·", r.Roles.Select(x => x.Label()))}" + (r.Done ? " ✓" : ""),
            r.Done)).ToList();
        OnPropertyChanged(nameof(ReminderChips));
        OnPropertyChanged(nameof(HasReminderChips));
    }
    public DateTimeOffset CreatedAt => Model.CreatedAt;
    public double SortOrder => Model.SortOrder;
    public string? AudioId => Model.AudioId;
    public string? RawTranscript => Model.RawTranscript;

    /// <summary>내 역할이 담당에 들어 있고, 내가 보낸 게 아님</summary>
    public bool IsIncoming => Model.Assignees.Any(a => a.Role == me) && Model.FromUser != myName;

    /// <summary>
    /// 내가 확인해야 하는 업무 (우측 상단 알림·재알림 대상): 내 역할이 담당 + 내 역할은 아직 확인 안 함 + 아직 아무도 시작·완료·취소 안 함.
    /// 같은 업무라도 다른 역할이 확인한 것과 상관없이 내 알림은 남아 있음.
    /// </summary>
    public bool NeedsMyAck => IsIncoming && !Model.IsAckedBy(me) && State is TaskState.Unread or TaskState.Acknowledged;

    public bool IsMine => Model.FromUser == myName;
    /// <summary>내 역할이 담당 (1·2순위 상관없이)</summary>
    public bool IsAssignedToMe => Model.Assignees.Any(a => a.Role == me);

    /// <summary>
    /// 이 사용자 보드에서 보여줄 칸.
    ///  - 담당자: 시작 전(미확인·확인함) 업무는 "내 역할이 확인했는지"로만 정함 — 다른 사람이 확인·이동해도 내가 확인해야 넘어감
    ///  - 담당 아님(차팅 등 전체 보기): 전체 상태 그대로 (1순위 담당이 모두 확인해야 확인함)
    /// </summary>
    public TaskState DisplayState =>
        IsAssignedToMe && State is TaskState.Unread or TaskState.Acknowledged
            ? (Model.IsAckedBy(me) ? TaskState.Acknowledged : TaskState.Unread)
            : State;

    /// <summary>나는 확인했는데 다른 1순위 담당이 아직인 경우: "다른 담당 확인 대기 · 액팅·간호조무사"</summary>
    public string WaitingOthersText
    {
        get
        {
            if (!IsAssignedToMe || !Model.IsAckedBy(me) || State is not (TaskState.Unread or TaskState.Acknowledged)) return "";
            var waiting = Model.Assignees.Where(a => a.Priority <= 1 && !Model.IsAckedBy(a.Role)).Select(a => a.Role.Label()).ToList();
            return waiting.Count == 0 ? "" : "다른 담당 확인 대기 · " + string.Join("·", waiting);
        }
    }

    public bool IsWaitingOthers => WaitingOthersText.Length > 0;
    public bool IsSecondaryForMe => Model.Assignees.Any(a => a.Role == me && a.Priority > 1) && !Model.Assignees.Any(a => a.Role == me && a.Priority <= 1);

    public NurseRole FromRole => Model.FromRole;
    public string Header => $"{Model.FromRole.Label()} {Model.FromUser}";
    public string TimeText => Model.CreatedAt.ToLocalTime().ToString("HH:mm");
    public Brush RoleBrush => Views.RoleStyle.SolidColor(Model.FromRole);
    public bool HasAudio => !string.IsNullOrEmpty(Model.AudioId);

    /// <summary>담당 휘장들 (1순위 먼저) + 역할별 확인 표시</summary>
    public IReadOnlyList<AssigneeVm> Assignees =>
        Model.Assignees.OrderBy(a => a.Priority).ThenBy(a => a.Role).Select(a =>
        {
            var ack = Model.Acks.FirstOrDefault(x => x.Role == a.Role);
            var beforeStart = State is TaskState.Unread or TaskState.Acknowledged;
            var mark = !beforeStart ? Views.AckMark.None : ack != null ? Views.AckMark.Acked : Views.AckMark.Pending;
            var detail = a.Role.LongLabel() + (a.Priority > 1 ? " (2순위)" : "") +
                         (ack != null ? $" · {ack.User} {ack.At.ToLocalTime():HH:mm} 확인" : beforeStart ? " · 아직 확인 안 함" : "");
            return new AssigneeVm(a.Role, a.Priority > 1, mark, detail);
        }).ToList();

    public string AssigneeText => "담당: " + Model.Assignees.AssigneeText();

    // ───────── 상세 (카드를 클릭하면 전사 원문·원본 음성) ─────────

    private bool _isDetailOpen;

    public bool IsDetailOpen { get => _isDetailOpen; set => Set(ref _isDetailOpen, value); }

    public bool HasRawTranscript => !string.IsNullOrWhiteSpace(Model.RawTranscript);
    public bool HasDetails => HasRawTranscript || HasAudio || HasSegments;
    public bool HasNoDetails => !HasDetails;
    public string CardToolTip => (HasDetails ? "클릭: 전사 원문 · 원본 음성 보기\n" : "") +
                                 "끌기: 다른 칸으로 옮겨 상태 변경 (진행 중 · 종료)\n" +
                                 "우클릭: 진행 중 · 완료 · 취소 · 되돌리기 · 담당 · 삭제";

    // ───────── 댓글 ─────────

    private bool _isExpanded;

    /// <summary>카드에서 댓글 영역을 펼쳤는지 (이 PC 화면에서만)</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value)) OnPropertyChanged(nameof(ShowLastCommentPreview));
        }
    }

    public IReadOnlyList<CommentVm> Comments =>
        Model.Comments.OrderBy(c => c.CreatedAt)
            .Select(c => new CommentVm(c.Author, c.Role, c.Text, c.CreatedAt.ToLocalTime().ToString("HH:mm"))).ToList();

    public int CommentCount => Model.Comments.Count;
    public string CommentButtonText => CommentCount == 0 ? "💬 댓글" : $"💬 {CommentCount}";

    /// <summary>접혀 있을 때 보여줄 마지막 댓글 한 줄</summary>
    public string LastCommentPreview => Model.Comments.Count == 0 ? "" :
        $"💬 {Model.Comments[^1].Author}: {Model.Comments[^1].Text}";
    public bool ShowLastCommentPreview => !IsExpanded && CommentCount > 0;
    public bool NeedsReview => Model.NeedsReview;
    public string ReviewToolTip => "AI가 담당을 확신하지 못했어요. 우클릭해서 담당을 확인하세요." +
                                   (string.IsNullOrWhiteSpace(Model.AssignNote) ? "" : "\n이유: " + Model.AssignNote);

    public bool IsEdited =>
        !string.IsNullOrWhiteSpace(Model.RawTranscript) && Model.RawTranscript.Trim() != Model.Text.Trim();

    /// <summary>시작·완료·취소한 사람 (확인 여부는 휘장 테두리로 보여주므로 여기엔 안 씀)</summary>
    public string StatusLine => Model.State switch
    {
        TaskState.InProgress => $"▶ 진행 중 · {Model.UpdatedBy} {Model.UpdatedAt.ToLocalTime():HH:mm}",
        TaskState.Done => $"✅ 완료 · {Model.UpdatedBy} {Model.UpdatedAt.ToLocalTime():HH:mm}",
        TaskState.Canceled => $"✖ 취소 · {Model.UpdatedBy} {Model.UpdatedAt.ToLocalTime():HH:mm}",
        _ => "",
    };
    public bool HasStatusLine => StatusLine.Length > 0;

    /// <summary>[확인]: 내 역할이 담당이고 아직 확인 안 했고, 아직 아무도 시작 안 함</summary>
    public bool CanAck => IsAssignedToMe && !Model.IsAckedBy(me) && State is TaskState.Unread or TaskState.Acknowledged;
    public bool CanStart => State is TaskState.Unread or TaskState.Acknowledged;
    public bool CanDone => Model.IsOpen;
    public bool CanCancel => Model.IsOpen;
    public bool CanReopen => Model.IsClosed;
}

public enum BoardFilter
{
    All = 0,
    Incoming = 1,
    Outgoing = 2,
}

/// <summary>칸반 4열 + 우측 상단 수신 카드 목록을 관리합니다. UI 스레드에서만 호출하세요.</summary>
public sealed class BoardViewModel(NurseRole me, string myName = "") : ObservableObject
{
    private readonly Dictionary<Guid, TaskVm> _all = new();
    private BoardFilter _filter;

    // 칸반 4칸: 미확인 · 확인함 · 진행 중 · 종료(완료+취소)
    public ObservableCollection<TaskVm> Unread { get; } = [];
    public ObservableCollection<TaskVm> Acknowledged { get; } = [];
    public ObservableCollection<TaskVm> InProgress { get; } = [];
    public ObservableCollection<TaskVm> Closed { get; } = [];

    /// <summary>내가(내 역할이) 확인해야 하는 업무 — 직접 확인하거나 누군가 시작·완료·취소할 때까지 계속 떠 있음</summary>
    public ObservableCollection<TaskVm> Incoming { get; } = [];

    public BoardFilter Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value)) Rebuild();
        }
    }

    private bool _showAll = true;

    /// <summary>false 면 나에게 배정됐거나(2순위 포함) 내가 보낸 업무만 보임 (설정 "다른 사람 업무도 보기")</summary>
    public bool ShowAll
    {
        get => _showAll;
        set
        {
            if (Set(ref _showAll, value)) Rebuild();
        }
    }

    /// <summary>이 사용자의 보드에 보여도 되는 업무인가</summary>
    private bool IsVisibleToMe(TaskVm vm) => _showAll || vm.IsAssignedToMe || vm.IsMine;

    // ───────── 알림 ─────────

    private List<Reminder> _reminders = [];

    /// <summary>전체 알림 목록 (호스트가 바뀔 때마다 통째로 보내줌)</summary>
    public IReadOnlyList<Reminder> AllReminders => _reminders;

    /// <summary>내 보드에 보여줄 알림 (알림 관리 창): 전체 보기면 전부, 아니면 내 역할 대상이거나 내가 만든 것</summary>
    public IEnumerable<Reminder> VisibleReminders =>
        _reminders.Where(r => _showAll || r.Roles.Contains(me) || r.CreatedBy == myName);

    /// <summary>지금 울려야 하는 내 알림 (시간이 됐고, 내 역할 대상이고, 아직 확인 안 됨)</summary>
    public IEnumerable<Reminder> DueForMe(DateTimeOffset now) =>
        _reminders.Where(r => !r.Done && r.DueAt <= now && r.Roles.Contains(me));

    public event Action? RemindersUpdated;

    /// <summary>우측 상단에 떠 있는 "시간이 된 내 알림"</summary>
    public ObservableCollection<DueReminderVm> DueReminders { get; } = [];

    /// <summary>시간이 된 알림을 화면 목록과 맞춤. 새로 울릴 게 생기면 true (알림음용).</summary>
    public bool RefreshDue(DateTimeOffset now)
    {
        var due = DueForMe(now).OrderBy(r => r.DueAt).ToList();
        var dueIds = due.Select(r => r.Id).ToHashSet();
        foreach (var gone in DueReminders.Where(d => !dueIds.Contains(d.Id)).ToList()) DueReminders.Remove(gone);

        var added = false;
        foreach (var r in due.Where(r => DueReminders.All(d => d.Id != r.Id)))
        {
            var taskText = r.TaskId is { } tid && _all.TryGetValue(tid, out var vm) ? vm.Text : null;
            DueReminders.Add(new DueReminderVm(r.Id, r.Title, $"⏰ 알림 · {r.DueAt.ToLocalTime():HH:mm}", taskText));
            added = true;
        }
        return added;
    }

    public void SetReminders(List<Reminder> list)
    {
        _reminders = list;
        foreach (var vm in _all.Values) vm.SetReminders(list.Where(r => r.TaskId == vm.Id));
        RemindersUpdated?.Invoke();
    }

    public void Load(IEnumerable<NurseTask> tasks)
    {
        _all.Clear();
        foreach (var t in tasks) _all[t.Id] = new TaskVm(t, me, myName);
        Rebuild();
    }

    /// <summary>다른 PC(또는 내가) 삭제한 업무를 화면에서 뺌</summary>
    public void Remove(Guid id)
    {
        if (!_all.Remove(id, out var vm)) return;
        RemoveEverywhere(vm);
    }

    /// <summary>
    /// AI 가 "기존 업무"로 참고할 열린 업무 (미확인·진행 중, 최근 순, 최대 30개).
    /// 내 보드에 보이는 것만 — 안 보이는 남의 업무를 음성으로 완료 처리하지 않도록.
    /// </summary>
    public List<NurseTask> OpenTasks() =>
        _all.Values.Where(IsVisibleToMe).Select(v => v.Model)
            .Where(t => t.IsOpen)
            .OrderByDescending(t => t.CreatedAt)
            .Take(30)
            .ToList();

    /// <summary>
    /// 반환값: 알림음을 울려야 하면 true.
    ///  - 나에게 새로 도착한 업무 (나중에 담당으로 추가된 경우 포함)
    ///  - 내가 보냈거나 내가 담당인 업무에 다른 사람이 댓글을 단 경우
    /// </summary>
    public bool Upsert(NurseTask task)
    {
        var wasForMe = false;
        if (_all.TryGetValue(task.Id, out var vm))
        {
            var oldComments = vm.CommentCount;
            var newComment = task.Comments.Count > oldComments ? task.Comments[^1] : null;
            if (newComment != null && newComment.Author != myName && (vm.IsMine || vm.IsAssignedToMe))
            {
                RemoveEverywhere(vm);
                vm.Update(task);
                Place(vm);
                return true;
            }
            wasForMe = vm.NeedsMyAck;
            RemoveEverywhere(vm);
            vm.Update(task);
        }
        else
        {
            vm = new TaskVm(task, me, myName);
            _all[task.Id] = vm;
        }

        Place(vm);
        return !wasForMe && vm.NeedsMyAck;
    }

    private void Rebuild()
    {
        Unread.Clear();
        Acknowledged.Clear();
        InProgress.Clear();
        Closed.Clear();
        Incoming.Clear();
        foreach (var vm in _all.Values) Place(vm);
    }

    private void Place(TaskVm vm)
    {
        vm.EmphasizeMine = !_showAll; // 담당자 보드(내 업무만 보기)에선 내 몫만 진하게
        vm.SetReminders(_reminders.Where(r => r.TaskId == vm.Id));
        if (vm.NeedsMyAck) InsertSorted(Incoming, vm);

        var visible = IsVisibleToMe(vm) && _filter switch
        {
            BoardFilter.Incoming => vm.IsIncoming,
            BoardFilter.Outgoing => vm.IsMine,
            _ => true,
        };
        if (visible) InsertSorted(Column(vm.DisplayState), vm); // 내가 확인한 건 내 보드에선 확인함 칸
    }

    private void RemoveEverywhere(TaskVm vm)
    {
        Unread.Remove(vm);
        Acknowledged.Remove(vm);
        InProgress.Remove(vm);
        Closed.Remove(vm);
        Incoming.Remove(vm);
    }

    private ObservableCollection<TaskVm> Column(TaskState state) => state switch
    {
        TaskState.Acknowledged => Acknowledged,
        TaskState.InProgress => InProgress,
        TaskState.Done or TaskState.Canceled => Closed,
        _ => Unread,
    };

    /// <summary>SortOrder 오름차순(작을수록 위), 같으면 최신이 위</summary>
    private static void InsertSorted(ObservableCollection<TaskVm> list, TaskVm vm)
    {
        var i = 0;
        while (i < list.Count && Before(list[i], vm)) i++;
        list.Insert(i, vm);
    }

    private static bool Before(TaskVm a, TaskVm b) =>
        a.SortOrder < b.SortOrder || (a.SortOrder == b.SortOrder && a.CreatedAt >= b.CreatedAt);

    /// <summary>드롭 위치(index, 끌고 있는 카드 제외 기준)에 들어갈 SortOrder 계산</summary>
    public static double SortOrderAt(IReadOnlyList<TaskVm> others, int index)
    {
        if (others.Count == 0) return 0;
        if (index <= 0) return others[0].SortOrder - 1000;
        if (index >= others.Count) return others[^1].SortOrder + 1000;
        return (others[index - 1].SortOrder + others[index].SortOrder) / 2;
    }

    public ObservableCollection<TaskVm> ColumnFor(TaskState state) => Column(state);
}
