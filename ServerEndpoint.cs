using System.IO;

namespace Pdf2zh.Launcher;

internal readonly record struct ServerEndpoint(Uri Address, string? Phase, string? OutputDirectory)
{
    internal bool IsBundled => !string.IsNullOrEmpty(OutputDirectory) &&
        string.Equals(Path.TrimEndingDirectorySeparator(OutputDirectory),
            Path.Combine(LauncherConfig.ServerDirectory, "translated"), StringComparison.OrdinalIgnoreCase);
}
