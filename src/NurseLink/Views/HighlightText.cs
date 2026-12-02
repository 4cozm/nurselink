using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace NurseLink.Views;

/// <summary>
/// 글 안에서 지정한 구절(시간 표현 등)만 주황색 굵게 칠하는 TextBlock.
/// 예: "… 30분 뒤에 열 팔로우업 할게요" 에서 "30분 뒤에 열 팔로우업" 만 주황색.
/// </summary>
public sealed class HighlightText : TextBlock
{
    public static readonly Brush Orange = CreateOrange();

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(HighlightText), new PropertyMetadata("", (d, _) => ((HighlightText)d).Rebuild()));

    public static readonly DependencyProperty PhrasesProperty = DependencyProperty.Register(
        nameof(Phrases), typeof(IEnumerable<string>), typeof(HighlightText), new PropertyMetadata(null, (d, _) => ((HighlightText)d).Rebuild()));

    public string Source { get => (string)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public IEnumerable<string>? Phrases { get => (IEnumerable<string>?)GetValue(PhrasesProperty); set => SetValue(PhrasesProperty, value); }

    private static Brush CreateOrange()
    {
        var b = new SolidColorBrush(Color.FromRgb(0xEA, 0x58, 0x0C));
        b.Freeze();
        return b;
    }

    private void Rebuild()
    {
        Inlines.Clear();
        var text = Source ?? "";
        var phrases = (Phrases ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).OrderByDescending(p => p.Length).ToList();

        var pos = 0;
        while (pos < text.Length)
        {
            // 가장 앞에서 나오는 구절 찾기
            var (index, phrase) = phrases
                .Select(p => (Index: text.IndexOf(p, pos, StringComparison.Ordinal), Phrase: p))
                .Where(x => x.Index >= 0)
                .OrderBy(x => x.Index)
                .FirstOrDefault(((int, string))(-1, ""));
            if (index < 0)
            {
                Inlines.Add(new Run(text[pos..]));
                break;
            }
            if (index > pos) Inlines.Add(new Run(text[pos..index]));
            Inlines.Add(new Run(phrase) { Foreground = Orange, FontWeight = FontWeights.SemiBold });
            pos = index + phrase.Length;
        }
    }
}
