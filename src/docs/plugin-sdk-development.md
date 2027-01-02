# 插件 SDK 与开发范式

## 模块职责
- 定义插件开发接口、基础模型与运行时上下文能力。
- 说明插件从 `plugin.json` 到运行时服务实例的生命周期。
- 提供官方插件实现的共性范式，指导新插件快速落地。

## 关键入口
- `STranslate.Plugin/IPlugin.cs`
  - 所有插件共同入口：`Init(IPluginContext)`、`GetSettingUI()`、`Dispose()`。
- `STranslate.Plugin/IPluginContext.cs`
  - 插件可用能力：`HttpService`、`Logger`、`AudioPlayer`、`Snackbar`、`Notification`、语种检测、配置存储、主题应用。
- `STranslate.Plugin/IHttpService.cs`
  - 插件侧 HTTP 能力：普通 GET/POST、表单、下载、流式 POST、代理测试。
- `STranslate.Plugin/IAudioPlayer.cs`、`AudioData.cs`
  - 插件侧音频播放能力：兼容旧 `byte[]` / URL 调用，并支持显式描述 MP3、WAV 和裸 PCM。
- `STranslate.Plugin/ITranslatePlugin.cs`
  - 翻译/词典接口与基类：`TranslatePluginBase`、`LlmTranslatePluginBase`、`DictionaryPluginBase`。
- `STranslate.Plugin/IOcrPlugin.cs`、`ITtsPlugin.cs`、`IVocabularyPlugin.cs`
  - OCR/TTS/生词本插件接口。
- `STranslate.Plugin/PluginMetaData.cs`、`Service.cs`
  - 元数据模型与运行时服务模型。
- 官方插件样例
  - `Plugins/*/Main.cs`
  - `Plugins/*/plugin.json`

## 核心流程
### 从入口到结果：插件被加载并可调用
1. 插件目录包含 `plugin.json`、执行 dll、图标资源。
2. `PluginManager` 读取 `plugin.json`。启动时可根据预装插件的接口声明延迟加载程序集，其他插件通过反射定位实现 `IPlugin` 的类型。
3. `ServiceManager` 基于 `PluginMetaData` 恢复已有服务的配置、启用状态和顺序。
4. 首次执行或打开配置时，`Service.Initialize()` 获取实际类型、创建插件实例和 `PluginContext`，再调用 `Plugin.Init(Context)`。新建服务时会立即初始化以写入默认配置。
5. 设置页和欢迎向导都能请求 `GetSettingUI()`。每次调用都应创建新的设置控件，配置数据和设置 ViewModel 可由同一服务复用。两个窗口可能同时打开，插件长期缓存控件还会通过 WPF 自动化节点等引用留住已关闭的窗口。可参考 [OpenAI OCR](../Plugins/STranslate.Plugin.Ocr.OpenAI/Main.cs)。

### 从入口到结果：插件配置读写
1. 插件 `Init` 内调用 `context.LoadSettingStorage<T>()` 读取配置。
2. 修改配置后调用 `context.SaveSettingStorage<T>()` 持久化。
3. 服务销毁时由 `Service.Dispose()` 调用 `Context.Dispose()` 与 `Plugin.Dispose()` 释放资源。

## 关键数据结构/配置
### `plugin.json` 规范
- 必填字段（与 `PluginMetaData` 对应）：
  - `PluginID`：插件唯一 ID（升级与去重依据）。
  - `Name`
  - `Description`
  - `Author`
  - `Version`
  - `Website`
  - `ExecuteFileName`
  - `IconPath`

#### 预装插件的接口声明

预装插件在 `plugin.json` 的 `PluginInterfaces` 数组中列出入口类直接实现或从基类继承的业务接口。使用区分大小写的接口名，省略命名空间和公共基接口 `IPlugin`。例如 [OpenAI 翻译](../Plugins/STranslate.Plugin.Translate.OpenAI/plugin.json) 声明 `"PluginInterfaces": ["ITranslatePlugin", "ISharedPromptPlugin"]`。

- 主接口至少一项，可选 `ITranslatePlugin`、`IDictionaryPlugin`、`IOcrPlugin`、`ITtsPlugin`、`IVocabularyPlugin`。
- 若实现了 `ISharedPromptPlugin` 或 `ILlm`，也要列入。修改入口类或基类时同步更新清单，首次加载时宿主会核对声明与实际接口。
- 只有启动扫描预装目录时才采信声明。用户目录中的社区插件无需添加此字段。缺少声明、接口名未知、重复或格式无效时沿用反射识别。新安装时仍立即验证程序集。

### SDK 核心模型
- `PluginMetaData`：插件静态元信息 + 运行时路径与类型。
- `Service`：插件实例容器，含 `ServiceID`、`DisplayName`、`Options`。
- `AudioData`：待播放的音频字节与格式；裸 PCM 通过 `PcmAudioFormat` 指定采样率、声道、位深和编码。
- `TranslateRequest` / `TranslateResult`、`DictionaryResult`、`OcrRequest` / `OcrResult`、`VocabularyResult`：能力结果模型。
- OCR 模型：
  - `OcrRequest.PixelWidth` / `PixelHeight` 由宿主在截图 OCR、OCR 窗口和图片翻译中传入真实图片尺寸，旧插件可忽略。
  - `OcrResult.OcrContents` 是兼容旧插件的扁平文本块列表。
  - `OcrResult.Regions` 可返回结构化分段，层级为 `OcrRegion -> OcrParagraph -> OcrContent`。
  - `OcrContent.BoxPoints`、`OcrRegion.BoxPoints`、`OcrParagraph.BoxPoints` 均使用图片像素坐标；宿主不再接收归一化坐标单位声明。
- OCR 坐标能力：
  - `IOcrPlugin.SupportBoxPoints()` 默认返回 `false`，普通 OCR 不要求插件支持文本坐标框。
  - 图片翻译 OCR 服务必须 override `SupportBoxPoints()` 并返回 `true`，否则不会出现在图片翻译 OCR 选择列表。
  - 服务商能返回段落/区域结构时直接填充 `OcrResult.Regions`；`Auto` / `Provider` 模式会按是否存在有效 `Regions` 判断结构化分段。
  - 图片翻译专用链路、`Auto` / `Provider` / `Smart` 分段策略和结构化分段影响见 [flow-image-translation.md](flow-image-translation.md)。
- `LangEnum`：语言枚举，当前包含 `Uzbek`、`Uyghur`；新增语言时需要同步主程序语言检测、内置插件语言映射、本地化文本与双向文本布局规则。

### 图片翻译 OCR 插件要求
- 普通 OCR 插件仍只需要实现 `IOcrPlugin`；想进入图片翻译 OCR 下拉列表时，必须实现 `SupportBoxPoints() => true`。
- 如果返回结构化分段：
  - `OcrResult.Regions` 应按服务商真实区域、段落、行填充。
  - `OcrParagraph.Lines` 内的每个 `OcrContent` 应带文本和坐标。
  - `OcrContent.Words` 可携带按阅读顺序排列的词或字。明细不完整时保留行原文。扁平结果和结构行应共享对应词的文字与原图坐标，便于 `Auto` 匹配。
  - `OcrContent.IsVertical` 指明横竖排，未知时保留空值。`BreakAfter` 记录词尾或行尾断点，区分空格、段内折行、连字符断词和段落结束。服务商的前缀断点可记在前一词的末尾。
  - `OcrRegion.BlockType` 保留服务商返回的区域类型。区域、段落、行和词的 `RecognitionConfidence` 为 0～1 的可选识别置信度。宿主另行计算分段置信度。
  - `OcrParagraph.BoxPoints` 可直接返回服务商段落框；不返回时宿主会用行框求外接框。
  - `OcrRegion.BoxPoints` 可返回区域框；不返回不影响图片翻译。
- 如果只返回扁平 `OcrContents`：
  - 每个 `OcrContent` 仍必须有坐标框，否则图片翻译无法稳定覆盖和选中。
  - 宿主会使用本地 `Smart` 分段推断段落、表格和网格项。
- 坐标必须对应传入图片的像素空间；如服务商返回归一化坐标，插件需要用 `OcrRequest.PixelWidth` / `PixelHeight` 换算后再写入 `BoxPoints`。
- `BoxPoint.IsValidQuadrilateral()` 可校验顺序排列的四角。原点是合法顶点，词级位置只有单点时应保留词文本并省略词框。
- 插件侧不要把整张表格、整列列表或整页正文合成单个 `OcrContent`；这会让宿主无法恢复准确翻译粒度。

### HTTP 与流式接口
- 普通请求：使用 `GetAsync()`、`PostAsync()`、`PostFormAsync()`，通过 `Options` 传入请求头、查询参数、超时与内容类型。
- 大请求体可将 `HttpContent` 传给 `PostAsync()` 的 `content` 参数。内容类型由 `HttpContent.Headers.ContentType` 指定，宿主在请求结束时释放内容。重试需创建新实例。旧版宿主会把它当普通对象序列化，发布独立插件时要确认宿主支持该能力。可参考[内置 Google OCR](../Plugins/STranslate.Plugin.Ocr.Google/GoogleOcrContent.cs)。
- 下载：使用 `DownloadFileAsync()`，传入 `IProgress<DownloadProgress>` 获取下载进度。
- 流式请求：
  - `StreamPostAsync(url, content, onDataReceived, options, cancellationToken)` 适合回调式消费。
  - `StreamPostAsyncEnumerable(url, content, options, cancellationToken)` 适合 `await foreach` 消费。
  - 两者均有带 `serviceName` 的重载，可复用指定服务 HTTP 客户端配置。
- 流式翻译：可使用 `STranslate.Plugin.Translate.StreamingTextBuffer` 累积分片，并将界面更新合并到约 50 ms 的节奏。首个有效分片会立即发布，正常结束时会补发尾部。取消或异常时应释放缓冲区，不补发未完成文本。
- 取消：插件实现必须把 `CancellationToken` 继续传给 HTTP 接口；流式取消会以取消状态向上传播。


### 可取消的模型选择器（SDK 1.0.16）

`STranslate.Plugin.ModelSelection` 提供 `ModelPicker` 和 `ModelCatalogProvider`。目录预设包括 OpenAI、Claude、智谱 BigModel、Kimi、DeepSeek、Gemini、Ollama、OpenRouter、硅基流动和百炼 Qwen-MT。OpenAI 兼容网关可直接使用 `ModelCatalogs.OpenAI` 并传入服务的实际地址。请求通过宿主的 `IHttpService` 发送。

```csharp
var picker = new ModelPicker(context, ModelCatalogs.Gemini,
    () => new ModelCatalogRequest(settings.Url, settings.ApiKey, requireVision: true),
    settings.Model, settings.Models ??= [], id =>
    {
        settings.Model = id;
        context.SaveSettingStorage<Settings>();
    });
var editor = picker.CreateView();
```

每个服务实例使用自己的选择器。地址或密钥修改后调用 `picker.ResetSource()`，销毁设置页的 ViewModel 时调用 `picker.Dispose()`。线上候选显示云朵，选中后加入本地历史并显示删除按钮。删除只移除本地记录，仍在供应商目录中的模型会重新显示云朵。远程候选和 OCR 能力提示只保存在内存中。

要支持新的供应商，实现一个签名为 `Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)` 的方法，并在上例中把 `ModelCatalogs.Gemini` 换成 `FetchAsync`。方法负责供应商的鉴权、分页、筛选和取消。返回原始模型 ID，OCR 能力未知时返回 `new ModelChoice(id, VisionUnknown: true)`。空目录返回空列表，请求或解析失败时抛出异常，选择器会保留上一次成功的候选。

#### 设置页自动适配宿主

引用 SDK 1.0.16，将已有手动模型卡片放进使用 `STranslate.ModelPicker` 样式的 `ContentControl`。新宿主的模板绑定设置页 ViewModel 的 `ModelPicker` 属性，旧宿主的默认模板直接显示卡片。

```xml
<ContentControl HorizontalContentAlignment="Stretch" Style="{DynamicResource STranslate.ModelPicker}">
    <!-- 此处放入原有的手动模型卡片，保留与 Model、Models 的绑定。 -->
</ContentControl>
```

在 ViewModel 中按需创建并缓存选择器。字段和属性使用所有宿主都能加载的 `IDisposable` 类型。旧宿主的模板只读取原有绑定，打开设置页、编辑模型和释放插件都能使用同一份插件包。

```csharp
using STranslate.Plugin.ModelSelection;
using SdkModelPicker = STranslate.Plugin.ModelSelection.ModelPicker;

private IDisposable? _modelPicker;
public IDisposable ModelPicker => _modelPicker ??= SdkModelPicker.ForSettings(
    this, _context, ModelCatalogs.Claude, () => new(_settings.Url, _settings.ApiKey),
    _settings.Model, _settings.Models, id =>
    {
        _settings.Model = id;
        _context.SaveSettingStorage<Settings>();
    });
```

`ForSettings` 监听 ViewModel 的 `Url` 和 `ApiKey` 属性通知，在来源变化时取消请求并清空远程候选。ViewModel 的 `Dispose()` 中调用 `_modelPicker?.Dispose()`。OCR 在请求中传入 `requireVision: true`。自定义供应商在同一处传入自己的目录方法即可。

### 文本语种检测（SDK 1.0.17）

编译插件和运行插件的宿主都需要使用 `STranslate.Plugin` 1.0.17 或更高版本。宿主加载自己的 SDK，在旧宿主上直接调用此方法会抛出 `MissingMethodException`。

```csharp
LangEnum language = await context.DetectLanguageAsync(text, cancellationToken);
```

- `IPluginContext.DetectLanguageAsync` 使用宿主当前的文本语种检测设置，独立于翻译的源语种、目标语种和失败回退设置。
- 空白文本或识别失败返回 `LangEnum.Auto`，调用方取消时抛出 `OperationCanceledException`。
- 宿主选择在线检测器时，传入的文本会发送给对应的检测服务。本地检测器只按字符比例区分简体中文和英文。
- TTS 插件可根据检测结果选择音色。将 `ITtsPlugin.PlayAudioAsync` 收到的取消令牌传给检测和播放操作，用户停止朗读时让取消异常传回宿主。

### 音频播放接口
- 新插件优先调用 `AudioPlayer.PlayAsync(AudioData, cancellationToken)` 并显式声明 `AudioFormat`。
- MP3 和 WAV 的采样参数由容器携带；裸 PCM 必须传入 `PcmAudioFormat`，宿主不会猜测采样率、声道或位深。
- `AudioFormat.Auto` 只识别 MP3/WAV，主要用于兼容旧 `byte[]` 和 URL 播放接口；AAC、FLAC、Ogg、Opus 当前不属于保证支持范围。
- Gemini 等返回裸 PCM 的服务可直接传入 `AudioFormat.Pcm`，例如单声道、24 kHz、16-bit little-endian PCM。

### 共享提示词

接入共享库时，若旧配置将 SDK 的 `List<Prompt>` 存在 `Prompts` 字段，可让新版设置类继承 `LegacyPromptSettings`，由基类接管旧字段。宿主在 `LoadSettingStorage<T>()` 中按服务迁移，写入成功后再在下次正常保存时清理旧字段。使用其他旧格式的插件可在 `Init` 中将有序消息转换为标准角色，再通过 `PromptSelection is ILegacyPromptMigration migration` 取得迁移入口，调用 `migration.MigrateLegacyPrompts(prompts)`。调用成功后即可清理原配置。旧版 `ILlm` 插件继续使用原有的私有提示词设置。

翻译或 OCR 插件可实现 `ISharedPromptPlugin`，并将 `PromptKind` 声明为 `Text` 或 `Ocr`。宿主在 `Init` 前为每个服务实例注入 `IServicePromptSelection`。设置页下拉框绑定 `PromptSelection.Options`，将 `SelectedValuePath` 设为 `Id`，并双向绑定 `PromptSelection.SelectedPromptId`。保存正文或改名时，宿主保留对应的下拉条目，执行时通过 `SelectedPrompt` 获取最新提示词。编辑命令调用 `PromptSelection.Edit(owner)`。

执行翻译时使用 `request.Prompt.Render(source, target, request.Text)` 获取本次请求的有序消息。OCR 使用 `request.Prompt.Render(null, target, null)`，然后按供应商协议附上图片。设置页测试可从 `PromptSelection.SelectedPrompt` 读取当前模板。OpenAI 翻译、智谱翻译和 OpenAI OCR 提供了完整示例。

库内统一保存 `system`、`user`、`assistant` 三种角色。插件可按当前模型选择 `Render` 重载。例如，调用 `Render(source, target, text, SystemPromptPlacement.Separate, "model")` 后，将 `SystemInstruction` 放入供应商的独立指令字段，将 `Messages` 写入对话数组。助手示例在此数组中使用 `model`。只接受对话消息的接口可显式选择 `FirstUser`，将开头的系统指令作为普通用户内容发送。两种转换遇到对话中途的系统指令会报告不兼容，避免擅自改变指令的作用范围。旧版社区插件沿用自身的角色适配。

### 接口与基类选择建议

- 文本翻译：优先继承 `TranslatePluginBase`。
- 大模型翻译可继承 `TranslatePluginBase` 并实现 `ISharedPromptPlugin`，接入主程序的提示词库。使用插件私有提示词的旧版插件沿用 `LlmTranslatePluginBase`。
- 词典类：继承 `DictionaryPluginBase`。
- OCR/TTS/生词本：分别实现 `IOcrPlugin`、`ITtsPlugin`、`IVocabularyPlugin`。
- OCR 插件如果希望参与图片翻译，override `SupportBoxPoints()` 返回 `true` 并为 OCR 内容返回图片像素坐标 `BoxPoints`。

### 官方内置插件维护要点
- 通用登记要求：新增官方内置或预装插件时，必须将其 `plugin.json` 中的 `PluginID` 添加到 `STranslate/Core/Constant.cs` 的 `PrePluginIDs`；该列表用于判断插件是否安装到预装目录，普通社区插件无需登记。
- Microsoft 内置翻译：
  - `Settings.RequestMode` 支持 `Default` 与 `EdgeToken` 两种请求方案。
  - `EdgeToken` 模式调用 Edge 浏览器的翻译接口，该接口已无需授权 Token，选项名称仅为兼容旧配置而保留。
- Google 内置翻译：
  - `Settings.RequestMode` 支持 `CustomApi` 与 `Direct` 两种请求方案。
  - `CustomApi` 使用可配置的 Deno 兼容中转地址；`Direct` 由客户端直接访问 Google 翻译网站接口。
- Transmart 内置翻译：
  - 腾讯 Transmart 官方服务已停止，插件保留仅用于兼容旧配置。
  - 设置页只展示停用说明，不再提供连通性验证入口。
- 金山词霸内置词典：
  - 当前解析网页 `__NEXT_DATA__`，需同时处理 Next.js HTML 与直接 JSON 两类响应。
  - 无结果或跳转默认页时应返回 `DictionaryResultType.NoResult`，避免错误词条污染历史。

## 关键文件
- `STranslate.Plugin/IPlugin.cs`
- `STranslate.Plugin/IPluginContext.cs`
- `STranslate.Plugin/IHttpService.cs`
- `STranslate.Plugin/IAudioPlayer.cs`
- `STranslate.Plugin/AudioData.cs`
- `STranslate.Plugin/ITranslatePlugin.cs`
- `STranslate.Plugin/IOcrPlugin.cs`
- `STranslate.Plugin/ITtsPlugin.cs`
- `STranslate.Plugin/IVocabularyPlugin.cs`
- `STranslate.Plugin/PluginMetaData.cs`
- `STranslate.Plugin/Service.cs`
- `Plugins/STranslate.Plugin.Translate.OpenAI/Main.cs`
- `Plugins/STranslate.Plugin.Ocr.OpenAI/Main.cs`
- `Plugins/STranslate.Plugin.Ocr.OcrSpace/Main.cs`
- `Plugins/STranslate.Plugin.Tts.MicrosoftEdge/Main.cs`
- `Plugins/STranslate.Plugin.Vocabulary.Eudict/Main.cs`

## 常见改动任务
- 新建插件：
  1. 新建项目与 `Main.cs`。
  2. 实现目标接口或基类。
  3. 提供 `plugin.json` 与图标。
  4. 在 `Init` 中加载配置并在设置 UI 中可编辑。
  5. 如果属于官方内置或预装插件，将 `plugin.json` 中的 `PluginID` 添加到 `STranslate/Core/Constant.cs` 的 `PrePluginIDs`。
- 增加插件能力参数：先扩展插件 `Settings` 模型，再在 `GetSettingUI()` 对应 VM 中读写并调用 `SaveSettingStorage`。
- 处理长任务取消：所有 `TranslateAsync` / `RecognizeAsync` / `SaveAsync` 应尊重 `CancellationToken`。
- 兼容升级：保持 `PluginID` 稳定，升级仅提升 `Version`，避免被识别为新插件。
- 接入大模型或 SSE 服务：优先使用 `StreamPostAsyncEnumerable()`，按行解析服务返回，避免在插件里重复实现 `HttpClient` 流读取。
- 新增 SDK 语言枚举：同时更新 `LangEnum`、主程序本地化、语言检测映射、官方插件语言映射与 `STranslate.Plugin/README.md` 版本说明。
