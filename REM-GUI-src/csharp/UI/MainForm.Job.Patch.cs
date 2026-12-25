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

        // 本任务补片用的残片率上限：②→③ 二次发起时复用，保证同一个任务口径一致
        private int patchMaxPercent = AppConfig.PatchPercentDefault;

        /// <summary>
        /// 发起一轮补片（第 1 项）。mode 决定这一轮干哪种活儿：
        /// Isolate = ② 坏片隔离（只改名不改内容，无损）、Replace = ③ 相邻顶替（有损）。
        /// </summary>
        private void StartPatchAsync(string tmpDir, int maxPercent, PatchMode mode)
        {
            if (patchBusy) return;
            patchBusy = true;
            patchSeq++;
            int seq = patchSeq;
            patchMaxPercent = maxPercent;
            SetStatus(mode == PatchMode.Isolate ? "正在隔离坏片…" : "正在补片…", Theme.Orange);
            btnStart.Enabled = false;
            string dir = tmpDir;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate (object _)
                {
                    PatchReport rep = null;
                    string err = "";
                    try
                    {
                        rep = mode == PatchMode.Isolate
                            ? SegmentPatcher.Isolate(dir, true, log)
                            : SegmentPatcher.Patch(dir, true, log, maxPercent);
                    }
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

        /// <summary>
        /// UI 线程：补片结果判定与后续续跑。判定与文案全部走 PatchPlan（第 10 项单一真源），
        /// 这里只负责"按判定结果推进阶段机"这一件事。
        /// </summary>
        private void FinishPatch(int seq, PatchReport rep, string err)
        {
            if (seq != patchSeq) return;   // 过期回调：期间已经换过任务
            patchBusy = false;
            btnStart.Enabled = true;
            try
            {
                if (err.Length > 0)
                {
                    patchStage = PatchStage.Done;
                    log.Err(">> 补片异常：" + err);
                    SetStatus("补片失败，已停止", Theme.Red);
                    return;
                }
                if (rep == null)
                {
                    patchStage = PatchStage.Done;
                    log.Warn(">> 补片结果：无，无法继续");
                    SetStatus("补片失败，已停止", Theme.Red);
                    return;
                }
                // 口径交代清楚：未下载是干净空位（顶替补齐还能续传换回真片），残片才是真坏料
                if (rep.Bad > 0 || rep.Absent > 0 || rep.Skipped > 0)
                    log.Dim(PatchPlan.ScopeText(">> 补片口径：", rep));
                string ev = PatchPlan.EvidenceText(rep, 20);
                if (ev.Length > 0) log.Dim(">> 补片留证（.bad 不落盘）：" + ev);

                // ② 坏片隔离阶段的判据与顶替阶段不同：隔离模式不复制任何分片，Patched 恒为 0，
                // 拿顶替的口径去判它必然误判成"一片未补上"。这里只认 Isolated。
                if (patchStage == PatchStage.Isolate)
                {
                    if (rep.Isolated > 0)
                    {
                        log.Warn(">> 补片 2/3 结果：" + rep.Summary + "，坏片与残留 .tmp 已隔离，整轮重下");
                        RestartRun();
                        return;
                    }
                    log.Dim(">> 补片 2/3 结果：没有可隔离的坏片（缺口是未下载分片），直接进入 3/3 相邻顶替");
                    patchStage = PatchStage.Replace;
                    StartPatchAsync(lastTmp, patchMaxPercent, PatchMode.Replace);
                    return;
                }

                PatchVerdict v = PatchPlan.Judge(rep);
                if (v == PatchVerdict.Failed)
                {
                    // 真缺片却一片都没补上：补片救不了这条任务，交回常规失败口径
                    patchStage = PatchStage.Done;
                    log.Warn(PatchPlan.Banner(">> 补片 3/3 结果", v, rep));
                    SetStatus("补片失败，已停止", Theme.Red);
                    return;
                }
                if (rep.Patched > 0) patchTopUp += rep.Patched;   // 顶替片数累计，供成功横幅标注
                if (v == PatchVerdict.Lossy) log.Warn(PatchPlan.Banner(">> 补片 3/3 结果", v, rep));
                else log.Ok(PatchPlan.Banner(">> 补片 3/3 结果", v, rep));
                RestartRun();
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.FinishPatch", ex);
                patchStage = PatchStage.Done;
                log.Err(">> 补片收尾失败：" + ex.Message);
                SetStatus("补片收尾失败", Theme.Red);
            }
        }

        // ------------------------------------------------------------
        //  并行槽（每槽一套状态，互不串台）
        // ------------------------------------------------------------

        /// <summary>发起一轮并行槽补片（第 1 项）：mode 同上，Isolate = ② 坏片隔离、Replace = ③ 相邻顶替。</summary>
        private void StartPatchBg(BgSlot s, string tmpDir, int maxPercent, PatchMode mode)
        {
            if (s == null || s.PatchBusy) return;
            JobItem it = s.Item;
            s.PatchBusy = true;
            SetStatus(mode == PatchMode.Isolate
                ? "并行隔离坏片 #" + s.Seq + "…"
                : "并行补片中 #" + s.Seq + "…", Theme.Orange);
            string dir = tmpDir;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate (object _)
                {
                    PatchReport rep = null;
                    string err = "";
                    try
                    {
                        rep = mode == PatchMode.Isolate
                            ? SegmentPatcher.Isolate(dir, true, log)
                            : SegmentPatcher.Patch(dir, true, log, maxPercent);
                    }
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
        /// UI 线程补片收尾。判定与文案统一走 PatchPlan（第 10 项：与前台 FinishPatch 同一份真源），
        /// 这里只按判定结果推进槽位自己的阶段机（s.PatchStage / s.PatchTopUp 都是每槽独立的）。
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
                    s.PatchStage = PatchStage.Done;
                    log.Err(">> 并行补片异常 #" + s.Seq + "：" + err);
                    return;
                }
                if (rep == null)
                {
                    s.PatchBusy = false;
                    s.PatchStage = PatchStage.Done;
                    log.Warn(">> 并行补片 #" + s.Seq + " 结果：无，无法继续");
                    return;
                }
                if (rep.Bad > 0 || rep.Absent > 0 || rep.Skipped > 0)
                    log.Dim(PatchPlan.ScopeText(">> 并行补片口径 #" + s.Seq + "：", rep));
                string ev = PatchPlan.EvidenceText(rep, 20);
                if (ev.Length > 0) log.Dim(">> 并行补片留证 #" + s.Seq + "（.bad 不落盘）：" + ev);

                // ② 坏片隔离阶段：隔离模式不复制分片，Patched 恒 0，只认 Isolated
                if (s.PatchStage == PatchStage.Isolate)
                {
                    s.PatchBusy = false;
                    if (rep.Isolated > 0)
                    {
                        log.Warn(">> 并行补片 2/3 #" + s.Seq + "：" + rep.Summary + "，坏片与残留 .tmp 已隔离，整轮重下");
                        RestartBgAfterPatch(s, it);
                        return;
                    }
                    log.Dim(">> 并行补片 2/3 #" + s.Seq + "：没有可隔离的坏片（缺口是未下载分片），直接进入 3/3 相邻顶替");
                    string t2 = s.Args == null ? "" : s.Args.TmpDir;
                    if (string.IsNullOrEmpty(t2) || !System.IO.Directory.Exists(t2))
                    {
                        s.PatchStage = PatchStage.Done;
                        log.Warn(">> 并行补片 3/3 #" + s.Seq + "：分片目录已不存在，停止自动补片");
                        return;
                    }
                    s.PatchStage = PatchStage.Replace;
                    StartPatchBg(s, t2, cfg == null ? AppConfig.PatchPercentDefault : cfg.PatchPercent,
                                 PatchMode.Replace);
                    return;
                }

                PatchVerdict v = PatchPlan.Judge(rep);
                if (v == PatchVerdict.Failed)
                {
                    s.PatchBusy = false;
                    s.PatchStage = PatchStage.Done;
                    log.Warn(PatchPlan.Banner(">> 并行补片 3/3 #" + s.Seq + " 结果", v, rep));
                    return;
                }
                if (rep.Patched > 0) s.PatchTopUp += rep.Patched;
                if (v == PatchVerdict.Lossy) log.Warn(PatchPlan.Banner(">> 并行补片 3/3 #" + s.Seq + " 结果", v, rep));
                else log.Ok(PatchPlan.Banner(">> 并行补片 3/3 #" + s.Seq + " 结果", v, rep));
                s.PatchBusy = false;
                RestartBgAfterPatch(s, it);
            }
            catch (Exception ex)
            {
                Note.Swallow("MainForm.FinishPatchBg", ex);
                s.PatchBusy = false;
                s.PatchStage = PatchStage.Done;
                log.Err(">> 并行补片收尾失败 #" + s.Seq + "：" + ex.Message);
            }
        }

        /// <summary>补片判定为"可以续跑"后的统一收口：续跑失败就清槽位再判失败，不留已释放的 runner。</summary>
        private void RestartBgAfterPatch(BgSlot s, JobItem it)
        {
            if (!RestartBg(s))
            {
                // RestartBg 里旧 runner 已被 Dispose（句柄走后台回收），这里必须把槽位清干净：
                // 留着它下一拍会去 TryFinish 一个已释放的进程对象，只会炸在 catch 里
                s.Runner = null;
                log.Err(">> 并行补片 #" + s.Seq + " 续跑失败");
                FailItem(it, "补片后续跑失败");
            }
        }
    }
}
