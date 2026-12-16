using System.Text.Json;

namespace Pdf2zh.Launcher;

internal enum StartupEventKind { None, Stage, Error, Log }

internal readonly record struct StartupEvent(StartupEventKind Kind, string? Stage, string? Status, string? Message);

internal static class StartupProtocol
{
    internal const string Prefix = "@@PDF2ZH@@ ";

    internal static bool TryParse(string line, out StartupEvent startupEvent)
    {
        startupEvent = default;
        if (!line.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        try
        {
            using var document = JsonDocument.Parse(line[Prefix.Length..]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryReadString(root, "event", out var name))
            {
                startupEvent = new StartupEvent(StartupEventKind.Error, null, null, "启动协议消息格式无效。");
                return true;
            }
            switch (name)
            {
                case "stage":
                    if (TryReadString(root, "stage", out var stage) && TryReadString(root, "status", out var status))
                        startupEvent = new StartupEvent(StartupEventKind.Stage, stage, status, null);
                    return true;
                case "error":
                    startupEvent = new StartupEvent(StartupEventKind.Error, null, null,
                        TryReadString(root, "message", out var message) ? message : "Server 启动脚本报告了未知错误。");
                    return true;
                case "log":
                    if (TryReadString(root, "message", out var logMessage))
                        startupEvent = new StartupEvent(StartupEventKind.Log, null, null, logMessage);
                    return true;
                default:
                    return true;
            }
        }
        catch (JsonException)
        {
            startupEvent = new StartupEvent(StartupEventKind.Error, null, null, "无法解析启动器协议消息。");
            return true;
        }
    }

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        if (root.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
        {
            value = text;
            return true;
        }
        value = "";
        return false;
    }
}
