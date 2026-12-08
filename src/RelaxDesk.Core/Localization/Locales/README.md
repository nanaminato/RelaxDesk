# Windows 桌面端翻译

内置翻译按 `<语言代码>.<功能>.json` 存放。例如 `zh-CN.host.json` 包含简体中文的被控端文案，`en.host.json` 是对应的英文文件。

修改或新增文案时，在五种语言的同名功能文件中使用同一个键，并保留 `{0}` 等格式占位符。一个键在同一语言里只出现一次。各文件中的 `code` 和 `displayName` 标识所属语言，应用启动时会合并同一语言的文件。

运行 `python scripts/test-localization.py` 检查翻译键、功能文件和占位符是否一致。
