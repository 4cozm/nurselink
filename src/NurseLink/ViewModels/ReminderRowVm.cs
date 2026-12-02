using NurseLink.Models;

namespace NurseLink.ViewModels;

/// <summary>알림 관리 창의 한 줄. 시간·제목·대상을 바로 고치고 [저장].</summary>
public sealed class ReminderRowVm : ObservableObject
{
    private string _time;
    private string _title;
    private List<NurseRole> _roles;
    private bool _dirty;

    public Reminder Model { get; }
    public string? TaskText { get; }

    public ReminderRowVm(Reminder model, string? taskText)
    {
        Model = model;
        TaskText = taskText;
        _time = model.DueAt.ToLocalTime().ToString("HH:mm");
        _title = model.Title;
        _roles = model.Roles.ToList();
    }

    public Guid Id => Model.Id;

    /// <summary>"HH:mm" — 고치면 같은 날짜의 그 시각으로 (이미 지났으면 다음 날)</summary>
    public string Time
    {
        get => _time;
        set
        {
            if (Set(ref _time, value)) MarkDirty();
        }
    }

    public string Title
    {
        get => _title;
        set
        {
            if (Set(ref _title, value)) MarkDirty();
        }
    }

    public IReadOnlyList<NurseRole> Roles => _roles;
    public IReadOnlyList<AssigneeVm> RoleEmblems => _roles.Select(r => new AssigneeVm(r, false)).ToList();
    public string RolesText => string.Join(" · ", _roles.Select(r => r.Label()));

    public string DateText
    {
        get
        {
            var d = Model.DueAt.ToLocalTime().Date;
            var today = DateTime.Today;
            return d == today ? "오늘" : d == today.AddDays(1) ? "내일" : d.ToString("MM/dd");
        }
    }

    public bool IsDue => !Model.Done && Model.DueAt <= DateTimeOffset.Now;

    public string Status => Model.Done
        ? $"✓ 확인됨 · {Model.DoneBy}"
        : IsDue ? "⏰ 울리는 중" : "대기";

    public string Source => Model.TaskId == null ? $"직접 추가 · {Model.CreatedBy}" : $"AI · {Model.CreatedBy}";

    public bool IsDirty
    {
        get => _dirty;
        private set => Set(ref _dirty, value);
    }

    private void MarkDirty() => IsDirty = true;

    public void ToggleRole(NurseRole role)
    {
        if (_roles.Contains(role))
        {
            if (_roles.Count == 1) return; // 최소 1개
            _roles.Remove(role);
        }
        else
        {
            _roles.Add(role);
        }
        OnPropertyChanged(nameof(RoleEmblems));
        OnPropertyChanged(nameof(RolesText));
        MarkDirty();
    }

    /// <summary>입력한 "HH:mm" 을 실제 시각으로. 잘못 입력하면 null.</summary>
    public DateTimeOffset? ParseDue()
    {
        if (!TimeSpan.TryParse(_time.Trim(), out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1)) return null;
        var original = Model.DueAt.ToLocalTime();
        var due = new DateTimeOffset(original.Date + t, original.Offset);
        // 시각을 앞으로 당겼는데 이미 지난 시각이면 다음 날로
        if (due <= DateTimeOffset.Now && due.TimeOfDay != original.TimeOfDay && original > DateTimeOffset.Now) due = due.AddDays(1);
        return due;
    }
}
