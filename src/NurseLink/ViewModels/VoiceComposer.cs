using System.Collections.ObjectModel;
using NurseLink.Audio;
using NurseLink.Models;
using NurseLink.Stt;

namespace NurseLink.ViewModels;

public enum ComposerState
{
    Idle,
    Listening,   // 키 누르고 말하는 중 (실시간 전사 표시)
    Processing,  // 최종 전사 대기 / AI 분석 / 전송 중
    Review,      // 확인 화면 — 실행할 동작을 고르고 보내기
}

public sealed class BarVm : ObservableObject
{
    private double _height = 6;
    public double Height { get => _height; set => Set(ref _height, value); }
}

/// <summary>확인 화면의 동작 한 줄 (새 업무 / 상태 변경 / 댓글). 체크를 풀면 실행하지 않음.</summary>
public sealed class ActionVm(BoardAction action) : ObservableObject
{
    private bool _include = true;
    private bool _edited;

    public BoardAction Action { get; } = action;

    public bool Include { get => _include; set => Set(ref _include, value); }

    public bool IsCreate => Action.Kind == BoardActionKind.Create;

    // ───────── 줄 단위 수정 (새 업무·댓글 글을 더블클릭해서 고침) ─────────

    private bool _isEditing;

    public bool CanEdit => Action.Kind is BoardActionKind.Create or BoardActionKind.Comment;

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (Set(ref _isEditing, value && CanEdit)) OnPropertyChanged(nameof(IsNotEditing));
        }
    }

    public bool IsNotEditing => !IsEditing;

    public string EditableText
    {
        get => Action.Text;
        set
        {
            Action.Text = value;
            OnPropertyChanged(nameof(Detail));
        }
    }

    public string Title => Action.Kind switch
    {
        BoardActionKind.Create => "➕ 새 업무",
        BoardActionKind.Comment => "💬 댓글",
        _ => Action.State switch
        {
            TaskState.Done => "✅ 완료 처리",
            TaskState.Acknowledged => "👀 확인 (내 역할)",
            TaskState.InProgress => "▶ 진행 중으로",
            TaskState.Canceled => "✖ 취소 처리",
            _ => "↩ 미확인으로",
        },
    };

    public string Detail => Action.Kind switch
    {
        BoardActionKind.Create => Action.Text,
        BoardActionKind.Comment => $"{Action.Text}\n← {Action.TaskText}",
        _ => Action.TaskText ?? "",
    };

    public IReadOnlyList<AssigneeVm> Assignees =>
        Action.Assignees.OrderBy(a => a.Priority).ThenBy(a => a.Role).Select(a => new AssigneeVm(a.Role, a.Priority > 1)).ToList();

    public bool ShowNeedsReview => IsCreate && Action.NeedsReview && !_edited;

    /// <summary>보내면 같이 만들어질 시간 알림 (예: "⏰ 20:51 1205호 열 팔로우업 → 차팅")</summary>
    public string ReminderText => string.Join("\n", Action.Reminders.Select(r =>
        $"⏰ {r.DueAt.ToLocalTime():HH:mm} {r.Title} → {string.Join("·", r.Roles.Select(x => x.Label()))}"));
    public bool HasReminders => IsCreate && Action.Reminders.Count > 0;

    /// <summary>역할별 몫 (확인 화면에서 줄로 보여줌)</summary>
    public string SegmentText => string.Join("\n", Action.Segments.Select(s =>
        (s.Roles.Count == 0 ? "· " : $"[{string.Join("·", s.Roles.Select(r => r.Label()))}] ") + s.Text));
    public bool HasSegments => IsCreate && Action.Segments.Count > 0;
    public string ReviewText => "⚠ 배정 확인 필요: " + (string.IsNullOrWhiteSpace(Action.Note) ? "담당을 확인하세요" : Action.Note) + " (우클릭으로 수정)";

    /// <summary>우클릭 메뉴: 역할을 담당에 넣거나 뺌 (최소 1명)</summary>
    public void ToggleRole(NurseRole role)
    {
        var list = Action.Assignees.ToList();
        var existing = list.FirstOrDefault(a => a.Role == role);
        if (existing != null) list.Remove(existing);
        else list.Add(new Assignment(role));
        if (list.Count == 0) return;
        Action.Assignees = list;
        _edited = true;
        Action.NeedsReview = false;
        OnPropertyChanged(nameof(Assignees));
        OnPropertyChanged(nameof(ShowNeedsReview));
    }
}

/// <summary>
/// 우측 상단 Siri 형태 입력창의 상태 머신 (사용자 세션 하나당 하나).
/// 말하기 → 실시간 전사 → Claude 분석(다듬기·배정·보드 동작) → 확인 화면 → 보내기(동작 실행)
/// </summary>
public sealed class VoiceComposer : ObservableObject
{
    private static readonly TimeSpan MinRecording = TimeSpan.FromMilliseconds(350);
    /// <summary>이보다 오래 누르고 있다가 떼면 "누르는 동안 말하기"로 판단 (Auto 모드)</summary>
    private static readonly TimeSpan HoldThreshold = TimeSpan.FromMilliseconds(400);

    private readonly UserSession _session;
    private readonly MicRecorder _mic = new();
    private readonly Random _rnd = new();

    private DateTime _pressedAt;
    private ScribeRealtimeClient? _stt;
    private byte[]? _wav;
    private DateTime _startedAt;
    private ComposerState _state;
    private string _liveText = "";
    private string _reviewText = "";
    private string _analyzedText = "";
    private string _rawText = "";
    private bool _isEditing;
    private string? _error;
    private string? _busy;
    private string? _note;

    public ObservableCollection<BarVm> Bars { get; } = new(Enumerable.Range(0, 7).Select(_ => new BarVm()));

    /// <summary>확인 화면에서 실행할 동작들</summary>
    public ObservableCollection<ActionVm> Actions { get; } = [];

    /// <summary>편집창에 포커스를 줘야 할 때 (전사 결과가 비었을 때 등)</summary>
    public event Action? EditRequested;

    public VoiceComposer(UserSession session)
    {
        _session = session;
        _mic.ChunkAvailable += chunk => _stt?.EnqueueAudio(chunk);
        _mic.LevelChanged += level => Ui.Post(() => UpdateBars(level));
        AppSession.Settings.Changed += () => Ui.Post(() =>
        {
            OnPropertyChanged(nameof(HintText));
            OnPropertyChanged(nameof(StatusText));
        });
    }

    private static PttBehavior Behavior => AppSession.Settings.Behavior;
    private static string KeyLabel => AppSession.Settings.ActiveKeyLabel;

    public string HintText => !_session.VoiceEnabled
        ? "음성 꺼짐"
        : AppSession.Settings.IsMicButtonMode
            ? $"마이크 {KeyLabel}으로 말하기"
            : Behavior == PttBehavior.Toggle ? $"{KeyLabel} 눌러 말하기 · 다시 눌러 끝" : $"{KeyLabel} 누른 채로 말하기";

    public ComposerState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsReview));
            OnPropertyChanged(nameof(ShowLiveText));
            OnPropertyChanged(nameof(ShowBars));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public bool IsActive => State != ComposerState.Idle;
    public bool IsReview => State == ComposerState.Review;
    public bool ShowLiveText => State is ComposerState.Listening or ComposerState.Processing;
    public bool ShowBars => State is ComposerState.Listening or ComposerState.Processing;

    public string LiveText { get => _liveText; private set => Set(ref _liveText, value); }
    public string ReviewText { get => _reviewText; set => Set(ref _reviewText, value); }

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (Set(ref _isEditing, value)) OnPropertyChanged(nameof(IsNotEditing));
        }
    }

    public bool IsNotEditing => !IsEditing;


    public string StatusText => _error ?? _busy ?? State switch
    {
        ComposerState.Listening => Behavior switch
        {
            PttBehavior.Hold => $"듣는 중… ({KeyLabel} 떼면 끝)",
            PttBehavior.Toggle => $"듣는 중… ({KeyLabel} 다시 누르면 끝)",
            _ => "듣는 중… (버튼을 떼거나 다시 누르면 끝)",
        },
        ComposerState.Processing => "정리 중…",
        ComposerState.Review => _note != null ? $"⚠ {_note}" : "확인 후 보내세요 · 체크한 항목만 실행",
        _ => "",
    };

    private string? Error
    {
        set
        {
            _error = value;
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private string? Busy
    {
        set
        {
            _busy = value;
            OnPropertyChanged(nameof(StatusText));
        }
    }

    // ───────── 말하기 버튼 ─────────

    public void OnPttPressed()
    {
        if (AppSession.VoiceTestActive || !_session.VoiceEnabled) return;
        if (State == ComposerState.Listening)
        {
            if (Behavior != PttBehavior.Hold) _ = StopListeningAsync(); // 두 번째 누름 = 끝
            return;
        }
        if (State is ComposerState.Idle or ComposerState.Review)
        {
            _pressedAt = DateTime.UtcNow;
            StartListening();
        }
    }

    public void OnPttReleased()
    {
        if (State != ComposerState.Listening) return;
        var stop = Behavior switch
        {
            PttBehavior.Hold => true,
            PttBehavior.Toggle => false,
            // 딸깍 한 번(짧은 누름)만 오는 버튼이면 계속 듣고, 꾹 누르고 있다 뗀 거면 끝
            _ => DateTime.UtcNow - _pressedAt >= HoldThreshold,
        };
        if (stop) _ = StopListeningAsync();
    }

    private void StartListening()
    {
        Clear();
        _mic.DeviceNumber = AppSession.MicDevice;

        if (AppSession.Settings.HasApiKey)
        {
            var stt = new ScribeRealtimeClient(AppSession.Settings, AppSession.Keyterms);
            stt.TextChanged += t => Ui.Post(() => { if (_stt == stt) LiveText = AppSession.Replacer.Apply(t); });
            stt.Failed += m => Ui.Post(() => { if (_stt == stt || State == ComposerState.Review) Error = m; });
            _stt = stt;
            stt.Start();
        }
        else
        {
            LiveText = "(음성 인식 API 키 없음 — 녹음만 하고 글은 직접 입력)";
        }

        try
        {
            _mic.Start();
            _startedAt = DateTime.UtcNow;
            State = ComposerState.Listening;
        }
        catch (Exception ex)
        {
            DisposeStt();
            State = ComposerState.Review;
            Error = "마이크를 열 수 없어요: " + ex.Message;
            IsEditing = true;
            EditRequested?.Invoke();
        }
    }

    private async Task StopListeningAsync()
    {
        State = ComposerState.Processing;
        ResetBars();

        var pcm = await _mic.StopAsync();
        if (DateTime.UtcNow - _startedAt < MinRecording || pcm.Length < MicRecorder.SampleRate / 2)
        {
            // 실수로 톡 누른 경우
            DisposeStt();
            Clear();
            State = ComposerState.Idle;
            return;
        }

        _wav = Wav.FromPcm16Mono(pcm, MicRecorder.SampleRate);

        var text = "";
        if (_stt != null)
        {
            text = await _stt.FinishAsync(TimeSpan.FromSeconds(8));
            DisposeStt();
        }
        _rawText = text; // 원문은 그대로 저장 (카드에 "전사 원문"으로 표시됨)

        if (string.IsNullOrWhiteSpace(text))
        {
            State = ComposerState.Review;
            IsEditing = true;
            EditRequested?.Invoke();
            return;
        }

        await AnalyzeAsync(text, refine: AppSession.Settings.RefineWithClaude);
        State = ComposerState.Review;
    }

    /// <summary>Claude 로 다듬기 + 담당 배정 + 보드 동작 나누기. 키가 없으면 "새 업무 하나"로.</summary>
    private async Task AnalyzeAsync(string text, bool refine)
    {
        if (TranscriptRefiner.IsAvailable) Busy = "✨ Claude가 정리하는 중…";
        var result = await TranscriptRefiner.AnalyzeAsync(text, _session.Role, refine, _session.Board?.OpenTasks());
        Busy = null;
        _note = result.Error;

        // 확인 화면 위쪽엔 내가 한 말(원문)을 그대로 보여줌 — 더블클릭해서 고치면 다시 분석.
        // 다듬은 글은 아래 각 동작 줄에 들어 있음 (응답 속도를 위해 전체 문장은 따로 받지 않음)
        ReviewText = text;
        _analyzedText = text;

        Actions.Clear();
        foreach (var action in result.Actions)
        {
            if (action.Kind is BoardActionKind.Create or BoardActionKind.Comment)
                action.Text = AppSession.Replacer.Apply(action.Text);
            Actions.Add(new ActionVm(action));
        }
    }

    // ───────── 확인 화면 ─────────

    /// <summary>편집창에서 Enter: 글을 고쳤으면 다시 분석해서 동작을 새로 보여주고, 그대로면 보내기</summary>
    public async Task EnterAsync()
    {
        if (State != ComposerState.Review) return;
        var text = ReviewText.Trim();
        if (IsEditing && text.Length > 0 && (text != _analyzedText || Actions.Count == 0))
        {
            IsEditing = false;
            State = ComposerState.Processing;
            await AnalyzeAsync(text, refine: false);
            State = ComposerState.Review;
            return;
        }
        IsEditing = false;
        await SendAsync();
    }

    public async Task SendAsync()
    {
        if (State != ComposerState.Review) return;
        var todo = Actions.Where(a => a.Include).Select(a => a.Action).ToList();
        if (todo.Count == 0)
        {
            Error = ReviewText.Trim().Length == 0 ? "보낼 내용이 없어요." : "실행할 항목이 없어요. 체크를 확인하세요.";
            return;
        }

        State = ComposerState.Processing;
        Error = null;
        Busy = "보내는 중…";
        try
        {
            var client = _session.Client;
            string? audioId = null;
            if (_wav != null && todo.Any(a => a.Kind == BoardActionKind.Create))
            {
                try { audioId = await client.UploadAudioAsync(_wav); }
                catch { /* 음성 업로드가 실패해도 글은 보냄 */ }
            }

            var raw = string.IsNullOrWhiteSpace(_rawText) ? null : _rawText;
            foreach (var a in todo)
            {
                switch (a.Kind)
                {
                    case BoardActionKind.Create:
                        var created = await client.SendTaskAsync(a.Text, raw, audioId, a.Assignees, a.NeedsReview, a.Note, a.Segments, a.TimePhrases);
                        // AI 가 찾은 시간 알림 생성 (알림 관리 창에서 수정·삭제 가능)
                        foreach (var r in a.Reminders)
                            await client.AddReminderAsync(created.Id, r.Title, r.DueAt, r.Roles);
                        break;
                    case BoardActionKind.Update when a.TaskId is { } id && a.State is { } state:
                        if (state == TaskState.Acknowledged) await client.AckAsync(id); // 확인은 역할별 기록
                        else await client.SetStateAsync(id, state);
                        break;
                    case BoardActionKind.Comment when a.TaskId is { } id:
                        await client.AddCommentAsync(id, a.Text);
                        break;
                }
            }
            Busy = null;
            Clear();
            State = ComposerState.Idle;
        }
        catch (Exception ex)
        {
            Busy = null;
            State = ComposerState.Review;
            Error = "전송 실패: " + ex.Message;
        }
    }

    public void Cancel()
    {
        if (State != ComposerState.Review) return;
        Clear();
        State = ComposerState.Idle;
    }

    public void PlayDraft()
    {
        if (_wav != null) AppSession.Player.Play(_wav);
    }

    // ───────── 내부 ─────────

    private void Clear()
    {
        DisposeStt();
        _wav = null;
        _rawText = "";
        _analyzedText = "";
        _note = null;
        Actions.Clear();
        LiveText = "";
        ReviewText = "";
        IsEditing = false;
        Error = null;
        Busy = null;
    }

    private void DisposeStt()
    {
        var stt = _stt;
        _stt = null;
        if (stt != null) _ = stt.DisposeAsync().AsTask();
    }

    private void UpdateBars(float level)
    {
        if (State != ComposerState.Listening) return;
        var mid = (Bars.Count - 1) / 2.0;
        for (var i = 0; i < Bars.Count; i++)
        {
            var shape = 1 - Math.Abs(i - mid) / (mid + 1);
            Bars[i].Height = 6 + level * 30 * shape * (0.55 + 0.45 * _rnd.NextDouble());
        }
    }

    private void ResetBars()
    {
        foreach (var b in Bars) b.Height = 6;
    }
}
