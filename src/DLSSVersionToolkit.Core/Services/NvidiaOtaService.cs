namespace DLSSVersionToolkit.Core.Services;

using System.Net.Http;
using System.Text.RegularExpressions;

/// <summary>
/// Which NVIDIA NGX channel a version came from.
///
/// NVIDIA's own Streamline OTA client (source/core/sl.ota/ota.cpp) treats this as a two-value
/// switch: registry `NGXCore\CDNServerType`, "0 - production / 1 - staging", selecting
/// `NVIDIA/NGX/models/` or `NVIDIA/NGX/Staging/models/`. This enum mirrors that.
/// </summary>
public enum OtaChannel
{
    /// <summary>What the driver serves a normal machine.</summary>
    Production,

    /// <summary>
    /// NVIDIA's staging root (`dev-models`). Runs ahead of production — real, published builds,
    /// but pre-release: the driver will not hand these to a game on its own.
    /// </summary>
    Staging,
}

/// <summary>
/// A component version as published by NVIDIA's NGX OTA channel.
/// </summary>
public class OtaComponentVersion
{
    /// <summary>Manifest section name, e.g. "dlss", "dlssg", "sl_sdk_0".</summary>
    public string Component { get; set; } = "";

    /// <summary>Dotted version, e.g. "310.7.128".</summary>
    public string Version { get; set; } = "";

    /// <summary>Which channel published this version.</summary>
    public OtaChannel Channel { get; set; } = OtaChannel.Production;

    /// <summary>True when this came from the staging channel and is therefore pre-release.</summary>
    public bool IsPreRelease => Channel == OtaChannel.Staging;
}

/// <summary>
/// Reads NVIDIA's NGX OTA version manifest — the channel the driver itself updates from.
///
/// WHY THIS EXISTS (v0.71). "LATEST AVAILABLE" was computed purely from GitHub releases
/// (NVIDIA/DLSS, NVIDIA-RTX/Streamline). Those publish the *SDK* — what a developer can build
/// against — and they lag what the driver actually loads: at the time this was written GitHub's
/// newest DLSS was 310.7.0 while the OTA production channel served 310.7.128, and Streamline was
/// 2.12.0 on GitHub versus 2.12.128 on OTA. So the app could show "UP TO DATE" against a number
/// that was not the newest thing NVIDIA ships.
///
/// PROVENANCE. This host is UNDOCUMENTED. It was found by inspecting NGX's own update path and
/// every claim here was verified by fetching it (2026-09-03): the manifest parses, the packed
/// version folders it implies resolve to real payloads, the published .sha256 sidecar matched a
/// downloaded 89 MB bundle byte-for-byte, and the DLL inside carried a PE FileVersion equal to
/// the manifest's version. NVIDIA can change or withdraw it without notice, so:
///   * every failure here is non-fatal and falls back to the GitHub feed;
///   * the UI labels which source a version came from rather than implying one authority;
///   * this class reads VERSION METADATA only. Payload downloading lives in
///     <see cref="OtaPayloadDownloader"/>, is opt-in, and verifies every byte before use.
/// </summary>
public class NvidiaOtaService
{
    /// <summary>
    /// Every production root NVIDIA has been observed serving, newest-known first (v0.76).
    ///
    /// WHY A LIST. NVIDIA moves this root without notice, and a single hardcoded GUID is a single
    /// point of silent failure. v0.72 pinned `3e933c08…` after verifying it served 310.7.128 while
    /// `d6e9b45e…` stopped at 310.6.0. By 2026-09-24 the reverse was true: `3e933c08…` returned
    /// 404 NoSuchKey for the manifest AND every payload, and `d6e9b45e…` served a live manifest
    /// with the same nested org/nvidia/team/ngx/models/ key layout. The app kept querying the
    /// dead root and swallowed the 404 into Debug, so "latest available" degraded to GitHub-only
    /// with nothing on screen saying so — which is exactly how a future NVIDIA release would go
    /// unnoticed.
    ///
    /// So production is RESOLVED, not assumed: every candidate is fetched, and when more than
    /// one answers the one publishing the newest DLSS wins (ties go to list order); the winner is
    /// exposed as <see cref="ResolvedRootFor"/>. When none answers, <see cref="GetLastError"/>
    /// says so and the UI shows it. OtaPayloadDownloader has no production caller yet and builds
    /// URLs from the preferred root (candidate 0, the live one); the first caller that downloads
    /// payloads must pass ResolvedRootFor so metadata and bytes come from the same root.
    /// </summary>
    public static readonly IReadOnlyList<string> ProductionChannelCandidates = new[]
    {
        "d6e9b45e-d4f6-4a84-a460-bf61decae3e8",
        "3e933c08-ea30-45ae-93d1-5114edf9c3b9",
    };

    /// <summary>
    /// The preferred production root — the first candidate. What an instance actually used is
    /// <see cref="ResolvedRootFor"/>; this constant is only the starting preference.
    /// </summary>
    public static string ProductionChannel => ProductionChannelCandidates[0];

    /// <summary>
    /// Staging channel root. Runs ahead of production (310.9.0 / 2.14.0 while production served
    /// 310.6.0) and is refreshed far more often.
    ///
    /// These are real published builds, not fabrications — but the driver does not hand them to a
    /// game on its own, so a staging version is a PRE-RELEASE. It is surfaced only when it is
    /// strictly newer than every other feed, always labelled, and installing from it is opt-in.
    /// </summary>
    public const string StagingChannel = "dev-models";

    /// <summary>Preferred root for a channel (before resolution).</summary>
    public static string RootFor(OtaChannel channel) =>
        channel == OtaChannel.Staging ? StagingChannel : ProductionChannel;

    /// <summary>Roots to try for a channel, in preference order.</summary>
    public static IReadOnlyList<string> CandidateRootsFor(OtaChannel channel) =>
        channel == OtaChannel.Staging ? new[] { StagingChannel } : ProductionChannelCandidates;

    private const string ManifestUrlTemplate =
        "https://ngx.download.nvidia.com/{0}/org/nvidia/team/ngx/models/config/versions/2/files/nvngx_server_config.txt";

    /// <summary>
    /// The generic application ids. NGX resolves an unregistered title to one of these, so their
    /// value is the version a normal game gets — as opposed to the per-title `app_<CMSID>` pins
    /// that fill most of the manifest.
    /// </summary>
    private static readonly string[] GenericAppKeys = { "app_E658700", "app_E658703" };

    private readonly HttpClient _http;

    public NvidiaOtaService(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    /// <summary>Cached manifest text per channel, so a scan does not re-fetch per component.</summary>
    private readonly Dictionary<OtaChannel, (string Text, DateTime At)> _cache = new();
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Why the last fetch for a channel produced nothing, or null when it succeeded.</summary>
    private readonly Dictionary<OtaChannel, string?> _lastError = new();

    /// <summary>Root that answered the last successful fetch, per channel.</summary>
    private readonly Dictionary<OtaChannel, string> _resolvedRoot = new();

    /// <summary>
    /// The root this instance last fetched a manifest from, or the preferred root before any
    /// fetch. Per instance, not static: a process-wide mutable root would let one caller's
    /// resolution silently redirect another's payload URLs.
    /// </summary>
    public string ResolvedRootFor(OtaChannel channel) =>
        _resolvedRoot.TryGetValue(channel, out var r) ? r : RootFor(channel);

    /// <summary>
    /// Why the most recent fetch for <paramref name="channel"/> produced no manifest, or null when
    /// it succeeded (or has not run). Exists so an unreachable or withdrawn endpoint is visible in
    /// the UI instead of silently reducing "latest available" to the GitHub feed.
    /// </summary>
    public string? GetLastError(OtaChannel channel) =>
        _lastError.TryGetValue(channel, out var e) ? e : null;

    /// <summary>
    /// Fetches and parses one channel's manifest. Returns an empty list on any failure — offline,
    /// DNS blocked, endpoint withdrawn, shape changed. The caller must treat empty as "no OTA
    /// opinion", never as "nothing is available".
    /// </summary>
    public async Task<IReadOnlyList<OtaComponentVersion>> GetVersionsAsync(
        OtaChannel channel = OtaChannel.Production, CancellationToken ct = default)
    {
        var text = await FetchManifestAsync(channel, ct);
        return string.IsNullOrEmpty(text)
            ? Array.Empty<OtaComponentVersion>()
            : Parse(text, channel);
    }

    /// <summary>Newest OTA version for a manifest section on one channel, or null when unavailable.</summary>
    public async Task<string?> GetComponentVersionAsync(
        string component, OtaChannel channel = OtaChannel.Production, CancellationToken ct = default)
    {
        var versions = await GetVersionsAsync(channel, ct);
        return versions.FirstOrDefault(v =>
            string.Equals(v.Component, component, StringComparison.OrdinalIgnoreCase))?.Version;
    }

    /// <summary>
    /// The newest version of a component across the channels the user has enabled, with the
    /// channel it came from.
    ///
    /// Staging only wins when it is STRICTLY newer — equal versions resolve to production, so a
    /// user never sees "pre-release" attached to a build that production also serves. When
    /// staging is not enabled this is exactly the production answer.
    /// </summary>
    public async Task<OtaComponentVersion?> GetNewestAsync(
        string component, bool includeStaging, CancellationToken ct = default)
    {
        OtaComponentVersion? best = null;

        foreach (var channel in includeStaging
                     ? new[] { OtaChannel.Production, OtaChannel.Staging }
                     : new[] { OtaChannel.Production })
        {
            var version = await GetComponentVersionAsync(component, channel, ct);
            if (string.IsNullOrEmpty(version))
                continue;

            // Strictly-greater keeps production authoritative on ties.
            if (best == null || CompareVersions(version, best.Version) > 0)
                best = new OtaComponentVersion
                {
                    Component = component,
                    Version = version,
                    Channel = channel,
                };
        }

        return best;
    }

    private async Task<string?> FetchManifestAsync(OtaChannel channel, CancellationToken ct)
    {
        if (_cache.TryGetValue(channel, out var hit) && DateTime.UtcNow - hit.At < CacheLifetime)
            return hit.Text;

        string? bestText = null;
        string? bestRoot = null;
        string? bestDlss = null;
        var failures = new List<string>();

        // Wait for both production hosts together, but resolve ties in published order.
        var roots = CandidateRootsFor(channel);
        var replies = await Task.WhenAll(roots.Select(root => FetchFromRootAsync(root, ct)));
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            var (text, error) = replies[i];
            if (text == null)
            {
                failures.Add($"{root}: {error}");
                continue;
            }

            // Newest published DLSS decides between two live roots. A root that answers but
            // carries no generic dlss entry still beats having nothing.
            var entries = Parse(text, channel);
            if (entries.Count == 0)
            {
                failures.Add($"{root}: no version entries in manifest");
                continue;
            }
            var dlss = entries.FirstOrDefault(v =>
                string.Equals(v.Component, "dlss", StringComparison.OrdinalIgnoreCase))?.Version;
            if (bestText == null || CompareVersions(dlss, bestDlss) > 0)
            {
                bestText = text;
                bestRoot = root;
                bestDlss = dlss;
            }
        }

        if (bestText == null)
        {
            _lastError[channel] = failures.Count > 0
                ? $"NVIDIA {channel} update channel unreachable ({string.Join("; ", failures)})"
                : $"NVIDIA {channel} update channel unreachable";
            System.Diagnostics.Debug.WriteLine($"NvidiaOtaService: {_lastError[channel]}");
            return null;
        }

        _resolvedRoot[channel] = bestRoot!;
        _lastError[channel] = null;
        _cache[channel] = (bestText, DateTime.UtcNow);
        return bestText;
    }

    /// <summary>
    /// One GET against one root. Returns the manifest text, or null plus a short reason. Offline is
    /// the common failure and is reported as a reason, never thrown.
    /// </summary>
    private async Task<(string? Text, string? Error)> FetchFromRootAsync(string root, CancellationToken ct)
    {
        try
        {
            var url = string.Format(ManifestUrlTemplate, root);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // The manifest is served no-cache precisely because it is meant to be re-read.
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return (null, $"HTTP {(int)response.StatusCode}");

            var text = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? (null, "empty manifest") : (text, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex is TaskCanceledException ? "timed out" : ex.Message);
        }
    }


    /// <summary>
    /// Parses the INI-style manifest: one [section] per component, one app_&lt;CMSID&gt; = version
    /// line per registered application id. Only the generic app ids are reported — the per-title
    /// pins describe what one specific game gets, which is not "the latest available version".
    /// </summary>
    public static IReadOnlyList<OtaComponentVersion> Parse(
        string manifestText, OtaChannel channel = OtaChannel.Production)
    {
        var results = new List<OtaComponentVersion>();
        if (string.IsNullOrWhiteSpace(manifestText))
            return results;

        string? section = null;
        foreach (var raw in manifestText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            if (section == null)
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            // Strip a trailing inline comment, which the manifest does use.
            var semi = value.IndexOf(';');
            if (semi >= 0)
                value = value[..semi].Trim();

            if (!GenericAppKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                continue;

            if (!DllVersionReader.IsValidVersion(value))
                continue;

            // A section can list both generic ids; keep the newest so the two never disagree.
            var existing = results.FirstOrDefault(r =>
                string.Equals(r.Component, section, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                results.Add(new OtaComponentVersion
                {
                    Component = section,
                    Version = value,
                    Channel = channel,
                });
            else if (CompareVersions(value, existing.Version) > 0)
                existing.Version = value;
        }

        return results;
    }

    /// <summary>
    /// 4-part numeric comparison. Deliberately numeric, not lexical: "310.129.0" is NEWER than
    /// "310.9.0" but sorts BEFORE it as a string, and OTA build numbers reach three digits
    /// (310.7.128), so string ordering here would report upgrades as downgrades.
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        static int[] Parts(string? v) =>
            (v ?? "").Split('.')
                .Select(p => int.TryParse(Regex.Replace(p, "[^0-9]", ""), out var n) ? n : 0)
                .Concat(Enumerable.Repeat(0, 4))
                .Take(4)
                .ToArray();

        var pa = Parts(a);
        var pb = Parts(b);
        for (var i = 0; i < 4; i++)
        {
            if (pa[i] != pb[i])
                return pa[i].CompareTo(pb[i]);
        }
        return 0;
    }
}
