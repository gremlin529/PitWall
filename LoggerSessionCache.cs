using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TrackTelemetryViewer;

/// <summary>
/// Keeps decoded logger sessions (XRK/XRZ, AiM CSV, VBO) on disk, as decoding them is most of the time spent opening
/// a folder. An entry is used only while the source file's size and modified time, the app build and its XRK reader
/// are all unchanged, so decoder changes never need a version number bumping here.
/// </summary>
internal static class LoggerSessionCache
{
    private const int FormatMarker = 0x31435750; // "PWC1"
    private static readonly TimeSpan UnusedEntryLifetime = TimeSpan.FromDays(60);
    private static readonly string DecoderStamp = CreateDecoderStamp();

    private static string CacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitWall", "logger-sessions");

    // Kept on this computer rather than in viewer-settings.json: that file belongs to a data folder, while one cache
    // serves every folder.
    private static string SwitchPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitWall", "logger-cache.txt");

    private static volatile bool _isEnabled = ReadSwitch();

    /// <summary>Whether decoded sessions are saved and reused; on unless the user has turned it off.</summary>
    public static bool IsEnabled => _isEnabled;

    /// <summary>Turns the cache on or off and remembers the choice. Turning it off deletes what was saved.</summary>
    public static void SetEnabled(bool enabled)
    {
        _isEnabled = enabled;
        if (!enabled)
        {
            DeleteEntries(_ => true);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(SwitchPath)!);
        File.WriteAllText(SwitchPath, enabled ? "on" : "off");
    }

    /// <summary>The disk space the cache takes up now.</summary>
    public static long SizeBytes()
    {
        try
        {
            return Directory.Exists(CacheFolder)
                ? new DirectoryInfo(CacheFolder).EnumerateFiles().Sum(entry => entry.Length)
                : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static bool ReadSwitch()
    {
        try
        {
            return !File.Exists(SwitchPath) ||
                   !File.ReadAllText(SwitchPath).Trim().Equals("off", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <param name="shiftSecondsForVenue">
    /// For CSV exports, the start/finish shift <paramref name="decode"/> cuts laps with; an entry cut with another
    /// shift is decoded again.
    /// </param>
    public static SessionInfo GetOrDecode(
        string filePath, Func<string, SessionInfo> decode, Func<string, double>? shiftSecondsForVenue = null)
    {
        if (!IsEnabled)
        {
            return decode(filePath);
        }

        // Taken before decoding, so a file that changes meanwhile doesn't match its entry next time.
        var source = new FileInfo(filePath);
        var (length, modified) = (source.Length, source.LastWriteTimeUtc.Ticks);
        var entryPath = Path.Combine(CacheFolder, TelemetryLoader.ComputeAiMSessionId(filePath) + ".bin");
        if (TryRead(entryPath, filePath, length, modified, shiftSecondsForVenue) is { } cached)
        {
            return cached;
        }

        var session = decode(filePath);
        Write(entryPath, session, length, modified, ShiftFor(session, shiftSecondsForVenue));
        return session;
    }

    /// <summary>
    /// Deletes entries that haven't been used for a while, e.g. for files since moved or deleted, or every entry
    /// when the cache is off, in case one was in use when it was turned off.
    /// </summary>
    public static void RemoveUnused() => DeleteEntries(entry =>
        !IsEnabled || DateTime.UtcNow - entry.LastWriteTimeUtc > UnusedEntryLifetime);

    private static void DeleteEntries(Func<FileInfo, bool> shouldDelete)
    {
        try
        {
            if (!Directory.Exists(CacheFolder))
            {
                return;
            }

            foreach (var entry in new DirectoryInfo(CacheFolder).EnumerateFiles().Where(shouldDelete))
            {
                try
                {
                    entry.Delete();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // In use; the next folder load tries again.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static double ShiftFor(SessionInfo session, Func<string, double>? shiftSecondsForVenue) =>
        shiftSecondsForVenue?.Invoke(session.AiMData!.TrackName) ?? 0;

    private static string CreateDecoderStamp()
    {
        var reader = new FileInfo(Path.Combine(
            AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "XrkReader.exe" : "XrkReader"));
        return $"{typeof(LoggerSessionCache).Module.ModuleVersionId}|" +
               (reader.Exists ? $"{reader.Length}|{reader.LastWriteTimeUtc.Ticks}" : "no reader");
    }

    private static SessionInfo? TryRead(
        string entryPath, string filePath, long length, long modified, Func<string, double>? shiftSecondsForVenue)
    {
        try
        {
            if (!File.Exists(entryPath))
            {
                return null;
            }

            SessionInfo session;
            using (var reader = new BinaryReader(File.OpenRead(entryPath), Encoding.UTF8))
            {
                if (reader.ReadInt32() != FormatMarker || reader.ReadString() != DecoderStamp ||
                    reader.ReadInt64() != length || reader.ReadInt64() != modified)
                {
                    return null;
                }

                var shiftSeconds = reader.ReadDouble();
                session = ReadSession(reader, filePath);
                if (!shiftSeconds.Equals(ShiftFor(session, shiftSecondsForVenue)))
                {
                    return null;
                }
            }

            MarkUsed(entryPath);
            return session;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           InvalidDataException or FormatException or ArgumentException)
        {
            return null; // unreadable entry: decode the file again
        }
    }

    private static void MarkUsed(string entryPath)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(entryPath) > TimeSpan.FromDays(1))
            {
                File.SetLastWriteTimeUtc(entryPath, DateTime.UtcNow);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Write(string entryPath, SessionInfo session, long length, long modified, double shiftSeconds)
    {
        // Written beside the entry and then moved, so a crash or a second instance can't leave a partial entry.
        var temporaryPath = $"{entryPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(CacheFolder);
            using (var writer = new BinaryWriter(File.Create(temporaryPath), Encoding.UTF8))
            {
                writer.Write(FormatMarker);
                writer.Write(DecoderStamp);
                writer.Write(length);
                writer.Write(modified);
                writer.Write(shiftSeconds);
                WriteSession(writer, session);
            }

            if (IsEnabled)
            {
                File.Move(temporaryPath, entryPath, overwrite: true);
            }
            else
            {
                File.Delete(temporaryPath); // turned off while this was being written
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // Only what a logger decoder sets; the Garmin-only fields (metadata, meanline and optimal lap files) stay empty.
    private static void WriteSession(BinaryWriter writer, SessionInfo session)
    {
        var data = session.AiMData!;
        writer.Write(session.SessionGuid);
        writer.Write(session.Latitude);
        writer.Write(session.Longitude);
        writer.Write(session.LocalStart.Ticks);
        writer.Write((int)session.LocalStart.Kind);
        writer.Write(session.SessionDurationSeconds);
        writer.Write(session.VehicleAlias);
        writer.Write(session.TrackCondition);
        writer.Write(session.RaceType);
        writer.Write(session.MeanlineTrackName);
        writer.Write(session.MeanlineConfigurationName);
        writer.Write(session.MeanlineLengthM);
        writer.Write(data.DriverName);
        writer.Write(data.VehicleName);
        writer.Write(data.TrackName);
        writer.Write(data.Laps.Count);
        foreach (var lap in data.Laps)
        {
            writer.Write(lap.Number);
            writer.Write(lap.StartTimeMs);
            writer.Write(lap.DurationMs);
            WriteArray(writer, lap.Points);
            WriteChannels(writer, lap.Channels);
        }

        writer.Write(data.Stream is not null);
        if (data.Stream is { } stream)
        {
            WriteArray(writer, stream.Points);
            WriteChannels(writer, stream.Channels);
        }
    }

    private static SessionInfo ReadSession(BinaryReader reader, string filePath)
    {
        var sessionId = reader.ReadString();
        var latitude = reader.ReadDouble();
        var longitude = reader.ReadDouble();
        var localStart = new DateTime(reader.ReadInt64(), (DateTimeKind)reader.ReadInt32());
        var durationSeconds = reader.ReadDouble();
        var vehicleAlias = reader.ReadString();
        var trackCondition = reader.ReadString();
        var raceType = reader.ReadString();
        var trackName = reader.ReadString();
        var configurationName = reader.ReadString();
        var lengthM = reader.ReadDouble();
        var driver = reader.ReadString();
        var vehicle = reader.ReadString();
        var venue = reader.ReadString();
        var laps = new AiMLapData[ReadCount(reader, 1)];
        for (var index = 0; index < laps.Length; index++)
        {
            laps[index] = new AiMLapData(
                reader.ReadInt32(), reader.ReadDouble(), reader.ReadDouble(),
                ReadArray<TelemetryPoint>(reader), ReadChannels(reader));
        }

        var stream = reader.ReadBoolean()
            ? new AiMSessionStream(ReadArray<TelemetryPoint>(reader), ReadChannels(reader))
            : null;
        return new SessionInfo(
            filePath, Path.GetFileName(filePath), sessionId, string.Empty, null, latitude, longitude, localStart,
            durationSeconds, vehicleAlias, trackCondition, raceType, null, trackName, configurationName, lengthM,
            null, 0, 0, new AiMSessionData(driver, vehicle, venue, laps, stream));
    }

    private static void WriteChannels(BinaryWriter writer, IReadOnlyList<AiMChannelData> channels)
    {
        writer.Write(channels.Count);
        foreach (var channel in channels)
        {
            writer.Write(channel.Name);
            writer.Write(channel.Units);
            WriteArray(writer, channel.Samples);
        }
    }

    private static AiMChannelData[] ReadChannels(BinaryReader reader)
    {
        var channels = new AiMChannelData[ReadCount(reader, 1)];
        for (var index = 0; index < channels.Length; index++)
        {
            channels[index] = new AiMChannelData(
                reader.ReadString(), reader.ReadString(), ReadArray<AiMChannelSample>(reader));
        }

        return channels;
    }

    // Samples are structs of doubles, so whole arrays are copied as bytes instead of value by value.
    private static void WriteArray<T>(BinaryWriter writer, IReadOnlyList<T> values) where T : unmanaged
    {
        writer.Write(values.Count);
        writer.Write(MemoryMarshal.AsBytes<T>(values as T[] ?? values.ToArray()));
    }

    private static T[] ReadArray<T>(BinaryReader reader) where T : unmanaged
    {
        var values = new T[ReadCount(reader, Marshal.SizeOf<T>())];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes<T>(values));
        return values;
    }

    // Checked against what is left in the file, so a damaged entry can't ask for a huge array.
    private static int ReadCount(BinaryReader reader, int bytesPerItem)
    {
        var count = reader.ReadInt32();
        return count >= 0 && (long)count * bytesPerItem <= reader.BaseStream.Length - reader.BaseStream.Position
            ? count
            : throw new InvalidDataException("The cached session is damaged.");
    }
}