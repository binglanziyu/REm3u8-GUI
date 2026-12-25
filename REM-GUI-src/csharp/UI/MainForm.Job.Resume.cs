// =====================================================================
//  UI\MainForm.Job.Resume.cs — MainForm 的续传发现与载入分区（partial 拆分）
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
        private void ReportResumeTasks()
        {
            // P2-4：与 DrainStartupDrop 共用扫描互斥标志。原来两者各自扫保存目录 + 写状态栏，
            // 启动瞬间先报「有 N 个未完成任务」，紧接着被「已接收外部链接」盖掉，用户看不到有续传可拖。
            if (Interlocked.CompareExchange(ref scanBusy, 1, 0) != 0) return;
            try
            {
                ReportResumeTasksCore();
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
            finally { Interlocked.Exchange(ref scanBusy, 0); }
        }

        private void ReportResumeTasksCore()
        {
            try
            {
                string dir = cfg.SaveDir;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.resume.json");
                if (files.Length == 0) return;
                log.Warn(">> 保存目录里有 " + files.Length + " 个未完成任务，拖进窗口即可续传");
                for (int i = 0; i < files.Length && i < 5; i++)
                {
                    log.Dim("   " + Path.GetFileName(files[i]));
                }
            }
            catch (Exception __ex) { Note.Swallow(__ex); }
        }

        private void LoadResumeFile(string path)
        {
            try
            {
                // 上一次拖入的 resume 还在探活：直接忽略，避免两个探测各自 BeginRun
                if (resumeProbing)
                {
                    SetStatus("正在校验续传链接，请稍候", Theme.Orange);
                    return;
                }
                JVal j = JVal.Parse(File.ReadAllText(path, Encoding.UTF8));
                // resume 文件的历史版本可能由乱码文本写出：字段逐个过一遍修复
                string url = Enc.Repair(j.GetStr("url", ""));
                string dir = j.GetStr("saveDir", "");
                string name = Enc.Repair(j.GetStr("name", ""));
                string tmp = j.GetStr("tmp", "");
                if (url.Length == 0)
                {
                    SetStatus("续传文件无效", Theme.Red);
                    return;
                }
                if (state != RunState.Idle)
                {
                    SetStatus("请先暂停当前任务", Theme.Orange);
                    return;
                }
                txtUrl.Text = url;
                if (dir.Length > 0) txtDir.Text = dir;
                if (name.Length > 0) txtName.Text = name;

                CollectConfig();
                string exe = ResolveEngineExe();
                if (exe.Length == 0 || !File.Exists(exe))
                {
                    log.Err("未找到引擎，无法续传");
                    return;
                }
                // 分片目录不存在或已被清空时不能假装还能续传：明确告知从头下载，
                // 并把 tmp 置空交给 ArgBuilder 重新生成（否则引擎会在空目录里“续传”出 0 分片）
                // P1-1：tmp 是纯文本，先校验归属——只有落在本任务 .parts\<名字> 之下才认，
                // 否则可能把 --tmp-dir 指到无关目录、下载成功后再被 PruneParts 整树删除
                if (tmp.Length > 0)
                {
                    string effDir = dir.Length > 0 ? dir : cfg.SaveDir;
                    if (!ArgBuilder.OwnedResumeTmp(effDir, name, url, tmp))
                    {
                        log.Warn(">> 续传文件里的临时目录不属于本次任务，已忽略并重建：" + tmp);
                        log.Dim(">> 判定口径：临时目录必须位于 " + Path.Combine(effDir, ".parts") + " 下且与任务名一致");
                        SetStatus("临时目录异常，已按新任务重建", Theme.Orange);
                        tmp = "";
                    }
                }
                if (tmp.Length > 0 && !PartsAlive(tmp))
                {
                    log.Warn(">> 分片已丢失，将从头下载：" + tmp);
                    SetStatus("分片已丢失，将从头下载", Theme.Orange);
                    tmp = "";
                }
                if (tmp.Length == 0)
                {
                    log.Info(">> 续传：" + name + "  （无可用分片，按新任务下载）");
                }
                else
                {
                    log.Info(">> 续传：" + name + "  临时目录 " + tmp);
                    log.Dim(">> 续传将沿用原临时目录，文件名保持不变");
                }
                string ff = AppPaths.FindTool(AppPaths.FFmpegName);
                // P0-7：目录取本次解析出来的 dir，不再回读 txtDir——起跑链路一律不吃输入框的现况
                // 程序不代建目录：续传目标目录不存在就当场说清楚，不在磁盘上悄悄补一个空文件夹
                string rdir = dir.Length > 0 ? dir : txtDir.Text.Trim();
                if (!Directory.Exists(rdir))
                {
                    log.Err("续传取消：保存目录不存在 " + rdir);
                    SetStatus("保存目录不存在", Theme.Red);
                    return;
                }
                // 不再直接 BeginRun：resume 里存的是上次抓到的地址，token 可能早已过期，
                // 闷头续传要白跑 10 次重试（实测 15 秒）才报错。先 HEAD 探一次再决定
                ProbeResumeUrlThenRun(url, dir, exe, ff, tmp, name);
            }
            catch (Exception ex)
            {
                log.Err("读取续传文件失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 续传前的链接探活：HEAD 一次原地址，403/401 就地中止续传。
        /// 必须放在后台线程——网络请求在 UI 线程会卡住窗口（最长 8 秒）。
        /// </summary>
        private void ProbeResumeUrlThenRun(string url, string dir, string exe, string ff, string tmp, string name)
        {
            resumeProbing = true;
            resumeProbeSeq++;
            resumeProbeAt = DateTime.Now;   // P1-8 看门狗起点，OnTick 里超时强制复位
            int mySeq = resumeProbeSeq;
            SetStatus("正在校验续传链接…", Theme.Dim);
            log.Dim(">> 续传前先校验链接是否仍然有效（HEAD 一次，不下载内容）");
            AppConfig cfgSnap = ConfigSnapshot();     // P0-2：后台只拿快照
            string headers = cfgSnap == null ? "" : cfgSnap.Headers;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int st = 0;
                try { st = Http.Head(url, cfgSnap, headers, 8000); }
                catch (Exception __ex) { Note.Swallow(__ex); st = 0; }
                try
                {
                    BeginInvoke(new Action(delegate { OnResumeProbeDone(url, dir, exe, ff, tmp, name, st, mySeq); }));
                }
                catch (Exception __ex2) { Note.Swallow(__ex2); }
            });
        }

        /// <summary>
        /// 探活看门狗（P1-8）：超过 15 秒还没等到回调就强制复位。
        /// 后台 HEAD 只给网络请求封了 8s 上限，回调本身（BeginInvoke、解析）没有兜底；
        /// resumeProbing 一旦卡住，之后每次拖入 resume 都只会看到"正在校验，请稍候"，用户没有任何出口。
        /// 复位时顺手把批次号 +1，让迟到的旧回调被丢弃。
        /// </summary>
        private void CheckResumeProbeTimeout()
        {
            if (!resumeProbing) return;
            if (resumeProbeAt == DateTime.MinValue)
            {
                // 兼容老路径：只置了标记、没记起点，就从这一刻开始计
                resumeProbeAt = DateTime.Now;
                return;
            }
            if ((DateTime.Now - resumeProbeAt).TotalSeconds < 15) return;
            resumeProbing = false;
            resumeProbeAt = DateTime.MinValue;
            resumeProbeSeq++;
            log.Warn(">> 续传链接校验超过 15 秒仍未返回，已强制复位：可以重新拖入 resume 文件或右键继续下载");
            SetStatus("续传校验超时，已复位", Theme.Orange);
        }

        /// <summary>探活结果回到 UI 线程再落地：只有这里会真正发起续传或中止。</summary>
        private void OnResumeProbeDone(string url, string dir, string exe, string ff, string tmp, string name, int status, int seq)
        {
            // 看门狗已经判定超时、或用户又重新发起了一轮探活：这次结果过期了，不能再改状态
            if (seq != resumeProbeSeq)
            {
                log.Dim(">> 已忽略过期的续传校验结果（HTTP " + status + "）");
                return;
            }
            resumeProbing = false;
            resumeProbeAt = DateTime.MinValue;
            if (IsDisposed) return;
            if (status == 401 || status == 403)
            {
                // 与预检同一口径：链接需要鉴权或已失效。签名过期的地址重试多少次都是 403，
                // 所以既不进补片、也不重试，直接把结论给用户
                log.Err(">> 续传中止：续传链接已过期（HTTP " + status + "），请重新获取链接");
                log.Dim(">> 与预检口径一致：链接需要鉴权或已失效，请刷新 Cookie/Header 后重试；旧链接签名过期后无法靠重试恢复");
                SetStatus("续传链接已过期，请重新获取链接", Theme.Red);
                return;
            }
            if (state != RunState.Idle)
            {
                SetStatus("请先暂停当前任务", Theme.Orange);
                return;
            }
            if (status > 0) log.Dim(">> 续传链接可访问（HTTP " + status + "），继续续传");
            else log.Dim(">> 续传链接未能探活（网络异常或无响应），仍按原链接尝试续传");
            try
            {
                BeginRun(null, url, dir, exe, ff, tmp, name);
            }
            catch (Exception ex)
            {
                log.Err("续传启动失败：" + ex.Message);
            }
        }

        /// <summary>续传分片目录是否真的还有内容：不存在或空目录都当作「分片已丢失」。</summary>
        private static bool PartsAlive(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
                return Directory.GetFileSystemEntries(dir).Length > 0;
            }
            catch (Exception __ex)
            {
                Note.Swallow(__ex);
                return false;
            }
        }
    }
}
