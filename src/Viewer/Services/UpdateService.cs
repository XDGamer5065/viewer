using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Viewer.Models;

namespace Viewer.Services;

public sealed class UpdateService
{
    private const string Repository = "XDGamer5065/viewer";
    private const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string ArchiveName = "Viewer-win-x64-portable.zip";
    private const string HashName = ArchiveName + ".sha256";
    private const long MaximumArchiveBytes = 500L * 1024 * 1024;

    public static Version CurrentVersion { get; } =
        typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 1, 0, 0);

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Viewer-Updater/0.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<UpdateRelease?> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(ReleaseApi, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, cancellationToken: cancellationToken);
        if (release is null || release.Draft || release.Prerelease || string.IsNullOrWhiteSpace(release.TagName))
            return null;

        var versionText = release.TagName.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var version) || version <= CurrentVersion)
            return null;

        var archive = release.Assets.FirstOrDefault(a => a.Name == ArchiveName);
        var hash = release.Assets.FirstOrDefault(a => a.Name == HashName);
        if (archive is null || hash is null || string.IsNullOrWhiteSpace(archive.BrowserDownloadUrl) ||
            string.IsNullOrWhiteSpace(hash.BrowserDownloadUrl))
            throw new InvalidDataException("The latest GitHub Release is missing its portable ZIP or SHA-256 checksum.");

        return new UpdateRelease(version, release.TagName, archive.BrowserDownloadUrl, hash.BrowserDownloadUrl);
    }

    public async Task DownloadAndLaunchUpdaterAsync(UpdateRelease update, int processId)
    {
        var installDirectory = AppContext.BaseDirectory;
        var updaterPath = Path.Combine(installDirectory, "Viewer.Updater.exe");
        if (!File.Exists(updaterPath))
            throw new FileNotFoundException("Viewer.Updater.exe is missing. This update requires the portable release package.", updaterPath);

        var stagingRoot = Path.Combine(Path.GetTempPath(), "ViewerUpdate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        var archivePath = Path.Combine(stagingRoot, ArchiveName);
        var checksumPath = Path.Combine(stagingRoot, HashName);
        var extractionPath = Path.Combine(stagingRoot, "extracted");
        Directory.CreateDirectory(extractionPath);

        try
        {
            await DownloadLimitedAsync(update.ArchiveUrl, archivePath, MaximumArchiveBytes, CancellationToken.None);
            await DownloadLimitedAsync(update.ChecksumUrl, checksumPath, 4096, CancellationToken.None);

            var checksumText = await File.ReadAllTextAsync(checksumPath);
            var expectedHash = checksumText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (expectedHash is null || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                throw new InvalidDataException("The release checksum file is malformed.");

            await using (var archiveStream = File.OpenRead(archivePath))
            {
                var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(archiveStream));
                if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expectedHash), Convert.FromHexString(actualHash)))
                    throw new InvalidDataException("The downloaded update failed its SHA-256 integrity check.");
            }

            using (var archive = ZipFile.OpenRead(archivePath))
            {
                long expandedBytes = 0;
                foreach (var entry in archive.Entries)
                {
                    expandedBytes = checked(expandedBytes + entry.Length);
                    if (expandedBytes > 1024L * 1024 * 1024)
                        throw new InvalidDataException("The expanded update exceeds the allowed size.");

                    var destination = Path.GetFullPath(Path.Combine(extractionPath, entry.FullName));
                    var extractionRoot = Path.GetFullPath(extractionPath) + Path.DirectorySeparatorChar;
                    if (!destination.StartsWith(extractionRoot, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(destination, Path.GetFullPath(extractionPath), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The update archive contains an invalid file path.");
                }
            }

            ZipFile.ExtractToDirectory(archivePath, extractionPath, overwriteFiles: false);
            var stagedViewer = Path.Combine(extractionPath, "Viewer.exe");
            if (!File.Exists(stagedViewer))
                throw new InvalidDataException("The update archive does not contain Viewer.exe.");

            var stagedUpdater = Path.Combine(extractionPath, "Viewer.Updater.exe");
            if (!File.Exists(stagedUpdater))
                throw new InvalidDataException("The update archive does not contain Viewer.Updater.exe.");

            var stagedPath = Path.Combine(installDirectory, "Viewer.update.exe");
            File.Copy(stagedViewer, stagedPath, overwrite: true);

            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = updaterPath,
                UseShellExecute = false,
                WorkingDirectory = installDirectory
            };
            start.ArgumentList.Add("--apply");
            start.ArgumentList.Add(processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add(stagedPath);
            start.ArgumentList.Add(Path.Combine(installDirectory, "Viewer.exe"));
            start.ArgumentList.Add(installDirectory);

            var process = System.Diagnostics.Process.Start(start);
            if (process is null)
                throw new InvalidOperationException("Could not start the portable updater.");
        }
        catch
        {
            try { Directory.Delete(stagingRoot, recursive: true); } catch { }
            throw;
        }
    }

    private static async Task DownloadLimitedAsync(string url, string destination, long maximumBytes, CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length > maximumBytes)
            throw new InvalidDataException("The update download is larger than the allowed size.");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > maximumBytes) throw new InvalidDataException("The update download exceeded the allowed size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
    }
}

public sealed record UpdateRelease(Version Version, string Tag, string ArchiveUrl, string ChecksumUrl);
