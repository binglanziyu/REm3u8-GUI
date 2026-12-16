cmd: Select-String -Path README.md -Pattern '| v3\.2\.2 |' / '直链'
out: | v3.2.2 | REM-GUI.exe .../download/v3.2.2/REM-GUI.exe | 24.33 MB | 并发身份与输入框修复（...） |
out: - 直链（复制到下载工具即可）：`https://github.com/binglanziyu/REm3u8-GUI/releases/download/v3.2.2/REM-GUI.exe`
out: 体积 24.33 MB 与 dist\REM-GUI.exe 实测 25,511,424 字节一致；ghproxy 镜像链接同步为 v3.2.2
verdict: PASS - 版本表顶行与直链一节均为 v3.2.2
