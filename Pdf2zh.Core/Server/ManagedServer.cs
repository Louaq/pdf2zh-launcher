using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pdf2zh.Core;

internal static class ManagedServer
{
    private const string Repository = LauncherConfig.ServerRepository;
    private const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private static readonly string LauncherDirectory = LauncherConfig.LauncherDirectory;
    private static readonly string LegacyDataDirectory = LauncherConfig.LegacyDataDirectory;

    private static readonly string[] MigratedSettings =
    {
        "config/config.json", "config/config.toml", "config/venv.json",
        "config/server_prefs.json", "launcher-port.txt",
    };

    private static readonly HttpClient Http = LauncherHttp.Metadata;

    internal static string DirectoryPath => LauncherConfig.ServerDirectory;
    internal static SemanticVersion? InstalledVersion => ReadVersion(Path.Combine(DirectoryPath, "server.py"));

    internal static FileStream AcquireLock()
    {
        try
        {
            Directory.CreateDirectory(LauncherDirectory);
            return new FileStream(LauncherConfig.ServerLockPath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("另一个启动器正在使用或更新内置 Server，或启动器目录不可写。", ex);
        }
    }

    internal static void EnsureInstalled()
    {
        using var lease = AcquireLock();
        RecoverPendingUpdate();
        if (InstalledVersion is null ||
            !File.Exists(Path.Combine(DirectoryPath, "requirements.txt")) ||
            !File.Exists(Path.Combine(DirectoryPath, "utils", "config.py")) ||
            !File.Exists(Path.Combine(DirectoryPath, "config", "venv.json.example")))
            throw new InvalidOperationException("启动器旁缺少完整的 server 目录。请完整解压发布包。");

        var marker = Path.Combine(DirectoryPath, ".launcher-settings-imported");
        if (File.Exists(marker))
            return;
        ImportPreviousSettings();
        using var imported = File.Create(marker);
    }

    internal static async Task<UiMessage> UpdateAsync(Action<UiMessage> progress, Action<long, long>? downloadProgress = null)
    {
        using (AcquireLock())
            RecoverPendingUpdate();
        var installed = InstalledVersion ?? throw new InvalidOperationException("内置 Server 尚未安装。");
        if (await ServerDiscovery.DiscoverAsync(DirectoryPath, CancellationToken.None).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("请先停止正在运行的 PDF2zh Server，再同步更新。");
        progress("正在检查 GitHub 正式发布版本…");
        string json;
        using (var response = await Http.GetAsync(new Uri(ReleaseApi), HttpCompletionOption.ResponseContentRead).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        using var release = JsonDocument.Parse(json);
        var root = release.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement) && tagElement.ValueKind == JsonValueKind.String
            ? tagElement.GetString() ?? "" : "";
        if (!SemanticVersion.TryParse(tag, out var latest) || latest.Prerelease is not null)
            throw new InvalidDataException("无法识别上游正式版本号。");
        if (latest.CompareTo(installed) <= 0)
            return new UiMessage("内置 Server {0} 已是最新版本，无需更新。", installed.ToString());

        JsonElement asset = default;
        var found = false;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assets.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("name", out var nameElement) && nameElement.GetString() == "server.zip")
                {
                    asset = item;
                    found = true;
                    break;
                }
            }
        }
        if (!found)
            throw new InvalidDataException($"上游版本 {latest} 未发布 server.zip。");
        var digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (digest is null || !Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"上游版本 {latest} 的 server.zip 缺少有效的 SHA-256 摘要，已拒绝未经校验的更新。");

        progress(new UiMessage("正在下载 Server {0}…", latest.ToString()));
        var bytes = await DownloadBytesAsync(
            $"https://github.com/{Repository}/releases/download/{tag}/server.zip", downloadProgress).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest[7..], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载的 Server 压缩包校验失败。");

        progress(new UiMessage("正在同步 Server {0} 的程序文件…", latest.ToString()));
        using (var lease = AcquireLock())
        {
            RecoverPendingUpdate();
            var current = InstalledVersion ?? throw new InvalidOperationException("内置 Server 尚未安装。");
            if (current.CompareTo(latest) >= 0)
                return new UiMessage("内置 Server {0} 已是最新版本，无需更新。", current.ToString());
            if (await ServerDiscovery.DiscoverAsync(DirectoryPath, CancellationToken.None).ConfigureAwait(false) is not null)
                throw new InvalidOperationException("更新期间检测到 Server 已启动，已取消文件替换。请停止 Server 后重试。");
            using var archive = new MemoryStream(bytes, writable: false);
            ApplyArchive(archive, latest);
        }
        return new UiMessage("内置 Server 已从 {0} 更新到 {1}。", installed.ToString(), latest.ToString());
    }

    private static async Task<byte[]> DownloadBytesAsync(string url, Action<long, long>? downloadProgress)
    {
        using var timeout = new CancellationTokenSource(LauncherConfig.ServerDownloadTimeout);
        using var response = await LauncherHttp.Download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1;
        if (total > LauncherConfig.MaxServerArchiveBytes)
            throw new InvalidDataException("Server 程序文件超过大小限制。");
        downloadProgress?.Invoke(0, total);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int count;
        long lastPercent = -1;
        while ((count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > LauncherConfig.MaxServerArchiveBytes)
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

    private static SemanticVersion? ReadVersion(string path)
    {
        if (!File.Exists(path))
            return null;
        string content;
        try { content = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var match = Regex.Match(content, @"(?m)^__version__\s*=\s*[""']([^""']+)[""']");
        return match.Success && SemanticVersion.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    private static bool IsProgramFile(string relative)
    {
        relative = relative.Replace('\\', '/');
        var parts = relative.Split('/');
        if (parts.Length == 0 || parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') ||
            part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':')))
            return false;
        if (parts[0].StartsWith(".", StringComparison.Ordinal))
            return false;
        if (parts.Any(part => part.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (parts.Length == 1)
            return !parts[0].Equals("launcher-port.txt", StringComparison.OrdinalIgnoreCase);
        if (parts[0].Equals("config", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 2 && parts[1].EndsWith(".example", StringComparison.OrdinalIgnoreCase);
        if (parts[0].Equals("translated", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("logs", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("runtime", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("venv", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool IsSafeRelativePath(string relative)
    {
        var normalized = relative.Replace('/', '\\');
        var parts = relative.Split('/');
        return parts.Length > 0 && parts.All(part => part.Length > 0 && part is not "." and not ".." &&
            part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) && !Path.IsPathRooted(normalized);
    }

    private static string ResolveUnder(string root, string relative)
    {
        var normalized = relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"压缩包或恢复记录包含非法路径：{relative}");
        return full;
    }

    private sealed class UpdateJournal
    {
        public string Staging { get; set; } = "";
        public bool? HadInstalledManifest { get; set; }
        public List<string> Created { get; set; } = new();
        public List<string> Replaced { get; set; } = new();
        public List<string> Removed { get; set; } = new();
    }

    private static void ApplyArchive(Stream source, SemanticVersion expected)
    {
        Directory.CreateDirectory(LauncherDirectory);
        var staging = Path.Combine(LauncherDirectory, "server-stage-" + Guid.NewGuid().ToString("N"));
        var content = Path.Combine(staging, "content");
        var backup = Path.Combine(staging, "backup");
        Directory.CreateDirectory(content);
        UpdateJournal? journal = null;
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
                    if (relative.Length == 0 || relative.EndsWith('/') || relative.EndsWith('\\'))
                        continue;
                    if (!IsProgramFile(relative))
                        continue;
                    totalSize += entry.Length;
                    if (totalSize > LauncherConfig.MaxServerArchiveBytes)
                        throw new InvalidDataException("Server 程序文件超过大小限制。");
                    var destination = ResolveUnder(content, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination);
                }
            }

            var version = ReadVersion(Path.Combine(content, "server.py"));
            if (version is null || version.CompareTo(expected) != 0 ||
                !File.Exists(Path.Combine(content, "requirements.txt")) ||
                !File.Exists(Path.Combine(content, "utils", "config.py")) ||
                !File.Exists(Path.Combine(content, "config", "venv.json.example")))
                throw new InvalidDataException("Server 压缩包版本不匹配或缺少必需文件。");

            var newFiles = Directory.EnumerateFiles(content, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(content, file).Replace('\\', '/'))
                .OrderBy(relative => relative == "server.py" ? 0 : 1)
                .ThenBy(relative => relative, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var newSet = new HashSet<string>(newFiles, StringComparer.OrdinalIgnoreCase);
            var previous = ReadInstalledManifest();
            var removed = previous.Where(relative => !newSet.Contains(relative)).OrderBy(relative => relative).ToList();
            var manifestPath = LauncherConfig.ServerInstalledFilesPath;
            var plan = new UpdateJournal
            {
                Staging = Path.GetFileName(staging),
                HadInstalledManifest = File.Exists(manifestPath),
            };
            if (plan.HadInstalledManifest == true)
                File.Copy(manifestPath, Path.Combine(staging, "installed-files.before.json"));
            foreach (var relative in newFiles)
            {
                var destination = ResolveUnder(DirectoryPath, relative);
                var changes = File.Exists(destination) ? plan.Replaced : plan.Created;
                changes.Add(relative);
            }
            foreach (var relative in removed)
            {
                var destination = ResolveUnder(DirectoryPath, relative);
                if (File.Exists(destination)) plan.Removed.Add(relative);
            }
            WriteJournal(plan);
            journal = plan;

            foreach (var relative in journal.Created)
            {
                var destination = ResolveUnder(DirectoryPath, relative);
                EnsureOrdinaryPath(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(Path.Combine(content, relative), destination);
            }
            foreach (var relative in journal.Replaced)
            {
                var destination = ResolveUnder(DirectoryPath, relative);
                EnsureOrdinaryPath(destination);
                var saved = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(destination, saved);
                File.Move(Path.Combine(content, relative), destination);
            }
            foreach (var relative in journal.Removed)
            {
                var destination = ResolveUnder(DirectoryPath, relative);
                if (!File.Exists(destination))
                    continue;
                EnsureOrdinaryPath(destination);
                var saved = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                File.Move(destination, saved);
            }

            WriteInstalledManifest(newFiles);
            File.Delete(LauncherConfig.ServerUpdateJournalPath);
            journal = null;
        }
        catch (Exception updateError)
        {
            try
            {
                if (journal is not null)
                {
                    Rollback(journal);
                    File.Delete(LauncherConfig.ServerUpdateJournalPath);
                    journal = null;
                }
            }
            catch (Exception rollbackError)
            {
                throw new IOException($"无法恢复部分 Server 文件。备份保存在 {Path.Combine(staging, "backup")}。",
                    new AggregateException(updateError, rollbackError));
            }
            throw;
        }
        finally
        {
            if (journal is null)
                TryDeleteDirectory(staging);
        }
    }

    private static void WriteJournal(UpdateJournal journal)
    {
        var path = LauncherConfig.ServerUpdateJournalPath;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(journal));
        File.Move(temporary, path, overwrite: true);
    }

    internal static void RecoverPendingUpdate()
    {
        var journalPath = LauncherConfig.ServerUpdateJournalPath;
        if (!File.Exists(journalPath))
            return;
        UpdateJournal journal;
        try
        {
            journal = JsonSerializer.Deserialize<UpdateJournal>(File.ReadAllText(journalPath)) ??
                throw new InvalidDataException("更新恢复记录为空。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new InvalidOperationException($"无法读取未完成的 Server 更新记录：{journalPath}。请检查文件后重试。", ex);
        }
        try
        {
            Rollback(journal);
            File.Delete(journalPath);
            TryDeleteDirectory(Path.Combine(LauncherDirectory, journal.Staging));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new IOException("无法恢复上次未完成的 Server 更新。请检查启动器目录中的备份。", ex);
        }
    }

    private static void Rollback(UpdateJournal journal)
    {
        if (journal.Staging.Length == 0 || !journal.Staging.StartsWith("server-stage-", StringComparison.Ordinal) ||
            Path.GetFileName(journal.Staging) != journal.Staging)
            throw new InvalidDataException("更新恢复记录无效。");
        var staging = Path.Combine(LauncherDirectory, journal.Staging);
        var backup = Path.Combine(staging, "backup");
        foreach (var relative in journal.Replaced.Concat(journal.Removed))
        {
            if (!IsSafeRelativePath(relative))
                throw new InvalidDataException($"更新恢复记录包含非法路径：{relative}");
            var saved = Path.Combine(backup, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(saved))
                continue;
            var destination = ResolveUnder(DirectoryPath, relative);
            EnsureOrdinaryPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(saved, destination, overwrite: true);
        }
        foreach (var relative in journal.Created)
        {
            if (!IsSafeRelativePath(relative))
                continue;
            var destination = ResolveUnder(DirectoryPath, relative);
            if (File.Exists(destination))
            {
                EnsureOrdinaryPath(destination);
                File.Delete(destination);
            }
        }
        var manifest = LauncherConfig.ServerInstalledFilesPath;
        if (journal.HadInstalledManifest == true)
        {
            var temporary = manifest + ".tmp";
            File.Copy(Path.Combine(staging, "installed-files.before.json"), temporary, overwrite: true);
            File.Move(temporary, manifest, overwrite: true);
        }
        else
        {
            // Older journals have no manifest backup to restore.
            File.Delete(manifest);
        }
    }

    private static HashSet<string> ReadInstalledManifest()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = LauncherConfig.ServerInstalledFilesPath;
        try
        {
            if (!File.Exists(path))
                return result;
            var values = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
            if (values is null)
                return result;
            foreach (var relative in values)
            {
                if (!string.IsNullOrWhiteSpace(relative) && IsSafeRelativePath(relative))
                    result.Add(relative.Replace('\\', '/'));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or stale manifest only disables obsolete-file cleanup.
        }
        return result;
    }

    private static void WriteInstalledManifest(IReadOnlyList<string> files)
    {
        var path = LauncherConfig.ServerInstalledFilesPath;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(files));
        File.Move(temporary, path, overwrite: true);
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
