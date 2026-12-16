using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pdf2zh.Launcher;

internal static class LauncherUpdates
{
    private const string Repository = "Louaq/pdf2zh-launcher";
    internal static readonly Uri ReleasesPage = new($"https://github.com/{Repository}/releases");
    private const long MaxInstallerBytes = 2L * 1024 * 1024 * 1024;

    private static readonly string DownloadDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Pdf2zh.Launcher", "updates");

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(40),
        DefaultRequestHeaders = { { "User-Agent", "Pdf2zh-Windows-Launcher" } },
    };

    internal sealed record Candidate(Version Version, string Name, Uri Url, long Size, string Sha256);
    internal sealed record LatestRelease(Version Version, Uri Page, Candidate? Installer);
    internal sealed record Downloaded(Candidate Release, string Path);

    internal static Version? InstalledVersion() => ReadVersionMarker("launcher-installed-version.txt");

    internal static Version? PortableVersion() => ReadVersionMarker("launcher-version.txt");

    private static Version? ReadVersionMarker(string file)
    {
        var marker = Path.Combine(AppContext.BaseDirectory, file);
        return File.Exists(marker) && Version.TryParse(File.ReadAllText(marker).Trim(), out var version)
            ? version
            : null;
    }

    internal static async Task<LatestRelease> FindLatestAsync(CancellationToken cancellation)
    {
        using var release = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", cancellation).ConfigureAwait(false));
        var root = release.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"^v\d+\.\d+\.\d+$") ||
            !Version.TryParse(tag[1..], out var latest))
            throw new InvalidDataException("GitHub 返回的正式版本号无效。");

        var page = new Uri($"https://github.com/{Repository}/releases/tag/{tag}");
        var name = $"Pdf2zh-Launcher-{tag}-win-x64-setup.exe";
        foreach (var item in root.GetProperty("assets").EnumerateArray())
        {
            if (item.GetProperty("name").GetString() != name)
                continue;

            var size = item.GetProperty("size").GetInt64();
            var digest = item.TryGetProperty("digest", out var field) ? field.GetString() : null;
            if (size <= 0 || size >= MaxInstallerBytes || digest is null ||
                !Regex.IsMatch(digest, @"^sha256:[0-9a-fA-F]{64}$"))
                throw new InvalidDataException($"版本 {latest} 的安装程序缺少有效的 SHA-256 校验值。");

            return new LatestRelease(latest, page, new Candidate(latest, name, new Uri(
                $"https://github.com/{Repository}/releases/download/{tag}/{name}"), size, digest[7..]));
        }

        return new LatestRelease(latest, page, null);
    }

    internal static async Task<Downloaded> DownloadAsync(
        Candidate release, CancellationToken cancellation, Action<long, long>? progress = null)
    {
        Directory.CreateDirectory(DownloadDirectory);
        var destination = Path.Combine(DownloadDirectory, release.Name);
        if (File.Exists(destination) && new FileInfo(destination).Length == release.Size)
        {
            await using var cached = File.OpenRead(destination);
            if (await HasExpectedHashAsync(cached, release.Sha256, cancellation).ConfigureAwait(false))
                return new Downloaded(release, destination);
        }

        var temporary = Path.Combine(DownloadDirectory, Guid.NewGuid().ToString("N") + ".partial");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            using var response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead,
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
                    if (file.Length + count > release.Size)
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
                if (file.Length != release.Size ||
                    !await HasExpectedHashAsync(file, release.Sha256, timeout.Token).ConfigureAwait(false))
                    throw new InvalidDataException("安装程序的 SHA-256 校验失败。");
            }

            File.Move(temporary, destination, overwrite: true);
            return new Downloaded(release, destination);
        }
        finally
        {
            File.Delete(temporary);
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
