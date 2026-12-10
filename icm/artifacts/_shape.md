---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_ec09aed9f44a11f18ec4525400ffa3eb
    ReservedCode1: L/kByXZ+aEOvO59a897wwz1SkzAG2thWdkRaM6gFLWchGkjEA48LQ2XWhObmHitOZW75BQFjePNWx6fj7F+oyWK2/JWprJc0JT4MDJXIdBTQAzo22Se9xbjdligpuxUE7sj/4CCZzkowShIs+iAHESQdB30pIJzZTJrUXRMOTHKY1ZCLiPP1pYMpC0E=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_ec09aed9f44a11f18ec4525400ffa3eb
    ReservedCode2: L/kByXZ+aEOvO59a897wwz1SkzAG2thWdkRaM6gFLWchGkjEA48LQ2XWhObmHitOZW75BQFjePNWx6fj7F+oyWK2/JWprJc0JT4MDJXIdBTQAzo22Se9xbjdligpuxUE7sj/4CCZzkowShIs+iAHESQdB30pIJzZTJrUXRMOTHKY1ZCLiPP1pYMpC0E=
---

# 产物位规则（同形状占位）

> 定位：**`icm\artifacts\` 里没有一个真产物**。这里只放"位"——与真实产物**同路径形状、同文件名**的空占位，用来回答两件事：这一步该产出什么、产出了没有。
> 真实产物永远在 `dist\`（交付）与 `%TEMP%\rem_gui_e2e_out`（e2e 临时件）。占位文件 0 字节 = 未填充，不是空产物。

## 1. 交付位（与 `dist\` 同形状）

```
icm\artifacts\release\dist\
  REM-GUI.exe          0 B 占位
  N_m3u8DL-RE.exe      0 B 占位
  ffmpeg.exe           0 B 占位
```

| 规则 | 说明 |
| --- | --- |
| 形状对齐对象 | 真实 `F:\1gui\REM-GUI\dist\` 顶层的三个 exe（`logs\` 与 `.gitkeep` 不建位） |
| 校验方式 | `walkthrough.ps1` 比对"位文件名集合"与"真实 dist 的 exe 文件名集合"，不一致即骨架坏 |
| 填充方式 | **不往这里拷二进制**。只把 C-09 / C-10 / C-11 的**摘录数字**写进对应 evidence 文件 |
| 为什么只建 3 个 | 交付面就是这三个文件；`update.json` 已内嵌、不随包下发（见 C-24） |

## 2. 证据位（每步一目录）

```
icm\artifacts\release\evidence\
  00\  01\  02\  03\  04\  05\
```

文件名固定为 `C-xx-<短名>.txt`，全表见 `..\shelves\release\_checkpoints.md` 的证据位列。

| 规则 | 说明 |
| --- | --- |
| 内容格式 | 三行：`cmd:` 一行命令、`out:` 一行关键输出、`verdict:` PASS / WARN / N/A / FAIL |
| 长度上限 | 单文件 ≤ 40 行。要贴整段日志就贴尾部 20 行 |
| 空文件 | 视为"没跑过"，`WARN` 也不例外（见 `_checkpoints.md` 使用约定） |
| 红线 | 证据里不许出现"应该没问题""大概通过"之类无输出的结论 |

## 3. 与落盘纪律的关系

- 本目录属**中间产物**性质：参与版本管理只为"位"与"证据留痕"，不参与构建（`icm\` 不在 `REM-GUI-src\csharp\` 编译范围内）。
- 禁止把 `icm\artifacts\` 当发布源：Release 只挂 `dist\REM-GUI.exe`（C-24）。
- 禁止在这里放 `update.json` 副本：运行时外部清单会覆盖内嵌清单（C-12 同一条坑）。
*（内容由AI生成，仅供参考）*
