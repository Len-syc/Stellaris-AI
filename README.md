# Stellaris AI Bridge

Stellaris AI Bridge 是一个面向 Windows 的《群星》本地桌面工具，将存档分析、实时状态快照、战略仪表盘和本地 AI 助手整合到一个 WPF 应用中。

项目当前版本：`0.2.0`

## 功能概览

- 发现并管理《群星》存档，读取存档元数据和预览信息。
- 解析存档并生成仪表盘数据，包括帝国、星球、舰队、经济、科研和外交等信息。
- 监视游戏日志和 SAIB2 快照，支持实时状态刷新。
- 提供操作、供应链、审计和存档管理页面。
- 通过内嵌的 Pi Web 提供本地 AI 顾问、对话、文件工具和 Skills 支持。
- 提供银河档案页面，用于查询本地 Stellaris 知识库和术语。
- 使用 SQLite 保存桥接数据，并以 JSONL 保存审计记录和运行日志。
- 所有 Web 页面均在本地 WebView2 中运行；Pi Web 只监听回环地址。

## 项目结构

```text
.
├─ src/
│  ├─ StellarisAIBridge.App/             WPF 桌面应用、WebView2 页面和图标资源
│  ├─ StellarisAIBridge.Core/            领域模型、协议和抽象接口
│  └─ StellarisAIBridge.Infrastructure/  存档解析、日志、SQLite 和 Pi Web 宿主
├─ tests/                                .NET 单元测试和存档测试夹具
├─ pi-web-0.7.16/                        Pi Web 前端源码
├─ skills/                               Stellaris 查询和术语 Skills
├─ scripts/                              发布构建和 Wiki 处理脚本
├─ installer/                            Inno Setup 安装脚本
├─ html/                                 辅助静态页面素材
├─ StellarisAIBridge.sln
├─ build.cmd                             一键发布入口
└─ THIRD-PARTY-NOTICES.txt              第三方依赖和许可说明
```

## 运行环境

- Windows x64
- .NET 8 SDK
- Microsoft Edge WebView2 Runtime
- PowerShell

如果需要直接开发或构建 Pi Web，还需要 Node.js `24.15.0`。完整发布脚本会在需要时下载并校验对应的 Node.js Windows x64 压缩包。

## 开发构建

在仓库根目录执行：

```powershell
dotnet restore .\StellarisAIBridge.sln
dotnet build .\StellarisAIBridge.sln -c Debug
dotnet test .\StellarisAIBridge.sln -c Debug
```

直接启动 WPF 应用：

```powershell
dotnet run --project .\src\StellarisAIBridge.App\StellarisAIBridge.App.csproj
```

开发模式下，Pi Web 需要先生成 standalone 产物，并且系统中需要有 Node.js：

```powershell
Set-Location .\pi-web-0.7.16
npm ci
npm run typecheck
npm run build
Set-Location ..
```

如果只运行 .NET 测试，不需要启动 Pi Web 服务。

## 构建发布包

完整发布构建包括 Pi Web、.NET 测试、WPF 发布和 Inno Setup 安装包：

```powershell
.\build.cmd
```

常用参数：

```powershell
.\build.cmd -SkipTests
.\build.cmd -SkipInstaller
.\build.cmd -ReusePiBuild
```

构建脚本需要 Inno Setup 6 才能生成安装程序。发布中间文件位于 `artifacts/`，最终测试部署目录为 `Release/`；这些目录属于生成物，不应提交到源码仓库。

## Wiki 和本地知识库

`D:\Stellari\Wiki` 是 v0.4.0 已发布的历史路径（末尾没有 s），为兼容已有安装继续保留；不会自动重命名 `D:\Stellari` 或移动其中的存档归档。

**安装与升级**

- 安装器可选择独立的 Wiki 数据目录。首次安装沿用历史默认（没有 D 盘时提供 `%LOCALAPPDATA%\StellarisAIBridge\Wiki`）；升级默认沿用上次安装选择，v0.4.0 用户默认继续使用历史目录。无人值守安装可传入 `/WIKIDIR="E:\Data\Stellaris Wiki"`。
- 仅在目标目录不存在或为空时铺入随附数据。任何非空目录作为既有数据集原样保留，不补齐、不覆盖 JSON、XML、术语或索引；卸载亦保留 Wiki 和目录记录。升级程序不自动更新 Wiki 数据版本。若安装曾中断导致不完整目录，请先备份它，再选一个新空目录安装。
- 不要把 Wiki 放在应用安装目录内部、包含该目录的上级路径或构建产物目录中。需要改名/搬迁时，先停止应用、备份并复制**整套** Wiki（包含 `source`、JSON、术语和 `parsed`），确认完整后在“设置 → Wiki / Knowledge 数据目录”输入新路径、重启并检查查询；旧数据可继续保留用于回退。

**运行时优先级**（Wiki 与 Knowledge 各自解析）

1. “设置”中的 Wiki / Knowledge 数据目录（`appsettings.json` 的 `wikiRoot`），非空时同时覆盖两种查询。
2. 对应的既有环境变量 `STELLARIS_WIKI_PATH` 或 `STELLARIS_KNOWLEDGE_PATH`（设置为空时保留两者独立覆盖的行为）。
3. 安装器保存的当前用户 Wiki 位置（`HKCU\Software\StellarisAIBridge` 的 `WikiRoot` 值）。
4. 历史路径 `D:\Stellari\Wiki`。明确配置的目录不存在时不偷偷改用其他数据集。

直接运行 Pi Web 时不读取 WPF 设置或安装器注册表；仍使用对应环境变量或历史默认。仅修改 Wiki 设置不会改变存档归档、快照或 Pi 会话的位置；归档仍沿用原有布局（无 D 盘时归档问题需要单独处理）。降级至 v0.4.0 前请备份 appsettings，旧程序不认识新设置或注册表选择；可用两个旧环境变量显式指定自定义路径。

**构建**

完整发布默认从 `D:\Stellari\Wiki` 读取数据，也可改为独立于仓库的绝对路径：

```powershell
.\build.cmd -WikiSourceRoot "E:\Data\Stellaris Wiki"
```

构建源与最终安装位置是两个独立参数；构建只读取源目录并复制到发布 staging。Wiki 数据应包含 XML 源文件、JSON 知识文件、术语文本和 SQLite 查询索引。它不是本源码副本的一部分，公开发布时请根据数据来源和授权情况单独准备或分发。Wiki 爬虫已有 `--output` 参数，可指向所选目录下的 `source\stellaris-wiki.xml`。

## 数据和配置位置

应用运行数据默认位于：

```text
%LOCALAPPDATA%\StellarisAIBridge
```

其中包括：

- `appsettings.json`：应用设置（包括可选的 Wiki 目录）。
- `memory.sqlite3`：本地桥接数据库。
- `audit.jsonl`：审计记录。
- `bridge.log`：运行日志。
- `credentials.dat`：本地凭据数据。
- `pi-agent/`：Pi Agent 的全局数据。
- `pi-webview2/`：WebView2 用户数据。

默认输入目录：

- 存档：`文档\Paradox Interactive\Stellaris\save games`
- 游戏日志：`文档\Paradox Interactive\Stellaris\logs`
- 科技树：`文档\Stellaris\technology-tree`
- 桥接归档：`D:\Stellari`

这些路径可以通过应用设置调整。原始 `.sav` 文件只用于读取和索引，桥接生成的数据保存在独立归档中。

## 安全边界

- Pi Web 只绑定本机回环地址，并使用每次启动生成的会话令牌。
- 应用不会控制游戏进程、注入控制台命令或修改《群星》存档原文件。
- 项目不包含《群星》本体、SAIB2 Mod 或 Paradox Interactive 的官方资源。
- 请不要将个人存档、凭据、API Key、`%LOCALAPPDATA%\StellarisAIBridge` 或发布产物提交到公开仓库。

## 第三方依赖

Pi Web 使用独立的 MIT 许可项目和 npm 依赖。具体依赖、版本和许可信息请查看：

- [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)
- [`pi-web-0.7.16/LICENSE`](pi-web-0.7.16/LICENSE)
- `pi-web-0.7.16/package-lock.json`

本仓库当前未附带主项目的 `LICENSE` 文件。正式公开发布前，请补充主项目许可证，并确认 Wiki 数据、图标、字体及其他资源具有可公开分发的授权。

## 贡献

提交代码前建议至少运行：

```powershell
dotnet test .\StellarisAIBridge.sln -c Debug
```

涉及 Pi Web 的修改还应运行：

```powershell
Set-Location .\pi-web-0.7.16
npm ci
npm run typecheck
npm run lint
npm test
```

请保持源码、测试和文档同步更新，并避免提交构建缓存、运行时数据和本地凭据。

## 项目状态

这是一个持续迭代中的个人项目。接口、数据格式、Skills 和本地文件布局可能会随着版本更新而变化。
