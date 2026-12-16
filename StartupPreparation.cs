namespace Pdf2zh.Launcher;

internal sealed class StartupPreparation
{
    private const string StagePrefix = "[PDF2ZH_STAGE] ";
    private const string ErrorPrefix = "[PDF2ZH_ERROR] ";
    private static readonly (string Id, string Label)[] Stages =
    {
        ("extract", "解包环境"),
        ("relocate", "修正路径"),
        ("dependencies", "检查依赖"),
        ("model", "版面模型"),
        ("fonts", "字体与字符映射"),
        ("server", "启动 Server"),
    };

    private readonly HashSet<string> completedStages = new(StringComparer.Ordinal);

    internal string? CurrentStage { get; private set; }
    internal bool Failed { get; private set; }

    internal void Reset()
    {
        CurrentStage = null;
        Failed = false;
        completedStages.Clear();
    }

    internal bool TryApplyStageLine(string line, out string? label, out string? status)
    {
        label = null;
        status = null;
        if (!line.StartsWith(StagePrefix, StringComparison.Ordinal))
            return false;

        var stage = line[StagePrefix.Length..].Split(' ', 2);
        if (stage.Length != 2)
            return true;
        var match = Stages.FirstOrDefault(item => item.Id == stage[0]);
        if (match.Label is null)
            return true;

        label = match.Label;
        status = stage[1];
        if (status == "running")
        {
            CurrentStage = stage[0];
        }
        else if (status == "done")
        {
            completedStages.Add(stage[0]);
            if (CurrentStage == stage[0])
                CurrentStage = null;
        }
        return true;
    }

    internal static bool TryReadError(string line, out string message)
    {
        if (line.StartsWith(ErrorPrefix, StringComparison.Ordinal))
        {
            message = line[ErrorPrefix.Length..];
            return true;
        }
        message = "";
        return false;
    }

    internal bool IsCompleted(string stageId) => completedStages.Contains(stageId);

    internal void SetFailed(bool failed) => Failed = failed;

    internal bool TryMarkServerStarted()
    {
        if (!completedStages.Add("server"))
            return false;
        CurrentStage = null;
        Failed = false;
        return true;
    }

    internal string FormatSummary() => string.Join("  ·  ", Stages.Select(item =>
        completedStages.Contains(item.Id) ? $"{item.Label} ✓" :
        CurrentStage == item.Id ? $"{item.Label}（{(Failed ? "失败" : "进行中")}）" :
        item.Label));
}
