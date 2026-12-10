# STranslate 内存优化 TODO

先建立同一套 Release 测量基线，再按 P0、P1、P2 推进。P0 处理已有堆快照或隔离实验支持的问题，P1 降低具体操作的分配量和峰值，P2 依据前两阶段的复测结果调整启动、插件加载与打包方式。

## 阶段 0 · 建立可重复的基线

- [ ] **固定版本、配置和样本。** 以 `22eb74a6` 的 Release 构建为对照，使用同一份配置副本，包含 49 个服务，其中翻译及词典服务 35 个、启用 7 个。准备脱敏历史库、1080p 和 4K 图片，以及可重复播放的流式响应。个人配置、历史正文和内存转储保留在本机。
- [ ] **固定操作顺序。** 覆盖托盘冷启动、首次热键唤起、翻译后隐藏 60 秒、访问相同的 5 个插件设置页并开关设置窗口 20 轮、历史搜索与导出、OCR 重试及贴图。每个版本独立启动至少 3 次，记录各场景的中位数和范围。
- [ ] **分别测量驻留、分配与延迟。** 自然 GC 状态下，先记录总工作集、专用工作集、专用提交量、操作峰值和首次响应耗时。另跑诊断场景，记录 GC 已提交内存、累计托管分配、对象引用链，并用 WPR/WPA 采集原生堆与 `VirtualAlloc` 调用栈。此前一次 Release 运行采样时，总工作集约 618 MiB，其中约 179 MiB 私有驻留页的分配来源有待定位。该进程启动以来的工作集峰值约 808 MiB。

## P0 · 修复已复现的问题

- [ ] **释放已关闭的设置窗口**

  内置插件按宿主页面生命周期创建设置控件。设置页和欢迎向导在关闭时解除内容与事件引用。保留 `IPlugin.GetSettingUI()` 签名，并用仍会缓存控件的旧社区插件验证重开行为。[设置页入口](../STranslate/ViewModels/Pages/ServiceViewModelBase.cs) · [欢迎向导关闭处理](../STranslate/Views/WelcomeSetupWindow.xaml.cs)

  在实际创建 WPF `AutomationPeer` 的条件下开关 20 轮。内置插件场景中，关闭并回收后旧 `SettingsWindow` 的可达数应为 0。核对原快照中约 24.2 MiB 的保留链，并验证设置保存、模型选择和读屏导航。

- [ ] **复用历史和配置存储的 JSON 选项**

  将 `HistoryModel` 与 `StorageBase<T>` 各自的 `JsonSerializerOptions` 改为静态复用，保留现有枚举、编码和旧数据兼容规则。用同一批 2,354 条历史记录解出相同的 12,396 个服务结果。此前隔离测试中，反序列化累计托管分配从约 365 MiB 降至 15.8 MiB。[历史序列化](../STranslate/Core/SqlService.cs) · [配置存储](../STranslate/Core/StorageBase.cs)

- [ ] **只创建当前需要的服务行和工具栏按钮**

  结果行与钉住按钮各自绑定过滤后的服务视图，沿用启用、执行模式和临时显示规则。工具栏按操作选择模板，服务切换只创建一个弹层。[服务可见性规则](../STranslate/Converters/ServiceVisibilityConverter.cs) · [工具栏模板](../STranslate/Controls/HeaderControl.xaml)

  基线配置下，结果行从 35 个降到实际应显示的数量，最多 7 个。当前 7 项工具栏操作从 77 个按钮、7 个弹层降到 8 个按钮、1 个弹层，其中历史前进、后退各占一个按钮。验证服务启停、排序、钉住与临时展开，以及手动翻译和回译。

- [ ] **按显示尺寸解码并复用插件图标**

  按控件尺寸和屏幕 DPI 选择解码像素尺寸，以规范化路径和像素尺寸为键复用冻结位图，按解码字节数限制缓存容量。更换、重置图标及插件升级时使对应缓存失效。以原先 37 个路径对应 156 个位图为对照，验收同一路径、同一规格复用一个位图，并验证跨屏清晰度、同路径覆盖刷新和文件可删除。[图标转换](../STranslate/Converters/ImagePathToSourceConverter.cs) · [图标更换与重置](../STranslate/Services/BaseService.cs)

- [ ] **释放 OCR 显示图持有的编码数组**

  OCR 和图片翻译窗口持有独立、冻结的 `BitmapSource`。BMP 显示路径直接复制像素，JPEG 路径保留现有画质表现，插件请求按配置编码。贴图共享冻结源图。[位图转换](../STranslate/Core/Utilities.cs) · [贴图快照](../STranslate/Core/PinnedWindowController.cs)

  确认 32 位 1080p 和 4K 显示图分别消除约 7.9 MiB、31.6 MiB 的额外 BMP 数组。关闭源窗口后，贴图仍能显示、切换和复制。验证 DPI、透明度、重试和保存。

## P1 · 降低高频操作和大数据量场景的峰值

- [ ] **历史搜索分页，选中后再读详情**

  普通列表和搜索统一每页 20 条，按 `(Time, Id)` 做稳定游标分页。列表只读取 ID、时间和原文，选中后加载该条记录的服务结果。沿用取消和请求版本检查。验收同时间戳记录分页无遗漏、无重复，快速切换关键词或选中项后仍显示最新结果，首次展示列表时无需解析整页译文。[历史页](../STranslate/ViewModels/Pages/HistoryViewModel.cs) · [历史查询](../STranslate/Core/SqlService.cs)

- [ ] **流式导出历史 CSV**

  先选择保存路径，在同一数据库读取快照中确定最大引擎列数，再分页读取、逐行写入临时文件，成功后替换目标。全量导出和选中导出共用行格式化逻辑。用旧样本逐项对比列顺序、UTF-8 BOM、引号换行、请求详情和选中顺序。取消选择路径应跳过全库读取，写入失败时保留原目标文件。[CSV 构建](../STranslate/Helpers/HistoryCsvHelper.cs)

- [ ] **按需生成 OCR 标注图和文字选择区域**

  保存本次识别的框坐标，首次显示或导出标注图时再渲染。译文先保留文本和行布局，鼠标命中某行或开始拖选时再计算相关行的字符位置。对单个 500 字中文换行译文块，跳过初次显示时原先约 28.4 MiB 的字符位置计算分配。验证双击选行、跨行拖选、裁剪文字复制和贴图的独立选择。[字符位置计算](../STranslate/Core/OcrWordBuilder.cs) · [译文覆盖层](../STranslate/Helpers/ImageTranslateRenderer.cs)

- [ ] **合并流式翻译的界面更新**

  先改内置 OpenAI 和 BigModel。首个有效分片立即显示，后续按 50 ms 合并，成功结束时立即发布完整译文。沿用操作标识和取消规则。用 4,096 个字符、1,024 个分片对比分配量和 UI 更新次数，校验最终译文逐字一致，取消或切换请求后没有旧译文回写。[OpenAI](../Plugins/STranslate.Plugin.Translate.OpenAI/Main.cs) · [BigModel](../Plugins/STranslate.Plugin.Translate.BigModel/Main.cs)

- [ ] **云 OCR 分块上传**

  先改内置 Google OCR。宿主通过现有 `PostAsync` 入口支持直接发送 `HttpContent`，插件分块写入 UTF-8 JSON 和 Base64，旧插件可继续传入对象或字符串。用本地 HTTP 接收端验证还原后的图像字节。4 MiB 图片样本应省去整份 Base64 和 JSON 字符串，并通过取消、代理、错误响应和日志脱敏测试。[Google OCR 请求](../Plugins/STranslate.Plugin.Ocr.Google/Main.cs) · [HTTP 发送](../STranslate/Core/HttpService.cs)

## P2 · 按实测收益推进架构调整

- [ ] **定位剩余原生内存。** 对照基线和 P0、P1 完成后的分配栈，按启动、窗口和图片操作列出最大的长期存活分配，以及触发峰值的操作。后续修复逐项关联调用栈和同场景复测差值。
- [ ] **拆开插件发现与服务初始化。** 先延迟创建和初始化未使用的服务，再为内置插件提供可直接读取的类型元数据。缺少元数据的旧插件沿用反射识别。首次执行、打开配置或查询实际能力时再初始化，同一服务并发首次访问只初始化一次。覆盖主列表禁用但被图片翻译或替换翻译指定的服务，以及失败重试、复制、删除和升级。初始化失败时保留用户配置。[插件发现](../STranslate/Core/PluginManager.cs) · [服务初始化](../STranslate/Core/ServiceManager.cs)
- [ ] **减少重复语言资源。** 优先加载当前语言，按缺失的键回退英文。以 43 个插件为样本，其英文和简体中文资源各有 458 个对应键。验证缺键、运行时切换、安装新插件和资源优先级，再比较冷启动工作集。[语言资源加载](../STranslate/Core/Internationalization.cs)
- [ ] **评估隐藏启动预热。** 在服务行和工具栏精简后，对 `PrepareHiddenLayout()` 的完整预热与最小预热单独做 A/B。记录托盘常驻、首次热键到首帧和再次唤起耗时，再确定默认策略。[主窗口预热](../STranslate/Views/MainWindow.xaml.cs)
- [ ] **评估 Release 打包。** 对 Costura 嵌入与大程序集文件加载单独做 A/B，先测 `Microsoft.Windows.SDK.NET.dll`。比较工作集、专用提交量、首次唤起和首次翻译耗时，同时验证便携运行、插件加载和应用更新，再决定发布配置。[Release 打包配置](../STranslate/FodyWeavers.Release.xml)

## 阶段完成规则

每项独立提交、独立复测。在对应任务下回填提交号、测试场景、前后数据与功能回归结果，再勾选完成。每阶段运行解决方案 Debug 构建和现有测试，内存复测统一使用 Release。P0 完成后先复测日常翻译、回到托盘后的常驻内存和首次唤起耗时，再推进 P1。

```powershell
dotnet build STranslate.slnx --configuration Debug
dotnet test Tests/STranslate.Tests/STranslate.Tests.csproj --configuration Debug
```

此前估算的总工作集约 **520 MiB**、专用工作集约 **280 MiB**，用于原配置和相同操作场景下的对照。**450 MiB 总工作集**的可行性留到原生分配归因、插件按需加载完成后评估。最终分别报告托盘常驻、单次操作峰值、累计托管分配，以及首次热键、首次翻译和首次 OCR 的耗时变化。
