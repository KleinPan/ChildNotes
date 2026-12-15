using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ChildNotes.Controls;

/// <summary>
/// 成长曲线数据点。坐标归一化与标签抽稀由 ViewModel 完成，控件只负责绘制。
/// </summary>
public sealed class GrowthChartPoint
{
    /// <summary>X 归一化坐标（0..1，按记录顺序等距）。</summary>
    public double X { get; init; }
    /// <summary>原始数值（身高 cm / 体重 kg）。</summary>
    public double Y { get; init; }
    /// <summary>X 轴日期标签（如 "08-12"）。</summary>
    public string XLabel { get; init; } = string.Empty;
    /// <summary>数据点数值标签（如 "52.5"）。</summary>
    public string ValueLabel { get; init; } = string.Empty;
    /// <summary>抽稀后是否显示日期标签。</summary>
    public bool ShowXLabel { get; init; }
    /// <summary>是否显示数值标签。</summary>
    public bool ShowValueLabel { get; init; }
}

/// <summary>
/// 身高 / 体重折线曲线图（自绘控件，无第三方图表库依赖）。
/// 绘制内容：水平网格线 + Y 刻度文字 + 折线 + 数据点圆点 + X 日期标签 + 数值标签。
/// </summary>
/// <remarks>
/// 用法：&lt;controls:GrowthLineChart Points="{Binding HeightPoints}" Unit="cm" Height="150" /&gt;
/// 数据点由 ViewModel 归一化（X: 0..1），控件只做线性映射；
/// 集合内容变化（Clear+Add）不会改变属性引用，因此内部订阅 CollectionChanged 触发重绘。
/// </remarks>
public class GrowthLineChart : Control
{
    private const double DefaultWidth = 320;
    private const double DefaultHeight = 150;
    /// <summary>标签之间的最小像素间距（防重叠兜底）。</summary>
    private const double LabelGap = 4;

    public static readonly StyledProperty<IList<GrowthChartPoint>?> PointsProperty =
        AvaloniaProperty.Register<GrowthLineChart, IList<GrowthChartPoint>?>(nameof(Points));

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(LineBrush), Brushes.Gray);

    public static readonly StyledProperty<double> LineWidthProperty =
        AvaloniaProperty.Register<GrowthLineChart, double>(nameof(LineWidth), 2);

    public static readonly StyledProperty<IBrush?> DotBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(DotBrush));

    public static readonly StyledProperty<double> DotRadiusProperty =
        AvaloniaProperty.Register<GrowthLineChart, double>(nameof(DotRadius), 3);

    public static readonly StyledProperty<IBrush?> DotBorderBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(DotBorderBrush), Brushes.White);

    public static readonly StyledProperty<double> DotBorderThicknessProperty =
        AvaloniaProperty.Register<GrowthLineChart, double>(nameof(DotBorderThickness), 1.5);

    public static readonly StyledProperty<IBrush?> GridLineBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(GridLineBrush), Brushes.LightGray);

    public static readonly StyledProperty<IBrush?> AxisBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(AxisBrush), Brushes.Gray);

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<GrowthLineChart, IBrush?>(nameof(LabelBrush), Brushes.Gray);

    public static readonly StyledProperty<double> LabelFontSizeProperty =
        AvaloniaProperty.Register<GrowthLineChart, double>(nameof(LabelFontSize), 9);

    public static readonly StyledProperty<string> UnitProperty =
        AvaloniaProperty.Register<GrowthLineChart, string>(nameof(Unit), string.Empty);

    /// <summary>Y 刻度数值格式（身高 "F1" / 体重 "F2"）。</summary>
    public static readonly StyledProperty<string> LabelFormatProperty =
        AvaloniaProperty.Register<GrowthLineChart, string>(nameof(LabelFormat), "F1");

    public static readonly StyledProperty<Thickness> PlotPaddingProperty =
        AvaloniaProperty.Register<GrowthLineChart, Thickness>(nameof(PlotPadding), new Thickness(34, 8, 8, 18));

    public static readonly StyledProperty<bool> ShowGridLinesProperty =
        AvaloniaProperty.Register<GrowthLineChart, bool>(nameof(ShowGridLines), true);

    public IList<GrowthChartPoint>? Points { get => GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public IBrush? LineBrush { get => GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    public double LineWidth { get => GetValue(LineWidthProperty); set => SetValue(LineWidthProperty, value); }
    public IBrush? DotBrush { get => GetValue(DotBrushProperty); set => SetValue(DotBrushProperty, value); }
    public double DotRadius { get => GetValue(DotRadiusProperty); set => SetValue(DotRadiusProperty, value); }
    public IBrush? DotBorderBrush { get => GetValue(DotBorderBrushProperty); set => SetValue(DotBorderBrushProperty, value); }
    public double DotBorderThickness { get => GetValue(DotBorderThicknessProperty); set => SetValue(DotBorderThicknessProperty, value); }
    public IBrush? GridLineBrush { get => GetValue(GridLineBrushProperty); set => SetValue(GridLineBrushProperty, value); }
    public IBrush? AxisBrush { get => GetValue(AxisBrushProperty); set => SetValue(AxisBrushProperty, value); }
    public IBrush? LabelBrush { get => GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public double LabelFontSize { get => GetValue(LabelFontSizeProperty); set => SetValue(LabelFontSizeProperty, value); }
    public string Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string LabelFormat { get => GetValue(LabelFormatProperty); set => SetValue(LabelFormatProperty, value); }
    public Thickness PlotPadding { get => GetValue(PlotPaddingProperty); set => SetValue(PlotPaddingProperty, value); }
    public bool ShowGridLines { get => GetValue(ShowGridLinesProperty); set => SetValue(ShowGridLinesProperty, value); }

    private static readonly Typeface LabelTypeface =
        new(FontFamily.Default, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal);

    static GrowthLineChart()
    {
        // 凡是在 Render() 中被读取的属性都必须注册，否则修改后不重绘（参见 TimelineAxisItem 的同类教训）。
        AffectsRender<GrowthLineChart>(
            PointsProperty, LineBrushProperty, LineWidthProperty,
            DotBrushProperty, DotRadiusProperty, DotBorderBrushProperty, DotBorderThicknessProperty,
            GridLineBrushProperty, AxisBrushProperty, LabelBrushProperty,
            LabelFontSizeProperty, UnitProperty, LabelFormatProperty, PlotPaddingProperty,
            ShowGridLinesProperty);

        AffectsMeasure<GrowthLineChart>(PlotPaddingProperty);
    }

    private INotifyCollectionChanged? _subscribedPoints;

    public GrowthLineChart()
    {
        ClipToBounds = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // 竖向 StackPanel 下高度可能是 Infinity，必须兜底
        var w = double.IsInfinity(availableSize.Width) ? DefaultWidth : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? DefaultHeight : availableSize.Height;
        return new Size(w, h);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != PointsProperty) return;
        UpdatePointsSubscription(change.NewValue as INotifyCollectionChanged);
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdatePointsSubscription(Points as INotifyCollectionChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UpdatePointsSubscription(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>订阅/退订点集合变更通知（引用未变时不重复订阅）。</summary>
    private void UpdatePointsSubscription(INotifyCollectionChanged? next)
    {
        if (ReferenceEquals(_subscribedPoints, next)) return;
        if (_subscribedPoints is not null) _subscribedPoints.CollectionChanged -= OnPointsChanged;
        _subscribedPoints = next;
        if (_subscribedPoints is not null) _subscribedPoints.CollectionChanged += OnPointsChanged;
    }

    private void OnPointsChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var points = Points;
        if (points is null || points.Count == 0) return;

        var pad = PlotPadding;
        var plot = new Rect(
            pad.Left,
            pad.Top,
            bounds.Width - pad.Left - pad.Right,
            bounds.Height - pad.Top - pad.Bottom);
        if (plot.Width <= 0 || plot.Height <= 0) return;

        // ---- Y 值域：单点/全等值时 ±1 兜底，再上下各扩 10% 留白 ----
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var p in points)
        {
            if (double.IsNaN(p.Y) || double.IsInfinity(p.Y)) continue;
            if (p.Y < min) min = p.Y;
            if (p.Y > max) max = p.Y;
        }
        if (min > max) return;
        if (max - min < 1e-6) { min -= 1; max += 1; }
        else
        {
            var padY = (max - min) * 0.1;
            min -= padY;
            max += padY;
        }
        var span = max - min;

        double MapX(GrowthChartPoint p) => plot.Left + Math.Clamp(p.X, 0, 1) * plot.Width;
        double MapY(double v) => plot.Bottom - (v - min) / span * plot.Height;

        // ---- 网格线 + 基线 ----
        if (ShowGridLines && GridLineBrush is not null)
        {
            var gridPen = new Pen(GridLineBrush, 1);
            context.DrawLine(gridPen, new Point(plot.Left, plot.Top), new Point(plot.Right, plot.Top));
            context.DrawLine(gridPen, new Point(plot.Left, plot.Center.Y), new Point(plot.Right, plot.Center.Y));
        }
        if (AxisBrush is not null)
            context.DrawLine(new Pen(AxisBrush, 1), new Point(plot.Left, plot.Bottom), new Point(plot.Right, plot.Bottom));

        // ---- Y 刻度文字（右对齐，垂直居中于网格线） ----
        if (LabelBrush is not null)
        {
            DrawCenteredText(context, FormatTick(max), plot.Left - LabelGap, plot.Top, alignRight: true);
            DrawCenteredText(context, FormatTick((max + min) / 2), plot.Left - LabelGap, plot.Center.Y, alignRight: true);
            DrawCenteredText(context, FormatTick(min), plot.Left - LabelGap, plot.Bottom, alignRight: true);
        }

        // ---- 折线 ----
        if (LineBrush is not null && LineWidth > 0 && points.Count > 1)
        {
            var pen = new Pen(LineBrush, LineWidth) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            GrowthChartPoint? prev = null;
            foreach (var p in points)
            {
                if (double.IsNaN(p.Y) || double.IsInfinity(p.Y)) continue;
                if (prev is not null)
                    context.DrawLine(pen, new Point(MapX(prev), MapY(prev.Y)), new Point(MapX(p), MapY(p.Y)));
                prev = p;
            }
        }

        // ---- 数据点 ----
        var dotBrush = DotBrush ?? LineBrush;
        if (dotBrush is not null && DotRadius > 0)
        {
            IPen? dotPen = DotBorderBrush is not null && DotBorderThickness > 0
                ? new Pen(DotBorderBrush, DotBorderThickness)
                : null;
            foreach (var p in points)
            {
                if (double.IsNaN(p.Y) || double.IsInfinity(p.Y)) continue;
                context.DrawEllipse(dotBrush, dotPen, new Point(MapX(p), MapY(p.Y)), DotRadius, DotRadius);
            }
        }

        // ---- X 日期标签 + 数值标签（像素级防重叠兜底） ----
        if (LabelBrush is null) return;
        var drawn = new List<Rect>();
        foreach (var p in points)
        {
            if (double.IsNaN(p.Y) || double.IsInfinity(p.Y)) continue;
            var px = MapX(p);
            var py = MapY(p.Y);

            if (p.ShowXLabel && !string.IsNullOrEmpty(p.XLabel))
            {
                var ft = CreateText(p.XLabel);
                var rect = new Rect(px - ft.Width / 2, plot.Bottom + 3, ft.Width, ft.Height);
                if (!Intersects(drawn, rect))
                {
                    context.DrawText(ft, rect.Position);
                    drawn.Add(rect);
                }
            }

            if (p.ShowValueLabel && !string.IsNullOrEmpty(p.ValueLabel))
            {
                var ft = CreateText(p.ValueLabel);
                var y = Math.Max(0, py - DotRadius - ft.Height - 1);
                var rect = new Rect(px - ft.Width / 2, y, ft.Width, ft.Height);
                if (!Intersects(drawn, rect))
                {
                    context.DrawText(ft, rect.Position);
                    drawn.Add(rect);
                }
            }
        }
    }

    private string FormatTick(double value) => value.ToString(LabelFormat, CultureInfo.CurrentCulture) + Unit;

    private FormattedText CreateText(string text) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelTypeface, LabelFontSize, LabelBrush!);

    /// <summary>绘制文字：alignRight 时以 x 为右边界，y 为垂直中心。</summary>
    private void DrawCenteredText(DrawingContext context, string text, double x, double y, bool alignRight)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ft = CreateText(text);
        var drawX = alignRight ? x - ft.Width : x - ft.Width / 2;
        context.DrawText(ft, new Point(drawX, Math.Max(0, y - ft.Height / 2)));
    }

    private static bool Intersects(List<Rect> drawn, Rect candidate)
    {
        foreach (var r in drawn)
        {
            if (candidate.Left < r.Right + LabelGap && candidate.Right + LabelGap > r.Left &&
                candidate.Top < r.Bottom + LabelGap && candidate.Bottom + LabelGap > r.Top)
                return true;
        }
        return false;
    }
}
