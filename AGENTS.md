---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e1e72ea9f44a11f1b0d9525400dc9a98
    ReservedCode1: EpdReGYQwUfyK7j/CZL8h9jSIndioQQjpd1Y8EwY2z+QhI9rt1z817bUtGvceYiYTWNT/Lf2oocPF9H4nKGk+dpLLyUf+JrKvMng+eK4mPWSRKujyycq0+WUvQaBlT/szs2UleluxtlBEb3uO0ZwCSmLgHN/WQkSDaRhyqO5wyKpFMePEnL0dXcv/4s=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e1e72ea9f44a11f1b0d9525400dc9a98
    ReservedCode2: EpdReGYQwUfyK7j/CZL8h9jSIndioQQjpd1Y8EwY2z+QhI9rt1z817bUtGvceYiYTWNT/Lf2oocPF9H4nKGk+dpLLyUf+JrKvMng+eK4mPWSRKujyycq0+WUvQaBlT/szs2UleluxtlBEb3uO0ZwCSmLgHN/WQkSDaRhyqO5wyKpFMePEnL0dXcv/4s=
---

# AGENTS.md — REM-GUI 路由入口（ICM 最小骨架）

> 本文件是**入口**，不是手册。任何在本仓库动手的人（含 AI）先读这一页，再按第二节路由进 shelf。
> 骨架：ICM 1.0，2026-12-10 建；基线 `main` @ `58c91e3`。

## 一、三条硬约束（违反即返工）

1. **版本号只有一处真源**：`REM-GUI-src\csharp\Program.cs` 第 19 行 `Program.Version`。只改这一处；`AssemblyInfo.cs` / `app.manifest` / `update.json` / `UpdateChecker.cs` 四处由构建脚本回写，手改等于白改。
2. **先关进程再编译**：`dist\REM-GUI.exe` 被占用时 `csc` 覆写失败。编译前先 `Get-Process REM-GUI | Stop-Process -Force`。
3. **门禁红不算发版完成**：退出码驱动的门禁逐条过；红门禁（如 `scan_catch` 无痕 14 处）只能在发版说明里显式登记"未清零"，不得口头宣布通过。

## 二、路由（按任务进 shelf）

| 我要做的事 | 入口 | 检查点 |
| --- | --- | --- |
| 不知道读哪个文件 / 找索引 | `icm\catalog.md` | — |
| 打一次包、升版本、发 Release | `icm\shelves\release\00-preflight.md`（00→05 顺序） | C-01…C-25 |
| 只跑门禁、不出包 | `icm\shelves\release\03-gate.md` | C-13…C-18 |
| 核对检查点全量清单 | `icm\shelves\release\_checkpoints.md` | 25 条 |
| 校验骨架自身没漏件 | `icm\tools\walkthrough.ps1` | 退出码 0 = 通过（26 条断言，`passed+failed+skipped` 必须等于 26） |
| 产物位在哪、怎么填 | `icm\artifacts\_shape.md` | — |

## 三、流水线与检查点（一步一停）

```
00-preflight → 01-version → 02-build → 03-gate → 04-accept → 05-ship
  C-01..C-04    C-05..C-07    C-08..C-12  C-13..C-18  C-19..C-21  C-22..C-25
```

- 每条检查点三段式：**判定命令 / 期望 / 失败动作**。失败动作两档：`BLOCKED` 停下修，`WARN` 记录后可继续。
- 检查点必须把证据写进 `icm\artifacts\release\` 对应位；**没写证据 = 没跑过**。
- 上一步检查点没过，不许进下一步。

## 四、边界（本骨架不做什么）

- 不参与构建：`icm\` 在仓库根，不在 `REM-GUI-src\csharp\` 编译范围内。
- 不替代 `remgui-package` 技能：技能讲"为什么这么定"，shelf 讲"这一步按什么判"。冲突以实测为准。
- `dist\` 仍是唯一交付目录；`icm\artifacts\` 只放位与证据，不是产物。
*（内容由AI生成，仅供参考）*
