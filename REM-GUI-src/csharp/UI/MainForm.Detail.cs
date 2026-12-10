using System;
using System.IO;
using System.Text;
using Rem.Core;
using Rem.Services;

namespace Rem.UI
{
    /// <summary>
    /// 主界面下方的「任务详情」面板：点左侧队列里的任意任务，就把这条任务的状态、产物、
    /// 耗时和引擎的详细报错摊在下面，不用再翻上面那坨混在一起的运行日志。
    /// 没选中任务时退回显示最近一次下发的命令行（老行为）。
    /// </summary>
    public sealed partial class MainForm
    {
        private string detailKey = "";

        private static string StateWord(string s)
        {
            switch (s)
            {
                case JobState.Running: return "● 下载中";
                case JobState.Done: return "✔ 已完成";
                case JobState.Fail: return "✕ 失败";
                case JobState.Stopped: return "■ 已暂停";
                default: return "… 排队中";
            }
        }

        private static string FmtSize(long n)
        {
            if (n <= 0) return "";
            double v = n;
            string[] u = new string[] { "B", "KB", "MB", "GB", "TB" };
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##") + " " + u[i];
        }

        /// <summary>重刷详情面板（选中项变化 / 后台槽进度与收口时调）</summary>
        private void RefreshDetail()
        {
            if (txtCmd == null) return;
            JobItem it = null;
            try
            {
                if (store != null && jobList != null && !string.IsNullOrEmpty(jobList.SelectedId))
                    it = store.ById(jobList.SelectedId);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            // 同一条任务、同一档进度就不重算（FindProduct 会扫目录，别每拍都扫）
            string key = it == null
                ? "idle|" + lastCmdText.Length
                : it.Id + "|" + it.State + "|" + (it.Pct / 5) + "|" + (it.Err == null ? 0 : it.Err.Length)
                  + "|" + (it.ErrDetail == null ? 0 : it.ErrDetail.Length) + "|" + (it.Path == null ? 0 : it.Path.Length);
            if (key == detailKey) return;
            detailKey = key;

            string text = it == null ? BuildIdleDetail() : BuildJobDetail(it);
            if (txtCmd.Text == text) return;
            txtCmd.Text = text;
            try
            {
                txtCmd.SelectionStart = 0;
                txtCmd.SelectionLength = 0;
                if (scCmd != null) scCmd.SyncNow();
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        private string BuildIdleDetail()
        {
            if (!string.IsNullOrEmpty(lastCmdText)) return lastCmdText;
            return "点左侧任意任务，这里显示它的状态、产物和详细报错。";
        }

        private string BuildJobDetail(JobItem it)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(StateWord(it.State)).Append("    ").Append(it.DisplayName).Append("\r\n");

            // 时间 / 耗时
            string tm = it.Created.ToString("MM-dd HH:mm");
            if (it.Finished > it.Created)
            {
                TimeSpan el = it.Finished - it.Created;
                tm += " → " + it.Finished.ToString("HH:mm:ss") + "   耗时 " + FormatDuration(el);
            }
            else if (it.IsRunning)
            {
                tm += " → 进行中   已跑 " + FormatDuration(DateTime.Now - it.Created);
            }
            else if (it.IsQueued && it.ResumeWanted)
            {
                tm += "   （等待续传起跑）";
            }
            sb.Append("时间：").Append(tm).Append("\r\n");

            // 进度
            sb.Append("进度：").Append(it.Pct).Append('%');
            if (!string.IsNullOrEmpty(it.Speed)) sb.Append("    ").Append(it.Speed);
            if (it.IsRunning)
                sb.Append("    ").Append(IsInBackground(it) ? "（并行槽）" : "（前台）");
            sb.Append("\r\n");

            // 产物
            string p = it.Path;
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) p = FindProduct(it);
            if (!string.IsNullOrEmpty(p) && File.Exists(p))
            {
                long size = it.Size;
                if (size <= 0)
                {
                    try { size = new FileInfo(p).Length; } catch (Exception __ex) { Note.Swallow(__ex); }
                }
                sb.Append("产物：").Append(p);
                if (size > 0) sb.Append("（").Append(FmtSize(size)).Append("）");
                sb.Append("\r\n");
            }
            else
            {
                sb.Append("产物：无（尚未落盘）").Append("\r\n");
            }

            if (!string.IsNullOrEmpty(it.Dir)) sb.Append("目录：").Append(it.Dir).Append("\r\n");
            if (!string.IsNullOrEmpty(it.Url)) sb.Append("链接：").Append(it.Url).Append("\r\n");

            bool hasResume = HasResume(it);
            if (!string.IsNullOrEmpty(it.Err)) sb.Append("原因：").Append(it.Err).Append("\r\n");

            // 详细报错
            if (!string.IsNullOrEmpty(it.ErrDetail))
            {
                sb.Append("—— 详细报错 ——").Append("\r\n");
                sb.Append(it.ErrDetail.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
            }
            else if (it.IsFail)
            {
                sb.Append("—— 详细报错 ——").Append("\r\n");
                sb.Append("引擎没留下可归因的错误行，上方日志和 logs 目录里的 re_*.log 有完整输出。\r\n");
            }
            else if (it.IsRunning && IsInBackground(it))
            {
                BgSlot s = SlotOf(it);
                if (s != null && s.Tail.Count > 0)
                {
                    sb.Append("—— 最近输出 ——").Append("\r\n");
                    int from = Math.Max(0, s.Tail.Count - 6);
                    for (int i = from; i < s.Tail.Count; i++) sb.Append(s.Tail[i]).Append("\r\n");
                }
            }

            if (hasResume && !it.IsRunning)
                sb.Append("续传：有残留分片，右键「继续下载」接着下").Append("\r\n");

            return sb.ToString().TrimEnd();
        }

        /// <summary>右键「取消任务」对前台那条：停进程并把续传作废（收口在 CompleteJob 的 killed 分支里按 cancelRequested 处理）</summary>
        private void CancelCurrent()
        {
            JobItem it = currentItem;
            if (state == RunState.Precheck)
            {
                // 预检还没有产物、也没有子进程：直接收口，别等预检线程回来
                preCanceled = true;
                cancelRequested = false;
                if (it != null)
                {
                    it.State = JobState.Fail;
                    it.Err = "已取消";
                    it.ErrDetail = "";
                    it.Pct = 0;
                    it.Speed = "";
                    it.Finished = DateTime.Now;
                    RemoveResumeFile(ResumePathOf(it));
                }
                currentItem = null;
                state = RunState.Idle;
                queueHold = false;
                try { if (btnStart != null) btnStart.Enabled = true; } catch (Exception __ex) { Note.Swallow(__ex); }
                RefreshQueue();
                MarkJobsDirtyUrgent();
                RefreshDetail();
                log.Warn(">> 已取消（预检阶段）：" + (it == null ? "" : it.DisplayName));
                SetStatus("已取消", Theme.Orange);
                TryAdvanceQueue();
                return;
            }

            cancelRequested = true;
            try
            {
                // P0-4：只发停止信号即返回，引擎与它的子进程由后台 stop 线程收；
                // 界面立刻显示「正在取消…」，不必再等 WaitForExit(5000)
                if (runner != null) runner.RequestStop();
            }
            catch (Exception ex)
            {
                log.Err(">> 取消失败：" + ex.Message);
            }
            log.Dim(">> 正在取消…");
            SetStatus("正在取消…", Theme.Orange);
        }
    }
}
