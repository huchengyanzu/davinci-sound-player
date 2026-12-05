# 达文西的播放器

播放队列支持名称、拼音全拼、首字母和部分拼音搜索，例如“七里香”可输入 `qlx`、`qilixiang` 或 `qil`。拼音字表来自 Unicode 17.0.0 Unihan，已随 EXE 内置；来源和许可证位于 `Assets/Pinyin`。多音字按字表中的读音匹配，可能同时匹配多个读音。

EXE 内置敲门声、咳嗽声、滴滴滴三个 MP3。首次使用此版本时自动补充到播放列表一次，保留已有音频；手动删除后不重复添加。内置文件自动释放到设置目录下的 `DefaultAudio` 文件夹，无需另带音频文件。

Windows 桌面应用，C# / WPF / .NET 10。沿用用户确认的 WPF 原型，已接入真实音频和系统服务。

## 直接下载

到 [Releases](https://github.com/huchengyanzu/davinci-sound-player/releases/latest) 下载 `davinci-sound-player-v1.0.0-win-x64.exe`（即“达文西的播放器”），双击即可运行。EXE 包含 .NET 10.0.10 运行环境，无需安装 Python、Node.js、.NET、FFmpeg 或第三方解码包。面向 Windows 10 22H2 / Windows 11 x64。

1. 在“播放列表”里添加音频，或者添加整个文件夹中的音频。
2. 在“音频设备”里选择麦克风和播放设备。没有声音输入时，可直接打开 Windows 麦克风权限设置。
3. 设置触发阈值、顺序/随机，以及单首/整个列表。
4. 软件启动即监听并申请阻止系统空闲休眠；最小化、收进托盘后继续运行。屏幕可以熄灭。
5. 点击窗口关闭按钮会收进托盘；托盘右键“退出软件”才会完全退出，并释放防休眠请求。重复双击 EXE 会打开现有窗口。

麦克风只用于计算实时 RMS 音量，不保存录音。点击“手动播放”可以直接开始一轮；底部播放栏支持上一首、下一首、暂停/继续、停止、定位及音量。

## 播放与触发规则

- 顺序单首：每次声音触发播放下一首；播放完成后选中后续曲目。
- 随机单首：每次触发随机选择一首。
- 顺序全列表：声音触发从列表第一首播放一轮。
- 随机全列表：打乱列表播放一轮，每首一次。
- 手动点击列表中某一首时，从该曲目开始本轮。
- 一轮播放期间继续读取音量，但不叠加触发。结束或停止后进入冷却，且必须检测到音量低于阈值后才能重新触发。
- 持续超阈值时长、冷却时间可调。暂停音乐时维持本轮，不接受新触发；停止音乐可以结束本轮。

## 音频格式

使用 Windows Media Foundation 解码、Windows 音频接口录放音，文件流式读取。

| 格式 | 本机验证 |
| --- | --- |
| MP3 | 真实解码、静音播放完成 |
| WAV / PCM | 真实解码、静音播放完成 |
| M4A / AAC | 两种文件均真实解码、静音播放完成 |
| FLAC | 真实解码、静音播放完成；读取 STREAMINFO 精确时长 |
| WMA | 真实解码、静音播放完成 |

导入时实际解析文件。损坏、受保护或系统无法解码的文件会显示中文原因。文件扩展名不保证某一种编码必然可用。其他格式（如 OGG/Opus/AIFF）可尝试导入，以实际解码结果为准，未作为免安装保证范围。Windows N 或删减系统缺少媒体组件时，可能需要系统的 Media Feature Pack。

FFmpeg 仅在开发验证阶段用于生成测试素材，不随软件运行，也不是用户环境依赖。

## 分贝与校准

未校准时显示“相对音量”，刻度为真实 dBFS + 100；它不是准确环境声压级。

如有参考声级计，将其与麦克风放在相近位置，在稳定环境声下输入参考读数并点击“用当前声音校准”。校准后显示“估算分贝”，校准值按输入设备保存。更换麦克风或改变系统输入增益后，应重新校准。系统默认麦克风若被切换成其他物理麦克风，也需要重新校准；建议校准时选择具体设备。当前不提供 A 计权或专业声级计精度保证。

## 蓝牙及设备

扫描附近处于可发现状态的经典蓝牙耳机/音箱，展示配对/连接快照。配对及连接通过 Windows 蓝牙设置完成；连接后的音频端点出现在输出列表。系统默认项在打开新的音频流时使用系统默认设备。输入输出使用 Windows endpoint ID 保存选择，异常掉线不主动回退到其他扬声器。

经典发现 API 不覆盖仅 BLE / LE Audio 的发现；这些设备可先在 Windows 设置连接，再从本软件的音频输出列表选择。本机没有可用蓝牙适配器，实际蓝牙配对、断连恢复和音箱播放需要在带硬件的电脑验收。

## 数据与错误处理

设置和播放列表保存在 `%LOCALAPPDATA%/DavinciMusic/settings.json`，自动保存。音频保留在原位置，不复制、不修改。移动或删除音频后，需要重新添加。

设置使用临时文件与原子替换保存；损坏文件先备份再允许写入新设置。麦克风异常后自动重试，音频设备列表定期刷新。手动休眠、合盖、系统更新重启等仍由 Windows 决定；防休眠功能针对系统空闲休眠。

## 开发和发布

```powershell
# 开发构建
 dotnet build -c Release -p:SelfContained=false -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false
# 正常发布（需要对应 SDK/运行时包）
 .\publish.ps1
# 本开发机的离线发布
 .\publish.ps1 -Offline
```

本次 NuGet 下载连接不可用，离线发布从本机真实安装的 .NET 10.0.10 提取运行时文件，并使用已缓存的 Windows Desktop 运行时，交给标准 SDK 单文件发布流程。没有修改全局包缓存或伪造官方签名包。来源与哈希在 `artifacts/offline-publish/derived-core-runtime-10.0.10/PROVENANCE.json`。

## 验证证据

详见 `VALIDATION.md`。最终 EXE 验证记录位于 `artifacts/release-check/verification.txt`，WPF 截图在同目录。

`--diagnostics <目录>` 是开发验证入口：使用独立设置目录，短时启动真实麦克风和防休眠服务，在提供 fixtures 时进行静音播放验证并输出截图，随后退出；不更改普通用户配置。`--capture <目录>` 仅枚举音频设备和渲染界面，不启动监听或防休眠。

原型 EXE 与旧验证材料仍保存在 `dist` 和 `artifacts` 内，正式交付请使用 `release`。


---

## 源码说明

本项目源码公开，采用 PolyForm Noncommercial 1.0.0 许可证：欢迎免费下载、查看、修改和分发，用于个人学习、娱乐等非商业目的；商业使用需事先获得授权，详见文末[许可证](#许可证)。本仓库只包含构建该软件所需的源码与资源文件，**不包含任何编译产物、发布包、验证快照或测试素材**；原开发目录中的 `bin/`、`obj/`、`dist/`、`release/`、`artifacts/` 等目录均未纳入，相关规则见 `.gitignore`。

仓库中的中文文件名（例如 `达文西的播放器.csproj`、`Assets/DefaultAudio/敲门声.mp3`）是项目的一部分，请保持原样，不要重命名，否则 csproj 的资源匹配与代码中的嵌入资源名会失效。

## 构建方式

- 平台：Windows；需安装 **.NET 10 SDK**（目标框架 `net10.0-windows`，使用 WPF 与 Windows Forms）。
- 还原依赖：`dotnet restore`
- 开发构建：`dotnet build`（若只需编译、不发布单文件，可加 `-p:SelfContained=false -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false`）。
- 发布单文件自包含 EXE：执行 `publish.ps1`（内部调用 `dotnet publish -c Release -r win-x64 --self-contained true`，输出到 `artifacts/publish` 并复制到 `release`）。
- **离线 CI**：单文件自包含发布需要对应版本的运行时包。在无法访问 NuGet 的离线环境中，需预先把 `10.0.12` 版本的 **win-x64 runtime packs**（以及对应的 Windows Desktop 运行时包）放入 NuGet 缓存，否则 `dotnet restore` / `dotnet publish` 无法取得所需包。`publish.ps1 -Offline` 依赖原开发机 `artifacts/offline-publish` 下的私有离线材料，本开源副本不含该目录，因此在干净环境中不可用，请使用普通发布方式。

> 说明：原文档中提及的 `artifacts/`、`release/`、`dist/` 以及 `VALIDATION.md` 里的验证证据，均为历史开发快照，不随本开源仓库提供；请以本仓库实际内容为准。

## 资源与第三方数据

- `Assets/Pinyin/` 下的拼音字表 `pinyin.tsv` 来自 **Unicode 17.0.0 Unihan** 发音数据（kMandarin / kHanyuPinyin / kTraditionalVariant），经去声调、ü→v 等处理生成，供名称、全拼、首字母与部分拼音搜索使用。其**来源与许可**见同目录的 `SOURCE.txt`（来源链接与 SHA256）和 `UNICODE-LICENSE.txt`（Unicode License V3，SPDX `Unicode-3.0`）。该数据版权归 Unicode, Inc. 所有，按上述许可条款使用。
- `Assets/DefaultAudio/` 下的三个内置提示音（敲门声、咳嗽声、滴滴滴）为**通用音效**，作为嵌入资源随程序发布，首次运行时释放到设置目录下的 `DefaultAudio` 文件夹。**使用者可自行替换**这些文件；本项目**不主张对这三个音效的所有权**，其权利归各自权利人所有。
- `Assets/davinci.ico` 为程序图标。

## 许可证

本项目采用 **PolyForm Noncommercial License 1.0.0**，完整条款见仓库根目录 [`LICENSE`](LICENSE)，`Required Notice: Copyright (c) 2026 huchengyanzu`。

- **允许**：个人及非商业组织免费下载、使用、复制、修改和分发本软件及修改版，需保留许可证与版权声明。
- **不允许**：任何商业目的的使用，包括销售、付费分发、集成进商业产品或商业服务。商业授权请通过 Issue 联系作者。

第三方数据（Unicode Unihan 拼音字表）适用 `Assets/Pinyin/UNICODE-LICENSE.txt` 中的 Unicode License V3；内置提示音的权利不归本项目主张。

> 说明：该许可证限制商业使用，因此不属于 OSI 定义的严格“开源（Open Source）”许可证，准确说是“源码公开（source-available）”。

## 免责声明

本软件按“现状”（AS IS）提供，不附带任何明示或暗示的担保，包括但不限于适销性、特定用途适用性与不侵权。作者及贡献者不对因使用或无法使用本软件而产生的任何索赔、损害或损失承担责任。

本软件仅通过麦克风实时计算音量以触发播放，**不录制、不保存、不上传任何音频**；设置与播放列表保存在本机 `%LOCALAPPDATA%/DavinciMusic/settings.json`。请在遵守当地法律法规、尊重他人隐私与场所规定的前提下使用，避免在需要安静或涉及他人隐私的场合开启监听。使用者自行承担使用风险。
