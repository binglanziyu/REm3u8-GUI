---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e6b32a72f44a11f1b0d9525400dc9a98
    ReservedCode1: /CwzySYme2FLJYCED6aAlNY9prCkQ3YV3HiMuWgkj0Pheb/Dwe81qBxQcpUEaJSbnvw6i04bo7BiJEPKywtEzkWqgsew6fK4w/xXQV1gtY/DHbt4GvNiEDn5M5C0rLRywkCJ9DiCBq5191WPu8jw7CKkbQ/wh19qe/r2BjyCdpFBVM+EPbVMx4wZT1g=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e6b32a72f44a11f1b0d9525400dc9a98
    ReservedCode2: /CwzySYme2FLJYCED6aAlNY9prCkQ3YV3HiMuWgkj0Pheb/Dwe81qBxQcpUEaJSbnvw6i04bo7BiJEPKywtEzkWqgsew6fK4w/xXQV1gtY/DHbt4GvNiEDn5M5C0rLRywkCJ9DiCBq5191WPu8jw7CKkbQ/wh19qe/r2BjyCdpFBVM+EPbVMx4wZT1g=
---

# 02 构建（build）

> 上一站：`01-version.md` ｜ 下一站：`03-gate.md`
> 目标：产出 `dist\REM-GUI.exe`，且四个内嵌资源一个不少。
> 不做什么：不跑门禁（那是 03）、不发版（那是 05）。构建脚本自带产物自检，失败会 `throw`，不要绕过。

## 动作

```powershell
cd 'F:\1gui\REM-GUI'
Get-Process REM-GUI -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
powershell -ExecutionPolicy Bypass -File REM-GUI-src\build_csharp.ps1
```

脚本会打印：版本同步结果 → 源码数量 → 引用列表 → 内嵌体积 → 编译耗时 → 产物自检结论，最后一行 `== 完成 ==`。

## 检查点

### C-08 构建退出码与完成标记

- **判定**：`$LASTEXITCODE` + stdout 是否出现 `== 完成 ==`。
- **期望**：退出码 `0` 且打印到 `== 完成 ==`。
- **失败动作**：`BLOCKED` — 报错优先怀疑：① `dist\REM-GUI.exe` 被占用（回 C-04）；② 用了 C# 6+ 语法（`?.` / `$""` / `nameof` / `out var`，in-box `csc` 只到 C# 5）。
- **证据位**：`icm\artifacts\release\evidence\02\C-08-build.txt`（存 stdout 尾巴 20 行）

### C-09 产物体积符合内嵌预期

- **判定**：`(Get-Item 'dist\REM-GUI.exe').Length`
- **期望**：≈ 24 MB（两工具之和 ≈ 23.6 MB + 自身代码）。基线参考：24.27 MB / 25,445,888 B。
- **失败动作**：`BLOCKED` — 掉到 12 MB 以下基本等于没内嵌成功，回查 C-10。
- **证据位**：`icm\artifacts\release\evidence\02\C-09-size.txt`

### C-10 四个内嵌资源齐全

- **判定**：构建脚本的反射枚举自检结果（脚本自带，失败即 `throw`），人工再核一遍资源名。
- **期望**：`N_m3u8DL-RE.exe` / `ffmpeg.exe` / `update.json` / `sponsor_wechat.png` 全部在列（另有 `app.ico`）。
- **失败动作**：`BLOCKED` — 缺一个就说明用户拿到的 exe 会悄悄失去自愈或更新检查能力，不许发版。
- **证据位**：`icm\artifacts\release\evidence\02\C-10-embedded.txt`

### C-11 内嵌清单双段可读

- **判定**：内嵌 `update.json` 同时含 `"engine"` 与 `"self"` 段。
- **期望**：两段都在，`version` 与真源一致。
- **失败动作**：`BLOCKED` — 缺段意味着要么引擎更新、要么自身更新链路断了一条。
- **证据位**：`icm\artifacts\release\evidence\02\C-11-manifest.txt`

### C-12 `dist\update.json` 残留已清

- **判定**：`Test-Path 'dist\update.json'`
- **期望**：`False`。运行时读取顺序是 外部 `update.json` → 内嵌资源 → `DefaultJson`，残留文件会**覆盖**内嵌清单。
- **失败动作**：`WARN` 记录后必须删掉该文件，再重跑 C-11 复核。构建脚本对此只发 Warning、不阻断，所以这条必须人工判。
- **证据位**：`icm\artifacts\release\evidence\02\C-12-residual.txt`

## 完成判据

- [ ] C-08 … C-11 PASS
- [ ] C-12 判定为 `False`（无残留）
*（内容由AI生成，仅供参考）*
