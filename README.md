# NHLauncher

NHLauncher 是基于 **Avalonia UI + .NET 8** 的桌面应用启动器，配合 **LauncherPacker** 发布工具和 **LauncherPackerUploadReceiver** 服务端，提供应用分发、文件级增量更新、修复、账户授权与启动器自更新功能。

> 当前主要面向 **Windows 桌面端**。仓库包含 Android、iOS、Browser 入口项目，但不能据此视为已完成这些平台的适配；桌面启动、自更新和打开目录等逻辑包含 Windows 专用行为。发布工具使用 WPF，仅面向 Windows。

## 功能概览

- **多项目管理**：保存应用配置，从服务端获取账户已获授权的项目，启动本地程序。
- **文件级增量更新**：根据 `manifest.json` 的版本、文件路径和 SHA-256 摘要识别变化文件；不是二进制差分补丁。
- **修复下载**：以远程完整清单检查文件，已存在且大小、摘要一致的文件会跳过。
- **下载进度**：支持并发下载、取消和按字节断点续传。
- **账户与权限**：登录、会话验证、登出；通过发布工具注册用户、授予项目访问权限。
- **两种下载来源**：通过带会话的 API 下载，或使用单独部署的静态资源/CDN 地址。
- **启动器自更新**：下载更新后调用独立更新程序覆盖文件并重新启动。
- **发布工具**：保存 `.packerproj` 配置、生成清单、上传差异文件及清单、设置项目免费访问标记。

## 仓库结构

```text
NHLauncher/
├─ NHLauncher.sln                  # 主解决方案
├─ Directory.Packages.props        # NuGet 集中版本管理
├─ NHLauncher/                     # Avalonia 视图、ViewModel 与配置管理
├─ NHLauncher.Desktop/             # 桌面入口、单实例机制、随包更新程序
├─ NHLauncher.Updater/             # 独立文件覆盖与重启工具
├─ LauncherHotupdate/              # 清单生成、下载、更新、账户通信
├─ Launcher.Shared/                # 共享数据模型与密码处理
├─ LauncherPacker/                 # WPF 发布与用户管理工具
├─ LauncherPackerUploadReceiver/   # ASP.NET Core API、数据库模型及迁移
├─ NHLauncher.Android/            # Android 入口项目
├─ NHLauncher.iOS/                # iOS 入口项目
├─ NHLauncher.Browser/            # Browser 入口项目
└─ .github/workflows/avalonia.yml  # 标签触发的构建与发布流程
```

主要项目使用 .NET 8；`LauncherHotupdate` 和 `Launcher.Shared` 目标为 `netstandard2.1`。当前集中配置中的 Avalonia 版本为 `11.2.7`，CommunityToolkit.Mvvm 为 `8.4.0`，Newtonsoft.Json 为 `13.0.4`。具体依赖以 `Directory.Packages.props` 和各项目文件为准。

## 构建与运行

### 开发环境

- Windows 开发环境及 .NET 8 SDK。
- 可访问项目所需的 NuGet 包源。
- 若需要完整更新服务：另行准备 MySQL 数据库。
- 仅构建桌面端时，无需安装 Android、iOS 或 WebAssembly 工作负载。

以下命令均从**仓库根目录**执行。建议按项目构建，避免主解决方案中的移动端/浏览器项目引入额外工作负载要求。

```powershell
# 桌面启动器
dotnet restore .\NHLauncher.Desktop\NHLauncher.Desktop.csproj
dotnet build .\NHLauncher.Desktop\NHLauncher.Desktop.csproj -c Release
dotnet run --project .\NHLauncher.Desktop\NHLauncher.Desktop.csproj

# 热更新回归测试
dotnet test .\LauncherHotupdate.Tests\LauncherHotupdate.Tests.csproj -c Release

# 发布工具（Windows / WPF）
dotnet run --project .\LauncherPacker\LauncherPacker.csproj

# 服务端：先完成下文的配置和数据库初始化
dotnet run --project .\LauncherPackerUploadReceiver\LauncherPackerUploadReceiver.csproj --no-launch-profile
```

> 下载、修复、启动及打开文件夹统一使用启动器可执行文件所在目录下的 `Games/{RemotePath}`。更改快捷方式的工作目录不会改变安装位置。若旧版本曾把应用下载到其他工作目录，请先确认文件位置，升级不会自动移动旧文件。

## 快速搭建完整更新流程

### 1. 配置服务端

编辑 `LauncherPackerUploadReceiver/appsettings.json`。以下是本地联调示例，请将占位值替换为自己的配置：

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "UploadSettings": {
    "ApiKey": "REPLACE_WITH_YOUR_ADMIN_API_KEY"
  },
  "ConnectionStrings": {
    "DefaultConnection": "Server=127.0.0.1;Database=launcherdb;User=launcher_user;Password=REPLACE_WITH_DB_PASSWORD;Charset=utf8mb4;"
  },
  "AllowedHosts": "*",
  "HostSettings": {
    "Urls": "http://127.0.0.1:5001"
  }
}
```

- `UploadSettings.ApiKey`：管理密钥，用于上传、注册用户和授权，不应分发给普通启动器用户。
- `ConnectionStrings.DefaultConnection`：运行时 MySQL 连接字符串。
- `HostSettings.Urls`：监听地址。示例仅供本机访问；对外部署时另行设置监听地址、代理和访问控制。
- `Program.cs` 当前明确配置 MySQL 服务版本为 **5.7.44**；使用其他版本时需要同步核对该配置。
- `--no-launch-profile` 可避免开发启动配置中的 `5029` / `7167` 端口干扰联调；最终监听地址以服务端启动日志为准。

### 2. 初始化数据库

仓库包含 EF Core 迁移，但服务启动时**不会自动执行迁移**。

**执行前先备份目标数据库并核对实例和库名。** 设计时工厂 `LauncherDbContextFactory` 从 `appsettings.json` 读取 `ConnectionStrings.DefaultConnection`，环境变量 `ConnectionStrings__DefaultConnection` 优先。未配置时使用本机 `127.0.0.1` 的 `launcherdb` 作为后备。请给迁移进程显式指定目标连接。

配置正确后，使用与项目 EF Core 8 匹配的 `dotnet-ef` 工具执行：

```powershell
# 仅在尚未安装工具时执行
dotnet tool install --global dotnet-ef --version 8.0.25

dotnet ef database update --project .\LauncherPackerUploadReceiver\LauncherPackerUploadReceiver.csproj --startup-project .\LauncherPackerUploadReceiver\LauncherPackerUploadReceiver.csproj
```

升级现有服务端时，按顺序应用 `20261226170146_ProjectGrants`、`20261226181131_ChannelActivity` 和 `20261226183547_ManagementAudit` 迁移。已应用过的迁移无需重复执行。新表分别记录授权、每日渠道使用计数和管理日志，旧版永久授权仍可读取。迁移完成后再将新版服务接入正式流量。

之后启动服务端。统一接口为 `POST /HotUpdate`；Development 环境下启用 `/swagger`。

### 3. 配置发布工具

在 **LauncherPacker 可执行文件所在目录**创建或修改 `LauncherPackerSetting.json`：

```json
{
  "baseURL": "http://127.0.0.1:5001/",
  "hotUpdateApi": "http://127.0.0.1:5001/HotUpdate",
  "apiKey": "REPLACE_WITH_YOUR_ADMIN_API_KEY"
}
```

`hotUpdateApi` 必须是完整 API 地址，`apiKey` 必须与服务端一致。当前上传、注册和授权逻辑读取的是 `hotUpdateApi` 与 `apiKey`；`baseURL` 是保留的配置字段。

若配置文件不存在，工具会生成占位配置，需修改后再使用。

### 4. 发布应用并授权用户

1. 准备独立的发布目录，例如其中包含 `MyGame.exe`、依赖文件和可选的 `MyGame.png`。
2. 在 LauncherPacker 中新建或打开 `.packerproj`，选择发布目录。
3. 将远程路径设为 `MyGame/Win`。这里是**相对目录，不是 URL**。
4. 根据需要设置免费访问标记，生成 Manifest，再执行上传。发布工具会先检查差异文件是否存在、大小是否与清单一致，再依次上传文件，最后上传清单。生成清单后若修改了内容，请重新生成，即使文件大小未变也一样。
5. 使用工具中的注册功能创建用户。
6. 在授权面板为该用户授予或撤销项目权限。项目名唯一时可填 `MyGame`，多个渠道同名时填写完整路径，例如 `MyGame/Win`。批量操作使用 `|` 分隔，任一项不明确时整批取消。

服务端根据远程路径的首段生成项目名称。因此，示例中的项目名称是 `MyGame`，远程路径是 `MyGame/Win`。

登录后，应用列表同时显示免费项目和当前账号已获授权的项目。下载仍需登录。只调整免费标记时，在发布工具中点击上传即可同步访问设置，无需重新上传应用文件。此功能需要先升级服务端。

在发布工具中选择项目并打开“版本历史”，可查看当前版本并选择需要恢复的版本。恢复操作会将旧内容重新发布为递增的新版本，不修改当前访问权限。若列表加载后已有新版本上线，请重新打开菜单确认。API 下载会固定到开始下载时的清单版本，CDN 需独立同步。

### 5. 配置并启动客户端

在 **NHLauncher.Desktop 可执行文件所在目录**创建 `launcher_endpoint.txt`，内容为单行 API 地址：

```text
http://127.0.0.1:5001/HotUpdate
```

若文件不存在，程序会创建默认值 `http://localhost:5000/Hotupdate`，与仓库服务端的默认 `5001` 端口不同，联调前请主动统一。

登录后可用“刷新应用”重新获取授权。云端项目使用服务地址和项目 ID 区分来源，同名渠道可同时显示，默认程序名仍使用原始项目名。退出登录会隐藏云端快捷方式，不会卸载应用。手动添加的项目和无法判断来源的旧配置按本地项目保留，仍可离线启动。云端项目移除快捷方式后，下一次同步会按授权重新添加。

## 客户端配置与目录

### 文件说明

| 文件 | 位置与用途 |
| --- | --- |
| `launcher_endpoint.txt` | 启动器目录；登录、会话验证及项目列表接口 |
| `setting.json` | 启动器目录；应用配置数组，程序自动保存 |
| `launcherSetting.template.json` | 启动器目录；可选的新建项目默认模板，内容为单个配置对象 |
| `updater.json` | 启动器目录；启动器自身的更新配置，内容为单个配置对象 |
| `manifest.json` | 应用目录或启动器目录；对应程序的本地版本清单 |
| `auth.json` | Windows 下位于 `%APPDATA%/NHLauncher/`；缓存用户名和会话令牌 |
| `update_error.log` | 启动器目录；独立更新程序文件操作失败时写入 |

`setting.json` 示例：

```json
[
  {
    "ProjectId": "MyGame",
    "Platform": "Win",
    "AppName": "MyGame.exe",
    "UseCdn": false,
    "ServerBaseUrl": "http://127.0.0.1:8080",
    "API": "http://127.0.0.1:5001/HotUpdate",
    "RemotePath": "MyGame/Win"
  }
]
```

| 字段 | 说明 |
| --- | --- |
| `ProjectId` | 项目标识；默认可执行文件名和图标名由此派生 |
| `Platform` | 平台标记，默认 `Win`；不会自动拼入本地路径 |
| `AppName` | 要启动的程序文件名，默认 `{ProjectId}.exe` |
| `UseCdn` | `false` 使用 API 下载；`true` 使用静态地址下载文件 |
| `ServerBaseUrl` | 静态资源根地址，仅用于 CDN 下载分支 |
| `API` | 项目的清单及 API 下载接口，应与登录服务配置协调一致 |
| `RemotePath` | 远程相对目录；本地目录实际为 `Games/{RemotePath}` |

`LocalPath`、`ManifestFile` 是代码计算的属性，无需写入配置。`AppIcon` 由代码固定为 `{ProjectId}.png`。

使用示例配置、并从启动器目录运行时，目录布局如下：

```text
launcher/
├─ NHLauncher.Desktop.exe
├─ NHLauncher.Updater.exe
├─ launcher_endpoint.txt
├─ setting.json
├─ updater.json                  # 需要自更新时提供
├─ manifest.json                 # 启动器自身清单
└─ Games/
   └─ MyGame/
      └─ Win/
         ├─ MyGame.exe
         ├─ MyGame.png
         ├─ manifest.json
         └─ ...
```

### 下载队列

下载时可切换到其他应用并点击“加入下载队列”，右键“修复”也可排队。应用按顺序处理，相同或互相包含的安装目录只允许一个任务。打开“下载队列”可置顶、移除或清空等待项。取消当前任务或单个任务失败后会继续处理下一项。

每个任务开始时重新检查登录状态并获取清单。等待列表只保留到退出启动器，已写入的下载分片可在下次继续安装时复用。

### 强制与可选更新

发布新版本时可勾选“本次强制更新”。服务端将本次版本记为最低启动版本，以后发布可选更新会沿用这个下限。管理页可以把当前版本设为最低版本，或明确取消全部限制。切换操作会核对当前版本号。

新版启动器会在启动前重新检查云端应用。低于下限时只提供“必须更新”，其他有更新的用户可以选择“启动旧版”。安装中断时仍须先完成安装。旧客户端不会执行新增的启动检查，请先升级启动器和服务端。

### 云端应用离线启动

在管理页的“应用资料与公告”按渠道设置 0 到 168 小时。默认 0，每次启动需要在线确认。开启后，Windows 启动器成功读取授权清单时更新离线期限，取配置时长、登录会话和限时授权中最早的到期时间。

Windows 客户端通过当前系统用户的数据保护机制保存离线记录，限定登录会话、服务地址、账号、项目、目录和主程序。连接失败时只恢复已安装且达到最低版本的应用，安装中断时禁止启动。注销、明确拒绝访问或联网刷新后已失去授权时作废。离线期间无法即时获知撤权或新的强制更新，直到下次在线校验或期限届满。手动添加的本地项目沿用原有启动方式。这些规则只控制启动器，不限制直接运行本地程序。

### 灰度发布

首次发布保持 100%。后续在发布工具填写本次比例（0 到 100 的整数）。服务端按账号和渠道固定分组，未命中者继续获取上次全量版本的清单、文件和最低版本要求。0% 仅管理员能查看新清单。发布工具每次成功后恢复为 100%。

管理页可以逐步扩大到 100%，出现问题时请回滚到稳定版本。进行中的灰度须先完成或回滚才能发布下一版。免费状态仍是渠道级设置。灰度期间新版客户端自动走 API 固定版本下载，全量后请同步 CDN。共用电脑切换到未入组账号时，已装的灰度版须先恢复稳定版才能启动。

### 移除快捷方式与卸载

右键应用可选择“移除快捷方式（保留文件）”或“卸载应用”。卸载前会显示应用名和安装目录，确认后只删除与本地安装清单大小、摘要均一致的原始文件，保留快捷方式、用户新增或修改的文件以及链接指向的内容。清单缺失、损坏或安装目录与列表中其他应用重叠时会停止卸载。

如果文件被占用，请关闭应用后重试。卸载中断或修改过的主程序被保留时，启动前需重新完成安装。重新安装会按发布清单恢复同名文件，需要保留自定义内容时请先备份。

### 服务端文件位置与 CDN

服务端文件根目录为 **ContentRootPath 的父目录**，然后拼接请求的 `targetPath`。例如服务内容根目录为 `/srv/launcher/api`，上传路径为 `MyGame/Win`，实际文件存放在 `/srv/launcher/MyGame/Win`。

上传的应用文件保存在项目目录下的 `.nh-releases/objects`，按 SHA-256 去重。上传普通文件只会暂存内容。提交根清单时，服务端检查版本递增、路径、摘要和长度，所有文件齐备后才切换 `manifest.json`。旧版清单和原目录仍可读取，首次增量发布会导入新清单继续引用的旧文件。请保留原目录和 `.nh-releases` 的备份。

默认不自动清理。全权管理员可在管理页选择至少保留的历史版本数（1 到 100，默认 5），先预览版本和回收空间，再确认永久删除。当前版、灰度稳定版、最近 24 小时的清单及对象、服务进程最近一小时内读取的历史下载版本和所有保留清单引用的对象受保护。预览后范围变化须重新确认。清理不触及旧版原始文件。删除的版本将无法回滚，长时间暂停的客户端可能需要改用最新版本重新校验。

API 按生效清单解析文件并流式返回。CDN 需要单独按发布产物的原相对路径同步，不能把服务端对象目录直接用作静态镜像。静态服务需要提供以下地址对应的文件。

```text
{ServerBaseUrl}/{RemotePath}/{File.Path}
```

即使开启 CDN，远程清单仍通过 `API` 获取。不要将受限项目直接映射成无访问控制的公开静态目录。

## 清单与更新行为

`manifest.json` 使用以下结构（摘要仅为格式占位，实际清单请使用工具生成）：

```json
{
  "Version": "20260916-120000",
  "Files": [
    {
      "Path": "MyGame.exe",
      "Size": 1024,
      "Hash": "REPLACE_WITH_SHA256_HEX"
    }
  ]
}
```

- `Version` 格式必须为 `yyyyMMdd-HHmmss`，由生成清单时的本地时间产生。
- `Path` 相对发布目录，生成时统一使用 `/`；`Size` 单位为字节；`Hash` 为 SHA-256 十六进制摘要。
- 普通更新只有在远程清单版本时间晚于本地时才比较文件。内容改变但版本未变，不会按普通更新下载。
- 修复模式不依赖本地清单筛选，而是检查远程清单列出的全部文件，仍可跳过本地已匹配的文件。
- 取消或断网时会保留安装目录 `.nhlauncher.parts` 下的分片。重试只复用路径、大小和 SHA-256 一致的分片，最终整文件校验通过后才替换原文件。此目录由启动器保留，不参与打包。退出启动器后可手动删除不再需要的分片。
- 新版 API 支持按字节偏移续传，静态站点需支持 HTTP Range。旧服务返回完整文件时会从头写入。分段范围错误或拼接后摘要不符时，客户端最多自动重试一次完整下载。
- 仅删除文件也会发布清单。客户端只清理旧清单已登记、内容与原始摘要一致且未经过链接的旧文件。自行添加或修改的文件会保留。
- 下载开始后会写入 `.nhlauncher.pending`。取消或异常退出时，即使主程序已经存在，客户端也会显示“继续安装”，重新核对全部文件后再允许启动。此文件名由启动器保留。
- 清单生成器递归扫描目录，跳过清单输出文件本身，保留子目录中的同名文件。请勿将用户配置、令牌、密钥或无关文件放入待发布目录。

## 启动器自更新

将启动器发布目录作为单独项目上传，例如远程路径 `NHLauncher/Win`。在客户端目录放置 `updater.json`：

```json
{
  "ProjectId": "NHLauncher",
  "Platform": "Win",
  "AppName": "NHLauncher.Desktop.exe",
  "UseCdn": false,
  "ServerBaseUrl": "http://127.0.0.1:8080",
  "API": "http://127.0.0.1:5001/HotUpdate",
  "RemotePath": "NHLauncher/Win"
}
```

为客户端账户配置相应项目访问权限后，在设置界面检查更新。更新流程为：

1. 读取启动器目录的本地清单并获取远程清单。
2. 下载到 `Games/NHLauncher/Win`，保留安装目录中的原清单。选择稍后重启时，下次检查更新会重新校验暂存文件，只补下载缺失或损坏的文件。
3. 用户确认重启后，启动器按本次清单组装独立安装目录，再启动 `NHLauncher.Updater.exe` 并退出。启动更新器失败时，已下载的文件会放回暂存目录供重试。
4. 更新程序等待退出后复制文件、清理临时更新目录，再启动 `NHLauncher.Desktop.exe`。

注意：

- 当前重启的主程序名在代码中固定为 `NHLauncher.Desktop.exe`，不能仅通过修改 `AppName` 来改变。
- 启动器交给更新程序的文件不包含根目录的 `setting.json`、`update_error.log`、`NHLauncher.Updater.exe`、`Games/` 下的文件或清单之外的旧文件。随包更新程序可能复制输入目录中的全部文件，请勿直接对整个暂存目录运行它。发布前仍需检查 `launcher_endpoint.txt`、`updater.json` 等部署配置。
- 自更新依赖 Windows 可执行更新程序，并要求安装目录可写；不要把更新临时目录指向已有应用目录。

## 发布构建

Windows 自包含发布示例：

```powershell
dotnet publish .\NHLauncher.Desktop\NHLauncher.Desktop.csproj -c Release -r win-x64 --self-contained true -o .\publish\launcher
dotnet publish .\LauncherPacker\LauncherPacker.csproj -c Release -r win-x64 --self-contained true -o .\publish\packer
dotnet publish .\LauncherPackerUploadReceiver\LauncherPackerUploadReceiver.csproj -c Release -r win-x64 --self-contained true -o .\publish\server-win

# 服务端也可发布为 Linux 版本
dotnet publish .\LauncherPackerUploadReceiver\LauncherPackerUploadReceiver.csproj -c Release -r linux-x64 --self-contained true -o .\publish\server-linux
```

桌面项目会复制仓库内已有的 `NHLauncher.Desktop/NHLauncher.Updater.exe`，**不会通过项目引用自动重新构建更新器**。修改更新器源码后，需单独发布并同步对应产物。例如生成自包含单文件更新器，再替换到本次启动器发布目录：

```powershell
dotnet publish .\NHLauncher.Updater\NHLauncher.Updater.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\updater
Copy-Item .\publish\updater\NHLauncher.Updater.exe .\publish\launcher\NHLauncher.Updater.exe -Force
```

现有 GitHub Actions 在推送 `v*` 标签时构建 Release，生成 Windows 启动器、Windows 发布工具，以及 Windows/Linux 服务端压缩包并创建 Release。该流程同样未单独构建更新器，发布前应检查随包更新程序。

## 本机分发管理

### 多管理员

原来的 `UploadSettings__ApiKey` 保留全权权限，审计名称为 `legacy`。可在服务端为每位管理员单独设置 `UploadSettings__Administrators__0__Name`、`UploadSettings__Administrators__0__Role` 和 `UploadSettings__Administrators__0__ApiKey` 环境变量。下一位使用索引 1，依次递增。请使用独立的随机密钥，修改配置后重启服务。空密钥、重复密钥、重名及未知角色均不生效。发布工具和管理页使用对应人员的密钥。

| 角色 | 可用操作 |
| --- | --- |
| `Viewer` | 查看项目、版本和使用统计 |
| `Publisher` | 查看、发布、调整更新策略及回滚。首次发布须设为受限，后续保持原免费状态 |
| `Operations` | 查看、注册账号、授权、撤权、发码、修改应用资料和访问策略 |
| `Owner` | 全部管理操作 |

### 管理页与使用情况

全权管理员可展开“管理操作日志”按时间倒序查看，每页 30 条。服务端记录已识别管理员的写入操作和被拒操作，包括操作者、角色、渠道、目标账号、部分业务参数和 HTTP 结果。不会保存表单全文、文件、密钥、密码或兑换码正文。数据库日志写入失败时记录服务错误，已完成的业务操作不重复执行。

“渠道使用情况”可查看今天、近 7 天、近 30 天（含今天，按 UTC 日期）的下载完成次数、启动次数和活跃账号数。一次安装、更新或修复实际下载文件并成功写入清单才计一次。启动次数按在线成功创建应用进程计，活跃账号在整个所选周期去重。离线启动、手动项目及旧启动器不会上报。客户端只提交项目路径和操作类型，服务端按登录账号、项目和日期累加。上报失败不影响使用，不重发，统计可能少于实际发生次数。

管理页面默认关闭。设置服务端环境变量 `Management__Enabled=true` 后重启服务，从本机访问服务地址的 `/manage`，输入当前管理密钥。请勿将此路径通过反向代理公开。管理密钥仅用于当前页面会话，锁定后清除。

页面可查看项目、账号和授权统计，按项目及渠道授权、撤权、切换免费状态、生成兑换码、查看版本并确认回滚。只有受限项目需要兑换码，生成后仅显示一次，使用者在客户端登录后点击“兑换”。授权从兑换成功时开始计时。到期与撤销限制在线访问，不删除用户文件。

## API 概览

所有操作均提交到 `POST /HotUpdate`，通过表单字段 `cmd` 区分。文件上传使用 `multipart/form-data`。管理操作须在 `apiKey` 中提交对应角色的密钥。

| `cmd` | 用途 | 主要认证要求 |
| --- | --- | --- |
| `register` | 注册用户 | `Operations` 或 `Owner` |
| `login` | 登录并获取 `LauncherAuth` Cookie | 用户名与客户端处理后的密码 |
| `logout` | 删除当前会话 | 当前 Cookie（如有） |
| `verify` | 验证会话 | 有效 Cookie |
| `getprojects` | 获取免费及显式获授权的项目 | 有效 Cookie |
| `overview` | 项目与账号、试用和兑换统计 | 所有管理员 |
| `setlisting` | 更新指定渠道的显示名称、平台、渠道、应用简介和公告。资料独立于程序版本，保存到项目的 `.nh-releases/listing.json` | `Operations` 或 `Owner` |
| `setaccess` | 按完整项目路径调整免费状态，`isFree` 传 true 或 false | `Operations` 或 `Owner` |
| `setminimum` | 传 `currentVersion` 和 `required`，设当前版本为启动下限或清除下限 | `Publisher` 或 `Owner` |
| `rollout` | 传 `currentVersion` 和 `rollout`，仅允许扩大比例至 100 | `Publisher` 或 `Owner` |
| `activity` | 按授权项目上报一次 `activity=download` 或 `activity=launch` | 有效 Cookie |
| `metrics` | 查询指定项目统计，`days` 可选 1、7、30，默认 7 | 所有管理员 |
| `audit` | 读取管理日志，传 `before` 读取指定 ID 之前的记录 | 全权管理员 |
| `previewcleanup` / `cleanup` | 指定 `targetPath` 和 `keep`，执行时还须提交本次预览的 `confirmation` | 全权管理员 |
| `givepower` | 授予项目权限，`days` 可填 1 到 3650，留空为永久。已有永久授权不会自动缩短 | `Operations` 或 `Owner` |
| `revokepower` | 撤销用户的显式授权，免费项目仍可访问 | `Operations` 或 `Owner` |
| `issuecode` | 按项目路径 `targetPath` 生成一次性兑换码，`days` 可指定兑换后的授权天数 | `Operations` 或 `Owner` |
| `redeem` | 兑换 `code`，已有访问权限时不消耗兑换码 | 有效 Cookie |
| `releases` | 读取指定项目的当前版本和可用历史版本 | 所有管理员 |
| `rollback` | 核对 `currentVersion` 后重新发布 `version` 对应的内容 | `Publisher` 或 `Owner` |
| `getmanifest` | 获取清单，响应 `message` 中包含清单 JSON 字符串 | 所有管理员，或有效会话及项目访问权限 |
| `upload` | 暂存文件，最后提交清单时登记项目并切换版本。可传 `required=true` 设为强制更新，`rollout` 指定 0 到 100 的发布比例，省略时为 100 | `Publisher` 或 `Owner` |
| `download` | 可通过 `version` 固定清单版本。`offset` 为起始字节，默认 0。有效的非零偏移返回 206 和 `Content-Range`，越界返回 416 | 有效会话及项目访问权限 |

账户注册与登录的密码处理应复用 `Launcher.Shared.PasswordHelper` 和现有客户端流程，不要自行假定接口接收原始明文密码。默认登录会话有效期为 7 天。

## 常见问题

| 现象 | 检查项 |
| --- | --- |
| 无法登录或请求超时 | 服务是否启动；`launcher_endpoint.txt` 是否仍指向默认 `5000`；实际监听端口、代理路径是否一致 |
| 登录成功但没有项目 | 是否已上传项目，并通过授权功能将项目名称分配给该账户；免费标记不会自动加入项目列表 |
| 项目文件下载失败 | `API`、`RemotePath`、会话与项目权限是否正确；CDN 模式下是否已另行部署静态服务 |
| 下载完成后找不到可执行文件 | 检查 `AppName` 和项目编辑页中的 `Remote Path`，确认文件位于启动器目录下的 `Games/{RemotePath}` |
| 修改文件后检测不到更新 | 是否重新生成并上传清单，远程版本时间是否晚于本地；可用修复功能检查文件 |
| 上传失败或返回 413 | 管理密钥、远程路径、服务端写权限，以及应用服务器和反向代理的请求体限制 |
| 数据库迁移连接到错误实例 | 核对迁移进程的 `ConnectionStrings__DefaultConnection` 与服务端配置，确认实例、库名与已应用的迁移 |
| 局域网或离线使用 | 登录和更新直接访问已配置的服务，无需外网 Ping。服务不可用时可启动手动添加的本地应用，云端应用需持有当前账号和版本的有效离线许可 |
| 切换账号后提示恢复稳定版 | 当前账号未进入灰度范围。点击“恢复稳定版”按当前账号的清单重新校验安装，保留清单之外的个人文件 |
| 自更新失败 | `updater.json`、账户权限、更新器文件、目录写权限及 `update_error.log` |
| 整个解决方案构建要求移动端工作负载 | 改为按具体桌面/服务端项目构建 |

### 部署注意事项

- 示例地址使用 HTTP 仅用于本地联调；正式部署应配置 HTTPS，并检查当前认证 Cookie 的 `Secure = false` 设置。
- 不要提交或公开管理密钥、数据库密码及 `auth.json`；部署前替换默认和硬编码凭据。
- 当前文件接口具有直接文件读写能力，公开部署前应审查路径边界、上传文件名和项目授权逻辑。
- 上传限制由 Kestrel、表单配置、控制器和反向代理共同决定，不能只调整其中一处。
- 数据库迁移、实际下载和自更新应先在测试目录完成端到端验证，再用于正式分发。

## 版权与许可

Copyright © 2025 Jiaowobanxianer，GPL-3.0。
