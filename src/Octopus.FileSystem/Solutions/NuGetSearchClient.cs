using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.FileSystem.Solutions;

public sealed class NuGetSearchClient : IDisposable
{
    public const string DefaultSearchEndpoint = "https://azuresearch-usnc.nuget.org/query";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public NuGetSearchClient()
    {
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Octopus/1.0");
        _ownsHttpClient = true;
    }

    public NuGetSearchClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _ownsHttpClient = false;
    }

    public async Task<IReadOnlyList<NuGetPackageSearchItem>> SearchAsync(
        string query,
        bool includePrerelease = false,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var clampedTake = Math.Clamp(take, 1, 100);
        var encodedQuery = Uri.EscapeDataString(query);
        var prereleaseParam = includePrerelease ? "true" : "false";
        var requestUri = $"{DefaultSearchEndpoint}?q={encodedQuery}&prerelease={prereleaseParam}&take={clampedTake}";

        using var response = await _httpClient
            .GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var payload = await JsonSerializer
            .DeserializeAsync(stream, NuGetSearchJsonContext.Default.NuGetSearchResponseDto, cancellationToken)
            .ConfigureAwait(false);

        if (payload?.Data is null || payload.Data.Count == 0)
        {
            return [];
        }

        var results = new List<NuGetPackageSearchItem>(payload.Data.Count);
        foreach (var item in payload.Data)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            var version = item.Version ?? string.Empty;
            var versions = ExtractVersions(item.Versions, version);

            results.Add(new NuGetPackageSearchItem(
                item.Id,
                version,
                item.Description,
                item.TotalDownloads,
                versions));
        }

        return results;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static IReadOnlyList<string> ExtractVersions(List<NuGetSearchVersionDto>? rawVersions, string fallbackVersion)
    {
        if (rawVersions is { Count: > 0 })
        {
            var versions = new List<string>(rawVersions.Count);
            foreach (var entry in rawVersions)
            {
                if (!string.IsNullOrWhiteSpace(entry.Version))
                {
                    versions.Add(entry.Version);
                }
            }

            if (versions.Count > 0)
            {
                return versions;
            }
        }

        return string.IsNullOrWhiteSpace(fallbackVersion) ? [] : [fallbackVersion];
    }
}

internal sealed class NuGetSearchResponseDto
{
    [JsonPropertyName("data")]
    public List<NuGetSearchPackageDto>? Data { get; set; }
}

internal sealed class NuGetSearchPackageDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("totalDownloads")]
    public long TotalDownloads { get; set; }

    [JsonPropertyName("versions")]
    public List<NuGetSearchVersionDto>? Versions { get; set; }
}

internal sealed class NuGetSearchVersionDto
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(NuGetSearchResponseDto))]
internal sealed partial class NuGetSearchJsonContext : JsonSerializerContext;
