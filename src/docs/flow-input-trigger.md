# 输入触发与热键系统

## 模块职责
- 管理全局热键、软件内热键、低级键盘钩子、Ctrl+CC、鼠标划词与剪贴板监听。
- 将触发事件统一路由到 `MainWindowViewModel` 命令。
- 根据热键可用状态与全屏策略同步托盘图标状态。
- 统一 UIA 优先取词、模拟复制回退、取词超时、取词失败回退与取词文本分隔符处理。

## 关键入口
- `STranslate/Core/HotkeySettings.cs`
  - `LazyInitialize()`：启动时应用 Ctrl+CC、增量翻译键、全局热键注册。
  - `HandleGlobalLogic()`：热键到命令的映射中心。
- `STranslate/Helpers/HotkeyMapper.cs`
  - `SetHotkey()`：NHotkey/ChefKeys 注册。
  - `StartGlobalKeyboardMonitoring()`：低级键盘钩子（WH_KEYBOARD_LL）。
  - `RegisterHoldKey()`：按住键增量翻译。
  - `IsReservedGlobalHotkey()`：阻止把系统复制热键注册为全局热键。
- `STranslate/Helpers/CtrlSameCHelper.cs`
  - 监听 Ctrl+C 双击（500ms 窗口）。
- `STranslate/Services/MouseHookService.cs`
  - 在专用消息线程通过 `WH_MOUSE_LL` 监听鼠标拖选与双击选词，Hook 回调只投递事件，不执行剪贴板或 UI 操作。
- `STranslate/Services/MouseSelectionService.cs`
  - 协调直接翻译、悬浮图标与增量翻译共享 Hook，并按优先级分发划词结果。
- `STranslate/Services/MouseSelectionIcon.cs` 和 `MouseSelectionProbe.cs`
  - 前者管理可显示、可点击的请求，后者只在非标准光标下验证选区来源和范围。内部显示事件同时传递请求编号和位置。
- `STranslate/Helpers/ClipboardMonitor.cs`
  - `AddClipboardFormatListener` 监听剪贴板变更；带 `Clipboard Viewer Ignore` 或 `ExcludeClipboardContentFromMonitorProcessing` 标记的内容不触发翻译。
- `STranslate/Helpers/ClipboardHelper.cs`
  - `GetSelectedTextFromClipboardAsync()` 模拟复制读到文本后，立即在同一份剪贴板内容上追加上述两个忽略标记，原有格式不变；读取后剪贴板已被改写或正被占用时不追加。Ditto 在剪贴板变化约 100 毫秒后才保存内容，并通过 Win32 剪贴板 API 检查标记，因此会跳过这次复制。以下两种情况仍会记录这次复制：工具在标记追加之前已读取剪贴板；源程序通过 OLE（`OleSetClipboard`）写入剪贴板（如 Thunderbird、Firefox 等基于 Gecko 的程序，以及 WinForms、WPF 程序），而工具也通过 OLE 读取剪贴板，此时读到的是源程序的数据对象，看不到追加的标记。Windows 剪贴板历史属于后一种情况。
- `STranslate/Helpers/UiaTextReader.cs`
  - 在后台 MTA 线程创建原生 `CUIAutomation` 客户端，通过 `IUIAutomationTextPattern.GetSelection()` 和 `IUIAutomationTextRange.GetText(-1)` 读取全部选区。焦点元素不支持 `TextPattern` 时沿父级查找，遇到有独立选区的表格或列表、滑块、密码区域、循环父级或查找上限时停止。明确识别到密码区域或任一片段属于密码框时，整次读取结束，不取正文、不模拟复制。普通选区为空、COM 调用失败或等待超时时，由 `ClipboardHelper` 回退到模拟复制。
- `STranslate/ViewModels/MainWindowViewModel.cs`
  - `ExecuteTranslate()` / `InputClear()` / `Show()`：完成文本入口收敛、窗口显示与统一置前。
- `STranslate/Core/Settings.cs`
  - `PreferUiaForSelectedText`、`SelectedTextFetchTimeoutMs`、`TextSeparatorHandleType`、`TextSeparatorHandleScopes`、`CrosswordFetchFailedFallbackTarget`。
- `STranslate/Views/MainWindow.xaml`
  - `Window.InputBindings`：软件内热键（设置、历史、置顶、自动翻译等）。
  - 输入区显隐绑定：使用 `IsInputActuallyHidden` / `IsInputBoxVisible` / `IsLanguageSelectControlVisible`，避免输入翻译入口被持久隐藏设置阻断。

## 核心流程
### 从入口到结果：全局热键触发命令
1. `HotkeySettings.RegisterHotkeys()` 对每个全局热键调用 `HandleGlobalLogic(propertyName)`。
2. `HandleGlobalLogic()` 通过 `HotkeyMapper.SetHotkey()` 注册系统热键并绑定命令回调。
3. `ForegroundFullscreenMonitor` 监听前台窗口与窗口尺寸变化；启用全屏忽略时，进入全屏会注销普通全局热键，退出全屏会重新注册，避免按键仍被系统级热键占用。
4. 回调执行前仍经 `WithFullscreenCheck()` 兜底：
   - `DisableGlobalHotkeys == true` 时禁用。
   - `IgnoreHotkeysOnFullscreen == true` 且前台全屏时跳过。
5. 命令进入 `MainWindowViewModel`（例如截图翻译、图片翻译、静默 OCR、替换翻译、剪贴板监听切换）。
6. 需要显示窗口的命令统一走 `MainWindowViewModel.Show()` 或 `SingletonWindowOpener`；触发来源不改变窗口激活策略。

### 从入口到结果：输入翻译
1. 输入翻译全局热键、外部调用 `translate_input`、托盘双击输入翻译、划词失败回退到输入翻译都会进入 `MainWindowViewModel.InputClear()`。
2. `InputClear()` 取消当前任务、重置识别状态、清空输入、重置服务结果，并进入临时输入翻译模式。
3. 临时输入翻译模式只影响当前窗口会话：即使用户启用了 `Settings.HideInput`，主窗口也会显示输入框并聚焦，方便立即键入。
4. 临时显示不会写回 `Settings.HideInput`；关闭/取消窗口、直接文本翻译、用户手动显示/隐藏输入框后退出该模式。
5. `Settings.HideInputWithLangSelectControl` 仍作为普通显示偏好生效；输入翻译临时显示输入框时，语言选择控件也会同步显示。

### 从入口到结果：增量翻译（按住键）
1. `IncrementalTranslateKey` 变化触发 `ApplyIncrementalTranslate()`。
2. 注册 `HotkeyMapper.RegisterHoldKey(key, OnIncKeyPressed, OnIncKeyReleased)` 并开启低级键盘钩子。
3. 按下时，`OnIncKeyPressed()` 先向 `MouseSelectionService` 申请增量取词。监听可用后才显示并置顶窗口、按 `Settings.IncrementalClearInput`（默认 true）决定是否清空输入，再缓存本次起始文本。后续选中的文字会依次追加。启动失败时保留原输入和窗口状态。
4. 松开时，`OnIncKeyReleased()` 只处理已成功启动的增量取词。释放后若文本有变化且非空则执行翻译。常驻划词仍开启时，后续划词恢复使用当前常驻模式。

### 从入口到结果：Ctrl+CC、鼠标划词、剪贴板监听
- Ctrl+CC：`CtrlSameCHelper` 监听全局按键，500ms 内双击 `Ctrl+C` 触发 `CrosswordTranslateByCtrlSameCHandler()`。
- 鼠标划词：拖选和双击选词共用同一条完成事件链路。`IsMouseSelectionTranslationEnabled` 和 `IsMouseSelectionIconEnabled` 是独立开关，任意一个开启都会维持同一个 Hook。处理优先级为增量翻译、直接翻译、悬浮图标；两者同时开启时直接翻译，不显示图标。
- 剪贴板监听：`ClipboardMonitor` 收到 `WM_CLIPBOARDUPDATE` 后读取文本，触发 `OnClipboardTextChanged -> ExecuteTranslate()`。

### 划词监听启动失败与恢复
- `Settings.ApplyMouseSelectionFeatures()` 只提交两个开关。由 `MouseSelectionService` 保留最新选择，安装失败不改写设置。安装失败后依次等待 0.5、1.5、4 秒再尝试。用户修改开关时取消上一轮重试（Retry），单独按下增量键失败不会留下常驻请求。
- 系统唤醒或会话解锁后，`MouseHookService` 在后台依次等待 1、2、5 秒尝试重建，成功即结束。重复通知以最近一次为准。系统回调（Callback）无需等待旧线程（Thread）退出。若初次启动从未成功，则通知协调服务按当前设置尝试安装。
- 即使监听在最后一次重试（Retry）失败后才恢复，用户也无需重新开关划词。每次划词均检查监听是否在运行，按增量、直接翻译、悬浮图标的优先顺序仅交付一次。最后一个使用者关闭或应用退出后，过期的恢复任务不能重新启动监听。

### 划词图标

- 鼠标按下时记录来源窗口、区域与起点。从标题栏、边框开始的操作不能触发取词。通过系统工字光标（I-beam）识别的正文拖选可越过内容区松手，原窗口必须仍在前台。同类点击才组成双击，光标类型改变时保留下一组的首击。非标准光标按第二次按下的位置判断选词，避免松手时轻微偏移落在文字外。没有收到移动消息时以松手点补测距离。
- 只有悬浮图标模式并且 `PreferUiaForSelectedText` 已开启，非标准光标才尝试界面自动化（UI Automation）。只沿命中元素所属路径向上检查，单条路径最多 40 层。落点没有文字来源且确认是普通布局留白时才从同一应用的按下位置查找来源。落点已有来源时，预览先核对选区形状，再检查拖动起点是否属于同一来源或普通留白。点击时在读取正文前重新核对两端。任何一端被独立控件拦截即停止。禁止搜索整窗。按钮、密码区域、滑块、滚动条不能借用外层旧文。编辑框以自身为准。网页数据单元格和页签内的选区必须能够核对局部来源，独立列表项不借用外层文字。
- 探测阶段不调用 `GetText`，也不模拟复制。根据文字的可见范围和手势判断是否显示图标，排除相邻空白、局部短拖和不可用的选区。只选空白字符时仍可能出现图标，点击后空白不会触发翻译。点击时核对来源、表格两端的单元格标识和选区形状，允许整体小幅平移；如果同一位置的文字被原位改写，以点击时读到的当前内容为准。标准光标的点击仍使用下文的常规取词流程。
- 非标准光标划词只在松手后 250 毫秒内开始定位、从普通留白回查起点或复查同一文字来源。按时开始并已匹配选区的拖动，即使定位耗时超过 250 毫秒，也要在本次请求剩余时间内核对起点。核对失败、切换窗口或取消时不显示图标。已经开始的读取连同排队时间，最多使用 500 毫秒，且不超过用户设置的 `SelectedTextFetchTimeoutMs`。点击图标时重新计时。返回时仍要核对窗口和选区。标准光标与快捷键的等待规则不变。
- 快速连续划词时只保留最新手势。新手势可立即取消对旧结果的等待。已取消但尚未退出的系统调用仍占用自己的位置，最多同时存在两个调用。没有空位时只在上述开始时限内等待，不累积请求。过期结果不能弹图标或触发翻译。
- 尚未点击的图标在切换窗口、重新操作或禁用时失效。已确认点击的读取不会因滚动、右击、同一前台窗口内被排除的拖动或过期手势而取消。新选词、切换模式或关闭功能仍会废弃旧请求。重复点击不能二次取词。
- 受限单元格或页签只有在起点和终点都能核实属于同一局部区域时才使用。两端任意一端只有无归属的布局留白时，不得借用受限区域的选区。普通正文可以拖到行末空白。
- 图标沿用现有设计，按钮不取得键盘焦点。鼠标激活消息保持原窗口在前台，已隐藏、尚未显示或过期的请求不能再次触发。

### 直接翻译和增量翻译

- 直接翻译和增量翻译均验证来源窗口。滚轮、横滚和右键只撤销预览。收到下一次左键按下事件时，已成功返回的结果仍可交付。尚未返回的读取可能取到新选区，返回后最多等待 500 毫秒且不超过用户取词时限。只有同一窗口内的有效文字手势在此期间松手才交付。点空白或拖动过久时会舍弃这次未确认的结果。切换模式或取词偏好后，旧手势即使尚在派发队列也会失效。停止、释放和偏好变化会取消在途及待处理读取。已有任务未结束时只保留最新的有效候选，避免把已经覆盖的中间选区误读成最后一段。同一轮重叠读取若返回相同内容仅交付一次，独立重复选取同一词不受影响。

### 跨屏显示

- 图标按照松手时的物理坐标选择显示器。交界处采用左闭右开、上闭下开区间。跨屏后用设计时的逻辑尺寸和目标屏幕缩放重新定位，布局完成后再显示。

### 触发后的窗口置前
- 全局热键由 STranslate 接收并不代表 STranslate 已是前台应用；触发时浏览器、编辑器或 Explorer 通常仍持有前台窗口。
- `ExecuteTranslate()`、`InputClear()` 及其他显示入口最终统一调用 `Win32Helper.ActivateForegroundWindow()`，再执行 WPF `Activate()` / `Focus()`。
- 热键、托盘、鼠标划词、剪贴板监听和第二实例唤醒均处于默认 `Normal` 上下文，只调用 Win32 `SetForegroundWindow`；普通调用失败时不会升级为 `AttachThreadInput`，避免打断 Explorer 文件重命名等文本编辑操作。
- `Ctrl+C+C` 在 UI 调度回调内压入 `ForceForeground` 上下文；翻译成功和取词失败回退产生的主窗口显示都会在需要时通过 `AttachThreadInput` 强制置前，确保复制动作完成后结果窗口可见。
- HTTP `ExternalCallService` 会为完整 action 压入 `ForceForeground` 上下文；相同的显示入口会自动改用线程挂接强制置前，无需在 ViewModel、热键回调或窗口打开器之间传递激活参数。
- 主窗口失焦时按 `HideWhenDeactivated` 自动隐藏；置顶窗口不受此逻辑影响。

### 从入口到结果：取词超时、后处理与失败回退
1. 快捷键划词、鼠标直接翻译、标准光标图标点击、增量翻译以及共用取词入口的操作将 `Settings.PreferUiaForSelectedText` 和 `Settings.SelectedTextFetchTimeoutMs` 传入 `ClipboardHelper.GetSelectedTextAsync()`。默认优先通过 `UiaTextReader` 读取焦点元素的 `TextPattern.GetSelection()`；网页中焦点常落在不支持 `TextPattern` 的可聚焦容器或按钮上，此时改为读取最近的支持 `TextPattern` 的父级元素。表格、列表等控件有自己的选区，父级文档的文字选区与用户选中的内容无关，因此查找途中遇到支持 `SelectionPattern`、`GridPattern` 或 `RangeValuePattern` 的控件即停止。明确识别为密码区域时直接结束。普通读取取不到选区时再执行 `GetSelectedTextFromClipboardAsync()`。UIA 成功时直接返回选区内容。关闭「优先使用 UI Automation 取词」后，下次取词直接模拟复制。`Ctrl+C+C` 和剪贴板监听直接读取用户已经复制的内容。
2. UIA 在后台 MTA 线程执行，最多等待 250 毫秒且不超过 `SelectedTextFetchTimeoutMs`；除已识别的密码选区外，空结果、不支持 UIA、异常或超时均回退到原有模拟复制流程。UIA 跨进程调用无法强行取消，上次调用未结束时后续请求直接走剪贴板，避免堆积后台调用；迟到的 UIA 结果会被丢弃。等待期间前台窗口变化则本次取词结束，不向新窗口模拟复制。剪贴板回退仍使用完整的 `SelectedTextFetchTimeoutMs`，该值限制为 50~5000 毫秒，鼠标划词监听通过委托实时读取当前配置。取消请求会终止等待，避免继续回退或返回旧剪贴板内容。
3. 取到文本后统一进入 `MainWindowViewModel.HandleCapturedText(text, scope)`：
   - 先执行 `LineBreakHandleType` 换行处理。
   - 再按 `TextSeparatorHandleType` 与 `TextSeparatorHandleScopes` 对 `_` / `-` 做可选分隔符处理。
4. 当前取词作用域包括：
   - `MouseSelection`：鼠标划词直接翻译与悬浮图标取词。
   - `Crossword`：划词翻译与 `Ctrl+C+C`。
   - `Incremental`：按住键增量翻译。
   - `ClipboardMonitor`：剪贴板监听翻译。
   - `ScreenshotTranslate`：截图翻译 OCR 结果。
   - `SilentOcr`：静默 OCR 写入剪贴板结果。
5. 划词翻译取词失败时按 `CrosswordFetchFailedFallbackTarget` 分支：
   - 划词翻译调用 `GetTextAsync(showFailureFeedback: false)`，避免共用取词方法提前显示主窗口；失败反馈统一由 `HandleCrosswordFetchFailed()` 处理。
   - `InputTranslate`：清空输入并显示主窗口，回退到输入翻译；输入框会临时显示，不改写隐藏输入框设置。
   - `ShowWindow`：仅显示主窗口，保留当前输入和结果。
   - `NotifyOnly`：仅发送托盘通知，不显示或激活主窗口，保留当前输入和结果。

### 触发失败的通知策略
- 启动或退出全屏后恢复全局热键时，若遇到系统占用会进行有限退避重试；瞬时冲突保持静默，重试成功后自动恢复，只有全部重试失败才标记冲突并提示。用户手动修改为冲突热键时仍立即提示；修改快捷键、禁用全局热键、进入全屏暂停状态或退出应用时会取消旧重试。
- 服务未配置（如截图翻译的 OCR 服务、替换翻译服务、TTS 等）：弹出 MessageBox（OK/Cancel），点击确定自动打开设置窗口并定位到对应配置页。业务入口收敛到 `Helper.PromptConfigureService`，弹窗显示收敛到 `AppMessageBox`，活动窗口优先、透明 owner 兜底。
- 运行时失败（如 OCR 识别异常、语言检测失败）：在当前窗口内通过 **Snackbar** 提示；静默类操作（静默 OCR、截图翻译异常）会先 `Show()` 主窗口再弹 Snackbar，确保用户可见。
- 剪贴板监听启停、划词取词失败回退选择“仅通知”时：使用系统 **Toast** 托盘通知，无需显示主窗口。

### 软件内热键
- 主窗口、OCR 窗口、图片翻译窗口通过 `InputBindings` 绑定 `HotkeySettings.*Hotkey.Key`。
- 软件内热键不经过系统级注册，焦点窗口内生效。

### 全局热键保留规则
- `Ctrl + C` 是系统复制和划词取词保留热键。
- 全局热键设置对话框会用 `HotkeyMapper.TryGetReservedGlobalHotkeyMessageKey()` 给出提示并禁用保存。
- 注册阶段仍会在 `HotkeyMapper.SetHotkey()` 二次拦截，避免配置文件手工写入导致误注册。

### 托盘状态联动
- `HotkeySettings.UpdateTrayIconWithPriority()` 优先级：
  1. `DisableGlobalHotkeys` -> `NoHotkey` 图标
  2. `IgnoreHotkeysOnFullscreen` -> `IgnoreOnFullScreen` 图标
  3. 默认 -> 正常图标

## 关键数据结构/配置
- `HotkeySettings.RegisteredHotkeys`：统一热键定义清单与适用窗口类型。
- `HotkeyType`：`Global/MainWindow/SettingsWindow/OcrWindow/ImageTransWindow`。
- `GlobalHotkey.IsConflict`：注册冲突状态。
- 触发策略配置：
  - `DisableGlobalHotkeys`
  - `IgnoreHotkeysOnFullscreen`
  - `CrosswordTranslateByCtrlSameC`
  - `IncrementalTranslateKey`
  - `PreferUiaForSelectedText`
  - `SelectedTextFetchTimeoutMs`
  - `TextSeparatorHandleType`
  - `TextSeparatorHandleScopes`
  - `CrosswordFetchFailedFallbackTarget`
  - `IsMouseSelectionTranslationEnabled`
  - `IsMouseSelectionIconEnabled`
  - `HideInput`、`HideInputWithLangSelectControl`
- 输入区有效显隐状态：
  - `IsInputActuallyHidden`：持久隐藏设置叠加输入翻译临时显示后的实际隐藏状态。
  - `IsInputBoxVisible`：主输入框实际可见状态。
  - `IsLanguageSelectControlVisible`：语言选择控件实际可见状态。

## 关键文件
- `STranslate/Core/HotkeySettings.cs`
- `STranslate/Helpers/HotkeyMapper.cs`
- `STranslate/Helpers/ForegroundFullscreenMonitor.cs`
- `STranslate/Helpers/CtrlSameCHelper.cs`
- `STranslate/Services/MouseHookService.cs`
- `STranslate/Services/MouseSelectionService.cs`
- `STranslate/Helpers/ClipboardMonitor.cs`
- `STranslate/ViewModels/MainWindowViewModel.cs`
- `STranslate/Views/MainWindow.xaml`

## 常见改动任务
- 新增全局热键：在 `HotkeySettings` 增加字段、`RegisteredHotkeys` 声明、`HandleGlobalLogic` 映射。
- 新增软件内热键：在对应窗口 XAML `InputBindings` 绑定 `HotkeySettings` 键值。
- 解决热键冲突：优先查看 `GlobalHotkey.IsConflict` 与 `HotkeyMapper.SetHotkey` 异常日志。
- 调整全屏忽略策略：统一改 `HotkeyMapper.ShouldSkipHotkey()` 与 `HotkeySettings.WithFullscreenCheck()`。
- 新增模拟复制类取词入口：必须接入 `SelectedTextFetchTimeoutMs` 并明确 `TextSeparatorHandleScope`，避免新增入口与现有入口处理不一致。
- 新增输入翻译入口：优先复用 `InputClear()`，确保隐藏输入框时仍会临时显示输入区并正确聚焦。
- 调整触发后的窗口激活：保持所有显示入口调用 `ActivateForegroundWindow()`；普通/强制策略由 `WindowActivationContext` 统一选择，在需要强制置前的触发源边界压入作用域，不在具体窗口显示逻辑中增加来源分支。
