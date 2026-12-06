// =====================================================================
//  UI\MainForm.Job.Tick.cs — MainForm 的定时轮询分区（partial 拆分）
//  纯代码搬移，逻辑与行为与拆分前完全一致（重构方案第 2 章）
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
        private void OnTick(object sender, EventArgs e)
        {
            ticks++;

            // 每个子步骤独立兜底（P17）：单点异常不再连带跳过本 tick 的其余逻辑，
            // 也不会让一次 UI 更新失误演进成“进度卡死但无日志”。
            Step("drain", delegate () { FlushLog(); });
            Step("banner", delegate ()
            {
                // 横幅到点自动收，别一直压着日志；收起后日志原样露出来
                if (banner != null && banner.Visible && bannerUntil != DateTime.MinValue
                    && DateTime.Now >= bannerUntil) HideBanner();
            });
            Step("job", delegate ()
            {
                if (runner != null)
                {
                    List<LineItem> lines = runner.Drain();
                    if (lines != null) HandleLines(lines);
                    if (runner.HasExited) CompleteJob();
                }
            });
            // 引擎分片计数不动、但分片确实在落盘时，用临时目录里的文件数反推进度（500ms 一采）
            Step("parts", delegate () { if (ticks % 5 == 0) SamplePartsProgress(); });
            // 队列心跳：同步当前项进度、空闲时推进下一条、给列表里的跳动百分比喂相位
            Step("queue", delegate () { OnQueueTick(); });
            Step("precheck", delegate ()
            {
                if (state == RunState.Precheck && !preBusy && preDone) ConsumePrecheck();
            });
            Step("update", delegate ()
            {
                if (!updBusy && updDone)
                {
                    updDone = false;
                    ConsumeUpdate();
                }
            });
            Step("engine", delegate ()
            {
                if (engineProbeDone)
                {
                    engineProbeDone = false;
                    ApplyEngineVersions();
                }
            });
            Step("tools", delegate ()
            {
                if (toolsReady)
                {
                    toolsReady = false;
                    RefreshEngineList();
                    StartEngineProbe();
                }
            });
            Step("installPct", delegate ()
            {
                if (installBusy && installPct >= 0)
                {
                    lblUpd.Text = "下载中 " + installPct + "%";
                    lblUpd.ForeColor = Theme.Blue;
                }
            });
            Step("install", delegate ()
            {
                if (installDone)
                {
                    installDone = false;
                    ConsumeInstall();
                }
            });
            Step("deferred", delegate ()
            {
                if (deferredUpdate && ticks >= 10)
                {
                    deferredUpdate = false;
                    StartUpdateCheck(true);
                }
            });
            // 第二个实例或系统拖放传来的链接：每 1 秒探一次中转文件
            Step("drop", delegate ()
            {
                if (ticks % 10 == 0) DrainStartupDrop();
            });
            // 会话日志每秒落盘一次，避免异常退出丢最后几行
            Step("flush", delegate () { if (ticks % 10 == 0) log.FlushFile(); });
            Step("status", delegate ()
            {
                // 落盘整体失效时常驻提示，别让用户以为日志文件里还能查到本次会话（D18）
                if (log.DiskBroken)
                {
                    SetStatus("日志未落盘：写文件失败，界面日志仍可用", Theme.Orange);
                    return;
                }
                if (state == RunState.Running && jobPhase == JobPhase.Post)
                {
                    // 不确定态要动起来才有「在干活」的观感：每拍推进一次脉冲相位并重绘
                    indetPhase++;
                    // 相位只在极端长跑时才回绕：阈值太低（原来 1000 拍≈8 分钟）会让色块在
                    // 合并阶段中途跳回起点，看着像从头又跑一遍
                    if (indetPhase > 100000) indetPhase = 0;
                }
                if (state == RunState.Running && ticks % 5 == 0)
                {
                    TimeSpan el = DateTime.Now - jobStart;
                    if (el.TotalSeconds >= 1)
                    {
                        // 阶段要说出来：合并/混流时还写「下载中」，用户会以为下载卡住了
                        string phase = jobPhase == JobPhase.Post ? "合并/混流中 " : "下载中 ";
                        SetStatus(phase + currentName() + "   " + FormatDuration(el), Theme.Accent);
                    }
                }
            });
        }

        /// <summary>执行一个 tick 子步骤：异常就地兜底 + 落诊断，不牵连其他步骤。</summary>
        private void Step(string tag, Action run)
        {
            try
            {
                run();
            }
            catch (Exception ex)
            {
                Note.Swallow("Tick:" + tag, ex);
                log.Diag("Tick 步骤失败 " + tag + "：" + ex.Message + "\r\n" + ex.StackTrace, "Tick");
            }
        }

        private string currentName()
        {
            return currentArgs == null ? "" : currentArgs.SaveName;
        }

        private static string FormatDuration(TimeSpan t)
        {
            if (t.TotalHours >= 1) return ((int)t.TotalHours) + ":" + t.ToString("mm\\:ss");
            return t.ToString("mm\\:ss");
        }

        /// <summary>
        /// 兜底进度：某些流（实测 fMP4 + AES-128）引擎的进度帧全程停在 0/N，
        /// 只有临时目录里落盘的分片数是真的。只在「引擎超过 2 秒没报过新帧」时接管，
        /// 正常流永远走不到这里，不会和引擎自己的计数打架。
        /// </summary>
        private void SamplePartsProgress()
        {
            if (state != RunState.Running) return;
            if (jobPhase != JobPhase.Download) return;
            if (prog.Total <= 0) return;
            if ((DateTime.Now - prog.LastFrameAt).TotalSeconds < 2) return;
            string dir = currentArgs == null ? "" : currentArgs.TmpDir;
            int n = CountSegments(dir);
            if (n <= 0) return;
            if (prog.SyncDone(n)) RefreshProgressUi();
        }

        /// <summary>
        /// 数临时目录里已落盘的分片：只认媒体分片扩展名。
        /// .json/.m3u8/.txt 这些元数据不算，否则总数 64 的流会被数成几百，进度条直接冲出 100%。
        /// </summary>
        private static int CountSegments(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
                // 流式枚举：分片上万的流用 GetFiles 会一次分配上万个字符串，每 500ms 一次全是 GC 压力。
                // 必须递归：引擎把分片放在临时目录下的同名子目录里（实测 ...\.parts\<n>\<n>\0____\00.ts），
                // 只数顶层永远得到 0，兜底进度会彻底失效
                int n = 0;
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file);
                    if (ext.Length == 0) continue;
                    ext = ext.ToLowerInvariant();
                    if (ext != ".ts" && ext != ".m4s" && ext != ".m4a" && ext != ".m4v"
                        && ext != ".aac" && ext != ".mp4" && ext != ".mp3") continue;
                    // 预分配的空壳文件不计入：只有真的收到数据才算下一个分片
                    try { if (new FileInfo(file).Length > 0) n++; }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                }
                return n;
            }
            catch (Exception __ex) { Note.Swallow(__ex); return 0; }
        }
    }
}
