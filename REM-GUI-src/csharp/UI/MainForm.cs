// =====================================================================
//  UI\MainForm.cs — 主窗体：布局、状态机、日志渲染、后台任务轮询
//  单定时器 100ms 驱动一切；后台线程只写标志与队列，UI 线程只读
// =====================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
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
        private enum RunState { Idle, Precheck, Running }

        // ---------- 服务 ----------
        private readonly Logger log = new Logger();
        private AppConfig cfg = new AppConfig();

        /// <summary>
        /// 取当前配置的独立快照（P0-2）。任何要交给后台线程 / 要跨越一次任务生命周期的配置，
        /// 都必须先在这里拍一份：早前各处直接把 cfg 本体递给后台，用户中途在高级设置里改
        /// 线程数/代理/静音等，会同时改写在跑任务的判断依据（表现为同一任务前后参数不一致、
        /// 甚至中途换掉请求头）。快照之后，改配置只影响下一次起跑。
        /// </summary>
        private AppConfig ConfigSnapshot()
        {
            if (cfg == null) return new AppConfig();
            return cfg.Clone();
        }
        private UpdateManifest manifest;
        /// <summary>主程序自身的发布页地址（检查到新版本时才有值，空串表示无可点地址）。</summary>
        private string appReleaseUrl = "";
        /// <summary>主程序 Release 建议下载的文件名，用于状态栏/日志提示。</summary>
        private string appAssetName = "";
        /// <summary>状态栏右键菜单：打开/复制发布页。</summary>
        private ContextMenuStrip appMenu;

        // ---------- 控件 ----------
        private TextBox txtUrl;
        private TextBox txtName;
        private TextBox txtDir;
        private TextBox txtCmd;
        private Button btnEngine;
        private Button btnBrowse;
        private Button btnOpen;
        private Button btnAdv;
        private Button btnStart;
        private Button btnClear;
        private Label lblProg;
        private Label lblSpd;
        private Label lblStatus;
        private Label lblUpd;
        private LinkLabel lnkUpdate;
        private LinkLabel lnkClean;
        // 「赞助一下~」入口：替代原「诊断日志」入口（diag.log 降为纯内部落盘，不再对外暴露入口）
        private LinkLabel lnkSponsor;
        private RichTextBox txtLog;
        private ThinScroll scLog;
        private ThinScroll scCmd;
        // 当前任务所处阶段：合并/混流阶段分片计数不再更新，队列项改画脉动进度
        private JobPhase jobPhase = JobPhase.Idle;
        // 不确定态的脉冲相位：由 OnTick 每拍推进，让色块在进度条上来回跑
        private int indetPhase;
        // 完成/失败横幅：盖在日志顶部的一条整宽色带，几秒后自动收，点击可立即收
        private Panel banner;
        private Label lbBannerTitle;
        private Label lbBannerDetail;
        private Color bannerTone = Theme.Green;
        private DateTime bannerUntil = DateTime.MinValue;
        private Panel cardOpt;
        private TextBox numThreads;
        private TextBox numRetries;
        private TextBox numTimeout;
        private TextBox txtSpeed;
        // 上一次合法的限速文本：输入非法（超位数/多个小数点）时原地回滚，不弹提示
        private string speedGood = "0";
        private System.Windows.Forms.Timer tick;

        // ---------- 运行期状态 ----------
        private int dpi = 96;
        private RunState state = RunState.Idle;
        private JobRunner runner;
        // 暂停/失败后有可用续传（按钮已撤，续传入口在队列右键「继续下载」）
        private bool resumeReady = false;
        // 右键「取消任务」：区分"用户取消"与"用户暂停"，两者都要杀进程但收口不同
        private bool cancelRequested = false;
        private readonly Progress prog = new Progress();
        private BuiltArgs currentArgs;
        private string currentResumeFile = "";
        private DateTime jobStart = DateTime.MinValue;
        private int ticks = 0;
        private int logLines = 0;
        private int jobIndex = 0;
        private int jobOk = 0;
        private int jobFail = 0;
        // 预检取消与世代号：取消后旧线程返回的结果必须被丢弃，否则会被当成新一次预检的结果消费（D4）
        private volatile bool preCanceled = false;
        private volatile int preSeq = 0;
        // 运行期收到外部链接时，记录已提示过的中转文件时间戳，避免重复刷状态（D12）
        private string dropNotifiedFor = "";
        private List<EngineEntry> engines = new List<EngineEntry>();
        // 当前引擎在 engines 里的下标（0 = 内置），替代原来的下拉框 SelectedIndex
        private int engineIndex = 0;

        // 后台任务标志
        private volatile bool preBusy = false;
        private volatile bool preDone = false;
        private PrecheckResult preResult = null;
        private string preUrl = "";
        private string preDir = "";
        private string preExe = "";
        private string preFF = "";

        private volatile bool updBusy = false;
        private volatile bool updDone = false;
        private UpdateResult updResult = null;
        private UpdateResult pendingUpdate = null;
        // P2-3：更新检查的取消源。关窗或重新发起检查时 Cancel，让并发探测尽早收手
        private CancellationTokenSource updCts = null;

        private volatile bool engineProbeBusy = false;
        private volatile bool engineProbeDone = false;
        private volatile bool toolsReady = false;
        private ToolTip tip;

        private volatile bool installBusy = false;
        private volatile bool installDone = false;
        private volatile int installPct = -1;
        private bool installOk = false;
        private string installErr = "";
        private string installTag = "";
        private bool deferredUpdate = false;

        public MainForm()
        {
            BuildUi();
        }

        // ========================= 工具方法 =========================
        /// <summary>
        /// 设计值 → 像素。唯一缩放入口是 Theme.S：主窗体是口径基准（PickDpi 把实测 dpi 写进
        /// Theme.Dpi），这里只做转发，杜绝「窗体一套 dpi、Theme 另一套」两套换算漂移（D7）。
        /// </summary>
        private int S(int v)
        {
            return Theme.S(v);
        }

        private void PickDpi()
        {
            try
            {
                using (Graphics g = CreateGraphics())
                {
                    dpi = (int)Math.Round(g.DpiX);
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); dpi = 96; }
            if (dpi < 96) dpi = 96;
            Theme.Dpi = dpi;   // Theme 内部控件（圆角框 / 图标）按同一 DPI 缩放
        }

        // ========================= 布局 =========================
        /// <summary>窗体骨架与装配顺序：自身属性 → 四个分区 → 事件钩子。分区各自只往窗口上摆自己的控件，坐标都是绝对值，互不依赖。</summary>
        private void BuildUi()
        {
            SuspendLayout();
            PickDpi();

            Text = "REM-GUI " + Program.Version;
            Icon = Theme.AppIcon();
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Ui(9F);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            AllowDrop = true;
            ClientSize = new Size(S(504), S(732));

            BuildHeader();
            BuildEngineCard();
            BuildLogCard();
            BuildFooter();
            // 左栏任务队列最后搭：它要把上面四个分区整体搬进右栏容器
            BuildQueueUi();

            ResumeLayout(false);

            HookUnfocusClick(this);
            ApplyToolTips();

            tick = new System.Windows.Forms.Timer();
            tick.Interval = 100;
            tick.Tick += OnTick;

            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            Shown += OnShown;
            FormClosing += OnFormClosing;
        }


        // ========================= 启动 =========================
        private void OnShown(object sender, EventArgs e)
        {
            try
            {
                Native.SetDarkTitleBar(Handle, true);
                if (scLog != null) { scLog.Attach(); }
                if (scCmd != null) { scCmd.Attach(); }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            manifest = UpdateManifest.Load(AppPaths.AppDir, log);
            cfg = ConfigStore.Load(AppPaths.ConfigPath, log);
            ApplyConfig();

            log.OpenFile(Path.Combine(AppPaths.LogDir, "gui_" + DateTime.Now.ToString("yyyyMMdd") + ".log"));
            log.Info("REM-GUI " + Program.Version + "  (C# WinForms / .NET Framework 4.8)");
            log.Dim("程序目录 " + AppPaths.AppDir);
            log.Dim("数据目录 " + AppPaths.DataDir);

            RefreshEngineList();
            StartEngineProbe();
            ReportResumeTasks();
            DrainStartupDrop();

            // P1-7：第二个实例抢锁失败时会 Set 唤醒来宾事件，这里挂上回调——
            // 收到就自己跳到前台并把中转链接取走，用户不再看到「点了没反应」。
            Program.WakeSink = new Action(OnExternalWake);

            txtUrl.Focus();
            tick.Start();
            deferredUpdate = true;
            SetStatus("就绪");

            // 赞助提醒：放到首帧之后异步执行，命中到期才弹（默认每周一次），绝不拖慢窗口出现
            try { BeginInvoke(new Action(MaybeShowSponsor)); }
            catch (Exception __ex) { Note.Swallow(__ex); }

            // 解密失败的加密字段在 Load 时只能被清空，但不能静默（D15）：明确列出字段名并提示重填
            // P2-9：走快照读取，避免与后台线程的 Load（Clear/Add）并发访问同一个 List
            string[] decryptFailed = ConfigStore.DecryptFailedSnapshot();
            if (decryptFailed.Length > 0)
            {
                string fields = string.Join("、", decryptFailed);
                log.Warn(">> 部分加密配置无法解密，已清空：" + fields);
                SetStatus("部分加密配置无法解密（" + fields + "），已清空，请重新填写", Theme.Orange);
            }

            // 冷启动耗时落盘（窗体可见时刻 - 进程入口时刻）
            try
            {
                log.Diag("冷启动 " + (Environment.TickCount - Program.StartTick) + " ms", "Startup");
            }
            catch (Exception __ex) { Note.Swallow(__ex); }

            // 工具自愈放后台：只有真缺失时才解压，绝不阻塞窗体显示
            ThreadPool.QueueUserWorkItem(delegate (object st)
            {
                try { AppPaths.EnsureTools(false, log); }
                catch (Exception ex) { log.Diag("工具自愈失败：" + ex.Message, "EnsureTools"); }
                // 自愈可能刚刚释放出引擎，通知 UI 线程重新枚举，避免停在“未找到引擎”
                toolsReady = true;
            });
        }

        private void ApplyConfig()
        {
            if (string.IsNullOrEmpty(cfg.SaveDir)) cfg.SaveDir = DefaultSaveDir();
            txtDir.Text = cfg.SaveDir;
            ApplyEngineParams();
        }

        /// <summary>把配置里的引擎参数灌进主界面控件（限速拆成数值 + 单位）。</summary>
        private void ApplyEngineParams()
        {
            numThreads.Text = cfg.Threads.ToString();
            numRetries.Text = cfg.Retries.ToString();
            numTimeout.Text = cfg.Timeout.ToString();
            speedGood = FormatSpeed(cfg.SpeedMB);
            txtSpeed.Text = speedGood;
        }


        private void CollectConfig()
        {
            cfg.SaveDir = txtDir.Text.Trim();
            cfg.Threads = NumOf(numThreads, 16);
            cfg.Retries = NumOf(numRetries, AppConfig.RetriesDefault);
            cfg.Timeout = NumOf(numTimeout, 15);
            cfg.SpeedMB = ClampSpeed(ParseSpeed(txtSpeed.Text));
            if (engineIndex > 0 && engineIndex < engines.Count)
            {
                EngineEntry en = engines[engineIndex];
                cfg.EngineSel = string.IsNullOrEmpty(en.Dir) ? "" : Path.GetFileName(en.Dir);
            }
            else
            {
                cfg.EngineSel = "";
            }
            cfg.Clamp();
        }

        /// <summary>
        /// 默认保存目录 = 系统「下载」文件夹（Windows 自带那个，本机即 C:\Users\Dreamer\Downloads）。
        /// 程序不代建任何目录：下载夹取不到才退回用户主目录，再退回程序目录。
        /// </summary>
        private string DefaultSaveDir()
        {
            try
            {
                string v = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(v))
                {
                    string dl = Path.Combine(v, "Downloads");
                    if (Directory.Exists(dl)) return dl;
                    if (Directory.Exists(v)) return v;
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            try
            {
                if (!string.IsNullOrEmpty(AppPaths.AppDir) && Directory.Exists(AppPaths.AppDir))
                    return AppPaths.AppDir;
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            return AppPaths.DataDir;
        }

        // ========================= 引擎 =========================
        // ========================= 交互 =========================
        private void OnUrlKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                OnStart();
            }
        }

        // ========================= 参数框提交闭环 =========================


        private void BrowseDir()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择保存目录";
                dlg.SelectedPath = txtDir.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    txtDir.Text = dlg.SelectedPath;
                }
            }
        }

        private void OpenDir()
        {
            try
            {
                string dir = txtDir.Text.Trim();
                if (dir.Length == 0) dir = DefaultSaveDir();
                if (!Directory.Exists(dir))
                {
                    // 程序不代建目录：不存在的路径直接说清楚，不替用户造文件夹
                    log.Err("目录不存在：" + dir);
                    return;
                }
                // using 只为及时释放进程对象句柄：explorer 是独立进程，Dispose 不会影响它的运行
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start("explorer.exe", dir)) { }
            }
            catch (Exception ex)
            {
                log.Err("打开目录失败：" + ex.Message);
            }
        }

        private void OnAdv()
        {
            CollectConfig();
            using (AdvForm f = new AdvForm(cfg))
            {
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    cfg.Smart = f.Smart;
                    cfg.Mux = f.Mux;
                    cfg.Concurrent = f.Concurrent;
                    cfg.Binary = f.Binary;
                    cfg.SkipMerge = f.SkipMerge;
                    cfg.SkipDownload = f.SkipDownload;
                    cfg.AppendUrlParams = f.AppendUrlParams;
                    cfg.DelAfterDone = f.DelAfterDone;
                    cfg.CheckSegments = f.CheckSegments;
                    cfg.AutoSelect = f.AutoSelect;
                    cfg.UseSystemProxy = f.UseSystemProxy;
                    cfg.Proxy = f.Proxy;
                    cfg.Headers = f.Headers;
                    cfg.ExtraArgs = f.ExtraArgs;
                    // 解密方式固定 AES-128：只需回写 KEY / IV（AdvForm 里已把 HlsMethod 定格为常量）
                    cfg.HlsMethod = f.HlsMethod;
                    cfg.HlsKey = f.HlsKey;
                    cfg.HlsIv = f.HlsIv;
                    cfg.LogLimit = f.LogLimit;
                    cfg.PatchPercent = f.PatchPercent;
                    // 赞助提醒频率（二选一）落盘：存 "week" / "day"，下次启动即按新周期判定，无需改配置文件
                    cfg.SponsorFreq = Sponsor.NormalizeFreq(f.SponsorFreq);
                    cfg.Clamp();
                    SaveConfig();
                    SetStatus("高级设置已保存");
                }
            }
        }

        // ========================= 开始 / 停止 =========================
        // ========================= 定时器 =========================
        // ========================= 续传 =========================

        // ========================= 拖放 =========================


        // ========================= 更新 =========================
        // ========================= 收尾 =========================
        private void SaveConfig()
        {
            try
            {
                // 传 log：DPAPI 加密失败、配置写盘失败都会被看见，不再静默丢配置
                if (!ConfigStore.Save(AppPaths.ConfigPath, cfg, log))
                {
                    log.Diag("配置未能原子写入：" + AppPaths.ConfigPath, "Config");
                }
            }
            catch (Exception ex)
            {
                log.Diag("保存配置异常：" + ex.Message, "Config");
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // P2-3：无论走哪个分支，关窗都先掐掉在途的更新检查，别让镜像探测线程拖着进程退出
            CancelUpdateCheck();

            if (state == RunState.Precheck || installBusy)
            {
                // 预检 / 引擎安装同样是会丢结果的操作，关窗前也要问一声（下载中在下面拦）
                DialogResult r = MessageBox.Show(this,
                    "预检或引擎安装仍在进行，关闭窗口会中断当前操作。\r\n\r\n确定关闭吗？",
                    "确认关闭", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (r != DialogResult.OK)
                {
                    e.Cancel = true;
                    return;
                }
            }
            else if (HasLiveWork())
            {
                // P0-3：判定口径由「前台 runner 是否非空」改成 HasLiveWork——还活着的并行槽也算活。
                // 早前只认 runner，前台空闲、后台并行下载时关窗直接放行，后台槽既收不到停止信号也不落盘。
                int bgN = BgLiveCount();
                string tip = bgN > 0
                    ? "仍有 " + bgN + " 个并行任务在进行，关闭窗口会终止下载。\r\n\r\n确定关闭吗？"
                    : "任务仍在进行，关闭窗口会终止下载。\r\n\r\n确定关闭吗？";
                DialogResult r = MessageBox.Show(this, tip,
                    "确认关闭", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (r != DialogResult.OK)
                {
                    e.Cancel = true;
                    return;
                }
                // P0-4：关窗仍不同步等引擎退干净。停止动作统一交给 ShutdownAllJobs：
                // 前台与全部并行槽并行发停止请求、有界等待、逐条按「已停止」落盘，超时只记日志不卡窗。
                try
                {
                    StopDrain(300);          // 先把日志消费线程收掉，别让它在窗体销毁后还往控件上回投
                    ShutdownAllJobs(2000);
                    runner = null;
                }
                catch (Exception __ex) { Note.Swallow(__ex); }
            }
            try { tick.Stop(); } catch (Exception __ex) { Note.Swallow(__ex); }
            CollectConfig();
            SaveConfig();
            // 退出前把"本次会话吞了多少异常"留在会话日志里（重构方案第 4 章 E3）：
            // 只增一行记录，不弹窗、不改关闭流程的判定分支
            try
            {
                int diagN = Logger.DiagCount;
                if (diagN > 0) log.Warn(">> 本次会话记录了 " + diagN + " 条内部异常，详见：" + AppPaths.DiagFile);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            log.FlushFile();
            log.CloseFile();
        }
    }
}
