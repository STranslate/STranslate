本文件是仓库文档唯一导航入口。`docs/` 目录保持扁平结构。

## 语言规则
- 所有解释、推理和评论必须使用简体中文。
- 代码标识符、接口名、文件名保持原始英文。
- 错误说明、改动说明与结论统一用中文。
- Git 提交信息必须使用英文。

## 全局开发规则
- 项目内 MessageBox 必须统一走 `AppMessageBox.Show()`，不要直接调用 iNKORE `MessageBox.Show()`。
- 从具体窗口或控件触发的 iNKORE `ContentDialog` 必须显式传入 owner，避免依赖活动窗口推断。

## 最小构建与运行
```powershell
# 最常用：直接运行
 dotnet run --project STranslate/STranslate.csproj

# 调试构建
 dotnet build STranslate.slnx --configuration Debug
```

## 文档导航（唯一入口）

| 功能模块 | 文档 | 重点内容 |
| --- | --- | --- |
| 运行时启动 | [docs/runtime-bootstrap.md](docs/runtime-bootstrap.md) | 单实例、DI、窗口生命周期、统一前台激活、异常与退出链路 |
| 插件与服务运行时 | [docs/runtime-plugin-service.md](docs/runtime-plugin-service.md) | 插件发现/加载、服务实例化、PluginContext 与配置持久化 |
| 主翻译链路 | [docs/flow-main-translation.md](docs/flow-main-translation.md) | 自动翻译、防抖、缓存命中、回译、复制与词典路径 |
| OCR 链路 | [docs/flow-ocr-image.md](docs/flow-ocr-image.md) | 截图翻译、静默 OCR、OCR窗口、坐标归一化 |
| 图片翻译链路 | [docs/flow-image-translation.md](docs/flow-image-translation.md) | 专用 OCR/翻译服务、分段逻辑与回放、译文覆盖、插件能力 |
| 输入与触发系统 | [docs/flow-input-trigger.md](docs/flow-input-trigger.md) | 全局/软件内热键、低级键盘钩子、Ctrl+CC、鼠标划词、剪贴板监听与触发后置前 |
| 插件市场与管理 | [docs/plugin-market-management.md](docs/plugin-market-management.md) | 已安装插件管理、市场加载、下载/取消/升级/重启策略 |
| 配置、存储与历史 | [docs/config-storage-history.md](docs/config-storage-history.md) | Settings/ServiceSettings、存储抽象、便携/漫游路径、历史记录 |
| 网络集成与运维 | [docs/integration-network-ops.md](docs/integration-network-ops.md) | HTTP层、代理测试、外部调用、更新、备份恢复 |
| 插件SDK开发 | [docs/plugin-sdk-development.md](docs/plugin-sdk-development.md) | SDK接口、插件生命周期、`plugin.json` 规范、官方实现范式 |
| 社区插件开发 | [docs/community-plugin-development.md](docs/community-plugin-development.md) | 社区插件本地开发、断点调试、`.spkg` 打包导入、日志与排障 |
| 国际化与语言贡献 | [docs/i18n-internationalization.md](docs/i18n-internationalization.md) | 多语言机制、新增语言 Checklist、资源字典/插件翻译规范 |
| 内存优化记录 | [docs/memory-optimization.md](docs/memory-optimization.md) | 测量基线、优化阶段、场景复测与验收记录 |

## 模块检索入口

| 任务场景 | 先看文档 |
| --- | --- |
| 启动崩溃/窗口行为异常 | [docs/runtime-bootstrap.md](docs/runtime-bootstrap.md) |
| 插件加载失败/服务实例异常 | [docs/runtime-plugin-service.md](docs/runtime-plugin-service.md) |
| 翻译结果异常/缓存不命中 | [docs/flow-main-translation.md](docs/flow-main-translation.md) |
| OCR 结果异常 | [docs/flow-ocr-image.md](docs/flow-ocr-image.md) |
| 图片翻译结果、分段或覆盖异常 | [docs/flow-image-translation.md](docs/flow-image-translation.md) |
| 图片翻译分段回归验证 | [分段回放](docs/flow-image-translation.md#分段回放) |
| 热键冲突/触发不生效 | [docs/flow-input-trigger.md](docs/flow-input-trigger.md) |
| 插件市场下载或升级问题 | [docs/plugin-market-management.md](docs/plugin-market-management.md) |
| 配置丢失/路径不一致/历史问题 | [docs/config-storage-history.md](docs/config-storage-history.md) |
| 代理、更新、备份与外部调用 | [docs/integration-network-ops.md](docs/integration-network-ops.md) |
| 新增或改造插件 | [docs/plugin-sdk-development.md](docs/plugin-sdk-development.md) |
| 社区插件本地开发/调试/打包导入 | [docs/community-plugin-development.md](docs/community-plugin-development.md) |
| 新增界面语言/国际化改造 | [docs/i18n-internationalization.md](docs/i18n-internationalization.md) |
| 排查常驻内存、操作峰值或查看内存优化记录 | [docs/memory-optimization.md](docs/memory-optimization.md) |
