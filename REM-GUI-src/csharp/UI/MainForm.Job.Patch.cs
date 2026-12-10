// =====================================================================
//  UI\MainForm.Job.Patch.cs — 自动补片的异步执行（P1-2）
//
//  SegmentPatcher.Patch 要逐片开文件、按 AES 长度/Tail 对齐判坏、必要时顶替换源，
//  一个几千片的临时目录跑下来是秒级。早前它直接跑在 UI 线程上（CompleteJob / FinishBg
//  都是 tick 里调的），表现为"失败后整窗白屏几秒，进度条、状态栏全不刷新"。
//  现在：补片整体下沉到线程池，patchStage 状态机照样只在 UI 线程上推进，
//  跑完用 BeginInvoke 回投收尾——期间队列不推进下一条，避免两个任务抢同一个分片目录。
// =====================================================================
using System;
using System.Threading;
using System.Windows.Forms;

using Rem.Core;
using Rem.Services;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        // 前台补片中：期间队列不再推进下一条、开始按钮禁用
        private volatile bool patchBusy = false;
        // 补片批次号：期间换过任务（或又发生一次失败）时，过期回调直接丢弃，不动新任务的状态
        private int patchSeq = 0;

        // ------------------------------------------------------------
        //  前台任务
        // ------------------------------------------------------------

        private void StartPatchAsync(string tmpDir, int maxPercent)
        {
            if (patchBusy) return;
            patchBusy = true;
            patchSeq++;
            int seq = patchSeq;
            SetStatus("正在补片…", Theme.Orange);
            btnStart.Enabled = false;
            string dir = tmpDir;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate (object _)
                {
                    PatchReport rep = null;
                    string err = "";
                    try { rep = SegmentPatcher.Patch(dir, true, log, maxPercent); }
                    catch (Exception ex)
                    {
                        Note.Swallow("MainForm.StartPatchAsync", ex);
                        err = ex.Message;
                    }
                    PatchDone(seq, rep, err);
                });
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.StartPatchAsync", ex);
                patchBusy = false;
                btnStart.Enabled = true;
                log.Err(">> 补片线程启动失败：" + ex.Message);
                SetStatus("补片启动失败", Theme.Red);
            }
        }

        /// <summary>线程池线程收尾 → 回投 UI（窗体已销毁时只放开忙标记，不留死状态）。</summary>
        private void PatchDone(int seq, PatchReport rep, string err)
        {
            try
            {
                BeginInvoke((Action)delegate () { FinishPatch(seq, rep, err); });
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.PatchDone", ex);
                patchBusy = false;
            }
        }

        /// <summary>UI 线程：补片结果判定与后续续跑（原同步实现里的判定口径原样搬过来）。</summary>
        private void FinishPatch(int seq, PatchReport rep, string err)
        {
            if (seq != patchSeq) return;   // 过期回调：期间已经换过任务
            patchBusy = false;
            btnStart.Enabled = true;
            try
            {
                if (err.Length > 0)
                {
                    log.Err(">> 补片异常：" + err);
                    SetStatus("补片失败，已停止", Theme.Red);
                    return;
                }
                if (rep == null || rep.Patched == 0)
                {
                    log.Warn(">> 补片结果：" + (rep == null ? "无" : rep.Summary) + "，无法继续");
                    SetStatus("补片失败，已停止", Theme.Red);
                    return;
                }
                // 口径交代清楚：未下载是干净空位（顶替补齐还能续传换回真片），残片才是真坏料，
                // 残片率超限才放弃——两者混算曾把一次大缺口判成「缺口过大」直接堵死补片
                if (rep.Bad > 0 || rep.Absent > 0)
                {
                    log.Dim(">> 补片口径：未下载 " + rep.Absent + " 片（无文件，直接顶替）、已落盘残损 "
                            + rep.Bad + " 片（按 AES 长度/Tail 对齐判坏，超残片率上限才放弃）");
                }
                log.Ok(">> 补片结果：" + rep.Summary + "，分片已补齐，继续合并");
                RestartRun();
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.FinishPatch", ex);
                log.Err(">> 补片收尾失败：" + ex.Message);
                SetStatus("补片收尾失败", Theme.Red);
            }
        }

        // ------------------------------------------------------------
        //  并行槽（每槽一套状态，互不串台）
        // ------------------------------------------------------------

        private void StartPatchBg(BgSlot s, string tmpDir, int maxPercent)
        {
            if (s == null || s.PatchBusy) return;
            JobItem it = s.Item;
            s.PatchBusy = true;
            SetStatus("并行补片中 #" + s.Seq + "…", Theme.Orange);
            string dir = tmpDir;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate (object _)
                {
                    PatchReport rep = null;
                    string err = "";
                    try { rep = SegmentPatcher.Patch(dir, true, log, maxPercent); }
                    catch (Exception ex)
                    {
                        Note.Swallow("MainForm.StartPatchBg", ex);
                        err = ex.Message;
                    }
                    PatchDoneBg(s, it, rep, err);
                });
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.StartPatchBg", ex);
                s.PatchBusy = false;
                log.Err(">> 并行补片线程启动失败 #" + s.Seq + "：" + ex.Message);
            }
        }

        private void PatchDoneBg(BgSlot s, JobItem it, PatchReport rep, string err)
        {
            try
            {
                BeginInvoke((Action)delegate () { FinishPatchBg(s, it, rep, err); });
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.PatchDoneBg", ex);
                if (s != null) s.PatchBusy = false;
            }
        }

        /// <summary>
        /// UI 线程补片收尾。失败只解除忙标记、不在这里判死：PatchStage 已是 2，
        /// 下一拍 TickBg 走常规失败分支（TryPatchBg 见到 stage>=2 会直接返回 false），
        /// 这样"补片失败"与"补片成功但没救回来"共用同一套收尾口径，不会分叉出两套状态。
        /// </summary>
        private void FinishPatchBg(BgSlot s, JobItem it, PatchReport rep, string err)
        {
            if (s == null) return;
            if (s.Item != it)
            {
                // 槽位早已换人：这次补片的结论只写日志，绝不改新任务的机器状态
                s.PatchBusy = false;
                log.Dim(">> 并行补片 #" + s.Seq + " 结果到达时该槽位已换任务，结论不落地");
                return;
            }
            try
            {
                if (err.Length > 0)
                {
                    s.PatchBusy = false;
                    log.Err(">> 并行补片异常 #" + s.Seq + "：" + err);
                    return;
                }
                if (rep == null || rep.Patched == 0)
                {
                    s.PatchBusy = false;
                    log.Warn(">> 并行补片 #" + s.Seq + " 结果：" + (rep == null ? "无" : rep.Summary) + "，无法继续");
                    return;
                }
                if (rep.Bad > 0 || rep.Absent > 0)
                {
                    log.Dim(">> 并行补片口径 #" + s.Seq + "：未下载 " + rep.Absent + " 片（无文件，直接顶替）、已落盘残损 "
                            + rep.Bad + " 片（按 AES 长度/Tail 对齐判坏，超残片率上限才放弃）");
                }
                log.Ok(">> 并行补片 #" + s.Seq + " 结果：" + rep.Summary + "，分片已补齐，继续合并");
                s.PatchBusy = false;
                if (!RestartBg(s))
                {
                    // RestartBg 里旧 runner 已被 Dispose（句柄走后台回收），这里必须把槽位清干净：
                    // 留着它下一拍会去 TryFinish 一个已释放的进程对象，只会炸在 catch 里
                    s.Runner = null;
                    log.Err(">> 并行补片 #" + s.Seq + " 续跑失败");
                    FailItem(it, "补片后续跑失败");
                }
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.FinishPatchBg", ex);
                s.PatchBusy = false;
                log.Err(">> 并行补片收尾失败 #" + s.Seq + "：" + ex.Message);
            }
        }
    }
}
