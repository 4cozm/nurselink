using System.IO;
using System.Text.RegularExpressions;

namespace NurseLink.Stt;

/// <summary>
/// 치환 사전 (replacements.txt). 전사가 끝난 글에 단순 글자 치환을 적용합니다.
///  - "원래 말 => 바꿀 말", 오른쪽이 비었거나 "(삭제)" 면 지움
///  - 맨 앞에 ^ 를 붙이면 메시지 맨 앞에 있을 때만 (부르는 말 지우기용)
///  - 한 번에 한 바퀴만 치환하므로 "폴리 => Foley(소변줄)" 과 "Foley => Foley(소변줄)" 을 같이 써도 겹치지 않음
///  - 파일이 바뀌면 다음 호출 때 자동으로 다시 읽음 (실행 중 수정 가능)
/// </summary>
public sealed class TextReplacer(string path)
{
    private const string DeleteMarker = "(삭제)";

    private DateTime _stamp;
    private Regex? _anywhere;
    private Regex? _prefix;
    private Dictionary<string, string> _anywhereMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _prefixMap = new(StringComparer.OrdinalIgnoreCase);

    public string FilePath => path;

    public int Count
    {
        get
        {
            Reload();
            return _anywhereMap.Count + _prefixMap.Count;
        }
    }

    public string Apply(string text)
    {
        Reload();
        if (string.IsNullOrWhiteSpace(text)) return text;

        var s = text;

        // 맨 앞 규칙: "선생님, 액팅쌤, …" 처럼 여러 개가 붙어 있어도 모두 처리
        if (_prefix != null)
        {
            for (var i = 0; i < 5; i++)
            {
                var m = _prefix.Match(s);
                if (!m.Success) break;
                var to = _prefixMap[m.Groups["k"].Value];
                s = (to.Length > 0 ? to + " " : "") + s[m.Length..];
                if (to.Length > 0) break;
            }
        }

        if (_anywhere != null)
            s = _anywhere.Replace(s, m => _anywhereMap[m.Value]);

        // 지우고 남은 공백·문장부호 정리
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        s = Regex.Replace(s, @"\s+([,.?!])", "$1");
        s = Regex.Replace(s, @"^[\s,.!?~]+", "");
        return s.Trim();
    }

    private void Reload()
    {
        try
        {
            if (!File.Exists(path))
            {
                Clear();
                return;
            }
            var stamp = File.GetLastWriteTimeUtc(path);
            if (stamp == _stamp) return;
            _stamp = stamp;
            Parse(File.ReadAllLines(path));
        }
        catch
        {
            // 파일을 저장하는 순간 등 읽기 실패 → 이전 규칙 유지
        }
    }

    private void Clear()
    {
        _anywhere = _prefix = null;
        _anywhereMap = new(StringComparer.OrdinalIgnoreCase);
        _prefixMap = new(StringComparer.OrdinalIgnoreCase);
    }

    private void Parse(IEnumerable<string> lines)
    {
        var anywhere = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var prefix = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var idx = line.IndexOf("=>", StringComparison.Ordinal);
            if (idx < 0) continue;

            var from = line[..idx].Trim();
            var to = line[(idx + 2)..].Trim();
            if (to == DeleteMarker) to = "";

            if (from.StartsWith('^'))
            {
                from = from[1..].Trim();
                if (from.Length > 0) prefix[from] = to;
            }
            else if (from.Length > 0)
            {
                anywhere[from] = to;
            }
        }

        _anywhereMap = anywhere;
        _prefixMap = prefix;
        _anywhere = Build(anywhere.Keys, prefixOnly: false);
        _prefix = Build(prefix.Keys, prefixOnly: true);
    }

    private static Regex? Build(IEnumerable<string> keys, bool prefixOnly)
    {
        var alternatives = keys.OrderByDescending(k => k.Length).Select(Regex.Escape).ToList(); // 긴 것 우선
        if (alternatives.Count == 0) return null;
        var core = string.Join("|", alternatives);
        var pattern = prefixOnly ? $@"^\s*(?<k>{core})[\s,.!?~]*" : core;
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
