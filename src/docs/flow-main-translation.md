# 主翻译执行链路

## 模块职责
- 承接主窗口输入文本，驱动自动或手动翻译。
- 协调翻译插件与词典插件并发执行、缓存命中与历史写入。
- 处理自动回译、翻译后复制、历史前后导航等行为。
- 维护输入区识别状态、手动纠正源语种与历史有效语种快照。

## 关键入口
- `STranslate/ViewModels/MainWindowViewModel.cs`
  - `OnInputTextChanged()`：自动翻译防抖入口。
  - `InputClear()`：输入翻译入口，清空输入并进入临时输入翻译模式。
  - `TranslateAsync()`：主翻译命令。
  - `SingleTranslateAsync()` / `SingleTransBackAsync()`：单服务执行。
  - `ExecuteTranslateAsync()`：缓存优先 + 实时翻译编排。
  - `ResolveTranslationLanguageContextAsync()`：解析实际参与翻译的源/目标语种。
  - `HandleCapturedText()`：统一处理取词入口文本的换行与分隔符。
- `STranslate/Core/TranslationResultCoordinator.cs`
  - `BeginAutomaticOperation()` / `BeginOperation()`：创建翻译操作并分配递增标识。
  - 按界面结果对象维护当前有效操作，拒绝旧操作继续发布状态。
- `STranslate/Core/TranslationOperation.cs`
  - 保存本次执行的输入、源/目标语种和取消令牌快照。
  - 使用独立临时结果执行主翻译、回译和词典查询，并把有效更新发布到界面结果。
- `STranslate/Core/TextPreprocessing.cs`
  - `PrepareAsync()`：捕获规则快照，在后台按顺序替换，生成 `PreparedTranslationInput`。
  - `CompiledTextReplacement` 分段展开捕获组，在分配完整结果之前限制输出长度。
- `STranslate/Core/DirectTranslationRunner.cs`
  - 现有替换翻译和图片分块翻译共用的预处理、空结果检查、语言检测与插件调用入口。
- `STranslate/Helpers/LanguageDetector.cs`
  - `GetLanguageAsync()`：源语种判定与目标语种推导。
  - `GetTargetLanguage()`：根据实际源语种推导目标语种。
- `STranslate/Core/SqlService.cs`
  - `GetDataAsync()` / `InsertOrUpdateDataAsync()`：历史缓存读取与落盘。
- `STranslate/Core/Utilities.cs`
  - `CapturedTextHandler()`：取词文本后处理。

## 核心流程
### 从入口到结果：输入文本到多服务翻译完成
1. 输入变化触发 `OnInputTextChanged(value)`：
   - 若 `Settings.AutoTranslate == false` 直接返回。
   - 空文本时取消防抖任务。
   - 非空时通过 `DebounceExecutor` 按 `Settings.AutoTranslateDelayMs` 延迟执行 `TranslateCommand`。
2. `TranslateAsync()` 执行前先取消防抖队列，创建 `TranslationOperation` 并重置已启用服务的结果对象。
   - `TranslationOperation` 快照输入文本、源/目标语种和取消令牌，内部持有递增操作标识。
   - 插件只写入本次请求独占的临时结果；主翻译、回译和词典结果仅在当前操作仍有效时发布到界面。
   - 被后续请求替代的旧任务仍可完成取消和资源清理，但不得覆盖新结果、触发自动复制或写入历史。
   - 先登记操作所有权，再 `await operation.PrepareInputAsync()`；处理完成后检查取消、所有权和非空请求文本。
   - `operation.Text` 始终是原文；`RequestText` 是一次性准备好的发送文本，普通、流式和同批词典共用它。
3. 进入 `ExecuteTranslateAsync(checkCacheFirst)`：
   - 获取已启用且 `ExecMode == Automatic` 的服务。
   - 若启用历史缓存：用 `(InputText, SourceLang, TargetLang)` 查询 `SqlService`。
   - 按服务校验实际发送文本、规则指纹和主结果成功状态，通过后才展示缓存；不兼容服务重新翻译。
4. 对未命中服务以 `operation.RequestText` 调用 `LanguageDetector.GetLanguageAsync()` 获取最终 `source/target`。
   - 当用户在“识别为”快捷入口切换语言检测器时，会更新 `Settings.LanguageDetector` 并跳过缓存重新翻译；识别状态仍由本次翻译流程按实际检测结果刷新。
   - 当用户在“识别为”后面的识别结果上下拉选择语种时，本次主翻译会跳过缓存并强制以所选语种作为 `source` 执行一次。
   - 腾讯语言检测官方服务已停止，`Tencent` 不再作为可选检测器参与运行。
5. 使用 `SemaphoreSlim` 并发执行服务：
   - `ITranslatePlugin` 走主翻译，按需执行自动回译。
   - `IDictionaryPlugin` 走词典查询路径。
6. 翻译完成后按设置执行复制逻辑，并将结果按服务顺序排序写回历史。
   - 写入前记录 `EffectiveSourceLang` / `EffectiveTargetLang`，用于历史页和 CSV 导出展示自动识别后的实际语种。
   - 每个 `HistoryData` 记录 `ServiceDisplayName`，避免服务重命名后历史结果只剩服务 ID。

### 从入口到结果：输入区显隐与输入翻译
1. 普通主窗口展示按 `Settings.HideInput` 和 `Settings.HideInputWithLangSelectControl` 控制输入框和语言选择控件。
2. 输入翻译进入 `InputClear()` 后会启用临时输入翻译模式，让输入框和语言选择控件在当前会话内可见并获得焦点。
3. 临时输入翻译模式不修改持久设置；用户关闭/取消窗口、触发直接文本翻译或手动切换输入框显隐时退出该模式。
4. `ExecuteTranslate(text, ...)` 用于已有文本直接翻译，会退出临时输入翻译模式并继续按用户隐藏设置展示结果。

### 从入口到结果：取词文本进入主翻译
1. 截图翻译、鼠标划词、划词翻译 / `Ctrl+C+C`、增量翻译、剪贴板监听等入口取得文本后，不直接进入翻译。
2. `MainWindowViewModel.HandleCapturedText(text, scope)` 先按 `Settings.LineBreakHandleType` 处理换行。
3. 若 `Settings.TextSeparatorHandleType != None` 且当前 `scope` 包含在 `Settings.TextSeparatorHandleScopes` 中，再把英文/数字标识符内部的 `_` 或 `-` 转为空格。
4. 处理后的文本再进入 `ExecuteTranslate()` 或追加到输入框；普通键盘输入不走该取词后处理。

### 从入口到结果：缓存命中与增量补全
1. `PopulateResultsFromCache()` 遍历目标服务；旧记录缺少元数据时按未预处理解释，并在更新整条历史语种前补齐逐服务快照。
2. 命中缓存时：
   - 翻译服务更新 `TransResult` / `TransBackResult`。
   - 词典服务更新 `DictionaryResult`。
3. 若服务主译有效、需要自动回译但缓存回译缺失或失败，只补做回译；文本和语种取自该主译快照。当所有待补服务都有完整的实际语言快照时，直接补回译，不再识别语言。

### 从入口到结果：手动单服务执行（词典/翻译）
1. `TemporaryTranslate(service)` / 输出区重试先走服务级 `CanExecute`：不同服务可并发，同一服务已有手动任务或主译/回译/词典请求正在执行时继续提示等待，不接管正在发送的请求。
2. `SingleTranslateAsync(service)` 启动时快照当前输入、规则、源/目标语种和完整 `LangDetectOptions`（识别器、阈值、回退及第一/第二语言）；普通检测和强制源语种的目标推导共用该快照。`SingleTransBackAsync(service)` 使用当前主译绑定的 `TranslationResultContext`，不重新处理输入或识别语言。两者用 `PluginID + ServiceID` 登记本次任务的取消令牌。
3. 若是 `IDictionaryPlugin`：用 `operation.LookupAsync()` 执行快照文本，失败即返回；词典不接管语言识别状态，词典手动执行仍保持现有历史语义，不额外落盘。手动翻译在预处理成功后才接管识别状态；新识别和重置入口同时清理旧进度，避免被替代任务的结束回调被拒绝后一直转圈。
4. 若是 `ITranslatePlugin`：用快照文本和语种配置识别实际语种后执行 `operation.TranslateAsync()`，按配置追加 `operation.BackTranslateAsync()`。
5. 翻译服务成功后使用与自动翻译共用的 `SqlService.MergeTranslationDataAsync()`，在事务中重新读取最新历史，只合并本次服务更新及其请求快照，避免自动/手动服务并发完成时互相覆盖；普通和强制重译均保留失败服务原有历史。
6. `Settings.CopyAfterTranslationNotAutomatic` 为真时，手动执行完成立即复制结果；多个并发服务仍按完成顺序更新剪贴板。
7. ESC / 关闭窗口 / 清空输入 / 新翻译入口会通过 `CancelAllOperations()` 取消所有已登记的手动单服务任务。

### 主窗口服务分组

[TranslationServiceViews](../STranslate/ViewModels/TranslationServiceViews.cs) 按 `TranslateService.Services` 的顺序维护两个只读集合。禁用服务不进入任一集合。已启用的钉住服务在 `TemporaryDisplay` 为假时进入 `PinnedServices`，其余已启用服务（含手动模式和词典）进入 `ResultServices`。

点击钉住按钮执行临时翻译时，该服务从按钮区移入结果区。下一次整体翻译重置临时显示后，按钮恢复。启停、切换模式和排序只更新受影响的项。翻译调度和服务设置仍使用完整服务集合。

### 标题栏操作与快速切换服务

[标题栏](../STranslate/Controls/HeaderControl.xaml)按 `Settings.MainHeaderVisibleActions` 的顺序显示操作。[模板选择器](../STranslate/Controls/HeaderActionTemplateSelector.cs)以 [MainHeaderActions](../STranslate/Core/MainHeaderActions.cs) 的标识查找模板。历史导航占一个排序位置，包含后退和前进两个按钮。

[HeaderControl](../STranslate/Controls/HeaderControl.cs) 共用一个服务切换弹层。打开时定位到当前按钮的容器，配置改变时关闭并解除定位。弹层通过 `QuickServiceItems` 列出翻译、OCR、朗读和生词本服务，保留已禁用项，方便重新启用。切换翻译服务会同步更新上面的结果区和钉住按钮。

### 翻译前替换
作用范围：主窗口自动/手动翻译和词典查询（包括截图、划词、剪贴板等汇入主窗口的取词入口）、替换翻译、图片翻译的各文本块。规则仅处理发送文本，保留输入原文；OCR 识别过程、回译、朗读、生词本保存及历史展示不执行规则。查看历史使用当时快照，从历史重新发起翻译则使用当前规则。设置卡片列出适用功能；规则弹窗顶部只显示一句摘要，完整范围移至开关旁的“适用范围”提示，悬停 100 ms 查看。

1. 在“设置 → 常用 → 翻译前替换 → 管理规则”统一启停、新增、编辑和排序规则；入口显示开关和启用规则数，弹窗显式指定 owner。编辑使用草稿，支持规则名称及多行编辑，保存时校验启用规则并整体替换配置，取消不生效。测试区仅运行草稿，不发送网络请求、不保存设置，显示最终发送文本及高亮；修改草稿或测试输入后清除旧预览，校验错误定位到规则并显示位置与原因。
2. 新规则默认纯文本模式，查找和替换均按字面解释；正则模式支持 .NET 捕获组与内联选项，例如 `$1`、`${name}`、`(?m)`、`(?s)`。旧配置缺少模式字段时保留正则语义。
3. 输入准备成功且存在执行服务后即发布实际请求文本和高亮，无需等待译文或回译完成。输入区和历史共用 `ReplacementTextBox`：保留原生 TextBox 编辑/选区/撤销，使用不拦截输入的 Adorner 标出原文与实际发送文本的最终差异，悬停由高亮片段独立计时，100 ms 后直接显示替换后的文本，保留实际换行，不添加标题或引号。文本框获得焦点、从普通文字移入或离开后再次移入均可触发，同片段内移动不重置等待时间；拖选、编辑、离开范围或窗口隐藏/失活时关闭提示，不干预输入和选区；删除使用划线，插入使用位置标记，不再单独显示“前置替换”徽标。右键可复制实际发送文本，普通复制仍取原文。`TextReplacementDiff` 按文本元素比较，超出比较预算时合并为一个变化区间。主窗口以 PreparedRequests 绑定各可见服务的独立请求快照，混合请求与历史采用相同 Tooltip；修改规则不重新推断已有结果，单服务重试仅替换对应通道的快照，修改输入时清空高亮。服务禁用、隐藏、移除或重命名均刷新快照分组，异步差异结果必须匹配当前文本及通道所有权。测试区继续显示生效规则数；连续规则最终还原原文时没有最终差异。
4. 单规则限制 100 ms、整次处理限制 500 ms、中间输出上限 1,000,000 个 UTF-16 字符。配置损坏、规则错误、超时、输出超限和空结果都会阻止后续发送。
5. 缓存不兼容时仅排除本次复用；新主译、词典结果及补回译分别登记本次更新，保存时只提交仍拥有结果通道的更新，由数据库最新记录保留失败服务旧历史。强制重译只跳过缓存复用，也执行相同的按服务合并。旧结果不显示、不复制，也不作为当前规则下的有效缓存。空主译不会保存或触发回译。
6. 历史只展示一份原文，合并各服务保存请求的变化范围。悬停位置的替换结果相同则直接显示文本，不同时按服务列出结果；未替换服务保留原文片段，缺失快照明确提示未记录，插入点未变化的服务提示未替换。右键可按服务复制不同的请求，逐服务实际语言仍在结果区显示；旧历史不重新运行当前规则。CSV 可选附加各服务的实际发送文本和语言。主翻译、单服务翻译、替换翻译及整张图片的规则、语言和检测配置均在执行开始时固定快照。

### 复制与历史策略
- 自动复制：`Settings.CopyAfterTranslation` 支持第 N 个自动服务或最后一个自动服务。
- 历史持久化：`Settings.HistoryLimit > 0` 时使用 SQLite；否则仅使用内存 `_recentTexts` 缓存最近输入。

## 并发隔离维护指南

### 类型职责

| 类型 | 负责 | 不负责 |
| --- | --- | --- |
| `MainWindowViewModel` | 创建操作、缓存和语言识别编排、复制与历史业务 | 生成操作标识、创建插件临时结果、处理流式属性转发 |
| `TranslationResultCoordinator` | 分配操作标识、维护结果通道所有权、拒绝旧操作发布 | 调用翻译插件、决定缓存或历史策略 |
| `TranslationOperation` | 保存不可变执行快照、调用插件、处理取消/异常、发布有效结果 | 读取实时 `InputText` / `Settings`、写历史或剪贴板 |
| 翻译/词典插件 | 将执行结果写入调用方提供的结果对象 | 复用或替换主窗口绑定的结果对象 |

`TranslationResultCoordinator` 和 `TranslationOperation` 都是主程序内部类型，不属于插件 SDK；`ITranslatePlugin`、`IDictionaryPlugin` 和结果类型的公共接口保持不变。

### AI 翻译插件的流式显示

SDK 提供 [StreamingTextBuffer](../STranslate.Plugin/Translate/StreamingTextBuffer.cs) 供流式 AI 翻译插件复用。每次翻译独立累积文本，首个有效分片立即写入调用方提供的临时 `TranslateResult.Text`。之后按上一次发布的时间合并 50 ms 内的分片，最多挂起一个延时任务。即使下一片尚未到达，已收到的文本也会在延时结束时发布。流正常结束时立即写入尚未发布的尾部。

OpenAI 仍跳过推理标签内的内容和开头的纯空白分片，验证接口只检查是否收到有效文本。BigModel 保留空白和已有文本前缀。失败、取消时不补发尾部，释放缓冲区前会停止并等待延时任务退出。主窗口仍由 `TranslationResultCoordinator.Forward()` 根据通道和操作标识决定能否更新可见结果。

### 标准调用方式

自动翻译入口使用 `BeginAutomaticOperation()`，以便复制、历史和识别语言状态也受“最新自动请求”约束：

```csharp
var operation = _translationCoordinator.BeginAutomaticOperation(
    InputText,
    Settings.SourceLang,
    Settings.TargetLang,
    cancellationToken);

ResetAllServices(operation);
await operation.PrepareInputAsync();
operation.EnsureNonEmptyInput();
var result = await operation.TranslateAsync(plugin, source, target);

if (!result.IsSuccess || !operation.IsCurrent(plugin.TransResult))
    return;
```

手动单服务执行使用 `BeginOperation()`。创建后始终向下传递整个 `TranslationOperation`，不要重新拆成 `operationId + text + language + cancellationToken`：

- 主翻译：先 `operation.TryPrepare(plugin)`，再调用 `operation.TranslateAsync()`。
- 仅回译：从主结果获取 `TranslationResultContext`，用 `BeginBackOperation()` 创建操作，再 `TryPrepareBack()` 和 `BackTranslateAsync()`。
- 词典查询：先 `operation.TryPrepare(dictionaryPlugin)`，再调用 `operation.LookupAsync()`。
- 缓存结果发布：使用 `operation.TryPublish()`；词典集合使用 `operation.PublishDictionary()`。
- 语言识别回调：使用 `operation.PublishIdentifiedLanguage()`，避免旧检测任务更新新请求的识别状态。

### 新增或修改翻译入口 Checklist

1. 在读取 `InputText` 和语言设置时立即创建 `TranslationOperation`，先登记结果通道，再后台准备输入。展示/历史定位用 `Text`，检测/主翻译/词典用 `RequestText`。
2. 调用插件前准备对应结果通道；不要把插件共享的 `TransResult`、`TransBackResult` 或 `DictionaryResult` 直接作为插件执行结果传入。
3. 主翻译与回译都使用本次方法返回的临时结果；回译文本从本次主翻译返回值读取。
4. `TranslationOperation` 会在插件返回后重新检查取消令牌；调用方仍须检查执行结果和 `operation.IsCurrent(...)`，再执行复制、历史、最近文本等非界面副作用。
5. 自动请求的复制和历史入口还需检查 `operation.IsLatestAutomatic`；可见状态发布使用操作对象提供的发布方法。
6. 深层编排可以使用 `ThrowIfCancellationRequested()` 快速终止流程；自动翻译命令入口必须仅捕获自身令牌触发的 `OperationCanceledException`，把用户取消作为正常控制流，不能让取消异常越过 `AsyncRelayCommand` 边界。
7. 不使用 `AsyncLocal`、静态“当前请求”或实时 `InputText` 隐式传递上下文，避免调用链变得不可追踪。
8. 增加并发回归测试，至少覆盖旧请求在新请求完成后才进入流式回调、`catch` 或 `finally` 的情况。

## 错误处理与通知策略

### 服务未配置（阻断性错误）
当替换翻译 / TTS / 生词本等核心服务未配置或全部禁用时，使用 `Helper.PromptConfigureService` 弹出 MessageBox（OK/Cancel）。弹窗底层统一走 `AppMessageBox`：优先挂到当前活动窗口，没有活动窗口时才通过主屏中心的临时透明 owner 显示：
- 用户点击 **确定** → 自动打开设置窗口并定位到对应配置页。
- 用户点击 **取消** → 仅关闭弹窗，不跳转。

具体映射：
| 功能 | 未配置服务 | 跳转页面 | 涉及 ViewModel 方法 |
|---|---|---|---|
| 替换翻译 | 替换翻译服务 | `TranslatePage` | `ReplaceTranslateAsync` |
| 朗读 | TTS | `TtsPage` | `PlayAudioAsync` / `SilentTtsHandlerAsync` |
| 保存生词本 | 生词本服务 | `VocabularyPage` | `SaveToVocabularyAsync` / `SaveToVocabularyWithNoteAsync` |

### 运行时失败
执行过程中抛出异常或识别失败时，使用当前窗口内的 **Snackbar** 提示：
- 替换翻译语言检测失败：`_snackbar.ShowWarning("LanguageDetectionFailed")`。
- 取词后未识别到文本（如截图翻译无结果）：`_snackbar.ShowWarning("NoTextRecognizedMessage")`。
- TTS 播放失败 / 取消：`_snackbar.ShowError("TtsFailed")` / `_snackbar.ShowInfo("TtsCancelled")`。
- 生词本保存失败：`_snackbar.ShowError("OperationFailed")` 或显示服务端返回的错误信息。

## 关键数据结构/配置
- `Service.Options`
  - `ExecMode`：自动/手动执行。
  - `AutoBackTranslation`：自动回译开关。
- `HistoryModel` / `HistoryData`
  - `RawData` 序列化所有服务结果（翻译、回译、词典）。
  - `EffectiveSourceLang` / `EffectiveTargetLang` 保存实际参与翻译的语言。
  - `ServiceDisplayName` 保存服务显示名快照。
- `TranslateResult` / `DictionaryResult`
  - 承载执行状态、耗时、文本与结构化词典结果。
- 输入区识别状态
   - `None`：当前不显示识别语种标签。
   - `Cache`：当前翻译结果来自缓存命中；若缓存里记录了 `EffectiveSourceLang`，识别状态仍可显示该语言。
   - `Detected` 显示自动识别成功或用户手动选择的源语种。
   - `Fallback` 显示本次翻译使用的默认源语言，在语种前显示警告图标，悬停可查看检测失败后的回退说明。
   - “识别为”文字快捷入口：在主界面切换语言检测器，并复用跳过缓存的翻译路径立即刷新结果。
   - “识别为”后的识别结果：保留语种下拉，用于手动纠正本次翻译的源语种。
- 关键设置项
  - `AutoTranslate`、`AutoTranslateDelayMs`
  - `CopyAfterTranslation`、`CopyAfterTranslationNotAutomatic`
  - `HistoryLimit`
  - `TextSeparatorHandleType`、`TextSeparatorHandleScopes`
- 输入区显隐状态
   - `HideInput`：用户持久隐藏输入框偏好。
   - `HideInputWithLangSelectControl`：隐藏输入框时是否一并隐藏语言选择控件。
   - `IsInputActuallyHidden`：叠加临时输入翻译模式后的实际隐藏状态。
   - `IsInputBoxVisible` / `IsLanguageSelectControlVisible`：主窗口 XAML 直接绑定的实际可见状态。

## 关键文件
- `STranslate/ViewModels/MainWindowViewModel.cs`
- `STranslate/Core/TranslationResultCoordinator.cs`
- `STranslate/Core/TranslationOperation.cs`
- `STranslate/Helpers/LanguageDetector.cs`
- `STranslate/Core/SqlService.cs`
- `STranslate/Core/Utilities.cs`
- `STranslate/Services/TranslateService.cs`
- `STranslate.Plugin/ITranslatePlugin.cs`

## 常见改动任务
- 新增翻译结果后处理（如术语替换）：优先在 `operation.TranslateAsync()` 返回后、历史入库前处理。
- 调整自动翻译触发体验：修改 `OnInputTextChanged` 与 `Settings.AutoTranslateDelayMs`。
- 调整输入框显隐体验：修改 `InputClear()`、输入区有效显隐属性和 `MainWindow.xaml` 绑定，避免直接改 `Settings.HideInput` 破坏用户偏好。
- 修改缓存命中规则：改 `HistoryModel.HasData()` 与 `PopulateResultsFromCache()`，避免只改 UI 层。
- 增加复制策略：改 `TranslateAsync()` 内 `CopyAfterTranslation` 分支，并同步枚举定义与设置页。
- 新增取词入口：为入口分配 `TextSeparatorHandleScope` 并复用 `HandleCapturedText()`，避免各入口文本清洗行为不一致。
