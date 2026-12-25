using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Rem.Core;
using Rem.Engine;
using Rem.Services;

namespace Rem.UI
{
    /// <summary>
    /// 并行下载槽（多任务同时下载）。
    ///
    /// 设计取舍：前台那条链路（currentItem + runner + 预检 + 自动补片 + 横幅）逻辑非常重，
    /// 直接把它复制成 N 份会同时放大状态机面积和回归风险。这里改成「前台 1 条 + 后台 N 条」：
    /// - 前台：仍然是老链路，预检 / 自动补片 / 续传探测 / 进度横幅全保留，永远是队列里的第一条；
    /// - 后台：「起跑 → 收行 → 判定 → 坏片补片 → 收尾」闭环。补片与前台同口径
    ///   （1/2 重新拉清单、保留已下载分片只补缺的；2/2 用相邻分片顶替后再合并），
    ///   状态机挂在每条槽自己身上，互不串台；补片也救不回来时才判失败并把原因写进 ErrDetail。
    /// 这样 MaxParallel=1 时行为与老版本完全一致，>1 时才多出后台槽。
    /// </summary>
    public sealed partial class MainForm
    {
        private sealed class BgSlot
        {
            public JobItem Item;
            public JobRunner Runner;
            public readonly Progress Prog = new Progress();
            public BuiltArgs Args;
            public string ResumeFile = "";
            public string LogPath = "";   // 这条并行任务的引擎日志，失败时用来抓详细报错
            public DateTime Start = DateTime.MinValue;
            public bool Stopping;     // 用户点了「暂停」
            public bool Cancelling;   // 用户点了「取消」
            public int Seq;
            public string LastErr = "";
            public readonly List<string> Tail = new List<string>();
            // 补片阶段机（每条槽独立，第 7 项：只表达阶段，重跑次数由 RestartCount 单独记账）
            public Rem.Services.PatchStage PatchStage = Rem.Services.PatchStage.Idle;
            public int PatchTopUp;    // 本任务累计顶替片数（第 4 项：成功横幅要标注"含 N 片顶替"）
            public bool PatchBusy;    // 补片正在线程池上跑（P1-2）：期间槽位继续占用，不再收尾、不再起新补片
            public bool SawFail;      // 引擎吐过失败信号（exit=0 也会出现，只看退出码会误判成功）
            public bool AuthFailed;   // 链接鉴权失效：补片救不了链接，直接跳过状态机
            public string Exe = "";   // 本条槽使用的引擎 exe（P1-6：安装时不许回收这棵目录）

            // ---- P1-9：收尾判定所需的槽位状态 ----
            public bool CodeReady;    // 退出码已领到（TryFinish 只能领一次，重入收尾必须靠缓存）
            public int Code;          // 缓存的退出码
            public DateTime ProductWaitStart = DateTime.MinValue;  // 产物等待窗口起点
            public int RestartCount;  // 已自动重启次数（次数预算）
            public DateTime NextRestartAt = DateTime.MinValue;     // 退避到期时间
            public bool WarnedPump;   // 输出中断告警只打一次（收尾会因等待窗口重入）
        }

        private readonly List<BgSlot> bgSlots = new List<BgSlot>();
        private int bgSeq = 0;

        // P1-9：收尾窗口与自动重启的三条闸门。
        // 早前 FinishBg 一看到产物为空就判失败并立刻补片重启，而引擎把混流输出交给 ffmpeg 后
        // 可能比进程退出晚几百毫秒到数秒才写完文件，于是"成品明明生成了却被判失败、还重下一遍"。
        private const int BgProductWaitMs = 4000;      // 退出码 0 但产物未现时的等待窗口
        private const int BgMaxAutoRestart = 3;        // 单槽自动重启次数上限（防重启风暴）
        private const int BgRestartBackoffMs = 1500;   // 重启退避基数，按已重启次数线性递增
        // P0-1 止血：撞名提示的节流水位（同一个「目录+名字」只提示一次，tick 每拍都会重试推进队列）
        private string lastBusyKey = "";
        // 详情面板在没选中任务时显示"最近一次任务的命令行"
        private string lastCmdText = "";

        /// <summary>同时下载上限（jobs.json 的 maxParallel，1~4）</summary>
        private int MaxParallel
        {
            get { return store == null ? 1 : Math.Max(1, Math.Min(4, store.MaxParallel)); }
        }

        /// <summary>
        /// 当前占着并发名额的条数：后台槽 + 前台那一条。
        /// 前台按「state 是 Running/Precheck」或「currentItem 还标着 Running」计一次——
        /// 收尾到 state 复位之间有个短窗口，这期间不占名额就会被同一拍再起跑一条（P3-6 注释对齐实现）。
        /// </summary>
        private int RunningCount
        {
            get
            {
                int n = bgSlots.Count;
                if (state == RunState.Running || state == RunState.Precheck) n++;
                else if (currentItem != null && currentItem.IsRunning) n++;
                return n;
            }
        }

        private BgSlot SlotOf(JobItem it)
        {
            if (it == null) return null;
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s != null && s.Item == it) return s;
            }
            return null;
        }

        private bool IsInBackground(JobItem it)
        {
            return SlotOf(it) != null;
        }

        /// <summary>
        /// 任务是否正被某个槽占着（P1-10）：JobStore 裁剪/删除前问这一句，
        /// 避免「槽还活着、JobItem 已被移出列表」的孤儿任务（收尾时回查不到，状态永远停在 Running）。
        /// </summary>
        private bool ItemBusy(JobItem it)
        {
            if (it == null) return false;
            if (it.IsActive) return true;
            if (SlotOf(it) != null) return true;
            if (currentItem == it && (state == RunState.Running || state == RunState.Precheck)) return true;
            return it.IsRunning;
        }

        /// <summary>
        /// 全局并发预算（P0-5）：把「并行条数 × 单任务线程数 ≤ 64」这条约束落到实际下发值。
        /// 槽位数取本进程真实并行度（MaxParallel），单任务线程数由 ArgBuilder.EffectiveThreads 收敛，
        /// 所有起跑路径（前台 / 并行槽 / 补片续跑 / 参数预览）都走同一个函数，不会再各算各的。
        /// </summary>
        private int ThreadBudget(int slots)
        {
            AppConfig snap = cfg;
            return ArgBuilder.EffectiveThreads(snap, slots < 1 ? 1 : slots);
        }

        /// <summary>
        /// 把「此刻正在使用的引擎版本」同步给 EngineManager（P1-6）。
        /// UI 线程算好整表一次替换，后台安装线程只做只读判定；安装新版本回收旧版本时，
        /// 在跑任务用的那棵目录会被跳过，避免运行中的引擎中途丢掉 DLL/脚本依赖。
        /// </summary>
        private void SyncEngineInUse()
        {
            List<string> cur = new List<string>();
            if (state == RunState.Running && lastExe != null && lastExe.Length > 0) cur.Add(lastExe);
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s != null && s.Exe != null && s.Exe.Length > 0) cur.Add(s.Exe);
            }
            EngineManager.SetInUse(cur);
        }

        /// <summary>落盘身份的归一化键：保存目录 + 实际任务名（大小写不敏感，Windows 语义）。</summary>
        private static string OutputKey(string dir, string name)
        {
            string d = string.IsNullOrEmpty(dir) ? "" : dir.TrimEnd('\\', '/').ToLowerInvariant();
            string n = string.IsNullOrEmpty(name) ? "" : name.Trim().ToLowerInvariant();
            return d + "|" + n;
        }

        /// <summary>
        /// 这条任务的落盘身份是否已被本进程内另一条正在下载的任务占住（P0-1 止血）。
        /// .parts\&lt;名字&gt; / 产物 / &lt;名字&gt;.resume.json 全都只按任务名派生，同名两条并行会互相覆盖分片、
        /// 互相顶替补片、互相删掉续传文件。这里只判「本进程内的活任务」（后台槽 + 前台那条）：
        /// 磁盘上已存在的同名产物由 ArgBuilder.UniqueName 负责改名，不在这里拦，
        /// 否则残片目录还留着的老任务会被永久卡在队列里出不去。
        /// </summary>
        private bool OutputBusy(JobItem self, string dir, string name)
        {
            string key = OutputKey(dir, name);
            for (int i = 0; i < bgSlots.Count; i++)
            {
                BgSlot s = bgSlots[i];
                if (s == null || s.Item == self || s.Args == null) continue;
                if (OutputKey(s.Args.SaveDir, s.Args.SaveName) == key) return true;
            }
            JobItem cur = currentItem;
            if (cur != null && cur != self && (state == RunState.Running || state == RunState.Precheck))
            {
                if (OutputKey(cur.Dir, cur.Name) == key) return true;
            }
            return false;
        }

        /// <summary>撞名只提示一次：队列每拍都会重试推进，不节流会把日志和状态栏刷屏。</summary>
        private void WarnOutputBusy(JobItem it, string dir, string name)
        {
            string key = OutputKey(dir, name);
            if (key == lastBusyKey) return;
            lastBusyKey = key;
            log.Warn(">> 并行冲突：" + dir + " 下已有同名任务在下载（" + name + "），"
                + (it == null ? "这条" : it.DisplayName) + " 先留在队列，等它跑完再起跑");
            SetStatus("同名任务正在下载，这条留在队列", Theme.Orange);
        }

        /// <summary>把一条队列项放进后台槽起跑。resumeTmp 非空表示接着残片下。</summary>
        private bool StartBg(JobItem it, string resumeTmp)
        {
            if (it == null || store == null) return false;
            if (string.IsNullOrEmpty(it.Url))
            {
                FailItem(it, "链接为空");
                return false;
            }
            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                FailItem(it, "引擎缺失");
                queueHold = true;
                return false;
            }
            string ff = AppPaths.FindTool(AppPaths.FFmpegName);
            string dir = it.Dir;
            if (string.IsNullOrEmpty(dir)) dir = DefaultSaveDir();
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Rem.Core.Note.Swallow("Job.Slots:创建保存目录失败", ex);
                FailItem(it, "保存目录不可写：" + ex.Message);
                return false;
            }

            // P0-1 止血：起跑前先抢「保存目录 + 实际任务名」这个落盘身份。
            // 名字用 ArgBuilder.ResolveName 预解析（与下面的 Build 同一口径），一旦被别的活任务占着就不起跑：
            // 直接回队列等下一拍，绝不让两条同名任务同时写同一个 .parts 目录。
            // 本批只做这层止血，落盘路径里加任务 ID 后缀（彻底消除同名）留到阶段 2。
            string claimName = ArgBuilder.ResolveName(dir, it.Name, it.Url, !string.IsNullOrEmpty(resumeTmp));
            if (OutputBusy(it, dir, claimName))
            {
                WarnOutputBusy(it, dir, claimName);
                return false;
            }

            bgSeq++;
            string reLog = Path.Combine(AppPaths.LogDir,
                "re_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_bg" + bgSeq + ".log");

            // P0-2：并行槽同样只拿起跑瞬间的配置快照，之后用户改设置不影响这条已在跑的任务
            AppConfig snap = ConfigSnapshot();
            // P0-1 根治：落盘身份带上任务 Id（.parts\名字.id8），同名任务被放行也不会互相覆盖残片
            string taskId = it.Id == null ? "" : it.Id;
            // P0-5：并行条数按本轮真实并行度算，总连接数受全局预算约束
            int slots = MaxParallel;

            BuiltArgs args;
            JobRunner r = new JobRunner();
            try
            {
                args = ArgBuilder.Build(snap, it.Url, dir, it.Name, exe, ff, reLog, resumeTmp, "", taskId, slots);
                if (args.TmpRejected.Length > 0)
                    log.Dim(">> 并行任务临时目录不属于本任务，已从头下载：" + args.TmpRejected);
                if (!r.Start(exe, args, dir, null))
                {
                    r.Dispose();
                    FailItem(it, "引擎启动失败");
                    return false;
                }
            }
            catch (Exception ex)
            {
                try { r.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                FailItem(it, "启动失败：" + ex.Message);
                return false;
            }

            BgSlot s = new BgSlot();
            s.Item = it;
            s.Runner = r;
            s.Args = args;
            s.Seq = bgSeq;
            s.Start = DateTime.Now;
            s.ResumeFile = WriteResume(args, resumeTmp);
            s.LogPath = reLog;
            s.Exe = exe;
            bgSlots.Add(s);
            // P3-5：并行任务开口入账（槽位序号即账本泳道）
            ObsStart(it.Id, args.SaveName, "并行#" + s.Seq);
            SyncEngineInUse();   // P1-6：这条槽用到的引擎版本立即进黑名单

            it.State = JobState.Running;
            it.Name = args.SaveName;
            it.Dir = dir;
            it.Pct = 0;
            it.Speed = "";
            it.Err = "";
            it.ErrDetail = "";
            it.Post = false;
            it.Phase = 0;
            it.Finished = DateTime.MinValue;

            log.Info(">> 并行任务 #" + s.Seq + " 开始：" + args.SaveName
                + "（同时 " + RunningCount + "/" + MaxParallel + " 条）");
            log.Dim(">> " + MaskPreview(args.CommandLine));
            RefreshQueue();
            SaveJobsDebounced();
            RefreshDetail();
            return true;
        }

        /// <summary>每拍调用：收后台日志、刷进度、收尾</summary>
        private void TickBg()
        {
            if (bgSlots.Count == 0) return;
            bool changed = false;
            for (int i = bgSlots.Count - 1; i >= 0; i--)
            {
                BgSlot s = bgSlots[i];
                JobRunner r = s.Runner;
                if (r == null)
                {
                    bgSlots.RemoveAt(i);
                    changed = true;
                    continue;
                }
                try
                {
                    // P1-3：每拍每个后台槽最多收 300 行（早前是整个队列一次收完），
                    // 两个并行任务同时刷进度时，一拍里的行数就不再无上界，界面不会被拖死
                    List<LineItem> lines = r.DrainBatch(300);
                    if (lines != null && lines.Count > 0)
                    {
                        for (int k = 0; k < lines.Count; k++)
                        {
                            LineItem li = lines[k];
                            if (li == null) continue;
                            string speed;
                            s.Prog.Feed(li.Text, out speed);
                            PushTail(s, li.Text);
                            string tag = "[并行" + s.Seq + "] ";
                            if (li.IsErr) log.Warn(tag + li.Text);
                            else log.Dim(tag + li.Text);
                        }
                    }
                    if (s.Item != null && s.Item.IsRunning)
                    {
                        s.Item.Pct = s.Prog.PercentInt;
                        s.Item.Speed = s.Prog.Speed;
                        changed = true;
                    }
                    if (!r.HasExited) continue;
                    // P1-9：退出码只领一次并缓存在槽位上。产物等待窗口 / 重启退避期间 FinishBg 会
                    // 返回 false 让槽位继续占用，下一拍重入时 TryFinish 已经领不到了，必须用缓存值。
                    if (!s.CodeReady)
                    {
                        int got;
                        if (!r.TryFinish(out got)) continue;
                        s.Code = got;
                        s.CodeReady = true;
                    }
                    // 返回 false = 坏片补片已把这槽重新起跑，或产物等待窗口/重启退避未到，槽位继续占用
                    if (!FinishBg(s, s.Code)) continue;
                }
                catch (Exception ex)
                {
                    log.Err(">> 并行任务异常：" + ex.Message);
                    try { if (s.Runner != null) s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                    s.Runner = null;
                    if (s.Item != null)
                    {
                        s.Item.Err = "并行任务异常";
                        s.Item.ErrDetail = ex.Message;
                        FailItem(s.Item, "并行任务异常：" + ex.Message);
                    }
                }
                bgSlots.RemoveAt(i);
                changed = true;
            }
            if (changed)
            {
                SyncEngineInUse();   // P1-6：槽位走了，它用的引擎版本才能从黑名单里退出
                RefreshQueue();
                SaveJobsDebounced();
                RefreshDetail();
                TryAdvanceQueue();
            }
        }

        private void PushTail(BgSlot s, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            // 只留"像错误"的和最后几行，详情面板够看就行，别把 2 万行日志复制进 jobs.json
            string t = text.Trim();
            bool looksErr = t.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0
                || t.IndexOf("错误", StringComparison.Ordinal) >= 0
                || t.IndexOf("失败", StringComparison.Ordinal) >= 0;
            s.Tail.Add(t);
            if (s.Tail.Count > 40) s.Tail.RemoveAt(0);
            if (looksErr) s.LastErr = t;

            // 失败信号与前台同口径下沉在 FailSignals：引擎对坏片/合并失败一律返回 exit=0，
            // 只看退出码会把该补片的任务判成成功、连带删掉续传与分片
            if (s.AuthFailed) return;
            if (LooksLikeAuthFailure(t)) { s.AuthFailed = true; return; }
            if (LooksLikeEngineFailure(t)) s.SawFail = true;
        }

        /// <summary>收尾；返回 false 表示坏片补片已把这条任务重新起跑，槽位继续占用。</summary>
        private bool FinishBg(BgSlot s, int code)
        {
            JobItem it = s.Item;
            if (it == null || store == null) return true;
            // P1-2：补片还在线程池上跑，这一拍不收尾——返回 false 让槽位继续占用，
            // 补片回调（FinishPatchBg）成功会重启引擎、失败会解除忙标记，下一拍再走常规失败分支
            if (s.PatchBusy) return false;
            // P1-1：并行槽的管道读取中断也要交代一句，否则这条任务的日志缺行没人知道。
            // P1-9：收尾可能因为产物等待窗口重入多次，这条告警只在领到退出码那一拍打一次。
            if (!s.WarnedPump)
            {
                s.WarnedPump = true;
                if (s.Runner != null && s.Runner.PumpError)
                    log.Warn(">> 并行任务 #" + s.Seq + " 引擎输出读取曾中断，日志可能不完整（详见内部异常记录）");
            }

            TimeSpan el = DateTime.Now - s.Start;
            if (el.TotalSeconds < 0) el = TimeSpan.Zero;
            bool killed = s.Runner != null && s.Runner.WasKilled;
            string product = FindProduct(it);
            // P2：混流收尾那一拍点暂停会命中 WasKilled——引擎其实已经正常退出、成品也已经落盘。
            // 按「已停止」记账会让用户以为没下完（续传和分片都留着），事后还得手工收拾。
            // 判据：退出码 0 且成品已在，就以产物为准按完成收口，并留一行痕说明改判原因。
            if (killed && code == 0 && product.Length > 0)
            {
                log.Warn(">> 并行任务 #" + s.Seq + " 停止信号到达时引擎已正常退出且成品已生成，按完成处理");
                killed = false;
            }
            // 只解析不下载（SkipDownload）时本来就不该有产物，不能按"未生成产物"判失败
            bool skipDownload = cfg != null && cfg.SkipDownload;

            // P1-9：退出码为 0、没被杀、没取消，但混流产物还没落盘——给一个等待窗口再下结论。
            // 引擎（含 ffmpeg 混流）落盘常常比进程退出晚几百毫秒到数秒，早前这里立即判"未生成产物"，
            // 紧接着自动补片重启，把已经成功的结果又重下一遍，还可能是连着重启好几轮。
            if (!killed && !s.Cancelling && code == 0 && !skipDownload && product.Length == 0)
            {
                if (s.ProductWaitStart == DateTime.MinValue) s.ProductWaitStart = DateTime.Now;
                double waited = (DateTime.Now - s.ProductWaitStart).TotalMilliseconds;
                if (waited < BgProductWaitMs)
                {
                    // 窗口内不收尾也不判失败：槽位继续占用，下一拍再扫一眼产物
                    return false;
                }
                product = FindProduct(it);   // 窗口结束后再扫一次，作为最终结论
            }

            bool noProduct = !killed && !skipDownload && product.Length == 0;
            // P1-9：成败以退出码为主。退出码 0 且没被打断时，只有"该有产物却没有"才算失败；
            // 引擎日志里的失败字样（SawFail）只用于解释失败原因，不再单独否决一个 exit=0 的成品——
            // 混流阶段偶发的一行 fail 曾让已经生成好的成品被判失败并触发重下。
            bool jobFailed = !killed && !s.Cancelling && (code != 0 || noProduct);
            bool ok = !killed && !s.Cancelling && code == 0 && !jobFailed
                      && (product.Length > 0 || skipDownload);

            it.Speed = "";
            it.Post = false;
            it.Finished = DateTime.Now;

            if (ok)
            {
                it.State = JobState.Done;
                it.Pct = 100;
                it.Path = product;
                it.Err = "";
                it.ErrDetail = "";
                try
                {
                    FileInfo fi = new FileInfo(product);
                    if (fi.Exists) it.Size = fi.Length;
                }
                catch (Exception __ex) { Note.Swallow(__ex); }
                log.Ok(">> 并行完成 #" + s.Seq + "：" + it.DisplayName + "  耗时 " + FormatDuration(el));
                SetStatus("并行完成：" + it.DisplayName, Theme.Green);
            }
            else if (s.Cancelling)
            {
                it.State = JobState.Fail;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = "已取消";
                it.ErrDetail = BuildTail(s, "用户取消了这条任务");
                RemoveResumeFile(s.ResumeFile);
                log.Warn(">> 并行取消 #" + s.Seq + "：" + it.DisplayName);
                SetStatus("已取消：" + it.DisplayName, Theme.Orange);
            }
            else if (killed && s.Stopping)
            {
                it.State = JobState.Stopped;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = "已暂停（右键「继续」接着下）";
                it.ErrDetail = "";
                log.Warn(">> 并行暂停 #" + s.Seq + "：" + it.DisplayName + "  进度已保留，右键「继续」接着下");
                SetStatus("已暂停：" + it.DisplayName, Theme.Orange);
            }
            else
            {
                string why;
                if (code != 0) why = "退出码 " + code;
                else if (noProduct) why = s.SawFail ? "未生成产物文件（引擎报坏片或合并失败）" : "未生成产物文件";
                else why = "引擎报错（坏片或合并失败）";

                // P1-9：自动重启退避窗口未到，先别急着重启——把槽位占着等下一拍再试，
                // 避免"引擎一起来就挂、挂了立刻再起"的紧密循环把 CPU 和源站都拖死
                if (s.RestartCount > 0 && DateTime.Now < s.NextRestartAt)
                    return false;

                // P1-9：重启预算用尽时把原因写进失败详情，用户才知道不是程序不肯再试
                if (s.RestartCount >= BgMaxAutoRestart)
                    why = why + "（已自动重启 " + s.RestartCount + " 次仍未成功，不再自动重试）";

                // 先补片再判死：补片是"重来一次"，能救回来就不该让用户右键「继续下载」自己动手
                if (TryPatchBg(s, why))
                {
                    // 槽位继续占用：已经把这条任务重新起跑了
                    return false;
                }
                it.State = JobState.Fail;
                it.Pct = Math.Max(0, s.Prog.PercentInt);
                it.Err = why;
                it.ErrDetail = MergeDetail(ReadErrTail(s.LogPath, 16), BuildTail(s, why));
                log.Err(">> 并行失败 #" + s.Seq + "：" + it.DisplayName + "  " + why + "  耗时 " + FormatDuration(el));
                SetStatus("并行失败：" + why, Theme.Red);
            }

            // P3-5：收口入账——并行任务的耗时账本、退出码、丢行、重启次数一次写全
            if (it != null)
            {
                string laneRes = ok ? "完成"
                    : (s.Cancelling ? "已取消" : ((killed && s.Stopping) ? "已暂停" : "失败"));
                long laneDrop = 0;
                if (s.Runner != null)
                {
                    try { laneDrop = s.Runner.DroppedLines; }
                    catch (Exception __dx) { Note.Swallow(__dx); }
                }
                ObsEnd(it.Id, laneRes, code, laneDrop, el,
                    ok ? "" : (it.Err == null ? "" : it.Err));
            }

            if (s.Runner != null) { try { s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); } s.Runner = null; }

            // 第 9 项：与前台收尾（MainForm.Job.Complete.cs 的 ClearBadFiles）同口径——
            // 并行槽收尾也要清掉分片目录里的 *.bad 留证，否则任务结束后目录里会留一堆
            // <idx>.ext.bad 孤儿。清不掉只吞掉异常，不影响这条任务的成败结论。
            try
            {
                string bgTmp = (s.Args == null) ? "" : s.Args.TmpDir;
                if (!string.IsNullOrEmpty(bgTmp) && Directory.Exists(bgTmp))
                    SegmentPatcher.ClearBadFiles(bgTmp, log);
            }
            catch (Exception __bx) { Note.Swallow(__bx); }

            s.Item = it;
            RefreshQueue();
            MarkJobsDirtyUrgent();
            RefreshDetail();
            return true;
        }

        /// <summary>
        /// 并行槽的自动补片，与前台 TryAutoPatch 同口径：状态机存在槽位上，每条任务互不串台。
        /// 1/2 → 同一份参数续跑（引擎按临时目录只补缺的分片，刻意不加 --skip-download：
        /// 本机引擎下它会静默假成功，等于没补）；2/2 → 用前后相邻分片顶替掉残片后再合并。
        /// 返回 true 表示补片已重新起跑。
        /// </summary>
        private bool TryPatchBg(BgSlot s, string reason)
        {
            if (cfg == null || !cfg.AutoPatch) return false;
            if (s.PatchStage == PatchStage.Done) return false;
            if (s.PatchStage == PatchStage.Replace)
            {
                // ③ 顶替那一轮也跑过、续跑仍然失败：三阶段全部用尽，交回常规失败口径
                s.PatchStage = PatchStage.Done;
                log.Warn(">> 并行补片 #" + s.Seq + "：三阶段已用尽（①整轮续跑重下 ②坏片隔离后整轮重跑 ③相邻顶替），仍有缺失，停止自动补片");
                return false;
            }

            // P1-9：自动重启次数预算。补片只在"引擎已经挂了"之后触发，预算不封顶时
            // 一条源站已失效的链接会被无限重启——越失败越费资源，还刷满日志。
            if (s.RestartCount >= BgMaxAutoRestart)
            {
                log.Warn(">> 并行补片 #" + s.Seq + " 跳过：已自动重启 " + s.RestartCount + " 次，达到上限，停止自动重试");
                return false;
            }

            // 鉴权/网络失效不是残片：补片只会拿同一条过期链接再撞一次 403，
            // 白等一轮重试后报同样的错，还容易被误读成源站坏片
            if (s.AuthFailed)
            {
                s.AuthFailed = false;
                log.Warn(">> 并行补片 #" + s.Seq + " 跳过：链接鉴权失效或已过期（HTTP 401/403），补片救不了链接本身的问题，请刷新 Cookie/Header 后重新开始");
                return false;
            }

            string tmp = s.Args == null ? "" : s.Args.TmpDir;
            if (string.IsNullOrEmpty(tmp) || !Directory.Exists(tmp))
            {
                log.Dim(">> 并行补片 #" + s.Seq + "：没有可用的分片目录，跳过");
                return false;
            }

            PatchStage next = PatchPlan.Next(s.PatchStage);
            if (next == PatchStage.Done) return false;
            // 进入顶替的判据唯一：上一阶段必须确实是坏片隔离
            if (next == PatchStage.Replace && !PatchPlan.AllowReplace(s.PatchStage))
            {
                s.PatchStage = PatchStage.Done;
                log.Warn(">> 并行补片 #" + s.Seq + "：未经坏片隔离就想进入顶替，已拒绝并停止自动补片");
                return false;
            }

            s.PatchStage = next;
            s.SawFail = false;
            log.Warn(">> 并行补片 " + PatchPlan.StageNo(next) + "/3 #" + s.Seq + "（" + reason + "）："
                     + PatchPlan.StageText(next));

            // ① 只重拉清单续跑，不动任何分片文件；②③ 要逐片开文件判定，下沉到线程池
            if (next == PatchStage.Resume) return RestartBg(s);

            // P1-2：逐片判坏/顶替是秒级磁盘活儿，结论由 FinishPatchBg 回投收尾。
            // 这里返回 true 表示"槽位继续占用"，与同步实现的契约一致。
            StartPatchBg(s, tmp, cfg.PatchPercent, PatchPlan.WorkOf(next));
            return true;
        }

        /// <summary>
        /// 补片续跑：复用同一槽位与同一份参数（url / 目录 / 名字 / 临时分片目录），
        /// 只把引擎重新起跑，日志换新文件、补片状态机保留。不占用新的并发额度。
        /// </summary>
        private bool RestartBg(BgSlot s)
        {
            JobItem it = s.Item;
            if (it == null) return false;

            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                log.Err(">> 并行补片 #" + s.Seq + " 启动失败：未找到引擎");
                return false;
            }
            string ff = AppPaths.FindTool(AppPaths.FFmpegName);
            string dir = it.Dir;
            if (string.IsNullOrEmpty(dir)) dir = DefaultSaveDir();
            string tmp = s.Args == null ? "" : s.Args.TmpDir;

            if (s.Runner != null)
            {
                try { s.Runner.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                s.Runner = null;
            }

            bgSeq++;
            string reLog = Path.Combine(AppPaths.LogDir,
                "re_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_bg" + bgSeq + ".log");

            BuiltArgs args;
            JobRunner r = new JobRunner();
            try
            {
                // 补片沿用本条槽自己的任务 Id 与配置快照：tmp 校验口径必须与首次起跑完全一致，
                // 否则 =带 Id 的分片目录会被判成"不属于本任务"而白丢续传进度
                AppConfig snap = ConfigSnapshot();
                args = ArgBuilder.Build(snap, it.Url, dir, it.Name, exe, ff, reLog, tmp, "",
                                        it.Id == null ? "" : it.Id, MaxParallel);
                // P1-1 同口径：临时目录不归本任务时 Build 会丢掉它并重建，必须让用户看见原因
                if (args.TmpRejected.Length > 0)
                    log.Warn(">> 并行补片 #" + s.Seq + "：临时目录不属于本任务，已从头下载 " + args.TmpRejected);
                if (!r.Start(exe, args, dir, null))
                {
                    r.Dispose();
                    log.Err(">> 并行补片 #" + s.Seq + " 启动失败：引擎未能起跑");
                    return false;
                }
            }
            catch (Exception ex)
            {
                try { r.Dispose(); } catch (Exception __ex) { Note.Swallow(__ex); }
                log.Err(">> 并行补片 #" + s.Seq + " 启动失败：" + ex.Message);
                return false;
            }

            s.Runner = r;
            s.Args = args;
            s.LogPath = reLog;
            s.Start = DateTime.Now;
            s.Exe = exe;
            s.ResumeFile = WriteResume(args, tmp);
            s.LastErr = "";
            s.Tail.Clear();
            s.Stopping = false;
            s.Cancelling = false;
            s.Prog.Reset();

            // P1-9：重启计数 + 退避。第 N 次重启要等 N×BgRestartBackoffMs，
            // 同时清掉上一轮的退出码缓存与产物等待窗口，新进程按全新一轮收尾。
            s.RestartCount++;
            ObsRestart(it.Id, "并行补片续跑（第 " + s.RestartCount + " 次）");
            s.NextRestartAt = DateTime.Now.AddMilliseconds(BgRestartBackoffMs * s.RestartCount);
            s.CodeReady = false;
            s.Code = 0;
            s.ProductWaitStart = DateTime.MinValue;
            s.WarnedPump = false;
            s.SawFail = false;

            it.State = JobState.Running;
            it.Name = args.SaveName;
            it.Dir = dir;
            it.Pct = 0;
            it.Speed = "";
            it.Err = "";
            it.ErrDetail = "";
            it.Post = false;
            it.Finished = DateTime.MinValue;

            log.Info(">> 并行任务 #" + s.Seq + " 补片续跑：" + args.SaveName);
            log.Dim(">> " + MaskPreview(args.CommandLine));
            RefreshQueue();
            SaveJobsDebounced();
            RefreshDetail();
            return true;
        }

        private static string BuildTail(BgSlot s, string why)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(why);
            if (s != null && s.Tail.Count > 0)
            {
                sb.Append("\r\n");
                int from = Math.Max(0, s.Tail.Count - 12);
                for (int i = from; i < s.Tail.Count; i++) sb.Append(s.Tail[i]).Append("\r\n");
            }
            return sb.ToString().Trim();
        }

        private void RemoveResumeFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>右键「暂停」对后台槽：停进程但保留残片，稍后可续传</summary>
        private bool PauseBg(JobItem it)
        {
            BgSlot s = SlotOf(it);
            if (s == null) return false;
            s.Stopping = true;
            // P0-4：UI 线程只发停止信号，Kill/WaitForExit/Join 全在后台 stop 线程里做；
            // 早前这里是同步 Stop()，混流阶段点暂停会把整个界面卡住 5 秒以上
            try { if (s.Runner != null) s.Runner.RequestStop(); }
            catch (Exception ex) { log.Err(">> 暂停失败：" + ex.Message); }
            log.Dim(">> 正在暂停并行任务 #" + s.Seq + "：" + (it == null ? "" : it.DisplayName));
            return true;
        }

        /// <summary>右键「取消」对后台槽：停进程并作废续传，任务记失败</summary>
        private bool CancelBg(JobItem it)
        {
            BgSlot s = SlotOf(it);
            if (s == null) return false;
            s.Cancelling = true;
            // P0-4：同 PauseBg，取消同样只发信号，收尾交给后台 stop 线程
            try { if (s.Runner != null) s.Runner.RequestStop(); }
            catch (Exception ex) { log.Err(">> 取消失败：" + ex.Message); }
            return true;
        }

        /// <summary>续传用的临时分片目录：读 resume.json 里的 tmp（改动过目录时也能对上）</summary>
        private string ResumeTmpOf(JobItem it)
        {
            try
            {
                string rp = ResumePathOf(it);
                if (string.IsNullOrEmpty(rp) || !File.Exists(rp)) return "";
                JVal j = JVal.Parse(File.ReadAllText(rp, Encoding.UTF8));
                if (j == null || j.Kind != JKind.Object) return "";
                string tmp = j.GetStr("tmp", "");
                if (tmp.Length > 0 && Directory.Exists(tmp)) return tmp;
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return "";
        }

        private bool HasResume(JobItem it)
        {
            try
            {
                string rp = ResumePathOf(it);
                return !string.IsNullOrEmpty(rp) && File.Exists(rp);
            }
            catch (Exception __ex) { Note.Swallow(__ex); return false; }
        }
    }
}
