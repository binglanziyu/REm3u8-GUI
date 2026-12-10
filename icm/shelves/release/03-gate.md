---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e7b3722cf44a11f1b0d9525400dc9a98
    ReservedCode1: yq2gyWi7rZlDVezQaV94OCYbGievcSbqJsMtNatR/228+xEBbLMgtVyxdZEfU/Egalan2L6eJX3DuOvhJSDJVtiXUyRerPvtWaypwfwSbqoIXpP+QncLMDLdD4IERg/dC+ERD0lPFuNKaWO3DEs41kLRHpaD8Dy2MkARdZqwq7iH2WJPf8m+EPjqXR4=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e7b3722cf44a11f1b0d9525400dc9a98
    ReservedCode2: yq2gyWi7rZlDVezQaV94OCYbGievcSbqJsMtNatR/228+xEBbLMgtVyxdZEfU/Egalan2L6eJX3DuOvhJSDJVtiXUyRerPvtWaypwfwSbqoIXpP+QncLMDLdD4IERg/dC+ERD0lPFuNKaWO3DEs41kLRHpaD8Dy2MkARdZqwq7iH2WJPf8m+EPjqXR4=
---

# 03 门禁（gate）

> 上一站：`02-build.md` ｜ 下一站：`04-accept.md`
> 目标：五道门禁逐个跑、逐个留证。**退出码是判据，不是"看着没报错"**。
> 不做什么：不在本步修代码。门禁红就回上层修，修完从 `02-build.md` 重来（e2e 打的是 dist 产物，改完必须重新构建）。

## 动作（工作目录 `F:\1gui\REM-GUI`）

```powershell
# 1) 语法/语义检查（/target:library，产物落临时目录，不污染源码目录）
powershell -ExecutionPolicy Bypass -File REM-GUI-src\build_csharp.ps1 -CheckOnly

# 2) 单测（编译 tests\CoreTests.cs，/main:Rem.Tests.Entry，退出码非 0 即失败）
powershell -ExecutionPolicy Bypass -File REM-GUI-src\build_csharp.ps1 -Test

# 3) 无痕 catch 门禁
powershell -ExecutionPolicy Bypass -File REM-GUI-src\tools\scan_catch.ps1

# 4) 端到端下载（须联网，默认公开测试流，产物落 %TEMP%\rem_gui_e2e_out）
powershell -ExecutionPolicy Bypass -File REM-GUI-src\tools\e2e_test.ps1

# 5) 冷启动冒烟
powershell -ExecutionPolicy Bypass -File REM-GUI-src\tools\smoke_test.ps1

# 6) 仅当本版改了 AppConfig 字段时
powershell -ExecutionPolicy Bypass -File REM-GUI-src\build_csharp.ps1 -CheckRefs
```

实测耗时：完整构建 0.6 s，e2e 整轮 1~2 分钟。e2e 断网必然失败——那不是程序坏了。

## 检查点

### C-13 语法检查通过且无残留

- **判定**：`-CheckOnly` 退出码；以及 `REM-GUI-src\csharp\` 下无新增 `*.dll`。
- **期望**：退出码 `0`；`Get-ChildItem 'REM-GUI-src\csharp' -Filter *.dll` 为空（脚本强制写临时目录并 `finally` 清理）。
- **失败动作**：`BLOCKED` — 出现残留 dll 说明清理分支被改回默认 `/out`，先修脚本再继续。
- **证据位**：`icm\artifacts\release\evidence\03\C-13-checkonly.txt`

### C-14 单测全过

- **判定**：`-Test` 退出码 + stdout 的 `pass=` / `fail=`。
- **期望**：退出码 `0`，`fail=0`（基线 pass=361，ALL PASS）。
- **失败动作**：`BLOCKED` — 单测数骤降也要查（可能测试入口没被编进来）。
- **证据位**：`icm\artifacts\release\evidence\03\C-14-test.txt`

### C-15 无痕 catch 门禁（可红，但必须登记）

- **判定**：`scan_catch.ps1` 退出码 + stdout 的 catch / 扫描块 / 无痕 三个计数。
- **期望**：退出码 `0`。当前主干实测：catch 233、独立扫描块 220、无痕 14 → **退出码 1**。
- **失败动作**：`WARN`（有条件放行）— 退出码 1 时：要么本轮给这 14 处补留痕（`Note.Swallow` / `Diag(` / `throw` 之一），要么在发版说明里**显式写"无痕 catch 未清零：14 处"**。**严禁**在红门禁下宣布"发版完成"。
- **证据位**：`icm\artifacts\release\evidence\03\C-15-scan-catch.txt`

### C-16 端到端跑通（不能只看退出码）

- **判定**：脚本 stdout 的 `done=` 与 `logRendered=`；脚本内部用 `throw` 卡两道前置（主窗口未出现 / 找不到输入框或日志控件）。
- **期望**：`done=True` 且 `logRendered=True`，产物落在 `%TEMP%\rem_gui_e2e_out`。
- **失败动作**：`BLOCKED`（`done=False` 时先换 `-Url` 重试一次；连续两次失败按"程序问题"处理，不许写成"网络问题"糊过去）。
- **证据位**：`icm\artifacts\release\evidence\03\C-16-e2e.txt`

### C-17 冷启动冒烟达标

- **判定**：`smoke_test.ps1` 的关键指标行。
- **期望**：`窗口可见_ms` 数百分（基线 350 ms；8 秒不出窗口判失败）、`exe目录_前/后` 完全一致、`WorkingSet` 量级正常（基线 57.5 MB）、空闲 CPU 0、DPI 感知=2。
- **失败动作**：`BLOCKED` — `exe目录_前/后` 不一致说明程序往交付目录写垃圾，先查日志路径。
- **证据位**：`icm\artifacts\release\evidence\03\C-17-smoke.txt`

### C-18 配置字段无死字段（条件触发）

- **判定**：`-CheckRefs`，AppConfig 字段总数与"无引用"数。
- **期望**：字段总数与代码一致（基线 30），无引用数 `0`。
- **失败动作**：`BLOCKED` — 出现"写入从不读取"的死字段，说明本版改了配置却没接线。未改配置字段时本检查点记 `N/A`。
- **证据位**：`icm\artifacts\release\evidence\03\C-18-checkrefs.txt`

## 完成判据

- [ ] C-13 / C-14 / C-16 / C-17 PASS
- [ ] C-15 为 PASS，或已把无痕数量写进发版说明草稿
- [ ] C-18 PASS 或 `N/A`
*（内容由AI生成，仅供参考）*
