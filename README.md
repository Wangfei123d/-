# 字幕工坊

在 Windows 上分离双语 SRT、把 ASS / SSA 转为 SRT，以及根据台词查找字幕文件和时间码。

## 下载与使用

- [下载 Windows x64 版（ZIP）](https://github.com/Wangfei123d/-/raw/refs/heads/main/dist/SubtitleWorkbench.zip)。解压后运行 `SubtitleWorkbench.exe`。桌面版需要 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download-section)。
- [查看 HTML 源文件](src/subtitle-workbench.html)。下载后用浏览器打开即可预览界面和使用本地字幕功能。DeepSeek 功能需要桌面版。

在「台词定位」中添加字幕文件或文件夹。输入台词时，可用滚轮选择候选，按 Tab 补全，再按回车查找。文件夹导入会包含子目录中的 SRT、ASS 和 SSA。字幕库最多索引 2,000 个文件、100 万条字幕。查找会遍历整个索引，结果每页显示 50 条。

匹配会检查词序和连续性，最后一个词可以只输入开头。例如，输入 `why wouldn't s` 可以找到 `Why wouldn’t she be here?`。

在「设置 → DeepSeek」填写 API Key 后，提交查找会同时比对本地字幕并联网查找分集剧情。剧情分析以 Markdown 展示台词的前因、后续发展和可核实的位置，并列出网页来源。密钥由 Windows 加密保存在本机。

资源搜索支持 Internet Archive、Knaben、YTS、Nyaa Raw 和可选 Torznab。Internet Archive 文件及磁力任务都可在字幕工坊内下载。磁力任务使用 aria2 1.37.0，并可在下载面板暂停、继续或取消；BT 节点连接使用本机网络直连。aria2 的 GPL 与 OpenSSL 许可文件和来源信息位于 `third-party/aria2`。

## 从源码构建

在 64 位 Windows 上，用 PowerShell 运行 `./build.ps1`。脚本从 NuGet 下载 [Microsoft WebView2 SDK 1.0.4078.44](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.4078.44)，使用系统的 .NET Framework C# 编译器生成 `dist/SubtitleWorkbench.exe`。

`src/subtitle-workbench.html` 是界面与字幕处理逻辑，`src/SubtitleWorkbenchDesktop.cs` 是 Windows 桌面宿主，`src/ResourceDownloads.cs` 与 `src/TorrentDownloads.cs` 实现内置下载功能。
