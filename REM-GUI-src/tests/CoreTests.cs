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
            TestPatchContractAndDedup();
            TestPatchLossyVerdict();
            TestPatchIsolateMode();
            TestFailSignalsTiers();
            TestSponsorAndTmpGuard();
            TestResumeOwnershipId8();
            TestResumeProgressFloor();
            TestResumeCleanup();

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
                // 3.2.3 起规范宽度取「众数宽度」：本组用例一律按 2 位补零命名，
                // 保证一组分片内部宽度一致，才能验的是残片率/上限口径而不是命名宽度
                for (int i = 0; i < 50; i++) File.WriteAllText(Path.Combine(rateStream, i.ToString("D2") + ".ts"), "R" + i);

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
                for (int i = 0; i < 49; i++) File.WriteAllText(Path.Combine(overStream, i.ToString("D2") + ".ts"), "O" + i);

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
                for (int i = 0; i < 70; i++) File.WriteAllText(Path.Combine(customStream, i.ToString("D2") + ".ts"), "C" + i);

                PatchReport custom = SegmentPatcher.Patch(customDir, true, null, 20);
                Eq(30, custom.Patched, "补片上限可调: 30% 缺口全是未下载，上限 20% 也不放弃");
                Eq(0, custom.Skipped, "补片上限可调: 未下载分片不触发放弃");

                // 上限可调：同一场景上限放到 40% 时全部补齐
                string custom2Dir = Path.Combine(root, "custom2");
                string custom2Stream = Path.Combine(custom2Dir, "0____");
                Directory.CreateDirectory(custom2Stream);
                File.WriteAllText(Path.Combine(custom2Dir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 70; i++) File.WriteAllText(Path.Combine(custom2Stream, i.ToString("D2") + ".ts"), "C" + i);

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
                    File.WriteAllBytes(Path.Combine(badRateStream, i.ToString("D2") + ".ts"), new byte[cut ? 150 : 160]);
                }
                PatchReport badRate = SegmentPatcher.Patch(badRateDir, true, null, 5);
                Eq(20, badRate.Total, "残片闸门: 预期 20 片");
                Eq(2, badRate.Bad, "残片闸门: 5、15 两片长度不齐 16 被判坏");
                Eq(0, badRate.Absent, "残片闸门: 没有未下载分片");
                Eq(0, badRate.Patched, "残片闸门: 残片率 10% 超 5% 上限，残片不补");
                Eq(2, badRate.Skipped, "残片闸门: 放弃 2 片并留痕");
                Ok(new FileInfo(Path.Combine(badRateStream, "05.ts")).Length == 150, "残片闸门: 残片保持原样，未被邻片覆盖");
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
                    File.WriteAllBytes(Path.Combine(mixedStream, i.ToString("D2") + ".ts"), new byte[cut ? 150 : 160]);
                }
                PatchReport mixed = SegmentPatcher.Patch(mixedDir, true, null, 2);
                Eq(40, mixed.Total, "口径分离: 预期 40 片");
                Eq(2, mixed.Bad, "口径分离: 5、25 两片判坏");
                Eq(4, mixed.Absent, "口径分离: 10-13 四片未下载");
                Eq(4, mixed.Patched, "口径分离: 残片不补，未下载的 4 片照常补齐");
                Eq(2, mixed.Skipped, "口径分离: 只放弃 2 片残片");
                Ok(File.Exists(Path.Combine(mixedStream, "10.ts")), "口径分离: 未下载分片已顶替补上");
                Ok(new FileInfo(Path.Combine(mixedStream, "05.ts")).Length == 150, "口径分离: 残片原样保留");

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

            // ---- 3.2.3：命名宽度统一 / .ts.tmp 判坏 / 分片齐全不判死 ----
            {
                string wRoot = Path.Combine(Path.GetTempPath(), "rem_patch_" + Guid.NewGuid().ToString("N"));
                try
                {
                    // 场景一：规范宽度 3（三片占多数），37.ts 属非规范宽度脏命名
                    string wDemo = Path.Combine(wRoot, "demo");
                    string wStream = Path.Combine(wDemo, "0____");
                    Directory.CreateDirectory(wStream);
                    File.WriteAllText(Path.Combine(wStream, "038.ts"), "x");
                    File.WriteAllText(Path.Combine(wStream, "039.ts"), "x");
                    File.WriteAllText(Path.Combine(wStream, "040.ts"), "x");
                    File.WriteAllText(Path.Combine(wStream, "37.ts"), "x");
                    PatchReport wRep = SegmentPatcher.Patch(wDemo, false, null);
                    Eq(3, wRep.Present, "宽度: 只有规范宽度的 3 片算已下载");
                    Eq(38, wRep.Absent, "宽度: 37 及之前的索引全部算未下载");
                    Eq(0, wRep.Bad, "宽度: 非加密流不按长度判坏");
                    int hit37 = 0;
                    string name37 = "";
                    for (int q = 0; q < wRep.Items.Count; q++)
                    {
                        if (wRep.Items[q].Index != 37) continue;
                        hit37++;
                        name37 = wRep.Items[q].TargetName;
                    }
                    Eq(1, hit37, "宽度: 37 只作为缺失项出现一次");
                    Eq(1, name37 == "037.ts" ? 1 : 0, "宽度: 补片目标名须按规范宽度补零成 037.ts");

                    // 场景二：.ts.tmp 残留即坏片铁证，即便 002.ts 存在且长度对得上 16
                    byte[] aligned = new byte[160];
                    string tmpRoot = Path.Combine(Path.GetTempPath(), "rem_patch_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string tmpDemo = Path.Combine(tmpRoot, "demo");
                        string tmpStream = Path.Combine(tmpDemo, "1____");
                        Directory.CreateDirectory(tmpStream);
                        for (int q = 0; q < 6; q++) File.WriteAllBytes(Path.Combine(tmpStream, "00" + q + ".ts"), aligned);
                        File.WriteAllBytes(Path.Combine(tmpStream, "002.ts.tmp"), aligned);
                        PatchReport tRep = SegmentPatcher.Patch(tmpDemo, false, null);
                        Eq(1, tRep.Bad, "tmp: 002.ts.tmp 使第 2 片判坏");
                        Eq(5, tRep.Present, "tmp: 其余 5 片完好");
                        Eq(0, tRep.Absent, "tmp: 6 片文件都在盘上，无未下载");
                        Eq(1, tRep.Missing, "tmp: 缺片数按判坏计 1 片");
                        int tmpHit = 0;
                        for (int q = 0; q < tRep.Items.Count; q++)
                        {
                            if (tRep.Items[q].Index == 2) tmpHit++;
                        }
                        Eq(1, tmpHit, "tmp: 第 2 片进入补片清单");
                        Eq(1, File.Exists(Path.Combine(tmpStream, "002.ts.tmp")) ? 1 : 0, "tmp: .tmp 文件本身不得被删除");
                    }
                    finally
                    {
                        try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
                    }

                    // 场景三：分片本来就齐，Missing==0 时不得判「补片失败」
                    string okRoot = Path.Combine(Path.GetTempPath(), "rem_patch_" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string okDemo = Path.Combine(okRoot, "demo");
                        string okStream = Path.Combine(okDemo, "0____");
                        Directory.CreateDirectory(okStream);
                        for (int q = 0; q < 4; q++) File.WriteAllBytes(Path.Combine(okStream, "00" + q + ".ts"), aligned);
                        PatchReport okRep = SegmentPatcher.Patch(okDemo, false, null);
                        Eq(0, okRep.Missing, "齐全: 4 片都在，缺 0 片");
                        Eq(0, okRep.Patched, "齐全: 无需补片，patched 必为 0");
                        Eq(1, (okRep.Missing == 0 && okRep.Failed == 0 && okRep.Skipped == 0) ? 1 : 0,
                           "齐全: 命中『分片已齐全』分支，不得判补片失败");
                    }
                    finally
                    {
                        try { if (Directory.Exists(okRoot)) Directory.Delete(okRoot, true); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
                    }
                }
                finally
                {
                    try { if (Directory.Exists(wRoot)) Directory.Delete(wRoot, true); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
                }
            }

            // 索引解析：.ts.tmp 能取回索引与扩展名，非分片文件不误认
            {
                int tmpIdx;
                string tmpExt;
                Eq(1, SegmentPatcher.ParseTmpIndex("037.ts.tmp", out tmpIdx, out tmpExt) ? 1 : 0, "tmp: 037.ts.tmp 可识别");
                Eq(37, tmpIdx, "tmp: 037.ts.tmp 索引为 37");
                Eq(1, tmpExt == ".ts" ? 1 : 0, "tmp: 037.ts.tmp 扩展名为 .ts");
                Eq(0, SegmentPatcher.ParseTmpIndex("raw.m3u8", out tmpIdx, out tmpExt) ? 1 : 0, "tmp: raw.m3u8 不算 tmp 残留");
            }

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

        // ---------------- 补片阶段契约 + 顶替源去污染（第 2 / 7 项） ----------------
        private static void TestPatchContractAndDedup()
        {
            // ---- 阶段契约：推进、允许顶替判据、磁盘动作类型都必须是单一真源 ----
            Eq(0, (int)PatchStage.Idle, "阶段契约: Idle=0");
            Eq(1, (int)PatchStage.Resume, "阶段契约: Resume=1");
            Eq(2, (int)PatchStage.Isolate, "阶段契约: Isolate=2");
            Eq(3, (int)PatchStage.Replace, "阶段契约: Replace=3");
            Eq(4, (int)PatchStage.Done, "阶段契约: Done=4");
            Ok(PatchPlan.Next(PatchStage.Idle) == PatchStage.Resume, "阶段推进: Idle → Resume（整轮续跑重下）");
            Ok(PatchPlan.Next(PatchStage.Resume) == PatchStage.Isolate, "阶段推进: Resume → Isolate（坏片隔离）");
            Ok(PatchPlan.Next(PatchStage.Isolate) == PatchStage.Replace, "阶段推进: Isolate → Replace（相邻顶替）");
            Ok(PatchPlan.Next(PatchStage.Replace) == PatchStage.Done, "阶段推进: Replace → Done");
            Ok(PatchPlan.Next(PatchStage.Done) == PatchStage.Done, "阶段推进: Done 不再前进，不回退也不循环");
            Ok(!PatchPlan.AllowReplace(PatchStage.Idle), "顶替判据: 未开始不许顶替");
            Ok(!PatchPlan.AllowReplace(PatchStage.Resume), "顶替判据: 隔离阶段没跑过一律不许顶替");
            Ok(PatchPlan.AllowReplace(PatchStage.Isolate), "顶替判据: 只有在隔离阶段才允许顶替");
            Ok(PatchPlan.WorkOf(PatchStage.Isolate) == PatchMode.Isolate, "动作类型: Isolate 阶段只改名隔离，不动邻片");
            Ok(PatchPlan.WorkOf(PatchStage.Replace) == PatchMode.Replace, "动作类型: 顶替阶段才复制邻片");
            Ok(PatchPlan.WorkOf(PatchStage.Resume) == PatchMode.Replace, "动作类型: 非隔离阶段不走改名隔离（PatchMode 为命名空间级枚举）");

            // ---- 顶替源去污染：坏片、本次已顶替的产物都不得再当源 ----
            SortedDictionary<int, string> map = new SortedDictionary<int, string>();
            map[2] = "2.ts";
            map[3] = "3.ts";
            map[4] = "4.ts";
            List<int> bad = new List<int>();
            List<int> replaced = new List<int>();
            Eq(4, SegmentPatcher.PickSource(map, 5, bad, replaced), "去污染: 无已顶替时取最近的前一片");
            replaced.Add(4);
            Eq(3, SegmentPatcher.PickSource(map, 5, bad, replaced), "去污染: 已顶替产物 4.ts 不得再当源");
            replaced.Add(3);
            Eq(2, SegmentPatcher.PickSource(map, 5, bad, replaced), "去污染: 连续排除后回退到 2.ts");
            bad.Add(2);
            Eq(-1, SegmentPatcher.PickSource(map, 5, bad, replaced), "去污染: 全是坏片/已顶替 → 宁可不补也不级联复制");
            Eq(-1, SegmentPatcher.PickSource(map, 2, bad, replaced), "去污染: 前方没有完好片、后方又全被排除 → -1");
            Eq(-1, SegmentPatcher.PickSource(map, 1, bad, replaced), "去污染: 前方无片且后方全坏/已顶替 → -1，绝不自我引用");

            string root = Path.Combine(Path.GetTempPath(), "rem_dedup_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 0-3 真片在盘，4-7 未下载：老实现把顶替产物写回候选表，第 5 片会拿第 4 片当源，
                // 一路级联复制，整段缺口变成同一画面（污染面远超原始缺口）。
                string dir = Path.Combine(root, "demo");
                string stream = Path.Combine(dir, "0____");
                Directory.CreateDirectory(stream);
                StringBuilder m3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 8; i++)
                {
                    m3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                File.WriteAllText(Path.Combine(dir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(stream, i + ".ts"), "S" + i);

                PatchReport rep = SegmentPatcher.Patch(dir, true, null);
                Eq(8, rep.Total, "去污染: 预期 8 片");
                Eq(4, rep.Patched, "去污染: 4-7 四片全部顶替");
                Eq(0, rep.Failed, "去污染: 没有补不上的片");
                int fromReal = 0;
                int withSource = 0;
                for (int i = 0; i < rep.Items.Count; i++)
                {
                    if (rep.Items[i].SourceName.Length == 0) continue;
                    withSource++;
                    if (rep.Items[i].SourceName == "3.ts") fromReal++;
                }
                Eq(4, withSource, "去污染: 恰好 4 片有顶替源");
                Eq(4, fromReal, "去污染: 顶替源全部是盘上真实分片 3.ts，无级联复制");
                Eq(4, rep.Evidence.Count, "去污染: 留证逐片记录「目标 ← 源」，未下载片不造 .bad");
                Eq(0, Directory.GetFiles(stream, "*.bad").Length, "去污染: 分片目录不落任何 .bad");
                Ok(!rep.Lossy, "去污染: 缺口全部补齐时不得判有损");
                Ok(PatchPlan.Judge(rep) == PatchVerdict.Patched, "去污染: 补齐且无缺口 → Patched");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
            }
        }

        // ---------------- 部分补齐不得报「已补齐」（第 3 / 4 项：有损判定） ----------------
        private static void TestPatchLossyVerdict()
        {
            string root = Path.Combine(Path.GetTempPath(), "rem_lossy_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 20 片：10、11 未下载（可顶替上），第 3 片被截断（残片率闸门 1% → 只能放弃）
                StringBuilder m3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 20; i++)
                {
                    m3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                string dir = Path.Combine(root, "mixed");
                string stream = Path.Combine(dir, "0____");
                Directory.CreateDirectory(stream);
                File.WriteAllText(Path.Combine(dir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 20; i++)
                {
                    if (i == 10 || i == 11) continue;
                    File.WriteAllBytes(Path.Combine(stream, i.ToString("D2") + ".ts"), new byte[i == 3 ? 150 : 160]);
                }

                PatchReport rep = SegmentPatcher.Patch(dir, true, null, 1);
                Eq(2, rep.Patched, "有损判定: 未下载的 10、11 两片顶替上");
                Eq(1, rep.Skipped, "有损判定: 残片超闸门放弃 1 片");
                Ok(rep.Lossy, "有损判定: 顶替了但仍有缺口 → Lossy 为真");
                Ok(!rep.Complete, "有损判定: 有缺口时 Complete 必须为假");
                Eq(1, rep.Remain, "有损判定: 剩余缺口 = 放弃 + 补失败");
                Ok(PatchPlan.Judge(rep) == PatchVerdict.Lossy, "有损判定: Judge → Lossy，不得报成已补齐");
                Ok(PatchPlan.Judge(null) == PatchVerdict.Failed, "有损判定: 空报告 → Failed");

                // 分片本来就齐 → Clean
                string cleanDir = Path.Combine(root, "clean");
                string cleanStream = Path.Combine(cleanDir, "0____");
                Directory.CreateDirectory(cleanStream);
                File.WriteAllText(Path.Combine(cleanDir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 20; i++)
                {
                    File.WriteAllText(Path.Combine(cleanStream, i.ToString("D2") + ".ts"), "K" + i);
                }
                PatchReport clean = SegmentPatcher.Patch(cleanDir, true, null);
                Ok(clean.Complete, "有损判定: 分片齐全时 Complete 为真");
                Ok(PatchPlan.Judge(clean) == PatchVerdict.Clean, "有损判定: 分片齐全 → Clean");

                // 20 片里 0-9 只剩 .tmp（没写完的铁证、坏片），残片率 50% 远超 1% 闸门：
                // 一片都没补上，只能判 Failed，绝不能报成已补齐
                string deadDir = Path.Combine(root, "dead");
                string deadStream = Path.Combine(deadDir, "0____");
                Directory.CreateDirectory(deadStream);
                StringBuilder deadM3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 20; i++)
                {
                    deadM3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                    if (i < 10) File.WriteAllText(Path.Combine(deadStream, i + ".ts.tmp"), "half");
                    else File.WriteAllText(Path.Combine(deadStream, i + ".ts"), "OK");
                }
                File.WriteAllText(Path.Combine(deadDir, "raw.m3u8"), deadM3u.ToString());
                PatchReport dead = SegmentPatcher.Patch(deadDir, true, null, 1);
                Eq(0, dead.Patched, "有损判定: 无完好源可顶替时一片都不补");
                Eq(10, dead.Skipped, "有损判定: 残片率 100% 超闸门，整组放弃而不是乱顶");
                Ok(!dead.Complete, "有损判定: 整组放弃时 Complete 必为假");
                Ok(PatchPlan.Judge(dead) == PatchVerdict.Failed, "有损判定: 一片没救回来 → Failed");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
            }
        }

        // ---------------- 坏片隔离：只改盘不顶替，收尾清掉 .bad（第 1 / 9 项） ----------------
        private static void TestPatchIsolateMode()
        {
            string root = Path.Combine(Path.GetTempPath(), "rem_iso_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 20 片：第 2 片被截断（AES 长度判坏），第 4 片留了 .ts.tmp（下载没写完的铁证）
                string dir = Path.Combine(root, "aes");
                string stream = Path.Combine(dir, "0____");
                Directory.CreateDirectory(stream);
                StringBuilder m3u = new StringBuilder("#EXTM3U" + "\n");
                for (int i = 0; i < 20; i++)
                {
                    m3u.Append("#EXTINF:4,").Append("\n").Append(i).Append(".ts\n");
                }
                File.WriteAllText(Path.Combine(dir, "raw.m3u8"), m3u.ToString());
                for (int i = 0; i < 20; i++)
                {
                    File.WriteAllBytes(Path.Combine(stream, i.ToString("D2") + ".ts"), new byte[i == 2 ? 150 : 160]);
                }
                File.WriteAllText(Path.Combine(stream, "04.ts.tmp"), "half");

                PatchReport dry = SegmentPatcher.Isolate(dir, false, null);
                Eq(0, dry.Patched, "隔离: 预演一律不顶替");
                Eq(2, dry.Isolated, "隔离: 预演算出 2 片待隔离（坏片 + 残留 .tmp）");
                Ok(!File.Exists(Path.Combine(stream, "02.ts.bad")), "隔离: 预演不动盘");

                PatchReport iso = SegmentPatcher.Isolate(dir, true, null);
                Eq(0, iso.Patched, "隔离: 只隔离不顶替，Patched 必为 0");
                Eq(0, iso.Failed, "隔离: 没有隔离失败");
                Eq(2, iso.Isolated, "隔离: 坏片与残留 .tmp 各隔离 1 片");
                Ok(!File.Exists(Path.Combine(stream, "02.ts")), "隔离: 坏片已从盘上移走，等整轮重下");
                Ok(File.Exists(Path.Combine(stream, "02.ts.bad")), "隔离: 坏片改名 .bad 留证");
                Ok(!File.Exists(Path.Combine(stream, "04.ts.tmp")), "隔离: 残留 .tmp 也已移走");
                Ok(File.Exists(Path.Combine(stream, "04.ts.tmp.bad")), "隔离: .tmp 同样落 .bad 留证");
                Ok(iso.Changed, "隔离: 隔离也算动过盘（Changed 为真）");
                Eq(3, iso.Evidence.Count, "隔离: 留证名单逐条记录改名关系（坏片 + 同索引成品 + 残留 .tmp）");

                // 收尾清理：*.bad 只是中间证据，任务结束必须清干净，不在分片目录留孤儿
                Eq(3, SegmentPatcher.ClearBadFiles(dir, null), "隔离清理: 收尾清掉 3 个 *.bad");
                Eq(0, Directory.GetFiles(stream, "*.bad").Length, "隔离清理: 分片目录不留 .bad 孤儿");
                Ok(!File.Exists(Path.Combine(stream, "02.ts")), "隔离清理: 清 .bad 不会把坏片放回来");
                Ok(!File.Exists(Path.Combine(stream, "04.ts.tmp")), "隔离清理: 清 .bad 也不会把残留 .tmp 放回来");
                Eq(0, SegmentPatcher.ClearBadFiles(dir, null), "隔离清理: 幂等，无 .bad 时返回 0");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("cleanup: " + ex.Message); }
            }
        }

        // ---------------- FailSignals 三档判据（第 5 项：401/403 与 404/410 分家） ----------------
        private static void TestFailSignalsTiers()
        {
            // Auth：只有 401/403、Unauthorized/Forbidden、token+expired 才算
            Ok(FailSignals.LooksLikeAuthFailure("HTTP 401 Unauthorized"), "鉴权档: HTTP 401 判鉴权失效");
            Ok(FailSignals.LooksLikeAuthFailure("403 Forbidden: 拒绝访问"), "鉴权档: 403 Forbidden 判鉴权失效");
            Ok(FailSignals.LooksLikeAuthFailure("m3u8 里的 token 已 expired，请重新解析链接"), "鉴权档: token + expired 同时出现才判鉴权失效");
            Ok(!FailSignals.LooksLikeAuthFailure("token 参数缺失但链接正常"), "鉴权档: 只出现 token 不够，不得判鉴权失效");
            Ok(!FailSignals.LooksLikeAuthFailure("HttpRequestException: 连接被重置"), "鉴权档: 单凭 HttpRequestException 不算鉴权失效");
            Ok(!FailSignals.LooksLikeAuthFailure("RetryUtil: 重试 10 次仍然失败"), "鉴权档: 单凭 RetryUtil 不算鉴权失效");
            Ok(!FailSignals.LooksLikeAuthFailure("下载速度 1.2 MB/s"), "鉴权档: 普通日志行不误报");

            // Part：404/410 归分片失效，可重下，绝不判死
            Ok(FailSignals.LooksLikePartFailure("HTTP 404 Not Found"), "分片档: 404 判分片失效");
            Ok(FailSignals.LooksLikePartFailure("410 Gone: 分片已删除"), "分片档: 410 判分片失效");
            Ok(!FailSignals.LooksLikeAuthFailure("HTTP 404 Not Found"), "分片档: 404 不得被认成鉴权失效");
            Ok(!FailSignals.LooksLikeAuthFailure("410 Gone: 分片已删除"), "分片档: 410 不得被认成鉴权失效");
            Ok(FailSignals.LooksLikeEngineFailure("HTTP 404 Not Found"), "分片档: 404 仍进补片状态机（可重下）");

            // 三档归一：Classify 只能是 Auth / Part / Decrypt / None 之一
            Ok(FailSignals.Classify("401 (Unauthorized)") == FailKind.Auth, "三档归一: 401 → Auth");
            Ok(FailSignals.Classify("HTTP 404 Not Found") == FailKind.Part, "三档归一: 404 → Part");
            Ok(FailSignals.Classify("CryptographicException: Padding is invalid") == FailKind.Decrypt, "三档归一: 解密异常 → Decrypt");
            Ok(FailSignals.Classify("下载速度 1.2 MB/s") == FailKind.None, "三档归一: 普通日志 → None");
            Ok(FailSignals.Classify("") == FailKind.None, "三档归一: 空行 → None");
        }

        // ---------------- 缺陷①：续传目录归属识别（.parts\名字.id8） ----------------
        private static void TestResumeOwnershipId8()
        {
            string root = Path.Combine(Path.GetTempPath(), "rem_t_own_id8");
            string want = TmpGuard.Expected(root, "demo");
            string withId = TmpGuard.Expected(root, "demo", "1a2b3c4d");
            Eq(Path.Combine(root, ".parts", "demo"), want, "①无 Id 目录 = .parts\\名字");
            Eq(Path.Combine(root, ".parts", "demo.1a2b3c4d"), withId, "①带 Id 目录 = .parts\\名字.id8");

            // resume 文件里写的就是带 id8 的目录。三参 Owned 旧口径只认 .parts\名字，
            // 这里判 false → LoadResumeFile 把 tmp 清空 → 引擎在空目录里重下（缺陷①触发点）
            Ok(TmpGuard.Owned(root, "demo", withId), "①三参 Owned 认 .parts\\名字.id8");
            Ok(TmpGuard.Owned(root, "demo", Path.Combine(withId, "0____")), "①三参 Owned 认 id8 目录下的分片子目录");
            Ok(TmpGuard.Owned(root, "demo", want), "①三参 Owned 仍认旧口径 .parts\\名字");
            Ok(!TmpGuard.Owned(root, "demo", Path.Combine(root, ".parts", "demo2")), "①同前缀的别的任务不认");
            Ok(!TmpGuard.Owned(root, "demo", Path.Combine(root, ".parts", "demo.zzzzzzzz")), "①非 8 位十六进制后缀不认");
            Ok(!TmpGuard.Owned(root, "demo", root), "①保存目录本身不认");
            Eq("1a2b3c4d", TmpGuard.EmbeddedId(root, "demo", withId), "①从分片目录反解任务 Id");

            string url = "https://v.example.com/a/b.mp4";
            // LoadResumeFile 的唯一闸门就是三参 OwnedResumeTmp：它判 false 就是「续传找不到文件」
            Ok(ArgBuilder.OwnedResumeTmp(root, "demo", url, withId), "①OwnedResumeTmp 三参认带 id8 目录（续传不退化全量重下）");
            Ok(ArgBuilder.OwnedResumeTmp(root, "demo", url, want), "①OwnedResumeTmp 三参仍认旧口径");
            Ok(!ArgBuilder.OwnedResumeTmp(root, "demo", url, Path.Combine(root, "elsewhere")), "①OwnedResumeTmp 三参不认无关目录");

            // 走到 Build：resume 且目录合法时必须原样沿用，并从目录里回填任务 Id
            AppConfig cfg = new AppConfig();
            cfg.Clamp();
            BuiltArgs b = ArgBuilder.Build(cfg, url, root, "demo", "eng.exe", "", "", withId, "", "", 1);
            Eq(withId, b.TmpDir, "①Build 续传沿用带 id8 的 tmp（不重建、不叠层）");
            Eq("", b.TmpRejected, "①Build 不把带 id8 的 tmp 判成越界");
            Eq("1a2b3c4d", b.TaskId, "①Build 从 tmp 反解任务 Id（旧 resume 不换 Id）");
            Eq(withId, ArgVal(b.Args, "--tmp-dir"), "①--tmp-dir 指向原分片目录");

            // 非法 tmp 仍然要挡住，不许当成续传
            BuiltArgs bad = ArgBuilder.Build(cfg, url, root, "demo", "eng.exe", "", "", Path.Combine(root, "hijack"), "", "", 1);
            Eq(Path.Combine(root, "hijack"), bad.TmpRejected, "①越界 tmp 仍被拒绝");
            Eq(Path.Combine(root, ".parts", "demo"), bad.TmpDir, "①越界后按新任务重建分片目录");
        }

        // ---------------- 缺陷②：续传进度不超 100 / 不倒退 / 不从 0 重头跳 ----------------
        private static void TestResumeProgressFloor()
        {
            string spd;
            // 起跑前盘上已有 30 片，此时还不知道总数（进度只能挂 0，不能虚构）
            Progress p = new Progress();
            Ok(p.SeedDone(30), "②续传起点：SeedDone 接受盘上分片数");
            Eq(30, p.Done, "②底数落到 Done");
            Eq(0, p.PercentInt, "②总数未知时不虚构百分比");

            // 引擎续传首帧总是从 0 重报（实测 0/51）。旧代码 Done=0 → 「从 0 重头跳」
            Ok(p.Feed("[下载] 0/51 0.0%", out spd), "②续传首帧被识别为进度帧");
            Eq(30, p.Done, "②引擎 0/51 首帧不得把续传起点清零");
            Eq(58, p.PercentInt, "②续传首帧百分比 = 30/51 ≈ 58%");

            // 落后于底数的帧不得让百分比倒退
            p.Feed("[下载] 12/51 23.5%", out spd);
            Eq(30, p.Done, "②落后帧不得把 Done 打回去");
            Eq(58, p.PercentInt, "②落后帧不得让百分比倒退");

            // 真实前进照常生效
            p.Feed("[下载] 40/51 78.4%", out spd);
            Eq(78, p.PercentInt, "②真实前进照常生效");

            // 盘上分片数超过引擎给出的总数：截到 Total-1，绝不 100%
            Progress q = new Progress();
            q.Feed("[下载] 0/51 0.0%", out spd);
            Ok(q.SeedDone(200), "②盘上分片数超过总数也接受");
            Eq(50, q.Done, "②Done 截到 Total-1");
            Eq(98, q.PercentInt, "②百分比不到 100，最后一格留给引擎收口");
            Ok(q.PercentInt <= 100, "②百分比不得超过 100");

            // 引擎自报越界百分比时夹住
            Progress r = new Progress();
            r.Feed("完成 120.0%", out spd);
            Eq(100, r.PercentInt, "②越界百分比夹到 100");

            // 重复 Seed 不叠加、不回退
            Progress t = new Progress();
            t.SeedDone(50);
            Ok(!t.SeedDone(20), "②更小的底数不被接受");
            Eq(50, t.Done, "②底数不被更小值覆盖");
        }

        // ---------------- 缺陷③：混流成功后只留 mp4，分片与 resume 残留全清 ----------------
        private static void TestResumeCleanup()
        {
            string root = Path.Combine(Path.GetTempPath(), "rem_t_clean_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string parts = Path.Combine(root, ".parts");
            string partDir = Path.Combine(parts, "demo.1a2b3c4d");
            try
            {
                Directory.CreateDirectory(partDir);
                File.WriteAllText(Path.Combine(partDir, "0.ts"), "seg");
                File.WriteAllText(Path.Combine(root, "demo.1a2b3c4d.resume.json"), "{}");
                File.WriteAllText(Path.Combine(root, "demo.resume.json"), "{}");
                File.WriteAllText(Path.Combine(root, "other.resume.json"), "{}");
                File.WriteAllText(Path.Combine(root, "demo.mp4"), "mp4");

                // PruneParts 的第一道闸门：带 id8 的分片目录必须被判为本任务，
                // 否则整树删除被跳过 → .parts 残留（缺陷③的真实触发点）
                Ok(TmpGuard.Owned(root, "demo", partDir), "③PruneParts 闸门认带 id8 分片目录");
                if (TmpGuard.Owned(root, "demo", partDir)) Directory.Delete(partDir, true);
                if (Directory.GetFileSystemEntries(parts).Length == 0) Fs.TryDeleteDir(parts);
                Ok(!Directory.Exists(partDir), "③分片目录已删除");

                // 续传文件按「任务名 + id8 中缀」精确清，不碰别的任务、不碰成品
                List<string> gone = TmpGuard.PruneResumeFiles(root, "demo");
                Eq(2, gone.Count, "③清掉两份续传文件（带 id 与旧口径）");
                Ok(!File.Exists(Path.Combine(root, "demo.1a2b3c4d.resume.json")), "③带 id 的 resume.json 已删");
                Ok(!File.Exists(Path.Combine(root, "demo.resume.json")), "③旧口径 resume.json 已删");
                Ok(File.Exists(Path.Combine(root, "other.resume.json")), "③别的任务的 resume.json 不动");
                Ok(File.Exists(Path.Combine(root, "demo.mp4")), "③混流 mp4 不动");
                Eq(2, Directory.GetFileSystemEntries(root).Length, "③保存目录只剩 mp4 与别的任务的续传文件");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception __ex) { Note.Swallow(__ex); }
            }
        }
    }
}
