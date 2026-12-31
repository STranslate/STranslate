# 网络集成与运维链路

## 模块职责
- 提供统一 HTTP 访问层（GET/POST/流式/下载/代理测试）。
- 管理外部调用 API（本地 HTTP 服务）与命令路由。
- 管理应用更新（Velopack + GitHub 发布源）。
- 管理配置备份恢复（本地 zip、WebDav 与 S3 兼容对象存储）。

## 关键入口
- `STranslate/Core/HttpService.cs`
  - 通用 HTTP 封装、超时/请求头/查询参数处理、下载进度。
  - `StreamPostAsync()` / `StreamPostAsyncEnumerable()`：流式 POST 响应消费。
  - `TestProxyAsync()` / `GetCurrentIpAsync()` 代理连通性验证。
- `STranslate/ViewModels/Pages/NetworkViewModel.cs`
  - 网络设置页测试入口与外部调用服务状态展示。
- `STranslate/Core/ExternalCallService.cs`
  - `HttpListener` 本地服务，路由外部请求到主窗口命令。
- `STranslate/Core/UpdaterService.cs`
  - 手动检查更新、后台轮询检查与升级应用流程。
- `STranslate/Controls/UpdateChangelogDialog.xaml(.cs)`
  - 手动更新确认弹窗：加载并渲染远程 `CHANGELOG.md`，失败时回退外链。
- `STranslate/Core/AutoUpdateCheckerService.cs`
  - 自动检查更新调度（首次延迟 + 固定轮询间隔 + 开关判定）。
- `STranslate/Services/BackupService.cs`
  - 本地备份恢复、WebDav 与 S3 备份恢复的编排与重启交接。
- `STranslate/Services/RemoteBackupClient.cs`
  - 远程备份客户端接口与统一结果类型。
- `STranslate/Services/WebDavBackupClient.cs`
  - WebDav 列表/上传/下载/删除/重命名实现。
- `STranslate/Services/S3BackupClient.cs`
  - S3 兼容存储实现；上传关闭分块签名以兼容 R2，S3 不支持重命名。
- `STranslate/Controls/RemoteBackupContentDialog.xaml(.cs)`
  - 远程备份列表、下载、删除与（仅 WebDav）重命名弹窗。

## 核心流程
### 从入口到结果：代理测试
1. 网络页执行 `TestConnectionCommand`。
2. `NetworkViewModel.TestConnectionAsync()` 调用：
   - `_httpService.TestProxyAsync()`。
   - `_httpService.GetCurrentIpAsync()`。
3. 将连通结果与 IP 信息回写 `TestResult`。

### 从入口到结果：外部调用 API
1. `Settings.EnableExternalCall=true` 时，`Settings.ApplyExternalCall()` 调用 `ExternalCallService.StartService("http://127.0.0.1:{port}/")`。
2. `ExternalCallService` 用 `HttpListener` 接收请求，解析路径为 `ExternalCallAction`。
3. 按 GET/POST 请求内容路由到 `MainWindowViewModel` 对应命令（翻译、OCR、图片翻译、静默 OCR/TTS、窗口操作、热键开关等）。
4. action 获得串行执行锁后压入 `ForceForeground` 激活上下文；异步命令会等待完成，保证上下文覆盖完整请求链并在异常、取消或提前返回后恢复。
5. 主窗口、设置、历史、OCR、图片翻译窗口以及请求派生的异常提示仍复用应用内显示入口，但会自动使用 `AttachThreadInput` 强制置前；HTTP action 无需逐层传递激活参数。
6. 统一返回 JSON：`code + data`。

### 上传请求体
1. `IHttpService.PostAsync()` 的默认、泛型和命名客户端入口都接受 `HttpContent`。宿主保留内容头，沿用原客户端、代理、超时、请求头和查询参数，发送结束或失败时释放内容。插件每次调用都应创建新实例。
2. 传入 `HttpContent` 时，宿主不会为日志读取正文。Trace 省略请求和响应正文，HTTP 失败仅返回状态码信息，避免服务端回显图片或凭据。成功时插件仍能读取响应字符串。
3. 旧插件的普通对象继续按 JSON 序列化。默认客户端原样发送字符串，命名客户端保留原有的 JSON 字符串编码行为。

### 从入口到结果：流式 HTTP 请求
1. 插件或主程序通过 `IHttpService.StreamPostAsync()` 使用回调消费逐行响应。
2. 需要 `await foreach` 消费时，使用 `StreamPostAsyncEnumerable()`：
   - 发送 POST 请求时使用 `HttpCompletionOption.ResponseHeadersRead`。
   - 响应成功后逐行读取内容，忽略空行，避免把 SSE 心跳空包暴露给调用方。
   - `CancellationToken` 取消时向上抛出取消状态，不包装为普通业务失败。
3. 两套接口都支持默认 HTTP 客户端和指定 `serviceName` HTTP 客户端。

### 从入口到结果：应用更新（手动）
1. `UpdaterService.UpdateAppAsync()` 使用 `UpdateLock` 防止并发更新。
2. 通过 Velopack `GithubSource` 检查新版本。若 GitHub API 返回 403 或 429，`FallbackUpdateSource` 会解析 `releases/latest` 的具体 tag，并从对应 Release 的静态 feed 读取更新资产。
3. 非静默检查时弹出 `UpdateChangelogDialog`：
   - 默认先显示加载动画（`ProgressRing`）。
   - 通过 `IHttpService` 拉取 `https://raw.githubusercontent.com/STranslate/STranslate/refs/heads/main/CHANGELOG.md` 并用 `MarkdownViewer` 渲染完整更新内容。
   - 加载失败时显示可点击外链回退文案，用户可在浏览器查看完整更新日志。
4. 用户点击“下载”后继续下载更新；取消则终止本次更新流程。
5. 便携模式下先把便携目录复制到临时目录，避免覆盖丢失配置。
6. 下载完成后，通过 `AppMessageBox` 显示确认弹窗；用户确认重启时执行 `WaitExitThenApplyUpdates()` 并关闭应用。

### 从入口到结果：应用更新（自动检查）
1. 应用启动后，`App.InitializeMainWindow()` 在应用初始化阶段启动 `AutoUpdateCheckerService`。
2. 服务首次延迟 2 分钟执行检查，之后每 24 小时轮询一次。
3. 每轮先判断 `Settings.AutoCheckUpdate`，关闭时跳过本轮检查。
4. 开启时调用 `UpdaterService.NotifyUpdateIfAvailableAsync()`，并复用 `UpdateLock` 防并发。
5. 发现新版本后通过托盘通知展示按钮，点击按钮会跳转到“设置-关于”页面执行更新。

### 从入口到结果：本地、WebDav 与 S3 备份恢复
- 本地备份/恢复：
  1. 选择 zip 文件。
  2. 调用 `STranslate.Host`（`backup` 模式）对 `Plugins` 与 `Settings` 打包或还原。
  3. 程序重启并通过 `InfoFilePath` 向主程序传递提示信息。
- 远程（WebDav / S3）备份：
  1. 预检查目标存储可达（WebDav `Propfind`；S3 `ListObjectsV2` 验证凭证、bucket 与列举权限）。
  2. 重启前通过 Host 先生成本地 zip，并把 `BackupType|filePath` 写入 `BackupFilePath`。
  3. 下次启动 `App.RemoteBackupOperation()` 通过 `BackupTransferState.Parse()` 读取类型，再调用 `PostWebDavBackupAsync()` 或 `PostS3BackupAsync()` 上传。
  4. 上传成功后删除本地临时 zip；旧版本只写路径的 `.BACKUP` 文件按 WebDav 兼容。
- 远程恢复：
  1. 通过 `IRemoteBackupClient.ListAsync()` 拉取 `STranslate/` 前缀下的 zip 列表。
  2. 在 `RemoteBackupContentDialog` 中把所选 zip 下载到系统临时目录的唯一文件；远端对象名仅用于请求，不会覆盖本地同名文件。失败或取消时清理临时文件。S3 不支持重命名，因此不显示编辑入口。
  3. 通过 Host 执行还原并重启。

## 关键数据结构/配置
- `Options`（HTTP 参数）
  - `Headers`、`QueryParams`、`Timeout`、`ContentType`。
- `StreamPostAsyncEnumerable`
  - 返回 `IAsyncEnumerable<string>`，适合大模型流式响应或 SSE 逐行处理。
- `DownloadProgress`
  - `DownloadedBytes`、`TotalBytes`、`Speed`、`ElapsedTime`。
- `ExternalCallAction`
  - 外部路由动作枚举。
- 关键设置
  - `Settings.Proxy`、`Settings.HttpTimeout`。
  - `Settings.EnableExternalCall`、`Settings.ExternalCallPort`。
  - `Settings.AutoCheckUpdate`（是否启用自动检查更新）。
  - `Settings.Backup`（备份类型；WebDav 地址/账号/密码；S3 预设、Endpoint、Region、Bucket、AccessKey、SecretKey、PathStyle）。
  - `BackupTransferState`（重启前后传递备份类型与 zip 路径）。

## 关键文件
- `STranslate/Core/HttpService.cs`
- `STranslate/ViewModels/Pages/NetworkViewModel.cs`
- `STranslate/Core/ExternalCallService.cs`
- `STranslate/Core/UpdaterService.cs`
- `STranslate/Core/FallbackUpdateSource.cs`
- `STranslate/Controls/UpdateChangelogDialog.xaml`
- `STranslate/Controls/UpdateChangelogDialog.xaml.cs`
- `STranslate/Core/AutoUpdateCheckerService.cs`
- `STranslate/Services/BackupService.cs`
- `STranslate/Services/RemoteBackupClient.cs`
- `STranslate/Services/WebDavBackupClient.cs`
- `STranslate/Services/S3BackupClient.cs`
- `STranslate/Controls/RemoteBackupContentDialog.xaml`
- `STranslate/Core/BackupTransferState.cs`
- `STranslate/App.xaml.cs`

## 常见改动任务
- 新增外部调用路径：在 `ExternalCallAction` 增加枚举，并在 `ExecuteExternalCall()` 添加分支。
- 新增会显示窗口的外部调用：复用 `MainWindowViewModel` 或 `SingletonWindowOpener` 的现有入口，并确保异步命令被等待；强制置前由外部调用上下文统一继承，不在 action 分支中直接操作窗口线程。
- 更换更新源或策略：修改 `UpdaterService` 的 `UpdateManager` 源与版本判定逻辑。
- 调整自动检查频率：修改 `AutoUpdateCheckerService` 的轮询间隔常量。
- 下载链路优化：优先扩展 `HttpService.DownloadFileAsync()`，保证进度、取消、异常统一。
- 流式请求改造：优先扩展 `StreamPostAsync()` 与 `StreamPostAsyncEnumerable()` 的共同读取语义，确保取消、空行过滤和错误处理一致。
- 备份策略增强：统一改 `BackupService` 与 Host 参数协议，避免主进程和 Host 参数不一致。
- 新增远程备份后端：实现 `IRemoteBackupClient`，在 `BackupService` 增加预检查/上传/恢复入口，并在 `AboutViewModel` 与 `BackupType` 中接线；`BackupTransferState` 的 `|` 分隔协议保持向后兼容。
