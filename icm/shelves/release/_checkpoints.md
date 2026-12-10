---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_eaf488c1f44a11f18ec4525400ffa3eb
    ReservedCode1: JqR8Jngu3YdZARELs+W/uGynKjk1Bv7dUOHjkJWjo1RliLz90/9VIymy2UTr00dyLCNlr/DX+YrcHFkMOL9iIuRQS7NjididI7SvmIKxJNmNZYtqPmAk6n5fNUeAKOZB3d2UO9rMAbauwyapv5nx+yiPT9id9YuDZ2OpMg8vFXh+abfhMhG+b0ynW9c=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_eaf488c1f44a11f18ec4525400ffa3eb
    ReservedCode2: JqR8Jngu3YdZARELs+W/uGynKjk1Bv7dUOHjkJWjo1RliLz90/9VIymy2UTr00dyLCNlr/DX+YrcHFkMOL9iIuRQS7NjididI7SvmIKxJNmNZYtqPmAk6n5fNUeAKOZB3d2UO9rMAbauwyapv5nx+yiPT9id9YuDZ2OpMg8vFXh+abfhMhG+b0ynW9c=
---

# 检查点全量登记表（release 流水线）

> 本表是**唯一编号真源**。shelf 文件里出现的每个 `C-xx` 必须在这里有一行，反之亦然（`icm\tools\walkthrough.ps1` 双向校验）。
> 档位：`BLOCKED` = 未过不许下一步；`WARN` = 记录后可继续，但结论里必须写明；`COND` = 条件触发，不触发记 `N/A`。

| ID | 步骤 | 检查点 | 档位 | 判定口径（一句话） | 证据位（`icm\artifacts\release\evidence\`） |
| --- | --- | --- | --- | --- | --- |
| C-01 | 00-preflight | 工作区干净度已确认 | BLOCKED | `git status --porcelain` 为空或每条改动可追溯到本版改动点 | `00\C-01-git-status.txt` |
| C-02 | 00-preflight | 版本真源唯一 | BLOCKED | `Program.cs` 中 `public const string Version` 恰好命中 1 行 | `00\C-02-version-source.txt` |
| C-03 | 00-preflight | 交付工具就位 | BLOCKED | `dist\` 顶层存在 `N_m3u8DL-RE.exe` 与 `ffmpeg.exe`，各 > 10 MB | `00\C-03-dist-tools.txt` |
| C-04 | 00-preflight | 无残留进程 | BLOCKED | 无 `REM-GUI` 进程，且 `%TEMP%\rem_gui_e2e_out` 旧产物已清 | `00\C-04-process.txt` |
| C-05 | 01-version | 版本串格式合规 | BLOCKED | `Program.Version` 匹配 `^\d+(\.\d+){1,3}$` | `01\C-05-version-format.txt` |
| C-06 | 01-version | 四处派生版本号同步 | BLOCKED | AssemblyInfo / app.manifest / update.json / UpdateChecker 四处 = 真源四段式 | `01\C-06-version-sync.txt` |
| C-07 | 01-version | 变更说明三处就位 | WARN | `update.json` notes、`CHANGELOG.md` 顶条、`README.md` 版本表顶行均就位 | `01\C-07-notes.txt` |
| C-08 | 02-build | 构建退出码与完成标记 | BLOCKED | 退出码 0 且打印 `== 完成 ==` | `02\C-08-build.txt` |
| C-09 | 02-build | 产物体积符合内嵌预期 | BLOCKED | `dist\REM-GUI.exe` ≈ 24 MB，低于 12 MB 视为未内嵌 | `02\C-09-size.txt` |
| C-10 | 02-build | 四个内嵌资源齐全 | BLOCKED | 反射枚举含 `N_m3u8DL-RE.exe` / `ffmpeg.exe` / `update.json` / `sponsor_wechat.png` | `02\C-10-embedded.txt` |
| C-11 | 02-build | 内嵌清单双段可读 | BLOCKED | 内嵌 `update.json` 同时含 `"engine"` 与 `"self"` | `02\C-11-manifest.txt` |
| C-12 | 02-build | `dist\update.json` 残留已清 | WARN | `Test-Path 'dist\update.json'` 为 `False`（残留会覆盖内嵌清单） | `02\C-12-residual.txt` |
| C-13 | 03-gate | 语法检查通过且无残留 | BLOCKED | `-CheckOnly` 退出码 0，且源码目录无新增 `*.dll` | `03\C-13-checkonly.txt` |
| C-14 | 03-gate | 单测全过 | BLOCKED | `-Test` 退出码 0，`fail=0`（基线 pass=361） | `03\C-14-test.txt` |
| C-15 | 03-gate | 无痕 catch 门禁 | WARN | `scan_catch.ps1` 退出码 0；为 1 时必须登记无痕处数（基线 14） | `03\C-15-scan-catch.txt` |
| C-16 | 03-gate | 端到端跑通 | BLOCKED | stdout 同时出现 `done=True` 与 `logRendered=True` | `03\C-16-e2e.txt` |
| C-17 | 03-gate | 冷启动冒烟达标 | BLOCKED | 窗口可见 < 8000 ms、`exe目录_前/后` 一致、DPI 感知=2 | `03\C-17-smoke.txt` |
| C-18 | 03-gate | 配置字段无死字段 | COND | `-CheckRefs` 无引用数 0（仅改了 AppConfig 字段时触发） | `03\C-18-checkrefs.txt` |
| C-19 | 04-accept | 版本四处一致 | BLOCKED | exe 属性 / update.json / README 版本表 / CHANGELOG 顶条 同版本 | `04\C-19-version-matrix.txt` |
| C-20 | 04-accept | 启动无新增报错 | BLOCKED | `dist\logs\diag.log` 本次新增段无 ERROR / FATAL | `04\C-20-diag-tail.txt` |
| C-21 | 04-accept | 实测值与基线对照 | WARN | 体积 / 耗时 / 单测数 / 窗口耗时与基线同量级，偏差已写明 | `04\C-21-baseline-diff.txt` |
| C-22 | 05-ship | README 版本表与直链同步 | BLOCKED | 版本表顶行与"直链"一节版本号 = 本版，体积与实际一致 | `05\C-22-readme.txt` |
| C-23 | 05-ship | 提交与 tag 已推送 | BLOCKED | HEAD 为 `release: vX.Y.Z`，tag 指向 HEAD，已推 `origin/main` | `05\C-23-git.txt` |
| C-24 | 05-ship | Release 只挂单资产 | BLOCKED | 附件仅 `REM-GUI.exe` 一个文件 | `05\C-24-release-assets.txt` |
| C-25 | 05-ship | Release 说明与 CHANGELOG 同源 | WARN | 正文抄 CHANGELOG 对应条目，含 C-15 未清零登记 | `05\C-25-release-notes.txt` |

## 统计（按表内档位列逐行计数）

- 合计 25 条：`BLOCKED` 19 条（C-01~06、C-08~11、C-13、C-14、C-16、C-17、C-19、C-20、C-22~24）、`WARN` 5 条（C-07、C-12、C-15、C-21、C-25）、`COND` 1 条（C-18）。19 + 5 + 1 = 25。
- walkthrough 校验"编号集合双向一致 + **台账步骤列归属**（05d）+ 档位取值合法（04b）+ **去重前重复检测**（06a/06b）+ 按行序不跳号不倒序（06c）"，不校验文案。

## 使用约定

- 每条证据文件内容只需"命令 + 关键 stdout + 判定结论"三行，不要贴整篇输出。
- 证据文件为空 = 该检查点没跑。`WARN` 也必须有证据，否则视同 `BLOCKED`。
- 编号不许跳号、不许复用；新增检查点追加到表末（C-26 起），并在对应 shelf 落三段式说明。
*（内容由AI生成，仅供参考）*
