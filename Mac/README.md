# 轻舟下载 · Mac 版

## 安装

1. 在苹果菜单里打开「关于本机」。Apple 芯片选 arm64，Intel 处理器选 x64。系统要求为 macOS 14 或更新版本，应用已包含 .NET 运行环境。
2. 从可信来源取得压缩包和同名 .sha256 校验文件。在终端进入文件所在目录，用 shasum -a 256 -c 加上校验文件名核对下载。
3. 双击解压，将 FlowGet.app 拖到「应用程序」后再打开。此版本没有 Apple 开发者 ID 签名或公证。首次打开可能出现安全提醒，请先核实来源和完整性。若系统提示文件已损坏或含有恶意软件，请停止安装。

[Apple 的应用安全说明](https://support.apple.com/zh-cn/102445) · [.NET 对 macOS 的支持](https://learn.microsoft.com/zh-cn/dotnet/core/install/macos)

## 连接 Chrome

1. 在轻舟点「Chrome 接管」→「连接并复制路径」。这一步只配置当前 Mac 用户的 Chrome。
2. 在 Chrome 打开 chrome://extensions，启用「开发者模式」，点「加载已解压的扩展程序」。
3. 在选择窗口按 ⇧⌘G，粘贴刚复制的路径，按回车后选择该目录。可以将绿色帆船固定到 Chrome 工具栏。
4. 普通下载会交给轻舟。若不想自动接管，可以关掉扩展面板里的开关，按需右键发送链接。只用桌面端时无需配置 Chrome。

更新版本或移动应用后，在「Chrome 接管」点「更新连接并复制路径」，再到 Chrome 扩展页重新加载轻舟。要断开时，先在轻舟点「断开连接」，再在 Chrome 移除扩展。

## 下载

- 按 ⌘N 新建下载，每行粘贴一个网址。按 ⌘ 和回车开始。默认保存在「下载」文件夹，可在「下载设置」中修改。
- 网页视频先播放几秒，再点绿色帆船选择视频。支持 MP4、WebM、常见 HLS 点播和平台允许公开下载的 B 站普通投稿。可以直接粘贴 B 站完整视频页链接，保留当前分 P。
- 合并 B 站音画和 HLS 分片需要 FFmpeg。已安装 Homebrew 的用户可运行 `brew install ffmpeg`。轻舟查找 /opt/homebrew/bin/ffmpeg 和 /usr/local/bin/ffmpeg。下载包不含 FFmpeg。
- 仅保存有权下载的内容。扩展不会读取 Cookie。直播、需要 DRM 许可证或需要登录授权的资源不支持。B 站和 HLS 任务暂停后继续会重新下载。
- Chrome 发送的任务用小窗显示进度。关闭进度后下载会继续，完成时可选择打开文件、在访达中显示或关闭。清除已完成记录会保留下载文件。
- 下载记录、队列加密密钥和扩展副本保存在当前用户的 ~/Library/Application Support/FlowGet/user/。请保留此目录，不要将其上传到仓库或与他人共享。

## 从源码构建与验证

使用 .NET 10 SDK、Python 3.11 或更新版本，在源码根目录执行以下命令。Mac 上运行需要可用的图形会话。

~~~sh
dotnet restore Mac/FlowGet.Mac.csproj --locked-mode
python3 Mac/Packaging/package.py --no-restore --test
~~~

以上命令生成本机架构的压缩包，使用本机临时签名，解压并验证签名、隔离队列、原生消息、下载和界面。它不会连接个人 Chrome 配置。输出在 artifacts/mac 目录中。

Windows 上用 `py -3 Mac/Packaging/package.py` 可以交叉生成两个架构的未签名包，供结构检查。正式分发前可手动运行 GitHub Actions 中的「Build and verify macOS apps」，分别在 Apple 芯片和 Intel 运行器上构建并测试。该工作流只保存构建产物，不会发布版本。
