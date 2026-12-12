using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrackTelemetryViewer;

internal sealed class TrackMap : FrameworkElement
{
    private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(35, 44, 54));
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(144, 157, 171));
    private static readonly Brush GroundBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255));
    private static readonly Brush PostBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255));
    private static readonly Pen SelectedSectionPen = new(new SolidColorBrush(Color.FromRgb(255, 215, 64)), 6)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    };
    private static readonly Pen[] ElevationPens = Enumerable.Range(0, 32)
        .Select(index => CreateElevationPen(index / 31d))
        .ToArray();
    private static readonly Color[] SegmentPalette =
    [
        Color.FromRgb(229, 72, 77),
        Color.FromRgb(70, 167, 88),
        Color.FromRgb(142, 78, 198),
        Color.FromRgb(245, 217, 10),
        Color.FromRgb(18, 165, 148),
        Color.FromRgb(233, 61, 130),
        Color.FromRgb(194, 121, 43),
        Color.FromRgb(153, 163, 173)
    ];
    private IReadOnlyList<SessionTrace> _traces = [];
    private IReadOnlyList<TrackPoint> _meanlinePoints = [];
    private TrackSegmentMap? _segmentMap;
    private double _cursorDistanceM = double.NaN;
    private double _visibleDistanceStartM;
    private double _visibleDistanceEndM = double.NaN;
    private DrawingGroup? _cachedStaticDrawing;
    private Size _cachedDrawingSize;
    private IReadOnlyList<IReadOnlyList<ProjectedTrackPoint>> _projectedTraces = [];
    private readonly DispatcherTimer _overviewTimer;
    private bool _enable3DOverview;
    private const double DefaultOverviewPitchDegrees = 52;
    private bool _manualOrbit;
    private double _orbitYawDegrees;
    private double _orbitPitchDegrees = DefaultOverviewPitchDegrees;
    private Point? _orbitDragPosition;
    private bool _dragging3D;
    private double _mapZoom = 1;
    private Vector _mapPan;
    private readonly DispatcherTimer _orbitIdleTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private OverviewModel? _overviewModel;
    private Window? _hostWindow;

    public TrackMap()
    {
        SnapsToDevicePixels = true;
        _overviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _overviewTimer.Tick += (_, _) =>
        {
            _cachedStaticDrawing = null;
            InvalidateVisual();
        };
        _orbitIdleTimer.Tick += (_, _) => ResumeOverviewAnimation();
        Loaded += (_, _) => SetHostWindow(Window.GetWindow(this));
        Unloaded += (_, _) => SetHostWindow(null);
        IsVisibleChanged += (_, _) => UpdateOverviewTimer();
    }

    public bool Enable3DOverview
    {
        get => _enable3DOverview;
        set
        {
            if (_enable3DOverview == value)
            {
                return;
            }

            _enable3DOverview = value;
            _cachedStaticDrawing = null;
            ResumeOverviewAnimation();
        }
    }

    // A minimised window still counts as visible, so its state is watched to pause the animation.
    private void SetHostWindow(Window? window)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged -= HostWindow_StateChanged;
        }

        _hostWindow = window;
        if (_hostWindow is not null)
        {
            _hostWindow.StateChanged += HostWindow_StateChanged;
        }

        UpdateOverviewTimer();
    }

    private void HostWindow_StateChanged(object? sender, EventArgs e) => UpdateOverviewTimer();

    private void UpdateOverviewTimer()
    {
        if (IsLoaded && IsVisible && Enable3DOverview && !_manualOrbit &&
            _hostWindow?.WindowState != WindowState.Minimized)
        {
            _overviewTimer.Start();
        }
        else
        {
            _overviewTimer.Stop();
        }
    }

    public IReadOnlyList<SessionTrace> Traces
    {
        get => _traces;
        set
        {
            _traces = value;
            _cachedStaticDrawing = null;
            InvalidateVisual();
        }
    }

    public IReadOnlyList<TrackPoint> MeanlinePoints
    {
        get => _meanlinePoints;
        set
        {
            _meanlinePoints = value;
            _overviewModel = null;
            _cachedStaticDrawing = null;
            ResumeOverviewAnimation();
        }
    }

    public TrackSegmentMap? SegmentMap
    {
        get => _segmentMap;
        set
        {
            _segmentMap = value;
            _cachedStaticDrawing = null;
            InvalidateVisual();
        }
    }

    public double CursorDistanceM
    {
        get => _cursorDistanceM;
        set
        {
            _cursorDistanceM = value;
            InvalidateVisual();
        }
    }

    public void SetVisibleDistanceRange(double startM, double endM)
    {
        _visibleDistanceStartM = startM;
        _visibleDistanceEndM = endM;
        InvalidateVisual();
    }

    private void ResumeOverviewAnimation()
    {
        _orbitIdleTimer.Stop();
        _manualOrbit = false;
        _orbitPitchDegrees = DefaultOverviewPitchDegrees;
        _orbitDragPosition = null;
        ReleaseMouseCapture();
        Cursor = null;
        UpdateOverviewTimer();
        InvalidateVisual();
    }

    private double AnimatedYawDegrees() =>
        24 * Math.Sin((Environment.TickCount64 - _overviewStartTicks) / 1000d * 2 * Math.PI / 26);

    // Clicking the 3D overview freezes the orbit where it is; dragging then spins (horizontal) and tilts (vertical)
    // the map, and a double-click or 10 seconds without dragging hands it back to the animation.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Enable3DOverview && _meanlinePoints.Count > 1)
        {
            if (e.ClickCount == 2)
            {
                ResumeOverviewAnimation();
                e.Handled = true;
                return;
            }
            if (!_manualOrbit)
            {
                _orbitYawDegrees = AnimatedYawDegrees();
                _manualOrbit = true;
                UpdateOverviewTimer();
            }
        }
        _dragging3D = Enable3DOverview && _meanlinePoints.Count > 1;
        if (_dragging3D)
        {
            _orbitIdleTimer.Stop();
        }
        else if (_mapZoom <= 1.0001)
        {
            return;
        }
        _orbitDragPosition = e.GetPosition(this);
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (_meanlinePoints.Count < 2)
        {
            return;
        }
        Enable3DOverview = true;
        if (!_manualOrbit)
        {
            _orbitYawDegrees = AnimatedYawDegrees();
            _manualOrbit = true;
            UpdateOverviewTimer();
        }
        _dragging3D = true;
        _orbitIdleTimer.Stop();
        _orbitDragPosition = e.GetPosition(this);
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var oldZoom = _mapZoom;
        _mapZoom = Math.Clamp(_mapZoom * Math.Pow(1.2, e.Delta / 120d), 1, 20);
        if (Math.Abs(_mapZoom - oldZoom) < 0.0001) return;
        if (_mapZoom <= 1.0001)
        {
            _mapPan = default;
        }
        else
        {
            var center = new Point(ActualWidth / 2, ActualHeight / 2);
            var pivot = e.GetPosition(this) - center - _mapPan;
            _mapPan += pivot * (1 - _mapZoom / oldZoom);
        }
        _cachedStaticDrawing = null;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_orbitDragPosition is not { } previous ||
            (e.LeftButton != MouseButtonState.Pressed && e.RightButton != MouseButtonState.Pressed))
        {
            return;
        }

        var position = e.GetPosition(this);
        if (_dragging3D)
        {
            _orbitYawDegrees = (_orbitYawDegrees + (position.X - previous.X) * 0.5) % 360;
            _orbitPitchDegrees = Math.Clamp(_orbitPitchDegrees + (position.Y - previous.Y) * 0.4, 5, 90);
        }
        else _mapPan += position - previous;
        _orbitDragPosition = position;
        _cachedStaticDrawing = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag(e);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        EndDrag(e);
    }

    private void EndDrag(MouseButtonEventArgs e)
    {
        if (_orbitDragPosition is null)
        {
            return;
        }

        _orbitDragPosition = null;
        _dragging3D = false;
        ReleaseMouseCapture();
        Cursor = null;
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _orbitDragPosition = null;
        Cursor = null;
        if (_manualOrbit)
        {
            _orbitIdleTimer.Start();
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var size = new Size(ActualWidth, ActualHeight);
        // Transparent fill so clicks anywhere on the map reach the orbit handlers, not just on drawn lines.
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        if (_cachedStaticDrawing is null || _cachedDrawingSize != size)
        {
            var cachedDrawing = new DrawingGroup();
            using (var cachedContext = cachedDrawing.Open())
            {
                DrawStaticContent(cachedContext);
            }

            cachedDrawing.Freeze();
            _cachedStaticDrawing = cachedDrawing;
            _cachedDrawingSize = size;
        }

        drawingContext.DrawDrawing(_cachedStaticDrawing);
        DrawSelectedSection(drawingContext);
        for (var index = 0; index < _projectedTraces.Count; index++)
        {
            var sample = FindNearestPoint(_projectedTraces[index], _cursorDistanceM);
            if (sample is null)
            {
                continue;
            }

            var color = index == 0 ? Brushes.DeepSkyBlue : Brushes.Orange;
            var radius = index == 0 ? 5 : 4;
            drawingContext.DrawEllipse(color, new Pen(Brushes.White, 1),
                sample.Value.Position, radius, radius);
        }
    }

    private void DrawSelectedSection(DrawingContext context)
    {
        if (!double.IsFinite(_visibleDistanceEndM) || _projectedTraces.Count == 0 ||
            _projectedTraces[0].Count < 2 || _visibleDistanceEndM <= _visibleDistanceStartM)
        {
            return;
        }

        // One path rather than a line per sample: this runs on every cursor move.
        var points = _projectedTraces[0];
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            var drawing = false;
            for (var i = 1; i < points.Count; i++)
            {
                var first = points[i - 1];
                var second = points[i];
                var delta = second.DistanceM - first.DistanceM;
                if (!double.IsFinite(delta) || delta <= 0 || second.DistanceM < _visibleDistanceStartM ||
                    first.DistanceM > _visibleDistanceEndM)
                {
                    drawing = false;
                    continue;
                }

                var fromRatio = Math.Clamp((_visibleDistanceStartM - first.DistanceM) / delta, 0, 1);
                var toRatio = Math.Clamp((_visibleDistanceEndM - first.DistanceM) / delta, 0, 1);
                Point Interpolate(double ratio) => new(
                    first.Position.X + (second.Position.X - first.Position.X) * ratio,
                    first.Position.Y + (second.Position.Y - first.Position.Y) * ratio);
                if (!drawing)
                {
                    path.BeginFigure(Interpolate(fromRatio), false, false);
                    drawing = true;
                }

                path.LineTo(Interpolate(toRatio), true, false);
            }
        }

        geometry.Freeze();
        context.DrawGeometry(null, SelectedSectionPen, geometry);
    }

    private void DrawStaticContent(DrawingContext drawingContext)
    {
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        drawingContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(18, 24, 30)), null, bounds);

        for (var x = 0d; x < ActualWidth; x += 36)
        {
            drawingContext.DrawLine(new Pen(GridBrush, 0.7), new Point(x, 0), new Point(x, ActualHeight));
        }

        for (var y = 0d; y < ActualHeight; y += 36)
        {
            drawingContext.DrawLine(new Pen(GridBrush, 0.7), new Point(0, y), new Point(ActualWidth, y));
        }

        var gpsPoints = _traces.SelectMany(trace => trace.Points)
            .Where(point => double.IsFinite(point.Latitude) && double.IsFinite(point.Longitude))
            .ToArray();
        var meanlinePoints = _meanlinePoints
            .Where(point => double.IsFinite(point.Latitude) && double.IsFinite(point.Longitude))
            .ToArray();
        var projectedTraces = new List<IReadOnlyList<ProjectedTrackPoint>>(_traces.Count);
        if (gpsPoints.Length == 0 && meanlinePoints.Length == 0)
        {
            DrawText(drawingContext, "GPS track unavailable", 16, 18, TextBrush, 12);
            _projectedTraces = projectedTraces;
            return;
        }

        if (Enable3DOverview && meanlinePoints.Length > 1)
        {
            Draw3DOverview(drawingContext, meanlinePoints);
            _projectedTraces = projectedTraces;
            return;
        }

        var coordinates = gpsPoints.Select(point => (point.Latitude, point.Longitude))
            .Concat(meanlinePoints.Select(point => (point.Latitude, point.Longitude)))
            .ToArray();
        var minLatitude = coordinates.Min(point => point.Latitude);
        var maxLatitude = coordinates.Max(point => point.Latitude);
        var minLongitude = coordinates.Min(point => point.Longitude);
        var maxLongitude = coordinates.Max(point => point.Longitude);
        var centerLatitude = (minLatitude + maxLatitude) / 2;
        var cosine = Math.Cos(centerLatitude * Math.PI / 180);
        var longitudeScale = Math.Max(0.01, cosine);
        var longitudeSpan = Math.Max((maxLongitude - minLongitude) * longitudeScale, 0.000001);
        var latitudeSpan = Math.Max(maxLatitude - minLatitude, 0.000001);
        var mapRect = new Rect(24, 36, Math.Max(1, ActualWidth - 48), Math.Max(1, ActualHeight - 64));
        var scale = Math.Min(mapRect.Width / longitudeSpan, mapRect.Height / latitudeSpan);
        var scaledWidth = longitudeSpan * scale;
        var scaledHeight = latitudeSpan * scale;
        var left = mapRect.Left + (mapRect.Width - scaledWidth) / 2;
        var top = mapRect.Top + (mapRect.Height - scaledHeight) / 2;

        Point ProjectCoordinates(double latitude, double longitude) => TransformMapPoint(new Point(
            left + (longitude - minLongitude) * longitudeScale * scale,
            top + (maxLatitude - latitude) * scale));
        Point ProjectTelemetry(TelemetryPoint point) => ProjectCoordinates(point.Latitude, point.Longitude);
        Point ProjectTrackPoint(TrackPoint point) => ProjectCoordinates(point.Latitude, point.Longitude);

        DrawText(drawingContext, meanlinePoints.Length > 0
                ? "TRACK MEANLINE  ·  WHEEL TO ZOOM  ·  DRAG TO PAN  ·  RIGHT-DRAG FOR ELEVATION"
                : "GPS TRACE  ·  WHEEL TO ZOOM  ·  DRAG TO PAN",
            14, 12, TextBrush, 9);
        if (meanlinePoints.Length > 0)
        {
            if (_segmentMap is { } overviewSegments)
            {
                DrawSegmentedPath(drawingContext,
                    meanlinePoints.Select(point => (point.DistanceM, ProjectTrackPoint(point))).ToArray(),
                    overviewSegments, 4, 1);
            }
            else
            {
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(ProjectTrackPoint(meanlinePoints[0]), false, false);
                    foreach (var point in meanlinePoints.Skip(1))
                    {
                        context.LineTo(ProjectTrackPoint(point), true, false);
                    }
                }

                geometry.Freeze();
                drawingContext.DrawGeometry(null, new Pen(Brushes.LightSeaGreen, 3)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                }, geometry);
            }
        }
        else if (_segmentMap is { } sessionSegments && _traces.Count > 0)
        {
            DrawSegmentedPath(drawingContext,
                _traces[0].Points
                    .Where(point => double.IsFinite(point.Latitude) && double.IsFinite(point.Longitude))
                    .Select(point => (point.DistanceM, ProjectTelemetry(point)))
                    .ToArray(),
                sessionSegments, 9, 0.5);
        }

        var legendY = 12d;
        for (var index = 0; index < _traces.Count; index++)
        {
            var trace = _traces[index];
            var color = index == 0 ? Brushes.DeepSkyBlue : Brushes.Orange;
            var legendX = ActualWidth - 155 - (_traces.Count - 1 - index) * 105;
            drawingContext.DrawEllipse(color, null, new Point(legendX, legendY + 6), 4, 4);
            DrawText(drawingContext, index == 0 ? "Session" : "Reference",
                legendX + 9, legendY, TextBrush, 9);

            var geometry = new StreamGeometry();
            var projectedPoints = new List<ProjectedTrackPoint>(trace.Points.Count);
            using (var context = geometry.Open())
            {
                var drawing = false;
                foreach (var point in trace.Points)
                {
                    if (!double.IsFinite(point.Latitude) || !double.IsFinite(point.Longitude))
                    {
                        drawing = false;
                        continue;
                    }

                    var projected = ProjectTelemetry(point);
                    projectedPoints.Add(new ProjectedTrackPoint(point.DistanceM, projected));
                    if (!drawing)
                    {
                        context.BeginFigure(projected, false, false);
                        drawing = true;
                    }
                    else
                    {
                        context.LineTo(projected, true, false);
                    }
                }
            }

            geometry.Freeze();
            var pen = new Pen(color, index == 0 ? 2.5 : 1.8)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            drawingContext.DrawGeometry(null, pen, geometry);
            projectedTraces.Add(projectedPoints);
        }

        _projectedTraces = projectedTraces;
    }

    // The parts of the 3D overview that don't depend on the orbit angle, kept between animation frames.
    private sealed record OverviewModel(
        double[] X,
        double[] Y,
        double[] Z,
        double Radius,
        bool HasAltitude,
        double AltitudeRange,
        double Exaggeration);

    private static OverviewModel BuildOverviewModel(IReadOnlyList<TrackPoint> points)
    {
        const double metersPerDegree = 111320;
        var centerLatitude = points.Average(point => point.Latitude);
        var centerLongitude = points.Average(point => point.Longitude);
        var longitudeScale = Math.Max(0.01, Math.Cos(centerLatitude * Math.PI / 180)) * metersPerDegree;
        var x = points.Select(point => (point.Longitude - centerLongitude) * longitudeScale).ToArray();
        var y = points.Select(point => (point.Latitude - centerLatitude) * metersPerDegree).ToArray();
        var validAltitudes = points.Where(point => double.IsFinite(point.AltitudeM))
            .Select(point => point.AltitudeM).ToArray();
        var hasAltitude = validAltitudes.Length >= (points.Count + 1) / 2;
        var minimumAltitude = hasAltitude ? validAltitudes.Min() : 0;
        var altitudeRange = hasAltitude ? validAltitudes.Max() - minimumAltitude : 0;
        var radius = Math.Max(1, points.Select((_, index) => Math.Sqrt(x[index] * x[index] + y[index] * y[index])).Max());
        var exaggeration = altitudeRange > 0.5 ? Math.Clamp(radius * 0.25 / altitudeRange, 1, 8) : 1;
        var z = points.Select(point => hasAltitude && double.IsFinite(point.AltitudeM)
            ? (point.AltitudeM - minimumAltitude) * exaggeration
            : 0).ToArray();
        return new OverviewModel(x, y, z, radius, hasAltitude, altitudeRange, exaggeration);
    }

    private void Draw3DOverview(DrawingContext drawingContext, IReadOnlyList<TrackPoint> points)
    {
        var (x, y, z, radius, hasAltitude, altitudeRange, exaggeration) =
            _overviewModel ??= BuildOverviewModel(points);
        var maxHeight = altitudeRange * exaggeration;
        var pitch = _orbitPitchDegrees * Math.PI / 180;
        var sinPitch = Math.Sin(pitch);
        var cosPitch = Math.Cos(pitch);
        var yaw = (_manualOrbit ? _orbitYawDegrees : AnimatedYawDegrees()) * Math.PI / 180;
        var sinYaw = Math.Sin(yaw);
        var cosYaw = Math.Cos(yaw);
        var mapRect = new Rect(24, 36, Math.Max(1, ActualWidth - 48), Math.Max(1, ActualHeight - 64));
        var scale = Math.Min(mapRect.Width / (2 * radius),
            mapRect.Height / (2 * radius * sinPitch + maxHeight * cosPitch));
        var centerX = mapRect.Left + mapRect.Width / 2;
        var centerY = mapRect.Top + mapRect.Height / 2 + maxHeight * cosPitch * scale / 2;

        Point Project(int index, double height)
        {
            var rotatedX = x[index] * cosYaw - y[index] * sinYaw;
            var rotatedY = x[index] * sinYaw + y[index] * cosYaw;
            return TransformMapPoint(new Point(
                centerX + rotatedX * scale,
                centerY - (height * cosPitch + rotatedY * sinPitch) * scale));
        }

        var groundPoints = points.Select((point, index) =>
            new ProjectedTrackPoint(point.DistanceM, Project(index, 0))).ToArray();
        if (_segmentMap is { } segmentMap)
        {
            DrawSegmentedPath(drawingContext,
                groundPoints.Select(point => (point.DistanceM, point.Position)).ToArray(), segmentMap, 3, 0.48);
        }
        else
        {
            DrawOverviewPolyline(drawingContext, groundPoints.Select(point => point.Position), GroundBrush, 3);
        }

        if (hasAltitude)
        {
            var postPen = new Pen(PostBrush, 1);
            var postStride = Math.Max(1, points.Count / 80);
            for (var index = 0; index < points.Count; index += postStride)
            {
                drawingContext.DrawLine(postPen, Project(index, 0), Project(index, z[index]));
            }
        }

        // Consecutive segments of the same colour are drawn as one path; a line per segment is too slow to animate.
        var run = new List<Point> { Project(0, z[0]) };
        var runPen = -1;
        for (var index = 1; index < points.Count; index++)
        {
            var ratio = altitudeRange > 0 ? Math.Clamp(z[index] / maxHeight, 0, 1) : 0.5;
            var penIndex = (int)Math.Round(ratio * (ElevationPens.Length - 1));
            if (penIndex != runPen && runPen >= 0)
            {
                DrawPolyline(drawingContext, ElevationPens[runPen], run);
                run = [run[^1]];
            }

            runPen = penIndex;
            run.Add(Project(index, z[index]));
        }

        if (runPen >= 0)
        {
            DrawPolyline(drawingContext, ElevationPens[runPen], run);
        }

        DrawText(drawingContext,
            _manualOrbit
                ? "TRACK MEANLINE  ·  3D  ·  DRAG TO ORBIT  ·  DOUBLE-CLICK TO RESUME"
                : "TRACK MEANLINE  ·  3D  ·  CLICK TO ORBIT",
            14, 12, TextBrush, 9);
        if (hasAltitude)
        {
            DrawText(drawingContext,
                $"ELEVATION {altitudeRange:0} m  ·  RELIEF x{exaggeration:0.#}",
                14, Math.Max(20, ActualHeight - 22), TextBrush, 9);
        }
    }

    private readonly long _overviewStartTicks = Environment.TickCount64;

    private Point TransformMapPoint(Point point)
    {
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        return center + (point - center) * _mapZoom + _mapPan;
    }

    private static Pen CreateElevationPen(double ratio)
    {
        var low = Color.FromRgb(63, 167, 255);
        var high = Color.FromRgb(255, 179, 71);
        var color = Color.FromRgb(
            (byte)(low.R + (high.R - low.R) * ratio),
            (byte)(low.G + (high.G - low.G) * ratio),
            (byte)(low.B + (high.B - low.B) * ratio));
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, 3.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static void DrawOverviewPolyline(
        DrawingContext drawingContext,
        IEnumerable<Point> points,
        Brush brush,
        double thickness) =>
        DrawPolyline(drawingContext, new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        }, points);

    private static void DrawPolyline(DrawingContext drawingContext, Pen pen, IEnumerable<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            using var enumerator = points.GetEnumerator();
            if (!enumerator.MoveNext())
            {
                return;
            }

            context.BeginFigure(enumerator.Current, false, false);
            while (enumerator.MoveNext())
            {
                context.LineTo(enumerator.Current, true, false);
            }
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private static void DrawSegmentedPath(
        DrawingContext drawingContext,
        IReadOnlyList<(double DistanceM, Point Position)> points,
        TrackSegmentMap segments,
        double thickness,
        double opacity)
    {
        if (points.Count < 2)
        {
            return;
        }

        var runIndex = segments.IndexAt(points[1].DistanceM);
        var run = new List<Point> { points[0].Position };
        void Flush()
        {
            if (run.Count < 2)
            {
                return;
            }

            var color = SegmentPalette[runIndex % SegmentPalette.Length];
            var brush = new SolidColorBrush(color) { Opacity = opacity };
            brush.Freeze();
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(run[0], false, false);
                foreach (var point in run.Skip(1))
                {
                    context.LineTo(point, true, false);
                }
            }

            geometry.Freeze();
            drawingContext.DrawGeometry(null, new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat,
                LineJoin = PenLineJoin.Round
            }, geometry);
        }

        for (var index = 1; index < points.Count; index++)
        {
            var pointIndex = segments.IndexAt(points[index].DistanceM);
            if (pointIndex != runIndex)
            {
                Flush();
                runIndex = pointIndex;
                run = [points[index - 1].Position];
            }

            run.Add(points[index].Position);
        }

        Flush();
    }

    private static ProjectedTrackPoint? FindNearestPoint(
        IReadOnlyList<ProjectedTrackPoint> points,
        double distanceM)
    {
        if (points.Count == 0 || !double.IsFinite(distanceM))
        {
            return null;
        }

        var low = 0;
        var high = points.Count - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (points[middle].DistanceM < distanceM)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (low > 0 && Math.Abs(points[low - 1].DistanceM - distanceM) <
            Math.Abs(points[low].DistanceM - distanceM))
        {
            low--;
        }

        return points[low];
    }

    private readonly record struct ProjectedTrackPoint(double DistanceM, Point Position);

    private static void DrawText(DrawingContext context, string text, double x, double y, Brush brush, double size)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            size,
            brush,
            VisualTreeHelper.GetDpi(Application.Current.MainWindow!).PixelsPerDip);
        context.DrawText(formatted, new Point(x, y));
    }
}
