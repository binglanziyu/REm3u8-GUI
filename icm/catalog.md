---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e39e645ff44a11f1b0d9525400dc9a98
    ReservedCode1: PlL7sS0fXgt+9J30GUitP6sRj4Tr0kl+dBEXNrWVyQ3/8p/P9FEDAjtoLBinoRBrpEo9n0PUNmlOpKGQi/C5oE+zYgkWWYC8LvfaUEaZw1TFAia7pbvMzFbHCshruzLHJF9dBr3fMUn6uJsXr5we68ijcjbBOSSgvN8hLxTJ2tpy8aqndgvNsEWK17Y=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e39e645ff44a11f1b0d9525400dc9a98
    ReservedCode2: PlL7sS0fXgt+9J30GUitP6sRj4Tr0kl+dBEXNrWVyQ3/8p/P9FEDAjtoLBinoRBrpEo9n0PUNmlOpKGQi/C5oE+zYgkWWYC8LvfaUEaZw1TFAia7pbvMzFbHCshruzLHJF9dBr3fMUn6uJsXr5we68ijcjbBOSSgvN8hLxTJ2tpy8aqndgvNsEWK17Y=
---

# catalog — REM-GUI 发版工作区索引

> 定位：**只有索引，没有结论**。想改代码看 codemap / 源码；想跑一次发版，从 `..\AGENTS.md` 进来后落到本文件选 shelf。
> 纪律：这里出现的每个路径、每条检查点编号，都必须能被 `icm\tools\walkthrough.ps1` 走通（走不通 = 索引坏了，不是脚本坏了）。

## 1. shelf 清单

| shelf | 文件 | 检查点 | 一步做完的标志 |
| --- | --- | --- | --- |
| 00 前置 | [00-preflight.md](<F:\1gui\REM-GUI\icm\shelves\release\00-preflight.md>) | C-01 / C-02 / C-03 / C-04 | 工作区、版本真源、交付工具、进程四项已确认 |
| 01 版本与变更说明 | [01-version.md](<F:\1gui\REM-GUI\icm\shelves\release\01-version.md>) | C-05 / C-06 / C-07 | 版本号单点改完，三处变更说明就位 |
| 02 构建 | [02-build.md](<F:\1gui\REM-GUI\icm\shelves\release\02-build.md>) | C-08 … C-12 | `dist\REM-GUI.exe` 产出且内嵌自检全绿 |
| 03 门禁 | [03-gate.md](<F:\1gui\REM-GUI\icm\shelves\release\03-gate.md>) | C-13 … C-18 | 五道门禁退出码与判定口径全部留证 |
| 04 验收 | [04-accept.md](<F:\1gui\REM-GUI\icm\shelves\release\04-accept.md>) | C-19 / C-20 / C-21 | 版本四处一致、启动无新增报错、实测对得上基线 |
| 05 发版 | [05-ship.md](<F:\1gui\REM-GUI\icm\shelves\release\05-ship.md>) | C-22 … C-25 | tag 已推、Release 只挂单资产、说明抄 CHANGELOG |

检查点全量表：[_checkpoints.md](<F:\1gui\REM-GUI\icm\shelves\release\_checkpoints.md>)。

## 2. 产物位（同形状占位，不是产物）

| 位 | 路径 | 谁填 |
| --- | --- | --- |
| 交付位（与 `dist\` 同形状，0 字节占位） | `icm\artifacts\release\dist\`：`REM-GUI.exe` / `N_m3u8DL-RE.exe` / `ffmpeg.exe` | 02-build：只写 C-09/C-10/C-11 的数字摘录，不拷二进制 |
| 门禁证据位 | `icm\artifacts\release\evidence\03\` | 03-gate：每道门禁一段 stdout 尾巴 |
| 验收证据位 | `icm\artifacts\release\evidence\04\` | 04-accept：版本矩阵、diag 尾部、基线偏差 |
| 证据命名 | `evidence\<步号>\C-xx-<短名>.txt` | 文件名全量对照 `_checkpoints.md` 证据位列 |

填充规则见 [_shape.md](<F:\1gui\REM-GUI\icm\artifacts\_shape.md>)。

## 3. 真实入口（骨架只指向，不复制）

| 用途 | 真实路径 | 说明 |
| --- | --- | --- |
| 版本真源 | `REM-GUI-src\csharp\Program.cs`（第 19 行） | 唯一手改点 |
| 变更说明位 | `REM-GUI-src\update.json` | C-07 三处说明之一，构建回写，不手改 |
| 构建 / 单测 / 语法检查 / 引用校验 | `REM-GUI-src\build_csharp.ps1` | 开关：`-CheckOnly` / `-Test` / `-CheckRefs` / `-OutDir` |
| 无痕 catch 门禁 | `REM-GUI-src\tools\scan_catch.ps1` | 退出码 0 净 / 1 有债 |
| 端到端下载 | `REM-GUI-src\tools\e2e_test.ps1` | `-Exe` `-Url` `-OutDir` `-TimeoutSec` |
| 冷启动冒烟 | `REM-GUI-src\tools\smoke_test.ps1` | `-Exe` `-Shot` `-HoldMs` |
| 交付目录 | `dist\` | 唯一正式产物位 |
| 运行时日志 | `dist\logs\diag.log`、`dist\logs\re_*.log` | 验收唯一可信证据 |

## 4. 行走测试

```powershell
powershell -ExecutionPolicy Bypass -File icm\tools\walkthrough.ps1
```

走的内容（26 条断言，逐条打印 `[PASS]/[FAIL]/[SKIP]`，失败附"期望 / 实际"，并指名出问题的条目）：

| 断言 | 走什么 |
| --- | --- |
| 01a~01c | `AGENTS.md` 存在、行数 ≤ 60、路由指向本 catalog |
| 02a~02c | 本 catalog 存在；链接目标（解析后）覆盖 6 个 shelf + 检查点表；**每条超链接目标逐条 `Test-Path`**，死链接指名报错 |
| 03a~03b | 6 个 shelf 文件真实存在，每个至少 1 条 `### C-xx` 定义 |
| 04 | 每个 shelf 都出现档位词（`BLOCKED` / `WARN`） |
| 04b | 台账档位列取值只允许 `BLOCKED` / `WARN` / `COND` |
| 05a~05c | 台账存在且至少含 1 条 `C-xx` 行（有表头无数据行同样算红）；各 shelf 的检查点**定义**集合与 `_checkpoints.md` 表格行双向一致（无未登记、无孤立行） |
| 05d | 台账**步骤列**必须指向真正定义该编号的 shelf 文件；写错步骤名或张冠李戴都指名报错 |
| 06a | shelf 侧重复定义检测（去重前），精确报 `C-xx xN` |
| 06b | 台账侧重复行检测（去重前），精确报 `C-xx xN`；与 06a 共用同一检测函数 |
| 06c | 编号按**台账行序**连续递增：C-01 起不跳号、不倒序（序列比较，不是集合比较） |
| 07a~07c | 产物位存在，且 `*.exe` 文件名集合与真实 `dist\` **完全同形状** |
| 08 | 证据位 `evidence\00..05` 六个目录都在 |
| 08b | 证据位下只允许 `00..05` 这六个子目录；多出 `evidence\06\`、`evidence\tmp\` 之类一律报 stray 并指名 |
| 08c | 证据文件名须匹配 `C-xx-短名.txt`（`C-xx` 必须是已登记检查点），且单文件 ≤ 40 行；违规逐文件指名（`.gitkeep` 豁免） |
| 09a | catalog 正文反引号路径**逐条提取**（不靠预先登记的清单）：凡以顶层入口（`icm\`、`REM-GUI-src\`、`dist\`、`AGENTS.md` 等）开头者一并 `Test-Path`，幽灵路径指名报错（顶层入口引用**只按项目根解析**，不许回落到同名槽位目录，否则删掉 `dist\` 会被 `icm\artifacts\release\dist\` 掩盖）；本表里引用的反例片段（如证据位违规示例）不算引用 |
| 09b | catalog 仍引用 7 个真实入口（构建 / 三道门禁 / 版本真源 / `update.json` / `dist\`），删引用也算索引腐坏 |
| 10 | `icm\artifacts\_shape.md` 存在（位规则有文档，不靠口口相传） |

计数守恒：断言被前置失败短路时输出 `[SKIP]` 并计入 `skipped`，汇总行末尾的 `total=` 为断言总表长度；若 `passed+failed+skipped != total`，脚本直接打印 `STATS BROKEN` 并指名从未上报的断言，退出码 `1`——不允许"少报一条也算走通"。

退出码：`0` 走通；`1` 有断言失败（索引与骨架不一致）；`2` 环境错误（骨架不存在）。

**实测记录（2026-12-10，基线 `main` @ `58c91e3`；残留缺口补齐后为 26 条断言）**：

| 场景 | 结果 |
| --- | --- |
| 正常行走 | `passed=26 failed=0 skipped=0 total=26 checkpoints=25` → 退出码 `0` |
| 台账步骤列张冠李戴（C-01 写成 `03-gate`） | `[FAIL] 05d`：`C-01: step column says 03-gate.md but the definition lives in 00-preflight.md` → `1` |
| 台账步骤列写不存在的步骤（C-05 → `09-nowhere`） | `[FAIL] 05d` 指名 C-05 与不存在的步骤名 → `1` |
| catalog 正文塞幽灵路径（`ghost_gate.ps1`） | `[FAIL] 09a`：`ghost path: REM-GUI-src\tools\ghost_gate.ps1` → `1` |
| catalog 链接全部指向 `old` 子目录 | `[FAIL] 02c`：`dead link: …\release\old\00-preflight.md` → `1` |
| catalog 某链接改指另一 shelf（00 → 01） | `[FAIL] 02b` 报缺失的 `00-preflight.md` → `1` |
| 台账重复一行（C-18 出现 2 次） | `[FAIL] 06b`：`C-18 x2`；05b/05c/05d/06a/06c 仍 PASS → `1` |
| 台账整体倒序（C-25…C-01） | `[FAIL] 06c`：`row 1: expected C-01, got C-25` … → `1` |
| shelf 内 C-01 定义两次 | `[FAIL] 06a`：`C-01 x2`；06b 仍 PASS → `1` |
| 台账档位写成 `MAYBE` | `[FAIL] 04b` 指名 C-05 与非法档位 → `1` |
| 台账与 shelf 同时删 C-18（跳号） | `[FAIL] 06c`：`expected C-18, got C-19`；06a/06b 仍 PASS → `1` |
| 台账被清空（表头还在、0 条 `C-xx` 行） | `[FAIL] 05a`：`file present but holds 0 checkpoint rows`；05b/05c/05d/04b/06b/06c 全部 `[SKIP]`，`passed=19 failed=1 skipped=6` → `1` |
| 证据位多出 `evidence\06\`、`evidence\tmp\` | `[FAIL] 08b`：`stray: 06\; tmp\` → `1` |
| 证据文件名不合规（`03\note.txt`） | `[FAIL] 08c`：`evidence\03\note.txt: name must match C-xx-<short>.txt` → `1` |
| 证据文件 41 行（上限 40） | `[FAIL] 08c`：`evidence\03\C-13-build.txt: 41 lines > 40` → `1` |
| 证据文件引用未登记编号（`C-99-ghost.txt`） | `[FAIL] 08c`：`C-99 is not a registered checkpoint` → `1` |
| 合法的 `C-13-build-ok.txt`（3 行） | 08/08b/08c 全 PASS，不假红 → `0` |
| 删 `AGENTS.md` | `[FAIL] 01a` + `[FAIL] 09a`（catalog 正文引用了它）；01b/01c 转 `[SKIP]`，`passed=22 failed=2 skipped=2` → `1` |
| 删 `icm\catalog.md` | `[FAIL] 02a`；02b/02c/09a/09b 转 `[SKIP]`，`passed=21 failed=1 skipped=4` → `1` |
| 删整个 `dist\` | `[FAIL] 09a`；07c 转 `[SKIP]`，`passed=24 failed=1 skipped=1` → `1` |
| 人为吞掉 09a 的 `[SKIP]` 上报（专测统计守恒） | `passed=21 failed=1 skipped=3 total=26` 自相矛盾 → 脚本打印 `STATS BROKEN: counted 25 of 26 asserts`、`never reported : 09a`、`NOT WALKABLE`，不靠人眼核数 → `1` |

负向测试是这套骨架的**可解释性证据**：门禁红了必须能指名哪一条、期望什么、实际什么——排掉"跑了但说不清为什么红"的伪验收。回归脚本放在会话 temp 的 icm-fix 目录（20 个注入场景 + 1 个统计守恒专测，共 21 项全部 PASS；纯沙盒镜像执行，不触碰真实 `dist\`），不随骨架提交。

## 5. 与既有资产的关系

- 语义检索 / "改这个功能看哪几个文件" → 不在本工作区，用项目 codemap（如 Rill 的 `codemap.md`）与 `rg`。
- 本工作区只回答一件事：**发版这一步按什么判、判完证据落在哪**。
*（内容由AI生成，仅供参考）*
