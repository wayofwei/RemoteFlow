# RemoteFlow 远程控制（v2）

一款类似「向日葵」的远程控制软件：**手机控手机、电脑控电脑**，先实现了 **Android 控 Android** 和 **Windows 控 Windows**；因为两端用同一套协议，**Windows ↔ Android 互控**也能直接用（能力受各自输入方式限制，见下表）。

> **v2 更新要点**（评审后升级，详见 `docs/评审报告.md`）：握手改为**挑战应答**（密码不再出现在网络上），鉴权通过后**画面、键鼠、心跳全部 AES-256-GCM 端到端加密**（中继只看到密文）；密码连续错 5 次锁定 30 秒（服务级，重连不能绕过）；默认密码升级为 8 位；修复 Android 14 上旋转屏幕会崩溃的问题；控制端输入改为有界队列 + 专用发送线程，界面更流畅。

整个项目分三块，全部在本仓库里：

| 组成部分 | 作用 | 一句话解释 |
|---|---|---|
| **被控端 Host** | 把本机屏幕发给控制端，并执行对方发来的鼠标/键盘/触摸操作 | 被操作的那台设备 |
| **控制端 Viewer** | 显示远程画面，把本机的鼠标、键盘、触摸转换成指令发出去 | 你手里正在操作的那台设备 |
| **中继服务器 Relay** | 帮两边按「6 位连接码」牵线，之后只做数据转发 | 类似电话总机：只接线、不偷听内容，也不保存画面 |

Windows 端同一个 `RemoteFlow.exe` 既能当被控端也能当控制端；Android 端同一个 APK 也是两种角色都带。

---

## 1. 交付物清单

| 路径 | 说明 |
|---|---|
| `dist/RemoteFlow.exe` | **Windows 端单文件程序**（约 63 MB，自带 .NET 运行时，免安装）。双击即用，同时具备被控端和控制端 |
| `dist/RemoteFlow-android-v1.0.0-debug.apk` | **Android 端安装包**（约 0.86 MB，debug 签名，支持 Android 8.0 / API 26 及以上） |
| `relay/relay_server.py` | 中继服务器。纯 Python 标准库，Python 3.8+ 直接跑，不需要 `pip install` 任何东西 |
| `windows/RemoteFlow/` | Windows 端完整 C# 源码（WinForms / .NET 8，零第三方依赖） |
| `android/` | Android 端完整 Kotlin 源码（纯系统 API，零第三方依赖，自带 Gradle Wrapper） |
| `docs/协议与架构.md` | 协议 v2 规范：帧格式、消息类型、挑战应答握手与 AES-GCM 加密信封、会话流程、输入映射、安全说明 |
| `docs/评审报告.md` | 对照 RustDesk / scrcpy / Sunshine / Android 官方文档的评审报告：P0/P1/P2 问题清单、已改与未改项、回归结果、路线图 |
| `docs/公网部署中继.md` | 跨网络使用（两台手机在不同局域网）时如何让中继有公网入口：云服务器 / 家用宽带端口映射 / Tailscale 虚拟局域网 |
| `relay/remoteflow-relay.service` | Linux 云服务器上把中继注册为 systemd 常驻服务的单元文件 |
| `tools/smoke_test.py` | Windows 被控端 + 中继的端到端自测脚本（19 项检查，协议 v2 加密，一条命令跑完） |
| `tools/security_test.py` | 协议 v2 安全自测（9 项：密文篡改检测、连续 5 次错密码锁定） |
| `README.md` | 本文件 |

> 跑测试脚本需要额外装两个 Python 包：`pip install pillow cryptography`（Pillow 校验 JPEG 可解码，cryptography 提供 AES-GCM）。程序本身不依赖这两个包。

---

## 2. 五分钟上手

下面三步：**先起中继 → 再开被控端拿连接码 → 最后用控制端连上去**。

### 第 1 步：启动中继服务器（找一台双方都能访问的电脑或云服务器）

```bash
python relay/relay_server.py --port 9800
```

看到 `RemoteFlow Relay 已启动，监听 0.0.0.0:9800` 即可。

- 监听地址/端口可改：`--host 0.0.0.0 --port 9800`。
- 想跨公网用，云服务器安全组 / 防火墙要**放行 TCP 9800**；v2 下画面、键鼠、心跳全部端到端加密，中继只转发密文、看不到密码和画面；但中继链路本身没有 TLS（连接码可被旁观），公网部署仍建议套 VPN / TLS 隧道，或先用 frp/ZeroTier/Tailscale 把几台设备放进同一个虚拟局域网（见第 6 节）。
- 中继日志会打印 `被控端上线：连接码 XXXXXX`、`控制端配对成功` 等，方便排查。
- 中继默认监听 `0.0.0.0:9800`，客户端直接填 `公网IP:9800`（或 `域名:9800`）即可。**两台设备不在同一个局域网**时，需要有公网入口：推荐放一台云服务器（或在家用网关做 9800 端口映射，或给设备装 Tailscale 组虚拟局域网），详细步骤见 `docs/公网部署中继.md`。

### 第 2 步：在被控端开启共享，拿到「连接码 + 密码」

**Windows 被控端**

1. 双击 `dist/RemoteFlow.exe`，默认就是「**本机被控**」页。程序启动即自动连接中继并开始共享，不需要再点按钮。
2. 页面上会显示 **6 位连接码**（由中继分配）和 **连接密码**（默认随机 8 位数字，点「换一个」可重生成，也可以直接改，6~12 位字母或数字）。
3. 把「连接码 + 密码」告诉控制端。想暂停共享点「停止共享」，想重新上线点「开始共享」/「刷新连接码」。

> 首次使用请先把中继地址改成你自己的中继：启动后的 `config.ini` 默认是 `RelayHost=127.0.0.1`。有两种改法：
> - 切到「控制远程设备」页，右上角「中继服务器」改成 `中继IP:9800`，点一下别处或直接点「连接」就会保存；
> - 或直接编辑 `%APPDATA%\RemoteFlow\config.ini` 里的 `RelayHost=`、`RelayPort=`，保存后重启程序。

**Android 被控端**

1. 安装 `dist/RemoteFlow-android-v1.0.0-debug.apk`（首次安装需允许「安装未知来源应用」；小米/华为等提示「纯净模式」时选继续安装）。
2. 打开 RemoteFlow，在「中继服务器」卡片填入中继地址（例如 `192.168.1.5:9800` 或 `你的云服务器IP:9800`），点「保存」。**留空 = 不连中继，只开局域网直连**（同一 Wi-Fi/热点的控制端直接填 `本机IP:9900`；此时首页没有 6 位连接码，只有「局域网直连 IP:9900」）。
   - 两台手机**不在同一局域网**时，可给两台手机都装 Tailscale 并登录同一账号组成虚拟局域网：被控机中继留空开始共享，控制端「控制其他设备」填 `被控机的 Tailscale IP(100.x.x.x):9900`，同样不经过 RemoteFlow 中继（Tailscale 底层是 WireGuard 端到端加密；直连打洞失败时会自动走它自己的 DERP 转发）。
3. 点「**开启无障碍服务**」（若显示未开启），在系统无障碍列表里找到「RemoteFlow 远程控制」并打开开关，返回应用。
   - 无障碍服务是安卓系统提供的「代替手指点击/滑动/输入」的官方接口，被控端靠它执行远程操作，**不需要 root**。
4. 点「**开始共享本机屏幕**」→ 系统弹出录屏授权框 → 点「立即开始/允许」。首页会显示 **6 位连接码** 和 **连接密码**（默认随机 8 位数字，可修改为 6~12 位字母或数字）。
5. 把连接码和密码告诉控制端。把 RemoteFlow 切到后台时屏幕共享继续运行（顶部会有「RemoteFlow 正在共享本机屏幕」的常驻通知，通知里可直接点「停止共享」）。

### 第 3 步：在控制端连上去

**Windows 控制端**

1. 打开 `RemoteFlow.exe`，点顶部「**控制远程设备**」。
2. 「连接码 / 地址」填两种之一：
   - 对方的 **6 位连接码** → 走中继（跨网络也能连）；
   - `对方IP:9900` → 走局域网直连（同一 Wi-Fi/局域网，不经过中继；对方界面「本机被控」页会显示它的直连地址）。
3. 填「密码」→ 点「**连接**」。
4. 连接成功后画面出现在中间：**点击画面即可用鼠标/键盘操作对方**（单击=点击，按住拖动=拖拽，滚轮=滚动，键盘按键按扫描码转发）。底部栏可以「发送文本」（向对方当前光标所在的输入框整段写入文字，适合给手机/电脑打中文），或点「全屏 F11」全屏查看；再按 F11 或点底部「退出全屏 F11」按钮退出全屏。顶部「断开」结束会话。

**Android 控制端**

1. 打开 RemoteFlow，在「**控制其他设备**」卡片：「6 位连接码 或 IP:端口」填对方的连接码（走中继）或 `对方IP:9900`（同局域网直连），再填连接密码，点「**连接并控制**」。
2. 进入画面页后：
   - **单指触摸画面** = 对方的点击 / 滑动 / 长按拖动（手指抬起时提交，略微滞后于抬手）；画面等比缩放居中，黑边区域不响应，坐标自动对齐；
   - 底部「**返回 / 主页 / 多任务**」= 对方手机的三大导航键（控制 Windows 时这三个按钮无效）；
   - 「**键盘**」弹出文字输入框，输入后点「发送」，文字会写入对方当前焦点输入框；
   - 「**断开**」退出控制。

> 小提示：Android 控 Windows 时，「返回/主页/多任务」和单指触摸会按协议映射成 Windows 的鼠标左键点击/拖动（没有右键和滚轮）；要完整键盘和滚轮，用 Windows 控制端。
> 同理，Windows 控 Android 时，鼠标左键、拖动、滚轮可用，键盘只支持文字发送和退格。

---

## 3. 能力矩阵（v2 实测/设计范围）

| 控制端 → 被控端 | 画面 | 鼠标 / 触摸 | 键盘 / 文字 | 导航键 |
|---|---|---|---|---|
| Windows → Windows | ✅ | ✅ 左中右键、滚轮、拖动 | ✅ 物理键盘按键（扫描码，中文输入走被控端输入法）+ 发送文本 | — |
| Android → Android | ✅ | ✅ 单指点击/滑动/拖动 | ✅ 发送文本 | ✅ 返回/主页/多任务 |
| Android → Windows | ✅ | ✅ 单指 = 左键点击/拖动 | ✅ 发送文本（生僻字走 Unicode，普通中文建议整段发送） | — |
| Windows → Android | ✅ | ✅ 左键点击/拖动、滚轮 = 上下滑动 | ✅ 发送文本、退格 | — |

---

## 4. 它是怎么工作的（给非硬件/网络背景的读者）

- **连接**：控制端和被控端都**主动去连中继**（所以被控端不需要公网 IP，也不用在路由器做端口映射）。被控端上线后中继发一个 6 位连接码；控制端报这个码，中继就把两边对接起来，之后只原样转发字节。
- **安全（v2 端到端加密）**：连上后先做「挑战应答」握手——被控端每次发一个新的随机数（盐），两端各自用「密码 + 盐」算出同一把密钥（PBKDF2-HMAC-SHA256，12 万轮），然后各算一个暗号互相验证对方知道密码，**密码本身从不在网络上传输**。握手结束后每帧画面、每个鼠标键盘事件都用 AES-256-GCM 加密（每帧随机 nonce，帧类型参与校验），中继只能看到密文，改动任意 1 个比特都会被发现并断开。连续 5 次密码错误锁定 30 秒。
- **直连**：被控端同时在本机 TCP 9900 端口监听，同一局域网的控制端直接填 `IP:9900` 就绕过了中继。
- **画面**：被控端截屏 → 缩到最大宽度以内（Windows 1600 像素 / Android 720 像素）→ 压成 **JPEG**（一种常见图片压缩格式，体积小但画质略有损）→ 每帧带 9 字节头（宽、高、编码类型）发给控制端。画面没变化就跳过不发，省流量；控制端永远只显示最新一帧，网络卡顿时旧帧直接丢弃。
- **坐标归一化**：鼠标/触摸坐标不用像素，而是统一换算成 0~65535 的「千分尺」再发；被控端再按自己屏幕的实际像素还原。这样两台分辨率不同的设备（比如 2560×1600 的电脑控 1080×2400 的手机）也不会点歪。
- **输入注入**：
  - Windows 被控端调用系统 `SendInput` 合成鼠标键盘事件（扫描码方式，兼容大部分软件；文字用 Unicode 方式逐字输入，可以打中文）；
  - Android 被控端调用无障碍服务的 `dispatchGesture` 注入单击/滑动/拖动，用 `ACTION_SET_TEXT` 写入文字，用 `performGlobalAction` 执行返回/主页/多任务。
- 完整帧格式与字节布局见 `docs/协议与架构.md`。

---

## 5. 配置与文件位置

**Windows：`%APPDATA%\RemoteFlow\config.ini`**（即 `C:\Users\<你>\AppData\Roaming\RemoteFlow\config.ini`，首次运行自动生成）

| 键 | 默认值 | 说明 |
|---|---|---|
| `RelayHost` | `127.0.0.1` | 中继服务器地址，改成实际中继的 IP/域名 |
| `RelayPort` | `9800` | 中继端口 |
| `Password` | 随机 8 位 | 被控端连接密码（可在界面改 6~12 位字母/数字，界面改完也会写回这里） |
| `DirectPort` | `9900` | 被控端局域网直连监听端口 |
| `MaxWidth` | `1600` | 发送画面的最大宽度（320~7680，越大越清晰也越吃带宽） |
| `Quality` | `60` | JPEG 质量（20~95） |
| `Fps` | `15` | 目标帧率（1~30） |

- `config.ini` 改完需重启 `RemoteFlow.exe` 生效（中继服务器地址在界面里改则立即生效）。
- 诊断日志：`%APPDATA%\RemoteFlow\diagnostics.log`（程序异常或画面推流问题时看这里）。
- 程序是绿色的：删掉 `RemoteFlow.exe` 和 `%APPDATA%\RemoteFlow` 文件夹即可彻底卸载。

**Android**：设置存在应用私有 SharedPreferences（`remote_flow`：`relay` 中继地址、`password` 连接密码、`direct_port` 直连端口默认 9900）；画面参数固定为最大宽 720、JPEG 质量 55、约 15 帧/秒；「开始共享」每次都需要重新点一次系统录屏授权（Android 10+ 的系统安全限制，无法绕过，没有 root 时无法自动点掉）。被控端首页最下方有实时日志，排查问题很方便。

---

## 6. 安全边界与已知限制（v2 请务必了解）

**安全边界**

- **端到端加密（v2 新增）**：鉴权通过后，画面、键鼠事件、心跳**全部**是 AES-256-GCM 密文，密钥只存在于控制端与被控端内存中，中继看不到、也改不动；密码不上线，只以 HMAC 暗号参与挑战应答，控制端和被控端还会互相校验对方的暗号。
- **中继链路无 TLS（仍存在的边界）**：握手阶段的随机数和暗号、以及中继分配的 6 位连接码仍是明文，旁观者能看到连接码并抢答（抢答者不知道密码，过不了握手）；暗号被截获也反推不出密码（12 万轮 PBKDF2 + 随机盐）。公网部署请在可信隧道里跑（WireGuard、Tailscale/ZeroTier、frp + TLS），或给中继套 Nginx/HAProxy 的 TLS 终止。
- **鉴权与防爆破**：被控端在密码验证通过前**不采集屏幕、不发送任何画面**；密码连续错 5 次锁定 30 秒（服务级全局状态，重连/换连接码不能绕过），错误后还有渐进延迟；同一被控端同一时刻只接受一个控制端（第二个人会被拒绝并提示「该设备已有控制端正在连接」）。
- **连接码**：由中继随机分配，被控端下线即失效；被控端重连中继后连接码可能变化，以界面显示为准。
- 程序不做任何后台上报，不依赖任何第三方云服务；中继日志只记录连接事件和 IP，不保存画面内容。

> 更完整的评审结论、P0/P1/P2 清单与路线图见 `docs/评审报告.md`；加密细节见 `docs/协议与架构.md` 第 2.4 节。

**已知限制**

- 仅支持单控制端；不支持多显示器切换（Windows 被控端采集的是**全部显示器拼成的虚拟桌面**，一起显示）；不支持声音、文件传输、剪贴板同步、录制回放。
- Windows：被控端锁屏界面、UAC 提权弹窗（管理员身份确认框）上模拟输入会失效（系统安全桌面隔离）；以管理员身份运行 `RemoteFlow.exe` 可减少「点了没反应」的情况（被控端进程权限需不低于目标窗口）。
- Android 被控端：手势在**手指抬起时**才一次性提交，所以远程操作比本机操作略有延迟（局域网通常 <100ms 体感）；部分 App 的密码框或自绘输入框拒绝无障碍写入文字（系统的安全限制），此时「发送文本」可能无效；部分国产 ROM 会限制后台前台服务，建议在系统设置里给 RemoteFlow 关闭电池优化/允许自启动，否则切后台久了可能被系统停掉共享。
- Android 控制端：只支持单指触摸（无双指缩放）；竖屏。
- 开发构建的 APK 使用 Android 默认调试签名（`CN=Android Debug`），适合直接安装测试与内部分发；正式上架应用商店需要换自己的发布签名（见第 7 节），并可能被部分安全软件提示「未上架应用」。

---

## 7. 如何自己构建

### 7.1 Windows 端

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 10/11 x64）：

```powershell
# 在仓库根目录执行；输出单文件、自包含的 dist\RemoteFlow.exe
dotnet publish windows/RemoteFlow/RemoteFlow.csproj -c Release -o dist
```

- 工程文件 `windows/RemoteFlow/RemoteFlow.csproj`：`net8.0-windows`、`win-x64`、`SelfContained`、`PublishSingleFile`、`EnableCompressionInSingleFile`，零 NuGet 依赖，离线也能编。
- 直接 `dotnet build windows/RemoteFlow/RemoteFlow.csproj -c Release` 也可以，中间产物在 `bin/`、`obj/`。
- 本仓库的 `dist\RemoteFlow.exe` 就是用上述 `dotnet publish` 命令实际编译出来的（.NET SDK 8.0.428）。

### 7.2 Android 端

**环境要求**：JDK 17 + Android SDK（`platforms;android-34`、`build-tools;34.0.0`、`platform-tools` 可选）；Gradle 不用单独装，工程自带 Wrapper（Gradle 8.7 + Android Gradle Plugin 8.4.2 + Kotlin 1.9.24）。

```powershell
cd android
# Windows：gradlew.bat assembleDebug    macOS/Linux：./gradlew assembleDebug
gradlew.bat assembleDebug
# 产物：android\app\build\outputs\apk\debug\app-debug.apk
gradlew.bat assembleRelease      # 需要正式签名时用；默认产出 app-release-unsigned.apk
```

- 也可用 Android Studio（Koala 及以上）直接 `Open` 打开 `android/` 目录运行/打包。
- **SDK 装在哪**：在与项目无关的目录建好 Android SDK 后，设置环境变量 `ANDROID_HOME` 指向它，并在 `android/local.properties` 里写 `sdk.dir=C\:\\path\\to\\sdk`（或用 `ANDROID_HOME` 环境变量）。首次构建 Gradle 会自动从 Google Maven 下载 AGP 与 Kotlin 插件（约 700 MB 缓存），国内网络慢可以：
  - 在 `%USERPROFILE%\.gradle\init.d\` 放一个镜像 init 脚本（优先阿里云 `https://maven.aliyun.com/repository/google`、`.../public`、`.../gradle-plugin`，官方仓库兜底）；
  - 或把 `android/settings.gradle.kts` 里的 `google()`、`mavenCentral()` 前面手动加上同样的阿里云仓库地址。
- **中文路径**：`android/gradle.properties` 已写 `android.overridePathCheck=true`，所以工程放在含中文的目录（如 `E:\workspace\task\远程控制\android`）也能正常构建；万一你的机器上 `aapt2` 仍报路径编码错误，把 `android` 目录复制到纯英文路径再构建即可。
- **正式签名（可选）**：`keytool -genkeypair -keystore release.jks -alias remoteflow -keyalg RSA -keysize 2048 -validity 36500` 生成密钥后，在 `app/build.gradle.kts` 的 `buildTypes.release` 里加 `signingConfig = signingConfigs.getByName("release")` 并用 `apksigner sign --ks release.jks app-release-unsigned.apk` 签名（或用 Android Studio 的 Generate Signed APK）。
- 本仓库的 APK 已在本机实际编译通过：Windows + Temurin JDK 17.0.21 + Android SDK Platform 34 + Build-Tools 34.0.0 + Gradle 8.7，`assembleDebug` 成功（packages: `com.remoteflow.android`，minSdk 26，targetSdk 34，versionName 1.0.0）。

### 7.3 中继服务器

无构建步骤，Python 3.8+ 直接运行：

```bash
python relay/relay_server.py --host 0.0.0.0 --port 9800
```

---

## 8. 自测与验证情况（如实说明）

**已验证 ✅**

| 项目 | 方法 | 结果 |
|---|---|---|
| 中继 + Windows 被控端端到端（协议 v2 加密） | `python tools/smoke_test.py`（自动拉起中继和 `dist\RemoteFlow.exe`，用 Python 独立实现的 AES-GCM 控制端跑完协议全流程，结束后恢复原有配置） | **19 / 19 通过**：中继配对拿到 6 位码、错误密码被拒、正确密码通过挑战应答并校验被控端回执暗号（hostProof）、屏幕尺寸 2560×1600、解密后收到 1280×800 合法 JPEG 并可解码、PING/PONG 往返约 1.9 ms、发 F24 按键后会话正常继续收帧、同一码第二个控制端被拒（忙）、断开后用同一连接码重连成功、等待旧会话心跳超时后局域网直连 `127.0.0.1:9900` 鉴权并收帧成功 |
| 安全自测（v2） | `python tools/security_test.py` | **9 / 9 通过**：把一帧合法密文翻转 1 bit 发给被控端 → 校验失败立即断开；连续 5 次错误密码全部拒绝并断开；被控端自动重连拿到新连接码后，锁定期内用正确密码握手仍被拒（「尝试过于频繁，请稍后再试」） |
| Windows 图形界面端到端 | 同时启动两个 `RemoteFlow.exe` 实例：一个当被控端，一个自动填入连接码和密码点「连接」 | 控制端成功显示被控端桌面的实时画面（递归镜像），说明 v2 握手、hostProof 校验、加密推流在图形界面路径正常；「本机被控」和「控制远程设备」两页在 150% DPI（2560×1600）下排版正常 |
| Windows 编译 | `dotnet publish -c Release` | 成功，生成约 63 MB 单文件 `dist\RemoteFlow.exe` |
| Android 编译 | `gradlew assembleDebug`（JDK 17 + Android SDK 34） | 成功，`dist\RemoteFlow-android-v1.0.0-debug.apk`（约 0.86 MB）；`aapt2 dump badging` 确认包名/版本/SDK/入口 Activity 正确；`apksigner verify` 签名有效；清单中 `HostService(mediaProjection)` 与 `RemoteAccessibilityService(BIND_ACCESSIBILITY_SERVICE)` 均已注册 |

**未验证 ⚠️（请重点实测）**

- **Android 真机运行**：本机没有 Android 手机/模拟器/真机调试环境，所以 APK 虽然**编译通过、签名有效**，但以下运行环节尚未在真实设备上跑过：系统录屏授权弹窗、MediaProjection 采集与**旋转时调整虚拟屏幕尺寸**（Android 14 兼容改法）、v2 加密握手、无障碍手势注入（点击/滑动/文字/导航）、Android↔Android 与 Android↔Windows 互控的实际画面与延迟。请用两台 Android 手机（或 Android + Windows）按第 2 节实测。
- 如果 Android 端出现问题，请把**被控端首页底部日志**（或 `adb logcat | findstr remoteflow`）和控制端顶部状态栏的报错文字发给我，按现象定位修复。

**自测命令**

```powershell
pip install pillow cryptography   # 仅测试脚本需要
python tools\smoke_test.py            # 默认测 dist\RemoteFlow.exe + 中继 9800（19 项）
python tools\security_test.py         # 密文篡改检测 + 密码锁定（9 项）
python tools\smoke_test.py --help     # 查看可调参数（--exe / --port 等）
```

> 注意：两个测试脚本都会临时改写 `%APPDATA%\RemoteFlow\config.ini`（测试密码 246810、中继 127.0.0.1:9800），结束时恢复原文件；运行前请确认 9800/9900 端口没有被上一次调试遗留的进程占用，并关掉正在运行的 RemoteFlow。测试结束后 `tools\_relay_test.log`、`tools\_relay_security.log` 为临时日志，可直接删除。

---

## 9. 目录结构

```
远程控制/
├─ README.md                      ← 本文件
├─ dist/
│  ├─ RemoteFlow.exe                            Windows 单文件程序（被控端 + 控制端）
│  └─ RemoteFlow-android-v1.0.0-debug.apk       Android 安装包（被控端 + 控制端）
├─ relay/
│  └─ relay_server.py             ← 中继服务器（Python 标准库）
├─ docs/
│  ├─ 协议与架构.md               ← 协议 v2 规范（含挑战应答与 AES-GCM 加密信封）
│  └─ 评审报告.md                 ← 对照 RustDesk/scrcpy/Sunshine 的评审与路线图
├─ tools/
│  ├─ smoke_test.py               ← Windows 端到端冒烟测试（协议 v2，19 项）
│  └─ security_test.py            ← 安全自测（篡改检测、密码锁定，9 项）
├─ windows/RemoteFlow/            ← Windows 端源码（C# WinForms）
│  ├─ Program.cs / MainForm.cs          入口、主窗体与页签
│  ├─ HostPanel.cs / HostManager.cs     本机被控界面、中继注册/直连监听/推流/鉴权/输入映射
│  ├─ ViewerPanel.cs / RemoteView.cs    控制远程设备界面、会话线程、画面控件与键鼠转发
│  ├─ ScreenCapture.cs / InputInjector.cs  截屏与 JPEG 编码、SendInput 输入注入
│  ├─ Crypto.cs                         协议 v2 端到端加密（PBKDF2 / HMAC / AES-256-GCM）
│  ├─ Protocol.cs / Net.cs / AppConfig.cs / Diag.cs / Theme.cs
│  └─ RemoteFlow.csproj / app.ico
└─ android/                       ← Android 端源码（Kotlin，包名 com.remoteflow.android）
   ├─ settings.gradle.kts / build.gradle.kts / gradle.properties / gradlew(.bat)
   └─ app/
      ├─ build.gradle.kts / proguard-rules.pro
      └─ src/main/
         ├─ AndroidManifest.xml
         ├─ java/com/remoteflow/android/
         │  ├─ MainActivity.kt                 首页（中继设置、开启共享、连接其他设备）
         │  ├─ HostService.kt                  被控前台服务（录屏采集、中继/直连、v2 握手、输入执行）
         │  ├─ ControlActivity.kt              控制端画面页（v2 握手、收帧显示、触摸/导航/文字发送）
         │  ├─ RemoteCanvasView.kt             画面显示控件（等比居中 + 触摸坐标换算）
         │  ├─ RemoteAccessibilityService.kt   无障碍服务（手势/文字/导航注入）
         │  ├─ Crypto.kt                       协议 v2 端到端加密（与 Crypto.cs 逐字节一致）
         │  ├─ HostState.kt / Net.kt / Protocol.kt
         └─ res/  layout、drawable、values、xml/accessibility_service_config.xml
```

---

## 10. 后续可以加的功能（按优先级的建议）

1. **Android 真机实测与手感优化**：真机跑通 v2 互控；手势「边移动边注入」（现在抬手才提交）、双指缩放、系统输入法直通。
2. **视频编码升级**：Windows 用硬件编码、Android 用 MediaCodec 硬编 H.264，替代 JPEG 逐帧（scrcpy/Sunshine 方案），带宽降一个量级。
3. **传输层与中继**：中继前加 TLS（或内置自签证书）、参考 RustDesk 把 ID 会合与中继转发拆成两个服务、连接码限速防枚举。
4. **弱网优化**：控制与视频拆独立 socket、自适应码率（按 PING 延迟/丢帧调质量与帧率）、FEC 抗丢包。
5. **被控端无人值守**：Windows 开机自启 + 固定连接码（自定义设备号/账号体系）、Android 常驻无障碍。
6. **体验**：多显示器选择、剪贴板同步、文件互传、声音转发。
7. **多平台**：macOS 控制端/被控端、iOS 控制端（仅观看 + 触控）、Web 控制端。