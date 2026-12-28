# 插件与服务运行时

## 模块职责
- 负责插件目录扫描、元数据加载、安装/升级/卸载。
- 将插件元数据实例化为可运行的 `Service`，并与 `ServiceSettings` 持久化绑定。
- 提供插件运行上下文 `PluginContext`，承载 HTTP、日志、通知、配置存储等能力。

## 关键入口
- `STranslate/Core/PluginManager.cs`
  - `LoadPlugins()` 扫描目录、去重，根据插件来源和接口声明决定何时加载程序集。
  - `InstallPlugin()` / `UpgradePlugin()` / `UninstallPlugin()`：包安装与目录标记策略。
- `STranslate/Core/ServiceManager.cs`
  - `LoadServices()`：根据 `ServiceSettings` + 插件配置文件恢复服务实例。
  - `AddService()` / `RemoveService()`：服务实例新增删除。
- `STranslate/Services/BaseService.cs`
  - 统一管理服务集合、服务属性变更落盘、单启用约束、顺序变更。
- `STranslate/ViewModels/Pages/TranslateViewModel.cs`
  - 翻译服务配置页命令，如启用项前移排序。
- `STranslate/Core/PluginContext.cs`
  - 插件上下文能力注入与插件配置读写。
- `STranslate.Plugin/Service.cs`
  - `Supports<T>()` 检查类型，`InitializedPlugin` 只读已创建实例。`TryInitialize()` 处理首次使用，`Dispose()` 释放服务。

## 核心流程
### 从入口到结果：启动时插件发现到可实例化元数据
1. `PluginManager.LoadPlugins()` 遍历 `DataLocation.PluginDirectories`（预装 + 用户目录）。
2. 扫描中先处理标记目录：
   - 命中 `NeedDelete`：直接清理目录。
   - 命中 `NeedUpgrade`：去除后缀并覆盖原目录。
3. 读取每个目录的 `plugin.json`，反序列化为 `PluginMetaData`，校验执行文件存在。
4. 按 `PluginID` 分组，保留版本最新项，重复项仅记录日志不加载。
5. 仅对预装目录中带有效 [`PluginInterfaces` 声明](plugin-sdk-development.md#预装插件的接口声明) 的插件，先记录接口和程序集名。用户目录中的插件、未提供声明的旧插件以及声明格式无效的插件仍由 `PluginAssemblyLoader` 立即加载，并通过反射定位实现 `IPlugin` 的类型。
6. 计算并填充插件专属目录：
   - `PluginSettingsDirectoryPath`
   - `PluginCacheDirectoryPath`

### 预装插件的首次加载

- 已安装插件页的计数、筛选和各服务列表用 `PluginMetaData.Supports<T>()` 查询已知接口。读取 `PluginType` 或调用 `CreatePluginService()` 时才需要具体类型。元数据与克隆共享加载结果，同一插件下的服务仍各自创建实例。
- 首次加载沿用 `PluginAssemblyLoader` 解析依赖，并核对入口类型实际实现的接口。若声明与实现不符，服务初始化失败，保留原配置。更新时应同时替换清单和 DLL。
- 新安装的 `.spkg` 在加入运行集合前仍立即加载并验证入口类型。预装包若验证失败，将本次新建的目录标记为下次启动时清理，防止重启后错误地恢复该插件。安装不会合并到已有的预装目录。升级包在重启后按所在目录和新清单重新发现。

### 从入口到结果：服务实例化与持久化恢复
1. `ServiceManager.LoadServices()` 先清理被标记删除的插件配置/缓存目录。
2. 对每个插件目录读取 `*.json`（文件名即 `SvcID`），与 `ServiceSettings` 的四类 `ServiceData` 做 join。
3. 对 join 命中的记录创建 `Service`：
   - 克隆 `PluginMetaData`
   - 绑定 `ServiceID`、`DisplayName`、`IsEnabled`
   - 翻译/词典服务恢复 `TranslationOptions`（执行模式、自动回译）
   - 保存用于首次访问的实例工厂，保留图标路径和用户排序
4. 各类服务列表用 `Supports<T>()` 按插件类型筛选。恢复图片翻译、专用 OCR 及替换翻译的服务 ID 时不检查主列表启用状态。
5. 缺失服务（配置有但文件不存在）会从 `ServiceSettings` 自动移除并落盘；失效的 `ReplaceSvcID` / `ImageTranslateSvcID` / `ImageTranslateOcrSvcID` 也会自动重置。

### 服务首次使用

- `Service.Plugin` 和 `Service.Context` 会触发初始化。列表、命令可用性及模板选择只读元数据，结果绑定使用 `InitializedPlugin`。首次执行、选中配置、展开提示词或实际查询 OCR 坐标能力时才创建插件。自动翻译仅在预处理成功后初始化启用且自动执行的服务。
- 并发首次访问共享一次尝试。WPF 宿主先切换到界面线程，再进入初始化逻辑。`CreateRuntime` 构造插件和上下文，接入共享提示词，完成 `Init` 后发布结果并通知绑定。插件初始化失败时释放临时实例、保留服务记录，下一次请求可重试。配置页提供重试按钮。
- 查询提示词使用者时优先读取已持久化的选择。缺少显式选择时，才需要通过共享提示词插件确定类别及默认模板。复制尚未迁移旧提示词的服务时先加载源配置及备份，避免重复导入。
- 新建服务立即初始化以写入默认配置。复制尚未初始化的服务时，将主配置和已有的 `.bak` 一起复制，由副本按插件设置类型校验，主配置损坏或类型不兼容时从副本的备份恢复。源服务保持延迟加载，旧提示词迁移遵循上一条规则。显式删除从未使用的服务直接删除对应文件，不创建插件。

### 从入口到结果：插件服务配置写入
1. 插件在 `Init` 中调用 `context.LoadSettingStorage<T>()`。
2. `PluginStorage<T>` 使用 `PluginSettingsDirectoryPath/{serviceId}.json` 作为存储位置。
3. 插件通过 `context.SaveSettingStorage<T>()` 保存。初始化期间的保存请求和从备份恢复主文件的操作都推迟到初始化成功后执行。失败只释放临时上下文。显式删除服务时清理主配置、备份、临时文件和空目录。

### 从入口到结果：服务顺序与启用项整理
1. 服务启用状态、显示名、执行模式与顺序由 `ServiceSettings` 持久化。
2. 拖拽或命令调整服务集合顺序时，`BaseService` 监听集合变化并写回配置。
3. 翻译服务配置页提供 `ReorderEnabledServicesCommand`，快捷键 `Ctrl + Shift + R`：
   - 已启用服务移动到前方。
   - 未启用服务移动到后方。
   - 启用组和未启用组内部相对顺序保持不变。

### 服务重复策略
- 翻译、OCR、TTS 和生词本服务执行“重复”时都会生成独立的 `ServiceID`，名称为原名称加 `_New`，并插入原服务后一位。
- 重复操作会复制插件配置 JSON、执行模式、自动回译和自定义图标；插件初始化必须在配置复制后执行。
- 新旧服务使用各自的配置文件和图标文件，完成重复后可以独立修改。替换翻译、图片翻译、图片翻译 OCR 等全局角色仍保持指向原服务。
- OCR、TTS 和生词本只允许启用一个服务，因此其副本默认禁用；文本翻译副本保持原服务的启用状态。

### 服务和插件图标

[PluginIcon](../STranslate/Controls/PluginIcon.cs) 根据控件宽高和当前 DPI 计算长边像素数并向上取整。使用时至少指定一个尺寸。布局尺寸或 DPI 改变后重新选择规格，小图保留原始分辨率。绑定本地文件时使用 `File` 和 [ImagePathToSourceConverter](../STranslate/Converters/ImagePathToSourceConverter.cs)，绑定市场地址时使用 `Url`。

[PluginIconCache](../STranslate/Core/PluginIconCache.cs) 用规范化路径、修改时间、文件长度与像素规格识别本地图标。更换、重置、删除自定义图标，或安装、升级、卸载插件时，主动清除对应路径的所有规格。同路径替换会重新触发绑定。解码完成即关闭文件，缓存只保留冻结的预乘透明度 32 位像素。按最近使用顺序淘汰，缓存像素预算为 4 MiB，单张超过预算的图标不入缓存。

市场图标使用应用的 HTTP 客户端和代理，单次响应上限为 2 MiB。同一地址和规格的请求共用下载，保留 URL 路径大小写。失败时显示空图且允许下次重试。切换条目、卸载控件或切换 DPI 后，旧请求不能覆盖新图标。

### 安装、升级、卸载策略
- 安装：`.spkg` 解压到临时目录，校验 `plugin.json`，按插件 ID 决定目标目录（预装目录或用户目录），加载成功后加入运行集合。
- 升级：旧目录写 `NeedDelete` 标记，新目录以 `NeedUpgrade` 后缀落位，等待重启生效。
- 卸载：插件目录、插件设置目录、插件缓存目录均仅写删除标记，重启时清理。

## 关键数据结构/配置
- `PluginMetaData`：插件标识、执行文件、图标、类型、目录、设置/缓存路径。
- `Service`：运行时服务实例（`ServiceID`、`Plugin`、`Context`、`Options`）。
- `ServiceData`：可持久化的服务配置项（启用状态、名称、翻译选项）。
- `PluginInstallResult` / `PluginLoadResult`：安装/加载结果模型。
- 特殊服务 ID：`ReplaceSvcID`、`ImageTranslateSvcID`、`ImageTranslateOcrSvcID`；对应服务缺失时启动加载会自动重置。

## 关键文件
- `STranslate/Core/PluginManager.cs`
- `STranslate/Core/ServiceManager.cs`
- `STranslate/Services/BaseService.cs`
- `STranslate/ViewModels/Pages/TranslateViewModel.cs`
- `STranslate/Core/PluginContext.cs`
- `STranslate/Services/PluginInstance.cs`
- `STranslate.Plugin/PluginMetaData.cs`
- `STranslate.Plugin/Service.cs`

## 常见改动任务
- 新增插件类型（例如新能力接口）：同步修改 `BaseService.OnPluginMetaDatasCollectionChanged` 与对应服务模块加载逻辑。
- 调整安装策略：优先改 `PluginManager.InstallPlugin` 与 `MoveToPluginPath`，不要破坏 `NeedUpgrade` / `NeedDelete` 标记语义。
- 服务配置丢失排查：先检查 `DataLocation.PluginSettingsDirectory` 的 `SvcID.json` 与 `ServiceSettings` 四类列表是否一致。
- 插件配置迁移：优先在插件 `Init` 中做版本迁移，再 `SaveSettingStorage`，避免在主程序层硬编码插件私有结构。
- 调整服务排序工具：优先复用 `ObservableCollection.Move()`，让现有集合监听和持久化逻辑生效。
