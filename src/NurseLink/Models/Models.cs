namespace NurseLink.Models;

/// <summary>병동 인력 역할</summary>
public enum NurseRole
{
    Charting = 0,     // 간호사 (차팅)
    Acting = 1,       // 간호사 (액팅)
    Transporter = 2,  // 이송기사
    NurseAide = 3,    // 간호조무사
    Caregiver = 4,    // 간병사
    CareWorker = 5,   // 요양보호사
}

/// <summary>
/// 업무 상태. 숫자는 저장 파일과 호환되도록 유지 (예전 1 = "확인·아직 못 함" → 지금의 Acknowledged).
/// 미확인으로는 되돌릴 수 없음.
/// </summary>
public enum TaskState
{
    Unread = 0,        // 미확인 — 1순위 담당 중 아직 확인 안 한 역할이 있음
    Acknowledged = 1,  // 확인함 — 1순위 담당이 모두 확인, 아직 시작 전
    Done = 2,          // 완료 (종료 칸)
    Canceled = 3,      // 취소 (종료 칸)
    InProgress = 4,    // 진행 중 — 누군가 시작함
}

/// <summary>역할별 확인 기록 (같은 역할 중 누구든 한 명이 확인하면 그 역할은 확인됨)</summary>
public sealed class TaskAck
{
    public NurseRole Role { get; set; }
    public string User { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>업무 담당 역할 하나. Priority 1 = 주 담당, 2 = 함께 할 수 있는 역할</summary>
public sealed class Assignment
{
    public NurseRole Role { get; set; }
    public int Priority { get; set; } = 1;

    public Assignment() { }
    public Assignment(NurseRole role, int priority = 1)
    {
        Role = role;
        Priority = priority;
    }
}

/// <summary>병동 인력 사이에 오가는 업무 한 건. 서버와 클라이언트가 같은 타입을 씁니다.</summary>
public sealed class NurseTask
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
    /// <summary>수정 전 STT 원문. 직접 입력이면 null.</summary>
    public string? RawTranscript { get; set; }
    public string FromUser { get; set; } = "";
    public NurseRole FromRole { get; set; }
    /// <summary>(구버전 호환용) 예전 1:1 수신 역할. 새 업무는 Assignees 를 씁니다.</summary>
    public NurseRole ToRole { get; set; }
    /// <summary>담당 역할들 (여러 명 가능). AI 가 정하고 사람이 우클릭으로 고칠 수 있음.</summary>
    public List<Assignment> Assignees { get; set; } = [];
    /// <summary>AI 가 담당을 확신하지 못함 → 카드에 "배정 확인" 표시</summary>
    public bool NeedsReview { get; set; }
    /// <summary>배정 확인이 필요한 이유 (AI 메모)</summary>
    public string? AssignNote { get; set; }
    public TaskState State { get; set; }
    /// <summary>같은 칸 안에서의 우선순위. 작을수록 위. 드래그로 바꿈.</summary>
    public double SortOrder { get; set; }
    public string? AudioId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    /// <summary>추가 질문·메모 (댓글)</summary>
    public List<TaskComment> Comments { get; set; } = [];
    /// <summary>역할별 확인 기록</summary>
    public List<TaskAck> Acks { get; set; } = [];

    /// <summary>
    /// 여러 역할이 서로 다른 일을 맡은 경우의 역할별 몫 (예: 액팅 = 데노간 투여, 조무사·간병사 = 아이스팩).
    /// 비어 있으면 한 문장 그대로 보여줌.
    /// </summary>
    public List<TaskSegment> Segments { get; set; } = [];

    /// <summary>주황색으로 강조할 시간 문구 (예: "30분 뒤에 열 팔로우업")</summary>
    public List<string> TimePhrases { get; set; } = [];

    public bool IsAckedBy(NurseRole role) => Acks.Any(a => a.Role == role);
    public bool IsOpen => State is TaskState.Unread or TaskState.Acknowledged or TaskState.InProgress;
    public bool IsClosed => State is TaskState.Done or TaskState.Canceled;

    /// <summary>규칙 A: 1순위 담당이 모두 확인했는가 (1순위가 없으면 아무나 한 명)</summary>
    public bool AllPrimaryAcked
    {
        get
        {
            var primary = Assignees.Where(a => a.Priority <= 1).Select(a => a.Role).ToList();
            return primary.Count == 0 ? Acks.Count > 0 : primary.All(IsAckedBy);
        }
    }
}

/// <summary>업무 안의 한 역할(들) 몫. Roles 가 비면 말한 사람 본인의 메모 등 (색 막대 없음)</summary>
public sealed class TaskSegment
{
    public string Text { get; set; } = "";
    public List<NurseRole> Roles { get; set; } = [];
}

/// <summary>시간이 정해진 팔로우업·일정 알림. 대상 역할에게 시간이 되면 뜸.</summary>
public sealed class Reminder
{
    public Guid Id { get; set; }
    /// <summary>연결된 업무 (없으면 직접 만든 알림)</summary>
    public Guid? TaskId { get; set; }
    /// <summary>짧은 제목 (예: "1205호 열 팔로우업")</summary>
    public string Title { get; set; } = "";
    public DateTimeOffset DueAt { get; set; }
    /// <summary>알림 받을 역할들</summary>
    public List<NurseRole> Roles { get; set; } = [];
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>확인 처리됨 (더 이상 안 뜸)</summary>
    public bool Done { get; set; }
    public string? DoneBy { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
}

/// <summary>AI 가 찾아낸, 아직 만들지 않은 알림 (확인 화면에서 보여주고 보낼 때 생성)</summary>
public sealed class ReminderDraft
{
    public string Title { get; set; } = "";
    public string Phrase { get; set; } = "";
    public DateTimeOffset DueAt { get; set; }
    public List<NurseRole> Roles { get; set; } = [];
}

public sealed class TaskComment
{
    public Guid Id { get; set; }
    public string Author { get; set; } = "";
    public NurseRole Role { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>AI 가 음성 한 마디에서 뽑아낸 보드 동작</summary>
public enum BoardActionKind
{
    Create,   // 새 업무
    Update,   // 기존 업무 상태 변경 (완료/확인/취소)
    Comment,  // 기존 업무에 댓글
}

public sealed class BoardAction
{
    public BoardActionKind Kind { get; set; }
    /// <summary>Create: 업무 내용 / Comment: 댓글 내용</summary>
    public string Text { get; set; } = "";
    public List<Assignment> Assignees { get; set; } = [];
    public bool NeedsReview { get; set; }
    public string? Note { get; set; }
    /// <summary>Update / Comment 대상 업무</summary>
    public Guid? TaskId { get; set; }
    public string? TaskText { get; set; }
    public TaskState? State { get; set; }

    // Create 전용
    public List<TaskSegment> Segments { get; set; } = [];
    public List<string> TimePhrases { get; set; } = [];
    public List<ReminderDraft> Reminders { get; set; } = [];
}

public sealed record DemoAccount(string Id, string Password, string DisplayName, NurseRole Role);

/// <summary>데모용 고정 계정 (역할별 1개). 로그인 화면에서 역할을 바꿀 수도 있습니다.</summary>
public static class DemoAccounts
{
    public static readonly IReadOnlyList<DemoAccount> All =
    [
        new("chart", "1234", "김차팅", NurseRole.Charting),
        new("acting", "1234", "박액팅", NurseRole.Acting),
        new("trans", "1234", "이이송", NurseRole.Transporter),
        new("aide", "1234", "최조무", NurseRole.NurseAide),
        new("carer", "1234", "정간병", NurseRole.Caregiver),
        new("helper", "1234", "한요양", NurseRole.CareWorker),
    ];

    public static DemoAccount? FindById(string id) =>
        All.FirstOrDefault(a => string.Equals(a.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    public static DemoAccount? Find(string id, string password) =>
        FindById(id) is { } a && a.Password == password ? a : null;
}

public static class ModelText
{
    public static readonly NurseRole[] AllRoles = Enum.GetValues<NurseRole>();

    /// <summary>AI 없이 보낼 때 기본 담당: 차팅이 말하면 액팅, 그 외엔 차팅</summary>
    public static List<Assignment> DefaultAssignees(this NurseRole from) =>
        [new(from == NurseRole.Charting ? NurseRole.Acting : NurseRole.Charting)];

    public static string Label(this NurseRole role) => role switch
    {
        NurseRole.Charting => "차팅",
        NurseRole.Acting => "액팅",
        NurseRole.Transporter => "이송기사",
        NurseRole.NurseAide => "간호조무사",
        NurseRole.Caregiver => "간병사",
        NurseRole.CareWorker => "요양보호사",
        _ => role.ToString(),
    };

    public static string LongLabel(this NurseRole role) => role switch
    {
        NurseRole.Charting => "간호사 (차팅)",
        NurseRole.Acting => "간호사 (액팅)",
        _ => role.Label(),
    };

    public static string Label(this TaskState state) => state switch
    {
        TaskState.Unread => "미확인",
        TaskState.Acknowledged => "확인함",
        TaskState.InProgress => "진행 중",
        TaskState.Done => "완료",
        TaskState.Canceled => "취소",
        _ => state.ToString(),
    };

    public static string AssigneeText(this IEnumerable<Assignment> assignees) =>
        string.Join(" · ", assignees.OrderBy(a => a.Priority).Select(a => a.Priority > 1 ? $"{a.Role.Label()}(2순위)" : a.Role.Label()));
}

public sealed record AudioUploadResult(string Id);
