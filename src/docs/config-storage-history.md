# 配置、存储与历史数据

## 模块职责
- 维护全局设置模型与服务配置模型。
- 提供统一 JSON 存储抽象（应用配置与插件配置）。
- 统一便携模式/漫游模式路径策略。
- 负责翻译历史 SQLite 存储模型与读写逻辑。
- 负责历史记录 CSV 导出、批量/全量删除与历史展示快照字段兼容。

## 关键入口
- `STranslate/Core/Settings.cs`
  - 主配置模型，属性变更自动保存并触发行为应用。
- `STranslate/Core/ServiceSettings.cs`
  - 服务实例列表与特殊服务 ID（替换翻译、图片翻译）。
- `STranslate/Core/StorageBase.cs`
  - 通用存储抽象：加载、保存、备份恢复、原子写入。
- `STranslate/Core/AppStorage.cs`
  - 应用级配置存储：`SettingsDirectory/{TypeName}.json`。
- `STranslate/Core/PluginStorage.cs`
  - 插件级配置存储：`PluginSettingsDirectory/{serviceId}.json`。
- `STranslate/Core/DataLocation.cs`
  - 便携/漫游目录与缓存/日志/数据库路径决策。
- `STranslate/Core/SqlService.cs`
  - 历史表初始化、读写、分页、游标与相邻记录查询。
- `STranslate/Helpers/HistoryCsvHelper.cs`
  - 历史记录 CSV 宽表导出。
- `STranslate/ViewModels/Pages/HistoryViewModel.cs`
  - 历史页搜索、加载更多、导出、批量删除与全量删除。

## 核心流程
### 从入口到结果：配置加载、行为应用与自动保存
1. 启动阶段由 `AppStorage<T>.Load()` 读取：`Settings`、`HotkeySettings`、`ServiceSettings`。
2. `SetStorage()` 后，`Settings.PropertyChanged` 会自动触发：
   - 行为应用（语言、主题、字体、开机启动、外部调用、日志级别等）。
   - 配置落盘（部分高频字段使用 500ms 防抖保存）。
3. `StorageBase<T>.Save()` 和 `SaveAsync()` 均从头覆盖临时文件，写完并关闭文件后再原子替换主文件，避免旧内容残留和文件占用。
4. `StorageBase.Load()` 遇到 JSON 异常时回退 `.bak`，再失败则使用默认对象。
5. 首次欢迎向导不使用额外完成标记：`App` 在 `Load()` 前检查 `Settings.json`、`HotkeySettings.json`、`ServiceSettings.json` 是否都不存在；都不存在才在主窗口创建前自动打开向导。向导跳过、关闭或完成时保存三类配置，生成文件后后续启动不再自动弹出。首页语言选择直接绑定 `Settings.Language`，沿用现有语言切换和保存行为。

### 配置与历史的 JSON 格式

`StorageBase<T>` 为每种配置类型复用一份静态 `JsonSerializerOptions`，主文件和 `.bak` 的同步、异步读取共用同一份选项，保存时保留缩进。`HistoryModel.RawData` 单独复用一份选项，写入紧凑 JSON。两者均沿用 `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` 和 `JsonStringEnumConverter(JsonNamingPolicy.CamelCase)`，可读取旧版数字枚举。调用方不得修改共享选项。

### 共享提示词配置

升级后，OpenAI 翻译、智谱翻译和 OpenAI OCR 在加载各自的服务配置时自动迁入旧提示词。每条模板使用 `提示词名(服务显示名)`，同一用途下重名时依次追加 `_1`、`_2`。每个服务恢复旧列表中第一条启用的模板，已经在新版明确选择的模板优先。主配置已经移除 `Prompts` 时，宿主还能从该服务的 `.json.bak` 单独取回提示词。模板、选中项和服务迁移记录一起保存，重启及后续复制服务都会沿用已保存的结果。

在「设置 → 关于 → 用户数据位置」的文件夹菜单打开「日志目录」，搜索「旧提示词迁移」。每次成功写入会产生一条信息级别日志，记录服务名称、ID、提示词分类、来源和迁入条数。迁移失败会写入警告和异常原因。

在设置侧栏的「独立窗口」下方打开「提示词」。左侧按用途筛选、搜索提示词，右侧预览有序消息和正在使用的服务。`PromptLibrary.json` 位于主程序设置目录，随现有备份一起保存。提示词正文、顺序及逐 `ServiceID` 的选择在同一次原子写入中提交。服务设置和主窗口使用同一选择。复制服务继承选择。

点击「删除」可勾选多条翻译和 OCR 提示词，默认不勾选。弹窗列出将改用默认提示词的服务，确认后一次保存。删除某个用途的默认项时，剩余的第一条成为新默认项。勾选该用途的全部提示词时，弹窗会显示将恢复的内置默认项。

在服务的编辑器点「另存为」，输入新名称后，当前服务会选用副本。提示词页的「…」菜单提供上移、下移、导入和导出。导入时先打开 JSON 文件，再勾选要加入提示词库的条目。导出时先从库中勾选条目，再选择保存位置。两个弹窗都默认全选，同时列出文本翻译和 OCR 提示词。导入和导出的结果由设置窗口的 Snackbar 提示。编辑器中的消息也可以通过「…」菜单调整顺序。交换文件只包含名称、用途和有序消息。导入时按用途合并，同名同内容跳过，同名不同内容自动加序号，已绑定的服务继续引用原提示词。

翻译在开始时按服务保存不可变提示词快照，并将有序角色和正文的指纹计入历史缓存。编辑正文会触发下次重新翻译，改名和调整列表顺序可复用缓存。

### 翻译前替换配置
- `Settings.TextPreprocessing` 包含全局开关和有序 `TextReplacementRule` 列表，默认关闭且为空。规则支持纯文本和正则模式；新规则默认纯文本，旧配置默认正则。规则 ID 持久保存；指纹包含启用规则的模式、顺序、表达式、替换模板、匹配选项及语义版本，显示名不影响缓存。
- 编辑器克隆配置，保存时校验并整体替换顶层属性以触发自动保存，取消不修改持久对象。替换文本保留实际换行；不做通用反斜线解码。
- 旧 `Settings.json` 缺少该字段时使用默认值；字段为 null、列表损坏或结构不合法时，专用 JSON converter 保留错误值并阻止翻译，不把错误配置静默当作关闭状态。
- 输入和历史高亮直接比较原文与保存的 `RequestText`，不存展示差异、不重新执行历史规则，无需数据库迁移。`HistoryModel.ReplacementRequests` 仅为展示提供请求快照，原文显示一份，各服务差异合并到高亮范围和 Tooltip；混合历史中的旧服务按既有未预处理语义保留原文，损坏的请求上下文不会被补算。历史更多菜单可勾选导出逐服务实际发送文本及实际语言，默认保留原 CSV 列结构。
- 配置沿用 `AppStorage` 和现有 ZIP/WebDAV/S3 备份范围。异步 `.bak` 恢复先释放读取流再原子替换，避免 Windows 文件占用错误。

### 从入口到结果：便携/漫游路径策略
1. `DataLocation.PortableDataLocationInUse()` 判断程序目录下是否存在便携目录。
2. 若存在：配置、缓存、日志、插件目录全部落在 `PortableDataPath`。
3. 若不存在：落在 `RoamingDataPath`（`%AppData%/STranslate`）。
4. 数据库连接串固定指向 `CacheDirectory/history.db`。

### 从入口到结果：历史数据写入与缓存命中
1. 首次启动执行 `SqlService.InitializeDB()` 创建 `History` 表。
   - 旧库会通过 `PRAGMA table_info(History)` 检查并补齐 `EffectiveSourceLang` / `EffectiveTargetLang` 列。
2. 自动及手动翻译完成后统一调用 `MergeTranslationDataAsync(updates, count, isCurrent)`：
   - 只提交本次新产生的服务结果，不提交缓存、失败服务或读取时整条历史的旧快照。
   - 在共用写入锁和 SQLite 事务内按 `(SourceText, SourceLang, TargetLang)` 重新读取最新历史，校验通道所有权，再逐服务合并；提交前失效的结果回滚，其余服务重试合并。
   - 新增记录时才清理超限数据，更新不会额外淘汰其他记录；保留最新记录的收藏、备注及其他服务数据。
3. `HistoryModel.RawData` 负责将 `List<HistoryData>` 与 JSON 字段互转；`HistoryData.ServiceDisplayName` 保留服务显示名快照。
4. `HistoryModel.EffectiveSourceLang` / `EffectiveTargetLang` 保存自动识别后实际参与翻译的语言。
5. 查询路径包括：精准命中、模糊检索、分页、上一条/下一条导航。
6. `HistoryData` 逐服务保存 `RequestText`、`PreprocessingFingerprint`、`EffectiveSourceLang`、`EffectiveTargetLang` 和 `BackTranslationSourceText`，无需新增 SQLite 列。
7. 缓存先验证请求文本、指纹和成功状态再发布。缺字段的旧 JSON 按未预处理解释；启用规则时保守重译。更新历史的整条语种前，把旧语种和请求上下文补入各服务数据，避免混合结果互相覆盖实际语种。
8. 新主译的回译必须属于相同请求、语种和主译文本；仅补回译必须与数据库中的主译上下文一致。手动回译会一起提交绑定的主译快照，允许主译所属自动批次尚未落盘时保存完整结果对；较晚到达的相同主译不会抹掉已保存的有效回译。失败回译可重试。
9. 历史只有一份原文，使用逐服务请求快照合并高亮和 Tooltip。普通重译和强制重译均保留失败服务的旧历史；缓存排除只影响当前显示和复制，保存时从数据库最新记录保留失败项，不把旧结果重新提交为新结果。

### 历史搜索、刷新与分页
- 输入关键词后清空旧列表、选择和详情，等待 500 ms 再查询。刷新会取消防抖，立即按当前关键词查询。底部总数仍为全库记录数。
- 普通列表和搜索每页显示 20 条，只查询 `Id`、`Time` 和 `SourceText`。多读一行判断能否继续，滚动到底部或窗口足以容纳当前所有行时再加载。搜索使用参数绑定，保留原有大小写和通配符规则。
- 建库和打开旧库时建立 `IX_History_Time_Id` 索引。按 `Time DESC, Id DESC` 排序，下一页从已展示的末行之后读取。游标保留原始时间文本，避免转换为 `DateTime` 再写回时丢失小数末尾的零。
- `SelectedListItem` 指向摘要，`SelectedItem` 只保存当前 ID 的完整记录。切换选择后清空详情并取消旧请求。列表和详情分别检查请求身份，防止失效的搜索、翻页或详情覆盖新结果。销毁视图模型时取消在途读取。
- 搜索结果列表中的 `Ctrl+A` 在后台按同一筛选条件和排序读取全部匹配 ID。工具栏显示选中总数，列表只高亮已加载的摘要，后续翻页按 ID 同步。全选查询完成前暂停选中导出和批删。手动改选后按列表实际选中行操作，刷新、换关键词或离开页面时释放 ID 快照。搜索框及未筛选列表仍使用 WPF 的默认全选行为。

### 从入口到结果：历史导出与删除
1. 导出前先选择保存路径，取消时不启动导出查询。选中导出按选择顺序提取唯一 ID，若有记录已被清理，提示导出失败并保留选择。读取期间选择发生变化时取消选中导出，成功后只清空未发生变化的选择。“导出全部”不受当前筛选和已加载页数影响。
2. 界面线程预取语言显示名。`SqlService.ReadHistoryExport()` 在后台开启同一个 SQLite 延迟读事务，先用 `json_array_length` 计算服务数量最大值，再按每批 128 条读取详情。全库按 ID 升序翻页，选中项通过 `json_each` 连接历史表，按批内下标排序。
3. `HistoryCsvHelper.ExportAsync()` 逐行写入同目录独占临时文件，关闭成功且未取消后再替换目标。空库、取消或失败时删除临时文件并保留原目标。文件采用 UTF-8 BOM 和 CRLF 行尾，和字符串入口 `BuildCsv()` 共用列顺序与转义规则。
   - 序号、记录 ID、时间、原文语言、目标语言、翻译原文。
   - 每个服务一组“翻译引擎 N / 翻译结果 N”，开启请求详情后每组再追加实际发送文本、实际源语言和实际目标语言。服务数量不足的行补空列。
4. 原始语言为 `Auto` 且存在有效语言时，导出和历史页统一显示为 `Auto(有效语言)`。
5. “删除选中”确认后检查选择是否变化。普通多选逐条删除并汇总成功和失败数量。搜索全选按选中时的 ID 快照在同一事务中每批删除 128 条，完成后保留关键词刷新。确认期间新增的匹配记录不会被删除。“删除全部”走 `SqlService.DeleteAllDataAsync()` 后清空当前 UI 集合。

## 关键数据结构/配置
- `Settings`
  - UI/主题/语言/窗口位置/自动翻译/网络/插件市场/OCR分段逻辑/外部调用/自动检查更新等全局配置。
  - 取词相关：`TextSeparatorHandleType`、`TextSeparatorHandleScopes`、`PreferUiaForSelectedText`、`SelectedTextFetchTimeoutMs`、`CrosswordFetchFailedFallbackTarget`、`MouseSelectionTextProcesses`。
  - 窗口相关：`MainWindowMaxHeightRatio`、`ShowImageTranslateItemInNotifyIconMenu`、`ImageTranslateWindowMode`。
- `ServiceSettings`
  - `TranSvcDatas/OcrSvcDatas/TtsSvcDatas/VocabularySvcDatas`。
  - `ReplaceSvcID/ImageTranslateSvcID/ImageTranslateOcrSvcID`。
  - 欢迎向导会复用服务页的服务创建逻辑和插件配置 UI，以 5 页流程配置语言、翻译/OCR 服务、图片翻译/替换翻译专用服务和关键快捷键。
- `ProxySettings` 与 `BackupSettings`
  - 网络代理与备份目标配置。
  - `BackupType`：`Local`、`WebDav`、`S3`；S3 相关字段包含预设、Endpoint、Region、Bucket、AccessKey、SecretKey 与 PathStyle。
- `HistoryModel` / `HistoryData`
  - 历史记录主表模型与每服务结果载体。
  - `EffectiveSourceLang` / `EffectiveTargetLang`：自动识别后的实际语言快照。
  - `ServiceDisplayName`：服务显示名快照，导出和历史页展示优先使用。

## 关键文件
- `STranslate/Core/Settings.cs`
- `STranslate/Core/ServiceSettings.cs`
- `STranslate/Core/StorageBase.cs`
- `STranslate/Core/AppStorage.cs`
- `STranslate/Core/PluginStorage.cs`
- `STranslate/Core/DataLocation.cs`
- `STranslate/Core/SqlService.cs`
- `STranslate/Helpers/HistoryCsvHelper.cs`
- `STranslate/ViewModels/Pages/HistoryViewModel.cs`
- `STranslate/Converters/HistoryLanguageDisplayConverter.cs`
- `STranslate/Converters/HistoryServiceDisplayNameConverter.cs`
- `STranslate/Core/ProxySettings.cs`
- `STranslate/Core/BackupSettings.cs`

## 常见改动任务
- 新增设置项：
  1. 在 `Settings` 或 `ServiceSettings` 增加属性。
  2. 需要即时行为时补充 `HandlePropertyChanged` 分支。
  3. 在对应 UI 页面绑定并验证序列化兼容。
  4. 对数值型设置补充归一化逻辑时，确保保存分支覆盖该属性。
- 调整首次向导时，不要新增“是否完成向导”字段；启动条件以三类配置文件启动前是否存在为准，并保持自动向导先于主窗口显示。
- 调整存储可靠性：优先改 `StorageBase`，避免在业务层重复实现备份恢复。
- 修改便携策略：改 `DataLocation`，并验证升级流程中的 `TmpConfigDirectory` 回迁逻辑。
- 历史结构演进：新增表列需在 `SqlService.InitializeDB()` 补迁移逻辑；修改 `HistoryData` 时需确认 `RawData` 兼容旧版本 JSON。
- 调整历史导出：优先改 `HistoryCsvHelper`，保持历史页展示与导出语言/服务名解析一致。
