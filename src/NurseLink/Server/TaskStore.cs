using System.IO;
using System.Text.Json;
using NurseLink.Models;

namespace NurseLink.Server;

/// <summary>호스트 PC 메모리 + data/tasks.json 에 업무를 보관합니다. (데모용 단순 저장소)</summary>
public sealed class TaskStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly Dictionary<Guid, NurseTask> _tasks = new();
    private readonly string _file;
    private readonly string _dataDir;

    /// <summary>업무가 추가·수정·삭제된 뒤 (모바일 다리가 보드를 다시 내보내는 데 씀)</summary>
    public event Action? Changed;

    /// <summary>새 업무가 추가된 뒤 (휴대폰 푸시 알림에 씀)</summary>
    public event Action<NurseTask>? Added;

    /// <summary>업무 삭제 (원본 음성 파일도 함께). 없으면 false.</summary>
    public bool Remove(Guid id)
    {
        NurseTask? removed;
        lock (_gate)
        {
            if (!_tasks.Remove(id, out removed)) return false;
            Save();
        }
        Changed?.Invoke();
        if (removed.AudioId is { } audioId && Guid.TryParseExact(audioId, "N", out _))
        {
            try { File.Delete(Path.Combine(_dataDir, "audio", audioId + ".wav")); }
            catch { /* 음성 파일 삭제 실패는 무시 */ }
        }
        return true;
    }

    public TaskStore(string dataDir)
    {
        _dataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        _file = Path.Combine(dataDir, "tasks.json");
        if (!File.Exists(_file)) return;

        try
        {
            var list = JsonSerializer.Deserialize<List<NurseTask>>(File.ReadAllText(_file)) ?? [];
            // 순서 기능 이전에 저장된 파일이면 최신이 위로 오게 채움
            if (list.Count > 1 && list.All(t => t.SortOrder == 0))
                foreach (var t in list) t.SortOrder = -t.CreatedAt.ToUnixTimeMilliseconds();
            foreach (var t in list)
            {
                // 담당자 기능 이전 데이터: 예전 1:1 수신 역할을 담당으로
                if (t.Assignees.Count == 0) t.Assignees = [new Assignment(t.ToRole)];
                // 예전 규칙("확인함 칸으로 끌면 모두에게 확인함")으로 1순위 담당 확인 없이 확인함이 된 업무 바로잡기
                if (t.State == TaskState.Acknowledged && !t.AllPrimaryAcked) t.State = TaskState.Unread;
                _tasks[t.Id] = t;
            }
        }
        catch
        {
            // 파일이 깨졌으면 빈 보드로 시작
        }
    }

    public List<NurseTask> Snapshot()
    {
        lock (_gate) return _tasks.Values.OrderBy(t => t.CreatedAt).ToList();
    }

    /// <summary>새 업무를 해당 칸 맨 위에 추가</summary>
    public void Add(NurseTask task)
    {
        lock (_gate)
        {
            task.SortOrder = TopOf(task.State);
            _tasks[task.Id] = task;
            Save();
        }
        Changed?.Invoke();
        Added?.Invoke(task);
    }

    /// <summary>mutate 후 moveToTop 이면 바뀐 칸의 맨 위로 보냄</summary>
    public NurseTask? Update(Guid id, Action<NurseTask> mutate, bool moveToTop = false)
    {
        NurseTask? task;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out task)) return null;
            mutate(task);
            if (moveToTop) task.SortOrder = TopOf(task.State, except: task.Id);
            Save();
        }
        Changed?.Invoke();
        return task;
    }

    private double TopOf(TaskState state, Guid? except = null)
    {
        // 완료·취소는 같은 "종료" 칸
        static bool SameColumn(TaskState a, TaskState b) =>
            a == b || (a is TaskState.Done or TaskState.Canceled && b is TaskState.Done or TaskState.Canceled);
        var inColumn = _tasks.Values.Where(t => SameColumn(t.State, state) && t.Id != except).ToList();
        return inColumn.Count == 0 ? 0 : inColumn.Min(t => t.SortOrder) - 1000;
    }

    private void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks.Values.ToList(), JsonOptions));
        File.Move(tmp, _file, overwrite: true);
    }
}
