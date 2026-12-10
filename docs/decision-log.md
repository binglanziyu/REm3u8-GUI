---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: a1b52f26f3de7025f55094ed6b82c3d5_37bd7f03f20811f1913e525400dc9a98
    ReservedCode1: BptgeynKX5hX7WiiRBcEG/EzwFz1c2RuVYh6gw/uqDxp/YXnGUBqDRFoftHiqRKJlbftG6TYQWYkv4ljohBwaHUVhvlLISpsov4SYrMZTmF51ldarsptJGCmoZyp8nAOczbx+r+WltcI043vlidfrZMQEKGkdwDAUAZYf4dvw//sTZRrThIF82Pj+us=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: a1b52f26f3de7025f55094ed6b82c3d5_37bd7f03f20811f1913e525400dc9a98
    ReservedCode2: BptgeynKX5hX7WiiRBcEG/EzwFz1c2RuVYh6gw/uqDxp/YXnGUBqDRFoftHiqRKJlbftG6TYQWYkv4ljohBwaHUVhvlLISpsov4SYrMZTmF51ldarsptJGCmoZyp8nAOczbx+r+WltcI043vlidfrZMQEKGkdwDAUAZYf4dvw//sTZRrThIF82Pj+us=
---

# REM-GUI 设计决策日志

> 本文件承接原长期记忆中属于本项目专属的偏好条目，按用户铁律（项目专属内容落项目本地文档）迁移而来。
> 迁移时间：2026-12-07。来源为长期记忆 user.preference 中 project=7 的条目。
> 使用方式：改动前先查本文件，避免与既有决策冲突；决策变更请直接在此更新并注明日期。

## 一、发布与仓库

- 单文件备份不污染仓库；迭代备份移到项目外，而不是直接删除。
- 同号二进制已分发后，必须升版本号。
- 阶段交付不擅自推送发版。
- 发布走 API 直连，不走网页流程。
- 发布仓库命名不使用中文。
- 更新说明从简。
- 屏蔽与赞助相关的公开表述。

## 二、架构与代码约束

- 不擅自改动已跑通的成功路径。
- 不引入 C#6+ 语法。
- 不做图形自动化硬点击。
- 单 exe 三程序结构严格保持纯净。
- 架构清晰、内存占用小、简洁优先。

## 三、界面规范

- 锁定深色模式。
- 页面布局紧凑，需显露 ffmpeg 相关项。
- 窄版采用三行布局，勾选项收进高级窗。
- 数字输入框不使用 NumericUpDown。
- 下载进度用单行原地刷新文字计数，不刷多行。
- 单链接输入框 + 双击粘贴。
- 回车即开始下载；按名称自动分目录；支持拖入续传。
- 图标使用用户提供的原图，交图后由用户验证，不自行判定合格。
- 默认项与零降级铁律（默认配置须保证功能零降级）。

## 四、数据处理

- 尽量不落盘；不得在 C 盘做缓存回退。
- 跳过指定条目，并对其余条目给出解释。
*（内容由AI生成，仅供参考）*
