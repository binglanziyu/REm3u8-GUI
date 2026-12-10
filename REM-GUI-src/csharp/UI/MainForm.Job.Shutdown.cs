// =====================================================================
//  UI\MainForm.Job.Shutdown.cs — 关窗时的任务统一收尾（P0-3）
//  背景：关窗流程早前只停前台那一条 runner，N 条并行槽既不逐个发停止信号、
//  也不把状态落成 Stopped，jobs.json 里那几条会一直写着 Running，只能靠下次启动
//  的 Normalize() 兜底改写；引擎进程则依赖 Job 对象在进程退出时被 OS 连带结束
//  （JobObject 创建失败时就是孤儿进程，会继续写 .parts）。
//
//  这里把「逐个发停止信号 → 有界等待 → 状态落盘 → 清理失效续传残留」收成一条链路：
//  停止动作在线程池上并行执行（ShutdownCoordinator），等待有上限，超时只记日志不卡关窗。
//  判定口径与正常运行期一致：暂停 = 保留可用残片（下次「继续」能接着下），
//  残片已经不在了的 resume 文件才算残留，关窗时一并清掉。
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Rem.Core;
using Rem.Engine;
using Rem.Services;

namespace Rem.UI
{
    public sealed partial class MainForm
    {
        /// <summary>还活着（占并发名额）的后台槽数量：Runner 未释放或补片正在线程池上跑。</summary>
        private int BgLiveCount()
        {
            int n = 0;
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s != null && (s.Runner != null || s.PatchBusy)) n++;
            }
            return n;
        }

        /// <summary>关窗前是否需要提醒用户（前台或任一条后台任务仍在进行）。</summary>
        private bool HasLiveWork()
        {
            if (runner != null) return true;
            if (state == RunState.Running || state == RunState.Precheck) return true;
            return BgLiveCount() > 0;
        }

        /// <summary>
        /// 关窗统一收尾（P0-3）：前台与全部后台槽并行发停止信号，有界等待后在 UI 线程
        /// 逐条把状态落成 Stopped、把结论写进任务详情，并清掉已经失效的续传残留文件。
        /// waitMs 是整体等待上限，不是每条的上限——关窗耗时不能被任务条数放大。
        /// </summary>
        private void ShutdownAllJobs(int waitMs)
        {
            // 先拍快照：停止过程中槽位可能被收尾逻辑从列表里摘掉，遍历原列表会漏停
            List<BgSlot> slots = new List<BgSlot>();
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s != null) slots.Add(s);
            }

            ShutdownCoordinator sc = new ShutdownCoordinator();
            JobRunner fg = runner;
            if (fg != null)
            {
                sc.Add("前台任务", delegate
                {
                    fg.RequestStop();
                    fg.Dispose();
                });
            }
            for (int i = 0; i < slots.Count; i++)
            {
                BgSlot cur = slots[i];
                if (cur.Runner == null && !cur.PatchBusy) continue;
                sc.Add("#" + cur.Seq, delegate { StopSlotOnExit(cur); });
            }

            int pending = 0;
            if (sc.Count > 0) pending = sc.Run(waitMs, log);
            runner = null;
            if (pending > 0)
            {
                log.Warn(">> 关窗时仍有 " + pending + " 个任务未在等待上限内退出：已按「已停止」落盘，"
                    + "分片目录保留在 .parts 下，下次「继续」仍可接着下");
            }

            // 状态落盘必须在等待之后：先写 Stopped 再停止，会出现「磁盘写已停止、进程还在写分片」的矛盾状态
            MarkForegroundStoppedOnExit();
            for (int i = 0; i < slots.Count; i++) MarkSlotStoppedOnExit(slots[i]);
            bgSlots.Clear();
            try { SaveJobsNow(); }
            catch (Exception __ex) { Note.Swallow(__ex); }
            try { RefreshQueue(); }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>只发停止信号：真正的 Kill/WaitForExit/Join 由 JobRunner 自己的停止线程做。</summary>
        private void StopSlotOnExit(BgSlot s)
        {
            if (s == null) return;
            try
            {
                s.Stopping = true;
                if (s.Runner != null) s.Runner.RequestStop();
            }
            catch (Exception ex)
            {
                log.Diag("关窗停止并行任务失败：#" + s.Seq + " " + ex.Message, "Job");
            }
        }

        /// <summary>前台任务收口：状态落 Stopped，保留可用残片，失效的 resume 一并清掉。</summary>
        private void MarkForegroundStoppedOnExit()
        {
            JobItem it = currentItem;
            if (it == null) return;
            if (it.State == JobState.Running)
            {
                it.State = JobState.Stopped;
                it.Speed = "";
                it.Err = "已停止（关窗时任务未完成，右键「继续」接着下）";
                it.ErrDetail = "";
                log.Warn(">> 关窗：前台任务「" + it.DisplayName + "」已按「已停止」落盘");
            }
            PruneStaleResume(currentResumeFile);
        }

        /// <summary>后台槽收口：状态落 Stopped（失败/取消/已完成的保持原状，不覆盖既有结论）。</summary>
        private void MarkSlotStoppedOnExit(BgSlot s)
        {
            if (s == null) return;
            JobItem it = s.Item;
            try { if (s.Runner != null) { s.Runner.Dispose(); s.Runner = null; } }
            catch (Exception __ex) { Note.Swallow(__ex); }
            if (it != null)
            {
                if (!s.Cancelling && it.State == JobState.Running)
                {
                    it.State = JobState.Stopped;
                    it.Speed = "";
                    it.Err = "已停止（关窗时任务未完成，右键「继续」接着下）";
                    it.ErrDetail = "";
                    it.Pct = Math.Max(0, s.Prog.PercentInt);
                    log.Warn(">> 关窗：并行任务 #" + s.Seq + "「" + it.DisplayName + "」已按「已停止」落盘");
                }
                else if (s.Cancelling && it.State == JobState.Running)
                {
                    it.State = JobState.Fail;
                    it.Err = "已取消";
                    it.ErrDetail = "";
                    it.Pct = Math.Max(0, s.Prog.PercentInt);
                }
                PruneStaleResume(s.ResumeFile);
            }
        }

        /// <summary>
        /// 续传残留清理：resume 文件指向的分片目录已经不在/已空时，这个 resume 只剩"点了继续也下不动"，
        /// 属于纯残留，删掉；分片还在的 resume 一律保留（那是下次「继续」的依据，绝不能当成残留清掉）。
        /// </summary>
        private void PruneStaleResume(string resumePath)
        {
            try
            {
                if (string.IsNullOrEmpty(resumePath) || !File.Exists(resumePath)) return;
                string tmp = "";
                try
                {
                    JVal j = JVal.Parse(File.ReadAllText(resumePath, Encoding.UTF8));
                    if (j != null && j.Kind == JKind.Object) tmp = j.GetStr("tmp", "");
                }
                catch (Exception __pex) { Note.Swallow(__pex); }
                if (tmp.Length > 0 && PartsAlive(tmp)) return;
                File.Delete(resumePath);
                log.Dim(">> 关窗：已清理失效的续传残留 " + resumePath + "（分片目录已不存在，续传没有意义）");
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }
    }
}
