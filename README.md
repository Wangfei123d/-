# 字幕工坊

在 Windows 上分离双语 SRT、把 ASS / SSA 转为 SRT，以及根据台词查找字幕文件和时间码。

## 下载与使用

- [下载 Windows x64 版](https://github.com/Wangfei123d/-/raw/refs/heads/main/dist/SubtitleWorkbench.exe)。双击运行。桌面版需要 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section)。
- [查看 HTML 源文件](src/subtitle-workbench.html)。下载后用浏览器打开即可预览界面和使用本地字幕功能。DeepSeek 功能需要桌面版。

在“台词查找”中添加字幕文件或选择文件夹，再输入台词并点击“查找”。文件夹导入会包含子目录中的 SRT、ASS 和 SSA。字幕库最多索引 2,000 个文件、100 万条字幕。查找会遍历整个索引，结果每页显示 50 条。

匹配会检查词序和连续性，最后一个词可以只输入开头。例如，输入 `why wouldn't s` 可以找到 `Why wouldn’t she be here?`。

DeepSeek 剧情分析为可选功能。在「设置 → DeepSeek」填写 API Key 后，提交查找会发送台词与少量候选片段给 DeepSeek。密钥由 Windows 加密保存在本机。

## 从源码构建

在 64 位 Windows 上，用 PowerShell 运行 `./build.ps1`。脚本从 NuGet 下载 [Microsoft WebView2 SDK 1.0.4078.44](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4078.44)，使用系统的 .NET Framework C# 编译器生成 `dist/SubtitleWorkbench.exe`。

`src/subtitle-workbench.html` 是界面与字幕处理逻辑，`src/SubtitleWorkbenchDesktop.cs` 是 Windows 桌面宿主。
