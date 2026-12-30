# ReadBox · iPhone 开发预览版

此目录是完整的 Codex iOS 工程。JianDu 使用 C#、.NET 10 for iOS 和 UIKit，最低部署版本 iOS 16。应用名称为 ReadBox。使用独立沙盒、独立项目标识和自有同步文件。无需 Android 工程。Checks 是 Windows 或 Mac 上的独立核心测试，不会打进应用。

## 在 iPhone 上安装

源码包需要在 Mac 编译、签名后使用。不要把 Apple 账户密码、证书私钥或描述文件交给他人。

1. 将整个 Codex-iOS 文件夹复制到 Mac。安装 [Xcode](https://developer.apple.com/xcode/)、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。首次打开 Xcode 完成组件安装。在 [Microsoft 的版本说明](https://github.com/dotnet/macios/releases) 对照 .NET iOS 工作负载所需的 Xcode 版本。在此目录打开终端运行以下命令。

   ```bash
   xcodebuild -version
   dotnet --version
   dotnet workload install ios
   dotnet workload list
   ```

   若 dotnet 显示其他主版本，可在当前目录执行 `dotnet new globaljson --sdk-version 10.0.100 --roll-forward latestFeature`，再确认版本。系统级安装可能需要管理员授权。

2. 在 Xcode 设置的 Accounts 或 Apple Accounts 中登录自己的 Apple 账户。连接并解锁 iPhone，按提示信任这台 Mac。在「窗口 → 设备和模拟器」中选中 iPhone，复制 Identifier（UDID）。按设备提示在「设置 → 隐私与安全性 → 开发者模式」中启用，重启后确认。开发者模式通常需要先配对才会出现。
3. 如没有现成的开发签名，在 Xcode 另建一个临时的 iOS App 项目，界面选 Storyboard，语言选 Objective-C，保存在工程目录之外。进入 Signing & Capabilities，选择自己的 Team，启用 Automatically manage signing。设一个你控制的唯一 Bundle Identifier，建议最后一段含随机字母数字。选择同一部 iPhone 运行一次，让 Xcode 创建开发证书并注册设备。签名资料已存在时可跳过临时工程。临时项目可从手机移除，务必核对标识，勿覆盖其他有数据的应用。
4. 在 Codex-iOS 目录用同一 UDID 和 Bundle ID 运行脚本。以下占位文字需替换。脚本仅调用开发工具，不上传源码或签名资料。

   ```bash
   bash run-iphone.sh '你的设备UDID' '你的BundleID'
   ```

   脚本会执行 `dotnet build JianDu/JianDu.csproj -t:Run -f net10.0-ios -c Debug -r ios-arm64` 并传入设备和签名参数。如果系统要求信任开发者，核对是自己的 Apple 账户后，在「设置 → 通用 → VPN 与设备管理」按提示操作。使用免费 Personal Team 时，开发描述文件有效期通常为 7 天。续签尽量保持同一 Bundle ID 和 Team，重装前先做备份。
5. 打开「ReadBox → 书架 → 岛上来信 → 开始阅读」。按 [真机验收表](ACCESSIBILITY.md) 测试。可以把 Samples 下的 TXT 和 EPUB 放到 iCloud 云盘，在 ReadBox 中选择「导入本地书籍」。

### 排查安装问题

- `No valid iOS code signing keys` 或没有匹配的 provisioning profile 时，先在 Xcode 检查 Team、设备和标识。执行 `security find-identity -v -p codesigning`，确认存在可用的 Apple Development 身份。脚本可接收第三个参数，指定匹配的描述文件 UUID。
- 只想先检查界面时，可在 Mac 上运行 `dotnet build JianDu/JianDu.csproj -t:Run -f net10.0-ios -r iossimulator-arm64`；Intel Mac 把末尾换成 `iossimulator-x64`。需要已安装 iOS 模拟器运行时。模拟器无法代替 iPhone 旁白、音频及触控测试。
- 只有 Windows 时，可以运行下述核心测试。真机版需要可用的 Mac 或 macOS 构建服务以及有效签名。另可由具备 Apple Developer Program 资格的开发者完成签名、上传和 TestFlight 分发。当前包没有签名、没有上传，也没有 TestFlight 邀请。

参考 [Apple 真机运行](https://developer.apple.com/documentation/xcode/running-your-app-on-simulated-or-physical-devices)、[开发者模式](https://developer.apple.com/documentation/xcode/enabling-developer-mode-on-a-device)、[免费账户限制](https://developer.apple.com/support/compare-memberships/)及 [Microsoft 的 .NET iOS 设备运行命令](https://learn.microsoft.com/en-us/dotnet/maui/ios/cli)。

## 能力与边界

- 书架按最近打开、阅读或导入排列，可选封面或列表显示，支持搜索、分组、进度、书签和简单前台时长。大字号下自动使用列表。右上角「+」可导入本地书籍，或检查全部在线书的目录更新，下拉书架（旁白三指下拉）也会检查。有新章节的书显示「新增 N 章」，打开后清除。
- 每本书保留最近 20 条跳转记录，包含目录、书签、搜索和段落编号跳转的出发与到达位置，在阅读页「更多 → 跳转历史」查看。跳转记录不随备份和 WebDAV 同步。EPUB 支持 NCX 和 nav 目录标题，读取 EPUB 2 和 3 封面标记，最大 1 MB。尚无在线封面下载。
- 支持 TXT、EPUB、MOBI、AZW3、PDF、DOCX、FB2、HTML、Markdown 和 RTF，可一次导入多本。加密文件和扫描版 PDF 除外。章节依据常用中英文标记识别，纯数字标题需在全书连续出现。TXT 支持 UTF-8、带 BOM 的 UTF-16 和 GB18030 回退。EPUB 依据 spine 顺序按文件分节，不保留复杂排版。导入最大 24 MB，EPUB 的解压读取预算 40 MB。超长行按约 480 个 UTF-16 单元拆分。HTML 源码换行和 PDF 版面换行会合并回原段落。正文字号可在系统字号的 80% 到 300% 之间调整，另有行距和字体选项，不改变保存的段落号。
- 显示采用系统滚动或按屏停靠，没有仿真翻页。开启旁白时使用滚动。按段触发操作。如需按书签导航，可在「阅读与听书」中开启「旁白本章书签转子」，默认关闭。朗读使用中文系统语音，支持暂停、继续、按时间或读完本章定时、自动跨章和当前句高亮。定时停止后 24 小时内可回到定时开始处。可选择可用的中文声音，语速按 5% 调整，朗读中修改立即生效。定时只停止一次。已接入后台音频、锁屏控制、耳机拔出暂停及中断处理，仍待真机验证。离开阅读页或锁屏后继续朗读，可用底部迷你播放器控制。
- 在线书可下载全书，或从正在读的章节往后下载 50 章。每次只请求一页，间隔 1 至 1.6 秒，被限流或断网时按 5、20、60 秒重试，仍失败则停止并保留进度。下载可隐藏为悬浮按钮。离开应用后系统可能暂停下载，回到应用自动继续，朗读期间可在后台进行。关闭应用后需重新点下载，已下载的章节会跳过。
- 发现、搜索和换源使用 Legado JSON 的部分规则，说明见 [书源范围](SOURCES.md)。没有预装外部书源。换源会保留原书并尝试按章节名定位。目录更新限原有章节顺序及网址不变的追加更新。
- 设置中的「备份与恢复」导出自有 ZIP，含原文、缓存和个人记录。未加密，请妥善保存。只恢复书架中不存在的书，不包含书源、服务器密码或系统偏好。单书 JSON 上限 64 MB，合计 128 MB、最多 2000 本。此 ZIP 与 Android 备份格式不同。
- WebDAV 只同步当前应用的进度、书籍标识与书签摘录，采用 HTTPS Basic 认证。需已存在的私人文件夹。更新已有同步文件时需要强 ETag，缺少时只合并到本机。用户名和目录保存在本机，应用专用密码默认每次输入，可选择存入本机钥匙串。打开书籍或重新导入同一文件不会刷新进度时间。文件名为 jiandu-codex-progress-v1.json。以设备时钟较新者为准，书签并集合并，已删书签可能再出现。相同字节的本地文件或相同在线图书地址可匹配。请先导入同一文件再进行同步。
- 已支持从 Android 备份中单独提取书源。目前不含 Android 书架整库迁移、RSS、漫画、完整动态书源和商店发布素材。首次试用请先用样本或副本。

## 验证记录

安装 .NET 8 SDK 后在本目录运行 `dotnet run --project Checks/Checks.csproj`。该项目直接编译同一份核心源码，用本机 SQLite 和内存 HTTP 响应验证导书、存取、书源和同步。每次推送和合并请求都会由 Core checks 工作流自动运行。

设置环境变量 `READBOX_ANDROID_SAMPLE` 指向原版默认的 `bookSources.json` 后再运行，可额外验证书源样本的导入和导出。核心检查不覆盖 UIKit、系统旁白、耳机线控或真实网络服务。界面和真机验收步骤见 [ACCESSIBILITY.md](ACCESSIBILITY.md)。
