// =====================================================================
//  UI\MainForm.Job.Run.cs — MainForm 的任务启动 / 预检分区（partial 拆分）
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
        private void OnStart()
        {
            // 运行中再点「开始」= 入队（补片状态机在 StartItem 里起跑前统一清零，这里不再重复清）
            string url = Safe.UrlFirst(txtUrl.Text);
            if (url.Length == 0)
            {
                SetStatus("请先粘贴下载链接", Theme.Orange);
                txtUrl.Focus();
                return;
            }
            // 先判格式：非法链接下发给引擎只会换来 exit=1 + 一句藏在 stdout 里的“加载URL失败”（D6）
            if (!Prechecker.IsHttpUrl(url))
            {
                log.Err(">> 链接格式不正确（需要 http:// 或 https:// 开头的完整地址）：" + Mask.Secret(url));
                SetStatus("链接格式不正确", Theme.Red);
                txtUrl.Focus();
                return;
            }

            string exe = ResolveEngineExe();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                log.Err("未找到 N_m3u8DL-RE.exe，请放到程序目录或选择外部引擎");
                SetStatus("引擎缺失", Theme.Red);
                return;
            }

            string dir = txtDir.Text.Trim();
            if (dir.Length == 0)
            {
                dir = DefaultSaveDir();
                txtDir.Text = dir;
            }
            if (!Directory.Exists(dir))
            {
                // 程序不代建目录：路径是用户给的，缺了就明说，不在磁盘上悄悄留空文件夹
                log.Err("保存目录不存在：" + dir + " —— 请先建好目录，或点「浏览」重新选择");
                SetStatus("保存目录不存在", Theme.Red);
                return;
            }
            try
            {
                // 只判“能建目录”不够：目录已存在但只读 / 介质满时会被放行，引擎要先把整条 HTTP 重试探完
                // 才在写盘阶段失败，用户只看到“退出码 1”。这里做一次真实写入探针（写后立即删）。（D5）
                string probe = Path.Combine(dir, ".rem_write_test_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                log.Err("保存目录不可写：" + dir + " —— " + ex.Message);
                SetStatus("保存目录不可写", Theme.Red);
                return;
            }

            long free = AppPaths.FreeBytes(dir);
            if (free >= 0 && free < 200L * 1024 * 1024)
            {
                log.Warn(">> 目标磁盘剩余 " + Fmt.Bytes(free) + "，空间可能不足");
            }

            CollectConfig();
            SaveConfig();

            string ff = AppPaths.FindTool(AppPaths.FFmpegName);
            if (ff.Length == 0) log.Warn(">> 未找到 ffmpeg.exe，混流可能失败");

            if (state == RunState.Idle)
                log.OpenFile(Path.Combine(AppPaths.LogDir, "gui_" + DateTime.Now.ToString("yyyyMMdd") + ".log"));

            // 校验通过就进队列：空闲则立刻开跑，忙则排在后面，由 TryAdvanceQueue 依次推进
            ResetQueueHold();
            EnqueueJob(url, dir, exe, ff);
        }

        private static bool IsSocksProxy(string proxy)
        {
            return !string.IsNullOrEmpty(proxy) &&
                   proxy.Trim().StartsWith("socks", StringComparison.OrdinalIgnoreCase);
        }

        private void StartPrecheck(string url, string dir, string exe, string ff)
        {
            state = RunState.Precheck;
            preUrl = url;
            preDir = dir;
            preExe = exe;
            preFF = ff;
            preResult = null;
            preDone = false;
            preBusy = true;
            preCanceled = false;
            int seq = ++preSeq;
            // 预检本身可能耗时十几秒（清单 15s 超时 + 首尾分片各 10s 探测），
            // 必须让“停止”从预检一开始就可用，否则用户只能干等（D4）
            btnStart.Enabled = false;
            resumeReady = false;
            SetStatus("预检中…", Theme.Blue);
            log.Dim(">> 预检：" + Mask.Secret(url));

            AppConfig snapshot = ConfigSnapshot();   // P0-2：后台只拿快照
            ThreadPool.QueueUserWorkItem(delegate (object st)
            {
                PrecheckResult r;
                try
                {
                    r = Prechecker.Run(url, snapshot, log);
                }
                catch (Exception ex)
                {
                    Note.Swallow(ex);
                    r = new PrecheckResult();
                    r.Kind = "ok";
                    r.Message = "预检异常，直接开始：" + ex.Message;
                }
                // 已被取消或被新一次预检取代：结果直接丢弃，不能回填给 UI（D4）
                if (seq != preSeq || preCanceled) return;
                preResult = r;
                preDone = true;
                preBusy = false;
            });
        }

        private void ConsumePrecheck()
        {
            // 用户已在预检期间点了停止：忽略结果并回到空闲，不再启动下载（D4）
            if (preCanceled)
            {
                preCanceled = false;
                preResult = null;
                preDone = false;
                preBusy = false;
                if (state != RunState.Idle) state = RunState.Idle;
                btnStart.Enabled = true;
                return;
            }

            PrecheckResult r = preResult;
            preResult = null;
            preDone = false;
            if (r == null)
            {
                BeginRun(null, preUrl, preDir, preExe, preFF, "");
                return;
            }

            if (r.Kind == "abort")
            {
                log.Err(">> " + r.Message);
                SetStatus("预检未通过", Theme.Red);
                state = RunState.Idle;
                btnStart.Enabled = true;
                // P0-7：没真正起跑（预检没过），把起跑时腾空的链接/名字放回输入框
                RestoreComposer(preUrl, currentItem == null ? "" : currentItem.Name);
                return;
            }

            if (r.Kind == "master" && r.Variants.Count > 1)
            {
                log.Info(">> " + r.Message);
                using (VariantForm f = new VariantForm(r.Variants, "选择清晰度"))
                {
                    if (f.ShowDialog(this) != DialogResult.OK)
                    {
                        SetStatus("已取消");
                        state = RunState.Idle;
                        btnStart.Enabled = true;
                        // P0-7：用户放弃选清晰度 = 这条没起跑，链接/名字回填，别让人再贴一次
                        RestoreComposer(preUrl, currentItem == null ? "" : currentItem.Name);
                        return;
                    }
                    if (f.AutoBest)
                    {
                        bool old = cfg.AutoSelect;
                        cfg.AutoSelect = true;
                        BeginRun(null, preUrl, preDir, preExe, preFF, "");
                        cfg.AutoSelect = old;
                        return;
                    }
                    VariantInfo v = r.Variants[f.SelectedIndex];
                    log.Info(">> 已选：" + v.Label);
                    bool oldAuto = cfg.AutoSelect;
                    cfg.AutoSelect = false;
                    BeginRun(null, v.ResolvedUri, preDir, preExe, preFF, "");
                    cfg.AutoSelect = oldAuto;
                    return;
                }
            }

            log.Info(">> " + r.Message);
            BeginRun(null, preUrl, preDir, preExe, preFF, "");
        }

        private void CheckDecryptReady()
        {
            string key = cfg.HlsKey == null ? "" : cfg.HlsKey.Trim();
            string iv = cfg.HlsIv == null ? "" : cfg.HlsIv.Trim();
            if (key.Length > 0 && iv.Length == 0)
                log.Warn(">> 已填 KEY 但没填 IV：源播放列表若未声明 IV，解出来的数据会是坏的");
        }

        private void BeginRun(PrecheckResult pre, string url, string dir, string exe, string ff, string resumeTmp)
        {
            BeginRun(pre, url, dir, exe, ff, resumeTmp, "");
        }

        /// <summary>
        /// 起跑主体。nameOverride 非空时优先用它当本次任务身份——
        /// 拖入 resume 文件那条链路的任务名来自续传文件本身，既不是队列项、也不该读输入框，
        /// 否则上一次停下的队列项（currentItem 不会被 Stop 清掉）会把名字串到这次续传上，
        /// 顺带让 --tmp-dir 的归属校验判成“不属于本任务”而退化成从头下载。
        /// </summary>
        private void BeginRun(PrecheckResult pre, string url, string dir, string exe, string ff, string resumeTmp, string nameOverride)
        {
            try
            {
                // P1-9：用户手动起跑视为新一轮自救——清零自动重启计数与退避时间；
                // 自动重启进来的调用（RestartRun 置了 fgRestarting）必须保留计数，否则预算永远用不完。
                if (fgRestarting) fgRestarting = false;
                else { fgRestartCount = 0; fgNextRestartAt = DateTime.MinValue; }
                fgProductWaitStart = DateTime.MinValue;
                CheckDecryptReady();
                string reLog = Path.Combine(AppPaths.LogDir,
                    "re_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + (jobIndex + 1) + ".log");

                // P0-2：起跑瞬间拍一份配置快照，之后用户改设置（改线程数/限速/名字）不影响这条已在跑的任务；
                // AppConfig.Clone() 是浅拷贝副本，后台线程拿到的是自己的实例，不再裸读全局单实例。
                AppConfig snap = ConfigSnapshot();
                // P0-1 根治：落盘身份（.parts 目录 / resume 文件 / 撞名判定）统一带任务 Id 后缀
                string taskId = currentItem == null || string.IsNullOrEmpty(currentItem.Id)
                    ? Guid.NewGuid().ToString("N") : currentItem.Id;
                // P0-6 根治：起跑身份只能用「入队时锁定的任务名」，绝不能再读 txtName.Text。
                // 预检本身要十几秒（清单 15s 超时 + 首尾分片探测），这段时间用户已经在为下一条任务改名，
                // 一旦拿输入框此刻的内容当本条任务名，先起跑的这条就会被改成后一条的名字：
                // 两条并发时列表两行显示同一个名字（看起来像 1、2 行叠在一起），
                // 落盘名 / --save-name / 续传文件 / currentItem.Name 一起被带偏，同名还会被 OutputBusy 挡在队列里。
                // 后台槽（StartBg）一直用的是 it.Name，这里改成同一口径；只有没有队列身份时才回落到输入框。
                string runName = !string.IsNullOrEmpty(nameOverride)
                    ? nameOverride
                    : (currentItem != null && !string.IsNullOrEmpty(currentItem.Name)
                        ? currentItem.Name
                        : txtName.Text);
                BuiltArgs args = ArgBuilder.Build(snap, url, dir, runName, exe, ff, reLog, resumeTmp, "",
                                                  taskId, MaxParallel);
                currentArgs = args;
                // P1-1：resume / 上层传进来的临时目录若不归本任务所有，Build 已丢掉它并重建 .parts\<名字>。
                // 这一步必须让用户看见，否则表现为“明明续传却从头下”，无从判断是缺陷还是设计。
                if (args.TmpRejected.Length > 0)
                {
                    log.Warn(">> 传入的临时目录不属于本次任务，已忽略并重新开始：" + args.TmpRejected);
                    SetStatus("临时目录非本任务所有，已改为从头下载", Theme.Orange);
                }
                // 命令行只做兜底展示：详情面板有选中任务时优先显示任务详情
            lastCmdText = MaskPreview(args.CommandLine);
            if (jobList == null || string.IsNullOrEmpty(jobList.SelectedId)) txtCmd.Text = lastCmdText;

                // 记下本次任务的原始参数：自动补片续跑要用同一份 url / 目录 / 引擎 / 临时目录
                lastUrl = url;
                lastDir = dir;
                lastExe = exe;
                lastFF = ff;
                lastName = args.SaveName;
                lastTmp = args.TmpDir;
                lastReLog = reLog;

                // 引擎按最终产物名落盘：队列里的名字要以它为准，双击打开才不会找不到文件。
                // 这里的来源已经是上面锁定的 runName（入队名字经 ResolveName / UniqueName 补号），
                // 不再是输入框内容，所以回写只会把“实际落盘名”同步到列表，不会把用户为下一条输入的名字盖到本条上。
                if (currentItem != null)
                {
                    currentItem.Name = args.SaveName;
                    currentItem.Dir = dir;
                }

                runner = new JobRunner();
                if (!runner.Start(exe, args, dir, log))
                {
                    runner.Dispose();
                    runner = null;
                    state = RunState.Idle;
                    btnStart.Enabled = true;
                    SetStatus("引擎启动失败", Theme.Red);
                    FailItem(currentItem, "引擎启动失败");
                    // P0-7：引擎没起来就是没起跑，链接与落盘名回填输入框，用户可以直接重试
                    RestoreComposer(url, args.SaveName);
                    return;
                }

                // P1-3：输出交给独立消费线程搬进积压，UI 只按拍渲染有界的一片
                StartDrain(runner);
                jobIndex++;
                jobStart = DateTime.Now;
                prog.Reset();
                // 续传起跑先垫底：盘上已有多少分片，进度就从那一格开始，且此后不再低于它。
                // 引擎续传时会从 0 重新报「done/总数」，不垫底就是「0% → 猛跳」且可能往回退
                if (!string.IsNullOrEmpty(args.TmpDir)) SeedResumeProgress(prog, args.TmpDir);
                // 每次起跑都从下载阶段算起：上一轮的合并态不能继承，
                // 否则新一轮一开局进度条就画成不确定态
                jobPhase = JobPhase.Download;
                indetPhase = 0;
                lblStatus.Font = Theme.Ui(9F);   // 上一次成功的加粗收回去，状态栏长度不跳
                SetTitleState(null);            // 标题也从"✔ 下载完成"复位回正常
                HideBanner();
                RefreshProgressUi();
                state = RunState.Running;
                SyncEngineInUse();   // P1-6：本条在用的引擎版本进黑名单，安装时不回收这棵目录
                btnStart.Enabled = false;
                resumeReady = false;
                SetStatus("下载中 " + args.SaveName, Theme.Accent);
                log.Info(">> 开始任务 #" + jobIndex + "：" + args.SaveName);
                log.Dim(">> " + MaskPreview(args.CommandLine));

                currentResumeFile = WriteResume(args, resumeTmp);
            }
            catch (Exception ex)
            {
                log.Err("启动失败：" + ex.Message);
                state = RunState.Idle;
                btnStart.Enabled = true;
                SetStatus("启动失败", Theme.Red);
                FailItem(currentItem, "启动失败：" + ex.Message);
                // P0-7：起跑半途抛出同样算没起跑，链接回填（名字在异常路径上不可信，只回填链接）
                RestoreComposer(url, "");
            }
        }
    }
}
