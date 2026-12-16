# PDF2zh Server Windows 启动器

独立的 Windows x64 WinUI 3 项目，使用 Windows App SDK。发布包在启动器旁的 `server` 目录内提供 Zotero PDF2zh Server 4.3.2 程序文件，现有 Zotero 插件通过原有端口发现和翻译协议连接。

## 使用

1. 运行 `Pdf2zh.Launcher.exe`。发布包已包含 .NET 和 Windows App SDK 运行时，请保留发布目录里的所有文件。
2. 启动器直接运行可执行文件旁的 `server\server.py`。首次打开时会从上一版的 Server 目录复制缺失的本机配置。请将发布目录放在可写位置。
3. 点击「启动 / 重试」。启动器直接使用内置 Python 3.12 和 PDF2zh Next。首次启动会在可执行文件旁的 `runtime` 中解包并修正路径，离线安装随包提供的 `pypdf 7.4.0`，之后复用同一运行环境。模型和字体首次准备可能需要联网。

如果 Server 已运行，窗口会连接已有实例。Server 运行期间关闭窗口会隐藏到系统托盘，托盘菜单可以恢复窗口、打开监控、停止服务或退出启动器。

首次启动分别执行解包、路径修正、依赖检查、模型与字体准备。失败后点击「重试启动」，已完成的阶段可以继续复用。启动前会按 `runtime-assets.json` 校验内置运行环境文件的 SHA-256。运行日志同时写入启动器目录的 `logs\launcher-日期.log`。

## 同步上游更新

停止正在运行的 Server 后，点击「同步上游更新」。同步会更新 Server 程序，发布包内的 Python 环境按自己的版本维护。启动器从上游 GitHub 正式发布读取版本和 `server.zip`，校验 SHA-256 后以带回滚日志的方式原子替换程序文件，并清理旧版本记录的程序文件。用户配置、翻译结果、日志和本地环境保存在内置 Server 目录，旧外部目录里的译文也可继续从原路径访问。

## 发布

在项目目录使用 .NET 8 SDK 发布。

```powershell
dotnet publish .\Pdf2zh.Launcher.csproj -c Release -r win-x64 --self-contained true -o .\publish
```

Windows x64 自包含发布包位于 `publish`。编译时通过 NuGet 还原 Windows App SDK。发布目录中的 `server`、`Start-Pdf2zhServer.ps1`、`Prepare-BundledAssets.py`、`CheckRequirements.py`、`runtime-assets.json`、`RuntimeBundle.tar.gz`、`pypdf-7.4.0-py3-none-any.whl` 和可执行文件应一起分发。复制到新的安装位置后，启动器会重新解包 runtime。


## GitHub 安装版和便携版

- 安装版下载 `Pdf2zh-Launcher-v版本-win-x64-setup.exe`。安装到当前 Windows 用户目录，并在桌面创建「PDF2zh Launcher」快捷方式。启动时和运行期间会检查 GitHub 的最新正式版本。下载并校验安装包后，会等内置 Server 停止，再静默更新并重新打开启动器。内置 Server 的配置和译文保存在原目录。
- 便携版下载 `Pdf2zh-Launcher-v版本-win-x64-portable.zip`。完整解压后运行 `Pdf2zh.Launcher.exe`。点击「检查启动器更新」可查看 GitHub 最新版本，升级时从发布页手动下载新版 ZIP。安装版也可以手动检查，并会显示当前版本、下载中或等待安装等状态。界面中的「同步 Server 上游」用于更新内置 Server。

两种文件及对应的 SHA-256 校验文件都在 [GitHub Releases](https://github.com/Louaq/pdf2zh-launcher/releases) 发布。
每次推送到 `main` 时，GitHub Actions 会构建 Windows x64 自包含版本，并用 Inno Setup 生成安装程序。两个包都完成后，工作流自动增加补丁版本、创建标签并发布。重复运行同一提交会复用已有的版本标签。

工作流从 `runtime-assets.json` 指定的运行环境 Release 下载环境包和 wheel，在构建前核对 SHA-256。
本地从源码构建完整便携版时，也可先从该 Release 下载这两个文件到项目根目录。

更新 Python 环境时，发布一个新的运行环境 Release，并在 `runtime-assets.json` 中同时更新标签和文件校验值。
启动器版本标签独立于内置 Server 版本。
