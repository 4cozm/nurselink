using System.IO;
using System.Text.Json;
using NurseLink.Models;

namespace NurseLink.Server;

/// <summary>호스트 PC 의 data/reminders.json 에 알림을 보관합니다. 모든 PC 가 같은 목록을 봅니다.</summary>
public sealed class ReminderStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Reminder> _items = new();
    private readonly string _file;

    public ReminderStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _file = Path.Combine(dataDir, "reminders.json");
        if (!File.Exists(_file)) return;
        try
        {
            foreach (var r in JsonSerializer.Deserialize<List<Reminder>>(File.ReadAllText(_file)) ?? [])
                _items[r.Id] = r;
        }
        catch
        {
            // 파일이 깨졌으면 빈 목록으로 시작
        }
    }

    public List<Reminder> Snapshot()
    {
        lock (_gate) return _items.Values.OrderBy(r => r.DueAt).ToList();
    }

    public void Add(Reminder r)
    {
        lock (_gate)
        {
            _items[r.Id] = r;
            Save();
        }
    }

    public bool Update(Guid id, Action<Reminder> mutate)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out var r)) return false;
            mutate(r);
            Save();
            return true;
        }
    }

    public bool Remove(Guid id)
    {
        lock (_gate)
        {
            if (!_items.Remove(id)) return false;
            Save();
            return true;
        }
    }

    /// <summary>업무가 삭제되면 연결된 알림도 지움</summary>
    public bool RemoveForTask(Guid taskId)
    {
        lock (_gate)
        {
            var ids = _items.Values.Where(r => r.TaskId == taskId).Select(r => r.Id).ToList();
            foreach (var id in ids) _items.Remove(id);
            if (ids.Count > 0) Save();
            return ids.Count > 0;
        }
    }

    private void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_items.Values.ToList(), JsonOptions));
        File.Move(tmp, _file, overwrite: true);
    }
}
