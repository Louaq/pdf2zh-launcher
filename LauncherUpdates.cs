using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pdf2zh.Launcher;

internal static class LauncherUpdates
{
    private const string Repository = LauncherConfig.LauncherRepository;
    internal static readonly Uri ReleasesPage = LauncherConfig.ReleasesPage;

    internal sealed record Candidate(SemanticVersion Version, string Name, Uri Url, long Size, string Sha256);
    internal sealed record LatestRelease(SemanticVersion Version, string Tag, Uri Page, Candidate? Installer);
    internal sealed record Downloaded(Candidate Release, string Path);

    internal static SemanticVersion? InstalledVersion() => ReadVersionMarker("launcher-installed-version.txt");
    internal static SemanticVersion? PortableVersion() => ReadVersionMarker("launcher-version.txt");

    private static SemanticVersion? ReadVersionMarker(string file)
    {
        var marker = Path.Combine(AppContext.BaseDirectory, file);
        return File.Exists(marker) && SemanticVersion.TryParse(File.ReadAllText(marker).Trim(), out var version)
            ? version
            : null;
    }

    internal static async Task<LatestRelease> FindLatestAsync(CancellationToken cancellation)
    {
        using var release = JsonDocument.Parse(await LauncherHttp.Metadata.GetStringAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", cancellation).ConfigureAwait(false));
        var root = release.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement) && tagElement.ValueKind == JsonValueKind.String
            ? tagElement.GetString() ?? "" : "";
        if (!SemanticVersion.TryParse(tag, out var latest) || latest.Prerelease is not null)
            throw new InvalidDataException("GitHub 返回的正式版本号无效。");

        var page = new Uri($"https://github.com/{Repository}/releases/tag/{tag}");
        var name = $"Pdf2zh-Launcher-{tag}-win-x64-setup.exe";
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return new LatestRelease(latest, tag, page, null);
        foreach (var item in assets.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var nameElement) || nameElement.GetString() != name)
                continue;

            var size = item.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var value) ? value : 0;
            var digest = item.TryGetProperty("digest", out var field) && field.ValueKind == JsonValueKind.String
                ? field.GetString() : null;
            if (size <= 0 || size >= LauncherConfig.MaxInstallerBytes || digest is null ||
                !Regex.IsMatch(digest, @"^sha256:[0-9a-fA-F]{64}$"))
                throw new InvalidDataException($"版本 {latest} 的安装程序缺少有效的 SHA-256 校验值。");

            return new LatestRelease(latest, tag, page, new Candidate(latest, name, new Uri(
                $"https://github.com/{Repository}/releases/download/{tag}/{name}"), size, digest[7..]));
        }

        return new LatestRelease(latest, tag, page, null);
    }

    internal static async Task<Downloaded> DownloadAsync(
        Candidate release, CancellationToken cancellation, Action<long, long>? progress = null)
    {
        Directory.CreateDirectory(LauncherConfig.UpdatesDirectory);
        var destination = Path.Combine(LauncherConfig.UpdatesDirectory, release.Name);
        if (File.Exists(destination) && new FileInfo(destination).Length == release.Size)
        {
            await using var cached = File.OpenRead(destination);
            if (await HasExpectedHashAsync(cached, release.Sha256, cancellation).ConfigureAwait(false))
                return new Downloaded(release, destination);
        }

        var temporary = Path.Combine(LauncherConfig.UpdatesDirectory, Guid.NewGuid().ToString("N") + ".partial");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(LauncherConfig.InstallerDownloadTimeout);
        try
        {
            using var response = await LauncherHttp.Download.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long declared && declared != release.Size)
                throw new InvalidDataException("安装程序的大小与发布记录不符。");
            var total = release.Size;
            progress?.Invoke(0, total);

            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                             FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            {
                var buffer = new byte[128 * 1024];
                int count;
                long received = 0;
                long lastPercent = -1;
                while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if (received + count > release.Size)
                        throw new InvalidDataException("安装程序超过发布记录中的大小。");
                    await file.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    received += count;
                    if (progress is not null)
                    {
                        var percent = received * 100 / total;
                        if (percent != lastPercent || received == total)
                        {
                            progress(received, total);
                            lastPercent = percent;
                        }
                    }
                }

                file.Position = 0;
                if (received != release.Size ||
                    !await HasExpectedHashAsync(file, release.Sha256, timeout.Token).ConfigureAwait(false))
                    throw new InvalidDataException("安装程序的 SHA-256 校验失败。");
            }

            File.Move(temporary, destination, overwrite: true);
            return new Downloaded(release, destination);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void ScheduleInstall(Downloaded installer)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Install-LauncherUpdate.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException("安装版缺少自动更新脚本。", script);

        using var current = Process.GetCurrentProcess();
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var option in new[]
        {
            "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-Installer", installer.Path, "-Sha256", installer.Release.Sha256,
            "-LauncherProcessId", current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-LauncherStarted", current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-Launcher", Path.Combine(AppContext.BaseDirectory, "Pdf2zh.Launcher.exe"),
        })
            start.ArgumentList.Add(option);
        using var updater = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装程序。");
    }

    private static async Task<bool> HasExpectedHashAsync(Stream stream, string expected, CancellationToken cancellation)
    {
        var hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }
}
