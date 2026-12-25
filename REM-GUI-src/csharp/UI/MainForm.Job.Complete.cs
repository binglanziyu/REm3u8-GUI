// =====================================================================
//  UI\MainForm.Job.Complete.cs — MainForm 的任务收尾 / 自动补片 / 续传落盘分区（partial 拆分）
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
        /// <summary>
        /// 收尾。原来 Finish() 里的 WaitForExit(5000) 与 Dispose() 里的 Join(500)*2 全在 UI 线程
        /// 顺序执行，最坏冻结 6 秒以上；现改为每拍只推进一步、每步都不阻塞的阶段机（3.5）。
        /// </summary>
        private void CompleteJob()
        {
            JobRunner r = runner;
            if (r == null) return;

            // 阶段一 · 等进程真正退出：仍在跑就下一拍再来，不占着 UI 线程干等
            int code;
            if (!r.TryFinish(out code))
            {
                doneExitTicks++;
                // P3-4：窗口按任务规模自适应（后处理 / 大日志给得更宽），不再是一个死拍数
                if (doneExitTicks == ExitWaitTicksNow()) SetStatus("引擎仍在退出，请稍候", Theme.Orange);
                return;
            }
            doneExitTicks = 0;

            // 顺序很关键：必须先等进程真正退出、管道读完，再取队列。反过来的话等待期间
            // 管道里剩下的最后几行（往往就是真实错误原因）永远取不到（D11）
            bool killed = r.WasKilled;
            string name = currentName();

            // P2：混流收尾那一拍点暂停会命中 WasKilled——引擎其实已经正常退出、成品也已经落盘。
            // 按「已停止」记账会保留续传、把按钮翻成「继续」，用户一点就整段重下。
            // 判据：退出码 0 且成品已在，就以产物为准按完成收口，并留一行痕说明改判原因。
            if (killed && code == 0 && !cfg.SkipDownload && HasProduct(lastDir, name))
            {
                log.Warn(">> 停止信号到达时引擎已正常退出且成品已生成，本次按完成处理");
                killed = false;
            }

            // P1-9：产物等待窗口与重启退避都必须放在「置 Idle、清 runner」之前做判断——
            // 这两处都要早退重入，一旦放到收尾后半段，早退就把任务吊在半空（状态已 Idle 却没收尾）。
            // 引擎（含 ffmpeg 混流）落盘常晚于进程退出，产物未现时先等一轮而不是立刻判失败。
            bool hasProductNow = cfg.SkipDownload || HasProduct(lastDir, name);
            if (!killed && code == 0 && !cfg.SkipDownload && !hasProductNow)
            {
                if (fgProductWaitStart == DateTime.MinValue) fgProductWaitStart = DateTime.Now;
                if ((DateTime.Now - fgProductWaitStart).TotalMilliseconds < BgProductWaitMs)
                {
                    SetStatus("正在确认产物落盘…", Theme.Orange);
                    return;
                }
            }
            fgProductWaitStart = DateTime.MinValue;
            // P1-9：自动重启的退避窗口未到就先挂着，下一拍再来——
            // 「起来就挂、挂了立刻起」是重启风暴的典型形态，白烧带宽还刷屏
            bool failedNow = !killed && (code != 0 || !hasProductNow);
            if (failedNow && fgRestartCount > 0 && DateTime.Now < fgNextRestartAt)
            {
                SetStatus("自动重试等待中…", Theme.Orange);
                return;
            }

            // P1-1：读管道的线程若中途炸了，日志会静默断流；泵那边已留痕，这里必须让用户看见
            if (r.PumpError) log.Warn(">> 引擎输出读取曾中断，本任务日志可能不完整（详见内部异常记录）");
            // P1-3：先收掉输出消费线程，再自己取残行——否则收尾判定的那批行会被消费线程半路截走，
            // 先后顺序（保序渲染）也保证不了。StopDrain 只 join 一小会儿，消费线程一拍 20ms，基本瞬时。
            StopDrain(300);
            // P1-3：残余行先并进积压再整体渲染到底——失败判定依赖 HandleLines 里置的
            // sawJobFailed / 产物校验，这里必须冲到见底，不能只渲染一拍的量
            AppendJobLines(r.DrainBatch(0));
            FlushJobLinesAll();

            // 阶段二 · 读取线程收尾：改成看 IsAlive 轮询，超时窗口同样按日志体量自适应（P3-4）
            if (!r.OutputDrained && doneDrainTicks < DrainWaitTicksNow())
            {
                doneDrainTicks++;
                return;
            }
            doneDrainTicks = 0;
            int dropped = r.DroppedLines;
            r.Dispose();
            // 读取线程退出后仍可能有残余行落到队列里，补取必须做成有界轮询：
            // Dispose 是非阻塞的，泵线程可能比它更晚才退干净，那最后几行就会在「补取一次」之后
            // 才落到队列里，从此没人消费、也不进丢行统计。连续两轮取空才认为真见底。
            int tailQuiet = 0;
            int tailRounds = 0;
            while (tailRounds < 16)
            {
                tailRounds++;
                List<LineItem> tail = r.DrainBatch(0);
                if (tail == null || tail.Count == 0)
                {
                    tailQuiet++;
                    if (tailQuiet >= 2) break;
                    System.Threading.Thread.Sleep(50);
                    continue;
                }
                tailQuiet = 0;
                AppendJobLines(tail);
                FlushJobLinesAll();
            }
            // 收尾补取期间队列还可能继续溢出丢行，统计以最终值为准，别只报中途那一次
            if (r.DroppedLines > dropped) dropped = r.DroppedLines;
            runner = null;

            state = RunState.Idle;
            SyncEngineInUse();   // P1-6：前台收尾后这条不再占用引擎版本
            btnStart.Enabled = true;

            TimeSpan el = DateTime.Now - jobStart;

            // 失败判定 = 退出码非 0，或退出码 0 但日志里已出现引擎的失败信号
            // （坏片是「分片数量校验不通过」，合并/混流失败是「Mux failed / ERROR: Failed」，
            //   不拦的话会被当成“完成”并删掉续传文件与分片）
            // 先落一个局部判定再交给自动补片：TryAutoPatch 内部会把 sawJobFailed 清掉（补片是"重来一次"），
            // 清掉之后若补片自己也没救回来，这里就再也看不出这轮本该判失败，于是 code==0 被误判成功（D14）
            // 产物兜底校验：引擎换措辞后文本匹配会漏，“成功”却没生成任何产物的一律按失败处理
            // （仅解析不下载除外），防止误判成功后清掉续传与分片
            // P1-9：等待窗口已在前面处置，这里以同一份判定收口，不再重复探测磁盘。
            bool noProduct = !killed && !hasProductNow;
            // P1-9：成败以退出码为主——退出码 0 且产物在，就不再拿日志里的失败字样否决成品；
            // 那个信号降级为「可疑」，成功后保留续传与分片，由用户确认成品无误后自行清理。
            bool jobFailed = !killed && (code != 0 || noProduct);
            bool suspectOk = !jobFailed && !killed && code == 0 && sawJobFailed && !cfg.SkipDownload;
            if (jobFailed)
            {
                if (TryAutoPatch(code))
                {
                    log.FlushFile();
                    return;
                }
            }

            // 暂停/失败后续传可用：按钮翻成「继续」，点它直接接着下；成功分支随后收回「暂停」
            bool canResume = !string.IsNullOrEmpty(currentResumeFile) && File.Exists(currentResumeFile);
            resumeReady = canResume;

            // P3-5：收口结论先记在这个局部里，三个分支各自填写，最后统一入账
            string obsResult = "失败";

            if (killed)
            {
                if (cancelRequested)
                {
                    // 右键「取消任务」：续传信息作废，任务记失败并注明「已取消」，
                    // 但队列不跟着停——取消的只是这一条
                    cancelRequested = false;
                    obsResult = "已取消";
                    RemoveResume();
                    log.Warn(">> 已取消：" + name);
                    log.Dim(">> 续传信息已作废；已下的分片仍留在 .parts 目录，需要空间可手动清理");
                    SetStatus("已取消", Theme.Orange);
                    SetTitleState("■ 已取消");
                    FinishCurrentItem(false, "已取消");
                    queueHold = false;
                }
                else
                {
                    log.Warn(">> 已暂停：" + name + "   进度已保留，右键「继续下载」接着下");
                    obsResult = "已暂停";
                    SetStatus("已暂停", Theme.Orange);
                    SetTitleState("■ 已暂停");
                    // 暂停即停住队列：不自动跑下一条，等用户右键「继续下载」或点「开始下载」
                    MarkCurrentStopped();
                    ShowBanner("■  已暂停", name + "   ·   已下 " + prog.MainText + "   ·   右键任务选「继续下载」接着下", Theme.Orange, 6);
                    Native.FlashTaskbar(Handle, 3);
                }
            }
            else if (!jobFailed)
            {
                obsResult = suspectOk ? "完成(可疑)" : "完成";
                jobOk++;
                log.Ok(">> 完成：" + name + "  耗时 " + FormatDuration(el));
                SetStatus("完成：" + name, Theme.Green);
                if (suspectOk)
                {
                    // P1-9：可疑成功不清数据——续传文件与分片留一份，确认成品能正常播放后由用户自己清
                    log.Warn(">> 日志里出现过引擎报错字样，本次仍按完成处理；续传文件与分片暂不清理，确认成品可正常播放后可手动删除");
                }
                else
                {
                    RemoveResume();
                    PruneParts();
                    // 成功后没有可续传的东西：按钮收回「暂停」禁用态
                    resumeReady = false;
                }
                prog.Pct = 100;
                if (prog.Total > 0) prog.Done = prog.Total;   // 完成即 100%：分片计数同步拉齐，口径一致
                prog.Speed = "";                              // 完成后不该再挂着最后一帧的瞬时速率
                prog.Eta = "";
                jobPhase = JobPhase.Idle;                     // 收口即脱离阶段态，脉冲跟着停
                RefreshProgressUi();
                // 完成必须有存在感：进度条满格转绿 + 日志顶部整宽绿色横幅 + 任务栏按钮闪烁。
                // 横幅常驻（seconds=0）：切到别的窗口再回来，跑完这件事还在，直到点它或开始下一次任务
                lblStatus.Font = Theme.UiBold(9.5F);
                SetTitleState("✔ 下载完成");
                // 第 4 项：本次发生过顶替就必须在成功路径上留痕——画面会重复，不能只报"下载完成"
                if (patchTopUp > 0)
                {
                    log.Warn(">> 有损补齐：" + name + " 含 " + patchTopUp
                             + " 片顶替（画面可能重复）——成品可播放，被顶替处的画面会重复");
                }
                ShowBanner("✔  下载完成",
                    name + "   ·   " + FormatDuration(el) + "   ·   " + prog.MainText
                    + (patchTopUp > 0 ? "   ·   含 " + patchTopUp + " 片顶替（画面可能重复）" : "")
                    + "   ·   点此收起",
                    Theme.Green, 0);
                Native.FlashTaskbar(Handle, 4);
                log.Diag("进度收口 " + prog.Text, "Progress");
                FinishCurrentItem(true, "");
            }
            else
            {
                jobFail++;
                string why = code != 0 ? "退出码 " + code : (noProduct ? "未生成产物文件" : "引擎报错（见日志）");
                log.Err(">> 失败：" + name + "  " + why + "  耗时 " + FormatDuration(el));
                log.Dim(">> 续传文件已保留，点「继续」或拖进窗口即可续传");
                SetStatus("失败：" + why, Theme.Red);
                SetTitleState("✕ 下载失败");
                prog.Speed = "";
                prog.Eta = "";
                jobPhase = JobPhase.Idle;
                RefreshProgressUi();
                ShowBanner("✕  下载失败（" + why + "）",
                    name + "   ·   续传文件已保留，点「继续」接着下   ·   点此收起", Theme.Red, 0);
                Native.FlashTaskbar(Handle, 5);
                FinishCurrentItem(false, why);
            }

            if (dropped > 0)
                log.Warn(">> 本次共丢弃 " + dropped + " 行日志（输出过快，界面队列上限 20000 行），完整内容见日志文件");

            // P3-5：收口入账——耗时账本、退出码、丢行、重启次数一次写全，并顺带打一份对账表
            ObsEnd(obsFgId, obsResult, code, dropped, el,
                killed ? (cancelRequested ? "用户取消" : "用户暂停") : (jobFailed ? "见上方失败原因" : ""));

            log.Dim(">> 累计 成功 " + jobOk + " / 失败 " + jobFail);
            log.FlushFile();

            // 第 9 项：.bad 不留孤儿——无论成功还是失败，收尾都把隔离阶段留下的 *.bad 清干净，
            // 留证只保留在日志里（数量 + 名单由 SegmentPatcher 打点）。失败时缺片本就要重下，删掉不影响续传。
            if (!string.IsNullOrEmpty(lastTmp) && Directory.Exists(lastTmp))
                SegmentPatcher.ClearBadFiles(lastTmp, log);
        }

        /// <summary>
        /// 补片三阶段（第 1/7 项）：① 整轮续跑重下 → ② 坏片隔离（改名 .bad）后整轮再跑 → ③ 相邻顶替。
        /// 顺序不许颠倒：①② 都是无损的，救得回来就不该留重复画面；只有 ①② 用尽才允许 ③ 这条有损手段。
        /// 阶段推进走 PatchPlan.Next 这一条唯一真源，重跑次数由 fgRestartCount 单独记账。
        /// </summary>
        private bool TryAutoPatch(int code)
        {
            if (cfg == null || !cfg.AutoPatch) return false;
            if (patchStage == PatchStage.Done) return false;
            if (patchStage == PatchStage.Replace)
            {
                // ③ 顶替那一轮也跑过、续跑仍然失败：三阶段全部用尽，把结论交回常规失败口径
                patchStage = PatchStage.Done;
                log.Warn(">> 自动补片：三阶段已用尽（①整轮续跑重下 ②坏片隔离后整轮重跑 ③相邻顶替），仍有缺失，停止自动补片");
                return false;
            }

            // 鉴权/网络失效不是残片：补片只是拿同一条过期链接再撞一次 403，
            // 白等一轮 10 次重试（实测 15 秒）后报同样的错，还容易被误读成源站坏片。
            // 这里直接终止补片流程，把结论交回用户去换链接。
            if (sawAuthFailed)
            {
                sawAuthFailed = false;
                log.Warn(">> 自动补片跳过：本次失败是链接鉴权失效或已过期（HTTP 401/403，与预检同口径：请刷新 Cookie/Header 后重试），补片救不了链接本身的问题，请重新获取链接后再开始");
                return false;
            }

            if (string.IsNullOrEmpty(lastTmp) || !Directory.Exists(lastTmp))
            {
                log.Warn(">> 自动补片：本次没有可用的分片目录，跳过");
                return false;
            }

            string reason = sawJobFailed ? "引擎报错（坏片或合并失败）" : (code != 0 ? "退出码 " + code : "未生成产物文件");

            PatchStage next = PatchPlan.Next(patchStage);
            if (next == PatchStage.Done) return false;
            // 进入顶替的判据唯一：上一阶段必须确实是坏片隔离，不接受任何旁路
            if (next == PatchStage.Replace && !PatchPlan.AllowReplace(patchStage))
            {
                patchStage = PatchStage.Done;
                log.Warn(">> 自动补片：未经坏片隔离就想进入顶替，已拒绝并停止自动补片");
                return false;
            }

            patchStage = next;
            sawJobFailed = false;
            log.Warn(">> 自动补片 " + PatchPlan.StageNo(next) + "/3（" + reason + "）：" + PatchPlan.StageText(next));

            // ① 只重拉清单续跑，不改任何分片文件；②③ 要逐片开文件判定，下沉到线程池
            if (next == PatchStage.Resume) return RestartRun();

            StartPatchAsync(lastTmp, cfg.PatchPercent, PatchPlan.WorkOf(next));
            return true;
        }

        /// <summary>
        /// 用同一份参数续跑：引擎按临时目录续传，已存在的分片直接跳过、只补缺的，
        /// 齐了就进入合并。刻意不加 --skip-download（原因见 TryAutoPatch 上方注释）。
        /// </summary>
        private bool RestartRun()
        {
            try
            {
                // P1-9：次数预算 + 退避。补片本身已有 patchStage ≤2 的预算，这里再记一个独立计数，
                // 供收尾判定做退避等待（退避窗口内不收尾、不重启，下一拍再看）。
                if (fgRestartCount >= BgMaxAutoRestart)
                {
                    log.Warn(">> 自动重启已达 " + BgMaxAutoRestart + " 次上限，不再自动重试");
                    return false;
                }
                fgRestartCount++;
                ObsRestart(obsFgId, "前台自动重启（补片续跑）");
                fgNextRestartAt = DateTime.Now.AddMilliseconds(BgRestartBackoffMs * fgRestartCount);
                // P0-7：起跑后名字框已经腾空，不能再靠「补进输入框」把上次的名字带给续跑
                //（那会顺手污染用户为下一条输入的名字）。改成显式透传上次的实际落盘名。
                fgRestarting = true;
                BeginRun(null, lastUrl, lastDir, lastExe, lastFF, lastTmp, lastName);
                return runner != null;
            }
            catch (Exception ex)
            {
                log.Err(">> 自动补片启动失败：" + ex.Message);
                return false;
            }
        }

        private string WriteResume(BuiltArgs args, string resumeTmp)
        {
            try
            {
                JVal j = JVal.NewObj();
                j.Set("app", "REM-GUI");
                j.Set("url", args.Url);
                j.Set("saveDir", args.SaveDir);
                j.Set("name", args.SaveName);
                j.Set("tmp", args.TmpDir);
                j.Set("created", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                // P0-1 根治：续传文件也带任务 Id 后缀（<名字>.<id8>.resume.json），
                // 同名任务各写各的，不再互相覆盖。旧版 <名字>.resume.json 顺手清掉，
                // 否则同一任务会同时存在两份 resume，拖入时会重复入队。
                string path = Path.Combine(args.SaveDir,
                    TmpGuard.NameWithId(args.SaveName, args.TaskId) + ".resume.json");
                File.WriteAllText(path, j.ToJson(), new UTF8Encoding(false));
                string legacy = Path.Combine(args.SaveDir, args.SaveName + ".resume.json");
                if (!string.Equals(legacy, path, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (File.Exists(legacy))
                        {
                            File.Delete(legacy);
                            log.Dim(">> 旧版续传文件已被带 Id 的新文件取代：" + legacy);
                        }
                    }
                    catch (Exception __lex) { Note.Swallow(__lex); }
                }
                return path;
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                return "";
            }
        }

        private void RemoveResume()
        {
            try
            {
                if (!string.IsNullOrEmpty(currentResumeFile) && File.Exists(currentResumeFile))
                {
                    File.Delete(currentResumeFile);
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            currentResumeFile = "";
        }

        /// <summary>
        /// 成功后只留成品：本次任务的临时分片树（含 raw.m3u8 等辅助文件）整树删除，
        /// 混流成功后残留的同名分离轨文件一并清掉；.parts 根目录只在空了时才动，不碰其它任务的分片。
        /// </summary>
        private void PruneParts()
        {
            try
            {
                if (currentArgs == null) return;
                string nameDir = currentArgs.TmpDir;
                // P1-1 二次把关：递归删除前再验一次归属。arg 值来自 resume 时即便 Build 已拦过，
                // 这里再算一遍也几乎零成本，彻底杜绝「删错目录」这种不可逆后果。
                if (!string.IsNullOrEmpty(nameDir) && Directory.Exists(nameDir)
                    && !TmpGuard.Owned(currentArgs.SaveDir, currentArgs.SaveName, nameDir))
                {
                    log.Diag("跳过分片清理：临时目录不属于本次任务 " + nameDir, "PruneParts");
                    nameDir = "";
                }
                if (!string.IsNullOrEmpty(nameDir) && Directory.Exists(nameDir))
                {
                    try { Directory.Delete(nameDir, true); }
                    catch (Exception ex) { log.Diag("清理分片目录失败：" + ex.Message, "PruneParts"); }
                }
                string parts = Path.Combine(currentArgs.SaveDir, ".parts");
                if (Directory.Exists(parts))
                {
                    string[] left = Directory.GetFileSystemEntries(parts);
                    if (left.Length == 0) Fs.TryDeleteDir(parts);
                }
                // 本任务名下所有续传文件也一并清掉：RemoveResume() 只删本次运行写成的那一份，
                // 暂停/取消/换 Id 重开留下的同名 *.resume.json 会一直躺在保存目录里，
                // 表现为「已经下载完了还提示有未完成任务、拖进去又要续传」
                List<string> stale = TmpGuard.PruneResumeFiles(currentArgs.SaveDir, currentArgs.SaveName);
                for (int i = 0; i < stale.Count; i++)
                {
                    log.Dim(">> 已清理续传文件残留：" + Path.GetFileName(stale[i]));
                }
                PruneTracks(currentArgs.SaveDir, currentArgs.SaveName);
            }
            catch (Exception ex)
            {
                log.Diag("清理分片目录失败：" + ex.Message, "PruneParts");
            }
        }

        /// <summary>混流成功（成品 mp4 在）后，把同名的分离轨中间文件连带删掉；
        /// 没有 mp4 就不动——此时轨文件本身就是成品。</summary>
        private void PruneTracks(string dir, string name)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return;
                string mp4 = Path.Combine(dir, name + ".mp4");
                if (!File.Exists(mp4)) return;
                string[] exts = { ".m4s", ".m4a", ".ts", ".aac", ".mp3" };
                for (int i = 0; i < exts.Length; i++)
                {
                    string p = Path.Combine(dir, name + exts[i]);
                    try { if (File.Exists(p)) File.Delete(p); }
                    catch (Exception ex) { log.Diag("清理轨文件失败 " + exts[i] + "：" + ex.Message, "PruneParts"); }
                }
            }
            catch (Exception ex) { Note.Swallow(ex); }
        }

        /// <summary>产物兜底校验：保存目录里至少有一个与任务同名、非辅助扩展名、非空的文件。</summary>
        private static bool HasProduct(string dir, string name)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return true;   // 名字算不出时不拦，交给退出码判定
                if (!Directory.Exists(dir)) return false;
                string[] files = Directory.GetFiles(dir);
                for (int i = 0; i < files.Length; i++)
                {
                    if (!string.Equals(Path.GetFileNameWithoutExtension(files[i]), name, StringComparison.OrdinalIgnoreCase)) continue;
                    string ext = Path.GetExtension(files[i]).ToLowerInvariant();
                    if (ext == ".json" || ext == ".m3u8" || ext == ".mpd" || ext == ".log" || ext == ".txt" || ext == ".tmp") continue;
                    if (new FileInfo(files[i]).Length > 0) return true;
                }
                return false;
            }
            catch (Exception __ex) { Note.Swallow(__ex); return true; }   // 查不动就不拦，避免误伤
        }
    }
}
