namespace TrackTelemetryViewer;

/// <summary>Applies a centered distance-window average to the displayed lap delta without changing source telemetry.</summary>
internal static class DeltaTimeSmoothing
{
    public static IReadOnlyList<ChartValue> CreateValues(
        SessionTrace primary, SessionTrace reference, double windowMeters)
    {
        var raw = primary.Points.Select(point => new ChartValue(
            point.DistanceM,
            point.DistanceM <= reference.DistanceM
                ? (point.TimeMs - TelemetryLoader.InterpolateTimeMs(reference.Points, point.DistanceM)) / 1000d
                : double.NaN)).ToArray();
        if (!(windowMeters > 0) || raw.Length < 3)
        {
            return raw;
        }

        const double gridStepMeters = 1;
        var endDistance = Math.Min(primary.DistanceM, reference.DistanceM);
        var gridCount = (int)Math.Ceiling(endDistance / gridStepMeters) + 1;
        var grid = new ChartValue[gridCount];
        for (var index = 0; index < gridCount; index++)
        {
            var distance = Math.Min(index * gridStepMeters, endDistance);
            grid[index] = new ChartValue(distance, Interpolate(raw, distance));
        }

        var filteredGrid = new ChartValue[grid.Length];
        var halfWindow = windowMeters / 2;
        var left = 0;
        var right = -1;
        var sum = 0d;
        var count = 0;
        for (var index = 0; index < grid.Length; index++)
        {
            var lower = grid[index].DistanceM - halfWindow;
            var upper = grid[index].DistanceM + halfWindow;
            while (right + 1 < grid.Length && grid[right + 1].DistanceM <= upper)
            {
                right++;
                if (double.IsFinite(grid[right].Value))
                {
                    sum += grid[right].Value;
                    count++;
                }
            }

            while (left <= right && grid[left].DistanceM < lower)
            {
                if (double.IsFinite(grid[left].Value))
                {
                    sum -= grid[left].Value;
                    count--;
                }

                left++;
            }

            filteredGrid[index] = new ChartValue(grid[index].DistanceM, count > 0 ? sum / count : double.NaN);
        }

        return raw.Select(point => new ChartValue(point.DistanceM,
            double.IsFinite(point.Value) ? Interpolate(filteredGrid, point.DistanceM) : double.NaN)).ToArray();
    }

    private static double Interpolate(IReadOnlyList<ChartValue> values, double distance)
    {
        var low = 0;
        var high = values.Count - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (values[middle].DistanceM < distance)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        var after = low;
        if (after == 0 || values[after].DistanceM == distance)
        {
            return values[after].Value;
        }

        var before = after - 1;
        var span = values[after].DistanceM - values[before].DistanceM;
        if (!(span > 0) || !double.IsFinite(values[before].Value) || !double.IsFinite(values[after].Value))
        {
            return double.NaN;
        }

        var fraction = (distance - values[before].DistanceM) / span;
        return values[before].Value + (values[after].Value - values[before].Value) * fraction;
    }
}
