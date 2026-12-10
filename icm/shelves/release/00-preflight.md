---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e4a20cd8f44a11f1b0d9525400dc9a98
    ReservedCode1: 8GoAPqgbgyeKt9z4pAD3l+3OY8NgWWa08rSRU6OvwgxGNQpuzhsDdBEZPCVaDeDeMUVkYRcTPY/mQkVwiYOZCEskO1k4hPH47VU1LAYcpMkQo7pDIocBConAmG9DpvhS4goQjSu1vB9Uyq2WMpmcbublTiderLmWo3gk41NhmIBbO3MEfZ//t0S1ixo=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e4a20cd8f44a11f1b0d9525400dc9a98
    ReservedCode2: 8GoAPqgbgyeKt9z4pAD3l+3OY8NgWWa08rSRU6OvwgxGNQpuzhsDdBEZPCVaDeDeMUVkYRcTPY/mQkVwiYOZCEskO1k4hPH47VU1LAYcpMkQo7pDIocBConAmG9DpvhS4goQjSu1vB9Uyq2WMpmcbublTiderLmWo3gk41NhmIBbO3MEfZ//t0S1ixo=
---

# 00 前置（preflight）

> 上一站：`AGENTS.md` ｜ 下一站：`01-version.md`
> 目标：在动手改任何文件之前，确认"这批改动该不该进本版、版本真源在哪、工具在不在、进程占没占"。
> 不做什么：不改任何文件。本步全部是只读判定。

## 动作

工作目录：

```powershell
cd 'F:\1gui\REM-GUI'
```

```powershell
# 基线
git rev-parse --abbrev-ref HEAD
git log -1 --format='%h %ci %s'
git status --porcelain

# 版本真源
Select-String -Path 'REM-GUI-src\csharp\Program.cs' -Pattern 'public const string Version'

# 交付工具（只认 dist\ 顶层，脚本不递归）
Get-Item 'dist\N_m3u8DL-RE.exe','dist\ffmpeg.exe' | Select-Object Name,Length

# 进程
Get-Process REM-GUI -ErrorAction SilentlyContinue
```

## 检查点

### C-01 工作区干净度已确认

- **判定**：`git status --porcelain`
- **期望**：输出为空；或非空但每一条改动都能对应到本次要发的改动点。
- **失败动作**：`BLOCKED` — 工作区有说不清来源的改动时，先问清这批改动是否进本版，不许默认打包。
- **证据位**：`icm\artifacts\release\evidence\00\C-01-git-status.txt`

### C-02 版本真源唯一

- **判定**：`Select-String -Path 'REM-GUI-src\csharp\Program.cs' -Pattern 'public const string Version'`
- **期望**：命中**恰好 1 行**（当前为第 19 行的 `Version = "3.2.0"`）。
- **失败动作**：`BLOCKED` — 命中 0 行说明真源被挪走；命中多行说明有人另立真源，先统一再动手。
- **证据位**：`icm\artifacts\release\evidence\00\C-02-version-source.txt`

### C-03 交付工具就位

- **判定**：`dist\N_m3u8DL-RE.exe` 与 `dist\ffmpeg.exe` 同时存在，且各自 > 10 MB。
- **期望**：两份都在 `dist\` **顶层**（约 12.7 MB / 10.9 MB）。缺件构建脚本会直接 `throw`。
- **失败动作**：`BLOCKED` — 不许为了跑通去注释构建脚本里的缺件校验；也不许从 `%LOCALAPPDATA%\REM-GUI\engine\<版本>\` 或 `tools\` 里捡副本凑数（会把错版本嵌进 exe）。
- **证据位**：`icm\artifacts\release\evidence\00\C-03-dist-tools.txt`

### C-04 无残留进程

- **判定**：`Get-Process REM-GUI -ErrorAction SilentlyContinue`
- **期望**：无输出（0 个进程）。顺带清 `%TEMP%\rem_gui_e2e_out` 旧产物，避免拿旧文件下结论。
- **失败动作**：先 `Get-Process REM-GUI | Stop-Process -Force; Start-Sleep -Milliseconds 500` 后复查；仍占用则 `BLOCKED`（有别的实例锁着 `dist\`）。
- **证据位**：`icm\artifacts\release\evidence\00\C-04-process.txt`

## 完成判据

- [ ] C-01 … C-04 全部 PASS，或带 `WARN` 登记后可解释
- [ ] 未出现任何 `BLOCKED`
*（内容由AI生成，仅供参考）*
