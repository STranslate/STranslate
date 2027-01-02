# 图片翻译链路

## 模块职责
- 管理图片翻译独立窗口/精简窗口的导入、截图、重试、标注图、矢量译文覆盖和静态贴图显示。
- 维护图片翻译专用 OCR 服务与翻译服务绑定，避免普通 OCR 服务误入需要坐标的流程。
- 对 OCR 结果执行结构化投影、分段逻辑、翻译分发、文字覆盖回写和图片级文本选中。
- 约束 OCR 插件坐标框支持声明、结构化分段返回方式和本地 `Smart` 分段回退策略。

## 关键入口
- `STranslate/ViewModels/ImageTranslateWindowViewModel.cs`
  - `ExecuteAsync` 接收截图或导入的位图，处理当前图片时传空参数。显式重试先使 OCR 快照失效，再从窗口原图构造请求。
  - `ApplyLayoutAnalysis(OcrResult)`：按分段模式生成 `OcrLayoutBlock`。
  - `ImageTranslateRenderer.CreateTranslatedOverlay(...)`：生成译文矢量绘制文档和原图坐标系中的选择框。
  - `RefreshSelectableOcrWords()`：在原文标注图和矢量译文视图之间切换图片文本选中数据源。
- `STranslate/Views/ImageTranslateWindow.xaml` / `ImageTranslateCompactWindow.xaml`
  - `Standalone`：原独立窗口，保留服务、语言、文本框和完整工具栏。
  - `Compact`：无标题精简窗口，图片区贴回截图选区，底部预留悬浮核心按钮区。
- `STranslate/Core/PinnedWindowController.cs` / `STranslate/Views/PinnedImageTranslateWindow.xaml`
  - 把已完成的 Compact 结果保存为静态快照；贴图窗口不再持有 ViewModel，也不重新执行 OCR 或翻译。
  - 截图开始前临时 cloak 全部贴图，截图结束后恢复，避免旧贴图进入新截图。
- `STranslate/Core/Screenshot.cs`
  - `GetScreenshotCaptureAsync()`：调用 `ScreenGrabber.CaptureWithRegionAsync`，截图时直接回传选区物理坐标，无需事后反推。
  - 精简窗口模式下传 `padImage: false`，关闭 ScreenGrab 对 <64px 小截图的背景画布 padding 扩展，保证 `bitmap.Size == 选区物理尺寸`，避免贴回时 Viewbox 把 padding 图缩放导致原始内容缩小；其他窗口模式保留默认 padding 行为。
- `STranslate/Core/OcrLayoutAnalyzer.cs`
  - `AnalyzeBlocks(OcrResult, LayoutAnalysisMode)`：分段逻辑入口。
  - `Auto` / `Provider` / `Smart` / `NoMerge`：图片翻译分段策略。
- `STranslate/Core/OcrLayoutBlock.cs`
  - 图片翻译内部分段块，记录段落框、行框、分段来源和置信度。
- `STranslate/Core/ImageTranslateTextOverlayLayout.cs`
  - 计算覆盖层矩形、擦除矩形、字体大小、多行回退、裁剪策略和主题色。
- `STranslate/Services/OcrService.cs`
  - `GetImageTranslateOcrServices()` / `GetImageTranslateOcrServiceOrDefault()`：图片翻译 OCR 服务筛选和兜底。
- `STranslate/Services/TranslateService.cs`
  - `ImageTranslateService`：图片翻译专用翻译服务。
- `STranslate.Plugin/IOcrPlugin.cs`
  - `IOcrPlugin.SupportBoxPoints()`、`OcrRequest`、`OcrResult`、`BoxPoint`。

## 从入口到结果
1. 入口来自主窗口图片翻译命令、图片翻译窗口导入文件、剪贴板图片、重新执行或窗口内截图。
2. 主窗口图片翻译入口会先隐藏已打开的图片翻译独立窗口或精简窗口，再截图，避免把旧结果截入新图片。
3. `IScreenshot.GetScreenshotCaptureAsync()` 调用 `ScreenGrabber.CaptureWithRegionAsync`，截图时即回传选区物理坐标；精简窗口优先按该坐标贴回选区，仅异常情况下回退到光标附近定位。
4. `Settings.ImageTranslateWindowMode` 决定使用 `ImageTranslateWindow` 还是 `ImageTranslateCompactWindow` 承载同一个 `ImageTranslateWindowViewModel`。
5. `ImageTranslateWindowViewModel.ExecuteAsync(bitmap)` 清空旧状态，按本次画质生成冻结的 `_sourceImage` 并显示原图。BMP、PNG 直接复制像素，JPEG 复制原有画质的解码结果。OCR 请求单独按当前格式编码。重试与 [OCR 窗口](flow-ocr-image.md#ocr-窗口执行) 共用转换逻辑。
6. `RefreshOcrEngines()` 让图片翻译窗口的选中项和本次执行使用同一个 OCR 实例。配置了专用服务时只使用该服务，即使它在主列表中已禁用。初始化失败、查询坐标能力抛错或不支持坐标时停止识别并保留选择，用户可以重试或手动切换。展开下拉框时才逐个查询其他候选的 `SupportBoxPoints()`。只有未指定专用服务时，才自动选择已启用且支持坐标的 OCR 服务。
7. 宿主用真实图片尺寸构造 `OcrRequest(data, Settings.ImageTranslateOcrLanguage, bitmap.Width, bitmap.Height)`，插件必须返回图片像素坐标 `BoxPoints`。
8. `ImageTranslateOcrSnapshot` 深复制插件成功返回的文本、区域、段落、行、词及坐标，保留扁平结果与结构行共享的对象关系。`Utilities.PrepareOcrResult()` 对只有 `Regions` 的结果投影出兼容的 `OcrContents`。开启自动复制时仅在新识别成功后写入剪贴板。
9. `ApplyLayoutAnalysis()` 从快照生成 `OcrLayoutBlock`。[OcrAnnotation](../STranslate/Helpers/OcrAnnotation.cs) 保存原文框坐标，首次显示标注图时才绘制，重复切换复用同一张图。重排、重试、换图和关闭窗口时清除旧标注。
10. `OcrWordBuilder.CreateFromLayoutBlocks()` 使用布局块保留的原始 OCR 内容生成原文选区，分段之间保留换行。
11. 获取 `TranslateService.ImageTranslateService`，该服务必须是 `ITranslatePlugin`，词典类服务不会进入图片翻译翻译列表。
12. 整张图片在 OCR 请求前固定规则、源/目标语言和检测配置快照。布局分块后经 `DirectTranslationRunner` 各自后台替换，检查非空，再把同一请求文本交给语言检测和翻译插件；规则不会跨布局块匹配，也不会修改已经发给 OCR 的图片。语言识别失败时使用配置的回退语种继续翻译，与替换翻译入口一致，关闭前置替换时也遵循此策略。成功译文经 `ImageTranslateTextOverlayLayout.NormalizeOverlayText()` 收敛空白，保存在原始块到译文的映射中。`ApplyTranslationResult()` 创建显示副本并从选择文字生成全文。
13. `CreateTranslationResult()` 只绘制成功块的译文覆盖，但独立合并全部块的选择数据：成功块使用译文坐标，预处理错误、空结果或插件失败的块保留 OCR 原文和原始坐标，全部失败仍可选择原文。顺序和全文索引统一重建，精简窗口和贴图的复制全文也保留失败块。失败在结束后汇总提示一次；预处理错误按规则 ID 和错误类型去重，并附一条稳定选取的本地化规则名称及具体原因（如超时、输出超限或正则位置）。每个绘制项保存覆盖背景、裁剪范围、阴影和 `FormattedText`；选择框保持原图像素坐标，不再创建超采样结果位图。
14. `ImageZoom` 在同一个 Viewbox 内按“原图 → 矢量译文 Overlay → 文字选择高亮”绘制，图片缩放、拖动和 DPI 变换会同步作用于三层。
15. `Settings.IsImTranShowingAnnotated` 控制显示标注图还是原图加译文 Overlay；图片文本选中同步切换为原文块或译文块。
16. Compact 结果完成后可通过贴图按钮或可选窗口快捷键创建静态贴图；创建成功后关闭 Compact，后续截图翻译使用新的窗口和执行链路。

## 窗口模式
- 设置 → 通用 → 立即翻译提供独立开关：切换图片翻译 OCR 服务、翻译服务、语言和分段后立即重新翻译，默认开启，关闭后沿用手动重新执行的行为。
- 语言开关覆盖 `ImageTranslateOcrLanguage`、`ImageTranslateSourceLang` 和 `ImageTranslateTargetLang`；分段开关对应 `LayoutAnalysisMode`。独立窗口与精简窗口共用 ViewModel，因此都适用。
- 自动重新执行仅在窗口持有图片且空闲时触发。分段变化复用 OCR 快照重排，翻译服务或翻译语种变化复用当前分块。切换标注与译文只更新显示。手动重试和换图始终重新识别。
- 每次执行校验 OCR 服务与插件实例、识别语种、图像质量、模板 ID 及正文指纹。任一变化都会重新识别。原服务失效时阻止自动把旧图交给另一兜底服务。快照仅属于当前窗口，取消、换图或释放时清理。迟到的旧请求无法覆盖新图。
- `Standalone` 保留可缩放、可调整大小的独立窗口，可在设置中选择。
- `Compact` 是默认模式，使用无标题、不可缩放、非任务栏、**完全透明**窗口，窗口本身无背景色；屏幕上只看到截图内容 + 悬浮按钮条（按钮条自带半透明胶囊背景）。
- 精简窗口的图片始终钉在截图选区的物理屏幕位置（贴图位置不变铁律）；按钮条作为悬浮额外内容，根据空间自动选择位置：
  - 横向：按钮条窄于选区时居中；宽于选区时贴左缘向右延展，右边放不下则镜像向左延展。
  - 纵向：默认在图片下方；下方放不下翻上方；上下都放不下则叠加在图片底部之上（按钮条 ZIndex 高于图片）。
- 布局算法在 `ImageTranslateCompactWindowPlacement.CreateLayout`，返回窗口矩形、图片偏移、按钮条位置与 `ToolbarSide`（`Below`/`Above`/`Overlay`），由 `ImageTranslateCompactWindow.ApplyLayoutToVisualTree` 换算成 DIP 应用到 `ImageZoom` 与按钮条 `Border`。
- 精简窗口不支持图片拖拽、滚轮缩放或双击复位，底部只保留关闭、复制/全选、标注切换、重新截图、重新执行和设置等核心按钮。
- 精简窗口按 `Esc`、点击窗口外部或再次触发图片翻译关闭；右键菜单、由菜单打开的保存对话框和窗口内部文字选择不会触发外部关闭。
- 精简窗口不显示右侧文本框，`Settings.IsImTranShowingTextControl` 只影响独立窗口。

## Compact 静态贴图
- 只有已完成且具有有效译文 Overlay 的 Compact 结果可以贴图；执行中、失败或无覆盖结果时贴图按钮保持禁用。
- 贴图入口包括 Compact 工具栏按钮和 `HotkeySettings.PinImageTranslateHotkey` 窗口快捷键；快捷键默认 `Ctrl+T`，支持用户修改或清空。
- 贴图快照与源窗口共享同一个冻结的原图，窗口关闭后仍可切换图层并复制文字。快照另存译文 Overlay、原文/译文选择数据和截图物理矩形，不保留编码流、OCR 标注图、翻译服务或 `ImageTranslateWindowViewModel`。按“实际大小”显示时，`ImageZoom` 采用与画布相同的像素尺寸，避免因文件 DPI 再次缩放。
- 显示原图时使用未经标注的 `SourceImage` 且关闭 Overlay；显示译文时使用同一原图并叠加静态 `TranslationOverlay`。
- 贴图窗口无标题栏和工具栏，右键菜单支持复制全文、复制选区、原图/译文切换和关闭；获得焦点后可通过 `HotkeySettings.SwitchImageHotkey`（默认 `Ctrl+/`）切换原图/译文，跟随快捷键配置实时更新；文字区域可选择复制，空白区域可拖动，方向键可微调位置，`Esc` 或空白处双击关闭。
- 每个贴图只有一个无边框置顶 HWND；失焦时在同一透明窗口内绘制轻量阴影，获得键盘焦点后切换为蓝色辉光，明确当前接收 `Esc`、方向键和复制操作的贴图，不创建伴随窗口。
- `PinnedCaptureCoordinator` 使用非排队门控：截图进行中再次触发会直接忽略；截图前关闭贴图右键菜单并 cloak 所有贴图，截图结束后统一恢复。

## 分段模式
- `Auto` 默认启用。按原图坐标与文本核对服务商段落覆盖的行或词。采用可信段落，未覆盖行、重复归属、明显跨栏或行距异常的部分交给 `Smart`。只有段落框时也能保留整段位置。
- `Provider`：只使用服务商结构化 `Regions -> Paragraphs -> Lines`；缺失结构化分段时退化为 `NoMerge`，不自行猜段落。
- `Smart` 对插件原始块做本地分段。`NoMerge` 按原始块逐块翻译。插件只返回结构化数据时，两种模式都从原始行开始处理，跳过宿主为普通 OCR 合成的段落投影。
- 缺少有效坐标的文字保留在翻译结果和复制全文中，跳过对应位置的覆盖绘制与鼠标命中。

## Smart 分段策略

1. 沿原始四边形的文字基线分组，把每组投影到阅读方向。竖排内容从上到下读取，列从右向左。分析使用投影坐标，图片覆盖、选区仍使用原图像素。
2. 先建立视觉行，记录同行候选、菜单和跨行重复的留白。保留表格单元格之间的间隙，在各单元内谨慎合并词与前置图标。遇到行内字词框时，先核对其文字和位置，缺字或标点不一致时保留原行。
3. [GapTree](../STranslate/Core/GapTree.cs) 接收行段及其矩形。扫描相邻行的空白交集，得到有限起止行的竖切线。相邻切线围出的栏在上下行间延续或分叉，形成布局树。按前序遍历各区，同级区按左边缘排列。这样通栏标题先于栏内正文，左栏及其子栏先于右栏。
4. `OcrParagraphAnalyzer.cs` 沿区域内的相邻行记录段落边界。行高、间距、缩进和断词共同决定能否续行。服务商明确的 `LineBreak`、菜单、表格单元格和新列表项提供分隔依据。遇到 `LineWrap` 或 `Hyphen` 时保留续行提示。
5. 对孤立行分别检查与上段末行、下段首行的对齐和间距。两个方向都有依据时保留独立，禁止跨区修正。最后检查段内标题、缩进和短尾行后的分界，按连续行范围生成原文块，并保留来源、行号和原图框。

算法参考 [GapTree 布局树](https://github.com/hiroi-sora/GapTree_Sort_Algorithm/tree/281987caf36a9f5a7b40e8fcb690a7634502cab4)和 [Umi-OCR 段内分析](https://github.com/hiroi-sora/Umi-OCR/blob/83173efc4f4453b41223ea96d63d44534bf0505c/UmiOCR-data/py_src/ocr/tbpu/parser_tools/paragraph_parse.py)。

## 分段回放

修改同行合并、分栏或段落规则后，在 `src` 目录运行离线回放。详细日志会列出每张图的分组、误合并、误拆分、逆序和耗时。

```powershell
dotnet test Tests/STranslate.Tests/STranslate.Tests.csproj -c Debug --filter FullyQualifiedName~OcrLayoutReplayTests --logger "console;verbosity=detailed"
```

回放固定脱敏文字和原图坐标，检查每行恰好输出一次。异段行被分到同一块计为误合并，同段行被分到不同块计为误拆分。F1 按同段行对计算。样本来源、筛选条件和许可见[数据说明](../Tests/STranslate.Tests/Fixtures/OcrLayout/NOTICE.txt)。

| 仓库样本 | 检查范围 | 引入 GapTree 和双向修正后的结果 |
| --- | --- | --- |
| HierText-50 | 50 张图片的 530 行人工标注，仅评估分组 | 保留 530 行，误合并 42 对，误拆分 104 对，F1 为 66.20% |
| GapTree | 6 份样本共 256 行，其中 64 行标注了分组与顺序，另查侧栏 14 对标题和按钮 | 保留 256 行，标注区误合并、误拆分和逆序均为 0 |

重构时另取同一验证集后续 100 张图片复核。合计 150 张、1529 行，误合并从 359 对降至 326 对，误拆分从 466 对降至 454 对，F1 从 59.10% 升至 60.92%。仓库内的回放命令仅使用上表两份样本。

## 结构化 OCR 与插件契约
图片翻译对 OCR 插件的要求比普通 OCR 更高：

- 必须 override `IOcrPlugin.SupportBoxPoints()` 并返回 `true`。
- 必须为文本块返回图片像素坐标 `BoxPoints`。
- 可以只返回扁平 `OcrResult.OcrContents`，宿主会用 `Smart` 分段。
- 如果服务商能返回区域/段落/行，插件应填充 `OcrResult.Regions`。
- 内置百度 OCR 使用 `paragraph=true` 获取 `paragraphs_result.words_result_idx`，再把对应 `words_result` 行组装成 `OcrRegion -> OcrParagraph -> OcrContent`。
- Google 根据 `fullTextAnnotation` 的块、段落和字符换行标记恢复行。与 `textAnnotations` 同时存在时复用对应的词，局部结构冲突时由扁平结果补足。
- 腾讯 `GeneralBasicOCR` 读取 `AdvancedInfo` 中的 `Parag.ParagNo`，连续同号行组成段落。缺号和损坏的扩展信息会中断当前段落。`GeneralAccurateOCR` 沿用扁平行。
- 微信内置 OCR 优先使用 `SinglePos` 的有效四角，缺失时回退到行矩形。`OneResult` 提供字级文字与可用的原图坐标。
- 有道把每个 `region` 映射为一段，保留各行、字框与排版方向。OCR.Space 保留原行及词框。两者都提供扁平行供普通 OCR 使用。
- `OcrResult.OcrContents` 仍是兼容旧插件和旧调用链的扁平结果；结构化插件可以同时填充它，也可以只填充 `Regions`。
- 如服务商返回归一化坐标，插件需要使用 `OcrRequest.PixelWidth` / `PixelHeight` 换算成图片像素坐标后再写入 `BoxPoints`。
- 插件不要按屏幕缩放或窗口缩放改写坐标；图片翻译使用图片自身的像素坐标。

插件可以给行填写 `OcrContent.Words`。若插件的扁平结果是词级框，结构行里的词应与扁平词使用相同文本和坐标，方便 `Auto` 识别同一来源。建议把每个语义段落或表格单元项作为一个 `OcrParagraph`。

## 译文覆盖策略
- 结果视图保留原始截图作为 `ImageZoom.Source`，由单个 retained-mode `ImageTranslateOverlay` 控件绘制全部译文；不为每个文本块创建独立 WPF 控件，也不生成常驻结果位图。
- 覆盖层不直接使用截图背景采样颜色，而是跟随软件主题：
  - 浅色主题：浅色覆盖层 + 黑字。
  - 深色主题：深色覆盖层 + 白字。
- 擦除区域优先来自 `OcrLayoutBlock.LineBoxPoints`，尽量只擦除原文行；缺少行框时退回 block 外接框。
- 段落框与行框范围不一致时，译文选区取两者并集，避免只按段落框的局部高度缩小字号。
- 字体大小按完整译文选区动态拟合；原文单行块先按单行渲染，最小字号仍放不下时才扩展为多行区域，扩展高度最多约为原行高的 `3.2` 倍。
- 所有多行译文统一使用 `1.24 × 字号` 作为基础行高，字号测量与最终绘制使用相同规则，不区分译文语言。
- 多行译文达到至少 3 行且排版高度不足原选区 90% 时，会按实际行数自适应增加行高，最大不超过 `2.0 × 字号`；仍有余量时整体垂直居中。
- 如果最小字号仍放不下，保留裁剪/截断保护，避免文本绘制溢出到相邻区域。
- 覆盖文本会先归一化空白，减少翻译服务返回的多余换行和空格破坏布局。

## 图片文本选中
- `ImageZoom` 使用 `OcrWords` 模拟图片上的文本选中。
- 标注图显示时，`OcrWords` 来自原始 OCR 坐标和原文文本。
- `SourceLineIndices` 记录各来源词所在的视觉行。原文选择沿用分段器确定的顺序，字符框按原四边形插值得到，避免用屏幕纵坐标打乱竖排和倾斜行。
- 译文先保留文本、视觉行范围和行框，命中或拖选时才计算并缓存相关行的字符框。跨行拖选时完整覆盖的中间行直接使用行框。复制全文保留裁剪掉的文字，无需计算字符框。贴图独立保存选择状态和字符框缓存。
- 鼠标拖动可按字符选中；在文字上双击会选中当前视觉行，自动换行的译文只选中点击所在行。
- 未选择文字时复制图片继续使用原图；“保存图片”按原图分辨率导出当前图片显示内容：标注模式保存 OCR 标注图，译文模式临时栅格化原图与译文 Overlay。文字选择高亮、窗口缩放和工具栏不会进入导出结果，临时位图也不会由 ViewModel 常驻持有。
- 缺少坐标框时显示无位置信息提示，图片上无法可靠模拟选区。

## 服务绑定与配置
- OCR 专用绑定：`ServiceSettings.ImageTranslateOcrSvcID`，由图片翻译窗口的 OCR 选择写入。
- 翻译专用绑定：`ServiceSettings.ImageTranslateSvcID`，由图片翻译窗口的翻译服务选择写入。
- 服务缺失或插件被删除时，启动加载会重置失效的图片翻译服务 ID。
- `Settings.ImageTranslateWindowMode` 控制图片翻译结果使用独立窗口或精简窗口，默认 `Compact`；已有配置继续使用已保存的模式。
- `Settings.LayoutAnalysisMode` 是分段模式配置，默认 `Auto`，序列化支持 `auto`、`provider`、`smart`、`noMerge`；旧未知值归一为 `Auto`。
- `Settings.IsImTranShowingAnnotated` 控制标注图/原图加矢量译文 Overlay 显示。
- `Settings.IsImTranShowingTextControl` 控制图片翻译窗口文本区域显示。
- `Settings.ImageTranslateOcrLanguage` 控制图片翻译 OCR 识别语言，独立于截图翻译、静默 OCR 和 OCR 窗口。
- `Settings.IsImageTranslateCompactOcrLanguageVisible` 控制精简窗口底部工具条是否显示图片翻译 OCR 识别语言选框，默认隐藏。
- `HotkeySettings.PinImageTranslateHotkey` 控制 Compact 窗口内的贴图快捷键，默认 `Ctrl+T`。
- `Settings.ImageTranslateSourceLang` / `ImageTranslateTargetLang` 控制图片翻译语言。
- `Settings.ShowImageTranslateItemInNotifyIconMenu` 控制托盘菜单是否显示图片翻译入口。

## 错误处理
- 图片翻译 OCR 服务未配置：`Helper.PromptConfigureService()` 弹出配置提示并定位到 `OcrPage`。
- 图片翻译翻译服务未配置：窗口内 `_snackbar.ShowWarning("NoTranslateService")`。
- OCR 失败、翻译异常或运行时异常：窗口内 Snackbar 提示，日志写入 `ImageTranslateWindowViewModel` logger。
- 语言检测失败后提示 `LanguageDetectionFailed`，按配置的回退语言继续翻译。
- 用户取消、换图或关闭窗口时取消在途操作，忽略迟到结果。

## 内存与生命周期
图片翻译窗口的内存释放主要涉及窗口视觉树、消息提示控件和 ViewModel 所有权。精简窗口与独立窗口都使用独立 DI scope，并在关闭时显式拆解各自的长生命周期持有链：

- **窗口视觉树泄漏（已修复）**：精简窗口每次截图翻译都新建并 `OnDeactivated → Close()` 关闭。旧版 `ui:InfoBar` 会被 WPF 静态 `System.ComponentModel.PropertyDescriptor._propertyMap` 通过 `MS.Internal.ComponentModel.DependencyObjectPropertyDescriptor` 注册 `PropertyChangeTracker`，窗口关闭后反向钉死整窗及其 BitmapSource 原生帧缓冲。
  - 根因修复：`SnackbarContainer`、图片翻译/OCR 窗口的内联提示和热键冲突提示统一改用纯 WPF `NoticeBar`，应用代码不再创建 iNKORE `InfoBar`。
  - Snackbar 所有权：删除窗口 XAML 上的 `SnackbarBehavior` 预挂载；全局 `Snackbar` 首次向某个窗口显示消息时才把一个 `SnackbarContainer` 加入该窗口，并在 `Window.Closed` 时从视觉树移除并 `Dispose()`。
  - 容器清理：`SnackbarContainer.Dispose()` 幂等停止自动隐藏计时器和可控 Storyboard，解绑 `NoticeBar` 事件并清除 action callback；释放后再次 `Show()` 会抛出 `ObjectDisposedException`。
  - 防御性清理：`ImageTranslateCompactWindow.OnClosed` 在释放独立 DI scope 前继续调用 `DetachVisualTree()`，清除子元素、`Content` 和 `DataContext`，避免后续新增控件重新把整窗生命周期延长。
  - 独立窗口的 iNKORE `TitleBarControl` 会通过 `DependencyPropertyDescriptor` 监听父窗口的 `WindowStyle` / `ResizeMode`；普通 `Window.Close()` 不会触发其视觉父级清理。`ImageTranslateWindow.OnClosing` 会显式解除这两个监听并替换 modern window template，`OnClosed` 再清空内容、输入绑定和 `DataContext`。

- **ViewModel 被 DI root scope 钉住（两个图片翻译窗口均已修复）**：`ImageTranslateWindowViewModel` 注册为 `Transient` 且实现 `IDisposable`。Microsoft.Extensions.DI 会跟踪从 **root provider** 解析的 Disposable Transient 服务，窗口手动调用 `Dispose()` 也不会把实例从 root scope 的 `_disposables` 列表移除；实例要到应用退出、根容器释放时才解除引用。
  - 修复：精简窗口和独立窗口都改用 `Ioc.Default.CreateScope()` 解析 VM，`OnClosed` 时 `scope.Dispose()` 释放 VM，使其脱离 root 跟踪列表。
  - **该类累积的条件**：①Disposable Transient VM 从 root provider 解析；②窗口反复新建关闭。只有同时满足才会按窗口创建次数在 root scope 中累积。

- **其他窗口的同类修复**：`OcrWindow`、`WelcomeSetupWindow`、`SettingsWindow` 的 transient VM 同样会从 root provider 解析，现已统一改用 `Ioc.Default.CreateScope()` 解析，`OnClosed` 经 `ModernWindowLifecycle.Release(this, _serviceScope.Dispose)` 释放。
  - `OcrWindow` / `WelcomeSetupWindow` 的 VM 实现了 `IDisposable`，关闭时释放 scope 会触发 `Dispose()`，取消对 `OcrService` / `Settings` 等单例的事件订阅。
  - `SettingsWindowViewModel` 未实现 `IDisposable`，但其各页面与页面 VM（如 `HistoryViewModel`）为 `Scoped` 注册，从 root provider 解析会被 root scope 跟踪、`Dispose()` 永不触发；改用独立 scope 后关闭窗口即可释放已解析的页面 VM，触发其 `Dispose()` 取消全局订阅。
  - `SettingsWindow.OnClosed` 在释放 scope 前还会清空 `RootFrame.Content` 并解绑导航事件，避免长期页面通过 `Frame` 反向持有已关闭窗口。

- **译文矢量覆盖（已优化）**：
  - 结果视图直接复用已缓存并 `Freeze` 的 `_sourceImage`，译文由 `ImageTranslateOverlay` 按原图坐标执行 retained-mode 矢量绘制。
  - 旧版按图片尺寸进行 2–4 倍超采样并生成 `RenderTargetBitmap`；该结果位图和对应常驻原生帧缓冲已移除。标注图仍只按原始分辨率生成。
  - Overlay 文档随 ViewModel 清理，窗口关闭时再由现有视觉树与 DI scope 释放链断开引用。

- **回归测试**：`SnackbarLifecycleTests` 覆盖 `NoticeBar.IsOpen` 可见性、容器重复释放、显示/隐藏动画最终状态，以及 `NoticeBar`/`SnackbarContainer` 在重复创建释放后可被 GC 回收；`ModernWindowLifecycleTests` 验证 modern 窗口关闭后 `WindowStyle` / `ResizeMode` 的属性描述符 tracker 已移除，并验证视觉树引用被清空。

- **诊断方法**：复现泄漏后用 `dotnet-gcdump report` 看是否有 `ImageTranslateCompactWindow`/`ImageTranslateWindowViewModel` 实例数随操作次数线性增长；用 `dotnet-dump analyze` 的 `gcroot <地址>` 追踪引用链，确认是 `PropertyDescriptor._propertyMap` 静态链还是 `ServiceProviderEngineScope._disposables` 钉住。

## 关键文件
- `STranslate/ViewModels/ImageTranslateWindowViewModel.cs`
- `STranslate/Views/ImageTranslateWindow.xaml.cs`
- `STranslate/Views/ImageTranslateCompactWindow.xaml`
- `STranslate/Controls/NoticeBar.xaml`
- `STranslate/Controls/SnackbarContainer.xaml`
- `STranslate/Controls/ImageTranslateOverlay.cs`
- `STranslate/Core/Snackbar.cs`
- `STranslate/Core/ImageTranslateOverlayDocument.cs`
- `STranslate/Helpers/ImageTranslateRenderer.cs`
- `STranslate/Helpers/ModernWindowLifecycle.cs`
- `STranslate/Core/Screenshot.cs`
- `STranslate/Core/PinnedWindowController.cs`
- `STranslate/Views/PinnedImageTranslateWindow.xaml`
- `STranslate/Core/OcrLayoutAnalyzer.cs`
- `STranslate/Core/GapTree.cs`
- `STranslate/Core/OcrLayoutPreprocessor.cs`
- `STranslate/Core/OcrParagraphAnalyzer.cs`
- `STranslate/Core/OcrReadingBox.cs`
- `STranslate/Core/OcrLayoutBlock.cs`
- `STranslate/Core/ImageTranslateOcrSnapshot.cs`
- `STranslate/Core/ImageTranslateTextOverlayLayout.cs`
- `STranslate/Core/LayoutAnalysisModeJsonConverter.cs`
- `STranslate/Services/OcrService.cs`
- `STranslate/Services/TranslateService.cs`
- `STranslate.Plugin/IOcrPlugin.cs`
- `Tests/STranslate.Tests/OcrLayoutAnalyzerTests.cs`
- [OcrLayoutReplayTests.cs](../Tests/STranslate.Tests/OcrLayoutReplayTests.cs) 和[分段回放](#分段回放)
- `Tests/STranslate.Tests/ImageTranslateOcrCacheTests.cs`
- `Tests/STranslate.Tests/ImageTranslateTextOverlayLayoutTests.cs`
- `Tests/STranslate.Tests/ImageTranslateOverlayTests.cs`
- `Tests/STranslate.Tests/PinnedImageTranslateTests.cs`
- `Tests/STranslate.Tests/ModernWindowLifecycleTests.cs`
- `Tests/STranslate.Tests/SnackbarLifecycleTests.cs`

## 常见改动任务
- 排查误合并时，同行碎片与重复结构看 `OcrLayoutPreprocessor.cs`，分栏和阅读顺序看 `GapTree.cs`，段落续行与分界看 `OcrParagraphAnalyzer.cs`，服务商与扁平结果的对应关系看 `OcrLayoutAnalyzer.cs`。用 `OcrLayoutAnalyzerTests` 和 `OcrLayoutReplayTests` 复核。
- 调整译文覆盖大小、裁剪、擦除范围或主题颜色：改 `ImageTranslateTextOverlayLayout`，并补 `ImageTranslateTextOverlayLayoutTests`。
- 接入服务商结构化 OCR：插件填充 `OcrResult.Regions`，并确保每个 `OcrContent` 有图片像素坐标 `BoxPoints`。
- 调整图片翻译 OCR 候选服务时，检查 `OcrService.SupportsBoxPoints()` 和 `GetImageTranslateOcrServices()`。
- 调整图片翻译翻译服务候选：改 `ImageTranslateWindowViewModel.OnTransFilter()` 或 `TranslateService.ImageTranslateService` 相关逻辑。
- 调整图片上选中文本行为：改 `RefreshSelectableOcrWords()`、`OcrWordBuilder` 或 `ImageZoom` 的选区逻辑。
- 调整精简窗口定位或关闭行为：改 `ImageTranslateCompactWindow` 的 `PlaceForCapture` / `PlaceOnPhysicalWindowBounds`，选区物理坐标由 `Screenshot.GetScreenshotCaptureAsync` 经 ScreenGrab `CaptureWithRegionAsync` 直接回传。
- 调整精简窗口布局/定位/按钮条翻向逻辑：改 `ImageTranslateCompactWindowPlacement.CreateLayout`，并补 `ImageTranslateCompactWindowPlacementTests` 对应场景；按钮条尺寸/间距常量在 `ImageTranslateCompactWindow`（`ToolbarWidth`/`GapH`/`GapV`/`WindowMargin`）。
- 排查/修复图片翻译窗口内存泄漏：优先看"内存与生命周期"章节。精简窗口关闭走 `ImageTranslateCompactWindow.OnClosed` → `DetachVisualTree` + `_serviceScope.Dispose`；独立窗口关闭走 `DetachModernWindowStyle` → `DetachVisualTree` → `_serviceScope.Dispose`；消息提示生命周期由 `Snackbar`、`SnackbarContainer` 和 `NoticeBar` 负责，禁止重新引入未配对 `DependencyPropertyDescriptor.AddValueChanged` 的控件。
