using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TrackTelemetryViewer;

internal static partial class TelemetryLoader
{
    private const double MetersPerDegreeLatitude = 111_320;

    public static IEnumerable<string> EnumerateAimCsvFiles(string folder) =>
        EnumerateFilesRecursively(folder, "*.csv").Where(IsAimCsv);

    public static bool IsAimCsv(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            var first = reader.ReadLine();
            return first is not null &&
                   (first.Replace("\"", string.Empty).StartsWith("Format,AIM CSV", StringComparison.OrdinalIgnoreCase) ||
                    first.StartsWith("# RaceRender Data: TrackAddict", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a Race Studio "AIM CSV File" export. The export carries no latitude/longitude, so the
    /// map is dead-reckoned from GPS speed and heading and closed at the start/finish line.
    /// </summary>
    public static SessionInfo ReadAimCsvSessionInfo(string filePath, Func<string, double>? shiftSecondsForVenue = null)
    {
        var lines = ReadAllLinesShared(filePath);
        if (lines.FirstOrDefault()?.StartsWith("# RaceRender Data: TrackAddict", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ReadTrackAddictCsvSessionInfo(filePath, lines);
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerIndex = -1;
        for (var index = 0; index < lines.Length; index++)
        {
            var fields = SplitCsvLine(lines[index]);
            if (fields.Count == 0)
            {
                continue;
            }

            if (fields[0].Equals("Distance", StringComparison.OrdinalIgnoreCase) ||
                (fields[0].Equals("Time", StringComparison.OrdinalIgnoreCase) && fields.Count > 5))
            {
                headerIndex = index;
                break;
            }

            if (fields.Count >= 2 && fields[0].Length > 0)
            {
                metadata[fields[0]] = fields[1];
            }
        }

        if (headerIndex < 0)
        {
            throw new InvalidDataException($"No channel header row was found in {Path.GetFileName(filePath)}.");
        }

        var names = SplitCsvLine(lines[headerIndex]);
        var firstData = headerIndex + 1;
        while (firstData < lines.Length && !StartsWithNumber(lines[firstData]))
        {
            firstData++;
        }

        var unitsIndex = Enumerable.Range(headerIndex + 1, Math.Max(0, firstData - headerIndex - 1))
            .FirstOrDefault(index => SplitCsvLine(lines[index]) is { Count: > 0 } row &&
                                     !row[0].Equals(names[0], StringComparison.OrdinalIgnoreCase) &&
                                     row[0].Length > 0, -1);
        var units = unitsIndex >= 0 ? SplitCsvLine(lines[unitsIndex]) : [];

        var columnCount = names.Count;
        var rows = new List<double[]>(lines.Length - firstData);
        for (var index = firstData; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split(',');
            var row = new double[columnCount];
            for (var column = 0; column < columnCount && column < parts.Length; column++)
            {
                row[column] = double.TryParse(parts[column], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                              double.IsFinite(value)
                    ? value
                    : 0;
            }

            rows.Add(row);
        }

        if (rows.Count < 20)
        {
            throw new InvalidDataException($"{Path.GetFileName(filePath)} has too few samples.");
        }

        int Find(params string[] candidates) => candidates
            .Select(candidate => names.FindIndex(name => name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(found => found >= 0, -1);

        var speedColumn = Find("GPS_Speed", "GPS Speed", "Speed", "PSH_VEH_SPEED");
        var headingColumn = Find("GPS_Heading", "GPS Heading", "Heading");
        // Older AiM CSV exports can contain a longitudinal accelerometer channel with a large gravity/installation
        // offset (for example, ~+0.9 g at rest). Prefer the GPS-derived longitudinal channel when both are present;
        // retain the accelerometer as a fallback for exports that do not include GPS_LonAcc.
        var gpsLongitudinalColumn = Find("GPS_LonAcc", "GPS LonAcc");
        var longitudinalColumn = gpsLongitudinalColumn >= 0
            ? gpsLongitudinalColumn
            : Find("Longitudinal_a", "InlineAcc", "Longitudinal Acceleration");
        var lateralColumn = Find("Lateral_acc", "GPS_LatAcc", "LateralAcc", "Lateral Acceleration");
        var timeColumn = Find("Time");
        if (speedColumn < 0 || headingColumn < 0)
        {
            throw new InvalidDataException(
                $"{Path.GetFileName(filePath)} needs GPS speed and heading channels to draw the lap.");
        }

        var sampleRate = double.TryParse(
            metadata.GetValueOrDefault("Sample Rate"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) &&
                         rate > 0
            ? rate
            : 10;
        // Logger sample timing drifts slightly from the nominal rate, so scale to the recorded duration to stay in step with the beacons.
        var nominalStep = 1 / sampleRate;
        var step = nominalStep;
        if (double.TryParse(metadata.GetValueOrDefault("Duration"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var recordedDuration) &&
            recordedDuration > 0 && rows.Count > 1)
        {
            var measuredStep = recordedDuration / (rows.Count - 1);
            if (Math.Abs(measuredStep - nominalStep) < nominalStep * 0.05)
            {
                step = measuredStep;
            }
        }

        double TimeSeconds(int row) => timeColumn >= 0 ? rows[row][timeColumn] : row * step;

        var speedFactor = SpeedToMetersPerSecond(units.ElementAtOrDefault(speedColumn));
        if (gpsLongitudinalColumn < 0)
        {
            AlignAccelerometerToGps(rows, longitudinalColumn, speedColumn, headingColumn, lateral: false);
        }
        AlignAccelerometerToGps(rows, lateralColumn, speedColumn, headingColumn, lateral: true);
        var venue = metadata.GetValueOrDefault("Venue")?.Trim();
        if (string.IsNullOrWhiteSpace(venue))
        {
            venue = "AiM track";
        }

        var driver = metadata.GetValueOrDefault("User")?.Trim() ?? string.Empty;
        var vehicle = metadata.GetValueOrDefault("Vehicle")?.Trim() ?? string.Empty;
        var (originLatitude, originLongitude) = CreateSyntheticOrigin(venue);

        var totalSeconds = TimeSeconds(rows.Count - 1);
        var segments = ReadAimCsvSegments(metadata, totalSeconds, shiftSecondsForVenue?.Invoke(venue) ?? 0);
        var channelColumns = Enumerable.Range(0, columnCount)
            .Where(column => column != timeColumn && !names[column].Equals("Distance", StringComparison.OrdinalIgnoreCase))
            .Where(column => rows.Any(row => row[column] != rows[0][column]))
            .ToArray();

        var laps = new List<AiMLapData>();
        foreach (var (segment, segmentIndex) in segments.Select((segment, index) => (segment, index)))
        {
            var firstRow = FindRow(rows.Count, segment.StartS, TimeSeconds, true);
            var lastRow = FindRow(rows.Count, segment.EndS, TimeSeconds, false);
            if (lastRow - firstRow < 10)
            {
                continue;
            }

            var points = BuildAimCsvPoints(
                rows, firstRow, lastRow, TimeSeconds, speedColumn, headingColumn, speedFactor,
                longitudinalColumn, lateralColumn, originLatitude, originLongitude);
            var startTimeS = TimeSeconds(firstRow);
            var channels = channelColumns.Select(column => new AiMChannelData(
                    names[column],
                    units.ElementAtOrDefault(column) ?? string.Empty,
                    Enumerable.Range(firstRow, lastRow - firstRow + 1)
                        .Select(row => new AiMChannelSample((TimeSeconds(row) - startTimeS) * 1000, rows[row][column]))
                        .ToArray()))
                .ToArray();
            laps.Add(new AiMLapData(
                segment.Number ?? segmentIndex + 1,
                segment.StartS * 1000,
                (segment.EndS - segment.StartS) * 1000,
                points,
                channels));
        }

        if (laps.Count == 0)
        {
            throw new InvalidDataException($"No usable laps were found in {Path.GetFileName(filePath)}.");
        }

        var trackLengthM = laps.Max(lap => lap.Points[^1].DistanceM);
        var sessionType = metadata.GetValueOrDefault("Segment") is { Length: > 0 } segmentName &&
                          !segmentName.Equals("Session", StringComparison.OrdinalIgnoreCase)
            ? segmentName
            : "AiM";
        var durationSeconds = double.TryParse(
            metadata.GetValueOrDefault("Duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
            ? duration
            : totalSeconds;
        var csvStart = ReadAimCsvStartTime(metadata, filePath);
        // Race Studio CSV timestamps have no offset field. Interpret their recorded
        // timestamp as UTC, then apply the venue's civil offset for that date.
        csvStart = TrackTimeZone.ToLocalTime(
            new DateTimeOffset(DateTime.SpecifyKind(csvStart, DateTimeKind.Utc)),
            originLatitude, originLongitude, TimeSpan.Zero, venue);

        return new SessionInfo(
            filePath,
            Path.GetFileName(filePath),
            ComputeAiMSessionId(filePath),
            string.Empty,
            null,
            originLatitude,
            originLongitude,
            csvStart,
            durationSeconds,
            string.Empty,
            "UNKNOWN",
            sessionType,
            null,
            venue,
            string.Empty,
            trackLengthM,
            null,
            0,
            0,
            new AiMSessionData(driver, vehicle, venue, laps));
    }

    private static string[] ReadAllLinesShared(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return lines.ToArray();
    }

    private static SessionInfo ReadTrackAddictCsvSessionInfo(string filePath, string[] lines)
    {
        var headerIndex = Array.FindIndex(lines, line => line.StartsWith("\"Time\",", StringComparison.OrdinalIgnoreCase));
        if (headerIndex < 0)
            throw new InvalidDataException($"No TrackAddict channel header row was found in {Path.GetFileName(filePath)}.");

        var names = SplitCsvLine(lines[headerIndex]);
        int Find(string name) => names.FindIndex(value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
        var timeCol = Find("Time");
        var utcCol = Find("UTC Time");
        var lapCol = Find("Lap");
        var latCol = Find("Latitude");
        var lonCol = Find("Longitude");
        var speedCol = Find("Speed (MPH)");
        var accelXCol = Find("Accel X");
        var accelYCol = Find("Accel Y");
        var required = new[] { timeCol, lapCol, latCol, lonCol, speedCol };
        if (required.Any(column => column < 0))
            throw new InvalidDataException($"{Path.GetFileName(filePath)} is missing required TrackAddict channels.");

        var rows = new List<double[]>();
        for (var index = headerIndex + 1; index < lines.Length; index++)
        {
            var fields = SplitCsvLine(lines[index]);
            if (fields.Count < names.Count || !double.TryParse(fields[timeCol], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                continue;
            var row = new double[names.Count];
            for (var column = 0; column < names.Count; column++)
                row[column] = double.TryParse(fields[column], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                    ? value : double.NaN;
            if (required.Any(column => !double.IsFinite(row[column])))
                continue;
            rows.Add(row);
        }
        if (rows.Count < 20)
            throw new InvalidDataException($"{Path.GetFileName(filePath)} has too few TrackAddict samples.");

        var groups = new List<(int Lap, int Start, int End)>();
        var groupStart = 0;
        for (var i = 1; i <= rows.Count; i++)
        {
            if (i < rows.Count && rows[i][lapCol] == rows[groupStart][lapCol]) continue;
            groups.Add(((int)rows[groupStart][lapCol], groupStart, i - 1));
            groupStart = i;
        }
        var originLat = rows.First(row => double.IsFinite(row[latCol]))[latCol];
        var originLon = rows.First(row => double.IsFinite(row[lonCol]))[lonCol];
        var timeOrigin = rows[0][timeCol];
        var speedFactor = 0.44704; // TrackAddict exports speed in MPH.
        var streamPoints = new TelemetryPoint[rows.Count];
        var sessionDistance = 0d;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (index > 0 && double.IsFinite(row[latCol]) && double.IsFinite(row[lonCol]) &&
                double.IsFinite(rows[index - 1][latCol]) && double.IsFinite(rows[index - 1][lonCol]))
            {
                sessionDistance += GpsDistanceMeters(
                    rows[index - 1][latCol], rows[index - 1][lonCol], row[latCol], row[lonCol]);
            }

            streamPoints[index] = new TelemetryPoint(
                sessionDistance,
                (row[timeCol] - timeOrigin) * 1000,
                Math.Max(0, row[speedCol] * speedFactor),
                accelXCol >= 0 ? row[accelXCol] : double.NaN,
                accelYCol >= 0 ? row[accelYCol] : double.NaN,
                row[latCol], row[lonCol]);
        }

        var streamChannelColumns = Enumerable.Range(0, names.Count)
            .Where(column => column != timeCol && column != utcCol)
            .Where(column => rows.Any(row => double.IsFinite(row[column]) && row[column] != rows[0][column]))
            .ToArray();
        var streamChannels = streamChannelColumns.Select(column => new AiMChannelData(
            names[column], names[column].Contains("MPH", StringComparison.OrdinalIgnoreCase) ? "mph" : string.Empty,
            rows.Select((row, index) => new AiMChannelSample(
                streamPoints[index].TimeMs, row[column])).Where(sample => double.IsFinite(sample.Value)).ToArray()))
            .ToArray();

        var laps = new List<AiMLapData>();
        foreach (var (lapNumber, start, end) in groups.Where(group => group.Lap > 0 && group.End - group.Start >= 10))
        {
            var lapDistanceStart = streamPoints[start].DistanceM;
            var lapTimeStart = streamPoints[start].TimeMs;
            var points = streamPoints[start..(end + 1)].Select(point => point with
            {
                DistanceM = point.DistanceM - lapDistanceStart,
                TimeMs = point.TimeMs - lapTimeStart
            }).ToArray();
            var channelCols = Enumerable.Range(0, names.Count).Where(column => column != timeCol && column != utcCol &&
                rows.Skip(start).Take(end - start + 1).Any(row => double.IsFinite(row[column]))).ToArray();
            var channels = channelCols.Select(column => new AiMChannelData(names[column],
                names[column].Contains("MPH", StringComparison.OrdinalIgnoreCase) ? "mph" : string.Empty,
                Enumerable.Range(start, end - start + 1).Select(row => new AiMChannelSample(
                    (rows[row][timeCol] - rows[start][timeCol]) * 1000, rows[row][column])).ToArray())).ToArray();
            laps.Add(new AiMLapData(lapNumber, streamPoints[start].TimeMs,
                (rows[end][timeCol] - rows[start][timeCol]) * 1000, points, channels));
        }
        if (laps.Count == 0)
            throw new InvalidDataException($"No timed laps were found in {Path.GetFileName(filePath)}.");

        var track = Path.GetFileNameWithoutExtension(filePath).Replace("Log-", string.Empty, StringComparison.OrdinalIgnoreCase);
        var firstSpace = track.IndexOf(' ');
        if (firstSpace > 0 && DateTime.TryParseExact(track[..firstSpace], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            track = track[(firstSpace + 1)..];
        track = System.Text.RegularExpressions.Regex.Replace(track, @"\s*-\s*\d+[.:]\d{2}\.\d+.*$", string.Empty).Trim();
        var utcStart = utcCol >= 0 && double.IsFinite(rows[0][utcCol])
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(rows[0][utcCol] * 1000)).UtcDateTime
            : File.GetLastWriteTimeUtc(filePath);
        var localStart = TrackTimeZone.ToLocalTime(new DateTimeOffset(DateTime.SpecifyKind(utcStart, DateTimeKind.Utc)),
            originLat, originLon, TimeSpan.Zero, track);
        return new SessionInfo(filePath, Path.GetFileName(filePath), ComputeAiMSessionId(filePath), string.Empty, null,
            originLat, originLon, localStart, rows[^1][timeCol] - timeOrigin, string.Empty, "UNKNOWN", "TrackAddict",
            null, track, string.Empty, laps.Max(lap => lap.Points[^1].DistanceM), null, 0, 0,
            new AiMSessionData(string.Empty, string.Empty, track, laps,
                new AiMSessionStream(streamPoints, streamChannels)));
    }

    private static double GpsDistanceMeters(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusM = 6_371_000;
        var latitudeDelta = (latitude2 - latitude1) * Math.PI / 180;
        var longitudeDelta = (longitude2 - longitude1) * Math.PI / 180;
        var a = Math.Pow(Math.Sin(latitudeDelta / 2), 2) +
                Math.Cos(latitude1 * Math.PI / 180) * Math.Cos(latitude2 * Math.PI / 180) *
                Math.Pow(Math.Sin(longitudeDelta / 2), 2);
        return earthRadiusM * 2 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private sealed record AimCsvSegment(double StartS, double EndS, int? Number);

    // Beacon-to-beacon segments, dropping pit-lane crossings and in/out laps that are far off the typical lap.
    private static IReadOnlyList<AimCsvSegment> ReadAimCsvSegments(
        IReadOnlyDictionary<string, string> metadata,
        double totalSeconds,
        double shiftSeconds = 0)
    {
        var beacons = metadata.TryGetValue("Beacon Markers", out var beaconText)
            ? beaconText.Split(',')
                .Select(text => double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : double.NaN)
                .Where(double.IsFinite)
                .OrderBy(value => value)
                .ToArray()
            : [];
        if (beacons.Length < 2)
        {
            return [new AimCsvSegment(0, totalSeconds, 1)];
        }

        var segments = Enumerable.Range(0, beacons.Length - 1)
            .Select(index => new AimCsvSegment(beacons[index], beacons[index + 1], index + 1))
            .Where(segment => segment.EndS - segment.StartS > 5)
            .ToArray();
        if (segments.Length == 0)
        {
            return [];
        }

        var durations = segments.Select(segment => segment.EndS - segment.StartS).OrderBy(value => value).ToArray();
        var median = durations[durations.Length / 2];
        return segments
            .Where(segment => segment.EndS - segment.StartS is var length &&
                              length >= median * 0.6 && length <= median * 1.25)
            .Select(segment => segment with { StartS = segment.StartS + shiftSeconds, EndS = segment.EndS + shiftSeconds })
            .Where(segment => segment.StartS >= 0 && segment.EndS <= totalSeconds)
            .ToArray();
    }

    private static IReadOnlyList<TelemetryPoint> BuildAimCsvPoints(
        List<double[]> rows,
        int firstRow,
        int lastRow,
        Func<int, double> timeSeconds,
        int speedColumn,
        int headingColumn,
        double speedFactor,
        int longitudinalColumn,
        int lateralColumn,
        double originLatitude,
        double originLongitude)
    {
        var count = lastRow - firstRow + 1;
        var east = new double[count];
        var north = new double[count];
        var distance = new double[count];
        for (var index = 1; index < count; index++)
        {
            var previous = rows[firstRow + index - 1];
            var current = rows[firstRow + index];
            var seconds = timeSeconds(firstRow + index) - timeSeconds(firstRow + index - 1);
            var speed = Math.Max(0, (previous[speedColumn] + current[speedColumn]) / 2 * speedFactor);
            var heading = DegreesToRadians(current[headingColumn]);
            var step = speed * seconds;
            east[index] = east[index - 1] + step * Math.Sin(heading);
            north[index] = north[index - 1] + step * Math.Cos(heading);
            distance[index] = distance[index - 1] + step;
        }

        // The lap starts and ends at the same beacon, so spread the dead-reckoning drift along the lap.
        var totalDistance = distance[^1];
        var closureEast = east[^1];
        var closureNorth = north[^1];
        var longitudeScale = MetersPerDegreeLatitude * Math.Cos(DegreesToRadians(originLatitude));
        var startS = timeSeconds(firstRow);
        var points = new List<TelemetryPoint>(count);
        for (var index = 0; index < count; index++)
        {
            var fraction = totalDistance > 0 ? distance[index] / totalDistance : 0;
            var row = rows[firstRow + index];
            points.Add(new TelemetryPoint(
                distance[index],
                (timeSeconds(firstRow + index) - startS) * 1000,
                Math.Max(0, row[speedColumn] * speedFactor),
                longitudinalColumn >= 0 ? row[longitudinalColumn] : double.NaN,
                lateralColumn >= 0 ? row[lateralColumn] : double.NaN,
                originLatitude + (north[index] - closureNorth * fraction) / MetersPerDegreeLatitude,
                originLongitude + (east[index] - closureEast * fraction) / longitudeScale));
        }

        return points;
    }

    // The logger's accelerometer can run behind its GPS (about 0.15 s on lateral in a Race Studio export), which leaves
    // g traces sitting several metres late against GPS-placed distance. Measure the lag against the acceleration implied
    // by GPS speed and heading, and re-time the column to match.
    private static void AlignAccelerometerToGps(
        List<double[]> rows, int column, int speedColumn, int headingColumn, bool lateral)
    {
        const int maxLag = 10;
        var count = rows.Count;
        if (column < 0 || column == speedColumn || count < 4 * maxLag)
        {
            return;
        }

        var reference = new double[count];
        for (var row = 1; row < count - 1; row++)
        {
            reference[row] = lateral
                ? rows[row][speedColumn] *
                  Math.IEEERemainder(rows[row + 1][headingColumn] - rows[row - 1][headingColumn], 360)
                : rows[row + 1][speedColumn] - rows[row - 1][speedColumn];
        }

        var correlation = new double[2 * maxLag + 1];
        for (var lag = -maxLag; lag <= maxLag; lag++)
        {
            double sum = 0;
            for (var row = maxLag; row < count - maxLag; row++)
            {
                sum += rows[row + lag][column] * reference[row];
            }

            correlation[lag + maxLag] = Math.Abs(sum);
        }

        var peak = Array.IndexOf(correlation, correlation.Max());
        if (peak == 0 || peak == correlation.Length - 1)
        {
            return;
        }

        var curvature = correlation[peak - 1] - 2 * correlation[peak] + correlation[peak + 1];
        var shift = peak - maxLag +
                    (curvature < 0 ? (correlation[peak - 1] - correlation[peak + 1]) / (2 * curvature) : 0);
        if (Math.Abs(shift) < 0.25)
        {
            return;
        }

        var original = rows.Select(row => row[column]).ToArray();
        for (var row = 0; row < count; row++)
        {
            var position = Math.Clamp(row + shift, 0, count - 1);
            var low = Math.Min((int)position, count - 2);
            rows[row][column] = original[low] + (original[low + 1] - original[low]) * (position - low);
        }
    }

    private static int FindRow(int count, double seconds, Func<int, double> timeSeconds, bool atOrAfter)
    {
        var low = 0;
        var high = count - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (timeSeconds(middle) < seconds)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return atOrAfter || timeSeconds(low) <= seconds ? low : Math.Max(0, low - 1);
    }

    private static double SpeedToMetersPerSecond(string? units) => units?.Trim().ToLowerInvariant() switch
    {
        "mph" => 0.44704,
        "km/h" or "kph" or "kmh" => 1 / 3.6,
        "kn" or "kt" or "knots" => 0.514444,
        _ => 1
    };

    // The CSV has no coordinates, so each venue gets a stable fake origin so its sessions group together.
    private static (double Latitude, double Longitude) CreateSyntheticOrigin(string venue)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(venue.Trim().ToUpperInvariant()));
        var latitude = -20 + BitConverter.ToUInt16(hash, 0) / 65535d * 10;
        var longitude = -20 + BitConverter.ToUInt16(hash, 2) / 65535d * 10;
        return (latitude, longitude);
    }

    private static DateTime ReadAimCsvStartTime(IReadOnlyDictionary<string, string> metadata, string filePath)
    {
        var date = metadata.GetValueOrDefault("Date");
        var time = metadata.GetValueOrDefault("Time");
        string[] formats =
        [
            "MM/dd/yy HH:mm:ss", "M/d/yy H:mm:ss", "MM/dd/yyyy HH:mm:ss", "M/d/yyyy H:mm:ss",
            "yyyy-MM-dd HH:mm:ss", "MM/dd/yy HH:mm", "M/d/yy H:mm"
        ];
        if (!string.IsNullOrWhiteSpace(date) &&
            DateTime.TryParseExact(
                $"{date.Trim()} {time?.Trim()}".Trim(), formats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return File.GetLastWriteTime(filePath);
    }

    private static bool StartsWithNumber(string line) =>
        line.Length > 0 && (char.IsDigit(line[0]) || line[0] == '-' || line[0] == '.');

    private static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var builder = new StringBuilder();
        var quoted = false;
        foreach (var character in line)
        {
            if (character == '"')
            {
                quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                fields.Add(builder.ToString());
                builder.Clear();
            }
            else
            {
                builder.Append(character);
            }
        }

        fields.Add(builder.ToString());
        while (fields.Count > 0 && fields[^1].Length == 0)
        {
            fields.RemoveAt(fields.Count - 1);
        }

        return fields;
    }
}
