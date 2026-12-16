using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pdf2zh.Launcher;

internal static class ManagedServer
{
    private const string Repository = "guaguastandup/zotero-pdf2zh";
    private const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const int MaxArchiveBytes = 64 * 1024 * 1024;

    private static readonly string LauncherDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static readonly string LegacyDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pdf2zh.Launcher");

    private static readonly HashSet<string> RootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "server.py", "update_server.py", "requirements.txt", "manage_packages.py", "update_packages.py",
        "index.html", "favicon.svg", "bo.mp3", "notice.json", "upgrade-files.json",
        "Start-Server.cmd", "Start-Server-Windows.cmd", "Start-Server.command", "Start-Server-macOS.command",
        "Start-Server.desktop", "Start-Server-Linux.desktop", "Update-Server.cmd", "Update-Server.command",
    };

    private static readonly string[] MigratedSettings =
    {
        "config/config.json", "config/config.toml", "config/venv.json",
        "config/server_prefs.json", "launcher-port.txt",
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(40),
        MaxResponseContentBufferSize = MaxArchiveBytes,
        DefaultRequestHeaders = { { "User-Agent", "Pdf2zh-Windows-Launcher" } },
    };

    internal static string DirectoryPath => Path.Combine(LauncherDirectory, "server");
    internal static Version? InstalledVersion => ReadVersion(Path.Combine(DirectoryPath, "server.py"));

    internal static FileStream AcquireLock()
    {
        try
        {
            return new FileStream(Path.Combine(LauncherDirectory, "server.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("另一个启动器正在使用或更新内置 Server。", ex);
        }
    }

    internal static void EnsureInstalled()
    {
        if (InstalledVersion is null ||
            !File.Exists(Path.Combine(DirectoryPath, "requirements.txt")) ||
            !File.Exists(Path.Combine(DirectoryPath, "utils", "config.py")) ||
            !File.Exists(Path.Combine(DirectoryPath, "config", "venv.json.example")))
            throw new InvalidOperationException("启动器旁缺少完整的 server 目录。请完整解压发布包。");

        var marker = Path.Combine(DirectoryPath, ".launcher-settings-imported");
        if (File.Exists(marker))
            return;

        using var lease = AcquireLock();
        if (!File.Exists(marker))
        {
            ImportPreviousSettings();
            using var imported = File.Create(marker);
        }
    }

    internal static async Task<string> UpdateAsync(Action<string> progress, Action<long, long>? downloadProgress = null)
    {
        using var lease = AcquireLock();
        var installed = InstalledVersion ?? throw new InvalidOperationException("内置 Server 尚未安装。");
        progress("正在检查 GitHub 正式发布版本…");
        using var release = JsonDocument.Parse(await Http.GetStringAsync(ReleaseApi).ConfigureAwait(false));
        var tag = release.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"^v?\d+\.\d+\.\d+$") || !Version.TryParse(tag.TrimStart('v'), out var latest))
            throw new InvalidDataException("无法识别上游正式版本号。");
        if (latest < installed)
            return $"内置 Server {installed} 已是较新版本，无需同步。";
        var repair = latest == installed;

        var asset = release.RootElement.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("name").GetString() == "server.zip");
        if (asset.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException($"上游版本 {latest} 未发布 server.zip。");
        var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;

        progress(repair ? $"正在下载 Server {installed} 的程序文件以校验并修复…" : $"正在下载 Server {latest}…");
        byte[] bytes;
        try
        {
            bytes = await DownloadBytesAsync(
                $"https://github.com/{Repository}/releases/download/{tag}/server.zip", downloadProgress).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            progress("发布附件下载失败，正在尝试同一版本的仓库备用包…");
            bytes = await DownloadBytesAsync(
                $"https://raw.githubusercontent.com/{Repository}/{tag}/server.zip", downloadProgress).ConfigureAwait(false);
        }

        if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true &&
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest[7..], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载的 Server 压缩包校验失败。");

        progress($"正在同步 Server {latest} 的程序文件…");
        using var archive = new MemoryStream(bytes, writable: false);
        ApplyArchive(archive, latest);
        return repair
            ? $"内置 Server {installed} 的程序文件已重新同步。"
            : $"内置 Server 已从 {installed} 更新到 {latest}。";
    }

    private static async Task<byte[]> DownloadBytesAsync(string url, Action<long, long>? downloadProgress)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1;
        if (total > MaxArchiveBytes)
            throw new InvalidDataException("Server 程序文件超过大小限制。");
        downloadProgress?.Invoke(0, total);
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int count;
        long lastPercent = -1;
        while ((count = await stream.ReadAsync(chunk).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxArchiveBytes)
                throw new InvalidDataException("Server 程序文件超过大小限制。");
            buffer.Write(chunk, 0, count);
            var received = buffer.Length;
            if (downloadProgress is null)
                continue;
            if (total > 0)
            {
                var percent = received * 100 / total;
                if (percent != lastPercent || received == total)
                {
                    downloadProgress(received, total);
                    lastPercent = percent;
                }
            }
            else
            {
                downloadProgress(received, total);
            }
        }
        downloadProgress?.Invoke(buffer.Length, total > 0 ? total : buffer.Length);
        return buffer.ToArray();
    }

    private static Version? ReadVersion(string path)
    {
        if (!File.Exists(path))
            return null;
        var match = Regex.Match(File.ReadAllText(path), @"(?m)^__version__\s*=\s*[""'](\d+\.\d+\.\d+)[""']");
        return Version.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    private static bool IsProgramFile(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." ||
                              part.EndsWith('.') || part.EndsWith(' ') ||
                              part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return false;
        if (parts.Length == 1)
            return RootFiles.Contains(relative) ||
                   relative.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
        if (parts[0] == "utils")
            return relative.EndsWith(".py", StringComparison.OrdinalIgnoreCase) && !parts.Contains("__pycache__");
        if (parts[0] == "warmup" && parts.Length == 2)
            return parts[1] is "install-with-conda.bat" or "install-with-conda.sh"
                or "install-with-uv.bat" or "install-with-uv.sh";
        return parts[0] == "config" && parts.Length == 2 &&
               relative.EndsWith(".example", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyArchive(Stream source, Version expected)
    {
        var staging = Path.Combine(LauncherDirectory, "server-stage-" + Guid.NewGuid().ToString("N"));
        var content = Path.Combine(staging, "content");
        var backups = Path.Combine(staging, "backup");
        var replaced = new List<(string Destination, string? Backup)>();
        var keepBackup = false;
        Directory.CreateDirectory(content);

        try
        {
            using (var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true))
            {
                var rootEntry = archive.Entries.FirstOrDefault(entry => entry.FullName == "server.py") ??
                    archive.Entries.FirstOrDefault(entry => entry.FullName == "server/server.py") ??
                    throw new InvalidDataException("Server 压缩包中缺少 server.py。");
                var prefix = rootEntry.FullName[..^"server.py".Length];
                long totalSize = 0;
                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    var relative = entry.FullName[prefix.Length..];
                    if (!IsProgramFile(relative))
                        continue;
                    totalSize += entry.Length;
                    if (totalSize > MaxArchiveBytes)
                        throw new InvalidDataException("Server 程序文件超过大小限制。");
                    var destination = Path.Combine(content, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination);
                }
            }

            var version = ReadVersion(Path.Combine(content, "server.py"));
            if (version is null || version != expected ||
                !File.Exists(Path.Combine(content, "requirements.txt")) ||
                !File.Exists(Path.Combine(content, "utils", "config.py")) ||
                !File.Exists(Path.Combine(content, "config", "venv.json.example")))
                throw new InvalidDataException("Server 压缩包版本不匹配或缺少必需文件。");

            var files = Directory.EnumerateFiles(content, "*", SearchOption.AllDirectories)
                .OrderBy(file => Path.GetFileName(file).Equals("server.py", StringComparison.OrdinalIgnoreCase));
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(content, file);
                var destination = Path.Combine(DirectoryPath, relative);
                EnsureOrdinaryPath(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    var backup = Path.Combine(backups, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Replace(file, destination, backup);
                    replaced.Add((destination, backup));
                }
                else
                {
                    File.Move(file, destination);
                    replaced.Add((destination, null));
                }
            }
        }
        catch (Exception updateError)
        {
            try
            {
                foreach (var (destination, backup) in Enumerable.Reverse(replaced))
                {
                    if (backup is null)
                        File.Delete(destination);
                    else
                        File.Move(backup, destination, overwrite: true);
                }
            }
            catch (Exception rollbackError)
            {
                keepBackup = true;
                throw new IOException($"无法恢复部分 Server 文件。备份保存在 {backups}。",
                    new AggregateException(updateError, rollbackError));
            }
            throw;
        }
        finally
        {
            if (!keepBackup)
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void ImportPreviousSettings()
    {
        var previous = Path.Combine(LegacyDataDirectory, "server");
        if (!File.Exists(Path.Combine(previous, "server.py")))
        {
            var settings = Path.Combine(LegacyDataDirectory, "server-directory.txt");
            if (!File.Exists(settings))
                return;
            previous = File.ReadAllText(settings).Trim();
            if (!Path.IsPathFullyQualified(previous) || !File.Exists(Path.Combine(previous, "server.py")))
                return;
        }

        foreach (var relative in MigratedSettings)
        {
            var original = Path.Combine(previous, relative);
            var destination = Path.Combine(DirectoryPath, relative);
            if (!File.Exists(original) || File.Exists(destination))
                continue;
            EnsureOrdinaryPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(original, destination);
        }
    }

    private static void EnsureOrdinaryPath(string destination)
    {
        for (var path = destination; path is not null && path != LauncherDirectory; path = Path.GetDirectoryName(path))
        {
            if ((File.Exists(path) || Directory.Exists(path)) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"更新目录包含重解析点，无法覆盖 {path}。");
        }
    }
}
