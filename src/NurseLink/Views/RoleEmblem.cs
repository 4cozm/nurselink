using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NurseLink.Models;

namespace NurseLink.Views;

/// <summary>역할별 대표 색 (병동 근무복 색 기준)</summary>
public static class RoleStyle
{
    private static readonly Dictionary<NurseRole, Brush> Fills = new()
    {
        [NurseRole.Charting] = Solid(0x16, 0x1C, 0x36),    // 겉에 걸친 가디건: 검정에 가까운 남색
        [NurseRole.Acting] = Solid(0x52, 0x76, 0xAE),      // 안에 입은 근무복: 파란색 (사진보다 조금 밝게)
        [NurseRole.NurseAide] = Solid(0x1A, 0x6B, 0x52),   // 수술복 진초록
        [NurseRole.Transporter] = Solid(0x8E, 0xCB, 0xEF), // 하늘색 (+ 남색 줄은 그릴 때 추가)
        [NurseRole.Caregiver] = Solid(0x74, 0x24, 0x56),   // 어두운 자주
        [NurseRole.CareWorker] = Floral(),                 // 분홍 꽃무늬
    };

    public static readonly Brush TransporterStripe = Solid(0x1B, 0x2A, 0x5E);

    /// <summary>글자색 등으로 쓸 단색 (꽃무늬는 대표 분홍)</summary>
    private static readonly Dictionary<NurseRole, Brush> Solids = new()
    {
        [NurseRole.Charting] = Fills[NurseRole.Charting],
        [NurseRole.Acting] = Fills[NurseRole.Acting],
        [NurseRole.NurseAide] = Fills[NurseRole.NurseAide],
        [NurseRole.Transporter] = Solid(0x2B, 0x8A, 0xC6),
        [NurseRole.Caregiver] = Fills[NurseRole.Caregiver],
        [NurseRole.CareWorker] = Solid(0xE0, 0x6C, 0x8C),
    };

    public static Brush Fill(NurseRole role) => Fills[role];
    public static Brush SolidColor(NurseRole role) => Solids[role];

    private static Brush Solid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Brush Floral()
    {
        try
        {
            var image = new BitmapImage(new Uri("pack://application:,,,/Assets/floral.png"));
            // 큰 꽃 한 송이 부분을 잘라 휘장에 채움
            var brush = new ImageBrush(image)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(120, 270, 150, 90),
                Stretch = Stretch.UniformToFill,
            };
            brush.Freeze();
            return brush;
        }
        catch
        {
            return Solid(0xF4, 0xA6, 0xB8);
        }
    }
}

/// <summary>
/// BMW M 스트라이프처럼 누운 마름모(평행사변형) 휘장. 카드 구석에 담당 역할을 색으로 표시합니다.
/// 2순위 담당은 작고 흐리게 그립니다.
/// </summary>
/// <summary>휘장의 확인 표시</summary>
public enum AckMark
{
    None,     // 표시 안 함 (시작·완료·취소된 업무 등) → 꽉 찬 휘장
    Pending,  // 아직 확인 안 함 → 속이 빈 테두리 (역할색)
    Acked,    // 확인함 → 꽉 찬 휘장 + 오른쪽 아래 초록 ✓ 배지
}

public sealed class RoleEmblem : FrameworkElement
{
    public static readonly DependencyProperty RoleProperty = DependencyProperty.Register(
        nameof(Role), typeof(NurseRole), typeof(RoleEmblem),
        new FrameworkPropertyMetadata(NurseRole.Charting, FrameworkPropertyMetadataOptions.AffectsRender, OnChanged));

    public static readonly DependencyProperty IsSecondaryProperty = DependencyProperty.Register(
        nameof(IsSecondary), typeof(bool), typeof(RoleEmblem),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure, OnChanged));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(RoleEmblem),
        new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>true 면 평행사변형 대신 살짝 둥근 정사각형 (상단 내 이름표 등)</summary>
    public static readonly DependencyProperty IsSquareProperty = DependencyProperty.Register(
        nameof(IsSquare), typeof(bool), typeof(RoleEmblem),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public bool IsSquare { get => (bool)GetValue(IsSquareProperty); set => SetValue(IsSquareProperty, value); }

    /// <summary>확인 표시 (카드의 담당 휘장)</summary>
    public static readonly DependencyProperty AckProperty = DependencyProperty.Register(
        nameof(Ack), typeof(AckMark), typeof(RoleEmblem),
        new FrameworkPropertyMetadata(AckMark.None, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>마우스를 올렸을 때 보여줄 설명 (없으면 역할 이름)</summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(string), typeof(RoleEmblem), new PropertyMetadata(null, OnChanged));

    public AckMark Ack { get => (AckMark)GetValue(AckProperty); set => SetValue(AckProperty, value); }
    public string? Detail { get => (string?)GetValue(DetailProperty); set => SetValue(DetailProperty, value); }

    private static readonly Pen Outline = CreateOutline();
    private static readonly Brush CheckGreen = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)));
    private static readonly Pen CheckPen = CreateCheckPen();

    private static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }

    private static Pen CreateCheckPen()
    {
        var pen = new Pen(Brushes.White, 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    /// <summary>✓ 배지가 휘장 오른쪽 아래로 삐져나오는 만큼 자리를 잡아 둠 (옆 휘장과 겹치지 않게)</summary>
    private const double BadgeOverflow = 3.5;

    public NurseRole Role { get => (NurseRole)GetValue(RoleProperty); set => SetValue(RoleProperty, value); }
    public bool IsSecondary { get => (bool)GetValue(IsSecondaryProperty); set => SetValue(IsSecondaryProperty, value); }
    /// <summary>높이 (폭은 높이의 약 1.9배)</summary>
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public RoleEmblem()
    {
        UpdateToolTip();
        SnapsToDevicePixels = true;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((RoleEmblem)d).UpdateToolTip();

    private void UpdateToolTip() => ToolTip = Detail ?? Role.LongLabel() + (IsSecondary ? " (2순위)" : "");

    private double H => IsSecondary ? Size * 0.72 : Size;
    private double Slant => H * 0.55;
    private double W => IsSquare ? H : H * 1.9;

    // 확인 표시가 있는 휘장(카드)은 ✓ 배지 자리를 미리 잡아서, 확인 전·후로 크기가 바뀌지 않게
    protected override Size MeasureOverride(Size availableSize) =>
        Ack == AckMark.None ? new(W, Size) : new(W + BadgeOverflow, Size + BadgeOverflow);

    protected override void OnRender(DrawingContext dc)
    {
        var top = Size - H; // 2순위는 아래쪽 정렬
        var hollow = Ack == AckMark.Pending;
        var inset = hollow ? 1.0 : 0.0; // 빈 테두리가 칸 밖으로 안 나가게
        Geometry geometry = IsSquare
            ? new RectangleGeometry(new Rect(inset, top + inset, W - inset * 2, H - inset * 2), H * 0.26, H * 0.26)
            : Parallelogram(inset, top + inset, W - inset * 2, H - inset * 2, Slant);

        dc.PushOpacity(IsSecondary ? 0.6 : 1.0); // 2순위는 흐리게

        if (hollow)
        {
            // 미확인: 속이 빈 칸 (테두리만 역할색) — 체크박스처럼 "아직 안 함"
            dc.DrawGeometry(Brushes.White, new Pen(RoleStyle.SolidColor(Role), 2), geometry);
            dc.Pop();
            return;
        }

        dc.DrawGeometry(RoleStyle.Fill(Role), Outline, geometry);

        if (Role == NurseRole.Transporter)
        {
            // 하늘색 바탕 위 얇은 남색 줄 (기울기 따라)
            var stripeW = Math.Max(1.6, H * 0.16);
            var x = W / 2 - stripeW / 2;
            dc.PushClip(geometry);
            dc.DrawGeometry(RoleStyle.TransporterStripe, null, Parallelogram(x - Slant / 2, top, stripeW + Slant, H, Slant));
            dc.Pop();
        }
        else if (Role == NurseRole.CareWorker)
        {
            // 작은 크기에선 꽃무늬가 뭉개지므로 흰 꽃 한 송이를 얹어 "꽃무늬"로 보이게
            var c = new Point(W / 2, top + H / 2);
            var r = H * 0.17;
            for (var i = 0; i < 5; i++)
            {
                var a = -Math.PI / 2 + i * 2 * Math.PI / 5;
                dc.DrawEllipse(Brushes.White, null, new Point(c.X + Math.Cos(a) * r * 1.3, c.Y + Math.Sin(a) * r * 1.3), r, r);
            }
            dc.DrawEllipse(FlowerCenter, null, c, r * 0.75, r * 0.75);
        }
        dc.Pop();

        if (Ack == AckMark.Acked)
        {
            // 확인함: 오른쪽 아래에 흰 테두리 + 초록 원 + ✓ (2순위여도 선명하게)
            var c = new Point(W - 1, top + H - 1);
            var r = Math.Max(3.6, H * 0.3);
            dc.DrawEllipse(Brushes.White, null, c, r + 1.2, r + 1.2);
            dc.DrawEllipse(CheckGreen, null, c, r, r);
            var s = r * 0.5;
            var check = new StreamGeometry();
            using (var ctx = check.Open())
            {
                ctx.BeginFigure(new Point(c.X - s, c.Y), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(c.X - s * 0.25, c.Y + s * 0.8), true, true);
                ctx.LineTo(new Point(c.X + s * 1.1, c.Y - s * 0.8), true, true);
            }
            check.Freeze();
            dc.DrawGeometry(null, CheckPen, check);
        }
    }

    private static readonly Brush FlowerCenter = CreateFlowerCenter();

    private static Brush CreateFlowerCenter()
    {
        var b = new SolidColorBrush(Color.FromRgb(0xE1, 0x3D, 0x6A));
        b.Freeze();
        return b;
    }

    /// <summary>위쪽이 오른쪽으로 밀린 평행사변형 (/ 방향)</summary>
    private static Geometry Parallelogram(double x, double y, double w, double h, double slant)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x + slant, y), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(x + w, y), true, false);
            ctx.LineTo(new Point(x + w - slant, y + h), true, false);
            ctx.LineTo(new Point(x, y + h), true, false);
        }
        g.Freeze();
        return g;
    }

    private static Pen CreateOutline()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)), 0.6);
        pen.Freeze();
        return pen;
    }
}
