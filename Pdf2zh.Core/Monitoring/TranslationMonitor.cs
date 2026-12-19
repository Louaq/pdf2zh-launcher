using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Pdf2zh.Core;

public sealed record TranslationMonitorEntry(string FileName, string Status, string Detail, double Progress,
    string ProgressLabel)
{
    internal string? TaskId { get; init; }
    internal DateTimeOffset? CompletedAt { get; init; }
}

internal static class TranslationMonitor
{
    internal static async Task<IReadOnlyList<TranslationMonitorEntry>> ReadAsync(Uri address, bool history,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var key = history ? "history" : "tasks";
        using var response = await LauncherHttp.Api.GetAsync(new Uri(address, $"api/{key}"),
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || ReadString(root, "status") != "success" ||
            !root.TryGetProperty(key, out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Server 返回的翻译监控数据格式无效。");

        var entries = new List<TranslationMonitorEntry>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
                entries.Add(ReadEntry(item, history));
        }
        return entries;
    }

    private static TranslationMonitorEntry ReadEntry(JsonElement item, bool history)
    {
        var fileName = ReadString(item, "fileName");
        var state = ReadString(item, "status")?.Trim().ToLowerInvariant();
        var active = item.TryGetProperty("active", out var activeValue) && activeValue.ValueKind == JsonValueKind.True;
        var status = state switch
        {
            "queued" or "waiting" or "pending" => UiText.Get("排队中"),
            "processing" or "running" or "translating" => UiText.Get("翻译中"),
            "success" or "completed" => UiText.Get("成功"),
            "failed" or "error" => UiText.Get("失败"),
            "cancelled" or "canceled" => UiText.Get("已取消"),
            _ => active ? UiText.Get("进行中") : UiText.Get("状态未知"),
        };

        var progress = state is "success" or "completed" ? 100 : ReadProgress(item);
        var time = ReadString(item, history ? "endTime" : "startTime") ?? ReadString(item, "startTime");
        var detail = history ? null : ReadString(item, "message");
        if (string.IsNullOrWhiteSpace(detail) && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var timestamp))
            detail = timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        return new TranslationMonitorEntry(string.IsNullOrWhiteSpace(fileName) ? UiText.Get("未知文件") : fileName,
            status, detail ?? "", progress.GetValueOrDefault(),
            progress is { } percent ? $"{percent:0.#}%" : "—")
        {
            TaskId = ReadString(item, "taskId"),
            CompletedAt = history && state is ("success" or "completed") &&
                DateTimeOffset.TryParse(ReadString(item, "endTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var completedAt) ? completedAt : null,
        };
    }

    private static double? ReadProgress(JsonElement item)
    {
        if (!item.TryGetProperty("progress", out var progress))
            return null;
        double number = 0;
        var parsed = progress.ValueKind switch
        {
            JsonValueKind.Number => progress.TryGetDouble(out number),
            JsonValueKind.String => double.TryParse(progress.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out number),
            _ => false,
        };
        return parsed && double.IsFinite(number) ? Math.Clamp(number, 0, 100) : null;
    }

    private static string? ReadString(JsonElement item, string key) =>
        item.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
