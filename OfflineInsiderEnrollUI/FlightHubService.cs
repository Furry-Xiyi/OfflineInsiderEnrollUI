using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OfflineInsiderEnrollUI;

internal sealed record PublishedFlight(string Build, DateOnly PublishedOn);
internal sealed record FlightHubSnapshot(DateTimeOffset CheckedAt, Dictionary<string, PublishedFlight> Builds);

[JsonSerializable(typeof(FlightHubSnapshot))]
internal partial class FlightHubJsonContext : JsonSerializerContext;

internal static class FlightHubService
{
    internal const string Address = "https://learn.microsoft.com/en-us/windows-insider/flight-hub/";
    private const RegexOptions Html = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    internal static async Task<FlightHubSnapshot> FetchAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        // Revalidate rather than assuming an HTTP proxy's cached copy is still current.
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string html = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        return await Task.Run(() => Parse(html, DateTimeOffset.UtcNow), token).ConfigureAwait(false);
    }

    internal static FlightHubSnapshot Parse(string html, DateTimeOffset checkedAt)
    {
        var result = new Dictionary<string, PublishedFlight>(StringComparer.Ordinal);
        MatchCollection sections = Regex.Matches(html, @"<h2\b[^>]*>(.*?)</h2>", Html);
        for (int index = 0; index < sections.Count; index++)
        {
            Match heading = sections[index];
            string? baseline = Baseline(Plain(heading.Groups[1].Value));
            if (baseline is null) continue;

            int start = heading.Index + heading.Length;
            int end = index + 1 < sections.Count ? sections[index + 1].Index : html.Length;
            Match table = Regex.Match(html[start..end], @"<table\b[^>]*>(.*?)</table>", Html);
            Match head = Regex.Match(table.Groups[1].Value, @"<thead\b[^>]*>(.*?)</thead>", Html);
            Match body = Regex.Match(table.Groups[1].Value, @"<tbody\b[^>]*>(.*?)</tbody>", Html);
            MatchCollection columns = Regex.Matches(head.Groups[1].Value, @"<th\b[^>]*>(.*?)</th>", Html);
            if (columns.Count < 2 || !Plain(columns[0].Groups[1].Value).Equals("Build", StringComparison.OrdinalIgnoreCase))
                continue;

            var tracks = new InsiderChannel?[columns.Count];
            for (int column = 1; column < columns.Count; column++)
                tracks[column] = Channel(Plain(columns[column].Groups[1].Value));

            foreach (Match row in Regex.Matches(body.Groups[1].Value, @"<tr\b[^>]*>(.*?)</tr>", Html))
            {
                MatchCollection cells = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>", Html);
                if (cells.Count != tracks.Length) continue;
                string build = Plain(cells[0].Groups[1].Value).TrimEnd('*').Trim();
                if (!Version.TryParse(build, out var version) || version.Major is < 10000 or > 99999 || version.Build != -1)
                    continue;
                for (int column = 1; column < tracks.Length; column++)
                {
                    if (tracks[column] is not { } track || (baseline == "Future") != (track == InsiderChannel.Future))
                        continue;
                    string published = Plain(cells[column].Groups[1].Value);
                    if (!DateOnly.TryParseExact(published, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        continue;
                    string key = $"{baseline}.{track}";
                    if (!result.TryGetValue(key, out var previous) || date > previous.PublishedOn ||
                        date == previous.PublishedOn && version > Version.Parse(previous.Build))
                        result[key] = new(build, date);
                }
            }
        }

        // A login page or format change isn't a successful update. Keep the last verified data.
        if (!result.ContainsKey("Future.Future") ||
            !result.Keys.Any(key => key.EndsWith(".Experimental", StringComparison.Ordinal)) ||
            !result.Keys.Any(key => key.EndsWith(".Beta", StringComparison.Ordinal)))
            throw new InvalidDataException("The Flight Hub release tables were not present.");
        return new(checkedAt, result);
    }

    internal static PublishedFlight? ForDevice(FlightHubSnapshot snapshot, InsiderChannel channel, int build)
    {
        PublishedFlight? In(string baseline) => snapshot.Builds.GetValueOrDefault($"{baseline}.{channel}");
        if (channel == InsiderChannel.Future) return In("Future");
        if (build is >= 28000 and < 29000) return In("26H1");
        if (channel == InsiderChannel.ReleasePreview)
            return build switch
            {
                >= 26300 and < 28000 => In("26H2"),
                >= 26200 and < 26300 => In("25H2"),
                >= 26100 and < 26200 => In("24H2"),
                _ => null
            };
        // Current desktop Beta/Experimental releases ride on the mainstream enablement
        // branch. Use the dated publication, not an older lower-baseline table.
        var a = In("26H2");
        var b = In("25H2");
        return a is null ? b : b is not null && b.PublishedOn > a.PublishedOn ? b : a;
    }

    internal static FlightHubSnapshot? Restore(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 8192) return null;
        try { return JsonSerializer.Deserialize(value, FlightHubJsonContext.Default.FlightHubSnapshot); }
        catch (JsonException) { return null; }
    }

    internal static string Store(FlightHubSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, FlightHubJsonContext.Default.FlightHubSnapshot);

    private static string Plain(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")).Trim();

    private static string? Baseline(string heading)
    {
        if (!heading.StartsWith("Windows 11", StringComparison.OrdinalIgnoreCase)) return null;
        if (heading.Contains("Future Platforms", StringComparison.OrdinalIgnoreCase)) return "Future";
        foreach (string version in new[] { "26H2", "26H1", "25H2", "24H2" })
            if (heading.EndsWith(version, StringComparison.OrdinalIgnoreCase)) return version;
        return null;
    }

    private static InsiderChannel? Channel(string header) => header switch
    {
        "Experimental (Future Platforms)" => InsiderChannel.Future,
        "Experimental" or "Experimental (26H1)" => InsiderChannel.Experimental,
        "Beta" or "Beta (26H1)" => InsiderChannel.Beta,
        "RP" or "Release Preview" => InsiderChannel.ReleasePreview,
        _ => null
    };
}
