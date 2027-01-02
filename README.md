# PDF2zh Launcher

PDF2zh Launcher 是面向 Windows 的 Zotero PDF2zh Server 桌面启动器，基于 .NET 8 与 WinUI 3 开发。它将 Server、Python 运行环境和 PDF2zh Next 集成到独立的发布包中，提供本地翻译服务的启动、监控、配置和更新功能。

[下载安装](https://github.com/Louaq/pdf2zh-launcher/releases/latest) · [上游项目](https://github.com/guaguastandup/zotero-pdf2zh) · [问题反馈](https://github.com/Louaq/pdf2zh-launcher/issues)

## 功能

- **内置运行环境**：集成 Python 3.12、PDF2zh Next 和 Server，首次启动自动完成环境准备。
- **服务管理**：启动、停止或连接已有的本地 Server，实时查看运行日志和资源准备进度。
- **翻译监控**：查看翻译任务、处理进度和历史记录。
- **翻译完成通知**：可在设置中开启，翻译成功后发送 Windows 系统通知，支持后台运行时提醒。
- **本地配置**：设置 Server 端口、复制 Zotero 服务地址和自动启动服务。
- **系统托盘**：支持关闭窗口后继续在后台运行，可通过托盘恢复窗口或管理服务。
- **在线更新**：支持检查启动器版本以及同步上游 Server，显示下载和安装进度。

## 下载与安装

适用于 Windows 10 1809（内部版本 17763）及更高版本的 Windows x64 系统。发布包包含 .NET、Windows App SDK 和 Python 运行时。

在 [GitHub Releases](https://github.com/Louaq/pdf2zh-launcher/releases/latest) 选择所需版本。

| 发布形式 | 文件名 | 使用方式 |
| --- | --- | --- |
| 安装版 | `Pdf2zh-Launcher-v版本-win-x64-setup.exe` | 运行安装程序，安装到当前用户目录 |
| 便携版 | `Pdf2zh-Launcher-v版本-win-x64-portable.zip` | 完整解压到可写目录，运行 `Pdf2zh.Launcher.exe` |

每个发布包均提供对应的 `.sha256` 校验文件。使用便携版时，请保留解压目录中的所有文件。

## 快速开始

1. 打开 PDF2zh Launcher，等待内置 Server 准备完成。
2. 在主页点击「启动 Server」。首次启动会校验运行环境、解包 Python、修正路径、检查依赖并准备模型与字体，部分资源可能需要联网下载。
3. 服务启动后，进入「设置」，复制 Zotero 服务地址，并在 Zotero PDF2zh 插件中配置该地址。
4. 开始翻译后，可通过「翻译监控」查看任务进度及历史记录。

首次准备失败时，可以点击「重试准备」或「重试启动」，继续复用已成功准备的环境。若已有 Server 正在运行，启动器会尝试连接该实例。

### 设置

| 选项 | 说明 |
| --- | --- |
| 关闭窗口时隐藏到系统托盘 | 启用后关闭窗口继续运行服务 |
| 打开启动器时自动启动 Server | 启动器打开后自动准备并启动服务 |
| 翻译完成通知 | 默认关闭，开启后通过 Windows 通知中心提醒新完成的翻译任务 |
| Server 端口 | 支持固定端口，留空并保存可恢复自动选取端口 |
| Zotero 服务地址 | 显示并复制当前服务地址或已配置的地址 |
| 关于 | 查看启动器版本，检查启动器与内置 Server 的更新 |

端口设置需手动保存，其余偏好自动写入启动器目录中的 `launcher-settings.json`。同一 Windows 会话中只运行一个启动器实例，再次打开会恢复已有窗口。

## 更新

### 启动器

在设置页展开「关于」，然后在「启动器更新」一栏点击「检查更新」。

- 安装版支持下载并校验新版安装程序，等待内置 Server 停止后静默安装并重新打开启动器。
- 便携版可查看最新版本，并从 GitHub Releases 手动下载完整新版发布包。

### 内置 Server

停止 Server 后，在设置页展开「关于」，然后在「内置 Server 更新」一栏点击「检查更新」。启动器从上游正式 Release 获取程序包并校验 SHA-256，再同步程序文件。更新过程保留用户配置和翻译结果，发生失败或中断时通过备份尝试恢复。

启动器、内置 Server 和 Python 运行环境分别维护版本。

## 项目结构

```text
pdf2zh-launcher/
├── Pdf2zh.Core/               # 核心业务逻辑
│   ├── Configuration/         # 设置及路径配置
│   ├── Infrastructure/        # 日志、网络及进程基础设施
│   ├── Monitoring/            # 翻译任务与历史数据
│   ├── Server/                # 服务发现、进程与会话管理
│   ├── Startup/               # 启动准备流程及通信协议
│   └── Updates/               # 启动器更新和版本管理
├── Pdf2zh.Launcher/           # WinUI 3 桌面应用
│   ├── Assets/               # 应用图标与图片
│   ├── Platform/             # Windows 托盘集成
│   ├── App.xaml
│   └── MainWindow.xaml
├── assets/                    # Server 程序包及运行环境资源
├── scripts/                   # PowerShell 与 Python 辅助脚本
├── installer/                 # Inno Setup 安装程序配置
├── .github/workflows/         # 自动构建与发布
├── Directory.Build.props      # 公共构建属性
├── Directory.Packages.props   # NuGet 依赖版本
├── Pdf2zh.sln                 # Visual Studio 解决方案
└── README.md
```

`Pdf2zh.Launcher` 引用 `Pdf2zh.Core`，负责窗口、交互和界面状态。核心项目负责 Server、更新、配置及监控等业务逻辑。

## 从源码构建

### 开发环境

- Windows x64
- .NET 8 SDK
- Visual Studio（可选，用于打开解决方案并开发 WinUI 3 应用）
- Inno Setup 6（仅在生成安装版时需要）

通过 `Pdf2zh.sln` 打开项目。NuGet 依赖版本统一定义在 `Directory.Packages.props` 中。

### 准备运行环境

从 [运行环境 Release](https://github.com/Louaq/pdf2zh-launcher/releases/tag/runtime-win-x64-v1) 下载 `assets/runtime-assets.json` 指定的文件，放到 `assets/` 目录中。目前清单包含以下文件。

- `RuntimeBundle.tar.gz`
- `pypdf-7.4.0-py3-none-any.whl`

也可使用 GitHub CLI 下载并校验清单中的文件。在仓库根目录执行以下 PowerShell 命令。

```powershell
$runtime = Get-Content assets/runtime-assets.json -Raw | ConvertFrom-Json
foreach ($asset in $runtime.files) {
    gh release download $runtime.tag --repo Louaq/pdf2zh-launcher --pattern $asset.name --dir assets
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $($asset.name)" }

    $hash = (Get-FileHash (Join-Path assets $asset.name) -Algorithm SHA256).Hash
    if ($hash -ine $asset.sha256) { throw "SHA-256 mismatch: $($asset.name)" }
}
```

### 本地发布

准备好运行环境资源后，在仓库根目录执行以下命令。Windows x64 自包含版本默认发布到根目录下的 `publish/`。精简发布用的运行环境需要 Python 3.11 或更新版本。

```powershell
dotnet publish .\Pdf2zh.Launcher\Pdf2zh.Launcher.csproj -c Release -r win-x64 --self-contained true -o publish
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
python .\scripts\Prepare-PublishRuntime.py publish
if ($LASTEXITCODE -ne 0) { throw 'Could not prepare the bundled Python runtime.' }
```

编译完成后，运行 `publish\Pdf2zh.Launcher.exe`。分发便携版时应打包完整的 `publish/` 目录，包括内置 Server、运行环境、脚本、可执行文件和依赖。

### 自动发布

[GitHub Actions 工作流](.github/workflows/release-portable.yml) 在推送至 `main` 或正式版本标签时执行。

1. 确定启动器发布版本。
2. 下载并校验运行环境资源。
3. 编译 Windows x64 自包含程序，精简随包分发的 Python 运行环境，再生成便携 ZIP。
4. 使用 Inno Setup 生成安装程序。
5. 生成 SHA-256 校验文件并发布至 GitHub Releases。

推送至 `main` 时，工作流自动递增补丁版本。同一提交重复运行时复用已有版本标签。若更新 Python 运行环境，应发布新的运行环境 Release，并同步维护 `assets/runtime-assets.json`。

## 数据与日志

程序在安装或解压目录中维护以下文件及目录。

| 路径 | 用途 |
| --- | --- |
| `server/` | Server 程序、用户配置和翻译结果 |
| `runtime/` | 解包后的 Python 运行环境 |
| `logs/` | 启动器运行日志（`launcher-日期.log`） |
| `launcher-settings.json` | 启动器偏好设置 |

升级或迁移时请保留用户数据。若无法启动服务，可查看主页运行日志及 `logs/` 下的日志文件。

## 许可证

本项目采用 [GNU Affero General Public License v3.0](LICENSE)（AGPL-3.0）。
