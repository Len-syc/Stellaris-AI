using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StellarisAIBridge.App.Services;

public interface IUpdateService
{
    Version CurrentVersion { get; }
    Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken = default);
    Task<string> DownloadInstallerAsync(
        UpdateInfo update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
    void CleanupStaleDownloads();
}

public sealed class UpdateService : IUpdateService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/Len-syc/Stellaris-AI/releases/latest";
    private const string InstallerPrefix = "Stellaris-AI-Bridge-Setup-v";
    private const string ChecksumsFileName = "SHA256SUMS.txt";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly string UpdateDirectory = Path.Combine(Path.GetTempPath(), "StellarisAIBridge", "updates");

    public Version CurrentVersion { get; } = NormalizeVersion(typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0));

    public async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await HttpClient.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var release = await response.Content.ReadFromJsonAsync<GithubRelease>(JsonOptions, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("GitHub returned an empty release response.");

            if (release.Draft || release.Prerelease) return UpdateCheckResult.Success(null);
            if (!TryParseStableVersion(release.TagName, out var latestVersion))
            {
                return UpdateCheckResult.Failure($"GitHub Release 版本号无效：{release.TagName}");
            }

            if (latestVersion.CompareTo(CurrentVersion) <= 0) return UpdateCheckResult.Success(null);

            var assets = release.Assets ?? [];
            var expectedInstallerName = $"{InstallerPrefix}{latestVersion}.exe";
            var installer = assets.FirstOrDefault(asset => string.Equals(asset.Name, expectedInstallerName, StringComparison.OrdinalIgnoreCase));
            var checksums = assets.FirstOrDefault(asset => string.Equals(asset.Name, ChecksumsFileName, StringComparison.OrdinalIgnoreCase));
            if (installer is null || checksums is null)
            {
                return UpdateCheckResult.Failure($"版本 {latestVersion} 缺少完整安装包或 SHA-256 校验文件。");
            }

            var checksumText = await HttpClient.GetStringAsync(checksums.BrowserDownloadUrl, cancellationToken).ConfigureAwait(false);
            var expectedSha256 = FindExpectedSha256(checksumText, installer.Name);
            if (expectedSha256 is null)
            {
                return UpdateCheckResult.Failure($"校验文件中没有找到 {installer.Name} 的 SHA-256。");
            }

            return UpdateCheckResult.Success(new UpdateInfo(
                CurrentVersion,
                latestVersion,
                release.TagName,
                string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
                release.Body?.Trim() ?? string.Empty,
                release.PublishedAt,
                release.HtmlUrl,
                new UpdateAsset(installer.Name, installer.BrowserDownloadUrl, installer.Size),
                expectedSha256));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UpdateCheckResult.Failure("检查更新超时，请稍后重试。");
        }
        catch (HttpRequestException exception)
        {
            return UpdateCheckResult.Failure($"无法连接 GitHub：{exception.Message}");
        }
        catch (JsonException exception)
        {
            return UpdateCheckResult.Failure($"GitHub 返回的数据无法识别：{exception.Message}");
        }
        catch (Exception exception)
        {
            return UpdateCheckResult.Failure($"检查更新失败：{exception.Message}");
        }
    }

    public async Task<string> DownloadInstallerAsync(
        UpdateInfo update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(UpdateDirectory);
        CleanupStaleDownloads();

        var fileName = Path.GetFileName(update.Installer.Name);
        if (!string.Equals(fileName, update.Installer.Name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("更新安装包文件名无效。");
        }

        var installerPath = Path.Combine(UpdateDirectory, $"stellaris-ai-bridge-update-{Guid.NewGuid():N}-{fileName}");
        try
        {
            using var response = await HttpClient.GetAsync(
                update.Installer.BrowserDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var destination = new FileStream(
                installerPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer = new byte[128 * 1024];
            long downloadedBytes = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                downloadedBytes += read;
                progress?.Report(new UpdateDownloadProgress(downloadedBytes, totalBytes, "正在下载更新安装包…"));
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            progress?.Report(new UpdateDownloadProgress(downloadedBytes, totalBytes, "正在校验安装包…"));

            await using var checksumStream = File.OpenRead(installerPath);
            var actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(checksumStream, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actualSha256, update.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("安装包 SHA-256 校验失败，文件可能已损坏。");
            }

            progress?.Report(new UpdateDownloadProgress(downloadedBytes, totalBytes, "校验完成，准备安装…"));
            return installerPath;
        }
        catch
        {
            TryDelete(installerPath);
            throw;
        }
    }

    public void CleanupStaleDownloads()
    {
        if (!Directory.Exists(UpdateDirectory)) return;

        foreach (var path in Directory.EnumerateFiles(UpdateDirectory, "stellaris-ai-bridge-update-*.exe"))
        {
            TryDelete(path);
        }
    }

    internal static bool TryParseStableVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var normalized = raw.Trim();
        if (normalized.StartsWith('v') || normalized.StartsWith('V')) normalized = normalized[1..];
        var parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts.Any(part => !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return false;

        version = new Version(
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture),
            int.Parse(parts[2], CultureInfo.InvariantCulture));
        return true;
    }

    private static Version NormalizeVersion(Version version) => new(version.Major, version.Minor, version.Build < 0 ? 0 : version.Build);

    private static string? FindExpectedSha256(string text, string assetName)
    {
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOfAny([' ', '\t']);
            if (separator <= 0) continue;

            var hash = line[..separator].Trim().TrimStart('\uFEFF');
            var fileName = line[separator..].Trim().TrimStart('*');
            if (hash.Length == 64
                && hash.All(Uri.IsHexDigit)
                && string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToUpperInvariant();
            }
        }

        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StellarisAIBridge", typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // A previous installer may still be using the file; clean it up on the next launch.
        }
    }

    private sealed record GithubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] GithubReleaseAsset[]? Assets);

    private sealed record GithubReleaseAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
        [property: JsonPropertyName("size")] long Size);
}

public sealed record UpdateCheckResult(UpdateInfo? Update, string? ErrorMessage)
{
    public bool Succeeded => ErrorMessage is null;

    public static UpdateCheckResult Success(UpdateInfo? update) => new(update, null);

    public static UpdateCheckResult Failure(string errorMessage) => new(null, errorMessage);
}

public sealed record UpdateInfo(
    Version CurrentVersion,
    Version LatestVersion,
    string ReleaseTag,
    string ReleaseName,
    string ReleaseNotes,
    DateTimeOffset? PublishedAt,
    string ReleasePageUrl,
    UpdateAsset Installer,
    string ExpectedSha256);

public sealed record UpdateAsset(string Name, string BrowserDownloadUrl, long SizeBytes);

public sealed record UpdateDownloadProgress(long DownloadedBytes, long? TotalBytes, string Status)
{
    public double? Percentage => TotalBytes is > 0 ? DownloadedBytes * 100d / TotalBytes.Value : null;
}
