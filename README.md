<div align="center">

# REm3u8-GUI

**N_m3u8DL-RE 的可视化操作界面。**

![Version](https://img.shields.io/badge/version-3.2.2-2ea043?style=flat-square)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?style=flat-square)
![License](https://img.shields.io/badge/license-MIT-3DA639?style=flat-square)

[下载](#下载) · [特性](#特性) · [快速开始](#快速开始) · [从源码构建](#从源码构建) · [数据与日志](#数据与日志) · [许可](#依赖与许可)

<img src="docs/screenshots/main-window.png" width="720" alt="REm3u8-GUI 主界面：左侧任务队列，右侧链接输入、参数设置与下载日志">

</div>

REm3u8-GUI 是 [N_m3u8DL-RE](https://github.com/nilaoda/N_m3u8DL-RE) 的 Windows 图形前端，一个不折腾命令行的 **m3u8 / HLS / MPD 视频下载器 GUI**。产物是一个 `REM-GUI.exe`：下载引擎与 FFmpeg 已编进程序内部，首次启动自动释放到程序目录，不需要安装包、不需要 .NET SDK、不需要另外下载任何附件。


## 特性

### 交付与运行

| 能力 | 说明 |
|:--|:--|
| **单文件交付** | `REM-GUI.exe` 内嵌 N_m3u8DL-RE 与 FFmpeg，程序目录里被误删哪个就重新释放哪个 |
| **零运行时依赖** | 只吃系统自带的 .NET Framework 4.8，Windows 10 / 11 开箱可跑 |
| **单实例接管** | 重复双击不会开出两个窗口，新链接直接转交给已运行的实例排队 |
| **高 DPI 适配** | PerMonitorV2 感知，界面按实际 DPI 等比缩放，跨显示器拖动不糊不错位 |
| **崩溃留证** | 未捕获异常写进 `logs\diag.log` 并弹窗告知路径，不是无声消失 |
| **诊断日志可查** | 界面直接给「诊断日志」入口，`logs\diag.log` 按 2 MB 滚动，记录被忽略异常的出处与收尾动作 |

### 下载链路

| 能力 | 说明 |
|:--|:--|
| **坏片自动补片** | 引擎报分片校验不通过或合并失败时两段自救：先重拉清单续跑补齐真分片，仍缺则用前后相邻分片顶替让它能合并；放弃阈值可调（1%–70%，默认 50%，即缺口超过阈值才放弃补片并如实报错），阈值以内一律补，不设绝对片数上限 |
| **暂停与继续** | 下载途中可暂停，分片与 `.resume.json` 原地保留，按钮当场变绿成「继续」，点它接着下；失败后同样可继续，不必再把续传文件拖回窗口 |
| **成功即清理** | 成功后删续传文件，并清掉 `.parts\` 分片目录与分离轨中间文件（`.m4s` / `.ts` / `.aac` 等）；同名音轨只在成品 mp4 确实存在时才删，成品没落盘一律保留 |
| **失败判定不只看退出码** | 引擎在某些情况下退出码为 0 但日志已报错，这类任务会被识别为失败，不会当成完成去清掉续传文件与分片 |
| **断点续传** | 中断后把 `.resume.json` 拖回窗口即可续传；分片目录已被清空时明确告知将从头下载，而不是在空目录里假装续传出 0 个分片 |
| **多码率选择** | 预检发现多清晰度清单时给出可选列表，选定后再进入下载 |

### 参数与安全

| 能力 | 说明 |
|:--|:--|
| **手动 AES-128** | 填 KEY 与 IV 即可（HEX / Base64 / 文件三种写法）；都留空时不下发任何解密参数，明文流按清单原样处理 |
| **常用参数全覆盖** | 容器格式、合并方式、轨道选择、线程数、限速、代理、请求头、超时与重试、下载后是否删分片、是否校验分片数 |
| **凭证不落明文** | 配置经 DPAPI 加密落盘；命令预览、界面输入框、日志文件统一打码 Cookie / Authorization / `?token=` / HLS 密钥 |
| **引擎可管理** | 内置引擎之外还能列出目录中的其他版本；下载安装带 SHA256 校验、解压防目录穿越、旧版本自动回收并只保留一个历史版本 |
| **更新清单内嵌** | 版本清单编进程序（`update.json`），无需外部文件；查询走 GitHub API 并附镜像加速。引擎支持一键下载安装（SHA256 校验 + 解压防目录穿越）；程序自身的更新只做提示与跳转发布页——运行中的 exe 无法自我替换 |

## 一次下载发生了什么

```text
粘贴链接 / 拖入 m3u8·mpd 文件 / 拖入 .resume.json
        │
        ├─ 预检 ── 格式·清单·分片·目录可写性 ──► 致命问题在此中止并说明原因
        │
        ├─ 参数拼装 ── 明文流不下发解密参数，凭证只以掩码形式出现在预览里
        │
        ├─ 起独立进程 ── 实时解析进度/速度/剩余时间，日志落盘前统一打码
        │
        ├─ 结束判定 ── 退出码 + 日志失败信号双条件
        │      ├─ 失败 ──► ① 重拉清单续跑补齐 → ② 相邻分片顶替 → 仍不行则保留续传并报错
        │      └─ 成功 ──► 清续传文件、清分片目录，标记完成
        │
        └─ 产物 ── 保存目录下的成品文件
```

## 下载

成品已发布，直接用现成的 exe，不必自行构建：

| 版本 | 文件 | 大小 | 形态 |
|:--|:--|:--|:--|
| v3.2.4 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.4/REM-GUI.exe) | 24.34 MB | 默认保存目录改为系统「下载」文件夹，数据目录搬回 exe 同目录的 `data\`；程序不再自动创建任何目录，保存目录不存在时报错提示改路径 |
| v3.2.2 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.2/REM-GUI.exe) | 24.33 MB | 并发身份与输入框修复（起跑改用入队时锁定的任务名，不再被输入框内容带偏；起跑后腾空链接与名称栏，队列推进不再顶掉下一条输入；续传与补片显式透传任务名） |
| v3.2.1 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.1/REM-GUI.exe) | 24.33 MB | 并发与收尾加固（关窗不再漏停并行任务、停止状态按引擎真实退出判定、进程退出瞬间的日志尾巴不再丢行；全仓并发审查修复 P0×5 / P1×10 / P2×10 / P3×6） |
| v3.2.0 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.0/REM-GUI.exe) | 24.29 MB | 新增多任务并行下载（并行任务同样具备自动补片）；暂停/继续/取消移入任务右键菜单；点击任务查看详细报错；底部暂停按钮移除 |
| v3.1.3 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.1.3/REM-GUI.exe) | 24.32 MB | 单文件免安装，引擎与 FFmpeg 已内置（修复日志区中文乱码、暂停后残留子进程、续传临时目录可能误删、引擎探测导致界面卡顿；去除日志区重复的白色滚动条与日志诊断） |
| v3.1.2 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.1.2/REM-GUI.exe) | 24.00 MB | 单文件免安装，引擎与 FFmpeg 已内置（修复解密失败误判、403 鉴权失效前置识别、续传前 token 时效探活，补片可命中残片；补片缺失率只算已落盘残片，未下载分片不再导致放弃） |
| v3.1.1 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.1.1/REM-GUI.exe) | 24.00 MB | 单文件免安装，引擎与 FFmpeg 已内置（修复高级设置多行输入框的白色原生滚动条，长 URL 与长参数改为自动折行） |
| v3.1.0 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.1.0/REM-GUI.exe) | 24.00 MB | 单文件免安装，引擎与 FFmpeg 已内置（新增暂停与继续、可调补片上限、诊断日志入口，修复十余项缺陷） |
| v3.0.1 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.0.1/REM-GUI.exe) | 23.99 MB | 单文件免安装，引擎与 FFmpeg 已内置（修复进度读数误判、失败误判成功、完成提醒增强） |
| v3.0.0 | [REM-GUI.exe](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.0.0/REM-GUI.exe) | 23.98 MB | 单文件免安装，引擎与 FFmpeg 已内置 |

- 直链（复制到下载工具即可）：`https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.2/REM-GUI.exe`
- 全部版本与更新记录见 [Releases](https://github.com/binglanziyu/REm3u8-GUI/releases)。国内访问慢可走 [ghproxy 镜像](https://ghproxy.net/https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.2/REM-GUI.exe)。
- 免安装、免 .NET SDK、免额外附件：双击即用，配置与日志写在程序目录。仅支持 Windows 10 / 11，需要 .NET Framework 4.8（系统自带）。

## 快速开始

```text
1. 双击 REM-GUI.exe
2. 粘贴视频页面链接，或把 m3u8 / mpd 文件拖进窗口
3. 选保存目录（默认就是系统「下载」文件夹），点「开始下载」
```

需要解密的资源，打开「高级设置」→ 解密区填 KEY 与 IV。加密方式固定为 AES-128，不用选引擎、不用额外程序。

首次启动时程序会把内嵌的 N_m3u8DL-RE 与 FFmpeg 释放到 `REM-GUI.exe` 所在目录（该目录不可写时退到 `%LOCALAPPDATA%\REM-GUI\tools`；`data\tools\` 是首选位置），所以首次启动会比之后慢一点。

## 杀软误报说明

程序是自编译、未做代码签名的 WinForms exe，360 / 火绒 / Windows Defender 对这类小众工具常按启发式直接判为可疑，属于误报。碰到时：

- 先校验文件：v3.2.2 的 SHA256 是 `86970429F8BB718EF4B7A579BDC5C8E006650B97AA58F1832DEABCC75936EFF2`，每个 Release 说明里都附了对应哈希，对不上就别用。
- 确认无误后在杀软里加白名单即可正常使用。程序不向任何第三方上传数据，网络请求只发往你粘贴的媒体地址和 GitHub（仅用于查更新）。
- 信不过成品可以不下载 exe：源码、构建脚本、测试脚本全在仓库里，跑一遍 `build_csharp.ps1` 能复现出同一个程序。

## 环境要求

| 项 | 要求 |
|:--|:--|
| 系统 | Windows 10 / 11（x64） |
| 运行时 | .NET Framework 4.8（系统自带） |
| 其他 | 无 |

## 从源码构建

只用 Windows 自带的 csc，不需要 .NET SDK，也不需要 Visual Studio。仓库不收录这两个二进制，构建前先把它们放进 `dist\` 顶层（脚本只看顶层，不递归，缺文件直接报错退出）：

| 文件 | 版本 | 来源 |
|:--|:--|:--|
| `N_m3u8DL-RE.exe` | 0.6.0 | [N_m3u8DL-RE Releases](https://github.com/nilaoda/N_m3u8DL-RE/releases) |
| `ffmpeg.exe` | N-94813-g85386c36e3 | 需与发布版本内嵌的一致，见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) |

```powershell
# 仅语法语义检查，不产出 exe
powershell -ExecutionPolicy Bypass -File .\REM-GUI-src\build_csharp.ps1 -CheckOnly

# 单元测试（214 条纯逻辑断言）
powershell -ExecutionPolicy Bypass -File .\REM-GUI-src\build_csharp.ps1 -Test

# 正式构建，产物为 dist\REM-GUI.exe
powershell -ExecutionPolicy Bypass -File .\REM-GUI-src\build_csharp.ps1
```

构建脚本会做三件事：检查版本号在 `AssemblyInfo` / `app.manifest` / `update.json` / 内置默认清单四处是否一致；把引擎、FFmpeg、`update.json`、图标作为资源编进 exe；产物自检（内嵌资源是否齐全、清单是否含 `engine` 与 `self` 段）。

补充验证脚本（需先完成正式构建）：

```powershell
# 冒烟：启动、窗口可见耗时、内存与空闲 CPU、截图、退出后目录是否残留
powershell -ExecutionPolicy Bypass -File .\REM-GUI-src\tools\smoke_test.ps1

# 端到端：真实拉一个测试流，校验进度读数与产物
powershell -ExecutionPolicy Bypass -File .\REM-GUI-src\tools\e2e_test.ps1
```

> 只想用成品不必构建，直接取 [REM-GUI.exe v3.2.2](https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.2/REM-GUI.exe)；需要改代码或自行验证构建链路时，再按上面的步骤来。

## 目录结构

```text
REm3u8-GUI/
├─ dist/                        # 构建输出与二进制放置处（exe 不入库）
├─ REM-GUI-src/
│  ├─ csharp/
│  │  ├─ Core/                  # JSON、文本、掩码、提示条（零依赖纯函数）
│  │  ├─ Engine/                # 参数拼装、进程与输出管道
│  │  ├─ Services/              # 配置、路径、HTTP、预检、补片、引擎与更新
│  │  ├─ UI/                    # 窗体与自绘控件
│  │  └─ Interop/               # Win32 调用
│  ├─ tests/CoreTests.cs        # 单元测试
│  ├─ tools/                    # 冒烟与端到端脚本
│  ├─ build_csharp.ps1          # 构建脚本
│  ├─ update.json               # 版本清单模板（构建时内嵌）
│  └─ 使用说明.txt
├─ THIRD_PARTY_NOTICES.md
├─ LICENSE
└─ README.md
```

## 数据与日志

| 位置 | 内容 |
|:--|:--|
| `REM-GUI.exe` 所在目录 | 释放出的引擎与 FFmpeg |
| `data\`（exe 同目录） | `config.json`（DPAPI 加密的配置，首次改动设置时生成）、`jobs.json`（任务清单）、`engine\`（下载的引擎版本）、`tools\`（引擎与 FFmpeg 的首选位置）、`drop.txt`（单实例转交的链接） |
| `logs\`（exe 同目录） | `re_*.log`（任务日志）、`diag.log`（诊断日志） |
| 保存目录（默认系统「下载」文件夹） | 成品文件、任务进行中的 `.resume.json`、以及下载期间的 `.parts\` 分片目录 |

日志、配置与任务清单不散落在系统其他位置：程序搬到哪，数据就跟到哪。程序目录不可写时，数据目录才退回 `%LOCALAPPDATA%\REM-GUI`。

程序不会自动创建保存目录：路径不存在时直接报错让你改，不会在磁盘上替你补一个空文件夹。

## 实现约束

工程刻意保持小而清晰，以下约束在构建与评审中强制执行：

- **单向依赖** `UI → Services → Engine → Core`，Engine 层不引用任何 UI 类型
- **不引入 C# 6+ 语法**：不使用 `?.`、`$""`、`nameof`、`out var`，以适配系统自带的 in-box 编译器
- **失败必须可见**：工具缺失、目录不可写、参数非法一律前置报错，禁止静默降级
- **密钥不落明文**：配置经 DPAPI 加密，命令预览、界面与日志统一掩码
- **不静默吞异常**：确需忽略的异常统一走 `Note.Swallow(位置, ex)` 记录出处，而不是空 `catch`

## 依赖与许可

| 组件 | 版本 | 许可 | 角色 |
|:--|:--|:--|:--|
| [N_m3u8DL-RE](https://github.com/nilaoda/N_m3u8DL-RE) | 0.6.0 | MIT | 下载引擎 |
| [FFmpeg](https://ffmpeg.org/) | N-94813 | LGPL v3 | 合并与混流（构建未启用 GPL 组件） |
| .NET Framework | 4.8 | Microsoft | 运行时，随系统提供 |

本项目通过独立进程调用上述工具，不链接其库，自身代码采用 MIT 许可。各组件的许可全文与合规说明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 使用边界

> **本项目不提供任何 DRM 绕过能力。**
> 仅支持 HLS AES-128 手动密钥，不含 CENC / Widevine / PlayReady 等受保护方案。
> 请仅下载你拥有合法权限的内容，并遵守所在地区法律法规与网站服务条款。

## 免责声明

本软件按「原样」提供，不附带任何明示或暗示的保证。作者不对因使用本软件产生的任何直接或间接损失承担责任。任何非法或侵权使用行为均与作者无关，使用者需自行承担全部法律责任。

## 许可证

[MIT License](LICENSE) © 2026 binglanziyu

<div align="center">

如果这个工具替你省下了翻文档的时间，点个 Star 就够了。

</div>
