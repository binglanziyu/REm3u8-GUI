---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_e9d86f6af44a11f18ec4525400ffa3eb
    ReservedCode1: gMJM0Zc4TYyng+J/Y5FAPvtSA9GXIlz02pgynNwobdwbH9zQl3Aw6nJBfEUH7xm1dthiRaiddzr6y0UkIiq1KJerpNBu5lwJ8hMWkRaLiWCPzpwylZQYE8V8X2qg8I3TjR709GIWfeMKYE2KG+m35alOZ+HUXXdjI2lIqYQDLI2ydn/+2ICAMe98rpw=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_e9d86f6af44a11f18ec4525400ffa3eb
    ReservedCode2: gMJM0Zc4TYyng+J/Y5FAPvtSA9GXIlz02pgynNwobdwbH9zQl3Aw6nJBfEUH7xm1dthiRaiddzr6y0UkIiq1KJerpNBu5lwJ8hMWkRaLiWCPzpwylZQYE8V8X2qg8I3TjR709GIWfeMKYE2KG+m35alOZ+HUXXdjI2lIqYQDLI2ydn/+2ICAMe98rpw=
---

# 05 发版（ship）

> 上一站：`04-accept.md` ｜ 终点（无下一站）
> 目标：把已验证的 `dist\REM-GUI.exe` 变成一次可追溯的 GitHub Release。
> 不做什么：不在本步改代码、重构建。本步只允许改 `README.md` 版本表与 Git 元数据。

## 动作

```powershell
cd 'F:\1gui\REM-GUI'
notepad README.md      # 版本表顶部加一行 + 同步"直链"一节的版本号
git add -A
git commit -m "release: vX.Y.Z"
git tag vX.Y.Z
git push origin main --tags
```

## 检查点

### C-22 README 版本表与直链同步

- **判定**：`README.md` 版本表顶行 = `| vX.Y.Z | [REM-GUI.exe](...releases/download/vX.Y.Z/REM-GUI.exe) | 体积 | 一句话说明 |`，且"直链"一节版本号已改。
- **期望**：表内版本、直链版本、`dist\REM-GUI.exe` 实际体积三者一致。
- **失败动作**：`BLOCKED` — 直链版本停留在上一版，用户点下载会拿到旧包。
- **证据位**：`icm\artifacts\release\evidence\05\C-22-readme.txt`

### C-23 提交与 tag 已推送

- **判定**：`git log -1 --oneline`、`git tag --points-at HEAD`、`git status -sb`。
- **期望**：HEAD 为 `release: vX.Y.Z`，tag 指向 HEAD，工作区干净且已推送到 `origin/main`。
- **失败动作**：`BLOCKED` — tag 打在别的提交上会让 Release 资产与源码对不上。
- **证据位**：`icm\artifacts\release\evidence\05\C-23-git.txt`

### C-24 Release 只挂单资产

- **判定**：Release 附件列表。
- **期望**：**只有** `dist\REM-GUI.exe` 一个文件。`update.json` 已内嵌，不再随包下发。
- **失败动作**：`BLOCKED` — 多挂 `update.json` 会覆盖用户本地内嵌清单的读取链路，属已知坑。
- **证据位**：`icm\artifacts\release\evidence\05\C-24-release-assets.txt`

### C-25 Release 说明与 CHANGELOG 同源

- **判定**：Release 正文与 `CHANGELOG.md` 对应条目逐条比对。
- **期望**：正文直接抄 CHANGELOG 对应条目，不另写一套；若 C-15 为红，正文含"无痕 catch 未清零：N 处"。
- **失败动作**：`WARN` — 不一致时以 CHANGELOG 为准回改正文。
- **证据位**：`icm\artifacts\release\evidence\05\C-25-release-notes.txt`

## 完成判据

- [ ] C-22 / C-23 / C-24 PASS
- [ ] C-25 已比对（含红门禁登记项）
- [ ] 发版结论按三层写：本次改动 / 验证结果（各门禁退出码）/ 残留风险
*（内容由AI生成，仅供参考）*
