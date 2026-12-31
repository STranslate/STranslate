## 更新

- 添加：支持 S3 兼容对象存储备份，并完善远程备份的上传、下载、恢复和进度反馈 @H3nryM4 #851
- 添加：共享提示词库支持按服务选择和编辑提示词、批量删除，并自动迁移旧版插件提示词配置
- 添加：支持配置常用语种，语言选择器会优先显示收藏语言
- 添加：巴西葡萄牙语界面及内置插件本地化 @AstralunaProject #870
- 添加：大模型服务支持取消模型目录获取，OpenAI 服务新增附加请求参数配置
- 优化：降低托盘空闲时的常驻内存占用，延迟插件、服务和设置页面初始化，并优化插件图标、标题动作和翻译服务行的资源创建
- 优化：OCR 与图片翻译的图像上传、结果渲染和文本选择，减少大图处理的内存占用
- 优化：合并 OpenAI 与 BigModel 的流式输出更新，减少频繁界面刷新
- 优化：历史记录改为摘要分页、详情按需加载和流式 CSV 导出，提升大数据量操作的响应速度
- 优化：在图片翻译 OCR 拖放预览中提示所需的文本坐标能力
- 修复：跳过 UAC 的计划任务沿用 72 小时运行上限，以及已有任务无法自动迁移的问题 @Henglie #865
- 修复：服务删除失败后无法重试、历史记录导出阻塞界面，以及远程备份恢复失败时数据处理不完整的问题
- 修复：OCR 选区、跨页历史记录选择和服务备份状态无法保留的问题
- 修复：BigModel JWT 认证的时间戳和令牌过期时间不一致导致的请求失败 @Henglie #861
- 修复：混合 DPI 屏幕顶部自动隐藏条位置异常，以及隐藏启动后主窗口未正确回到托盘的问题
- 修复：UI Automation 取词在复杂控件中的选区读取 @NebulaRaven #854
- 修复：模拟复制触发 Alt 快捷键或写入剪贴板历史 @NebulaRaven #855
- 修复：语音播放和插件语种检测取消后任务未及时结束的问题
- 修复：补齐内置语言资源并解决部分界面语言缺失
- 修复：在线语种检测无法识别服务返回的部分语言代码，现覆盖瑞典语、波兰语、荷兰语、挪威语、蒙古语和高棉语等语种 @Claniel #878
- 修复：GitHub API 触发限流时更新检查和下载失败的问题，现可回退到最新 Release feed 并固定解析出的版本 tag @x-parker #876
- 修复：插件市场升级暂存包的校验、清理与恢复以及升级、卸载后的重启流程，避免无效暂存内容覆盖或删除原插件，等待当前进程完全退出后再启动新实例，并在跳过导入或自动重启失败时提示用户 @Cirnouo #875

## 插件开发

- `STranslate.Plugin` 更新至 `1.0.17`
- 新增公开的 `StreamingTextBuffer`，用于流式翻译结果的节流发布，并支持取消和异步释放
- 新增可取消的 WPF 模型选择器、供应商模型目录预设和自定义目录委托，旧宿主可回退为手动模型输入
- 新增共享提示词契约 `SharedPrompt`、`ISharedPromptPlugin`、`IServicePromptSelection` 及旧配置迁移接口，`TranslateRequest` 和 `OcrRequest` 支持携带提示词快照
- 新增 `IPluginContext.DetectLanguageAsync(text, cancellationToken)`，插件可调用宿主配置的语种检测器 @Cirnouo #866

## 其他

- [插件市场](https://stranslate.zggsong.com/plugins/)
- [使用说明](https://stranslate.zggsong.com/docs/)
- [集成调用](https://stranslate.zggsong.com/docs/invoke/)
- [安装卸载](https://stranslate.zggsong.com/docs/install/)
- [FAQ](https://stranslate.zggsong.com/docs/faq/)

**完整更新日志:** [v2.0.12...v2.1.0](https://github.com/STranslate/STranslate/compare/v2.0.12...v2.1.0)
