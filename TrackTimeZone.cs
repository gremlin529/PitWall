namespace TrackTelemetryViewer;

/// <summary>Resolves common North American track locations to a civil time zone.</summary>
internal static class TrackTimeZone
{
    public static DateTime ToLocalTime(DateTimeOffset utc, double latitude, double longitude, TimeSpan fallbackOffset, string? venue = null)
    {
        var zoneId = venue?.Contains("Waterford", StringComparison.OrdinalIgnoreCase) == true
            ? "Eastern Standard Time"
            : ResolveNorthAmericanZone(latitude, longitude);
        if (zoneId is not null)
        {
            try
            {
                return TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.FindSystemTimeZoneById(zoneId)).DateTime;
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return utc.ToOffset(fallbackOffset).DateTime;
    }

    private static string? ResolveNorthAmericanZone(double lat, double lon)
    {
        // Track venues clustered around the US/Canadian land borders. Boundaries are
        // intentionally conservative; outside these regions the source offset is safer.
        if (lat is < 24 or > 60 || lon is < -130 or > -60) return null;
        if (lon > -82.5 && lat is >= 41.5 and <= 48.5) return "Eastern Standard Time"; // Great Lakes, incl. Waterford Hills
        if (lon > -82.5 && lat < 41.5) return "Eastern Standard Time";
        if (lon > -90.5) return "Eastern Standard Time";
        if (lon > -101.5) return "Central Standard Time";
        if (lon > -114.5) return "Mountain Standard Time";
        return "Pacific Standard Time";
    }
}
