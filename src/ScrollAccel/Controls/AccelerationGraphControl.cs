using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ScrollAccel.Services;

namespace ScrollAccel.Controls;

public sealed class AccelerationGraphControl : FrameworkElement
{
    public static readonly DependencyProperty AccelerationCurveProperty = DependencyProperty.Register(
        nameof(AccelerationCurve), typeof(double), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(2.10, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxAccelerationProperty = DependencyProperty.Register(
        nameof(MaxAcceleration), typeof(double), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpeedThresholdProperty = DependencyProperty.Register(
        nameof(SpeedThreshold), typeof(double), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(3.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphBackgroundProperty = DependencyProperty.Register(
        nameof(GraphBackground), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphBorderProperty = DependencyProperty.Register(
        nameof(GraphBorder), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphGridProperty = DependencyProperty.Register(
        nameof(GraphGrid), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphAxisTextProperty = DependencyProperty.Register(
        nameof(GraphAxisText), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphCurveProperty = DependencyProperty.Register(
        nameof(GraphCurve), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphThresholdLineProperty = DependencyProperty.Register(
        nameof(GraphThresholdLine), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GraphDotProperty = DependencyProperty.Register(
        nameof(GraphDot), typeof(Brush), typeof(AccelerationGraphControl),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Typeface AxisTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly DashStyle ThresholdDashStyle = CreateFrozenDashStyle();

    private Brush? _cachedBorderBrush;
    private Pen? _cachedBorderPen;
    private Brush? _cachedGridBrush;
    private Pen? _cachedGridPen;
    private Brush? _cachedThresholdBrush;
    private Pen? _cachedDashedPen;
    private Brush? _cachedCurveBrush;
    private Pen? _cachedCurvePen;

    public double AccelerationCurve
    {
        get => (double)GetValue(AccelerationCurveProperty);
        set => SetValue(AccelerationCurveProperty, value);
    }

    public double MaxAcceleration
    {
        get => (double)GetValue(MaxAccelerationProperty);
        set => SetValue(MaxAccelerationProperty, value);
    }

    public double SpeedThreshold
    {
        get => (double)GetValue(SpeedThresholdProperty);
        set => SetValue(SpeedThresholdProperty, value);
    }

    public Brush GraphBackground
    {
        get => (Brush)GetValue(GraphBackgroundProperty);
        set => SetValue(GraphBackgroundProperty, value);
    }

    public Brush GraphBorder
    {
        get => (Brush)GetValue(GraphBorderProperty);
        set => SetValue(GraphBorderProperty, value);
    }

    public Brush GraphGrid
    {
        get => (Brush)GetValue(GraphGridProperty);
        set => SetValue(GraphGridProperty, value);
    }

    public Brush GraphAxisText
    {
        get => (Brush)GetValue(GraphAxisTextProperty);
        set => SetValue(GraphAxisTextProperty, value);
    }

    public Brush GraphCurve
    {
        get => (Brush)GetValue(GraphCurveProperty);
        set => SetValue(GraphCurveProperty, value);
    }

    public Brush GraphThresholdLine
    {
        get => (Brush)GetValue(GraphThresholdLineProperty);
        set => SetValue(GraphThresholdLineProperty, value);
    }

    public Brush GraphDot
    {
        get => (Brush)GetValue(GraphDotProperty);
        set => SetValue(GraphDotProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 30) return;

        var borderPen = GetOrCreatePen(GraphBorder, ref _cachedBorderBrush, ref _cachedBorderPen, 1.0, dashed: false, rounded: false);
        dc.DrawRectangle(GraphBackground, borderPen, new Rect(0.5, 0.5, w - 1.0, h - 1.0));

        const double padLeft = 42.0;
        const double padRight = 14.0;
        const double padTop = 12.0;
        const double padBottom = 22.0;

        double plotW = Math.Max(10.0, w - padLeft - padRight);
        double plotH = Math.Max(10.0, h - padTop - padBottom);

        const double maxSpeed = AccelerationEngine.ReferenceMaxSpeedClicksPerSec;
        double MapX(double speed) => padLeft + (Math.Clamp(speed, 0.0, maxSpeed) / maxSpeed) * plotW;
        double MapY(double mult) => padTop + plotH - ((Math.Clamp(mult, 1.0, 12.0) - 1.0) / 11.0) * plotH;

        var gridPen = GetOrCreatePen(GraphGrid, ref _cachedGridBrush, ref _cachedGridPen, 1.0, dashed: false, rounded: false);
        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Horizontal Y-axis gridlines & labels: 12x, 6x, 1x
        double[] yTicks = [12.0, 6.0, 1.0];
        foreach (double yVal in yTicks)
        {
            double y = Math.Round(MapY(yVal)) + 0.5;
            dc.DrawLine(gridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));

            var text = new FormattedText(
                $"{yVal:0}x",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                AxisTypeface,
                10.0,
                GraphAxisText,
                dpiScale);

            dc.DrawText(text, new Point(padLeft - text.Width - 6.0, y - text.Height / 2.0));
        }

        // Vertical dashed threshold guideline
        double threshX = Math.Round(MapX(SpeedThreshold)) + 0.5;
        var dashedPen = GetOrCreatePen(GraphThresholdLine, ref _cachedThresholdBrush, ref _cachedDashedPen, 1.0, dashed: true, rounded: false);
        dc.DrawLine(dashedPen, new Point(threshX, padTop), new Point(threshX, padTop + plotH));

        // Bottom X-axis labels: 0, 5, 10, 15 clicks/s
        (double xVal, string label, bool alignRight)[] xTicks =
        [
            (0.0, "0", false),
            (5.0, "5", false),
            (10.0, "10", false),
            (15.0, "15 clicks/s", true)
        ];

        foreach (var (xVal, label, alignRight) in xTicks)
        {
            double x = MapX(xVal);
            var text = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                AxisTypeface,
                10.0,
                GraphAxisText,
                dpiScale);

            double textX = alignRight
                ? Math.Min(padLeft + plotW - text.Width + 4.0, x - text.Width)
                : x - text.Width / 2.0;

            if (xVal == 0.0)
                textX = padLeft;

            dc.DrawText(text, new Point(textX, padTop + plotH + 4.0));
        }

        // Smooth acceleration curve from 0 to ReferenceMaxSpeedClicksPerSec
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            const double step = 0.25;
            double firstMult = AccelerationEngine.ComputeMultiplier(0.0, SpeedThreshold, AccelerationCurve, MaxAcceleration);
            ctx.BeginFigure(new Point(MapX(0.0), MapY(firstMult)), isFilled: false, isClosed: false);

            for (double s = step; s <= maxSpeed + 0.001; s += step)
            {
                double speed = Math.Min(maxSpeed, s);
                double mult = AccelerationEngine.ComputeMultiplier(speed, SpeedThreshold, AccelerationCurve, MaxAcceleration);
                ctx.LineTo(new Point(MapX(speed), MapY(mult)), isStroked: true, isSmoothJoin: true);
            }
        }
        geometry.Freeze();

        var curvePen = GetOrCreatePen(GraphCurve, ref _cachedCurveBrush, ref _cachedCurvePen, 2.0, dashed: false, rounded: true);
        dc.DrawGeometry(null, curvePen, geometry);

        // Threshold dot on curve at (SpeedThreshold, 1x)
        double dotY = MapY(1.0);
        dc.DrawEllipse(GraphDot, null, new Point(threshX, dotY), 2.8, 2.8);
    }

    private static Pen GetOrCreatePen(Brush brush, ref Brush? cachedBrush, ref Pen? cachedPen, double thickness, bool dashed, bool rounded)
    {
        if (cachedPen is not null && ReferenceEquals(cachedBrush, brush))
            return cachedPen;

        var pen = new Pen(brush, thickness);
        if (dashed)
            pen.DashStyle = ThresholdDashStyle;
        if (rounded)
        {
            pen.StartLineCap = PenLineCap.Round;
            pen.EndLineCap = PenLineCap.Round;
            pen.LineJoin = PenLineJoin.Round;
        }
        pen.Freeze();

        cachedBrush = brush;
        cachedPen = pen;
        return pen;
    }

    private static DashStyle CreateFrozenDashStyle()
    {
        var style = new DashStyle([3.0, 3.0], 0.0);
        style.Freeze();
        return style;
    }
}
