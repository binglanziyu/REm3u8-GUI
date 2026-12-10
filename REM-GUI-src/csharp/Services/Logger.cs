// =====================================================================
//  Services\Logger.cs — 环形日志：内存待刷队列 + 单写线程落盘（P1-4）
//
//  早前 Add() 在锁里直接 file.WriteLine()，Diag() 更是在每条诊断上都
//  File.AppendAllText + FileInfo 各一次：调用方既有 UI 线程也有引擎读取线程，
//  磁盘一慢（机械盘、杀软扫描、日志目录在网络盘）就把整条调用链堵在锁上。
//  现在：调用方只做「掩码 + 入队」，落盘全部交给唯一的写线程，
//  会话日志与诊断日志都在写线程里按批写，锁内一律不碰磁盘。
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

using Rem.Core;
namespace Rem.Services
{
    public sealed class LogItem
    {
        public string Text = "";
        public int Argb = Colors.Default;
        // P2-5：界面显示被截断时，这里保留掩码后的完整原文（未截断则为 null）
        public string Full;
        public LogItem(string text, int argb) { Text = text; Argb = argb; }
        public LogItem(string text, int argb, string full) { Text = text; Argb = argb; Full = full; }
    }

    public sealed class Logger
    {
        // gate 只保护内存队列：进出都很短，里面绝不出现任何磁盘调用
        private readonly object gate = new object();
        // ioGate 只给写线程与 Open/Close/Flush 用，磁盘 IO 全部发生在它里面
        private readonly object ioGate = new object();

        private readonly List<LogItem> pending = new List<LogItem>();
        // 待落盘的会话日志行（已掩码的完整原文）
        private readonly Queue<string> writeQ = new Queue<string>();
        // 待落盘的诊断日志行：攒一批一次 AppendAllText，不再每条开关一次文件
        private readonly Queue<string> diagQ = new Queue<string>();
        private readonly Dictionary<string, DateTime> diagSeen = new Dictionary<string, DateTime>();

        private StreamWriter file;
        private string filePath = "";
        private Thread thWriter;
        private readonly AutoResetEvent evData = new AutoResetEvent(false);
        private volatile bool writerStop = false;
        // 落盘整体失效（目录不可写、磁盘满等）时置真：界面据此常驻提示"日志未落盘"（D18）
        private volatile bool diskBroken = false;

        // 界面待刷上限：界面一次最多渲染几千行，超出说明界面被拖住了，丢最旧并记账
        private const int MaxPending = 4000;
        private int pendingDropped = 0;
        // 待落盘上限：写线程被磁盘拖死时的兜底，超了丢最旧的整行并留痕
        private const int MaxWriteQ = 20000;
        private int writeDropped = 0;
        // 诊断待写上限：诊断本身是排障用的，堆太多反而失真
        private const int MaxDiagQ = 500;

        // 诊断日志保留策略：单文件超过 2 MB 即滚动为 diag.1.log，防止长跑用户日志无限增长（重构方案第 4 章 E4）
        private const long DiagMaxBytes = 2L * 1024 * 1024;
        // 诊断日志累计条数：界面据此显示"本次会话已记录 N 条内部错误"（重构方案第 4 章 E3）
        private static int diagCount = 0;
        // 诊断文件的当前大小估算：-1 表示还没量过，量过一次后按写入量累加，免去每条都 FileInfo
        private long diagFileBytes = -1;

        /// <summary>本次会话已写入诊断日志的条数（去重后真正落盘的那部分）。</summary>
        public static int DiagCount { get { return diagCount; } }

        public string FilePath { get { return filePath; } }

        /// <summary>日志文件是否已无法写入（true = 只有界面日志，磁盘上没有会话日志）。</summary>
        public bool DiskBroken { get { return diskBroken; } }

        // ------------------------------------------------------------
        //  写线程：唯一的落盘者
        // ------------------------------------------------------------

        private void EnsureWriter()
        {
            if (thWriter != null) return;
            lock (gate)
            {
                if (thWriter != null) return;
                Thread t = new Thread(WriteLoop);
                t.IsBackground = true;
                t.Name = "logger-writer";
                thWriter = t;
                t.Start();
            }
        }

        private void WriteLoop()
        {
            List<string> batch = new List<string>(512);
            while (true)
            {
                try { evData.WaitOne(500); }
                catch (Exception __ex) { Note.Swallow(__ex); }
                bool stop;
                batch.Clear();
                List<string> diag = null;
                lock (gate)
                {
                    stop = writerStop;
                    while (writeQ.Count > 0 && batch.Count < 512) batch.Add(writeQ.Dequeue());
                    if (diagQ.Count > 0)
                    {
                        diag = new List<string>(diagQ.Count);
                        while (diagQ.Count > 0) diag.Add(diagQ.Dequeue());
                    }
                    // 还有余量就自己叫醒自己，别等下一次外部信号
                    if (writeQ.Count > 0 || diagQ.Count > 0) evData.Set();
                }
                if (batch.Count > 0 || (diag != null && diag.Count > 0))
                {
                    lock (ioGate)
                    {
                        if (batch.Count > 0) WriteSessionLocked(batch);
                        if (diag != null && diag.Count > 0) WriteDiagLocked(diag);
                    }
                }
                if (stop && batch.Count == 0 && (diag == null || diag.Count == 0)) return;
            }
        }

        /// <summary>会话日志整批落盘（调用方必须已持有 ioGate）。</summary>
        private void WriteSessionLocked(List<string> lines)
        {
            if (file == null) return;
            try
            {
                for (int i = 0; i < lines.Count; i++) file.WriteLine(lines[i]);
                file.Flush();
            }
            catch (Exception ex)
            {
                // 写盘失败就把句柄扔掉，别让后续每一行都白抛一次异常
                try { file.Close(); } catch (Exception __ex) { Note.Swallow(__ex); }
                file = null;
                diskBroken = true;
                Diag("写会话日志失败，已停止落盘：" + ex.Message, "Logger.Add");
            }
        }

        /// <summary>诊断日志整批追加（调用方必须已持有 ioGate）。</summary>
        private void WriteDiagLocked(List<string> lines)
        {
            string target = AppPaths.DiagFile;
            if (string.IsNullOrEmpty(target)) return;   // 目录初始化失败时不要把诊断也一起吞成异常
            try
            {
                if (diagFileBytes < 0)
                {
                    FileInfo fi0 = new FileInfo(target);
                    diagFileBytes = fi0.Exists ? fi0.Length : 0;
                }
                if (diagFileBytes >= DiagMaxBytes)
                {
                    if (RotateDiag(target)) diagFileBytes = 0;
                }
                StringBuilder sb = new StringBuilder(lines.Count * 96);
                for (int i = 0; i < lines.Count; i++)
                {
                    sb.Append(lines[i]);
                    sb.Append("\r\n");
                }
                string block = sb.ToString();
                File.AppendAllText(target, block, Encoding.UTF8);
                diagFileBytes += Encoding.UTF8.GetByteCount(block);
                Interlocked.Add(ref diagCount, lines.Count);
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        // ------------------------------------------------------------
        //  会话日志
        // ------------------------------------------------------------

        /// <summary>
        /// 切换到新的会话日志文件。与 Close/Flush 争 ioGate，写线程不会在换句柄时写坏旧文件。
        /// </summary>
        public void OpenFile(string path)
        {
            EnsureWriter();
            lock (ioGate)
            {
                try
                {
                    if (file != null)
                    {
                        try { file.Flush(); file.Close(); }
                        catch (Exception __ex) { Note.Swallow(__ex); }
                        file = null;
                    }
                    filePath = path;
                    // 目录被手工删掉（dist\logs）时自己补建，别让整个会话日志静默失效
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 8192);
                    file = new StreamWriter(fs, new UTF8Encoding(false));
                    file.AutoFlush = false;
                    file.WriteLine("===== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 会话开始 =====");
                    diskBroken = false;
                }
                catch (Exception ex)
                {
                    file = null;
                    diskBroken = true;
                    Diag("打开会话日志失败：" + ex.Message, "Logger.OpenFile");
                }
            }
        }

        public void CloseFile()
        {
            // 先把队列排空再关句柄：退出时最后几十行不能丢在内存里
            DrainPending(1000);
            lock (ioGate)
            {
                writerStop = true;
                try { evData.Set(); } catch (Exception __ex) { Note.Swallow(__ex); }
                if (file != null)
                {
                    try { file.Flush(); file.Close(); }
                    catch (Exception __ex) { Note.Swallow(__ex); }
                    file = null;
                }
            }
        }

        // P2-5：界面侧的收口长度。早前是「砍掉第 2000 字符之后全部」，长命令行的尾部
        // （真实 URL、目标路径、--key 值）和异常堆栈的最内层帧全在被砍掉的那一半里，
        // 等于把排障最需要的两段都丢了。改成「保头部 + 保尾部 + 中间标注省略」。
        private const int ViewHeadChars = 1200;
        private const int ViewTailChars = 600;
        // 被截断过的完整原文只留最近 200 条：右键「查看这一行完整内容」足够用，也不会长跑吃内存
        private const int MaxTruncRecs = 200;
        private const int TruncKeyLen = 24;

        private static readonly object truncGate = new object();
        private static readonly Dictionary<string, string> truncFull = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Queue<string> truncKeys = new Queue<string>();
        private static int truncatedCount = 0;

        /// <summary>本次会话界面被截断过的行数（两侧差异排查用）。</summary>
        public static int TruncatedCount { get { lock (truncGate) { return truncatedCount; } } }

        /// <summary>
        /// 由界面显示行反查完整原文：拿前 24 个字符当键（截断只发生在中段，头部一定在）。
        /// 没截断过的行原样返回，调用方无需区分。
        /// </summary>
        public static string FullFor(string shownLine)
        {
            if (string.IsNullOrEmpty(shownLine)) return shownLine;
            string key = shownLine.Length <= TruncKeyLen ? shownLine : shownLine.Substring(0, TruncKeyLen);
            lock (truncGate)
            {
                string full;
                if (truncFull.TryGetValue(key, out full)) return full;
            }
            return shownLine;
        }

        private static string BuildTruncatedView(string full)
        {
            if (full == null) return "";
            if (full.Length <= ViewHeadChars + ViewTailChars) return full;
            string head = full.Substring(0, ViewHeadChars);
            string tail = full.Substring(full.Length - ViewTailChars);
            RememberTruncated(head.Substring(0, head.Length < TruncKeyLen ? head.Length : TruncKeyLen), full);
            return head
                + "  …（中间省略 " + (full.Length - ViewHeadChars - ViewTailChars) + " 字符，右键可看完整内容）…  "
                + tail;
        }

        private static void RememberTruncated(string key, string full)
        {
            lock (truncGate)
            {
                truncatedCount++;
                if (truncFull.ContainsKey(key)) return;
                truncFull[key] = full;
                truncKeys.Enqueue(key);
                while (truncKeys.Count > MaxTruncRecs)
                {
                    string old = truncKeys.Dequeue();
                    truncFull.Remove(old);
                }
            }
        }

        public void Add(string text, int argb)
        {
            if (text == null) return;
            // 落盘前统一过一遍凭证掩码（HLS 密钥 / Cookie / Authorization / ?token= 等）。
            // 这里是日志的最后一闸：调用方哪怕漏了打码，也不会有明文密钥写进日志文件。
            // 先修 mojibake 再打码：乱码文本里的密钥/URL 同样要按原文判定（Enc 只在疑似乱码时动手）
            string full = Mask.Secret(Enc.Repair(text));
            // 只在界面侧收敛长度；落盘保留完整的（已掩码）原文，排障时首尾信息都不能丢
            string view = BuildTruncatedView(full);
            string clipped = object.ReferenceEquals(view, full) ? null : full;
            EnsureWriter();
            lock (gate)
            {
                pending.Add(new LogItem(view, argb, clipped));
                if (pending.Count > MaxPending)
                {
                    int drop = pending.Count - MaxPending;
                    pending.RemoveRange(0, drop);
                    pendingDropped += drop;
                }
                if (writeQ.Count >= MaxWriteQ)
                {
                    // 写线程被磁盘拖死（机械盘、杀软扫描）时的兜底：丢最旧的整行，别无限吃内存
                    int drop = MaxWriteQ / 4;
                    for (int i = 0; i < drop && writeQ.Count > 0; i++) writeQ.Dequeue();
                    writeDropped += drop;
                    writeQ.Enqueue("[日志落盘跟不上] 已丢弃最旧 " + writeDropped + " 行");
                }
                writeQ.Enqueue(full);
            }
            try { evData.Set(); } catch (Exception __ex) { Note.Swallow(__ex); }
        }

        public void Info(string text) { Add(text, Colors.Default); }
        public void Ok(string text) { Add(text, Colors.Green); }
        public void Warn(string text) { Add(text, Colors.Orange); }
        public void Err(string text) { Add(text, Colors.Red); }
        public void Dim(string text) { Add(text, Colors.Dim); }

        /// <summary>取走全部待刷条目（UI 线程批量渲染）。纯内存操作，不碰磁盘。</summary>
        public List<LogItem> Drain()
        {
            lock (gate)
            {
                if (pending.Count == 0 && pendingDropped == 0) return null;
                List<LogItem> copy = new List<LogItem>(pending.Count + 1);
                if (pendingDropped > 0)
                {
                    copy.Add(new LogItem("[界面日志过快] 已省略最旧 " + pendingDropped + " 行（完整内容见日志文件）", Colors.Orange));
                    pendingDropped = 0;
                }
                copy.AddRange(pending);
                pending.Clear();
                return copy;
            }
        }

        /// <summary>
        /// 兼容入口（UI 每 10 拍会调一次）：只叫醒写线程 + 顺手刷一下当前句柄，
        /// 不排队等写线程。早前在锁里直接 Flush，磁盘一慢同样会把界面拖住。
        /// </summary>
        public void FlushFile()
        {
            try { evData.Set(); } catch (Exception __ex) { Note.Swallow(__ex); }
            if (!Monitor.TryEnter(ioGate)) return;   // 写线程正在写盘：这一拍跳过，不阻塞任何调用方
            try
            {
                if (file != null) file.Flush();
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            finally { Monitor.Exit(ioGate); }
        }

        /// <summary>最多等约 ms 毫秒把待落盘队列排空（只给关闭/清理日志这类收尾路径用）。</summary>
        private void DrainPending(int ms)
        {
            try
            {
                int rounds = ms / 50;
                if (rounds < 1) rounds = 1;
                for (int i = 0; i < rounds; i++)
                {
                    int n;
                    lock (gate) { n = writeQ.Count + diagQ.Count; }
                    if (n == 0) return;
                    try { evData.Set(); } catch (Exception __ex) { Note.Swallow(__ex); }
                    Thread.Sleep(50);
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>
        /// 诊断日志：同一条目 5 秒内去重，避免刷盘。这里只入队，写盘由写线程按批完成。
        /// 去重键取「tag + 消息前 60 字」——消息里已带异常类型名（Note.Sink 注入时拼成
        /// "[swallow] tag :: 类型: 消息"），故不同类型异常不会被同一 tag 折叠成一条。
        /// </summary>
        public void Diag(string msg, string tag)
        {
            try
            {
                // 诊断日志同样过掩码：历史上的 diag.log 里出现过明文 HLS 密钥串
                msg = Mask.Secret(Enc.Repair(msg));
                string key = (tag == null ? "" : tag) + "|" + Head60(msg);
                DateTime now = DateTime.Now;
                EnsureWriter();
                lock (gate)
                {
                    DateTime last;
                    if (diagSeen.TryGetValue(key, out last))
                    {
                        if ((now - last).TotalSeconds < 5) return;
                    }
                    if (diagSeen.Count > 500) diagSeen.Clear();
                    diagSeen[key] = now;
                    diagQ.Enqueue(now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + (tag == null ? "diag" : tag) + "] " + msg);
                    while (diagQ.Count > MaxDiagQ) diagQ.Dequeue();
                }
                try { evData.Set(); } catch (Exception __ex) { Note.Swallow(__ex); }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        /// <summary>去重键只取消息前 60 字：尾部差异（时间戳、行号、临时路径）不该另开一条。</summary>
        private static string Head60(string msg)
        {
            if (msg == null) return "";
            if (msg.Length <= 60) return msg;
            return msg.Substring(0, 60);
        }

        /// <summary>diag.log 超过 2 MB 时滚动为同目录 diag.1.log（旧档直接覆盖，只保留一代）。</summary>
        private static bool RotateDiag(string path)
        {
            string dir = Path.GetDirectoryName(path);
            string bak = Path.Combine(dir, "diag.1.log");
            try
            {
                if (File.Exists(bak)) File.Delete(bak);
                File.Move(path, bak);
                return true;
            }
            catch (Exception __ex) { Note.Swallow(__ex); return false; }
        }
    }
}
