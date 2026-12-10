---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e5b132c3f44a11f1b0d9525400dc9a98
    ReservedCode1: 8nNZzBu9L6wBkLlGwrLNZWom7ip56hCgJTNcYyvIOnSWrlJnk7dW/EWPj1tMVdXQzbe38RD28Qo/1ladPgjx2+cgl86GsK/v7LcCrnhyFb9j6qhMMx223BYZxPEFbL41NxV9HgS67cyCTtoGc8toXNuES6zpL4dJYVTuVzqCIChre5vkP5qEUNUJtyo=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e5b132c3f44a11f1b0d9525400dc9a98
    ReservedCode2: 8nNZzBu9L6wBkLlGwrLNZWom7ip56hCgJTNcYyvIOnSWrlJnk7dW/EWPj1tMVdXQzbe38RD28Qo/1ladPgjx2+cgl86GsK/v7LcCrnhyFb9j6qhMMx223BYZxPEFbL41NxV9HgS67cyCTtoGc8toXNuES6zpL4dJYVTuVzqCIChre5vkP5qEUNUJtyo=
---

# 01 版本与变更说明（version）

> 上一站：`00-preflight.md` ｜ 下一站：`02-build.md`
> 目标：把版本号改在**唯一一处**，并把"这版改了什么"写到用户看得到的三处。
> 不做什么：不手改那四处派生版本号（构建脚本会覆盖），不改代码。

## 动作

```powershell
cd 'F:\1gui\REM-GUI'
# 1) 只改这一行：public const string Version = "x.y.z";
notepad 'REM-GUI-src\csharp\Program.cs'

# 2) 一句话变更说明（会内嵌进 exe，用户看得到）
notepad 'REM-GUI-src\update.json'

# 3) CHANGELOG 顶部插入 ## [x.y.z] - YYYY-MM-DD，分类只用 ### 变更 / ### 修复 / ### 内部
notepad 'CHANGELOG.md'
```

## 检查点

### C-05 版本串格式合规

- **判定**：取 `Program.Version` 的值，套正则 `^\d+(\.\d+){1,3}$`。
- **期望**：形如 `3.2.0` / `3.2.0.1`，2~4 段纯数字。
- **失败动作**：`BLOCKED` — 不合规构建脚本直接失败，别试"先编译看看"。
- **证据位**：`icm\artifacts\release\evidence\01\C-05-version-format.txt`

### C-06 四处派生版本号将随构建同步

- **判定**（构建后复查，此处先登记口径）：

```powershell
Select-String -Path 'REM-GUI-src\csharp\AssemblyInfo.cs' -Pattern 'AssemblyVersion|AssemblyFileVersion'
Select-String -Path 'REM-GUI-src\csharp\app.manifest'  -Pattern 'version='
Select-String -Path 'REM-GUI-src\update.json'           -Pattern '"version"'
Select-String -Path 'REM-GUI-src\csharp\Services\UpdateChecker.cs' -Pattern '\\"version\\"'
```

- **期望**：四处全部等于真源的四段式（`x.y.z` → `x.y.z.0`），且 `app.manifest` 只有**第一条** `assemblyIdentity` 被改。
- **失败动作**：`BLOCKED` — 任一处与真源不一致，说明有人手改过；删掉手改、重跑构建，不许"看着差不多就过"。
- **证据位**：`icm\artifacts\release\evidence\01\C-06-version-sync.txt`

### C-07 变更说明三处就位

- **判定**：① `REM-GUI-src\update.json` 的 `notes` 非空且是一句话；② `CHANGELOG.md` 顶部有 `## [x.y.z] - YYYY-MM-DD` 且分类只用三个固定标题；③ `README.md` 版本表顶行已有本版条目。
- **期望**：三处版本号与真源一致，`notes` 能被普通用户读懂（不是内部术语堆砌）。
- **失败动作**：`WARN` 可继续构建，但**不许发 Release**（C-22 会再拦一次）。
- **证据位**：`icm\artifacts\release\evidence\01\C-07-notes.txt`

## 完成判据

- [ ] C-05、C-06 PASS；C-06 允许构建后复查
- [ ] C-07 至少 `update.json` 与 `CHANGELOG.md` 两处就位
*（内容由AI生成，仅供参考）*
