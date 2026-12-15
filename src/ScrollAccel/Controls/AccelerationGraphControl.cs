using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ScrollAccel.Services;

namespace ScrollAccel.Controls;

internal sealed class AccelerationGraphControl : FrameworkElement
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
    private static readonly (double Value, string Label)[] YTicks = [(12.0, "12x"), (6.0, "6x"), (1.0, "1x")];
    private static readonly (double Value, string Label, bool AlignRight)[] XTicks =
    [
        (0.0, "0", false),
        (5.0, "5", false),
        (10.0, "10", false),
        (15.0, "15 clicks/s", true)
    ];

    private Brush? _cachedBorderBrush;
    private Pen? _cachedBorderPen;
    private Brush? _cachedGridBrush;
    private Pen? _cachedGridPen;
    private Brush? _cachedThresholdBrush;
    private Pen? _cachedDashedPen;
    private Brush? _cachedCurveBrush;
    private Pen? _cachedCurvePen;
    private Brush? _cachedAxisBrush;
    private double _cachedDpiScale;
    private FormattedText[]? _cachedYTickTexts;
    private FormattedText[]? _cachedXTickTexts;
    private StreamGeometry? _cachedCurveGeometry;
    private double _cachedPlotW;
    private double _cachedPlotH;
    private double _cachedCurveParam;
    private double _cachedMaxAccelParam;
    private double _cachedThresholdParam;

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

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        base.OnRender(drawingContext);

        double w = ActualWidth;
        double h = ActualHeight;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w < 40 || h < 30) return;

        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpiScale <= 0.0 || !double.IsFinite(dpiScale))
            dpiScale = 1.0;

        var backgroundBrush = GraphBackground ?? Brushes.Transparent;
        var borderBrush = GraphBorder ?? Brushes.Gray;
        var gridBrush = GraphGrid ?? Brushes.DarkGray;
        var axisTextBrush = GraphAxisText ?? Brushes.Gray;
        var curveBrush = GraphCurve ?? Brushes.DodgerBlue;
        var thresholdBrush = GraphThresholdLine ?? Brushes.Gray;
        var dotBrush = GraphDot ?? Brushes.Gray;

        var borderPen = GetOrCreatePen(borderBrush, ref _cachedBorderBrush, ref _cachedBorderPen, 1.0, dashed: false, rounded: false);
        double borderStrokePx = Math.Max(1.0, Math.Round(1.0 * dpiScale, MidpointRounding.AwayFromZero));
        double borderInsetDip = (borderStrokePx * 0.5) / dpiScale;
        double borderWidthDip = Math.Max(1.0, (Math.Floor(w * dpiScale) - borderStrokePx) / dpiScale);
        double borderHeightDip = Math.Max(1.0, (Math.Floor(h * dpiScale) - borderStrokePx) / dpiScale);
        drawingContext.DrawRectangle(backgroundBrush, borderPen, new Rect(borderInsetDip, borderInsetDip, borderWidthDip, borderHeightDip));

        const double padLeft = 42.0;
        const double padRight = 14.0;
        const double padTop = 12.0;
        const double padBottom = 22.0;

        double plotW = Math.Max(10.0, w - padLeft - padRight);
        double plotH = Math.Max(10.0, h - padTop - padBottom);

        double speedThreshold = double.IsFinite(SpeedThreshold) ? SpeedThreshold : 0.0;
        double accelCurve = double.IsFinite(AccelerationCurve) ? AccelerationCurve : 2.10;
        double maxAccel = double.IsFinite(MaxAcceleration) ? MaxAcceleration : 6.0;

        var gridPen = GetOrCreatePen(gridBrush, ref _cachedGridBrush, ref _cachedGridPen, 1.0, dashed: false, rounded: false);
        EnsureAxisTextCache(axisTextBrush, dpiScale);

        // Horizontal Y-axis gridlines & labels: 12x, 6x, 1x
        for (int i = 0; i < YTicks.Length; i++)
        {
            double y = SnapForStroke(MapY(YTicks[i].Value, padTop, plotH), 1.0, dpiScale);
            drawingContext.DrawLine(gridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));

            FormattedText text = _cachedYTickTexts![i];
            drawingContext.DrawText(text, new Point(padLeft - text.Width - 6.0, y - text.Height / 2.0));
        }

        // Vertical dashed threshold guideline
        double threshX = SnapForStroke(MapX(speedThreshold, padLeft, plotW), 1.0, dpiScale);
        var dashedPen = GetOrCreatePen(thresholdBrush, ref _cachedThresholdBrush, ref _cachedDashedPen, 1.0, dashed: true, rounded: false);
        drawingContext.DrawLine(dashedPen, new Point(threshX, padTop), new Point(threshX, padTop + plotH));

        // Bottom X-axis labels: 0, 5, 10, 15 clicks/s
        for (int i = 0; i < XTicks.Length; i++)
        {
            var (xVal, _, alignRight) = XTicks[i];
            double x = MapX(xVal, padLeft, plotW);
            FormattedText text = _cachedXTickTexts![i];

            double textX = alignRight
                ? Math.Min(padLeft + plotW - text.Width + 4.0, x - text.Width)
                : x - text.Width / 2.0;

            if (xVal == 0.0)
                textX = padLeft;

            drawingContext.DrawText(text, new Point(textX, padTop + plotH + 4.0));
        }

        // Smooth acceleration curve from 0 to ReferenceMaxSpeedClicksPerSec
        StreamGeometry geometry = GetOrCreateCurveGeometry(padLeft, padTop, plotW, plotH, speedThreshold, accelCurve, maxAccel);
        var curvePen = GetOrCreatePen(curveBrush, ref _cachedCurveBrush, ref _cachedCurvePen, 2.0, dashed: false, rounded: true);
        drawingContext.DrawGeometry(null, curvePen, geometry);

        // Threshold dot on curve at (SpeedThreshold, 1x)
        double dotY = MapY(1.0, padTop, plotH);
        drawingContext.DrawEllipse(dotBrush, null, new Point(threshX, dotY), 2.8, 2.8);
    }

    private static double SnapForStroke(double dipCoord, double strokeThicknessDip, double dpiScale)
    {
        double strokePx = Math.Max(1.0, Math.Round(strokeThicknessDip * dpiScale, MidpointRounding.AwayFromZero));
        return ((long)strokePx & 1L) != 0
            ? (Math.Round(dipCoord * dpiScale) + 0.5) / dpiScale
            : Math.Round(dipCoord * dpiScale) / dpiScale;
    }

    private static double MapX(double speed, double padLeft, double plotW)
    {
        const double maxSpeed = AccelerationEngine.ReferenceMaxSpeedClicksPerSec;
        return padLeft + (Math.Clamp(speed, 0.0, maxSpeed) / maxSpeed) * plotW;
    }

    private static double MapY(double mult, double padTop, double plotH)
    {
        return padTop + plotH - ((Math.Clamp(mult, 1.0, 12.0) - 1.0) / 11.0) * plotH;
    }

    private StreamGeometry GetOrCreateCurveGeometry(
        double padLeft,
        double padTop,
        double plotW,
        double plotH,
        double speedThreshold,
        double accelCurve,
        double maxAccel)
    {
        if (_cachedCurveGeometry is not null &&
            _cachedPlotW == plotW &&
            _cachedPlotH == plotH &&
            _cachedThresholdParam == speedThreshold &&
            _cachedCurveParam == accelCurve &&
            _cachedMaxAccelParam == maxAccel)
        {
            return _cachedCurveGeometry;
        }

        const double maxSpeed = AccelerationEngine.ReferenceMaxSpeedClicksPerSec;
        const double step = 0.25;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            double firstMult = AccelerationEngine.ComputeMultiplier(0.0, speedThreshold, accelCurve, maxAccel);
            ctx.BeginFigure(new Point(MapX(0.0, padLeft, plotW), MapY(firstMult, padTop, plotH)), isFilled: false, isClosed: false);

            for (double s = step; s <= maxSpeed + 0.001; s += step)
            {
                double speed = Math.Min(maxSpeed, s);
                double mult = AccelerationEngine.ComputeMultiplier(speed, speedThreshold, accelCurve, maxAccel);
                ctx.LineTo(new Point(MapX(speed, padLeft, plotW), MapY(mult, padTop, plotH)), isStroked: true, isSmoothJoin: true);
            }
        }
        geometry.Freeze();

        _cachedCurveGeometry = geometry;
        _cachedPlotW = plotW;
        _cachedPlotH = plotH;
        _cachedThresholdParam = speedThreshold;
        _cachedCurveParam = accelCurve;
        _cachedMaxAccelParam = maxAccel;
        return geometry;
    }

    private void EnsureAxisTextCache(Brush axisBrush, double dpiScale)
    {
        if (_cachedYTickTexts is not null &&
            _cachedXTickTexts is not null &&
            ReferenceEquals(_cachedAxisBrush, axisBrush) &&
            Math.Abs(_cachedDpiScale - dpiScale) <= 0.001)
        {
            return;
        }

        var yTexts = new FormattedText[YTicks.Length];
        for (int i = 0; i < YTicks.Length; i++)
        {
            yTexts[i] = new FormattedText(
                YTicks[i].Label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                AxisTypeface,
                10.0,
                axisBrush,
                dpiScale);
        }

        var xTexts = new FormattedText[XTicks.Length];
        for (int i = 0; i < XTicks.Length; i++)
        {
            xTexts[i] = new FormattedText(
                XTicks[i].Label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                AxisTypeface,
                10.0,
                axisBrush,
                dpiScale);
        }

        _cachedAxisBrush = axisBrush;
        _cachedDpiScale = dpiScale;
        _cachedYTickTexts = yTexts;
        _cachedXTickTexts = xTexts;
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
        if (pen.CanFreeze)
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
