# 轻舟下载 FlowGet

轻舟是一款适用于 Windows 和 macOS 的中文下载管理器。支持 Chrome 一键接管、断点续传和网页视频下载。浏览器发来的任务在后台运行，完成小窗提供「打开文件」「打开文件夹」和「关闭」。

## 下载 1.2.0

| 平台 | 下载包 | 安装说明 |
| --- | --- | --- |
| Windows x64 | [Windows 版](https://github.com/lisiqi010-commits/FlowGet/releases/download/v1.2.0/FlowGet-1.2.0-Windows-x64.zip) | [Windows 指南](使用说明.txt) |
| Mac · Apple 芯片 | [Mac arm64 版](https://github.com/lisiqi010-commits/FlowGet/releases/download/v1.2.0/FlowGet-1.2.0-macOS-arm64.zip) | [Mac 指南](Mac/README.md) |
| Mac · Intel | [Mac x64 版](https://github.com/lisiqi010-commits/FlowGet/releases/download/v1.2.0/FlowGet-1.2.0-macOS-x64.zip) | [Mac 指南](Mac/README.md) |

安装前可在 [Releases](https://github.com/lisiqi010-commits/FlowGet/releases) 下载对应的 SHA-256 校验文件。每个下载包都含同一份 Chrome 扩展，首次使用需要手动加载一次。若只粘贴链接下载，无需安装扩展。

- Windows 版需要 x64 .NET 桌面运行时，推荐 .NET 8 或兼容的较新版本。
- Mac 版适用于 macOS 14 及以上，已含 .NET 运行时。请先将 FlowGet.app 放进「应用程序」。没有 Apple 开发者 ID 签名或公证，首次打开可能出现安全提示。
- 合并音视频需要另装 FFmpeg。Windows 可用 `winget install Gyan.FFmpeg`，Mac 可用 `brew install ffmpeg`。

## Windows 快速开始

双击 release 下的 FlowGet.exe。桌面端的「Chrome 接管」可以复制路径并打开扩展管理页。首次安装时选择同目录下的 Chrome 文件夹。详细操作见 [使用说明](./使用说明.txt)。

默认最多同时运行 3 个任务，每个任务最多 4 条连接。新任务默认保存到 Windows 已配置的下载目录。已完成的文件不会因为清除记录而删除。

## 网页视频与静默下载

- 在 Chrome 中播放视频，点工具栏的帆船图标，选择要保存的视频。默认仅在点击时临时读取当前页的视频元素和资源记录。
- 「自动发现视频」是可选项。启用后，扩展通过 Chrome 的可选网站权限观察媒体请求，并在图标上显示候选数量。最多保留 24 个标签页、每页 16 条候选记录，仅在浏览器会话内保存。关闭权限会清理该缓存。
- B 站普通投稿支持 Chrome 面板、右键视频页链接和桌面端粘贴完整 HTTPS 视频页链接。识别 BV 或 av 号与当前分 P，丢弃跟踪参数。仅处理公开、允许下载的普通投稿。按匿名访问可用的最高兼容分辨率选择 DASH 画面和音轨，合并为带声音的 MP4。重试会刷新媒体地址。旧版未完成的 B 站页面任务在重试时也走此流程。
- 支持 MP4、WebM 和 HLS 点播。HLS 会选择高码率视频和默认音轨，支持明文或播放列表公开提供 HTTPS 密钥的标准 AES-128 整段加密（identity）。密钥仅保留在内存。播放列表和独立分片不作为最终视频保存。
- 合并使用本机 WinGet 的 ffmpeg.exe，程序包未附带 FFmpeg。B 站与 HLS 任务暂停后继续会重新下载。
- 暂不支持其他网站的通用 DASH、直播、SAMPLE-AES、会话密钥和受 DRM 保护的播放列表。需要登录或授权的内容请按平台提供的权限使用官方离线功能。
- Chrome 触发的任务用右下角进度窗显示。关闭进度会继续下载，完成后再次出现。点「打开文件夹」会定位到刚下载的文件。多个通知可以翻页，主窗口保持隐藏。隐藏状态且没有任务和未处理提醒时，轻舟在约 20 秒后退出。

## 连接和数据

- 扩展不读取 Cookie。只接收 HTTP 或 HTTPS 链接。下载信息在本机传递，桌面程序自行向源站请求文件。
- 自动接管先暂停浏览器任务，桌面端接收数据、校验已知大小、保存任务后返回确认。失败或握手超时时扩展尝试恢复 Chrome。右键发送为主动新建任务。
- 运行时不需要本机 HTTP 监听。浏览器以标准输入输出启动原生宿主，宿主通过当前 Windows 用户的命名管道与单实例桌面端通信。宿主只允许随附扩展的 ID。
- Windows 使用当前账户的 DPAPI 加密本地队列。Mac 使用 AES-GCM 加密队列，密钥保存在仅限当前用户访问的应用目录。传输元数据只保留断点和资源指纹。
- 在下载目录中，未完成的临时文件名以 .flowget- 开头。无法校验来源版本时不会拼接旧数据。删除未完成任务会清理自己的临时文件。
- 断开浏览器连接时在 Chrome 移除扩展，Windows 运行 FlowGet.exe --unregister，Mac 使用「Chrome 接管」里的「断开连接」。只注销本工具的当前用户原生宿主。

## 构建和测试

Mac 使用 Avalonia 和 .NET 10，见 [Mac 构建与验证](Mac/README.md)。两个桌面端共用 Core 下载引擎与 Chrome 扩展。

在 Windows 中运行 build.ps1。项目使用 .NET 6 SDK、WPF 和 .NET 桌面运行时，配置了 LatestMajor。脚本的可选参数 -Register 可以将同目录的发布版注册到当前用户的 Chrome。

~~~powershell
.\build.ps1 -Register
dotnet run --project .\Tests\Transfer -c Release
dotnet run --project .\Tests\Bili -c Release
dotnet run --project .\Tests\DashMux -c Release
dotnet run --project .\Tests\Hls -c Release
dotnet run --project .\Tests\Popup -c Release
node --test .\Tests\Chrome\worker.test.mjs
py .\Tests\Bridge\test.py .\release\FlowGet.exe
node .\Tests\Chrome\native-smoke.cjs .\release\FlowGet.exe
~~~

最后一项测试依赖 Chrome for Testing。支持在最后指定 Chrome for Testing 可执行文件路径。使用独立的测试配置文件下载本机提供的文件并校验 SHA-256。不会在个人浏览器内运行测试扩展。

另有可选联网测试。执行 `py .\Tests\Bridge\test.py .\release\FlowGet.exe --public-sample`，在隔离目录通过原生消息接口下载 [Big Buck Bunny](https://www.bilibili.com/video/BV1Fb4111732/)（Blender Foundation，CC BY 3.0），通过 FFprobe 校验画面、音轨和时长后清理样片。需能从 PATH 调用 ffprobe。
