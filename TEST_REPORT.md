# Stellaris AI Bridge 发布验收测试报告

- 测试日期：2026-07-17
- 测试范围：`D:\Games\GameMod\C#`
- 目标平台：.NET 8 / WPF / Windows x64
- 验收结论：**Release Ready，建议发布**

## 1. 测试结果

| 项目 | 评分 | 结论 |
|---|---:|---|
| 总体 | 95/100 | 已达到发布标准 |
| 稳定性 | 96/100 | 并发、取消、损坏配置、异常响应和大文件场景已补强 |
| UI | 93/100 | 四个主页面、导航、弹窗、缩放和高 DPI 布局通过 |
| 代码质量 | 95/100 | 关键死代码、状态覆盖、异常遗漏和资源生命周期问题已修复 |
| 性能 | 92/100 | 请求、消息、日志、审计和文件读取均已增加边界控制 |
| 安全 | 96/100 | 高危依赖、明文远程连接、凭据持久化和敏感日志问题已修复 |
| 可维护性 | 94/100 | 保持原架构，增加 68 项自动化回归测试 |

发布建议：当前版本可以作为 Windows x64 正式候选版本发布。建议上线后继续观察真实游戏长局日志吞吐量与实际第三方大模型端点的延迟、限流和响应格式差异；这些属于环境相关验证项，不是当前确认缺陷。

## 2. 项目理解与架构结论

项目是基于 .NET 8 WPF、MVVM 和依赖注入构建的 Stellaris 辅助工具。应用从 SAIB2 游戏日志接收快照和增量事件，由 `LiveStateAssembler` 聚合实时状态，写入 SQLite，并通过 Overview、Advisor、Audit、Settings 四个页面展示。Advisor 使用 OpenAI 兼容接口完成需求判断和建议生成；快捷键通过 Win32 全局热键打开建议浮层。正式版本由 `build-exe.bat` 发布为 self-contained、single-file 的 `win-x64` 程序。

## 3. 覆盖范围与结果

| 阶段 | 验证内容 | 结果 |
|---|---|---|
| 项目理解 | README、解决方案、项目文件、配置、页面、服务、模型、协议、持久化和发布脚本 | 通过 |
| 静态检查 | 空值、并发、异常、未使用代码、硬编码、资源生命周期、路径和日志 | 问题已修复 |
| UI 测试 | 四个页面、导航、按钮、列表、筛选、滚动、缩放、高 DPI、危险操作样式、辅助功能名称 | 通过 |
| 功能测试 | 日志读取、状态增量、配置、快捷键、存档预览、AI 请求、SQLite、审计 | 通过 |
| 异常测试 | 404/500、超时、非 JSON、超大响应、空值、损坏配置、缺失 ZIP 条目、并发轮询 | 通过 |
| 性能测试 | 请求去重、读取上限、消息上限、日志轮转、审计轮转、响应上限和语言资源裁剪 | 通过 |
| 安全检查 | XSS/HTML、SQL 参数化、路径/ZIP、Token、凭据、日志脱敏、HTTP、依赖漏洞 | 通过 |
| 构建测试 | Release build、Release tests、正式 publish、发布 EXE 独立启动与关闭 | 通过 |

自动化测试：**68 passed，0 failed，0 skipped**。  
Release 编译：**0 warnings，0 errors**。  
NuGet 漏洞扫描：**未发现已知易受攻击的直接或传递依赖**。

## 4. Bug 列表

以下数量按同一根因合并统计。

| 严重度 | 已发现 | 已修复 | 未修复 |
|---|---:|---:|---:|
| 严重 | 4 | 4 | 0 |
| 中等 | 14 | 14 | 0 |
| 轻微 | 7 | 7 | 0 |
| 合计 | 25 | 25 | 0 |

### 严重问题（全部已修复）

1. SQLite 原生传递依赖存在公开高危漏洞；已升级并锁定到无已知漏洞版本。
2. 允许远程明文 HTTP 发送模型请求，存在问题内容或凭据泄漏风险；现在仅环回地址允许 HTTP，远程地址必须使用 HTTPS。
3. 首次读取存档预览时 ZIP 输入流未释放便移动文件，可导致文件锁和功能失败；已修正释放顺序并增加真实 ZIP 回归测试。
4. 增量事件缺字段时会把已有玩家、战争和外交状态覆盖为默认值；现仅更新事件明确提供的字段。

### 中等问题（全部已修复）

- 日志轮询可重入，可能重复读写状态；已串行化轮询。
- Advisor 可重复提交并产生并发请求；已增加命令状态和单请求约束。
- 配置 JSON 损坏会阻止启动；已备份损坏文件并恢复安全默认值。
- 模型响应、存档预览、单次日志读取没有可靠上限；已分别增加容量限制。
- 文件日志和审计 JSONL 会无限增长；已增加有界队列和轮转。
- 日志异常可能反向影响业务线程；已隔离 I/O 和权限异常。
- 取消关闭流程可能产生未观察异常；已完善关闭和取消处理。
- 全局热键注册冲突无反馈；现返回 Win32 错误并在设置页显示。
- 高 DPI 下窗口尺寸按物理像素处理错误，可能超出工作区；已按 DPI 换算并限制位置。
- 窄窗口导航和标题指标会挤压内容；已增加紧凑布局和滚动。
- AI 地址接受查询参数或片段，易造成错误请求或泄密；已禁止。
- AI 返回错误类型时异常信息不清晰；已统一转为可诊断的数据异常。
- 审计和文件日志仅浅层脱敏；已递归清理嵌套敏感字段。
- 凭据使用企业级持久化范围不合适；已改为本机范围并限制数据长度。

### 轻微问题（全部已修复）

- 默认日志路径硬编码用户目录；已改为系统文档目录组合。
- Advisor 页帝国名称硬编码；已改为实时绑定。
- Audit 页计数布局重叠、“全部”筛选不可明确点击；已修正布局和交互。
- 危险按钮继承普通 Hover，反馈含义不一致；已增加独立危险态样式。
- 导航按钮缺少自动化辅助名称；已补充。
- 多处未使用字段、属性和可能无限增长的活动字典；已移除。
- 仅需中英文时仍生成额外卫星资源；已限制发布语言资源。

## 5. 构建与发布产物

- 发布程序：`artifacts\win-x64-singlefile\StellarisAIBridge.exe`
- 架构：Windows x64，self-contained，single-file
- EXE 大小：149.70 MiB
- SHA-256：`C7893E2177B52BFDFB8B06310D835FEF027C3AB05E1FC8C8F4CBD7B50A771F56`
- 独立启动结果：运行 8 秒后进程正常、主窗口标题为 `Stellaris AI Bridge`、窗口句柄有效、可正常关闭

PDB 文件是调试符号，不影响正式运行；如分发包不需要现场诊断，可仅交付 EXE。

## 6. 修改文件与原因

### 构建与依赖

- `Directory.Packages.props`：升级框架、SQLite、MVVM 和测试依赖，消除已知漏洞。
- `src/App/StellarisAIBridge.App.csproj`：限制卫星资源语言，减小无效发布内容。

### UI 与 ViewModel

- `src/App/App.xaml.cs`：增强退出取消和资源释放。
- `src/App/MainWindow.xaml`、`src/App/MainWindow.xaml.cs`：修复高 DPI、窄窗口、导航滚动和辅助功能。
- `src/App/AdvisorOverlayWindow.xaml`：修复浮层尺寸边界。
- `src/App/Resources/Styles/BridgeTheme.xaml`：增加危险操作的独立交互状态。
- `src/App/Views/AdvisorView.xaml`：使用实时帝国名称。
- `src/App/Views/AuditView.xaml`：修正计数布局与筛选按钮。
- `src/App/ViewModels/AdvisorViewModel.cs`：防重复请求、限制输入与消息、补充异常处理。
- `src/App/ViewModels/AuditViewModel.cs`：改善筛选状态和交互反馈。
- `src/App/ViewModels/OverviewViewModel.cs`：补充加载异常处理并清理未使用状态。
- `src/App/ViewModels/SettingsViewModel.cs`：保存、测试和快捷键冲突均提供可靠状态反馈。
- `src/App/ViewModels/ShellViewModel.cs`：清理未使用属性。
- `src/App/Services/AdvisorOverlayService.cs`：按工作区约束浮层位置。
- `src/App/Services/GlobalHotkeyService.cs`：严格解析热键并返回注册错误。

### 核心与基础设施

- `src/Core/Abstractions/BridgeInterfaces.cs`：让连接测试使用当前未保存设置。
- `src/Core/Advisor/AdvisorContracts.cs`：严格处理错误 JSON 类型。
- `src/Core/Models/GameModels.cs`：增加游戏日期的空值和范围校验。
- `src/Core/Protocol/LiveProtocol.cs`：修复增量字段缺失导致的状态丢失。
- `src/Infrastructure/AI/OpenAiCompatibleClient.cs`：HTTPS 策略、请求清洗、响应大小上限和错误处理。
- `src/Infrastructure/Configuration/BridgeConfiguration.cs`：安全默认路径、配置规范化、损坏文件恢复和数值上限。
- `src/Infrastructure/Logging/BridgeFileLoggerProvider.cs`：有界队列、轮转、异常隔离和敏感信息脱敏。
- `src/Infrastructure/Security/WindowsCredentialStore.cs`：本机凭据范围与长度约束。
- `src/Infrastructure/Services/BridgeService.cs`：请求去重、取消处理、审计轮转和事件容错。
- `src/Infrastructure/Services/LiveLogMonitor.cs`：避免并发轮询并限制单次读取量。
- `src/Infrastructure/Services/SavePreviewService.cs`：修复文件锁并限制解压读取量。

### 测试与报告

- `tests/StellarisAIBridge.Tests/MigrationCompatibilityTests.cs`：扩充为 68 项回归测试，覆盖协议、配置、网络异常、存档、并发、安全清洗和 SQLite。
- `TEST_REPORT.md`：记录九阶段验收结果、缺陷、评分和发布产物。

## 7. 未修复问题与剩余风险

确认未修复 Bug：**0**。

剩余环境相关风险：未使用用户的真实第三方模型凭据发起生产请求，避免产生费用和外部数据传输；相关成功、HTTP 500、超时、非 JSON、超大响应场景已通过可控模拟验证。真实 Stellaris 长时间游戏会话建议在发布后作为持续观察项。
