// =====================================================================
//  UI\MainForm.Job.cs — MainForm 的任务生命周期与进度轮询分区（partial 拆分）
//  纯代码搬移，逻辑与行为与原 MainForm.cs 完全一致
// =====================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Rem.Core;
using Rem.Engine;
using Rem.Interop;
using Rem.Services;

namespace Rem.UI
{
    public sealed partial class MainForm : Form
    {
        // ================= 坏片自动补片（auto-patch）状态机 =================
        // 阶段语义见 Services\PatchPlan.cs：Idle → Resume(①整轮续跑) → Isolate(②坏片隔离后整轮再跑)
        // → Replace(③相邻顶替) → Done(用尽，不再补)。只单调推进，杜绝续跑死循环；
        // 每次用户新开任务在 MainForm.Queue.cs 起跑处归零。
        // 补片阶段机（第 7 项）：只表达阶段枚举，重跑次数另由 fgRestartCount 记账，
        // 两者不许再挤在同一个 int 里（原来 patchStage 既是"第几次重跑"又是"是否已顶替"）。
        private PatchStage patchStage = PatchStage.Idle;
        // 本次任务累计顶替片数（第 4 项）：成功横幅与任务日志据此标注"含 N 片顶替（画面可能重复）"；
        // 分片清理行为不变——收尾后仍然只留混流产物。
        private int patchTopUp;
        // 引擎的失败信号：坏片「分片数量校验不通过」、合并/混流失败「Mux failed / ERROR: Failed」，
        // 这几种情况的退出码全是 0，只认退出码会把失败当成完成并清掉续传与分片
        private bool sawJobFailed;
        // 解密失败提示只打一次：引擎会对每个残片抛一条 CryptographicException，逐条提示会刷屏
        private bool decryptHintShown;
        // 鉴权/网络失效（token 过期、401/403）：与残片分开记，补片阶段据此直接跳过，
        // 否则会拿一条早已过期的链接再跑一轮重试，白等十几秒还报同样的错
        private bool sawAuthFailed;
        // 鉴权失效提示也只打一次：重试耗尽的 10 行日志全是同一句 403
        private bool authHintShown;
        // 续传前的链接探活正在进行：防止用户连拖两个 resume 文件撞出两次探测
        private bool resumeProbing;
        // P2-4：启动期目录扫描的互斥标志（ReportResumeTasks / DrainStartupDrop 共用，0 空闲 1 占用）
        private int scanBusy;
        // 探活的看门狗起点（P1-8）：后台 HEAD 只是给网络请求封了个 8s 上限，
        // 万一回调没能回到 UI 线程，resumeProbing 会一直为 true，之后所有 resume 拖入都被"请稍候"弹回去。
        // 这里记个起点，OnTick 里超时强制复位
        private DateTime resumeProbeAt = DateTime.MinValue;
        // 探活的批次号：看门狗复位或新一轮探活都会 +1，迟到的旧回调据此丢弃，避免它改掉新探活的状态
        private int resumeProbeSeq;
        private string lastUrl = "";
        private string lastDir = "";
        private string lastExe = "";
        private string lastFF = "";
        private string lastName = "";
        private string lastTmp = "";
        private string lastReLog = "";


        // 解密方式固定 AES-128：只剩「填了 KEY / IV」这一种情况需要提示，
        // 解密引擎、解密程序路径与密钥文件已移除，不再检测 mp4decrypt / shaka-packager 是否存在。


        private void OnStop()
        {
            // 空闲且有续传：这里当「继续」用，直接续跑上次任务，不靠拖 resume 文件
            if (state == RunState.Idle && resumeReady)
            {
                ResumeJob();
                return;
            }
            // 预检阶段还没有 runner：置取消标志并立刻回到空闲，异步线程的结果由标志 + 世代号丢弃（D4）
            if (state == RunState.Precheck)
            {
                preCanceled = true;
                preSeq++;
                preBusy = false;
                preDone = false;
                preResult = null;
                state = RunState.Idle;
                btnStart.Enabled = true;
                // 预检被取消：队列里这一条不能继续挂在「运行中」，否则整队会卡死不再推进
                MarkCurrentStopped();
                // P0-7：预检取消 = 这条没起跑，把起跑时腾空的链接/名字放回输入框（只填空框）
                RestoreComposer(preUrl, currentItem == null ? "" : currentItem.Name);
                log.Warn(">> 已取消预检");
                SetStatus("已取消预检", Theme.Orange);
                return;
            }
            if (runner == null) return;
            log.Warn(">> 正在暂停…");
            SetStatus("暂停中…", Theme.Orange);
            // P0-4：只发信号，界面这一拍立刻回到消息循环（「暂停中…」能正常画出来）；
            // 早前同步 Stop() 会把界面连同这条状态一起冻住，直到 WaitForExit(5000) 超时
            runner.RequestStop();
        }

        /// <summary>「继续」：用保留的续传文件接着下；文件不在了就按上次参数重新起任务。</summary>
        private void ResumeJob()
        {
            resumeReady = false;
            ResumeQueueItem();
            if (!string.IsNullOrEmpty(currentResumeFile) && File.Exists(currentResumeFile))
            {
                LoadResumeFile(currentResumeFile);
                return;
            }
            if (lastUrl.Length > 0 && lastExe.Length > 0 && File.Exists(lastExe))
            {
                // P0-7 连带：起跑即腾空后 txtName 可能已清空，这里必须显式带上上次任务名，
                // 否则 runName 回落成空串，续传目录会被判成「非本任务所有」而退化为从头下载
                BeginRun(null, lastUrl, lastDir, lastExe, lastFF, lastTmp, lastName);
                return;
            }
            SetStatus("没有可继续的任务", Theme.Orange);
        }


        // 收尾阶段机的拍数基准（OnTick 一拍 100ms）：等进程退出基准 3 秒、等读取线程基准 1 秒。
        // 到点就如实往下走并提示，绝不在 UI 线程上 wait/join 到底（3.5）
        private const int DoneExitWaitTicks = 30;
        private const int DoneDrainWaitTicks = 10;
        private int doneExitTicks = 0;
        private int doneDrainTicks = 0;

        // P1-9：前台收尾的产物等待窗口与自动重启退避状态（与并行槽同一口径，常量复用 Bg* 那组）
        private DateTime fgProductWaitStart = DateTime.MinValue;
        private int fgRestartCount = 0;
        private DateTime fgNextRestartAt = DateTime.MinValue;
        private bool fgRestarting = false;

        // P3-4：上面的死拍数只适合小任务。混流/后处理与大日志任务，引擎退出与管道读完本身就要更久，
        // 一律 3 秒 + 1 秒会把"还在刷最后几行"的收尾硬截断（截断后失败原因就丢了）；
        // 反过来纯小任务不该白等。这里按任务规模与日志体量放大窗口，并给硬上限，绝不无限等。
        private const int DoneExitWaitMaxTicks = 90;    // 上限 9 秒
        private const int DoneDrainWaitMaxTicks = 60;   // 上限 6 秒

        /// <summary>本轮日志文件已写出的字节数（取不到就当 0，不因为量不到而卡住收尾）。</summary>
        private long LogWrittenBytes()
        {
            try
            {
                if (log == null) return 0;
                string p = log.FilePath;
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return 0;
                return new FileInfo(p).Length;
            }
            catch (Exception __ex) { Note.Swallow(__ex); return 0; }
        }

        /// <summary>P3-4：等进程退出的拍数——后处理任务与大体量日志各加一档，封顶 9 秒。</summary>
        private int ExitWaitTicksNow()
        {
            int ticks = DoneExitWaitTicks;
            try
            {
                if (currentItem != null && currentItem.Post) ticks += DoneExitWaitTicks;
                long bytes = LogWrittenBytes();
                if (bytes > 4L * 1024 * 1024) ticks += DoneExitWaitTicks;
                else if (bytes > 1024L * 1024) ticks += DoneExitWaitTicks / 2;
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return ticks > DoneExitWaitMaxTicks ? DoneExitWaitMaxTicks : ticks;
        }

        /// <summary>P3-4：等读取线程退出的拍数——日志越大、丢行越多说明积压越重，窗口相应放宽，封顶 6 秒。</summary>
        private int DrainWaitTicksNow()
        {
            int ticks = DoneDrainWaitTicks;
            try
            {
                long bytes = LogWrittenBytes();
                if (bytes > 4L * 1024 * 1024) ticks += DoneDrainWaitTicks * 3;
                else if (bytes > 1024L * 1024) ticks += DoneDrainWaitTicks;
                JobRunner rr = runner;
                if (rr != null && rr.DroppedLines > 1000) ticks += DoneDrainWaitTicks;
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return ticks > DoneDrainWaitMaxTicks ? DoneDrainWaitMaxTicks : ticks;
        }


        // =================================================================
        //  自动补片：把「错误片段按前后相关片段补充，让任务继续」
        //  两段式自救，越往前走越“凑合”，第二次仍失败就老实报错：
        //    ① 重拉清单再续跑 —— 引擎按临时目录续传，只补下缺失分片（内容是真的）
        //    ② 相邻分片顶替 + 再续跑合并 —— 片段真取不到时用邻居填坑，画面该处会重复
        //  两段都走普通续跑，不加 --skip-download：本机引擎（Beta 20260628）实测在该参数下
        //  exit=0 却零产物，会被误判成“完成”进而清掉续传与分片，比不补还糟
        // =================================================================


    }
}
