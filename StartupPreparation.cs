namespace Pdf2zh.Launcher;

internal sealed class StartupPreparation
{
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

    internal static bool TryGetLabel(string stageId, out string label)
    {
        foreach (var item in Stages)
        {
            if (item.Id == stageId)
            {
                label = item.Label;
                return true;
            }
        }
        label = "";
        return false;
    }

    internal bool ApplyStage(string stageId, string status)
    {
        if (!TryGetLabel(stageId, out _))
            return false;
        if (status == "running")
        {
            CurrentStage = stageId;
        }
        else if (status == "done")
        {
            completedStages.Add(stageId);
            if (CurrentStage == stageId)
                CurrentStage = null;
        }
        return true;
    }

    internal void MarkFailed(bool failed = true) => Failed = failed;

    internal bool IsCompleted(string stageId) => completedStages.Contains(stageId);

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
