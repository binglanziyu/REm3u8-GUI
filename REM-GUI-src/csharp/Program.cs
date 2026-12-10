// =====================================================================
//  Program.cs — 进程入口：单实例、DPI 感知、路径初始化、异常兜底
//  启动序列严格按「<5ms 抢锁 → 只判存在 → 立刻显示窗体 → 后台补活」编排，
//  任何可能阻塞超过 10ms 的动作都不允许出现在 Application.Run 之前。
// =====================================================================
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Rem.Services;
using Rem.UI;

using Rem.Core;
public static class Program
{
    /// <summary>应用版本：配置文件、窗口标题、日志首行统一取这里。</summary>
    public const string Version = "3.2.0";

    /// <summary>
    /// 单实例互斥体名（P1-7）。原先只有 Local\ 作用域：同一台机器上另一个登录会话
    /// （远程桌面 / 切换用户 / 以管理员另开会话）能再起一份，两个进程同时扫同一份
    /// jobs.json 与 config.json，交叠写入就把队列和配置写成半截。
    /// 现在优先用 Global\，权限不足（受限账户）时自动回退 Local\，行为与旧版一致。
    /// </summary>
    private const string MutexNameGlobal = "Global\\REM-GUI-Single-7F1C4A2E";
    private const string MutexNameLocal = "Local\\REM-GUI-Single-7F1C4A2E";

    /// <summary>P1-7：唤醒来宾事件名。第二个实例抢锁失败后 Set 它，让已开窗口自己跳到前台。</summary>
    private const string WakeNameGlobal = "Global\\REM-GUI-Wake-7F1C4A2E";
    private const string WakeNameLocal = "Local\\REM-GUI-Wake-7F1C4A2E";

    /// <summary>已运行实例的前台回调：由 MainForm 在 OnShown 里挂上。</summary>
    public static Action WakeSink = null;

    private static EventWaitHandle wakeEvent = null;

    /// <summary>进程入口时刻（毫秒），用于冷启动耗时自测。</summary>
    public static readonly int StartTick = Environment.TickCount;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [STAThread]
    private static void Main(string[] args)
    {
        // ---------- 1. 单实例：抢锁失败就把参数转交给已运行实例后退出 ----------
        Mutex mutex = null;
        bool isFirst = true;
        try
        {
            mutex = new Mutex(true, MutexNameGlobal, out isFirst);
        }
        catch (UnauthorizedAccessException ex0)
        {
            // P1-7：Global\ 在受限账户下可能没权限创建；回退 Local\，保证旧行为不被打破
            Note.Swallow(ex0);
            try
            {
                mutex = new Mutex(true, MutexNameLocal, out isFirst);
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                isFirst = true;
            }
        }
        catch (Exception __ex2)
        {
            Note.Swallow(__ex2);
            isFirst = true;
        }

        if (!isFirst)
        {
            Handoff(args);
            return;
        }

        // P1-7：首个实例负责建唤醒来宾事件，第二个实例被拦下时用它叫醒这份窗口
        StartWakeListener();

        // ---------- 2. 网络栈：显式开 TLS 1.2/1.3，默认 SystemDefault 在本机会协商失败 ----------
        EnableModernTls();

        // ---------- 3. DPI：PerMonitorV2 优先，失败退到系统 DPI 感知 ----------
        EnableDpiAwareness();

        // ---------- 3. 路径：只做字符串拼接与目录创建，不碰网络与磁盘扫描 ----------
        try
        {
            AppPaths.Init();
        }
        catch (Exception __ex)
        {
            Note.Swallow(__ex);
            // 路径层失败也要让窗体起来，由界面提示
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // ---------- 4. 异常兜底：一律落盘诊断日志，绝不弹系统崩溃框 ----------
        Application.ThreadException += OnThreadException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        // Core 层的静默兜底统一汇入诊断日志，避免“吞掉异常且无痕迹”
        Note.Sink = delegate (string tag, Exception ex)
        {
            Diag("[swallow] " + tag + " :: " + ex.GetType().Name + ": " + ex.Message);
        };

        // F-5：HEAD 预检的原始状态码留痕（206 会被归一成 200，不记就分不出是否支持 Range）
        Http.Diag = delegate (string msg)
        {
            Diag("[http] " + msg);
        };

        // ---------- 5. 外部链接先写中转文件，窗体显示后由界面取走 ----------
        if (args != null && args.Length > 0)
        {
            WriteDropFile(args);
        }

        try
        {
            using (MainForm form = new MainForm())
            {
                // P2-10：登记主窗体，供异常处理器把提示 Post 回 UI 线程（异常回调栈里不再弹模态框）
                uiForm = form;
                Application.Run(form);
            }
        }
        catch (Exception ex)
        {
            Diag("主循环异常：" + ex);
        }
        finally
        {
            try
            {
                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch (Exception __ex) { Note.Swallow(__ex); }
                    mutex.Dispose();
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }
    }

    // ========================= 单实例转交 =========================
    private static void Handoff(string[] args)
    {
        try
        {
            AppPaths.Init();
            if (args != null && args.Length > 0) WriteDropFile(args);

            // P1-7：先把已开窗口叫到前台，再退出本进程。旧版只弹一句「已经在运行」，
            // 用户双击图标或右键「打开」链接时看起来毫无反应（窗口可能被最小化或压在别的窗口后）。
            bool woke = SignalWake();
            if (woke) return;

            if (args == null || args.Length == 0)
            {
                // 事件没建起来（极老版本实例 / 权限被拒）：退回旧行为，只做提示
                MessageBox.Show("REM-GUI 已经在运行。\r\n\r\n把链接或续传文件拖到已开窗口即可。",
                    "REM-GUI", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            Diag("转交失败：" + ex.Message);
        }
    }

    // ========================= 单实例唤醒（P1-7） =========================
    /// <summary>首个实例：建唤醒来宾事件并起后台等待线程；事件回调只做「请把窗口叫到前台」。</summary>
    private static void StartWakeListener()
    {
        try
        {
            try
            {
                wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeNameGlobal);
            }
            catch (UnauthorizedAccessException ex0)
            {
                Note.Swallow(ex0);
                wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeNameLocal);
            }
        }
        catch (Exception ex)
        {
            Note.Swallow(ex);
            wakeEvent = null;
            return;   // 事件建不起来不影响主流程，只是第二个实例退化成「只提示」
        }

        try
        {
            Thread th = new Thread(new ThreadStart(WakeLoop));
            th.IsBackground = true;
            th.Name = "wake-listen";
            th.Start();
        }
        catch (Exception ex)
        {
            Note.Swallow(ex);
        }
    }

    private static void WakeLoop()
    {
        while (true)
        {
            EventWaitHandle h = wakeEvent;
            if (h == null) return;
            bool got = false;
            try { got = h.WaitOne(1000); }
            catch (ObjectDisposedException ex0) { Note.Swallow(ex0); return; }
            catch (Exception ex) { Note.Swallow(ex); return; }
            if (!got) continue;
            Action sink = WakeSink;
            if (sink == null) continue;
            try { sink(); }
            catch (Exception ex) { Note.Swallow(ex); }
        }
    }

    /// <summary>
    /// 第二个实例：Set 事件让已开窗口自己跳前台。返回 true 表示已送达（可直接退出），
    /// false 表示没有可用的等待者（调用方退回弹框提示）。
    /// </summary>
    private static bool SignalWake()
    {
        string[] names = new string[] { WakeNameGlobal, WakeNameLocal };
        for (int i = 0; i < names.Length; i++)
        {
            try
            {
                EventWaitHandle h;
                if (!EventWaitHandle.TryOpenExisting(names[i], out h)) continue;
                try { h.Set(); }
                catch (Exception ex) { Note.Swallow(ex); }
                try { h.Dispose(); }
                catch (Exception ex2) { Note.Swallow(ex2); }
                return true;
            }
            catch (Exception ex3)
            {
                Note.Swallow(ex3);
            }
        }
        return false;
    }

    private static void WriteDropFile(string[] args)
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.IsNullOrEmpty(a)) continue;
                if (a.StartsWith("-", StringComparison.Ordinal)) continue;
                sb.AppendLine(a);
            }
            string text = sb.ToString().Trim();
            if (text.Length == 0) return;
            string dir = Path.GetDirectoryName(AppPaths.DropFile);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(AppPaths.DropFile, text, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Diag("写中转文件失败：" + ex.Message);
        }
    }

    // ========================= DPI =========================
    /// <summary>
    /// 显式启用 TLS 1.2 / 1.3。
    /// 不设时 .NET Framework 走 SystemDefault，本机实测对所有 HTTPS 报
    /// SecureChannelFailure（未能创建 SSL/TLS 安全通道），更新检查因此全部判为镜像不可达。
    /// </summary>
    private static void EnableModernTls()
    {
        try
        {
            const int Tls12 = 3072;
            const int Tls13 = 12288;
            int flags = Tls12;
            try { flags |= Tls13; }
            catch (Exception __ex) { Note.Swallow(__ex); }
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)flags;
        }
        catch (Exception)
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch (Exception __ex) { Note.Swallow(__ex); }
        }
        try
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.CheckCertificateRevocationList = false;
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
    }

    private static void EnableDpiAwareness()
    {
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            IntPtr r = SetThreadDpiAwarenessContext(new IntPtr(-4));
            if (r != IntPtr.Zero) return;
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
        try
        {
            SetProcessDPIAware();
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
    }

    // ========================= 异常 =========================
    // P2-10：节流状态改为无锁原子变量，弹窗改由消息循环投递。
    // 旧实现把 lock(promptGate) 放在 UI 线程的异常回调里：只要弹窗期间有其它线程持有该锁，
    // UI 线程就会在异常处理路径上被同步阻塞；而 MessageBox 自身泵消息又会让重入的异常
    // 再走一遍节流判断，异常风暴时界面表现为假死。现在异常回调栈里只剩「写日志 + 抢窗口 + Post」。
    private static long lastPromptTicks = 0;
    private static Form uiForm;          // Main 里创建的主窗体，仅用于把异常提示 Post 回 UI 线程
    private const int PromptThrottleSeconds = 30;

    /// <summary>
    /// 无锁抢占「提示窗口」：距上次提示满 seconds 秒才返回 true，且只有 CAS 成功的调用者拿到。
    /// 用 Interlocked 而不是 lock —— 这段代码跑在 UI 线程的异常处理路径上，不允许有争锁阻塞。
    /// </summary>
    private static bool TryEnterPromptWindow(int seconds)
    {
        long now = DateTime.Now.Ticks;
        long prev = Interlocked.Read(ref lastPromptTicks);
        if (prev != 0)
        {
            long gapTicks = now - prev;
            if (gapTicks > 0 && TimeSpan.FromTicks(gapTicks).TotalSeconds < seconds) return false;
        }
        return Interlocked.CompareExchange(ref lastPromptTicks, now, prev) == prev;
    }

    private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
    {
        string detail = (e == null || e.Exception == null) ? "" : e.Exception.ToString();
        Diag("UI 线程异常：" + detail);
        // 只写日志不提示等于用户侧完全无感知：这里给一次提示，并做 30 秒节流避免连环弹窗
        if (!TryEnterPromptWindow(PromptThrottleSeconds)) return;
        string firstLine = detail;
        int nl = firstLine.IndexOf('\n');
        if (nl > 0) firstLine = firstLine.Substring(0, nl);
        if (firstLine.Length > 300) firstLine = firstLine.Substring(0, 300) + " …";
        // 异步投递：异常回调栈立刻返回，界面不会被模态框卡在异常现场
        Form f = uiForm;
        if (f != null && !f.IsDisposed && f.IsHandleCreated)
        {
            try
            {
                f.BeginInvoke((MethodInvoker)delegate { ShowThreadExceptionBox(firstLine); });
                return;
            }
            catch (Exception postEx) { Note.Swallow("Program.UiPost", postEx); }
        }
        // 窗体还没起来 / 句柄未建（早期异常）：只能同步弹，否则用户完全无感知
        ShowThreadExceptionBox(firstLine);
    }

    private static void ShowThreadExceptionBox(string firstLine)
    {
        try
        {
            MessageBox.Show(
                "程序内部出现异常，已记录到本地日志文件，可以继续使用。\r\n\r\n"
                + firstLine + "\r\n\r\n日志：" + AppPaths.DiagFile,
                "REM-GUI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
    }

    private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        string detail = (e == null ? "" : Convert.ToString(e.ExceptionObject));
        Diag("未捕获异常：" + detail);
        // 进程即将终止，必须给出可见提示，否则用户只看到窗口凭空消失
        try
        {
            MessageBox.Show(
                "REM-GUI 遇到无法恢复的错误，需要退出。\r\n\r\n详情已写入：" + AppPaths.DiagFile,
                "REM-GUI", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
    }

    private static void Diag(string msg)
    {
        try
        {
            string path = AppPaths.DiagFile;
            if (string.IsNullOrEmpty(path)) return;
            // 崩溃详情里可能带完整 URL / 请求头 / 密钥参数，落盘前必须过掩码
            msg = Mask.Secret(msg);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [Program] " + msg + "\r\n",
                new UTF8Encoding(false));
        }
        catch (Exception __ex) { Note.Swallow(__ex); }
    }
}
