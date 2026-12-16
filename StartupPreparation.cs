namespace Pdf2zh.Launcher;

internal sealed class StartupPreparation
{
    internal string? CurrentStage { get; private set; }
    internal bool Failed { get; private set; }
    internal bool ServerStarted { get; private set; }

    internal void Reset()
    {
        CurrentStage = null;
        Failed = false;
        ServerStarted = false;
    }

    internal bool TryApplyStage(string stageId, string status, out string label)
    {
        label = stageId switch
        {
            "extract" => "解包环境",
            "relocate" => "修正路径",
            "dependencies" => "检查依赖",
            "model" => "版面模型",
            "fonts" => "字体与字符映射",
            "server" => "启动 Server",
            _ => "",
        };
        if (label.Length == 0)
            return false;

        if (status == "running")
        {
            CurrentStage = stageId;
        }
        else if (status == "done")
        {
            if (stageId == "server")
                ServerStarted = true;
            if (CurrentStage == stageId)
                CurrentStage = null;
        }
        return true;
    }

    internal void MarkFailed(bool failed = true) => Failed = failed;

    internal bool TryMarkServerStarted()
    {
        if (ServerStarted)
            return false;
        ServerStarted = true;
        CurrentStage = null;
        Failed = false;
        return true;
    }
}
