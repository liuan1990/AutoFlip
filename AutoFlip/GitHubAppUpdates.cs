using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AutoFlip;

internal static class GitHubAppUpdates
{
    private const string Repository = "liuan1990/AutoFlip";
    private static readonly HttpClient Client = new();

    internal sealed record Release(Version Version, Uri DownloadUri, long Size, string? Sha256);

    internal static async Task<Release?> CheckAsync(Version installedVersion, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("AutoFlip");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
        return ReadRelease(document.RootElement, installedVersion);
    }

    internal static Release? ReadRelease(JsonElement release, Version installedVersion)
    {
        var tag = release.GetProperty("tag_name").GetString();
        if (string.IsNullOrEmpty(tag) ||
            !Version.TryParse(tag.TrimStart('v', 'V'), out var version) ||
            version <= installedVersion ||
            release.GetProperty("draft").GetBoolean() ||
            release.GetProperty("prerelease").GetBoolean())
        {
            return null;
        }

        var apkName = $"AutoFlip-v{version}.apk";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != apkName ||
                asset.GetProperty("state").GetString() != "uploaded" ||
                !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0)
            {
                continue;
            }

            var url = new Uri($"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{apkName}");
            if (asset.GetProperty("browser_download_url").GetString() != url.AbsoluteUri)
                continue;

            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (digest is null)
                return new Release(version, url, size, null);

            const string prefix = "sha256:";
            if (digest.StartsWith(prefix, StringComparison.Ordinal) &&
                digest.Length == prefix.Length + 64 &&
                digest[prefix.Length..].All(Uri.IsHexDigit))
            {
                return new Release(version, url, size, digest[prefix.Length..]);
            }
        }

        return null;
    }

    internal static async Task DownloadAsync(Release release, string destination, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        using var response = await Client.GetAsync(release.DownloadUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();

        var partial = destination + ".part";
        try
        {
            await using (var download = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var file = File.Create(partial))
            {
                await download.CopyToAsync(file, timeout.Token);
                if (file.Length != release.Size)
                    throw new InvalidDataException("APK size does not match the release asset.");

                if (release.Sha256 is { } sha256)
                {
                    file.Position = 0;
                    var hash = await SHA256.HashDataAsync(file, timeout.Token);
                    if (!Convert.ToHexString(hash).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("APK checksum does not match the release asset.");
                }
            }

            timeout.Token.ThrowIfCancellationRequested();
            File.Move(partial, destination, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }
}
