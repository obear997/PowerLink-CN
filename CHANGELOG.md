# 更新日志

本项目的版本变更记录。条目大体遵循 [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)。
发布工作流会提取与所推送 tag 匹配的章节（例如 `v0.0.1` → `## [0.0.1]`），
用作 GitHub Release 的正文。

## [Unreleased]

### 文档与仓库

- `docs/产品需求.md`：补记 v0.2.6 验收结果——REQ-007 已验收（通过）；REQ-006 部分通过（保持待验证）。
- `docs/产品需求.md`：REQ-004 验收通过（已验收）。

## [0.2.6] — 2026-12-26

### 新增

- **链接检查器「扫描子目录」选项**：链接检查器页新增「扫描子目录」复选框（默认勾选）；取消勾选后，硬链接与目录联接的扫描只处理所选文件夹的顶层内容，不进入子目录。
- **安装时可选安装目录**：新增 `PowerLink-CN-CustomSetup.cmd` / `PowerLink-CN-CustomSetup.ps1` 启动器（随 Release 发布）：双击后选择目录，再调用 `PowerLink-CN-win-Setup.exe --installto "<目录>"`；后续更新沿用所选目录。默认仍为 `%LocalAppData%\PowerLink-CN`。

### 文档与仓库

- `docs/产品需求.md` 新增 `REQ-006`：安装时允许用户选择安装目录。
- `docs/产品需求.md` 新增 `REQ-007`：链接检查器扫描时可选是否扫描子目录。

## [0.2.5] — 2026-12-26

### 修复

- **安装/更新后链接台账丢失**：`OperationHistoryStore` / `PickedSourceStore` 的默认数据路径原在
  `%LocalAppData%\PowerLink-CN`，与 Velopack 安装根目录重合，安装或更新会清掉该目录。现改到独立的
  `%LocalAppData%\PowerLink-CN-Data`，并在启动时自动复制旧路径中尚存的 `history.jsonl` / `picked.json`。

## [0.2.4] — 2026-12-26

### 变更

- **发布流水线迁移到 GitHub Actions**：新增 `.github/workflows/release.yml`（`on: push: tags: ['v*']`，
  顶层 `permissions: contents: write`，`runs-on: windows-latest`，13 个步骤与旧发布工作流等价），用
  `gh` CLI 创建 GitHub Release 并上传 `velopack-output` 的 6 个资产；删除旧发布工作流文件。
  发布说明摘录找不到 `CHANGELOG.md` 对应小节时 `Write-Error` 并 `exit 1`，不再生成空正文 Release。
- **应用内更新源改为 GitHub Releases**：`UpdateService` 的 `RepoUrl` 改为
  `https://github.com/obear997/PowerLink-CN`，更新源类型换成 `Velopack.Sources.GithubSource`；
  「打开 Releases 页面」随之指向 GitHub 的 `/releases/latest`。

### 修复

- **更新检查与「打开 Releases 页面」仍指向 Gitea**：v0.2.3 及更早的已发布构建尚未包含
  GitHub 更新源改动；本版从 main 重新构建，检查更新与「打开 Releases 页面」统一指向 GitHub Releases。

### 文档与仓库

- `AGENTS.md`、`README.md`、`docs/使用说明书.md` 中现行的发布与更新源表述同步为 GitHub；
  `docs/产品需求.md` 登记 `REQ-005`。

### 质量

- 修正 `Win32SymbolicLinkTests.PathExists_TrueForDanglingSymlink` 的错误断言：Windows 上悬空符号链接的
  `File.Exists` 返回 true，改为验证 `Win32SymbolicLink.Read` 的 `IsTargetMissing`。

## [0.2.3] — 2026-12-26

### 修复

- **管理员身份运行时点「选择文件…」闪退**：`PickerService` 改用 Win32 `IFileOpenDialog`
  （Common Item Dialog）。原先用的 WinRT `Windows.Storage.Pickers.FileOpenPicker` / `FolderPicker`
  在管理员（提权）进程中会抛 COMException（0x80004005），未处理异常导致应用直接闪退；
  新对话框在提权与非提权进程下都能正常弹出。覆盖克隆、去重、检查器、目录联接、文件连接页的
  全部 9 个选择文件 / 文件夹按钮。
- 所有 picker 调用点补 try/catch：选择失败时在状态栏显示「选择文件失败：…」提示，不再闪退。

## [0.2.2] — 2026-12-25

### 修复

- **文件连接被重复创建**：同一源文件已有有效文件连接时不再重复创建——选中源文件后页面立即显示
  「已链接」提示条（含已有连接位置）并禁用「创建」按钮；绕过界面直接请求同样被拒绝
  （`AlreadyLinked`），不建新链接、不写台账。
- **防重复判定过宽**：只有「仍指向该源文件的文件型符号链接」才算已连接；链接已被删除、被替换成
  普通文件，或已改指向别处时允许重建。
- **文件连接误报「文件连接已创建」**：修正 `CreateSymbolicLinkW` 的 P/Invoke 返回值封送——
  该 API 返回 Win32 的 `BOOLEAN`（1 字节），原先用 `UnmanagedType.Bool`（4 字节 `BOOL`）封送，
  在未提权且未开启开发者模式时会把 1314（权限不足）的 FALSE 读成 TRUE，写入台账并提示成功，
  台账核验随后显示「已删除」。修正后正确提示权限不足（请以管理员身份运行或开启开发者模式）。

### 变更

- **链接台账去重**：创建成功后清理同一源文件 / 同一链接位置的旧「文件连接」记录，台账里同一文件
  只保留一条；新记录写入成功后才清理，写入失败时保留历史、不阻塞创建。

### 质量

- 新增 `CreateFileLink_WithoutPrivilege_ThrowsInsteadOfReportingSuccess` 回归用例。

## [0.2.1] — 2026-12-24

### 变更

- **设置页「更新」下载进度**：点击「立即安装」后不再只显示一行静态文本，改为展示更新包大小、
  下载进度条与下载占比（`已下载 x MiB / y MiB（n%）`）；「有可用更新」提示附带更新包大小。

## [0.2.0] — 2026-12-23

第三个自维护版本：在 0.1.0 基础上新增「文件连接」——为单个文件创建 Windows 符号链接并记入链接台账。

### 新增

- **「文件连接」—— 单文件符号链接（REQ-004）**：左侧导航在「克隆」与「目录联接」之间新增「文件连接」页面；
  通过 `CreateSymbolicLinkW` 为单个文件创建 Windows 符号链接（可跨本地卷，开发者模式下可免提权），
  创建成功后写入链接台账（`OperationKind.FileLink`）。链接台账新增「文件连接」操作类型与筛选，
  状态核验覆盖正常 / 失效 / 已删除 / 部分损坏；CLI 支持 `history --type filelink`。

### 质量

- 新增 41 个 Core xUnit 用例（`Win32SymbolicLinkTests`、`FileLinkServiceTests`、`OperationHistoryStoreTests`
  追加）。.NET 8 SDK 下 Core 测试项目编译通过（Linux 可执行的用例通过，Windows 专属用例未验证）。

## [0.1.0] — 2026-11-28

第二个自维护版本。在 0.0.1 基础上完成「操作历史与链接台账」一期功能，并加入扫描导入、
检查器交互优化与产品更名。

### 新增

- **链接台账（操作历史，REQ-001）**：克隆 / 目录联接 / 去重 / 硬链接执行成功后自动落盘到
  `%LocalAppData%\PowerLink-CN\history.jsonl`（JSONL 追加、命名 Mutex 跨进程并发安全）。
  - 新「链接台账」页面：按操作类型 / 状态筛选、按路径关键词搜索、刷新并核验、打开源/目标目录、移除记录。
  - 状态轻量核验：目录联接 正常 / 悬空 / 已移除；克隆 正常 / 部分损坏 / 已移除；去重作审计展示。
  - 「失效 / 已删除」红色徽标；源/目标路径不存在时对应「打开」按钮置灰。
- **扫描导入：目录联接一键加入台账（REQ-002）**：检查器目录联接每行「加入台账」，按
  `(operation, target)` 去重、零磁盘改动、支持悬空联接导入；已在台账时显示「已在台账」。
- **检查器交互优化（REQ-003）**：目录联接「修复…」按钮更名为「更改目标」（语义更准确，
  去掉省略号）；扫描结果为空的面板默认收起。

### 变更

- **产品更名 PowerLink → PowerLink-CN**：窗口标题、Appx 显示名、右键菜单/处理器描述、
  Velopack `packId`/`packTitle`（产物名 `PowerLink-CN-*`）、数据目录、自动更新源、
  README/文档与仓库地址（GitHub 与 Gitea 均更名）同步；不影响内部命名空间/程序集/CLSID。
- **全量中文化**：Core 异常信息、CLI 输出与命令描述统一为简体中文。

### 文档与仓库

- README 截图区补充「链接台账」页并修正徽章链接；`docs/产品需求.md` 回填 REQ-001/002/003
  验收结论，术语统一为「链接台账」「部分损坏」。

### 质量

- Core 测试 127 通过 / 0 失败（新增 `OperationHistoryStore.Exists` 等用例）。

## [0.0.1] — 2026-11-20

首个自维护版本，基于上游 [dawidope/PowerLink](https://github.com/dawidope/PowerLink)
**v0.5.2**（2026-06-17，提交 `3d77ea0`）。上游的硬链接去重、目录克隆、目录联接、
链接检查、资源管理器集成与 CLI 等功能全部保留，并在此基础上做了以下改动。

### 新增

- **界面中文化。** WinUI 页面、ViewModel 状态文案、服务提示，以及原生 shell
  扩展的右键菜单和错误信息全部改为简体中文；应用默认语言设为 `zh-CN`。
- **Gitea 发布流水线。** 用 `.gitea/workflows/release.yml` 替换原 GitHub Actions
  工作流，通过 Gitea REST API 创建 Release 并上传 `Setup.exe` / `Portable.zip` /
  `.nupkg` 等产物；应用内更新源改为 Velopack `GiteaSource`。
- **窗口尺寸固定。** 主窗口默认以 1200×800 逻辑像素打开，并限制最小尺寸
  （按显示器 DPI 缩放），避免在不同显示器和缩放下窗口过小。

### 修复

- **中文系统下 ShellExt 编译失败。** C++ 源文件是无 BOM 的 UTF-8 且含中文字面量，
  未加 `/utf-8` 时 MSVC 按系统代码页（CP936）解析会报 C2001「常量中有换行符」；
  已为 ShellExt 工程添加 `/utf-8` 编译选项。
- **本地打包发现的前置问题。**
  - 增加 `-p:SkipShellExt=true`，使没有 VS C++ 工具链时也能构建并打包应用。
  - CI 改用 .NET 9 SDK：ViewModel 使用 C# 13 partial properties，
    .NET 8 SDK 的 Roslyn 会报 CS9248。
  - `vpk pack` 显式传入 `--runtime win-x64` 和 `--icon`，避免默认按 x86 打包、
    安装到 Program Files (x86)。

### 文档与仓库

- README 与 CHANGELOG 中文化，并在 README 中补充项目来源与上游版本说明。
- 新增 `AGENTS.md` / `CLAUDE.md` 项目开发规范。
- `.gitignore` 忽略 `velopack-output/` 和本地 `.tools/` 目录。
