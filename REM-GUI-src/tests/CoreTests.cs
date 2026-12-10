// =====================================================================
//  tests\CoreTests.cs — 零依赖断言测试（不引入 xUnit/Pester，保持单 exe 工程）
//  覆盖：Core 纯函数（ArgQ / Mask / Ver / Fmt / Safe / Fs / Json）
//        Services 纯逻辑（AppConfig.Clamp / SpeedArg / ToMB）
//        Engine 纯计算（ArgBuilder.HeaderLines / GuessNameFromUrl / UniqueName）
//  用法：powershell -File src\build_csharp.ps1 -Test
// =====================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Rem.Core;
using Rem.Engine;
using Rem.Services;

namespace Rem.Tests
{
    public static class Entry
    {
        private static int pass;
        private static int fail;
        private static readonly List<string> failures = new List<string>();

        private static void Ok(bool cond, string name)
        {
            if (cond) { pass++; return; }
            fail++;
            failures.Add(name);
            Console.WriteLine("[FAIL] " + name);
        }

        private static void Eq(string expect, string actual, string name)
        {
            bool same = string.Equals(expect, actual, StringComparison.Ordinal);
            Ok(same, name + "  (expect=[" + expect + "] actual=[" + actual + "])");
        }

        private static void Eq(double expect, double actual, string name)
        {
            Ok(Math.Abs(expect - actual) < 0.0001, name + "  (expect=" + expect + " actual=" + actual + ")");
        }

        private static void Eq(int expect, int actual, string name)
        {
            Ok(expect == actual, name + "  (expect=" + expect + " actual=" + actual + ")");
        }

        /// <summary>取 "--name value" 形式参数的值，缺失时返回 "&lt;none&gt;"，便于一条 Eq 断言"有没有"和"值对不对"。</summary>
        private static string ArgVal(List<string> args, string name)
        {
            int i = args.IndexOf(name);
            if (i < 0 || i + 1 >= args.Count) return "<none>";
            return args[i + 1];
        }

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            TestArgQ();
            TestMask();
            TestVer();
            TestFmt();
            TestSafe();
            TestFs();
            TestJson();
            TestConfig();
            TestUpdateManifest();
            TestArgBuilder();
            TestProgress();
            TestSegmentPatcher();
            TestSponsorAndTmpGuard();

            Console.WriteLine();
            Console.WriteLine("pass=" + pass + "  fail=" + fail);
            if (fail > 0)
            {
                Console.WriteLine("---- 失败项 ----");
                for (int i = 0; i < failures.Count; i++) Console.WriteLine("  " + failures[i]);
                return 1;
            }
            Console.WriteLine("ALL PASS");
            return 0;
        }

        // ---------------- 赞助提醒频率（收敛 / 周期 / 到期） ----------------
        // ---------------- 续传临时目录归属校验（P1-1） ----------------
        private static void TestSponsorAndTmpGuard()
        {
            // ---- 频率收敛：任何脏值都必须落到默认「每周一次」 ----
            Eq(Sponsor.FreqDay, Sponsor.NormalizeFreq("day"), "频率: day 原样保留");
            Eq(Sponsor.FreqDay, Sponsor.NormalizeFreq("DAY"), "频率: 大写 DAY 也认");
            Eq(Sponsor.FreqWeek, Sponsor.NormalizeFreq("week"), "频率: week 原样保留");
            Eq(Sponsor.FreqWeek, Sponsor.NormalizeFreq(""), "频率: 空串 → 默认每周");
            Eq(Sponsor.FreqWeek, Sponsor.NormalizeFreq(null), "频率: null → 默认每周");
            Eq(Sponsor.FreqWeek, Sponsor.NormalizeFreq("monthly"), "频率: 未知值 monthly → 默认每周");
            Eq(Sponsor.FreqWeek, Sponsor.NormalizeFreq(" day "), "频率: 带空格不认（严格匹配，避免手改配置蒙对）");
            Eq(Sponsor.FreqWeek, Sponsor.FreqDefault, "频率: 默认值即每周一次");
            Eq("每周一次", Sponsor.FreqLabel("week"), "频率文案: week → 每周一次");
            Eq("每日一次", Sponsor.FreqLabel("day"), "频率文案: day → 每日一次");
            Eq("每周一次", Sponsor.FreqLabel("bad"), "频率文案: 脏值按每周一次显示");

            // ---- 周期小时数 ----
            Eq(24, Sponsor.PeriodHours("day"), "周期: 每日一次 = 24 小时");
            Eq(168, Sponsor.PeriodHours("week"), "周期: 每周一次 = 168 小时");
            Eq(168, Sponsor.PeriodHours("bad"), "周期: 脏值按每周 168 小时算");

            // ---- 到期判定 ----
            DateTime baseUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long baseTs = Sponsor.ToUnix(baseUtc);
            Eq(0, (int)Sponsor.ToUnix(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)), "时间戳: 纪元 0 点为 0");
            Ok(Sponsor.Due("week", 0, baseUtc), "到期: 从未弹过（0）直接到期");
            Ok(Sponsor.Due("week", baseTs, baseUtc.AddHours(168)), "到期: 每周一次满 168 小时 → 弹");
            Ok(!Sponsor.Due("week", baseTs, baseUtc.AddHours(167)), "到期: 每周一次 167 小时 → 不弹");
            Ok(Sponsor.Due("day", baseTs, baseUtc.AddHours(24)), "到期: 每日一次满 24 小时 → 弹");
            Ok(!Sponsor.Due("day", baseTs, baseUtc.AddHours(23)), "到期: 每日一次 23 小时 → 不弹");
            Ok(!Sponsor.Due("day", baseTs, baseUtc.AddHours(-5)), "到期: 时钟回拨（now 早于 last）→ 不弹，避免反复弹");
            Ok(!Sponsor.Due("day", baseTs, baseUtc), "到期: 同一时刻 → 不弹（同周期不重复弹）");

            // ---- Touch / DueNow：写入时间戳后同周期静默 ----
            AppConfig sc = new AppConfig();
            Eq("week", sc.SponsorFreq, "配置: 默认频率字段就是 week");
            Ok(sc.SponsorLastUtc == 0, "配置: 上次弹出时间默认为 0");
            Ok(Sponsor.DueNow(sc), "首次启动: 从未弹过 → 到期该弹一次");
            Sponsor.Touch(sc, baseUtc);
            Eq((int)baseTs, (int)sc.SponsorLastUtc, "Touch: 写入的 UTC 秒与传入时间一致");
            Ok(!Sponsor.Due("week", sc.SponsorLastUtc, baseUtc.AddDays(6)), "同周期: 6 天后仍不重复弹");
            Ok(Sponsor.Due("week", sc.SponsorLastUtc, baseUtc.AddDays(7)), "跨周期: 7 天后到期待弹");
            Ok(Sponsor.Due("day", sc.SponsorLastUtc, baseUtc.AddDays(1)), "改成每日后：满 24 小时即到期");

            AppConfig dirty = new AppConfig();
            dirty.SponsorFreq = "DAY";
            dirty.SponsorLastUtc = -12345;
            dirty.Clamp();
            Eq("day", dirty.SponsorFreq, "Clamp: 频率大小写被收敛成 day");
            Ok(dirty.SponsorLastUtc == 0, "Clamp: 负数时间戳被拉回 0（视为从未弹过）");
            dirty.SponsorFreq = "whatever";
            dirty.Clamp();
            Eq("week", dirty.SponsorFreq, "Clamp: 未知频率被收敛成 week");
            Ok(!Sponsor.DueNow(null), "DueNow: 配置为空一律不弹");

            // ---- 续传临时目录归属校验（P1-1）----
            string sd = Path.Combine(Path.GetTempPath(), "rem_tmpg_" + Guid.NewGuid().ToString("N"));
            Eq("", TmpGuard.Norm(""), "归一化: 空串 → 空串");
            Eq("", TmpGuard.Norm(null), "归一化: null → 空串");
            Eq(TmpGuard.Norm(sd), TmpGuard.Norm(sd + "\\"), "归一化: 去掉尾部反斜杠");
            Eq(TmpGuard.Norm(sd), TmpGuard.Norm(sd + "\\.parts\\.."), "归一化: 折叠 .. 段");

            string want = TmpGuard.Expected(sd, "demo");
            Eq(TmpGuard.Norm(Path.Combine(sd, ".parts", "demo")), want, "预期目录: <saveDir>\\.parts\\<名字>");
            Eq("", TmpGuard.Expected("", "demo"), "预期目录: saveDir 空 → 空串");
            Eq("", TmpGuard.Expected(sd, ""), "预期目录: 名字空 → 空串");

            Ok(TmpGuard.Owned(sd, "demo", want), "归属: 完全一致 → 认");
            Ok(TmpGuard.Owned(sd, "demo", Path.Combine(want, "0____")), "归属: 分片子目录 → 认");
            Ok(TmpGuard.Owned(sd, "demo", want.ToUpperInvariant()), "归属: 只差大小写 → 认（Windows 口径）");
            Ok(!TmpGuard.Owned(sd, "demo", Path.Combine(sd, ".parts", "demo2")), "归属: 同前缀 demo2 → 不认");
            Ok(!TmpGuard.Owned(sd, "demo", sd), "归属: 保存目录本身 → 不认");
            Ok(!TmpGuard.Owned(sd, "demo", Path.Combine(sd, ".parts")), "归属: .parts 父目录 → 不认");
            Ok(!TmpGuard.Owned(sd, "demo", "D:\\"), "归属: 盘根 → 不认（防止递归删整盘）");
            Ok(!TmpGuard.Owned(sd, "demo", ""), "归属: 空串 → 不认");
            Ok(!TmpGuard.Owned(sd, "demo", null), "归属: null → 不认");
            Ok(!TmpGuard.Owned("", "demo", want), "归属: saveDir 空 → 不认");

            Ok(ArgBuilder.OwnedResumeTmp(sd, "demo", "https://a.com/v.m3u8", want), "OwnedResumeTmp: 预期目录 → 认");
            Ok(!ArgBuilder.OwnedResumeTmp(sd, "demo", "https://a.com/v.m3u8", "D:\\"), "OwnedResumeTmp: 盘根 → 不认");
            Ok(!ArgBuilder.OwnedResumeTmp(sd, "demo", "https://a.com/v.m3u8", ""), "OwnedResumeTmp: 空 tmp → 不认");

            AppConfig ac = new AppConfig();
            ac.SaveDir = sd;
            BuiltArgs good = ArgBuilder.Build(ac, "https://a.com/v.m3u8", sd, "demo", "eng.exe", "", "", want, "");
            Eq(TmpGuard.Norm(want), TmpGuard.Norm(good.TmpDir), "ArgBuilder: 合法续传 tmp 被采纳");
            Eq("", good.TmpRejected, "ArgBuilder: 合法续传 tmp 不产生拒绝记录");
            Eq(TmpGuard.Norm(want), TmpGuard.Norm(ArgVal(good.Args, "--tmp-dir")), "ArgBuilder: --tmp-dir 下发的就是合法 tmp");

            BuiltArgs bad = ArgBuilder.Build(ac, "https://a.com/v.m3u8", sd, "demo", "eng.exe", "", "", "D:\\", "");
            Eq(TmpGuard.Norm(Path.Combine(sd, ".parts", "demo")), TmpGuard.Norm(bad.TmpDir), "ArgBuilder: 越界 tmp 被丢弃并重建 .parts\\<名字>");
            Eq("D:\\", bad.TmpRejected, "ArgBuilder: 越界 tmp 记入 TmpRejected 供界面提示");
            Eq(TmpGuard.Norm(Path.Combine(sd, ".parts", "demo")), TmpGuard.Norm(ArgVal(bad.Args, "--tmp-dir")), "ArgBuilder: --tmp-dir 不得下发越界路径");
        }

        // ---------------- SegmentPatcher：坏片自动补片 ----------------
        private static void TestSegmentPatcher()
        {
            int idx;
            string ext;
            Ok(SegmentPatcher.ParseIndex("12.ts", out idx, out ext) && idx == 12 && ext == ".ts", "补片索引 12.ts → 12 /.ts");
            Ok(SegmentPatcher.ParseIndex("007.ts", out idx, out ext) && idx == 7, "补片索引 007.ts → 7");
            Ok(!SegmentPatcher.ParseIndex("raw.m3u8", out idx, out ext), "补片索引 raw.m3u8 不算分片");
            Ok(!SegmentPatcher.ParseIndex("1.m4s.bak", out idx, out ext), "补片索引 1.m4s.bak 不算分片");

            string root = Path.Combine(Path.GetTempPath(), "rem_patch_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 复刻引擎目录：<tmp>\<name>\0____\<n>.ts + 同层 raw.m3u8（清单 4 片）
                string nameDir = Path.Combine(root, "demo");
                string stream = Path.Combine(nameDir, "0____");
                Directory.CreateDirectory(stream);
                File.WriteAllText(Path.Combine(nameDir, "raw.m3u8"),
                    "#EXTM3U" + "\n" + "#EXTINF:4," + "\n" + "a.ts" + "\n" +
                    "#EXTINF:4," + "\n" + "b.ts" + "\n" +
                    "#EXTINF:4," + "\n" + "c.ts" + "\n" +
                    "#EXTINF:4," + "\n" + "d.ts" + "\n" + "#EXT-X-ENDLIST" + "\n");
                Eq(4, SegmentPatcher.ExpectedCount(nameDir), "补片: 从 raw.m3u8 数出 4 片");
                for (int i = 0; i < 4; i++)
                {
                    if (i == 1) continue;   // 第 1 片制造 404 缺失
                    File.WriteAllText(Path.Combine(stream, i + ".ts"), "SEG" + i);
                }

                PatchReport dry = SegmentPatcher.Patch(root, false, null);
                Eq(4, dry.Total, "补片预演: 预期 4 片");
                Eq(1, dry.Missing, "补片预演: 缺 1 片");
                Eq(0, dry.Patched, "补片预演: 不落盘");
                Ok(!File.Exists(Path.Combine(stream, "1.ts")), "补片预演: 未创建任何文件");

                PatchReport real = SegmentPatcher.Patch(root, true, null);
                Eq(1, real.Patched, "补片执行: 补上 1 片");
                Ok(File.Exists(Path.Combine(stream, "1.ts")), "补片执行: 1.ts 已生成");
                Eq("SEG0", File.ReadAllText(Path.Combine(stream, "1.ts")), "补片执行: 用前一片顶替且内容一致");
                Eq(4, Directory.GetFiles(stream, "*.ts").Length, "补片执行: 只新增不删除，共 4 片");

                // 缺口 6/10 = 60% > 50%，但这 6 片全是「磁盘上压根没有」的未下载分片：
                // 未下载分片不进残片率闸门，必须照常顶替补齐把流程往下推。
                // （实测缺 412/517 = 79.7% 曾被整组放弃，判坏 → .bad 留证 → 顶替整条分支永远执行不到）
                string bigDir = Path.Combine(root, "big");
                string bigStream = Path.Combine(bigDir, "0____");
                Directory.CreateDirectory(bigStream);
                StringBuilder bigM3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 10; i++)
                {
                    bigM3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                File.WriteAllText(Path.Combine(bigDir, "raw.m3u8"), bigM3u.ToString());
                Eq(10, SegmentPatcher.ExpectedCount(bigDir), "补片上限: 清单 10 片");
                // 只留 0/3/6/9 共 4 片，缺 1,2,4,5,7,8 六片
                int[] bigKeep = new int[] { 0, 3, 6, 9 };
                for (int i = 0; i < bigKeep.Length; i++)
                {
                    File.WriteAllText(Path.Combine(bigStream, bigKeep[i] + ".ts"), "B" + bigKeep[i]);
                }
                PatchReport big = SegmentPatcher.Patch(bigDir, true, null);
                Eq(10, big.Total, "补片上限: 预期 10 片");
                Eq(6, big.Missing, "补片上限: 缺 6 片");
                Eq(6, big.Absent, "补片口径: 6 片全部是未下载");
                Eq(0, big.Bad, "补片口径: 没有已落盘残片");
                Eq(6, big.Patched, "补片口径: 未下载分片不受残片率闸门限制，缺口过半照样补齐");
                Eq(0, big.Skipped, "补片口径: 未下载分片不触发放弃");
                Eq(10, Directory.GetFiles(bigStream, "*.ts").Length, "补片口径: 已补齐到 10 片");

                // 未下载分片没有绝对片数上限：100 片缺 50 片也要全部补
                string rateDir = Path.Combine(root, "rate");
                string rateStream = Path.Combine(rateDir, "0____");
                Directory.CreateDirectory(rateStream);
                StringBuilder m3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 100; i++)
                {
                    m3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                File.WriteAllText(Path.Combine(rateDir, "raw.m3u8"), m3u.ToString());
                Eq(100, SegmentPatcher.ExpectedCount(rateDir), "补片比例: 清单 100 片");
                for (int i = 0; i < 50; i++) File.WriteAllText(Path.Combine(rateStream, i + ".ts"), "R" + i);

                PatchReport rate = SegmentPatcher.Patch(rateDir, true, null);
                Eq(50, rate.Missing, "补片比例: 缺 50 片");
                Eq(50, rate.Patched, "补片比例: 缺 50% 也全补，无片数硬上限");
                Eq(0, rate.Skipped, "补片比例: 未触发放弃");
                Eq(100, Directory.GetFiles(rateStream, "*.ts").Length, "补片比例: 已补齐到 100 片");

                // 越过 50% 一线也一样：100 片缺 51 片，缺的全是未下载分片，照常补齐
                string overDir = Path.Combine(root, "over");
                string overStream = Path.Combine(overDir, "0____");
                Directory.CreateDirectory(overStream);
                File.WriteAllText(Path.Combine(overDir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 49; i++) File.WriteAllText(Path.Combine(overStream, i + ".ts"), "O" + i);

                PatchReport over = SegmentPatcher.Patch(overDir, true, null);
                Eq(51, over.Absent, "补片比例: 51 片全部是未下载");
                Eq(51, over.Patched, "补片比例: 缺 51% 但都是未下载，照常补齐");
                Eq(0, over.Skipped, "补片比例: 未下载分片不触发放弃");
                Eq(100, Directory.GetFiles(overStream, "*.ts").Length, "补片比例: 已补齐到 100 片");

                // 上限可调：残片率上限同样只看已落盘残片，未下载缺口不受它约束
                string customDir = Path.Combine(root, "custom");
                string customStream = Path.Combine(customDir, "0____");
                Directory.CreateDirectory(customStream);
                File.WriteAllText(Path.Combine(customDir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 70; i++) File.WriteAllText(Path.Combine(customStream, i + ".ts"), "C" + i);

                PatchReport custom = SegmentPatcher.Patch(customDir, true, null, 20);
                Eq(30, custom.Patched, "补片上限可调: 30% 缺口全是未下载，上限 20% 也不放弃");
                Eq(0, custom.Skipped, "补片上限可调: 未下载分片不触发放弃");

                // 上限可调：同一场景上限放到 40% 时全部补齐
                string custom2Dir = Path.Combine(root, "custom2");
                string custom2Stream = Path.Combine(custom2Dir, "0____");
                Directory.CreateDirectory(custom2Stream);
                File.WriteAllText(Path.Combine(custom2Dir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 70; i++) File.WriteAllText(Path.Combine(custom2Stream, i + ".ts"), "C" + i);

                PatchReport custom2 = SegmentPatcher.Patch(custom2Dir, true, null, 40);
                Eq(30, custom2.Patched, "补片上限可调: 30% 缺口在 40% 上限内全补");
                Eq(0, custom2.Skipped, "补片上限可调: 未触发放弃");

                // 加密流：源站尾部写截断的分片「残缺但存在」，文件名合法，只看文件名永远算 Present。
                // 这类分片长度对不上 16，解密必抛 CryptographicException，必须识别成坏片并补掉
                string aesDir = Path.Combine(root, "aes");
                string aesStream = Path.Combine(aesDir, "0____");
                Directory.CreateDirectory(aesStream);
                StringBuilder aesM3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 10; i++)
                {
                    aesM3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                File.WriteAllText(Path.Combine(aesDir, "raw.m3u8"), aesM3u.ToString());
                // 10 片都在盘上：9 片是 16 对齐的完好密文，第 4 片被截断成 150 字节
                for (int i = 0; i < 10; i++)
                {
                    File.WriteAllBytes(Path.Combine(aesStream, i + ".ts"), new byte[i == 4 ? 150 : 160]);
                }

                PatchReport aesDry = SegmentPatcher.Patch(aesDir, false, null);
                Eq(1, aesDry.Missing, "加密流: 长度不齐 16 的残片被算作坏片");
                Eq(9, aesDry.Present, "加密流: 其余 16 对齐的分片仍算完好");
                Ok(!File.Exists(Path.Combine(aesStream, "4.ts.bad")), "加密流: 预演不改盘");

                PatchReport aesReal = SegmentPatcher.Patch(aesDir, true, null);
                Eq(1, aesReal.Patched, "加密流: 坏片被相邻分片顶替");
                Ok(File.Exists(Path.Combine(aesStream, "4.ts.bad")), "加密流: 坏片先改名 .bad 留证");
                Ok(new FileInfo(Path.Combine(aesStream, "4.ts")).Length == 160, "加密流: 顶替后长度对齐 16");
                int aesTsCount = 0;
                string[] aesFiles = Directory.GetFiles(aesStream);
                for (int i = 0; i < aesFiles.Length; i++)
                {
                    if (aesFiles[i].EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) aesTsCount++;
                }
                Eq(10, aesTsCount, "加密流: 补齐后仍是 10 个分片，未误增");

                // 残片率闸门本身没被取消，只是口径换成「只看已落盘残片」：
                // 20 片全在盘上，5、15 两片被截断（残片率 10%），上限收紧到 5% 就必须拒绝补残片并留痕
                string badRateDir = Path.Combine(root, "badrate");
                string badRateStream = Path.Combine(badRateDir, "0____");
                Directory.CreateDirectory(badRateStream);
                StringBuilder badRateM3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 20; i++) badRateM3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                File.WriteAllText(Path.Combine(badRateDir, "raw.m3u8"), badRateM3u.ToString());
                for (int i = 0; i < 20; i++)
                {
                    bool cut = (i == 5 || i == 15);
                    File.WriteAllBytes(Path.Combine(badRateStream, i + ".ts"), new byte[cut ? 150 : 160]);
                }
                PatchReport badRate = SegmentPatcher.Patch(badRateDir, true, null, 5);
                Eq(20, badRate.Total, "残片闸门: 预期 20 片");
                Eq(2, badRate.Bad, "残片闸门: 5、15 两片长度不齐 16 被判坏");
                Eq(0, badRate.Absent, "残片闸门: 没有未下载分片");
                Eq(0, badRate.Patched, "残片闸门: 残片率 10% 超 5% 上限，残片不补");
                Eq(2, badRate.Skipped, "残片闸门: 放弃 2 片并留痕");
                Ok(new FileInfo(Path.Combine(badRateStream, "5.ts")).Length == 150, "残片闸门: 残片保持原样，未被邻片覆盖");
                Eq(0, Directory.GetFiles(badRateStream, "*.bad").Length, "残片闸门: 没补就不该有 .bad 留证");

                // 口径分离的关键场景：残片率超限只挡残片，未下载分片照补。
                // 40 片里 10-13 没下载、5 与 25 残损；上限 2% 时残片不补（Skipped 2），
                // 但未下载的 4 片必须顶替补齐——正是这个分支保证「下载不完整」也能推进到合并
                string mixedDir = Path.Combine(root, "mixed");
                string mixedStream = Path.Combine(mixedDir, "0____");
                Directory.CreateDirectory(mixedStream);
                StringBuilder mixedM3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 40; i++) mixedM3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                File.WriteAllText(Path.Combine(mixedDir, "raw.m3u8"), mixedM3u.ToString());
                for (int i = 0; i < 40; i++)
                {
                    if (i >= 10 && i <= 13) continue;   // 未下载
                    bool cut = (i == 5 || i == 25);
                    File.WriteAllBytes(Path.Combine(mixedStream, i + ".ts"), new byte[cut ? 150 : 160]);
                }
                PatchReport mixed = SegmentPatcher.Patch(mixedDir, true, null, 2);
                Eq(40, mixed.Total, "口径分离: 预期 40 片");
                Eq(2, mixed.Bad, "口径分离: 5、25 两片判坏");
                Eq(4, mixed.Absent, "口径分离: 10-13 四片未下载");
                Eq(4, mixed.Patched, "口径分离: 残片不补，未下载的 4 片照常补齐");
                Eq(2, mixed.Skipped, "口径分离: 只放弃 2 片残片");
                Ok(File.Exists(Path.Combine(mixedStream, "10.ts")), "口径分离: 未下载分片已顶替补上");
                Ok(new FileInfo(Path.Combine(mixedStream, "5.ts")).Length == 150, "口径分离: 残片原样保留");

                // 非加密流：正常分片长度本来就五花八门，一律不许按长度判坏
                string plainDir = Path.Combine(root, "plain");
                string plainStream = Path.Combine(plainDir, "0____");
                Directory.CreateDirectory(plainStream);
                File.WriteAllText(Path.Combine(plainDir, "raw.m3u8"), aesM3u.ToString());
                int[] plainSizes = new int[] { 300, 305, 311, 320, 333, 350, 366, 371, 388, 401 };
                for (int i = 0; i < plainSizes.Length; i++)
                {
                    File.WriteAllBytes(Path.Combine(plainStream, i + ".ts"), new byte[plainSizes[i]]);
                }

                PatchReport plainDry = SegmentPatcher.Patch(plainDir, false, null);
                Eq(0, plainDry.Missing, "非加密流: 长度不齐 16 的正常分片不被判坏");
                Eq(10, plainDry.Present, "非加密流: 10 片全部算完好");
                PatchReport plainReal = SegmentPatcher.Patch(plainDir, true, null);
                Eq(0, plainReal.Patched, "非加密流: 一律不补片");

                // 判据本身单独验：样本与对齐率任一不达标都不认成加密流
                SortedDictionary<int, string> aesMap = new SortedDictionary<int, string>();
                SortedDictionary<int, string> plainMap = new SortedDictionary<int, string>();
                for (int i = 0; i < 8; i++)
                {
                    aesMap[i] = Path.Combine(aesStream, i + ".ts");
                    plainMap[i] = Path.Combine(plainStream, i + ".ts");
                }
                Ok(SegmentPatcher.LooksAesEncrypted(aesMap), "加密判据: 8 片全对齐 16 → 认定为加密流");
                Ok(!SegmentPatcher.LooksAesEncrypted(plainMap), "加密判据: 对齐率不足 → 不认定为加密流");
                Ok(!SegmentPatcher.LooksAesEncrypted(null), "加密判据: 空表不算加密流");
                Ok(SegmentPatcher.IsBrokenAesPart(Path.Combine(aesStream, "4.ts.bad")), "加密判据: 150 字节残片算坏片");
                Ok(!SegmentPatcher.IsBrokenAesPart(Path.Combine(aesStream, "0.ts")), "加密判据: 160 字节完好片不算坏片");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception) { }
            }
        }

        // ---------------- ArgQ ----------------
        private static void TestArgQ()
        {
            Eq("abc", ArgQ.Quote("abc"), "Quote 无需引号时不加引号");
            Eq("\"a b\"", ArgQ.Quote("a b"), "Quote 含空格加引号");
            Eq("\"a\\\"b\"", ArgQ.Quote("a\"b"), "Quote 内部双引号转义");
            Eq("\"\"", ArgQ.Quote(""), "Quote 空串加引号（命令行传空参数更安全）");
            Eq("\"\"", ArgQ.Quote(null), "Quote null 归一为空串再加引号");

            List<string> p = ArgQ.Split("--thread-count 16 -M format=mp4");
            Eq(4, p.Count, "Split 基本分词");
            Eq("--thread-count", p[0], "Split 首项");
            Eq("format=mp4", p[3], "Split 末项");

            List<string> q = ArgQ.Split("--save-dir \"D:\\a b\\c\"  -H \"X: 1\"");
            Eq(4, q.Count, "Split 引号内含空格不拆碎");
            Eq("\"D:\\a b\\c\"", q[1], "Split 保留引号（预览按原样还原命令行）");

            Eq(0, ArgQ.Split("   ").Count, "Split 空白串返回空列表");
            Eq(0, ArgQ.Split(null).Count, "Split null 返回空列表");

            // ---- D9 回归：token 自带引号时不得二次转义（否则引擎收到含字面引号的 header 名）----
            Eq("\"Cookie: a=b\"", ArgQ.Quote("\"Cookie: a=b\""), "Quote 预引号 token 原样保留");
            List<string> r = ArgQ.Split("--header \"Cookie: a=b\" --add-header \"Referer: https://x.com/a b\"");
            Eq(4, r.Count, "Split 预引号额外参数仍是 4 个 token");
            Eq("\"Cookie: a=b\"", ArgQ.Quote(r[1]), "Quote 不再给预引号 token 套第二层引号");
            // 展示命令行回拆后每个 token 必须与原 token 完全一致（一一对应）
            StringBuilder rebuilt = new StringBuilder();
            for (int i = 0; i < r.Count; i++)
            {
                if (i > 0) rebuilt.Append(' ');
                rebuilt.Append(ArgQ.Quote(r[i]));
            }
            List<string> again = ArgQ.Split(rebuilt.ToString());
            Eq(r.Count, again.Count, "Quote→Split 往返 token 数一致");
            bool same = true;
            for (int i = 0; i < r.Count && i < again.Count; i++)
            {
                if (r[i] != again[i]) same = false;
            }
            Ok(same, "Quote→Split 往返 token 内容一一对应");
        }

        // ---------------- Mask ----------------
        private static void TestMask()
        {
            string s1 = Mask.Secret("--custom-proxy http://user:pass@127.0.0.1:8888");
            Ok(s1.IndexOf("pass", StringComparison.Ordinal) < 0, "Secret 遮盖代理口令");
            string s2 = Mask.Secret("-H \"Cookie: SESSDATA=abc123\"");
            Ok(s2.IndexOf("abc123", StringComparison.Ordinal) < 0, "Secret 遮盖 Cookie");
            Eq("plain", Mask.Secret("plain"), "Secret 无敏感项原样返回");

            // 3.6 命令预览打码：正则带 matchTimeout，异常 fail-closed，绝不再回显明文
            string pv = Mask.Preview("--custom-hls-key ABCDEFGH --custom-hls-iv 00001111 --proxy-a x");
            Ok(pv.IndexOf("ABCDEFGH", StringComparison.Ordinal) < 0 && pv.IndexOf("00001111", StringComparison.Ordinal) < 0,
               "Preview 遮盖 KEY/IV 明文");
            Eq("--custom-hls-key", Mask.Preview("--custom-hls-key"), "Preview 参数缺值时不抛异常也不改写");
        }

        // ---------------- Ver ----------------
        private static void TestVer()
        {
            Eq("1.2.3", Ver.Normalize("v1.2.3"), "Normalize 去 v 前缀");
            Eq("1.2.3", Ver.Normalize("V1.2.3"), "Normalize 去大写 V 前缀");
            Eq("1.2.3", Ver.Normalize(" 1.2.3 "), "Normalize 去空白");
            Ok(Ver.Compare("1.2.10", "1.2.9") > 0, "Compare 数字段按数值比较");
            Ok(Ver.Compare("1.2.3", "1.2.3") == 0, "Compare 相等");
            Ok(Ver.Compare("1.0.0", "2.0.0") < 0, "Compare 小版本在前");
            Ok(Ver.Compare("0.6.0+df70f0b", "0.6.0") >= 0, "Compare 容忍构建号后缀");
        }

        // ---------------- Fmt ----------------
        private static void TestFmt()
        {
            Ok(Fmt.Bytes(0).Length > 0, "Bytes 0 有输出");
            Ok(Fmt.Bytes(1048576).IndexOf("MB", StringComparison.OrdinalIgnoreCase) >= 0, "Bytes 1 MiB 用 MB 单位");
        }

        // ---------------- Safe ----------------
        private static void TestSafe()
        {
            Eq("abc", Safe.FileName("abc"), "FileName 普通名");
            Ok(Safe.FileName("a/b\\c:d*e?f\"g<h>i|j").IndexOfAny(new char[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0,
                "FileName 清除非法字符");
            Ok(Safe.FileName("../x").IndexOf("..", StringComparison.Ordinal) < 0, "FileName 拦截路径穿越");
            Eq("https://a.com/b.m3u8", Safe.UrlFirst("https://a.com/b.m3u8 忽略我"), "UrlFirst 取首个 URL");
            Eq("first", Safe.FirstLine("first\r\nsecond"), "FirstLine 取首行");
        }

        // ---------------- Fs ----------------
        private static void TestFs()
        {
            string dir = Path.Combine(Path.GetTempPath(), "rem_gui_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string pe = Path.Combine(dir, "a.exe");
                File.WriteAllBytes(pe, new byte[] { 0x4D, 0x5A, 0x00, 0x01 });
                Ok(Fs.IsPE(pe), "IsPE 识别 MZ 头");
                Ok(!Fs.IsPE(Path.Combine(dir, "nope.exe")), "IsPE 不存在文件返回 false");

                string zip = Path.Combine(dir, "a.zip");
                File.WriteAllBytes(zip, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                Ok(Fs.IsZip(zip), "IsZip 识别 PK 头");

                string txt = Path.Combine(dir, "a.txt");
                File.WriteAllText(txt, "x");
                Ok(!Fs.IsPE(txt) && !Fs.IsZip(txt), "普通文本既非 PE 也非 ZIP");

                string mv = Path.Combine(dir, "moved.txt");
                Ok(Fs.MoveAtomic(txt, mv), "MoveAtomic 返回 true");
                Ok(File.Exists(mv) && !File.Exists(txt), "MoveAtomic 完成搬运");

                Ok(Fs.Head(zip, 2).Length == 2, "Head 读取指定字节数");
            }
            finally
            {
                Fs.TryDeleteDir(dir);
            }
        }

        // ---------------- Json ----------------
        private static void TestJson()
        {
            JVal v = JVal.Parse("{\"a\":1,\"b\":\"x\",\"c\":true,\"d\":[1,2],\"e\":{\"f\":null}}");
            Ok(v != null && v.Kind == JKind.Object, "Parse 对象");
            Eq("x", v.GetStr("b", ""), "GetStr");
            Eq(1, v.GetInt("a", -1), "GetInt");
            Ok(v.GetBool("c", false), "GetBool");
            Eq(2, v.GetArr("d").Count, "GetArr 长度");
            Ok(v.Get("e").Get("f").IsNull, "嵌套 null");
            Eq("fallback", v.GetStr("zz", "fallback"), "缺键回落默认值");

            Ok(SafeParse("not json") == null || SafeParse("not json").IsNull || SafeParse("not json").Kind == JKind.Number,
                "Parse 非法输入不抛异常");
            Ok(SafeParse("") == null || SafeParse("").IsNull, "Parse 空串得到空值");
            Ok(SafeParse("[1,") == null || SafeParse("[1,").Kind != JKind.Null, "Parse 截断数组不抛异常");
            Ok(JVal.Parse(null) == null || JVal.Parse(null).IsNull, "Parse null 安全");

            // D2 回归：畸形 token 不得让解析器原地空转（修复前这三条会死循环，测试永不返回）
            Ok(JVal.Parse("{x:1}") != null, "畸形对象 {x:1} 返回而不死循环");
            Ok(JVal.Parse("{\"a\":na}") != null, "畸形值 {\"a\":na} 返回而不死循环");
            JVal badArr = JVal.Parse("{\"a\":[1,x]}");
            Ok(badArr != null && badArr.GetArr("a").Count >= 1, "畸形数组 {\"a\":[1,x]} 返回已解析部分");

            JVal o = JVal.NewObj();
            o.Set("k", "值\"含引号");
            o.Set("n", 3);
            o.Set("b", false);
            JVal arr = JVal.NewArr();
            arr.Add(JVal.Of(1));
            o.Set("arr", arr);
            string text = o.ToJson();
            JVal back = JVal.Parse(text);
            Ok(back != null, "ToJson→Parse 往返可解析");
            if (back != null)
            {
                Eq("值\"含引号", back.GetStr("k", ""), "往返保留引号转义");
                Eq(3, back.GetInt("n", 0), "往返保留整数");
                Eq(1, back.GetArr("arr").Count, "往返保留数组");
            }
        }

        // ---------------- 进度解析（OnTick 的核心算法，纯函数可测） ----------------
        private static void TestProgress()
        {
            Progress p = new Progress();
            string spd;

            Ok(!p.Feed("普通日志一行", out spd), "Feed 非进度行返回 false");
            Ok(!p.Feed("", out spd), "Feed 空串返回 false");
            Ok(!p.Feed(null, out spd), "Feed null 返回 false");

            Ok(p.Feed("[下载] 12/51", out spd), "Feed 识别分片计数帧");
            Eq(12, p.Done, "Feed Done");
            Eq(51, p.Total, "Feed Total");
            Eq(23, p.PercentInt, "Feed 百分比向下取整");

            // 计数与百分比同帧时以计数为准，避免 Done<Total 却显示 100%
            p.Reset();
            p.Feed("50/100 100.0%", out spd);
            Eq(50, p.Done, "同帧以计数为准 Done");
            Eq(50, p.PercentInt, "同帧忽略虚高百分比");

            // 纯百分比帧：下载阶段已有「N/M」基准时不采信——RE 途中会刷子任务自己的 100.0%，
            // 采信它会把进度条顶满再打回来。进入后处理（PostPhase）后才是唯一进度源
            p.Reset();
            p.Feed("0/40", out spd);
            p.Feed("100.0%", out spd);
            Eq(0, p.Done, "下载阶段纯百分比帧不覆盖分片计数");
            Eq(0, p.PercentInt, "下载阶段子任务 100% 不把进度条顶满");
            p.PostPhase = true;
            p.Feed("100.0%", out spd);
            Eq(40, p.Done, "后处理阶段纯百分比满 100 时计数拉齐");
            p.Reset();
            Ok(!p.PostPhase, "Reset 清掉后处理标记");

            // 速度解析
            p.Reset();
            p.Feed("8/10 1.5MB/s", out spd);
            Ok(p.Speed.IndexOf("MB/s", StringComparison.Ordinal) >= 0, "Feed 解析速度单位");
            Eq("1.5 MB/s", p.Speed, "Feed 速度文本归一");

            // 越界保护：裸面板里 Done>Total 只可能来自数字噪声（两段编号拼在一起），
            // 这类行不再吃进进度；同帧带百分号的正式面板仍走 Apply 的内部截断
            p.Reset();
            Ok(!p.Feed("60/50", out spd), "Done 超 Total 的裸数字串不认作进度");
            Eq(0, p.Done, "噪声行不写入 Done");

            // 文本与重置
            p.Reset();
            Eq("0/?   --%", p.Text, "Text 初始占位");
            p.Feed("5/10", out spd);
            Ok(p.PercentInt == 50, "PercentInt 50");
            p.Reset();
            Eq(-1.0, p.Pct, "Reset 回到未开始");

            // 3.1 主干已修，缺回归断言：同一行同时给出分片计数与百分比时，主文案必须以计数为准，
            // 否则 RE 刷出的子任务 100.0% 会盖掉真实的 2/3，看起来像“已完成却缺片”
            p.Reset();
            p.Feed("2/3 90.0%", out spd);
            Ok(p.MainText.StartsWith("2/3", StringComparison.Ordinal),
               "MainText 以分片计数打头（Done=2,Total=3 时不显示 90.0%）");
            p.Reset();
            p.Feed("5/3 20.0%", out spd);
            Ok(p.MainText.StartsWith("3/3", StringComparison.Ordinal) && p.PercentInt == 100,
               "Done 超 Total 时主文案与百分比同步截断到 100%");

            // 重定向后进度帧之间既无换行也无回车，832 帧粘成一条几十 KB 的长行。
            // 必须只取最后一帧，否则界面永远定格在首帧的 0/64 0.00%
            p.Reset();
            string glue = "";
            for (int i = 0; i < 50; i++) glue += "0/64 0.00% 0.00Bps --:--:-- ";
            glue += "37/64 57.81% 512KBps 00:01:12";
            Ok(p.Feed(glue, out spd), "粘连长行仍识别为进度帧");
            Eq(37, p.Done, "粘连长行取最后一帧的 Done");
            Eq(64, p.Total, "粘连长行取最后一帧的 Total");
            Eq("00:01:12", p.Eta, "粘连长行从末帧之后取剩余时间");

            // URL 里到处是「数字/数字」，绝不能被当成分片计数
            p.Reset();
            Ok(!p.Feed("https://rr.rxjhwl.com/202612061038/64649c585fb2f2a10f521ca49c2d9281/20261202/90054550/hls/index.m3u8", out spd),
               "下载链接行不算进度帧");
            Eq(0, p.Total, "下载链接不污染 Total");
            Ok(!p.Feed("202612061038/64649c585", out spd), "超量级数字串不认作分片计数");

            // ETA：占位与日志时间戳都不能显示成剩余时间
            p.Reset();
            p.Feed("5/64 7.81% 0.00Bps --:--:--", out spd);
            Eq("", p.Eta, "ETA 占位 --:--:-- 不显示");
            p.Reset();
            p.Feed("5/64 7.81% 12:30:45.856", out spd);
            Eq("", p.Eta, "日志时间戳的毫秒尾巴不被当成 ETA");

            // 完成帧不再挂速率与剩余时间
            p.Reset();
            p.Feed("1/2 1.0MB/s 00:00:30", out spd);
            p.Feed("2/2 100.0%", out spd);
            Eq("", p.Speed, "完成帧清空速率");
            Eq("", p.Eta, "完成帧清空剩余时间");

            // 主文案带上剩余时间，且完成后不再显示
            p.Reset();
            p.Feed("5/64 7.81% 512KBps 00:01:12", out spd);
            Ok(p.MainText.IndexOf("剩 00:01:12", StringComparison.Ordinal) >= 0, "MainText 带剩余时间");
            p.Feed("64/64 100.0%", out spd);
            Ok(p.MainText.IndexOf("剩", StringComparison.Ordinal) < 0, "完成后 MainText 不再显示剩余时间");

            // 落盘分片数兜底：引擎计数卡住时用文件数反推，且只增不减、不越总数
            p.Reset();
            p.Feed("0/64 0.00%", out spd);
            Ok(p.SyncDone(16), "SyncDone 用落盘分片数反推进度");
            Eq(16, p.Done, "SyncDone 写入 Done");
            Eq(25, p.PercentInt, "SyncDone 同步百分比");
            Ok(!p.SyncDone(16), "SyncDone 不重复推进");
            // 兜底不能自己给 100%：临时目录里还有音频/字幕分片，数冒了会把「还在跑」画成「已完成」
            p.SyncDone(999);
            Eq(63, p.Done, "SyncDone 超出总数时截断到 Total-1");
            Eq(98, p.PercentInt, "SyncDone 封顶后仍不满 100%");

            // 封顶时也要清掉剩余时间，不能留着旧 ETA 挂在收口前
            p.Reset();
            p.Feed("0/64 0.00% 512KBps 00:01:12", out spd);
            p.SyncDone(999);
            Eq("", p.Eta, "SyncDone 封顶时清空剩余时间");

            // 单分片流没有任何"后面还有"的余量可留，兜底反而会抢在引擎前把条画满，直接不接管
            p.Reset();
            p.Feed("0/1 0.00%", out spd);
            Ok(!p.SyncDone(1), "单分片流不做落盘兜底");
            Eq(0, p.Done, "单分片流 Done 保持 0");

            // 上万分片的超长 HLS：同帧带 % 的正式面板放宽上限，裸计数那条路也不再被 65535 截断（F-4）
            p.Reset();
            Ok(p.Feed("12345/300000 4.11%", out spd), "大分片同帧面板仍识别为进度帧");
            Eq(300000, p.Total, "大分片面板写入 Total");
            // 面板已经证实 300000 这个分母 → 裸计数护栏同步放宽，不再整帧判否
            Ok(p.Feed("20000/300000", out spd), "面板证实分母后裸计数不再被 65535 截断");
            Eq(20000, p.Done, "放宽后裸计数写入 Done");
            Eq(6, p.PercentInt, "20000/300000 进度 6%");

            // 只有裸计数、没有面板背书时：首帧先不认，连续两帧给出同一分母才放宽
            p.Reset();
            Eq(65535, p.SegCeil, "初始护栏仍是 65535");
            Ok(!p.Feed("100/900000", out spd), "裸计数首帧超出护栏先不认");
            Eq(0, p.Total, "被拦下时 Total 保持 0");
            Ok(p.Feed("200/900000", out spd), "连续两帧同一分母时放宽护栏并接受");
            Eq(900000, p.Total, "放宽后写入 Total");
            Eq(900000, p.SegCeil, "护栏放宽到观测到的分母");
            Ok(p.SegCeil <= 2000000, "护栏硬顶不超过 MaxSegmentsFramed");

            // 分母每帧都在变（URL 里的时间戳/目录号）永远撞不出两帧一致，仍被挡住
            p.Reset();
            Ok(!p.Feed("1/202612061038", out spd), "时间戳样式的假分母被挡下");
            Ok(!p.Feed("2/202612061039", out spd), "每帧都变的大数字不会被认成总片数");
            Eq(0, p.Total, "假分母始终不写 Total");
            Eq(65535, p.SegCeil, "假分母不会放宽护栏");

            // 流信息行：引擎 stdout 被重定向后常常一个计数帧都不给（实测本地 HLS 与 fMP4+AES-128 都是 0 帧），
            // 只有「N Segments」这一行能提前给出分母；拿不到它，落盘兜底永远停在 0/?
            p.Reset();
            Ok(!p.Feed("Vid 1280x720 | 1500 Kbps | 60 Segments | ~03m00s", out spd),
               "流信息行不算进度帧（仍要原样进日志）");
            Eq(60, p.Total, "流信息行提前写入 Total");
            Eq(0, p.Done, "流信息行不写入 Done");
            Eq(0, p.PercentInt, "流信息行只给分母，进度仍是 0");
            Ok(p.SyncDone(16), "拿到 Total 后落盘兜底可以接管");
            Eq(26, p.PercentInt, "兜底按 16/60 推进");

            // 已经拿到计数帧就以帧为准：后面别的轨的行不许改分母
            p.Reset();
            p.Feed("5/64 7.81%", out spd);
            p.Feed("Aud | 128 Kbps | 12 Segments | ~03m00s", out spd);
            Eq(64, p.Total, "已有基准时流信息行不覆盖 Total");

            // 下载链接行里出现的 Segments 字样同样不能当分母来源
            p.Reset();
            p.Feed("https://cdn.example.com/a/b/8Segments/index.m3u8", out spd);
            Eq(0, p.Total, "链接行不写 Total");

        }

        private static JVal SafeParse(string t)
        {
            try { return JVal.Parse(t); }
            catch (Exception) { return null; }
        }

        // ---------------- AppConfig ----------------
        private static void TestConfig()
        {
            AppConfig c = new AppConfig();
            Ok(c.Threads > 0 && c.Retries >= 0 && c.Timeout > 0, "默认线程/重试/超时有值");
            Ok(c.SpeedArg().Length == 0, "默认不限速");

            c.SpeedMB = 5;
            Eq("5M", c.SpeedArg(), "SpeedArg 整数 M");
            c.SpeedMB = 0.5;
            Eq("0.5M", c.SpeedArg(), "SpeedArg 小数 M（500KB/s）");
            c.SpeedMB = 0.001;
            Eq("0.001M", c.SpeedArg(), "SpeedArg 最小粒度 1KB/s");
            c.SpeedMB = 12.3456;
            Eq("12.346M", c.SpeedArg(), "SpeedArg 四舍五入到 3 位");
            c.SpeedMB = 0;
            Eq("", c.SpeedArg(), "SpeedArg 0 表示不限");

            c.SpeedMB = -3;
            c.Clamp();
            Eq(0.0, c.SpeedMB, "Clamp 限速负值归零");
            c.SpeedMB = 5000;
            c.Clamp();
            Eq(999.999, c.SpeedMB, "Clamp 限速上限 999.999");

            Eq(0.8, AppConfig.ToMB(800, "KB"), "旧配置 KB 折算成 M");
            Eq(3000.0, AppConfig.ToMB(3, "GB"), "旧配置 GB 折算成 M");

            c.Threads = 9999; c.Retries = -5; c.Timeout = 0; c.LogLimit = 1;
            c.Clamp();
            Ok(c.Threads <= 256, "Clamp 线程上限");
            Ok(c.Retries >= 0, "Clamp 重试非负");
            Ok(c.Timeout >= 1, "Clamp 超时下限");
            Ok(c.LogLimit >= 20000, "Clamp 日志上限下限");

            c.PatchPercent = 100; c.Clamp();
            Eq(70, c.PatchPercent, "Clamp 补片上限最高 70");
            c.PatchPercent = 0; c.Clamp();
            Eq(1, c.PatchPercent, "Clamp 补片上限最低 1");

            // ---- 解密字段持久化：解密方式固定 AES_128；KEY/IV 只落 DPAPI 加密字段，磁盘上不能见明文 ----
            AppConfig c2 = new AppConfig();
            c2.HlsMethod = "SAMPLE_AES";           // 旧配置 / 手工塞进来的其它取值
            c2.HlsKey = "00112233445566778899aabbccddeeff";
            c2.HlsIv = "ABCDEF00112233445566778899AABBCC";
            c2.Clamp();

            AppConfig fresh = new AppConfig();
            Eq("AES_128", fresh.HlsMethod, "默认解密方式 AES_128（唯一取值）");
            Eq("AES_128", c2.HlsMethod, "Clamp 把任意旧加密方式拉回 AES_128");

            c2.HlsKey = null; c2.HlsMethod = null;
            c2.Clamp();
            Eq("", c2.HlsKey, "Clamp 把 null KEY 归一为空串");
            Eq("AES_128", c2.HlsMethod, "Clamp 把 null 加密方式也拉回 AES_128");

            c2.HlsKey = "00112233445566778899aabbccddeeff";   // 恢复，供下面的落盘往返用
            string cfgPath = Path.Combine(Path.GetTempPath(), "rem_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                ConfigStore.Save(cfgPath, c2);
                string raw = File.ReadAllText(cfgPath);
                Ok(raw.IndexOf("00112233445566778899aabbccddeeff") < 0, "配置文件不落明文 KEY");
                Ok(raw.IndexOf("hlsKeyEnc") >= 0, "配置文件写 hlsKeyEnc 加密字段");
                Ok(raw.IndexOf("decEngine") < 0, "配置文件不再写 decEngine（解密引擎已移除）");
                Ok(raw.IndexOf("keyTextFile") < 0, "配置文件不再写 keyTextFile（密钥文件已移除）");

                AppConfig c3 = ConfigStore.Load(cfgPath, null);
                Eq(c2.HlsKey, c3.HlsKey, "KEY 存盘往返还原");
                Eq(c2.HlsIv, c3.HlsIv, "IV 存盘往返还原");
                Eq("AES_128", c3.HlsMethod, "解密方式往返恒为 AES_128");

                // 旧版本配置文件：hlsMethod=SAMPLE_AES + decEngine + keyTextFile 残留键，读取时一律不采信
                File.WriteAllText(cfgPath,
                    "{\"hlsMethod\":\"SAMPLE_AES\",\"decEngine\":\"FFMPEG\",\"keyTextFile\":\"D:\\\\k\\\\k.txt\"}",
                    new UTF8Encoding(false));
                AppConfig oldCfg = ConfigStore.Load(cfgPath, null);
                Eq("AES_128", oldCfg.HlsMethod, "旧配置 hlsMethod=SAMPLE_AES 读取后仍为 AES_128");
                BuiltArgs bo = ArgBuilder.Build(oldCfg, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                               "eng.exe", "", "", null, null);
                Eq("<none>", ArgVal(bo.Args, "--decryption-engine"), "旧配置 decEngine 残留也不下发 --decryption-engine");
                Eq("<none>", ArgVal(bo.Args, "--key-text-file"), "旧配置 keyTextFile 残留也不下发 --key-text-file");
                Ok(!c3.UseSystemProxy, "系统代理默认不使用（默认值 false）");
                Ok(c3.UseSystemProxy == c2.UseSystemProxy, "系统代理开关存盘往返一致");
            }
            finally
            {
                Fs.TryDeleteFile(cfgPath);
            }

            // ---- D15 回归：DPAPI 解密失败必须留下字段名，不能静默清空 ----
            string badPath = Path.Combine(Path.GetTempPath(), "rem_cfg_bad_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                // proxyEnc 是非法 Base64 → Unprotect 必失败，代理字段被清空
                File.WriteAllText(badPath, "{\"saveDir\":\"C:\\\\dl\",\"proxyEnc\":\"这不是base64\"}", new UTF8Encoding(false));
                ConfigStore.DecryptFailedFields.Clear();
                AppConfig bad = ConfigStore.Load(badPath, null);
                Eq("", bad.Proxy, "解密失败时代理走空值");
                Ok(ConfigStore.DecryptFailedFields.Count == 1, "解密失败记录字段数=1");
                Eq("代理", ConfigStore.DecryptFailedFields[0], "解密失败记录字段名=代理");

                // 正常配置不得误报
                AppConfig good = new AppConfig();
                good.Proxy = "http://u:p@127.0.0.1:8888";
                good.Headers = "Cookie: a=1";
                ConfigStore.Save(badPath, good);
                ConfigStore.DecryptFailedFields.Clear();
                AppConfig back2 = ConfigStore.Load(badPath, null);
                Eq("http://u:p@127.0.0.1:8888", back2.Proxy, "正常配置代理往返还原");
                Eq(0, ConfigStore.DecryptFailedFields.Count, "正常配置不产生解密失败记录");
            }
            finally
            {
                Fs.TryDeleteFile(badPath);
            }
        }

        // ---------------- UpdateManifest / 自更新 URL ----------------
        private static void TestUpdateManifest()
        {
            string emptyDir = Path.Combine(Path.GetTempPath(), "rem_um_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(emptyDir);
            try
            {
                // ① 内嵌资源缺失 + 外部文件缺失 → DefaultJson 兜底：不抛异常、清单不空
                UpdateManifest d = UpdateManifest.Load(emptyDir, null);
                Eq(Program.Version, d.AppVer, "清单兜底：外部与内嵌都缺失时用 DefaultJson 版本");
                Eq("nilaoda/N_m3u8DL-RE", d.Repo, "清单兜底：引擎 repo 不回归");
                Eq("binglanziyu/REm3u8-GUI", d.SelfRepo, "清单兜底：DefaultJson 带 self.repo");
                Eq("REM-GUI.exe", d.SelfAssetHint, "清单兜底：DefaultJson 带 self.assetHint");
                Ok(d.Mirrors.Count > 0, "清单兜底：镜像列表不空");

                // ② 外部文件存在 → 优先于内嵌/兜底（便于不改 exe 就覆盖清单调试）
                string ext = Path.Combine(emptyDir, "update.json");
                File.WriteAllText(ext,
                    "{\"version\":\"9.9.9\",\"engine\":{\"repo\":\"a/b\",\"assetHint\":\"x64\",\"mirrors\":[\"\"]}," +
                    "\"self\":{\"repo\":\"u/v\",\"assetHint\":\"X.exe\"}}",
                    new UTF8Encoding(false));
                UpdateManifest o = UpdateManifest.Load(emptyDir, null);
                Eq("9.9.9", o.AppVer, "清单读取：外部 update.json 优先");
                Eq("u/v", o.SelfRepo, "清单读取：外部文件里的 self.repo 生效");
                Eq("X.exe", o.SelfAssetHint, "清单读取：外部文件里的 self.assetHint 生效");

                // ③ 外部文件是空的/坏内容 → 不崩，回落下一级
                File.WriteAllText(ext, "   ", new UTF8Encoding(false));
                UpdateManifest z = UpdateManifest.Load(emptyDir, null);
                Eq(Program.Version, z.AppVer, "清单读取：外部文件为空时回落兜底");
                Eq("binglanziyu/REm3u8-GUI", z.SelfRepo, "清单读取：回落兜底后 self.repo 仍在");

                // ④ 老清单没有 self 段 → 用常量兜底，自更新检查不至于整块失效
                File.WriteAllText(ext, "{\"version\":\"1.0.0\",\"engine\":{\"repo\":\"a/b\",\"mirrors\":[\"\"]}}",
                    new UTF8Encoding(false));
                UpdateManifest old = UpdateManifest.Load(emptyDir, null);
                Eq("1.0.0", old.AppVer, "清单读取：老清单版本正常");
                Eq("binglanziyu/REm3u8-GUI", old.SelfRepo, "清单读取：缺 self 段时用默认仓库兜底");
                Eq("REM-GUI.exe", old.SelfAssetHint, "清单读取：缺 self 段时用默认资产名兜底");

                // ⑤ 中文仓库名逐段编码：不编码 api.github.com 会 404
                Eq("owner/%E4%B8%AD%E6%96%87%E4%BB%93%E5%BA%93",
                   UpdateChecker.EncodeRepo("owner/中文仓库"), "EncodeRepo 中文段百分号编码");
                Eq("https://api.github.com/repos/owner/%E4%B8%AD%E6%96%87%E4%BB%93%E5%BA%93/releases/latest",
                   UpdateChecker.RepoApiUrl("owner/中文仓库"), "自更新 API URL 中文段已编码");
                Eq("https://github.com/owner/%E4%B8%AD%E6%96%87%E4%BB%93%E5%BA%93/releases",
                   UpdateChecker.RepoPageUrl("owner/中文仓库"), "发布页 URL 中文段已编码");
                Eq("nilaoda/N_m3u8DL-RE", UpdateChecker.EncodeRepo(" nilaoda/N_m3u8DL-RE "), "EncodeRepo ASCII 仓库名原样（去空白）");
                Ok(UpdateChecker.RepoApiUrl("owner/中文仓库").IndexOf("中文") < 0,
                   "自更新 URL 里不得出现裸中文");
                Eq("", UpdateChecker.EncodeRepo(""), "EncodeRepo 空串返回空");

                // ⑥ tag_name / name 里取版本号
                Eq("3.1.0", UpdateChecker.PickVersion("v3.1.0", ""), "PickVersion 取 tag_name");
                Eq("3.2.1", UpdateChecker.PickVersion("", "REM-GUI v3.2.1 发布"), "PickVersion tag 缺失时取名称");
                Eq("4.0.0", UpdateChecker.PickVersion("latest", "REM-GUI 4.0.0"), "PickVersion tag 非版本号时取名称");
                Eq("", UpdateChecker.PickVersion("nightly", "无数字"), "PickVersion 无版本号返回空");
                Ok(UpdateChecker.IsNumericVer("3.1.0"), "IsNumericVer 认识 3.1.0");
                Ok(!UpdateChecker.IsNumericVer("v3.1.0"), "IsNumericVer 不吃 v 前缀");

                // ⑦ 自更新检查的异常兜底：没配 self.repo 时不联网、不误报
                UpdateManifest nz = new UpdateManifest();
                nz.SelfRepo = "";
                UpdateResult rz = new UpdateResult();
                UpdateChecker.CheckSelf(nz, Program.Version, null, null, rz);
                Eq("", rz.AppPageUrl, "自更新：未配置 self.repo 不给地址");
                Ok(!rz.AppNewer, "自更新：未配置 self.repo 不误报新版本");

                // ⑧ 清单为 null 时引擎检查也不崩（早退，不影响主流程）
                UpdateResult rn = UpdateChecker.Check(null, "0.6.0", Program.Version, null, null);
                Ok(rn.Message.IndexOf("引擎仓库") >= 0, "Check(null) 安全早退");
            }
            finally
            {
                try { Directory.Delete(emptyDir, true); } catch (Exception) { }
            }
        }

        // ---------------- ArgBuilder ----------------
        private static void TestArgBuilder()
        {
            List<string> h = ArgBuilder.HeaderLines("Cookie: a=1\r\nUser-Agent: X\r\n坏行没有冒号\r\n:空键");
            Eq(2, h.Count, "HeaderLines 只保留合法行");
            Eq("Cookie: a=1", h[0], "HeaderLines 原样归一");

            Eq("abc", ArgBuilder.GuessNameFromUrl("https://a.com/p/abc.m3u8?t=1"), "GuessNameFromUrl 常规");
            Eq("p", ArgBuilder.GuessNameFromUrl("https://a.com/p/index.m3u8"), "GuessNameFromUrl index 取父目录");
            Eq("", ArgBuilder.GuessNameFromUrl(""), "GuessNameFromUrl 空串");

            Eq("x", ArgBuilder.UniqueName("", "x"), "UniqueName 目录为空时不改名");

            // ---- 解密：未填任何 KEY 时不能凭空拼出密钥参数；解密方式恒为 AES_128 ----
            AppConfig d0 = new AppConfig();
            d0.Clamp();
            BuiltArgs b0 = ArgBuilder.Build(d0, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                            "eng.exe", "", "", null, null);
            Eq("<none>", ArgVal(b0.Args, "--custom-hls-key"), "解密：KEY 为空不传 --custom-hls-key");
            Eq("<none>", ArgVal(b0.Args, "--custom-hls-iv"), "解密：IV 为空不传 --custom-hls-iv");
            Eq("<none>", ArgVal(b0.Args, "--custom-hls-method"), "解密：未填 KEY/IV 时不发 --custom-hls-method（明文流会被强行解密而崩溃）");

            // ---- 已移除的解密能力：五个参数在任何配置下都不得出现 ----
            Eq("<none>", ArgVal(b0.Args, "--decryption-engine"), "已删：不下发 --decryption-engine");
            Eq("<none>", ArgVal(b0.Args, "--decryption-binary-path"), "已删：不下发 --decryption-binary-path");
            Eq("<none>", ArgVal(b0.Args, "--mp4-real-time-decryption"), "已删：不下发 --mp4-real-time-decryption");
            Eq("<none>", ArgVal(b0.Args, "--key"), "已删：不下发 --key");
            Eq("<none>", ArgVal(b0.Args, "--key-text-file"), "已删：不下发 --key-text-file");
            Ok(b0.CommandLine.IndexOf("--decryption-engine") < 0, "预览命令行同样无 --decryption-engine");
            Ok(b0.CommandLine.IndexOf("--key-text-file") < 0, "预览命令行同样无 --key-text-file");
            Ok(b0.CommandLine.IndexOf("--mp4-real-time-decryption") < 0, "预览命令行同样无 --mp4-real-time-decryption");

            // ---- 解密：填了就按引擎参数原样拼，KEY 去空白、IV 原样 ----
            AppConfig d1 = new AppConfig();
            d1.HlsMethod = "aes-128";              // 旧写法：大小写/连字符各异的加密方式
            d1.HlsKey = " 00112233445566778899aabbccddeeff ";
            d1.HlsIv = "00000000000000000000000000000000";
            d1.Clamp();
            BuiltArgs b1 = ArgBuilder.Build(d1, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                            "eng.exe", "", "", null, null);
            Eq("AES_128", ArgVal(b1.Args, "--custom-hls-method"), "解密：填了 KEY/IV 才下发，取值恒为 AES_128");
            Eq("00112233445566778899aabbccddeeff", ArgVal(b1.Args, "--custom-hls-key"), "解密：KEY 去空白后原样下发");
            Eq("00000000000000000000000000000000", ArgVal(b1.Args, "--custom-hls-iv"), "解密：IV 原样下发");

            // ---- 旧配置残留：HlsMethod 塞别的值也不会凭空下发解密参数 ----
            AppConfig d2 = new AppConfig();
            d2.HlsMethod = "CENC";
            d2.Clamp();
            BuiltArgs b2 = ArgBuilder.Build(d2, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                            "eng.exe", "", "", null, null);
            Eq("<none>", ArgVal(b2.Args, "--custom-hls-method"), "解密：无 KEY/IV 时 CENC 等旧值也不会下发任何解密方式");
            Eq("<none>", ArgVal(b2.Args, "--decryption-engine"), "解密：旧值不会带出 --decryption-engine");
            Ok(Mask.Secret("--custom-hls-key ABCDEF0123 --proxy-a FFMPEG").IndexOf("FFMPEG") > 0,
               "掩码只打 KEY/IV 的值，不误伤后续其它参数值");
            Ok(Mask.Secret("--custom-hls-key ABCDEF0123").IndexOf("ABCDEF0123") < 0, "KEY 值仍被打码");
            Ok(Mask.Secret("--custom-hls-iv 0000111122223333").IndexOf("0000111122223333") < 0, "IV 值仍被打码");

            // ---- 归一函数已删除：解密方式不再有"自动识别/其它取值"的归一入口，只剩一个常量 ----
            Eq("AES_128", AppConfig.HlsMethodAes128, "唯一解密方式常量为 AES_128");

            // ---- D8 系统代理开关（语义已反转）：默认不勾 = 显式下发 false；勾选 = 不下发 ----
            AppConfig p0 = new AppConfig();
            p0.Clamp();
            Ok(!p0.UseSystemProxy, "系统代理默认不使用（默认 false）");
            BuiltArgs bp0 = ArgBuilder.Build(p0, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                             "eng.exe", "", "", null, null);
            Eq("false", ArgVal(bp0.Args, "--use-system-proxy"), "默认不勾选 → 显式下发 --use-system-proxy false");
            Ok(bp0.Args.IndexOf("--use-system-proxy") + 1 == bp0.Args.IndexOf("false"),
               "参数名与取值紧邻成对（预览与实际下发一致）");

            AppConfig p1 = new AppConfig();
            p1.UseSystemProxy = true;
            p1.Clamp();
            BuiltArgs bp1 = ArgBuilder.Build(p1, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                             "eng.exe", "", "", null, null);
            Eq("<none>", ArgVal(bp1.Args, "--use-system-proxy"), "勾选使用系统代理 → 不下发该参数（沿用引擎默认 True）");

            // 存盘往返：反转后的 true/false 都要原样还原
            string pxPath = Path.Combine(Path.GetTempPath(), "rem_px_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                ConfigStore.Save(pxPath, p1);
                Ok(ConfigStore.Load(pxPath, null).UseSystemProxy, "系统代理 true 存盘往返还原");
                ConfigStore.Save(pxPath, p0);
                Ok(!ConfigStore.Load(pxPath, null).UseSystemProxy, "系统代理 false 存盘往返还原");
            }
            finally
            {
                Fs.TryDeleteFile(pxPath);
            }

            // ---- KEY 形态识别：只用于界面提示，识别不了不拦 ----
            Eq("HEX", ArgBuilder.KeyShape("00112233445566778899aabbccddeeff"), "KeyShape 32 位 HEX");
            Eq("HEX", ArgBuilder.KeyShape("0011223344556677"), "KeyShape 16 位 HEX（8 字节 IV）");
            Eq("BASE64", ArgBuilder.KeyShape("MDEyMzQ1Njc4OWFiY2RlZg=="), "KeyShape Base64");
            Eq("", ArgBuilder.KeyShape("zzz"), "KeyShape 既非 HEX 也非 Base64 返回空");
            Eq("", ArgBuilder.KeyShape(""), "KeyShape 空串返回空");

            // ---- 3.2 分隔符归一：粘贴 KID:KEY 多组写法或带冒号的 HEX 时必须剥冒号后再下发 ----
            AppConfig d5 = new AppConfig();
            d5.HlsKey = " ab:cd ";
            d5.HlsIv = "aa:bb\tcc:dd";
            d5.Clamp();
            BuiltArgs b5 = ArgBuilder.Build(d5, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                            "eng.exe", "", "", null, null);
            Eq("abcd", ArgVal(b5.Args, "--custom-hls-key"), "解密：KEY 去空白与冒号后下发");
            Eq("aabbccdd", ArgVal(b5.Args, "--custom-hls-iv"), "解密：IV 去制表符与冒号后下发");
            AppConfig d6 = new AppConfig();
            d6.HlsKey = " : ";
            d6.Clamp();
            BuiltArgs b6 = ArgBuilder.Build(d6, "https://a.com/v.m3u8", "C:\\tmp", "v",
                                            "eng.exe", "", "", null, null);
            Eq("<none>", ArgVal(b6.Args, "--custom-hls-method"), "解密：只填分隔符的 KEY 归一为空，不下发任何解密参数");

            // ---- 失败信号判定（回归 3.1.1 误报：403 被当成源站残片）----
            // 引擎重试耗尽时的真实形态：外层 Unhandled exception，内层 HttpRequestException + 403。
            // 旧实现只要见到 "Unhandled exception" 就判残片，于是 token 过期也会打
            // “分片解密失败，源站分片残缺，已安排自动补片”并白跑一轮补片。
            string auth403 = "Unhandled exception: System.Exception: Failed to execute action after 10 retries. "
                           + "---> System.Net.Http.HttpRequestException: Response status code does not indicate success: 403 (Forbidden). (10/10)";
            Ok(FailSignals.LooksLikeAuthFailure(auth403), "403 重试耗尽 → 识别为鉴权失效");
            Ok(!FailSignals.LooksLikeDecryptFailure(auth403), "403 重试耗尽 → 不得判为分片解密失败");
            Ok(!FailSignals.LooksLikeEngineFailure(auth403), "403 重试耗尽 → 不得触发补片标记");
            Ok(FailSignals.LooksLikeAuthFailure("RetryUtil: 401 (Unauthorized) 1/10"), "RetryUtil + 401 → 识别为鉴权失效");
            Ok(!FailSignals.LooksLikeEngineFailure("RetryUtil: 401 (Unauthorized) 1/10"), "RetryUtil + 401 → 不触发补片");
            Ok(!FailSignals.LooksLikeAuthFailure("System.Security.Cryptography.CryptographicException: Padding is invalid"), "解密异常不得被认成鉴权失效");

            // 单独一句 Unhandled exception（不含专属解密词）不再算残片
            Ok(!FailSignals.LooksLikeDecryptFailure("Unhandled exception: System.Exception: Failed to execute action after 10 retries."),
               "只有 Unhandled exception 的行 → 不判解密失败");
            Ok(!FailSignals.LooksLikeEngineFailure("Unhandled exception: System.Exception: 未知错误"), "只有 Unhandled exception 的行 → 不触发补片");

            // 真正的残片仍要命中，否则修复就变成了“什么都不报”
            string decryptSig = "Unhandled exception: System.Security.Cryptography.CryptographicException: The input data is not a complete block.";
            Ok(FailSignals.LooksLikeDecryptFailure(decryptSig), "CryptographicException: not a complete block → 判解密失败");
            Ok(FailSignals.LooksLikeEngineFailure(decryptSig), "真正的解密失败 → 仍触发补片");
            Ok(FailSignals.LooksLikeDecryptFailure("System.Security.Cryptography.CryptographicException: Padding is invalid and cannot be removed."),
               "Padding is invalid → 判解密失败");
            Ok(!FailSignals.LooksLikeDecryptFailure(""), "空行 → 不判解密失败");
            Ok(!FailSignals.LooksLikeDecryptFailure(null), "null → 不判解密失败");

            // 原有三条坏片/合并口径保持不变
            Ok(FailSignals.LooksLikePartFailure("分片数量校验不通过：缺少 3 个 → Failed"), "分片数量校验不通过 → 判坏片");
            Ok(FailSignals.LooksLikeEngineFailure("Mux failed: 混流失败"), "Mux failed → 判引擎失败");
            Ok(FailSignals.LooksLikeEngineFailure("ERROR: Failed to write output"), "ERROR: Failed → 判引擎失败");
            Ok(!FailSignals.LooksLikeEngineFailure("下载速度 1.2 MB/s"), "普通日志行 → 不误报失败");
        }
    }
}
