using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace NurseLink.Views;

/// <summary>드래그 중 마우스를 따라다니는 카드 미리보기</summary>
public sealed class DragGhostAdorner : Adorner
{
    private readonly Rectangle _ghost;
    private readonly Point _grabOffset;
    private Point _position;

    /// <param name="root">창 전체를 덮는 요소 (이 위에 그림)</param>
    /// <param name="card">끌고 있는 카드</param>
    /// <param name="grabOffset">카드 안에서 마우스로 잡은 위치</param>
    public DragGhostAdorner(UIElement root, FrameworkElement card, Point grabOffset) : base(root)
    {
        IsHitTestVisible = false;
        _grabOffset = grabOffset;
        _ghost = new Rectangle
        {
            Width = card.ActualWidth,
            Height = card.ActualHeight,
            Fill = new ImageBrush(Snapshot(card)),
            Opacity = 0.92,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(2.5), // 살짝 기울여서 "들고 있는" 느낌
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.3 },
        };
        AddVisualChild(_ghost);
    }

    public void MoveTo(Point position)
    {
        _position = position;
        (Parent as AdornerLayer)?.Update(AdornedElement);
    }

    private static BitmapSource Snapshot(FrameworkElement element)
    {
        var dpi = VisualTreeHelper.GetDpi(element);
        var bmp = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // 요소의 위치와 상관없이 (0,0) 기준으로 그리기
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _ghost;

    protected override Size MeasureOverride(Size constraint)
    {
        _ghost.Measure(constraint);
        return _ghost.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _ghost.Arrange(new Rect(_ghost.DesiredSize));
        return finalSize;
    }

    public override GeneralTransform GetDesiredTransform(GeneralTransform transform)
    {
        var group = new GeneralTransformGroup();
        group.Children.Add(base.GetDesiredTransform(transform));
        group.Children.Add(new TranslateTransform(_position.X - _grabOffset.X, _position.Y - _grabOffset.Y));
        return group;
    }
}

/// <summary>드롭될 위치를 보여주는 가로 선</summary>
public sealed class InsertionAdorner : Adorner
{
    private static readonly Brush LineBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x63, 0x66, 0xF1)));
    private double _y;

    public InsertionAdorner(UIElement list) : base(list) => IsHitTestVisible = false;

    public double Y
    {
        get => _y;
        set
        {
            _y = value;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = AdornedElement.RenderSize.Width;
        dc.DrawRoundedRectangle(LineBrush, null, new Rect(2, _y - 2, Math.Max(0, width - 4), 4), 2, 2);
        dc.DrawEllipse(LineBrush, null, new Point(4, _y), 5, 5);
    }

    private static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }
}
