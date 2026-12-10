---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e8c700e3f44a11f18ec4525400ffa3eb
    ReservedCode1: GFaQaBmS+7YmUb1a4JzshOmH78NRaGM9JS1OdPxaZgFST3bwyqeWudRFZ35WJ0iuqqUC+xnUXZ9jvdq0bXSOovsIiizgcl3DB89qzzx2u++rCPOmJP6RGO577F0a4SqZ1qBU5Zxe8bSRCNj52rTNe93hsHnSVLHTNzMUlBn8ixBgduL4guqVGwKdLK4=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e8c700e3f44a11f18ec4525400ffa3eb
    ReservedCode2: GFaQaBmS+7YmUb1a4JzshOmH78NRaGM9JS1OdPxaZgFST3bwyqeWudRFZ35WJ0iuqqUC+xnUXZ9jvdq0bXSOovsIiizgcl3DB89qzzx2u++rCPOmJP6RGO577F0a4SqZ1qBU5Zxe8bSRCNj52rTNe93hsHnSVLHTNzMUlBn8ixBgduL4guqVGwKdLK4=
---

# 04 验收（accept）

> 上一站：`03-gate.md` ｜ 下一站：`05-ship.md`
> 目标：把"版本一致、启动干净、数字对得上基线"三件事变成可核对的证据。
> 不做什么：不许口头宣布通过。三条证据位任一为空 = 本步没做完。

## 动作

```powershell
cd 'F:\1gui\REM-GUI'

# 版本矩阵
(Get-Item 'dist\REM-GUI.exe').VersionInfo | Select-Object FileVersion,ProductVersion
Select-String -Path 'REM-GUI-src\update.json' -Pattern '"version"'
Select-String -Path 'README.md'   -Pattern 'v\d+\.\d+\.\d+' | Select-Object -First 3
Select-String -Path 'CHANGELOG.md' -Pattern '^## \[' | Select-Object -First 2

# 启动 + 诊断日志
Start-Process 'dist\REM-GUI.exe'
Start-Sleep -Seconds 5
Get-Content 'dist\logs\diag.log' -Tail 30
Get-Process REM-GUI -ErrorAction SilentlyContinue | Stop-Process -Force
```

## 检查点

### C-19 版本四处一致

- **判定**：exe 文件属性版本 / `REM-GUI-src\update.json` / `README.md` 版本表顶行 / `CHANGELOG.md` 顶条。
- **期望**：四处同为真源版本；exe 属性为四段式（`x.y.z.0`）。
- **失败动作**：`BLOCKED` — 任一不一致说明"exe 与清单不同步"，线上更新检查会永远认为有新版本。
- **证据位**：`icm\artifacts\release\evidence\04\C-19-version-matrix.txt`

### C-20 启动无新增报错

- **判定**：启动一次后，`dist\logs\diag.log` 本次新增段是否有 `ERROR` / `FATAL` / 未处理异常。
- **期望**：无新增报错级别行；窗口标题正常出现（`e2e` 已覆盖交互路径）。
- **失败动作**：`BLOCKED` — 有新增报错就回查对应模块，不许"跑起来能下就行"。
- **证据位**：`icm\artifacts\release\evidence\04\C-20-diag-tail.txt`

### C-21 实测值与基线对照

- **判定**：把本次实测（构建耗时 / 产物体积 / 单测数 / 窗口可见_ms / WorkingSet）与基线表对照。
- **期望**：同一量级。基线（2026-12-06，v3.1.3）：构建 0.6 s、exe 24.27 MB、pass=361、窗口 350 ms、WorkingSet 57.5 MB。
- **失败动作**：`WARN`（记录后继续，但结论里必须写明偏差）— 体积腰斩 / 单测数骤降 / 耗时暴增时**先怀疑环境**（`csc` 路径、`dist\` 里工具被替换），不要直接归因代码。
- **证据位**：`icm\artifacts\release\evidence\04\C-21-baseline-diff.txt`

## 完成判据

- [ ] C-19 / C-20 PASS
- [ ] C-21 已对照并记录偏差（含"无偏差"结论）
*（内容由AI生成，仅供参考）*
