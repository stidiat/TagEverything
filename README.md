# TagEverything

让每一份收藏，都有迹可循。

TagEverything 是一款 Windows 本地文件库工具。将图片、视频、文档等文件收入库中，通过标签、文件名和组合筛选查找内容，也可以在导入时核对重复文件、恢复误删文件，以及备份文件记录和标签。

应用采用 WPF 构建界面，使用 SQLite 保存文件记录、标签和预览。文件保存在你选择的库文件夹中。

## 功能概览

| 功能 | 说明 |
| --- | --- |
| 文件导入 | 支持文件选择、拖拽导入和批量导入，可统一添加标签，也可逐个确认 |
| 标签整理 | 为单个或多个文件编辑标签，支持标签重命名与合并 |
| 搜索与筛选 | 组合文件名、多个标签、文件类型、大小范围和创建日期进行查找 |
| 文件浏览 | 提供卡片与列表视图；列表支持字段排序，搜索结果每页显示 100 个文件 |
| 重复核对 | 使用 SHA-256 检查完全重复，使用画面特征提示相似图片或视频 |
| 文件同步 | 跟踪库内文件变化、文件与目录重命名，保留缺失文件的记录和标签 |
| 回收站 | 按文件展示最近删除的内容，保留 30 天，支持单个和多选恢复 |
| 备份与迁移 | 创建和恢复 `.tagbackup` 备份，导出 JSON 文件标签清单，切换不同文件库 |

## 开始使用

### 运行环境

- Windows x64。
- .NET 9 Desktop Runtime（x64）。当前发布方式不内置 .NET 运行时，安装器会检查所需运行时。
- 视频信息和画面采样需要 `ffmpeg.exe`、`ffprobe.exe`；组件准备方式见下文。

### 安装与首次启动

1. 运行 `TagEverything-V<版本>-Win-x64.exe` 安装包，或启动完整发布目录中的 `TagEverything.exe`。
2. 首次启动时，选择一个可读写的文件夹作为文件库。
3. 点击右上角“导入文件”，或将文件拖入窗口。
4. 添加标签并确认导入，随后即可在文件库中搜索和浏览。

库内文件和数据库会保存在所选文件夹中；应用配置保存在 `%LocalAppData%\TagEverything\settings.json`。

### 从源码运行

安装 .NET 9 SDK，在仓库根目录使用 PowerShell 执行：

```powershell
dotnet restore .\TagEverything.sln
dotnet run --project .\TagEverything.UI\TagEverything.UI.csproj
```

也可以在启动时指定库文件夹：

```powershell
dotnet run --project .\TagEverything.UI\TagEverything.UI.csproj -- "D:\MyLibrary"
```

修改代码后，关闭正在运行的应用，再运行命令查看更新，避免构建文件被进程占用。

## 日常操作

### 导入文件

点击“导入文件”可选择一个或多个文件，也可以将文件拖入主窗口。

普通导入会复制文件到库文件夹，并生成避免重名的保存名称；界面保留文件的原始名称。源文件会继续留在原位置。

选择多个文件时，可以统一设置标签后批量导入，也可以勾选“逐个查看普通文件详情”分别调整。重复项仍会单独显示比较窗口。底部提供导入进度、取消和失败重试，重试会保留原先设置的统一标签与导入方式。

如果直接通过资源管理器将文件放入库目录，应用会将其列为“待入库”。通过“待入库”确认后，文件在原位置建立管理记录。

### 添加和整理标签

- 导入时输入标签，以空格或英文逗号分隔；单文件标签输入框也支持按 Enter 确认。
- 右键文件选择“编辑标签”，可添加或移除标签。
- 多选文件后编辑标签，可统一添加标签，或移除这些文件共有的标签。
- 打开左侧“标签管理”，可以重命名标签；改为已有标签名称时会合并文件关联。

主列表支持 Ctrl、Shift 多选，也可以在空白区域拖出选框。双击文件会使用系统默认程序打开。

### 搜索与组合筛选

搜索框支持输入文件名，也可以选择标签提示或输入 `#标签名`。标签后输入空格、英文逗号或按 Enter，可将其加入标签筛选。

| 查找方式 | 示例或操作 |
| --- | --- |
| 文件名 | 输入 `旅行`，查找文件名中包含该词的文件 |
| 标签 | 输入 `#旅行` 并确认，或点击侧栏中的标签 |
| 多个标签 | 添加多个标签，查找同时具有这些标签的文件 |
| 标签与文件名 | 添加“旅行”标签，再输入 `海边`，进一步缩小范围 |
| 清除条件 | 点击“清空筛选”，重置搜索、标签和更多筛选条件 |

展开“更多筛选”可设置以下条件，点击“应用筛选”后生效：

- **文件类型**：根据当前库已有扩展名生成列表，统一大写并去重；始终提供“全部类型”，有对应文件时显示“无扩展名”。也可以手动输入扩展名。
- **大小范围**：设置最小、最大大小，单位为 MB，留空表示不限。
- **创建日期**：设置开始、结束日期，按本地日期筛选，包含结束当天。

这些条件可以与文件名、标签同时使用。文件类型列表在后台查询并缓存，随库内文件变化或切换文件库更新。

列表视图可按文件名、大小、文件类型和创建时间排序。排序作用于整个搜索结果，再进行分页；切换排序会回到第一页。应用退出时会保存主列表的视图和排序设置。

### 文件变化、刷新与缺失记录

应用会监控库内的文件变化，并同步文件、目录重命名和内容修改。找不到文件时，会保留原记录与标签并标记为缺失。

| 操作 | 用途 |
| --- | --- |
| 刷新按钮 | 重新核对库内变化，只重新分析发生变化的文件 |
| 深度核对 | 重新计算全部文件的哈希、预览和视频特征；侧栏显示进度并支持取消 |
| 重新关联缺失文件 | 右键缺失记录，选择库内内容相同的文件，核验通过后重新关联 |

重新关联会检查 SHA-256。移除缺失记录时，会删除其管理记录和标签关联。

### 重复与相似文件

导入时，应用先通过 SHA-256 检查完全重复。对具有画面特征的图片、视频，还会检查视觉相似度并显示比较窗口，由你决定是否继续导入。

视频在时长的 10%、50%、90% 位置采样三帧。默认相似阈值为 10，可在“设置”中调整，数值越小越严格。比较窗口支持标记“误报，不再提示此对文件”；完全重复检查仍然生效。

### 回收站

删除的文件、原文件记录和标签会保留 30 天。打开左侧“回收站”，可以查看：

| 字段 | 含义 |
| --- | --- |
| 文件名 | 删除前的文件名称 |
| 原路径 | 文件在库内的相对路径 |
| 大小 | 删除时记录的文件大小 |
| 删除时间 | 本地时间显示的删除时间 |
| 清除时间 | 删除时间后 30 天，对应保留期结束时间 |

每个文件单独一行。点击表头可切换升序、降序，排序覆盖整个回收站；每页显示 50 个文件。

选中文件后点击“恢复选中文件”，文件和标签会一并恢复。按住 Ctrl 或 Shift 可多选，也可以选择同一次删除中的部分文件恢复。未选中文件继续保留在回收站，单个文件恢复失败时会继续处理其他选中文件并汇总失败原因。

恢复不会覆盖已有文件，原路径被占用时会提示冲突。保留期结束后，后台清理任务会分批清除过期内容；“清除时间”表示保留期截止时间，实际清理在后台任务运行时进行。

## 备份、迁移和切换库

在左侧“设置”中，可以更改库路径、调整相似阈值，以及执行备份和标签导出。

### 备份包含什么

| 内容 | `.tagbackup` 是否包含 |
| --- | --- |
| 文件记录、标签和关联 | 包含 |
| 数据库中保存的预览和媒体信息 | 包含 |
| 相似文件误报记录 | 包含 |
| 实际文件内容 | 不包含，需要另行复制或备份 |
| 回收站内容 | 不包含 |
| 当前用户的应用配置 | 不包含，单独保存在 LocalAppData |

“导出标签清单”会生成 JSON，包含文件名称、相对路径、哈希、大小、缺失状态和标签等信息，适合查阅或交给其他工具处理。该清单不能替代库备份。

### 恢复备份

选择 `.tagbackup` 后，应用会显示备份来源、时间，以及当前实际文件内容匹配、不同、缺失或无法核验的数量。

确认恢复后会再次核验内容，并替换当前文件记录和标签。内容匹配的文件重新建立关联，其余保留为缺失记录。恢复前会自动备份当前状态，保存在 `TagEverythingData\.backups`，可用于撤回本次恢复。

备份和恢复准备阶段提供进度与取消；恢复提交或回滚期间会等待操作完成。

### 迁移或切换文件库

“设置 → 更改路径”用于打开另一个库文件夹，也可以选择新文件夹创建库；该操作不会搬迁原库的实际文件。

迁移现有库时，先关闭应用，将整个库文件夹连同 `TagEverythingData` 一起复制到目标位置，再打开新位置。若采用 `.tagbackup` 恢复方式，还需要另行复制实际文件，并保持库内相对路径对应。

安装器会注册 `.library` 文件关联。启动参数也接受 `.library` 文件：空文件指向其所在目录；文件内容可以是库目录路径，或包含 `LibraryPath` 的 JSON。相对路径以 `.library` 文件所在目录为基准。

## 数据位置

库文件夹的大致结构如下，部分内部目录会在使用对应功能后创建：

```text
MyLibrary/
├─ photo_<唯一标识>.jpg       # 普通导入的文件
├─ existing-folder/          # 也可包含原地纳管的文件
└─ TagEverythingData/
   ├─ library.db             # SQLite 数据库，包含记录、标签及保存的预览
   ├─ similarity-feedback.json
   ├─ .operations/           # 进行中操作的日志与暂存
   ├─ .recycle/              # 回收清单和列表摘要
   ├─ .trash/                # 回收文件内容
   ├─ .backups/              # 恢复前自动生成的备份
   └─ recovered/             # 操作恢复时保留下来的待检查文件
```

用户配置和自动下载的视频组件位于：

```text
%LocalAppData%\TagEverything\settings.json
%LocalAppData%\TagEverything\ffmpeg\
```

应用打开文件库时，会通过操作日志处理未完成的导入、删除和恢复。如果出现“库恢复报告”，可按报告检查 `recovered` 中保留的文件。存在待处理操作时，部分写入功能会暂停，修复文件访问问题后重新打开库重试。

运行期间请通过应用操作回收站和内部数据，避免手动修改 `TagEverythingData` 中的日志或清单。

## 视频组件与预览

视频处理会依次查找以下位置中的完整 FFmpeg 组件对：

1. 程序目录下的 `bin` 文件夹。
2. 程序所在目录。
3. `%LocalAppData%\TagEverything\ffmpeg` 缓存目录。

找不到组件时，应用会尝试联网下载。离线使用可将 `ffmpeg.exe` 和 `ffprobe.exe` 一起放入上述位置，发布版推荐使用 `bin` 目录。

图片预览由 Magick.NET 生成，视频预览由 FFmpeg 提取。已有预览不可用时，界面尝试使用 Windows 系统缩略图或文件类型图标。视频组件不可用时仍可导入文件，但对应媒体信息和画面特征可能无法生成；组件准备好后可使用“深度核对”重新生成。

## 开发与验证

### 项目结构

| 路径 | 职责 |
| --- | --- |
| `TagEverything.UI` | WPF 界面、视图模型、应用配置和系统预览 |
| `TagEverything.Core` | SQLite 数据访问、导入、搜索、重复检测、文件同步、回收站和备份 |
| `TagEverything.Tests` | 基于 xUnit 的核心逻辑与集成测试 |
| `TagEverything.UI.SmokeTests` | 使用真实 WPF 窗口的界面冒烟测试 |
| `TagEverything.Benchmarks` | 合成数据下的目录查询和相似候选测量 |
| `scripts` | 运行时检查、发布包验证与安装器构建验证 |
| `docs` | 历史发布说明和性能测量记录 |

主要技术包括 .NET 9、WPF、MaterialDesignThemes、CommunityToolkit.Mvvm、Entity Framework Core、SQLite、Magick.NET 和 Xabe.FFmpeg。安装器使用 Inno Setup 6。

### 构建与测试

以下命令均在仓库根目录执行：

```powershell
dotnet build .\TagEverything.sln -c Release
dotnet test .\TagEverything.Tests\TagEverything.Tests.csproj -c Release --no-build
dotnet run --project .\TagEverything.UI.SmokeTests -c Release --no-build
```

界面冒烟测试需要 Windows 桌面会话。测试使用临时文件库，覆盖筛选与全局排序、动态扩展名、多选操作、标签管理、回收站逐文件恢复、备份恢复和切换库等流程。

保存界面测试截图：

```powershell
dotnet run --project .\TagEverything.UI.SmokeTests -c Release --no-build -- --screenshots
```

截图输出到 `%TEMP%\TagEverything-QA`。

包含真实视频解码的冒烟测试，需要将环境变量设为同时包含两个 FFmpeg 可执行文件的目录：

```powershell
$env:TAGEVERYTHING_FFMPEG_DIR = "C:\Tools\ffmpeg\bin"
dotnet run --project .\TagEverything.UI.SmokeTests -c Release --no-build -- --media
```

依赖审计：

```powershell
dotnet restore .\TagEverything.sln --force -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905
```

### 性能测量

```powershell
dotnet run --project .\TagEverything.Benchmarks -c Release -- 10000 .\artifacts\performance.json
dotnet run --project .\TagEverything.Benchmarks -c Release -- 100000 .\artifacts\performance-mixed.json --mixed
```

测量使用临时合成数据库，记录目录查询耗时、分配量，以及混合数据集下的相似候选比较耗时，不包含界面渲染、实际媒体解码和建库时间。

历史测量见 [查询基线](docs/performance-baseline.json)、[混合库测量](docs/performance-large-library-after.json) 和 [标签导出测量](docs/performance-export-after.json)。结果反映对应数据集与运行环境。

## 发布与安装器

### 生成发布目录

```powershell
.\build.ps1
.\scripts\test-publish.ps1
```

`build.ps1` 会重建仓库下的 `publish` 目录，以 Release、`win-x64`、依赖外部运行时的方式发布，并将辅助文件整理到 `bin`。

| 输出 | 内容 |
| --- | --- |
| `publish\TagEverything.exe` | 主程序 |
| `publish\bin\` | 辅助依赖及资源 |
| `publish\release-info.json` | 版本、构建时间、Git 修订号、未提交状态及主程序 SHA-256 |

运行或分发时保留整个发布目录。`test-publish.ps1` 会使用临时文件库验证发布程序的启动、数据库初始化和正常退出。

### 编译安装器

准备好发布目录并安装 Inno Setup 6 后执行：

```powershell
.\scripts\build-installer.ps1
```

脚本从 `Directory.Build.props` 读取版本，在 `Installer` 目录输出安装包和 `SHA256SUMS.txt`。若编译器未安装在默认位置，可使用 `-CompilerPath` 指定 `ISCC.exe`。

同时运行安装、启动和卸载验证：

```powershell
.\scripts\build-installer.ps1 -SmokeTest
```

冒烟模式额外编译隔离安装器，不注册文件关联和全局卸载项。发布与安装测试会备份并还原当前用户的应用配置。

[Windows CI](.github/workflows/windows.yml) 包含依赖审计、构建、核心测试、WPF 与视频冒烟测试、目录查询测量、发布包启动以及安装卸载验证。历史版本变更见 [发布说明](docs/RELEASE_NOTES.md)；当前使用方式以本 README 为准。
