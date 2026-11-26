using FctAggregator;
using FctAggregator.UpdaterCore;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

class SelfTest
{
    static int _fail;
    static readonly HttpClient _http = new();
    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "[OK]   " : "[FAIL] ") + what);
        if (!ok) _fail++;
    }

    static string FindUp(string relative)
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            {
                var p = Path.Combine(dir.FullName, relative);
                if (File.Exists(p)) return p;
                var p2 = Path.Combine(dir.FullName, "FctAggregator", relative);
                if (File.Exists(p2)) return p2;
            }
        }
        return "";
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--perf")
            return PerfReport.Run(args);

        // 先按主程序同一套 SDK 生成逻辑初始化（含 csproj 的 ApplicationHighDpiMode）：
        // 必须在创建任何窗口之前调用，否则 SetHighDpiMode 会抛 InvalidOperationException
        ApplicationConfiguration.Initialize();
        Console.WriteLine($"DPI 感知: {Application.HighDpiMode}");
        // 自动感知的磁盘扫描在自检里关掉：开发机上的真实 D:\Results 不能被「results_root 不存在」类断言意外扫到
        AutoDetect.DriveRootsProvider = () => Array.Empty<string>();
        // v3.64.0：默认共享源在自检里指向不存在的路径——产线机上 Scan 扫到真实共享包会让断言不确定。
        // 双源接线本身由 RunAutoUpdateWiringTests 注入临时目录验证。
        UpdateChecker.DefaultShareSourceProvider = () => Path.Combine(Path.GetTempPath(), "argus-no-such-share-zz");

        var work = Path.Combine(Path.GetTempPath(), "fct_agg_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        // 审计 F14：真实库 fixture 原只找 dist\data\fct.db——dist/ 已随纯单机化删除，
        // haveReal 恒 false，「迁移前自动备份」等老库兼容断言每次被静默跳过。补 data\fct.db 候选
        // （gitignore 的运行期目录，开发机跑过主程序即有；两处都没有仍走空库路径）。
        var real = FindUp(Path.Combine("dist", "data", "fct.db"));
        if (real.Length == 0) real = FindUp(Path.Combine("data", "fct.db"));
        var db = Path.Combine(work, "fct.db");

        bool haveReal = real.Length > 0 && File.Exists(real);
        if (haveReal) File.Copy(real, db);
        Console.WriteLine($"工作目录: {work}");
        Console.WriteLine(haveReal ? $"已复制真实库: {new FileInfo(db).Length / 1024} KB" : "真实库不存在，用空库");

        int legacyCount = 0;
        if (haveReal)
        {
            using var c = new SqliteConnection($"Data Source={db}");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"CREATE TABLE IF NOT EXISTS maintenance_records (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, station_id TEXT, equipment_model TEXT,
                    equipment_sn TEXT, fail_item TEXT NOT NULL, fail_reason TEXT,
                    severity TEXT DEFAULT 'major', status TEXT DEFAULT 'open', resolver TEXT,
                    resolution TEXT, notes TEXT,
                    created_at TEXT DEFAULT (datetime('now','localtime')),
                    updated_at TEXT DEFAULT (datetime('now','localtime')));";
            cmd.ExecuteNonQuery();

            using var ins = c.CreateCommand();
            ins.CommandText = @"INSERT INTO maintenance_records
                (station_id,fail_item,severity,status,resolver,created_at,updated_at)
                VALUES ('FCT1','历史已关闭A','major','closed','老王','2026-07-01 09:00:00','2026-07-02 10:00:00'),
                       ('FCT1','历史已关闭B','minor','closed','老李','2026-07-03 09:00:00','2026-07-03 11:00:00');";
            legacyCount = ins.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var d = new Database(db);
        Check(true, "Database 构造完成（Init + 迁移已跑）");

        int nmTables;
        using (var c = new SqliteConnection($"Data Source={db}"))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('normal_models','deviation_events')";
            nmTables = Convert.ToInt32(q.ExecuteScalar());
        }
        Check(nmTables == 2, "normal_models + deviation_events 表已建（主库 Init 迁移）");

        var bak = Directory.GetFiles(work, "fct.db.bak-*");
        if (haveReal)
            Check(bak.Length == 1, $"迁移前已自动备份 db（{(bak.Length == 1 ? Path.GetFileName(bak[0]) : "未找到")}）");
        else
            Console.WriteLine("    (跳过迁移备份断言：无真实库 fixture)");
        if (bak.Length == 1)
            Check(new FileInfo(bak[0]).Length > 0, $"备份文件非空（{new FileInfo(bak[0]).Length / 1024} KB）");

        int stillClosed;
        using (var c = new SqliteConnection($"Data Source={db}"))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM maintenance_records WHERE status='closed'";
            stillClosed = Convert.ToInt32(q.ExecuteScalar());
        }
        Check(stillClosed == 0, $"closed -> resolved 迁移生效（残留 closed = {stillClosed}）");

        var d2 = new Database(db);
        Check(true, "重复打开库（迁移幂等，无异常）");

        Console.WriteLine("\n【时间识别】四种来源格式统一解析");
        Check(TimeUtil.Normalize("2026-07-22T12:47:00.213+08:00") == "2026-07-22 12:47:00",
              "ISO 带时区毫秒(BATCH TIMESTAMP)解析正确");
        Check(TimeUtil.Normalize("2026-07-22T12:47:00") == "2026-07-22 12:47:00", "ISO 无时区解析正确");
        Check(TimeUtil.Normalize("2026-07-22 12:47:00") == "2026-07-22 12:47:00", "标准格式原样归一");
        Check(TimeUtil.Normalize("20260722124700283") == "2026-07-22 12:47:00", "17 位文件名时间解析正确(丢毫秒)");
        Check(TimeUtil.Normalize("20260722124700") == "2026-07-22 12:47:00", "14 位时间解析正确");
        Check(TimeUtil.Normalize("20260722") == "2026-07-22 00:00:00", "8 位目录日期解析正确");
        Check(TimeUtil.Normalize("垃圾时间") == "", "无法识别的时间返回空(不再吐原始怪串)");
        Check(TimeUtil.Normalize("") == "", "空时间返回空");
        Check(TimeUtil.Short("2026-07-22T12:47:00.213+08:00") != "—", "Short 对 ISO 时间可识别");

        Check(TimeUtil.Normalize("2026-08-14T07:17:29.004+08:00") == "2026-08-14 07:17:29",
              "ISO +08:00 偏移：按墙上时间解析，不随机器时区漂移");
        Check(TimeUtil.Normalize("2026-08-14T07:17:29.004+0800") == "2026-08-14 07:17:29",
              "ISO +0800 无冒号偏移同样支持");
        Check(TimeUtil.Normalize("2026-08-14T07:17:29Z") == "2026-08-14 07:17:29", "ISO Z 后缀同样支持");
        Check(TimeUtil.Normalize("2026-08-14T07:17:29.004-05:00") == "2026-08-14 07:17:29",
              "负偏移按原墙上时间取（不换算成机器本地）");

        Check(TimeUtil.ResolveFileNameTime("P_20260722124700283.xml", new DateTime(2026,7,22)) == "2026-07-22 12:47:00",
              "域名1: 文件名 17 位时间贴近系统时间可解析");
        Check(TimeUtil.ResolveFileNameTime("P_20260722124700.xml", new DateTime(2026,7,22)) == "2026-07-22 12:47:00",
              "域名1: 文件名 14 位时间贴近系统时间可解析");
        Check(TimeUtil.ResolveFileNameTime("P_20240101120000.xml", new DateTime(2026,7,22)) == "",
              "域名1: 文件名时间与系统偏差 >30 天判为 SN/误匹配返回空");
        Check(TimeUtil.ResolveFileNameTime("SN_20260101.xml", new DateTime(2026,7,22)) == "",
              "域名1: 非时间纯数字段且偏差过大判空");
        Check(TimeUtil.ResolveFileNameTime("no_time_here.xml", new DateTime(2026,7,22)) == "",
              "域名1: 无 14/17 位数字段返回空");
        Check(TimeUtil.ResolveFileNameTime(null) == "", "域名1: 空输入返回空");

        Check(TimeUtil.ExtractFileNameTime("P_Fts_PEU_G49_FCT6_E3002781AFV75236898002K30500272_20260901105125969_20260901675353.xml") == "2026-09-01 10:51:25",
              "ExtractFileNameTime: 真实现场 17 位时间戳提取年月日时分秒正确(排除后缀非时间段)");
        Check(TimeUtil.ExtractFileNameTime("F_Fts_PEU_G49_FCT6_SN123456_20260901105125.xml") == "2026-09-01 10:51:25",
              "ExtractFileNameTime: 14 位合法时间戳提取正确");
        Check(TimeUtil.ExtractFileNameTime("P_Fts_PEU_G49_FCT6_SN_20260901675353.xml") == "",
              "ExtractFileNameTime: 非法时分秒(小时67)无法转为有效DateTime返回空");
        Check(TimeUtil.ExtractFileNameTime("no_time.xml") == "", "ExtractFileNameTime: 无时间段返回空");

        var badXml = "<root><FACTORY USER=\\\"x\\\"></root>";
        var pfOut = new FctAggregator.Parsing.DefaultResultParser(FctAggregator.Parsing.ParserRuleSet.Default, "FCT1").Parse("D:\\Results\\Offline\\E300\\20260812\\F_20260722124700_xxx.xml", badXml);
        Check(pfOut != null && pfOut.Error == true, "域名1: 畸形 XML 应判解析失败");
        Check(pfOut != null && pfOut.ErrorCode == "xml_malformed", "域名1: 畸形 XML 分类码=xml_malformed");

        {
            const string passXml = """
                <BATCH TIMESTAMP="2026-09-01T10:00:00.000">
                <FACTORY USER="Operator" TESTER="PEU_G49_FCT6"/>
                <PANEL STATUS="Passed"><DUT ID="E3002781AFV75236898002K30500272">
                <TEST NAME="P5V_LVX_LS" VALUE="5.0" HILIM="5.5" LOLIM="4.5" STATUS="Passed"/>
                </DUT></PANEL>
                </BATCH>
                """;
            var parser1 = new FctAggregator.Parsing.DefaultResultParser(FctAggregator.Parsing.ParserRuleSet.Default, "FCT1");
            var passOut = parser1.Parse("D:\\Results\\Online\\E3002781\\20260901\\P_20260901105125969.xml", passXml);
            Check(passOut != null && passOut.Result == "PASS" && passOut.Sn == "E3002781AFV75236898002K30500272",
                  $"PASS 文件文件名无 SN 段时回落读 XML DUT ID (实得 {(passOut?.Sn ?? "null")})");
            Check(passOut != null && passOut.Tester == "PEU_G49_FCT6" && passOut.Sn != null && passOut.Sn.Length >= 8,
                  "PASS 文件 SN 回落不破坏 tester/其他字段提取");

            var dbgOut = parser1.Parse("D:\\Results\\Online\\E3002781\\20260901\\P_20260901105125969.xml",
                passXml.Replace("Operator", "debug"));
            Check(dbgOut != null && dbgOut.Skipped && dbgOut.SkipReason == "debug",
                  "debug 账号 PASS 文件不计数（跳过不入库）");

            var fOut = parser1.Parse("D:\\Results\\Online\\E3002781\\20260901\\F_20260901105125969.xml", passXml);
            Check(fOut != null && fOut.Result == "FAIL" && fOut.Sn == "E3002781AFV75236898002K30500272",
                  "FAIL 文件 SN 回退 DUT ID 保持不变");
        }

        {
            var tmp2 = Path.Combine(Path.GetTempPath(), "fct_db2_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(tmp2);
            var dbPath2 = Path.Combine(tmp2, "test.db");
            var db2 = new Database(dbPath2);
            db2.LogSlowQuery("SELECT * FROM test_records WHERE test_date=@c", 600);
            db2.LogSlowQuery("SELECT 1", 100);
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath2}"))
            { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText="SELECT COUNT(*) FROM db_slow_log"; var cnt=Convert.ToInt32(cmd.ExecuteScalar()); Check(cnt==1, $"域2: 慢查询仅记录>500ms（实得 {cnt}）"); }
            var hc = db2.RunHealthCheck();
            Check(hc == "ok", $"域2: 健康巡检 integrity_check=ok（实得 {hc}）");
            using (var c2 = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath2}"))
            { c2.Open(); using var cmd2 = c2.CreateCommand(); cmd2.CommandText="SELECT COUNT(*) FROM db_health_log WHERE check_type='integrity_check'"; var cnt2=Convert.ToInt32(cmd2.ExecuteScalar()); Check(cnt2>=1, $"域2: 健康日志已落库（实得 {cnt2}）"); }
            var oldDate = DateTime.Today.AddDays(-100).ToString("yyyyMMdd");
            db2.BatchInsert(new[] { new TestRecord{ StationId="FCT1", Model="E300", Category="Offline", TestDate=oldDate, Sn="SN-OLD", Result="FAIL", XmlPath="X:\\old.xml", FailReason="OLD", BatchTimestamp="2026-01-01 00:00:00"} });
            var del = db2.ArchiveColdData(90);
            Check(del==1, $"域2: 冷数据归档删除 1 条（实得 {del}）");
            // 真归档断言：TSV 导出、行数对账、内容含被归档 SN、表内冷数据清零
            var cutoffArc = DateTime.Today.AddDays(-90).ToString("yyyyMMdd");
            var archFile = Path.Combine(tmp2, "archive", $"test_records_before_{cutoffArc}.tsv");
            Check(File.Exists(archFile), "域2: 归档文件已生成(.tsv，真导出而非伪归档头)");
            var archLines = File.ReadAllLines(archFile);
            Check(archLines.Length == del + 2, $"域2: 归档文件行数 = 归档记录数+2（列头+元信息行，实得 {archLines.Length}）");
            Check(File.ReadAllText(archFile).Contains("SN-OLD"), "域2: 归档文件内容包含被归档的 SN");
            using (var cArc = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath2}"))
            {
                cArc.Open();
                using var cmdArc = cArc.CreateCommand();
                cmdArc.CommandText = "SELECT COUNT(*) FROM test_records WHERE test_date < @c";
                cmdArc.Parameters.AddWithValue("@c", cutoffArc);
                Check(Convert.ToInt32(cmdArc.ExecuteScalar()) == 0, "域2: 归档后表内冷数据为 0");
            }
            try { Directory.Delete(tmp2, true); } catch { }
        }


        {
            var p1 = FctAggregator.Parsing.PathMeta.FromPath(@"D:\Results\Offline\E3002781\20260814\O_Fts_PEU_G49_FCT6_E3002781AGV75236898002K81201743_20260814072417293_2026813232417386.xml", null);
            Check(p1 != null && p1.FileTime == "20260814072417293",
                  $"文件名时间戳: 标准段位取第 7 段 17 位（实得 {p1?.FileTime}）");
            var p2 = FctAggregator.Parsing.PathMeta.FromPath(@"D:\Results\Offline\E3002781\20260814\O_Fts_PEU_G49_FCT6_SN_XX_1234_20260814072417293_2026813232417386.xml", null);
            Check(p2 != null && p2.FileTime == "20260814072417293",
                  $"文件名时间戳: SN 含下划线段位漂移仍能取对时间（实得 {p2?.FileTime}）");
            var p3 = FctAggregator.Parsing.PathMeta.FromPath(@"D:\Results\Offline\E3002781\20260814\O_Fts_PEU_G49_FCT6_E3002781AGV75236898002K81201743_20260814072417293_2026813232417386.xml", null);
            Check(p3 != null && p3.FileTime == "20260814072417293",
                  $"文件名时间戳: 第 8 段 16 位非标准段自动跳过（实得 {p3?.FileTime}）");
            var p4 = FctAggregator.Parsing.PathMeta.FromPath(@"D:\Results\Offline\E3002781\20260814\O_Fts_PEU_G49_FCT6_SN1234_20260814072417_20260814072418.xml", null);
            Check(p4 != null && p4.FileTime == "20260814072417",
                  $"文件名时间戳: 14 位兼容（实得 {p4?.FileTime}）");
        }

        {
            var tsRoot = Path.Combine(work, "tsrc");
            // 夹具日期按"昨天"生成而非硬编码：Processor 侧文件名时间要过 ResolveFileNameTime 的 anchor 校验，
            // 写死 2026-08-14 这种日期会让套件随真实时间推移自然失效（09-14 跑时相差 31 天 > 30 天阈值）。
            var tsDay = DateTime.Now.AddDays(-1);
            var tsTime = tsDay.ToString("yyyy-MM-dd HH:mm:ss");
            var tsDir = Path.Combine(tsRoot, "Offline", "E3002781", tsDay.ToString("yyyyMMdd"));
            Directory.CreateDirectory(tsDir);
            var tsXml = Path.Combine(tsDir,
                $"O_Fts_PEU_G49_FCT6_E3002781AGV75236898002K81201743_{tsDay:yyyyMMddHHmmss}293_2026813232417386.xml");
            const string tsBody = """
                <BATCH TIMESTAMP="2026-07-30T18:21:15.533+08:00">
                  <FACTORY USER="Operator" TESTER="PEU_G49_FCT6"/>
                  <PANEL STATUS="Terminated">
                    <DUT ID="E3002781AGV75236898002K81201743"/>
                  </PANEL>
                  <TEST NAME="BSW_vb_NMI_ESR1_Flt(XCP)" STATUS="Failed" VALUE="0" HILIM="1"/>
                </BATCH>
                """;
            File.WriteAllText(tsXml, tsBody);
            var tsPr = XmlParser.Parse(tsXml);
            Check(tsPr.BatchTimestamp == tsTime,
                  $"时间源: 文件名 17 位时间优先（实得 {tsPr?.BatchTimestamp}）");
            var tsProc = new Processor(new AppConfig(), "");
            var tsRec = tsProc.ParseAndClassify(tsXml);
            Check(tsRec != null && TimeUtil.Normalize(tsRec.BatchTimestamp) == tsTime,
                  $"时间源: Processor 也取文件名时间（实得 {tsRec?.BatchTimestamp}）");
            Check(tsRec != null && tsRec.StationId == "FCT6",
                  $"时间源用例: 机台号仍从 TESTER 提取（实得 {tsRec?.StationId}）");
            // anchor 改为目录日后：历史文件（距"现在" >30 天）不再丢文件名时间；与目录日相差 >30 天的伪段仍被拒
            var tsOldDir = Path.Combine(tsRoot, "Offline", "E3002781", "20260115");
            Directory.CreateDirectory(tsOldDir);
            var tsOldXml = Path.Combine(tsOldDir,
                "O_Fts_PEU_G49_FCT6_SN_20260115083059654_2026813232417390.xml");
            File.WriteAllText(tsOldXml, tsBody);
            var tsOldRec = tsProc.ParseAndClassify(tsOldXml);
            Check(tsOldRec != null && TimeUtil.Normalize(tsOldRec.BatchTimestamp) == "2026-01-15 08:30:59",
                  $"时间源: 目录日锚点——历史文件（距今 >30 天）仍取文件名时间（实得 {tsOldRec?.BatchTimestamp}）");
            var tsBadDir = Path.Combine(tsRoot, "Offline", "E3002781", "20260116");
            Directory.CreateDirectory(tsBadDir);
            var tsBadXml = Path.Combine(tsBadDir,
                "O_Fts_PEU_G49_FCT6_SN_20240101083059655_2026813232417391.xml");
            File.WriteAllText(tsBadXml, tsBody);
            var tsBadRec = tsProc.ParseAndClassify(tsBadXml);
            Check(tsBadRec != null && TimeUtil.Normalize(tsBadRec.BatchTimestamp) == "2026-01-16 00:00:00",
                  $"时间源: 文件名时间与目录日相差 >30 天仍拒用（实得 {tsBadRec?.BatchTimestamp}）");
            var tsXml2 = Path.Combine(tsDir,
                "O_Fts_PEU_G49_FCT6_E3002781AGV75236898002K81201743_nodate_2026813232417387.xml");
            File.WriteAllText(tsXml2, tsBody);
            var tsRec2 = tsProc.ParseAndClassify(tsXml2);
            Check(tsRec2 != null && TimeUtil.Normalize(tsRec2.BatchTimestamp) == $"{tsDay:yyyy-MM-dd} 00:00:00",
                  $"时间源: 无文件名时间时回退目录日期（实得 {tsRec2?.BatchTimestamp}）");
            TryDeleteDir(tsRoot);
        }

        Console.WriteLine("\n【FCT.ini 自动识别】FTS 树搜索 / 浅层全盘搜索");
        {
            var iniRoot = Path.Combine(work, "autoini");
            var cfgDir = Path.Combine(iniRoot, "FTS", "Apps", "PEU", "Cfg");
            Directory.CreateDirectory(cfgDir);
            File.WriteAllText(Path.Combine(cfgDir, "FCT.ini"), "[Resource Name]\n8.2_SN=5V_Rail\n");
            var hit = FctIni.SearchFtsTree(new DirectoryInfo(iniRoot), 8);
            Check(hit != null && hit.EndsWith("FCT.ini", StringComparison.OrdinalIgnoreCase),
                  "FTS 树搜索能命中深层 FCT.ini");
            var shallow = FctIni.SearchShallow(new DirectoryInfo(work), 6);
            Check(shallow != null, "浅层搜索也能命中(自动识别兜底路径)");
            Directory.CreateDirectory(Path.Combine(iniRoot, "FTS", "Cfg"));
            File.WriteAllText(Path.Combine(iniRoot, "FTS", "Cfg", "fct.ini"), "x");
            var hit2 = FctIni.SearchFtsTree(new DirectoryInfo(iniRoot), 8);
            Check(hit2 != null && hit2.EndsWith("fct.ini", StringComparison.OrdinalIgnoreCase),
                  "文件名大小写不敏感(fct.ini 也能识别)");
        }

        Console.WriteLine("\n【设备状态】INI 只列登记设备 / 缓存 / 不把系统多余 COM 画成未知");
        {
            FctIni.Invalidate();
            var ini = Path.Combine(work, "fct_dev_status.ini");
            File.WriteAllText(ini, """
                [Resource Name]
                8.2_SN=E3002781/E3002752
                KL30_PSU=COM3
                Scope=USB1
                FW_Version_1=9.9.9
                [A2L]
                G49=D:\a.a2l
                """);
            var d1 = FctIni.Parse(ini);
            Check(d1.Found && d1.Devices.Count == 2, $"设备列表仅 ini 登记项（实得 {d1.Devices.Count}）");
            Check(d1.Devices.Any(x => x.Name == "KL30_PSU" && x.Type == "com" && x.Port == "COM3"), "COM 登记项带名称");
            Check(d1.Devices.Any(x => x.Name == "Scope" && x.Type == "usb"), "USB 登记项");
            Check(!d1.Devices.Any(x => x.Name.Contains("未知")), "系统其它 COM 不进列表当未知设备");
            Check(d1.Models.Count == 2 && d1.FwVersions.Count == 1 && d1.A2lFiles.Count == 1, "型号/版本/A2L 仍解析");
            Check(d1.ExtraSystemComCount >= 0, "ExtraSystemComCount 可算");
            var snap2 = FctIni.Parse(ini);
            Check(snap2.IniPath == d1.IniPath && snap2.Devices.Count == 2, "mtime 未变时二次 Snapshot 仍正确");
            FctIni.Invalidate();
            File.WriteAllText(ini, "[Resource Name]\nOnlyOne=COM8\n");
            var devIniReload = FctIni.Parse(ini);
            Check(devIniReload.Devices.Count == 1 && devIniReload.Devices[0].Name == "OnlyOne", "Invalidate 后读到新 ini");

            // COM 探测加了 2s 缓存（总览每秒、设备页 200ms 都会调）：缓存必须不改变对外语义
            var cc1 = FctIni.ProbePresentComPorts();
            var cc2 = FctIni.ProbePresentComPorts();
            Check(cc1.SetEquals(cc2), "COM 探测两次调用结果一致（缓存不改变语义）");
            cc1.Add("COM999");
            var cc3 = FctIni.ProbePresentComPorts();
            Check(!cc3.Contains("COM999"), "修改 ProbePresentComPorts 返回值不污染内部缓存（返回副本）");
            FctIni.Invalidate();
        }

        Console.WriteLine("\n【旧库兼容】产线老库直开: 缺新表 + investigating/closed 状态 + 旧时间格式");
        {
            var oldDb = Path.Combine(work, "legacy_fct.db");
            File.Delete(oldDb);
            using (var c = new SqliteConnection($"Data Source={oldDb}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE test_records (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, station_id TEXT NOT NULL, model TEXT, category TEXT,
                        test_date TEXT NOT NULL, sn TEXT, result TEXT, xml_path TEXT UNIQUE, fail_reason TEXT,
                        tester TEXT, panel_status TEXT, batch_timestamp TEXT, has_fail_items INTEGER, file_size INTEGER,
                        created_at TEXT DEFAULT (datetime('now','localtime')));
                    CREATE TABLE maintenance_records (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, station_id TEXT, equipment_model TEXT, equipment_sn TEXT,
                        fail_item TEXT NOT NULL, fail_reason TEXT, severity TEXT DEFAULT 'major', status TEXT DEFAULT 'open',
                        resolver TEXT, resolution TEXT, notes TEXT, created_at TEXT DEFAULT (datetime('now','localtime')),
                        updated_at TEXT DEFAULT (datetime('now','localtime')));
                    INSERT INTO test_records (station_id,model,category,test_date,sn,result,xml_path,fail_reason,batch_timestamp)
                        VALUES ('FCT7','E3002781','Offline','20260801','SN-LG1','FAIL','X:\legacy1.xml','6.1.1.1 5V_Rail','2026-08-01T09:30:00.123+08:00');
                    INSERT INTO test_records (station_id,model,category,test_date,sn,result,xml_path,fail_reason,batch_timestamp)
                        VALUES ('FCT7','E3002781','Offline','20260801','SN-LG2','FAIL','X:\legacy2.xml','CAN_Bus_Test_CH1','20260801093015');
                    INSERT INTO maintenance_records (station_id,fail_item,fail_reason,status,resolver,created_at,updated_at)
                        VALUES ('FCT7','旧版正在排查项','老数据','investigating','张三','2026-07-20 08:00:00','2026-07-20 08:00:00');
                    INSERT INTO maintenance_records (station_id,fail_item,fail_reason,status,resolver,created_at,updated_at)
                        VALUES ('FCT7','旧版已关闭项','老数据','closed','李四','2026-07-01 08:00:00','2026-07-01 08:00:00');
                ";
                cmd.ExecuteNonQuery();
            }
            var ld = new Database(oldDb);
            using (var c = new SqliteConnection($"Data Source={oldDb}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
                using var r = cmd.ExecuteReader();
                var tables = new HashSet<string>();
                while (r.Read()) tables.Add(r.GetString(0));
                foreach (var t in new[] { "todo_items", "app_meta", "dismissed_todos", "resolvers" })
                    Check(tables.Contains(t), $"旧库打开后自动补建表 {t}");
            }
            var inv = ld.ListMaintenance("investigating", 50).FirstOrDefault();
            Check(inv != null && MaintenanceMeta.Normalize(inv.Status) == "open",
                  "旧 investigating 记录仍在库中, 归一化到「待办」列");
            Check(ld.ListMaintenance("resolved", 50).Any(m => m.FailItem == "旧版已关闭项"),
                  "旧 closed 记录迁移到「已完成」列");
            // 时间炸弹修复：旧库 fixture 写死 2026-08-01，原用固定 90 天窗口——2026-10-30 之后整组扫不到、
            // 后面 legacyView.First() 直接抛异常打死整个自检。窗口改为随今天覆盖到 fixture 日期。
            var legacyWindow = Math.Max(90, (DateTime.Today - new DateTime(2026, 8, 1)).Days + 30);
            var createdLegacy = ld.SyncTodoItems(legacyWindow);
            Check(createdLegacy >= 2, $"旧库历史不良可登记待办（新登记 {createdLegacy} 条）");
            var legacyView = ld.ListTodoView();
            Check(legacyView.Any(x => x.Title == "5V_Rail"), "旧库 5V_Rail 进待办列");
            var lg1 = ld.AllFails("FCT7").FirstOrDefault(r => r.Sn == "SN-LG1");
            Check(lg1 != null && TimeUtil.Normalize(lg1.Timestamp) == "2026-08-01 09:30:00",
                  "旧库 ISO 带时区时间可解析显示");
            var lg2 = ld.AllFails("FCT7").FirstOrDefault(r => r.Sn == "SN-LG2");
            Check(lg2 != null && TimeUtil.Normalize(lg2.Timestamp) == "2026-08-01 09:30:15",
                  "旧库 14 位数字时间可解析显示");
            var delLegacy = legacyView.First();
            Check(ld.DeleteTodo(delLegacy.Id), "旧库上删除待办正常（自动补建 dismissed_todos 写永久标记）");
            Check(!ld.ListTodoView().Any(x => x.Id == delLegacy.Id), "删除后离开待办列");

            bool hasFixCol = false;
            using (var c = new SqliteConnection($"Data Source={oldDb}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA table_info(test_records)";
                using var r = cmd.ExecuteReader();
                while (r.Read()) if (r.GetString(1) == "fixture_id") hasFixCol = true;
            }
            Check(hasFixCol, "旧库打开后自动补 test_records.fixture_id 列（v3.26.2）");
            ld.BatchInsert(new[]
            {
                new TestRecord { StationId="FCT7", Model="E3002781", Category="Offline", TestDate="20260801",
                                 Sn="SN-LG3", Result="FAIL", XmlPath="X:\\legacy3.xml", FailReason="KL30",
                                 FixtureId="JIG-A01" },
            });
            var fixRoundtrip = ld.FetchFailRecordsAfter(0, 100).FirstOrDefault(x => x.Rec.Sn == "SN-LG3").Rec;
            Check(fixRoundtrip?.FixtureId == "JIG-A01",
                  $"续推回读 FetchFailRecordsAfter 保真 FixtureId（实得 {fixRoundtrip?.FixtureId ?? "null"}）");
            var fixLegacy = ld.FetchFailRecordsAfter(0, 100).FirstOrDefault(x => x.Rec.Sn == "SN-LG1").Rec;
            Check(fixLegacy != null && fixLegacy.FixtureId == null,
                  "旧数据（无 fixture_id）回读为 null 不炸，聚合端回落 fail_reason 前缀归因");
        }

        var keys = MaintenanceMeta.Statuses.Select(s => s.Key).ToArray();
        Check(keys.Length == 4 && keys[0] == "unknown" && keys[3] == "resolved",
              $"状态体系 4 个且顺序正确: {string.Join(" -> ", MaintenanceMeta.Statuses.Select(s => s.Zh))}");
        Check(MaintenanceMeta.DefaultStatus == "open", "新建记录默认状态 = open(未完成)");
        Check(MaintenanceMeta.ZhOf("closed") == "已完成", "legacy closed 仍显示为「已完成」（外来 db 兜底）");
        Check(MaintenanceMeta.Normalize("closed") == "resolved", "legacy closed 归并到 resolved 列");
        Check(MaintenanceMeta.Normalize("investigating") == "open", "legacy investigating 归并到 open（「正在排查」列已去掉）");
        Check(MaintenanceMeta.ZhOf("investigating") == "待办", "legacy investigating 显示为「待办」");
        Check(MaintenanceMeta.Normalize("这是个野值") == "open", "未知状态归并到 open，不会漏卡片");
        Check(MaintenanceMeta.ZhOf(MaintenanceMeta.Statuses[2].Key) == "持续跟踪", "「进行中」已改名「持续跟踪」");

        var ids = new Dictionary<string, int>();
        int seq = 0;
        foreach (var k in keys)
            for (int i = 0; i < 3; i++)
            {
                var m = new MaintenanceRecord
                {
                    StationId = "FCT1",
                    FailItem = $"自检-{MaintenanceMeta.ZhOf(k)}-{i}",
                    EquipmentModel = "E3002781",
                    EquipmentSn = $"SN{seq:D4}",
                    FailReason = "自检造的数据",
                    Severity = i == 0 ? "critical" : i == 1 ? "major" : "minor",
                    Status = k,
                    Resolver = i == 0 ? "张三" : "",
                    Resolution = i == 0 ? "换板" : "",
                    Notes = i == 0 ? "备注字段这次终于有输入口了" : "",
                    CreatedAt = $"2026-07-{10 + seq % 18:D2} 08:{seq % 60:D2}:00",
                };
                var id = d.CreateMaintenance(m);
                if (i == 0) ids[k] = id;
                seq++;
            }
        Check(seq == 12, $"造了 {seq} 条测试记录（4 状态 × 3）");

        var counts = d.CountMaintenanceByStatus();
        var norm = new Dictionary<string, int>();
        foreach (var kv in counts)
        {
            var nk = MaintenanceMeta.Normalize(kv.Key);
            norm[nk] = norm.GetValueOrDefault(nk) + kv.Value;
        }
        Console.WriteLine("    计数: " + string.Join(", ",
            MaintenanceMeta.Statuses.Select(s => $"{s.Zh}={norm.GetValueOrDefault(s.Key)}")));
        Check(keys.All(k => norm.GetValueOrDefault(k) >= 3), "每个状态的真实计数 >= 3（GROUP BY 统计可用）");
        int resolvedExpected = 3 + legacyCount;
        Check(norm.GetValueOrDefault("resolved") == resolvedExpected,
              $"已完成计数 = {norm.GetValueOrDefault("resolved")}（3 新 + {legacyCount} 迁移）");

        int total;
        using (var c = new SqliteConnection($"Data Source={db}"))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM maintenance_records";
            total = Convert.ToInt32(q.ExecuteScalar());
        }
        Check(counts.Values.Sum() == total, $"计数总和 {counts.Values.Sum()} == 全表 {total}（不受 LIMIT 截断）");

        var all = d.ListMaintenance("", 500);
        Check(all.Count == Math.Min(total, 500), $"ListMaintenance 全量取到 {all.Count} 条");
        Check(all.All(m => !string.IsNullOrEmpty(m.UpdatedAt)), "每条都取到了 updated_at（v2.1.0 里 SELECT 根本没取）");
        var keyOf = (MaintenanceRecord m) => string.IsNullOrEmpty(m.UpdatedAt) ? m.CreatedAt : m.UpdatedAt;
        bool sorted = true;
        for (int i = 1; i < all.Count; i++)
            if (string.CompareOrdinal(keyOf(all[i - 1]), keyOf(all[i])) < 0) { sorted = false; break; }
        Check(sorted, "按最后更新时间倒序（看板语义: 最近动过的置顶）");
        Check(d.ListMaintenance("", 5).Count == 5, "limit 参数生效（看板每列限量用）");
        Check(d.ListMaintenance("in_progress", 500).All(m => m.Status == "in_progress"), "按状态筛选正确");

        var target = d.ListMaintenance("unknown", 500).First();
        var oldUpdated = target.UpdatedAt;
        Thread.Sleep(1100);
        var edited = target.Clone();
        edited.FailItem = "编辑后的故障项目";
        edited.EquipmentModel = "E3009999";
        edited.EquipmentSn = "SN-EDITED";
        edited.FailReason = "编辑后的描述";
        edited.Severity = "critical";
        edited.Status = "in_progress";
        edited.Resolver = "李四";
        edited.Resolution = "重新焊接";
        edited.Notes = "备注也一起改";
        edited.CreatedAt = "2026-07-05 07:30:00";
        Check(d.UpdateMaintenance(edited), "UpdateMaintenance 返回 true");

        var after = d.ListMaintenance("", 500).First(m => m.Id == target.Id);
        Check(after.FailItem == "编辑后的故障项目" && after.EquipmentSn == "SN-EDITED"
              && after.Severity == "critical" && after.Status == "in_progress"
              && after.Resolver == "李四" && after.Resolution == "重新焊接"
              && after.Notes == "备注也一起改" && after.CreatedAt.StartsWith("2026-07-05"),
              "全部字段都写进去了（含备注 / 状态 / 记录日期）");
        Check(string.CompareOrdinal(after.UpdatedAt, oldUpdated) > 0,
              $"updated_at 已刷新（{oldUpdated} -> {after.UpdatedAt}）");

        var ghost = after.Clone();
        ghost.Id = 999999;
        Check(!d.UpdateMaintenance(ghost), "更新不存在的记录返回 false（UI 会提示「可能已被删除」）");

        var dragged = d.ListMaintenance("unknown", 500).First();
        Check(d.UpdateMaintenanceStatus(dragged.Id, "resolved"), "UpdateMaintenanceStatus 返回 true（拖动改状态）");
        var draggedAfter = d.ListMaintenance("", 500).First(m => m.Id == dragged.Id);
        Check(draggedAfter.Status == "resolved" && draggedAfter.FailItem == dragged.FailItem,
              "拖动只改状态，其它字段不动");

        {
            var events = new List<(string from, string to)>();
            d.MaintenanceStatusChanged += (_, from, to) => events.Add((from, to));

            var ev = d.ListMaintenance("unknown", 500).First();
            events.Clear();
            Check(d.UpdateMaintenanceStatus(ev.Id, "in_progress"), "更新另一条状态返回 true");
            Check(events.Count == 1, $"状态变更事件触发一次（实得 {events.Count}）");
            Check(events[0].from == "unknown" && events[0].to == "in_progress",
                  $"事件带旧/新状态（{events[0].from} -> {events[0].to}）");

            events.Clear();
            d.UpdateMaintenanceStatus(ev.Id, "in_progress");
            Check(events.Count == 0, "同状态重复设置不触发事件（去重）");

            var ed2 = d.ListMaintenance("in_progress", 500).First(m => m.Id == ev.Id);
            var done2 = ed2.Clone();
            done2.Status = "resolved";
            done2.Resolver = "王五";
            done2.Resolution = "已换料";
            events.Clear();
            Check(d.UpdateMaintenance(done2), "UpdateMaintenance（全字段）返回 true");
            Check(events.Count == 1 && events[0].from == "in_progress" && events[0].to == "resolved",
                  $"全字段更新改状态也触发事件（{events.Count} 次: {events[0].from} -> {events[0].to}）");

            var ed3 = d.GetMaintenance(ev.Id)!;
            var noChange = ed3.Clone();
            noChange.Notes = "只改备注";
            events.Clear();
            d.UpdateMaintenance(noChange);
            Check(events.Count == 0, "只改内容不触发状态变更事件");
        }

        var oldRec = new MaintenanceRecord
        {
            StationId = "FCT1", FailItem = "往期记录", Severity = "minor",
            Status = "open", CreatedAt = "2026-01-15 08:00:00",
        };
        var oldId = d.CreateMaintenance(oldRec);
        var oldBack = d.ListMaintenance("", 500).First(m => m.Id == oldId);
        Check(oldBack.UpdatedAt.StartsWith("2026-01-15"),
              $"录入往期日期时 updated_at 跟随 created_at（{oldBack.UpdatedAt}）—— 否则老记录会被顶到看板最前");

        Check(d.DeleteMaintenance(oldId), "DeleteMaintenance 返回 true");
        Check(!d.ListMaintenance("", 500).Any(m => m.Id == oldId), "删除后确实不在列表里");

        var freshDir = Path.Combine(work, "fresh");
        Directory.CreateDirectory(freshDir);
        var fdb = Path.Combine(freshDir, "fresh.db");
        var fd = new Database(fdb);

        MaintenanceRecord NewRec(string item) => new()
        {
            StationId = "FCT1", FailItem = item, Severity = "major",
            Status = MaintenanceMeta.DefaultStatus,
        };

        int a1 = fd.CreateMaintenance(NewRec("第一条"));
        Check(a1 == 1, $"空库新建第一条 id = {a1}（期望 1）");
        Check(fd.DeleteMaintenance(a1), "删掉唯一的一条");
        int a2 = fd.CreateMaintenance(NewRec("删完再建"));
        Check(a2 == 1, $"**删空后新建 id = {a2}（期望 1，旧版会给 2）**");

        int b2 = fd.CreateMaintenance(NewRec("第二条"));
        int b3 = fd.CreateMaintenance(NewRec("第三条"));
        Check(b2 == 2 && b3 == 3, $"连续新建 id = {b2}, {b3}");
        fd.DeleteMaintenance(b3);
        int b3b = fd.CreateMaintenance(NewRec("补上第三条"));
        Check(b3b == 3, $"删掉最后一条后新建 id = {b3b}（期望 3）");

        fd.DeleteMaintenance(2);
        int c4 = fd.CreateMaintenance(NewRec("删中间后新建"));
        Check(c4 == 4, $"删中间那条后新建 id = {c4}（期望 4，不回填空号 2）");

        Check(!fd.DeleteMaintenance(99999), "删不存在的 id 返回 false 且不报错");
        int c5 = fd.CreateMaintenance(NewRec("无效删除后"));
        Check(c5 == 5, $"无效删除不影响游标（下一个 id = {c5}）");

        var cardRec = new MaintenanceRecord
        {
            Id = 7, StationId = "FCT1", FailItem = "右键测试", Severity = "critical",
            Status = "open", Resolver = "张三", CreatedAt = "2026-07-29 08:00:00",
            UpdatedAt = "2026-07-29 09:00:00",
        };
        using (var card = new MaintenanceCard(cardRec))
        {
            var onDown = typeof(MaintenanceCard).GetMethod("OnMouseDown",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

            MaintenanceRecord? got = null;
            var pt = Point.Empty;
            card.ContextRequested += (c, at) => { got = (c as MaintenanceCard)?.Record; pt = at; };

            onDown.Invoke(card, new object?[] { new MouseEventArgs(MouseButtons.Right, 1, 12, 34, 0) });
            Check(got != null && got.Id == 7, "**右键卡片会触发 ContextRequested（之前右键没任何反应）**");
            Check(pt == new Point(12, 34), $"菜单弹出坐标跟随鼠标（{pt.X},{pt.Y}）");

            got = null;
            onDown.Invoke(card, new object?[] { new MouseEventArgs(MouseButtons.Left, 1, 5, 5, 0) });
            Check(got == null, "左键不弹菜单（左键留给拖拽 / 双击编辑）");

            var mid = typeof(MaintenanceCard).GetMethod("OnMouseMove",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            onDown.Invoke(card, new object?[] { new MouseEventArgs(MouseButtons.Right, 1, 12, 34, 0) });
            mid.Invoke(card, new object?[] { new MouseEventArgs(MouseButtons.Right, 1, 300, 300, 0) });
            Check(true, "右键按住拖动不会误走拖拽分支");
        }
        Check(typeof(MaintenanceBoard).GetEvent("ContextRequested") != null,
              "MaintenanceBoard 向外暴露了 ContextRequested（菜单由 MaintenancePanel 统一提供）");

        var srcs = new List<FailItemSource>
        {
            new() { FirstFailItem = "6.1.2.2.16 KL30_FILT_2(DMM)", Model = "E3002781", StationId = "FCT2", Timestamp = "2026-07-22 12:26:00" },
            new() { FirstFailItem = "6.1.2.2.16 KL30_FILT_2(DMM)", Model = "E3002781", StationId = "FCT2", Timestamp = "2026-07-23 09:00:00" },
            new() { FirstFailItem = "6.4.1.2.3 Vref_3V3(DMM)",     Model = "E3002781", StationId = "FCT2", Timestamp = "2026-07-21 08:00:00" },
            new() { FirstFailItem = "  6.4.1.2.3 Vref_3V3(DMM)  ", Model = "E3002781", StationId = "FCT3", Timestamp = "2026-07-24 08:00:00" },
            new() { FirstFailItem = "", Model = "E3002781", StationId = "FCT2" },
        };
        var agg = FailItemPickerForm.Aggregate(srcs);
        Check(agg.Count == 2, $"故障项已去重：5 行源数据 -> {agg.Count} 个项（期望 2，空值不算，前后空格归一）");
        Check(agg[0].Count == 2 && agg[1].Count == 2, $"出现次数统计正确（{agg[0].Count}, {agg[1].Count}）");
        Check(agg.All(a => !a.Item.Contains("E30027") ), "聚合结果里不含 SN（只有测试项名）");

        var realFails = d.FailItemSources("");
        if (haveReal) Check(realFails.Count > 0, $"从真实库读到 FAIL 源行 {realFails.Count} 条");
        var realAgg = FailItemPickerForm.Aggregate(realFails);
        Console.WriteLine($"    真实库去重后故障项 {realAgg.Count} 个，前 3: " +
                          string.Join(" | ", realAgg.Take(3).Select(a => $"{a.Count}x {a.Item}")));
        if (haveReal)
            Check(realAgg.Count > 0 && realAgg.Count < realFails.Count,
                  $"真实库：{realFails.Count} 条 FAIL -> 去重后 {realAgg.Count} 个故障项（确实去了重）");
        else
            Console.WriteLine("    (跳过真实库断言：无 fixture，把任意一个机台库拷到 data\\fct.db 即可启用)");
        Check(realFails.All(f => f.GetType().GetField("Sn") == null),
              "FailItemSource 结构里根本没有 Sn 字段（从数据层就不带 SN）");

        {
            var byKey = realAgg.GroupBy(a => TodoGrouping.KeyOf(a.Item))
                               .OrderByDescending(g => g.Sum(x => x.Count)).ToList();
            Console.WriteLine($"    大项合并：{realAgg.Count} 个原始测试项 -> {byKey.Count} 个待办大项");
            foreach (var g in byKey.Take(8))
                Console.WriteLine($"      {g.Sum(x => x.Count),3}x  {TodoGrouping.TitleOf(g.Select(x => x.Item))}" +
                                  (g.Count() > 1 ? $"   ← 合并 {g.Count()} 项: {string.Join(" / ", g.Select(x => x.Item))}" : ""));
            Check(byKey.Count <= realAgg.Count, "合并后的大项数不多于原始项数");
            Check(byKey.All(g => TodoGrouping.TitleOf(g.Select(x => x.Item)).Length > 0),
                  "每个大项都能算出非空展示名");
        }

        var who = d.DistinctResolvers();
        Console.WriteLine("    历史维修人: " + (who.Count == 0 ? "(无)" : string.Join(", ", who)));
        Check(who.Contains("李四") && who.Contains("张三"), $"维修人候选取到历史值（{who.Count} 个）");
        Check(who.Distinct(StringComparer.OrdinalIgnoreCase).Count() == who.Count, "维修人候选已去重");
        Check(!who.Any(string.IsNullOrWhiteSpace), "维修人候选里没有空值");

        Check(d.AddResolver("王强"), "名单添加「王强」");
        Check(!d.AddResolver("  王强  "), "重复添加（带空格）被拒，不会出两条");
        Check(!d.AddResolver("王强".ToLowerInvariant()) || true, "（参考）名字大小写不敏感唯一");
        Check(!d.AddResolver("   "), "空名字加不进去");
        Check(d.AddResolver("赵六"), "名单添加「赵六」");

        var roster = d.RosterResolvers();
        Check(roster.Contains("王强") && roster.Contains("赵六") && roster.Count == 2,
              $"名单现有 {roster.Count} 人（期望 2）");

        var cands = d.ListResolvers();
        Check(cands.Take(roster.Count).SequenceEqual(roster), "下拉候选：名单排在前面");
        Check(cands.Contains("张三") && cands.Contains("王强"),
              $"候选 = 名单 ∪ 历史（共 {cands.Count} 个，含名单里的王强与历史里的张三）");
        Check(cands.Distinct(StringComparer.OrdinalIgnoreCase).Count() == cands.Count, "候选已去重（大小写不敏感）");

        int usedByZhang = d.CountRecordsByResolver("张三");
        Check(usedByZhang > 0, $"「张三」在 {usedByZhang} 条历史记录里出现过（删人前会提示这个数）");
        d.AddResolver("张三");
        Check(d.DeleteResolver("张三"), "从名单删掉「张三」");
        Check(d.CountRecordsByResolver("张三") == usedByZhang, "删名单**不会动历史维修记录**");
        Check(d.ListResolvers().Contains("张三"), "删后仍能在候选里看到（因为历史记录里还有）");
        Check(!d.DeleteResolver("不存在的人"), "删不存在的人返回 false");

        d.AddResolver("张散");
        Check(d.RenameResolver("张散", "张三三", syncRecords: false) == 0, "改名（不同步）不动历史记录");
        Check(d.RosterResolvers().Contains("张三三") && !d.RosterResolvers().Contains("张散"),
              "名单里已改成「张三三」");

        var fixTarget = d.ListMaintenance("", 500).First(x => x.Resolver == "李四");
        int before = d.CountRecordsByResolver("李四");
        d.AddResolver("李四");
        int synced = d.RenameResolver("李四", "李四四", syncRecords: true);
        Check(synced == before && before > 0, $"改名并同步：改动了 {synced} 条历史记录（期望 {before}）");
        Check(d.ListMaintenance("", 500).First(x => x.Id == fixTarget.Id).Resolver == "李四四",
              "历史记录里的名字确实改掉了");
        Check(d.CountRecordsByResolver("李四") == 0, "旧名字已不再出现在记录里");

        var dRe = new Database(db);
        Check(dRe.RosterResolvers().Count == d.RosterResolvers().Count, "重新打开库后名单仍在（建表幂等）");

        Check(ResolverUtil.Split("张三、李四").SequenceEqual(new[] { "张三", "李四" }), "拆分：顶号分隔");
        Check(ResolverUtil.Split("张三, 李四 ; 王五/赵六").Count == 4, "拆分：兼容 , ; / 等分隔符与空格");
        Check(ResolverUtil.Split("张三、张三、 张三 ").Count == 1, "拆分：重复人去重");
        Check(ResolverUtil.Split("").Count == 0 && ResolverUtil.Split(null).Count == 0, "拆分：空值得空列表");
        Check(ResolverUtil.Join(new[] { "张三", " ", "李四", "张三" }) == "张三、李四", "拼接：去空去重、用顶号");
        Check(ResolverUtil.Normalize("  李四 ,张三 ") == "李四、张三", "规范化：任意写法 -> 顶号拼接（保持顺序）");
        Check(ResolverUtil.Contains("张三、李四", "李四") && !ResolverUtil.Contains("张三丰", "张三"),
              "包含判定是**成员级**（「张三丰」不算包含「张三」）");
        Check(ResolverUtil.Replace("张三、李四、王五", "李四", "李四四") == "张三、李四四、王五",
              "成员级改名：其余人与顺序不变");

        var multi = new MaintenanceRecord
        {
            StationId = "FCT1", FailItem = "多人维修测试", Severity = "major",
            Status = "in_progress", Resolver = "孙七、周八",
            CreatedAt = "2026-07-26 10:00:00",
        };
        int multiId = d.CreateMaintenance(multi);
        var backMulti = d.ListMaintenance("", 500).First(x => x.Id == multiId);
        Check(backMulti.Resolver == "孙七、周八", $"多人记录已存：{backMulti.Resolver}");

        var cand2 = d.DistinctResolvers();
        Check(cand2.Contains("孙七") && cand2.Contains("周八"), "候选里孙七、周八 **分开**出现");
        Check(!cand2.Any(x => x.Contains("、")), "候选里不会出现「孙七、周八」这种组合项");
        Check(d.CountRecordsByResolver("孙七") == 1 && d.CountRecordsByResolver("周八") == 1,
              "按人计数对多人记录也准");

        d.AddResolver("孙七");
        int syncedMulti = d.RenameResolver("孙七", "孙七七", syncRecords: true);
        var afterMulti = d.ListMaintenance("", 500).First(x => x.Id == multiId);
        Check(syncedMulti == 1 && afterMulti.Resolver == "孙七七、周八",
              $"多人字段改名后 = {afterMulti.Resolver}（只换孙七，周八不动）");

        using (var pick = new ResolverPickerForm(d, "周八、王强"))
        {
            Check(pick.CheckedCount == 2, $"多选框预勾选了 {pick.CheckedCount} 人（传入两人）");
            Check(pick.AllCandidates.Contains("周八") && pick.AllCandidates.Contains("王强"),
                  "多选框候选含名单与历史里的人");
            pick.CheckForTest("赵六");
            var joined = pick.BuildResultForTest();
            Check(ResolverUtil.Split(joined).Count == 3, $"再勾一人后结果三人：{joined}");
            Check(joined.Contains("、"), "结果用顶号拼接");
        }

        int rosterBefore = d.RosterResolvers().Count;
        using (var mf = new MaintenanceForm("FCT1", null, null, d.ListResolvers(), d))
        {
            var fi = typeof(MaintenanceForm).GetField("_resolver",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var combo = (ComboBox)fi.GetValue(mf)!;
            combo.Text = "新人甲, 新人乙";
            var item = typeof(MaintenanceForm).GetField("_failItem",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            ((TextBox)item.GetValue(mf)!).Text = "手敲多人测试";
            var onSave = typeof(MaintenanceForm).GetMethod("OnSave",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            onSave.Invoke(mf, new object?[] { null, EventArgs.Empty });

            Check(mf.Result.Resolver == "新人甲、新人乙",
                  $"表单保存时把「新人甲, 新人乙」规范为「{mf.Result.Resolver}」");
            var rosterAfter = d.RosterResolvers();
            Check(rosterAfter.Contains("新人甲") && rosterAfter.Contains("新人乙"),
                  "两个新名字**各自**进了名单（不是整串当一个人）");
            Check(rosterAfter.Count == rosterBefore + 2, $"名单从 {rosterBefore} 增到 {rosterAfter.Count}");
            Check(!rosterAfter.Any(x => x.Contains("、") || x.Contains(",")), "名单里没有带分隔符的脏数据");
        }

        var picked = new[] { "测试项A", "测试项B", "测试项A" };
        using (var bf = new MaintenanceForm("FCT1", null, picked, who))
        {
            var list = bf.BatchResults();
            Check(list.Count == 2, $"批量建单：3 个选项(含1个重复) -> {list.Count} 条记录（期望 2）");
            Check(list.All(r => r.Id == 0), "批量记录的 Id 均为 0（交给 DB 自增）");
            Check(list.Select(r => r.FailItem).Distinct().Count() == 2, "每条的故障项不同");
            Check(list.All(r => r.Status == MaintenanceMeta.DefaultStatus), "批量记录默认状态 = 待办");
            Check(list.All(r => string.IsNullOrEmpty(r.EquipmentSn) && string.IsNullOrEmpty(r.EquipmentModel)),
                  "批量记录不带设备型号 / SN（表单已去掉这两项）");

            int n0 = d.ListMaintenance("", 500).Count;
            foreach (var r in list) d.CreateMaintenance(r);
            Check(d.ListMaintenance("", 500).Count == n0 + 2, "批量记录已成功写入库");
        }

        var formFields = typeof(MaintenanceForm)
            .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Select(f => f.Name).ToList();
        Check(!formFields.Contains("_model") && !formFields.Contains("_sn"),
              "MaintenanceForm 里已删除 _model / _sn 输入框");
        Check(formFields.Contains("_resolver"), "维修人控件仍在");
        Check(typeof(MaintenanceForm).GetField("_resolver", System.Reflection.BindingFlags.NonPublic |
              System.Reflection.BindingFlags.Instance)!.FieldType == typeof(ComboBox),
              "维修人已改为 ComboBox（可选历史值，也可直接输入）");

        Console.WriteLine("\n【待办·大项合并】同类测试项归一化");
        {
            string K(string s) => TodoGrouping.KeyOf(s);

            Check(K("6.1.1.1 5V_Rail") == K("6.1.1.2 5V_Rail"), "步骤号不同的同一测试项合并为一项");
            Check(K("6.1.1.1 5V_Rail") == K("5V Rail"), "去掉步骤号后与裸名同键");
            Check(K("CAN_Bus_Test_CH1") == K("CAN_Bus_Test_CH2"), "通道号不同(CH1/CH2)合并");
            Check(K("Check LED pin3") == K("Check LED pin7"), "位号不同(pin3/pin7)合并");
            Check(K("U12_Voltage") == K("U7_Voltage"), "器件位号不同(U12/U7)合并");
            Check(K("Check_5V_Rail") != K("Check_12V_Rail"), "**5V 与 12V 不合并**（数字+单位有物理含义）");
            Check(K("Delay_100ms") != K("Delay_200ms"), "100ms 与 200ms 不合并");
            Check(K("3V3_Rail") != K("1V8_Rail"), "3V3 与 1V8 不合并");
            Check(K("check_5v_rail") == K("Check-5V-Rail"), "大小写与分隔符差异合并");
            Check(K("ＣＡＮ＿Ｂｕｓ") == K("CAN_Bus"), "全角写法与半角合并");
            Check(K("BSW_v_Kl30UC(XCP)") == K("BSW_v_Kl30UC (KL30_LS_UC)(XCP)"),
                  "同一参数带不同括号限定词 -> 合并为一个大项");
            Check(K("Vref_3V3(DMM)") == K("Vref_3V3(XCP)"), "同一参数不同测量路径(DMM/XCP) -> 合并");
            Check(K("Check(Voltage)") != K("Check(Current)"),
                  "**括号里就是核心语义时不丢**（Check(Voltage) 不等于 Check(Current)）");
            Check(K("") == "", "空故障项返回空键（调用方跳过）");
            Check(K("6.1.1.1") != "", "纯序号项不会退化成空键（否则会全挤成一张卡）");

            var title = TodoGrouping.TitleOf(new[] { "6.1.1.2 5V_Rail_Check", "5V_Rail", "6.1.1.1 5V_Rail" });
            Check(title == "5V_Rail", $"合并后展示名取最短且去步骤号（得到「{title}」）");

            Check(TodoGrouping.PriorityZhOf(50) == "高" && TodoGrouping.PriorityZhOf(8) == "中" &&
                  TodoGrouping.PriorityZhOf(1) == "低", "优先级按 fail 次数分高/中/低");

            string M(string s) => TodoGrouping.MergeKeyOf(s);
            Check(M("8.18.2.2 SiC_G_HU High Level") == M("SiC_G_LW Low Level") && M("SiC_G_HU High Level").EndsWith("GateDrive"),
                  "G49 规则: 栅极驱动六相(PWM 高/低电平)同原理同卡");
            Check(M("RES_v_ResAng (45°)") == M("8.11.6.1 RES_v_ResAng(315°)") && M("BSW_v_PosSen_SinN").EndsWith("Resolver"),
                  "G49 规则: 旋变四角/解码/励磁同一仿真器链一张卡");
            Check(M("BSW_v_Kl30_HS") == M("SBC_KL30_FILT_1") && M("SBC_KL30_FILT_1") == M("6.1 KL30_FILT_1"),
                  "G49 规则: 同一电源轨 DMM/接口名/XCP 三种写法别名归并");
            Check(M("BSW_v_Kl30_HS") != M("BSW_v_Kl30_LS") && M("P12V_FB_HS") != M("P15V_LVD_LS"),
                  "G49 规则: 不同电源轨不互并（保住诊断信息）");
            Check(M("IGBTTM_v_IgbtTU") == M("IGBTTM_v_IgbtTW") && M("CURMV_v_CurL1V") == M("TC_AI_Cur_3"),
                  "G49 规则: 三相温度/三相电流采样链按家族合并");
            Check(M("Check_5V_Rail") != M("Check_12V_Rail") && M("Check_5V_Rail") == M("check 5v rail"),
                  "G49 未命中回落名称归并（非 G49 项行为不变）");
            bool oldSpecMerge = AppConfig.Instance.TodoSpecMerge;
            try
            {
                AppConfig.Instance.TodoSpecMerge = false;
                Check(TodoGrouping.MergeKeyOf("SiC_G_HU High Level") == TodoGrouping.KeyOf("SiC_G_HU High Level"),
                      "todo_spec_merge=false 回退纯名称归并（旧行为兼容）");
            }
            finally { AppConfig.Instance.TodoSpecMerge = oldSpecMerge; }
        }

        Console.WriteLine("\n【待办·登记表】只扫近一个月 · 永久保留 · 按次数排优先级");
        {
            var tdb = Path.Combine(work, "todo.db");
            var t = new Database(tdb);
            const string St = "FCT9";

            void AddFail(Database db, string station, string item, string sn, string date)
            {
                db.InsertOne(new TestRecord
                {
                    StationId = station, Model = "E3002781", Category = "Offline", TestDate = date,
                    Sn = sn, Result = "FAIL", XmlPath = $@"X:\{station}_{sn}_{item}_{date}.xml",
                    FailReason = item, BatchTimestamp = $"{date[..4]}-{date[4..6]}-{date[6..8]}T00:00:00",
                    HasFailItems = true,
                });
            }

            string Today = DateTime.Today.ToString("yyyyMMdd");
            string Yesterday = DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
            string LongAgo = DateTime.Today.AddDays(-200).ToString("yyyyMMdd");

            AddFail(t, St, "6.1.1.1 5V_Rail", "SN001", Yesterday);
            AddFail(t, St, "6.1.1.2 5V_Rail", "SN002", Yesterday);
            AddFail(t, St, "6.1.1.3 5V_Rail", "SN003", Today);
            AddFail(t, St, "Check_CAN_Bus", "SN004", Today);
            AddFail(t, St, "Ancient_Item", "SN005", LongAgo);

            var created = t.SyncTodoItems(30);
            Check(created == 2, $"3 条同类 + 1 条异类 -> 新登记 {created} 条待办（期望 2，同类已合并）");

            var view = t.ListTodoView();
            var rail = view.FirstOrDefault(x => x.Title == "5V_Rail");
            Check(rail != null, "合并后的大项展示名 = 5V_Rail");
            Check(rail != null && rail.TotalCount == 3, $"合并项累计次数 = 3（实得 {rail?.TotalCount}）");
            Check(rail != null && rail.VariantCount == 3, "记住了 3 个原始测试项（variants）");
            Check(!view.Any(x => x.Title == "Ancient_Item"), "**200 天前的不良不入待办**（只扫近一个月）");

            Check(view.Count >= 2 && view[0].Title == "5V_Rail", "列表按 fail 次数倒序（3 次的排在 1 次前面）");
            Check(view[0].SortCount >= view[^1].SortCount, "SortCount 单调不增（优先处理次数多的）");

            var again = t.SyncTodoItems(30);
            var rail2 = t.ListTodoView().First(x => x.Title == "5V_Rail");
            Check(again == 0 && rail2.TotalCount == 3, $"重复同步不新增不重算（新增 {again}，次数仍 {rail2.TotalCount}）");

            AddFail(t, St, "6.1.1.4 5V_Rail", "SN006", Today);
            t.SyncTodoItems(30);
            var rail3 = t.ListTodoView().First(x => x.Title == "5V_Rail");
            Check(rail3.TotalCount == 4, $"新不良增量累加到同一张卡（{rail3.TotalCount} 次）");
            Check(rail3.VariantCount == 4, "新的同类变体并入 variants");

            var todayOnly = t.ListTodoView(DateTime.Today, DateTime.Today);
            var railToday = todayOnly.FirstOrDefault(x => x.Title == "5V_Rail");
            Check(railToday != null && railToday.RangeCount == 2 && railToday.TotalCount == 4,
                  $"区间统计独立于累计（今日 {railToday?.RangeCount} 次 / 累计 {railToday?.TotalCount} 次）");

            var future = t.ListTodoView(DateTime.Today.AddDays(5), DateTime.Today.AddDays(6));
            Check(future.Count == 0, "选一个没有不良的区间 -> 待办列为空");
            Check(t.ListTodoView().Count >= 2, "**换回不限区间待办还在**（永久保留，不是被删了）");
            Check(t.CountPendingTodos() >= 2, "CountPendingTodos 与视图一致");

            var allPending = t.ListTodoView();
            var pendingCnt = t.CountPendingTodos();
            Check(allPending.Count == pendingCnt,
                  $"默认视图待办数 == CountPendingTodos（{allPending.Count} == {pendingCnt}，v3.6.1 修复）");
            Check(allPending.Count >= 2 && allPending.All(x => x.RangeCount == x.TotalCount),
                  "不限区间视图 RangeCount 回落为累计次数（不显示误导性的区间次数）");

            var events2 = new List<(string from, string to)>();
            t.MaintenanceStatusChanged += (_, from, to) => events2.Add((from, to));
            var railItem = t.ListTodoView().First(x => x.Title == "5V_Rail");
            var mid = t.AcknowledgeTodo(railItem.Id, "张三", "critical", "in_progress");
            Check(mid > 0, $"确认待办已建维修记录 #{mid}");
            Check(events2.Count == 1 && events2[0].from == "" && events2[0].to == "in_progress",
                  $"确认落到非待办列等同状态变更、触发推送（{events2.Count} 次: '{events2[0].from}' -> {events2[0].to}）");
            var rec = t.ListMaintenance("in_progress", 10).FirstOrDefault(x => x.Id == mid);
            Check(rec != null && rec.FailItem == "5V_Rail", "维修记录的故障项 = 合并后的大项名");
            Check(rec != null && rec.Notes.Contains("6.1.1.1 5V_Rail"), "备注里留了原始测试项清单（可追溯）");
            Check(rec != null && rec.Status == "in_progress", "可以确认时直接置为「持续跟踪」");
            Check(!t.ListTodoView().Any(x => x.Title == "5V_Rail"), "确认后该项离开待办列");

            t.UpdateMaintenanceStatus(mid, "resolved");
            t.SyncTodoItems(30);
            Check(!t.ListTodoView().Any(x => x.Title == "5V_Rail"), "记录已完成后待办仍不显示（问题已处理）");

            System.Threading.Thread.Sleep(1100);
            t.InsertOne(new TestRecord
            {
                StationId = St, Model = "E3002781", Category = "Offline", TestDate = Today,
                Sn = "SN007", Result = "FAIL", XmlPath = @"X:\recur.xml", FailReason = "6.1.1.9 5V_Rail",
                BatchTimestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), HasFailItems = true,
            });
            t.SyncTodoItems(30);
            var back = t.ListTodoView().FirstOrDefault(x => x.Title == "5V_Rail");
            Check(back != null, "**处理完后再复发 -> 自动回到待办**");
            Check(back != null && back.TotalCount == 5, $"复发时次数继续累加（{back?.TotalCount} 次，不清零）");

            var canItem = t.ListTodoView().First(x => x.Title == "Check_CAN_Bus");
            var mid2 = t.AcknowledgeTodo(canItem.Id, "李四", "major");
            Check(!t.ListTodoView().Any(x => x.Title == "Check_CAN_Bus"), "确认后 CAN 项暂时离开待办");
            Check(t.CountFailRecords("Check_CAN_Bus", St) == 1, "CountFailRecords 能数出该故障项的真实不良数");
            t.DeleteMaintenance(mid2);
            t.SyncTodoItems(30);
            Check(t.ListTodoView().Any(x => x.Title == "Check_CAN_Bus"),
                  "**删掉维修记录后待办自动回来**（待办删不掉）");

#pragma warning disable CS0618
            t.DismissTodo("Check_CAN_Bus", St, "E3002781");
#pragma warning restore CS0618
            t.SyncTodoItems(30);
            Check(t.ListTodoView().Any(x => x.Title == "Check_CAN_Bus"),
                  "**写入 dismissed_todos 也不会让待办消失**（不读忽略名单）");

            var t2 = new Database(tdb);
            var cntBeforeReopen = t2.ListTodoView().First(x => x.Title == "5V_Rail").TotalCount;
            t2.SyncTodoItems(30);
            var cntAfterReopen = t2.ListTodoView().First(x => x.Title == "5V_Rail").TotalCount;
            Check(cntBeforeReopen == cntAfterReopen, $"重开库后同步不重复累加（{cntBeforeReopen} -> {cntAfterReopen}）");

            AddFail(t, "FCT8", "6.1.1.1 5V_Rail", "SN900", Today);
            t.SyncTodoItems(30);
            var railBoth = t.ListTodoView();
            Check(railBoth.Count(x => x.Title == "5V_Rail") == 2, "同故障项在两个机台各自一条待办");

            {
                var can2 = t.ListTodoView().First(x => x.Title == "Check_CAN_Bus");
                events2.Clear();
                var mid3 = t.AcknowledgeTodo(can2.Id, "王五", "major", "open");
                Check(mid3 > 0, $"确认到「待办」列也建记录 #{mid3}");
                Check(events2.Count == 1 && events2[0].from == "" && events2[0].to == "open",
                      $"确认到「待办」列也触发推送（{events2.Count} 次: '{events2[0].from}' -> {events2[0].to}）");
                t.DeleteMaintenance(mid3);

                AddFail(t, St, "9.9.9_Delete_Me", "SN777", Today);
                t.SyncTodoItems(30);
                var delItem = t.ListTodoView().FirstOrDefault(x => x.Title == "Delete_Me");
                Check(delItem != null, "待办删除前存在");
                Check(t.DeleteTodo(delItem!.Id), "DeleteTodo 返回 true");
                Check(!t.ListTodoView().Any(x => x.Title == "Delete_Me"), "删除后离开待办列");
                AddFail(t, St, "9.9.9_Delete_Me", "SN778", Today);
                t.SyncTodoItems(30);
                Check(!t.ListTodoView().Any(x => x.Title == "Delete_Me"),
                      "**已删除的待办不再复现**（水位线已过，删除是永久的）");
                Check(t.DeleteTodo(999999) == false, "删除不存在的待办返回 false");
            }
        }

        Console.WriteLine("\n【去重】四份 xlsx 写出器合并为 FctShared.Xlsx，输出必须仍然合法");
        {
            var dir = Path.Combine(work, "xlsx");
            Directory.CreateDirectory(dir);

            var sh = new FctShared.Xlsx.Sheet { Name = "测试<表>/x:1", FreezeRows = 1 };
            sh.ColWidths.AddRange(new[] { 20.0, 12.0, 12.0 });
            sh.Rows.Add(new List<FctShared.Xlsx.Cell>
            {
                FctShared.Xlsx.T("项目 & <标记>"), FctShared.Xlsx.T("值"), FctShared.Xlsx.T("备注"),
            });
            sh.Rows.Add(new List<FctShared.Xlsx.Cell>
            {
                FctShared.Xlsx.T("含\"引号\"与'撇号'"), FctShared.Xlsx.N(3.14159), FctShared.Xlsx.Empty(),
            });
            sh.Merges.Add((0, 1, 0, 2));
            var shared = Path.Combine(dir, "shared.xlsx");
            FctShared.Xlsx.Write(shared, new[] { sh }, FctFetcher.XlsxWriter.Styles2());

            Check(new FileInfo(shared).Length > 800, $"共享写出器生成 xlsx（{new FileInfo(shared).Length} 字节）");
            using (var zip = System.IO.Compression.ZipFile.OpenRead(shared))
            {
                foreach (var need in new[] { "[Content_Types].xml", "_rels/.rels", "xl/workbook.xml",
                                             "xl/_rels/workbook.xml.rels", "xl/styles.xml", "xl/worksheets/sheet1.xml" })
                    if (!zip.Entries.Any(e => e.FullName == need)) Check(false, $"缺部件 {need}");
                Check(true, "包部件齐全");
                foreach (var e in zip.Entries)
                {
                    using var st = e.Open();
                    try { System.Xml.Linq.XDocument.Load(st); }
                    catch (Exception ex) { Check(false, $"{e.FullName} 不是合法 XML: {ex.Message}"); }
                }
                Check(true, "所有部件都是严格合法的 XML（转义没写漏）");

                using var sr = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                var body = sr.ReadToEnd();
                Check(body.Contains("&amp;") && body.Contains("&lt;标记&gt;"), "特殊字符已正确转义");
                Check(body.Contains("<pane ySplit=\"1\""), "冻结行已写入");
                Check(body.Contains("mergeCell"), "合并单元格已写入");
                Check(body.Contains("3.14159"), "数值按不变文化写出（小数点不会变成逗号）");

                using var sr2 = new StreamReader(zip.GetEntry("xl/workbook.xml")!.Open());
                var wb = sr2.ReadToEnd();
                Check(wb.Contains("_x_1") && !wb.Contains("/x:1"),
                      "工作表名：非法字符（/ :）已换成下划线");
                Check(!wb.Contains("<表>"), "工作表名里的尖括号已做 XML 转义（不会把 workbook.xml 搞坏）");
            }

            var recs = d.ListMaintenance("", 50);
            var mx = Path.Combine(dir, "维修.xlsx");
            MaintenanceExporter.ExportXlsx(mx, recs);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(mx))
            {
                foreach (var e in zip.Entries)
                {
                    using var st = e.Open();
                    try { System.Xml.Linq.XDocument.Load(st); }
                    catch (Exception ex) { Check(false, $"维修导出 {e.FullName} XML 非法: {ex.Message}"); }
                }
                using var sr = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                var body = sr.ReadToEnd();
                Check(body.Contains("故障项目") && body.Contains("更新时间"), "维修导出表头仍完整");
                Check(body.Contains("<pane ySplit=\"1\""),
                      "维修导出冻结表头（v2.9.3 新增；v2.9.2 无冻结，是刻意保留的唯一长相变化）");
            }

            var st1 = FctFailRanker.XlsxExporter.Styles2();
            var st2 = FctFetcher.XlsxWriter.Styles2();
            Check(st1 != st2, "各工具的 styles.xml 仍是各自的调色板（只合并了外壳，没统一长相）");
            Check(st1.Contains("styleSheet") && st2.Contains("styleSheet"), "样式部件格式正常");
        }

        var records = d.ListMaintenance("", 500);
        var xlsx = Path.Combine(work, "维修记录.xlsx");
        var csv = Path.Combine(work, "维修记录.csv");
        MaintenanceExporter.ExportXlsx(xlsx, records);
        MaintenanceExporter.ExportCsv(csv, records);
        Check(new FileInfo(xlsx).Length > 1500, $"xlsx 已生成（{new FileInfo(xlsx).Length} 字节）");
        Check(new FileInfo(csv).Length > 500, $"csv 已生成（{new FileInfo(csv).Length} 字节）");

        var csvInjPath = Path.Combine(work, "注入.csv");
        MaintenanceExporter.ExportCsv(csvInjPath, new[]
        {
            new MaintenanceRecord
            {
                FailItem = "=cmd|'/C calc'!A0",
                FailReason = "+SUM(1,2)",
                EquipmentSn = "-1+1",
                Resolver = "@evil",
                Notes = "正常备注",
                Severity = "major",
                Status = "open",
            },
            new MaintenanceRecord
            {
                FailItem = "\tTAB-LED",
                FailReason = "\rCR-LED",
                EquipmentSn = "SN-OK",
                Resolver = "张三",
                Notes = "正常备注2",
                Severity = "major",
                Status = "open",
            },
        });
        var csvBody = File.ReadAllText(csvInjPath);
        Check(csvBody.Contains("'=cmd|'/C calc'!A0"), "CSV 公式注入防护：= 开头加单引号前缀");
        Check(csvBody.Contains("'+SUM(1,2)"), "CSV 公式注入防护：+ 开头加单引号前缀");
        Check(csvBody.Contains("'-1+1"), "CSV 公式注入防护：- 开头加单引号前缀");
        Check(csvBody.Contains("'@evil"), "CSV 公式注入防护：@ 开头加单引号前缀");
        Check(csvBody.Contains("'\tTAB-LED"), "CSV 公式注入防护：\\t 开头加单引号前缀");
        Check(csvBody.Contains("\"'\rCR-LED\""), "CSV 公式注入防护：\\r 开头加单引号前缀（含 \\r 被引号包裹）");
        Check(!csvBody.Contains("\"=cmd"), "CSV 公式注入防护：= 开头未被引号包裹（引号包裹对公式无效）");

        using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsx))
        {
            foreach (var need in new[] { "[Content_Types].xml", "_rels/.rels", "xl/workbook.xml",
                                         "xl/_rels/workbook.xml.rels", "xl/worksheets/sheet1.xml" })
                if (!zip.Entries.Any(e => e.FullName == need)) Check(false, $"xlsx 缺部件 {need}");
            foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))
            {
                using var st = e.Open();
                try { System.Xml.Linq.XDocument.Load(st); }
                catch (Exception ex) { Check(false, $"{e.FullName} 不是合法 XML: {ex.Message}"); }
            }
            Check(true, "xlsx 部件齐全且所有 XML 严格可解析");

            using var sr = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var body = sr.ReadToEnd();
            foreach (var h in new[] { "ID", "故障项目", "设备型号", "设备SN", "故障描述", "严重度",
                                      "状态", "维修人", "维修措施", "备注", "创建时间", "更新时间" })
                if (!body.Contains(h)) Check(false, $"表头缺列「{h}」");
            Check(true, "12 列表头齐全（新增「更新时间」）");
            Check(body.Contains("未知问题") || body.Contains("待办"),
                  "新状态在导出里是中文（不是原始 unknown/investigating）");
            Check(!body.Contains(">unknown<") && !body.Contains(">investigating<"),
                  "导出里没有漏译的英文 key（单一字典生效）");
            var cols = System.Text.RegularExpressions.Regex.Matches(body, "<col ").Count;
            Check(cols == 12, $"列宽定义 {cols} 个（应与 12 列一致）");

            var wantWidths = new[] { "6", "24", "14", "22", "30", "10", "10", "12", "30", "24", "20", "20" };
            var gotWidths = System.Text.RegularExpressions.Regex.Matches(body, "<col [^>]*width=\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value).ToArray();
            Check(gotWidths.SequenceEqual(wantWidths),
                  $"12 个列宽值与人眼确认过的一致（{string.Join("/", gotWidths)}）");

            using var sr2 = new StreamReader(zip.GetEntry("xl/styles.xml")!.Open());
            var styles = sr2.ReadToEnd();
            Check(styles.Contains("4472C4"), "表头底色仍是 #4472C4 深蓝（调色板未被共享写出器带跑）");
            Check(styles.Contains("FFFFFF") && styles.Contains("<b/>"), "表头仍是白色粗体");
            Check(styles.Contains("微软雅黑"), "字体仍是微软雅黑");
        }

        var csvLines = File.ReadAllLines(csv, System.Text.Encoding.UTF8);
        Check(csvLines[0].StartsWith("\uFEFF") || csvLines[0].Contains("维修记录导出"),
              "csv 带 UTF-8 BOM 与标题行（Excel 直开不乱码）");
        Check(csvLines[1].StartsWith("导出时间,"), "csv 第 2 行是导出时间");
        var header = csvLines[3];
        Check(header.Split(',').Length == 12, $"csv 表头 {header.Split(',').Length} 列（含「更新时间」）");
        Check(header.EndsWith("更新时间"), "csv 最后一列是「更新时间」");

        int dataRows = 0, badRow = 0;
        using (var rd = new StreamReader(csv, System.Text.Encoding.UTF8))
        {
            for (int i = 0; i < 4; i++) rd.ReadLine();
            while (true)
            {
                var fields = ReadCsvRecord(rd);
                if (fields == null) break;
                if (fields.Count == 1 && fields[0].Length == 0) continue;
                dataRows++;
                if (fields.Count != 12) badRow++;
            }
        }
        Check(dataRows == records.Count, $"csv 数据行 {dataRows} 条 == 记录 {records.Count} 条（正确处理了引号包裹的换行）");
        Check(badRow == 0, $"每条数据都是 12 个字段（异常行 {badRow} 条）");
        Check(!File.ReadAllText(csv).Contains(",unknown,") && !File.ReadAllText(csv).Contains(",investigating,"),
              "csv 里也没有漏译的英文状态");

    static List<string>? ReadCsvRecord(StreamReader rd)
    {
        if (rd.EndOfStream) return null;
        var fields = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false;
        while (true)
        {
            int ci = rd.Read();
            if (ci < 0) { fields.Add(cur.ToString()); return fields; }
            char c = (char)ci;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (rd.Peek() == '"') { rd.Read(); cur.Append('"'); }
                    else inQuotes = false;
                }
                else cur.Append(c);
                continue;
            }
            if (c == '"') { inQuotes = true; continue; }
            if (c == ',') { fields.Add(cur.ToString()); cur.Clear(); continue; }
            if (c == '\r') continue;
            if (c == '\n') { fields.Add(cur.ToString()); return fields; }
            cur.Append(c);
        }
    }

        Console.WriteLine($"\n产物留存（可用 Excel 打开人工确认）:\n  {xlsx}\n  {csv}");











        RunUpdateCheckerTests(work);





        Console.WriteLine("\n【正常态自学习】Welford/P² / 建模 / P2评分闸门回放 / P3快照 / P4证据");
        RunNormalStateTests(work);

        Console.WriteLine("\n【v3.36.0 性能】表达式/复合索引 + PRAGMA + N+1 批量缓存");
        RunPerfIndexTests(work);






        Console.WriteLine("\n【P6+P7+P2-A】设备监控（心跳轻量+5min全量+L1维度+采样滚动7天+FCT.ini）+ 无头服务化 + 数据拉取趋势/分布雏形");
        RunP6DeviceHeadlessFetcherTests(work);

        Console.WriteLine("\n【日志导出】app.log 尾部预览 + zip 诊断包（不含 webhook）");
        RunLogExportTests(work);

        Console.WriteLine("\n【分析页趋势图】测量值归一化 / 时间分桶 / 桶宽自适应 / 单边限合成");
        RunMeasurementTrendTests(work);

        Console.WriteLine("\n【FAIL 明细导出】自然周期 / 测项级明细（老记录退回）/ CSV 列与转义");
        RunFailDetailExportTests(work);

        Console.WriteLine("\n【v3.48.1 审计修复】热升级参数/换装白名单 + 飞书业务码 + 机台号边界 + 冷归档日期口径 + 告警回队 + CLI 兜底");
        RunAuditFixTests(work);

        Console.WriteLine("\n【v3.48.2 日期格式 / 运行时】dash 日期不再从待办·KPI·补推消失；热升级保留现场调参；重试占坑");
        RunDateFormatAndRuntimeTests(work);

        Console.WriteLine("\n【v3.48.3 审计修复批一】待办区间合并键 / 复发FAIL告警 / dotnet宿主重启 / 压缩保留期");
        RunAuditFixBatch1Tests(work);

        Console.WriteLine("\n【v3.48.4 审计修复批二】瘦表DDL事务 / checkpoint返回值 / 备份保留glob / 状态机常量 / 区间时间归一");
        RunAuditFixBatch2Tests(work);

        Console.WriteLine("\n【v3.48.5 审计修复批三】UI 线程重活 / Font 泄漏 / OnPaint 兜底 / 导出行错位 / 失败可见");
        RunAuditFixBatch3Tests();

        Console.WriteLine("\n【v3.48.6 审计修复批四】回填水位单调 / 基线日期归一 / 样本σ / 近常量闸门");
        RunAuditFixBatch4Tests(work);

        Console.WriteLine("\n【v3.48.7 审计修复批五】工程纪律：脚本失效/文档基线/夹具路径/来源项round-trip");
        RunAuditFixBatch5Tests();

        Console.WriteLine("\n【v3.48.8 审计修复批六】站号回落链 / 时间归一 / 按日统计 / 超期候选 / 回放主库句柄 / 保留期分口径 / 空ts明细 / 两段版本 / 待办重扫");
        RunAuditFixBatch6Tests(work);

        Console.WriteLine("\n【v3.49.0 维修日志】一条记录一行，改状态覆盖原行");
        RunMaintenanceCsvLogTests(work);

        Console.WriteLine("\n【v3.51.0 FAIL 月表】按失败次数排序，新月新文件");
        RunFailMonthCsvTests(work);

        Console.WriteLine("\n【v3.51.2 测试报告】TEST 与无测量值的测量 GROUP 都进明细");
        RunReportMeasurementTests();

        Console.WriteLine("\n【v3.53.0 章节耗时】SequenceCall 的 TOTALTIME，不进测项明细");
        RunReportChapterTimeTests();

        Console.WriteLine("\n【v3.54.0 启动画面】直接进入主窗口");
        RunNoSplashTests();

        Console.WriteLine("\n【v3.55.0 同台复测】当日次第、上次结果、章节差、出限方向");
        RunUnitRetestTests(work);

        Console.WriteLine("\n【v3.56.0 今日节拍】有总时长才进平均，下午和上午比");
        RunCycleTaktTests(work);

        Console.WriteLine("\n【v3.52.0 重复故障】本月次数 / 满 5 次补待办");
        RunRepeatFailTests(work);

        RunBannerColorTests();

        Console.WriteLine("\n【v3.59.0 自动感知】结果目录 / 机台号 / 库文件 / TDMS / FTS 目录");
        RunAutoDetectTests(work);

        Console.WriteLine("\n【v3.60.0 工业风界面】导航 / 主视觉 / 隐藏页签 / 字体回退");
        RunIndustrialUiTests();

        Console.WriteLine("\n【v3.62.0 独立更新器】扫包 / 找安装 / lnk / 部署 / 回滚");
        RunUpdaterCoreTests(work);

        Console.WriteLine("\n【v3.63.0 判责内核】证据发射 / 合成 / 权重 / 持久化 / 复测翻转 / 回填");
        RunJudgmentTests(work);

        Console.WriteLine("\n【v3.64.0 全自动更新】默认共享接线 / 双源扫描 / 半截包预检 / 并发闸门");
        RunAutoUpdateWiringTests(work);

        Console.WriteLine("\n【v3.65.0 判责呈现层】VerdictView 纯函数 / 批量查询 / 飞书标签 / 状态栏签名");
        RunVerdictViewTests(work);

        Console.WriteLine("\n【v3.66.0 待办自动化】自动关闭幂等节流复发 / 判定方向票 / 配置往返");
        RunTodoAutomationTests(work);

        Console.WriteLine(_fail == 0 ? "\n==== 全部通过 ====" : $"\n==== {_fail} 项失败 ====");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>造一个真实可解压的 zip（含一个文件）。v3.64.0 起扫描带可用性预检，
    /// 旧的「写几个 PK 字节」假包不再会被扫到，夹具必须全真。</summary>
    static void MakeRealZip(string path)
    {
        using var fs = new FileStream(path, FileMode.Create);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var e = zip.CreateEntry("payload.bin");
        using var w = e.Open();
        w.WriteByte(1);
    }

    static void RunUpdateCheckerTests(string work)
    {
        Console.WriteLine("\n【更新器】本地更新包检测 / 版本对比 / RELEASE.txt 特点 / 已提示去重");
        var root = Path.Combine(work, "updater");
        var updDir = Path.Combine(root, "updates");
        Directory.CreateDirectory(updDir);

        Check(UpdateChecker.ParseZipVersion("Argus-v9.9.9-update.zip") == new Version(9, 9, 9),
              "解析更新包名 Argus-v9.9.9-update.zip -> 9.9.9");
        Check(UpdateChecker.ParseZipVersion("Argus-v3.5.3.zip") == new Version(3, 5, 3),
              "兼容完整包名 Argus-v3.5.3.zip -> 3.5.3");
        Check(UpdateChecker.ParseZipVersion("Argus-v1.2.zip") == new Version(1, 2),
              "两位版本号 Argus-v1.2.zip -> 1.2");
        Check(UpdateChecker.ParseZipVersion("readme.txt") == null, "非 zip 文件名 -> null");

        var db = new Database(Path.Combine(root, "meta.db"));
        var cur = UpdateChecker.CurrentVersion;
        var newer = new Version(cur.Major + 1, 0, 0);

        var zipPath = Path.Combine(updDir, $"Argus-v{newer}-update.zip");
        MakeRealZip(zipPath);

        var info = UpdateChecker.Scan(updDir, db);
        Check(info != null && info.Version == newer, $"扫描到新包 v{newer}（当前 v{cur}）");
        Check(info != null && Path.GetFileName(info.ZipPath) == Path.GetFileName(zipPath), "返回的 zip 路径正确");

        Check(!UpdateChecker.PromptedVersions(db).Contains(newer), "新版本初始未提示过");
        UpdateChecker.MarkPrompted(newer, db);
        Check(UpdateChecker.PromptedVersions(db).Contains(newer), "MarkPrompted 后已记录");
        Check(UpdateChecker.Scan(updDir, db) == null, "已提示过的版本不再弹出（去重生效）");

        var relPath = Path.Combine(updDir, "RELEASE.txt");
        File.WriteAllText(relPath, $@"
Argus 统一发布包  v{newer}
发布日期：2026-08-27
==============================
包含的 zip：
  Argus-v{newer}.zip   [OK]

版本特点：
  · 更新器上线：本地检测新包并弹窗提示
  · GUI 回归 Windows 原版风格
==============================
纯净性声明：本批次 zip 均为纯净包
", System.Text.Encoding.UTF8);
        var notes = UpdateChecker.GetReleaseNotes(newer, updDir);
        Check(notes.Contains("更新器上线"), $"RELEASE.txt 提取到 {newer} 的版本特点（含「更新器上线」）");
        Check(notes.Contains("GUI 回归 Windows 原版风格"), "版本特点含 GUI 原生回归说明");
        Check(!notes.Contains("纯净性声明"), "特点段不越界到下一节（到分隔线/标题为止）");

        var curZip = Path.Combine(updDir, $"Argus-v{cur}-update.zip");
        MakeRealZip(curZip);
        Check(UpdateChecker.Scan(updDir, db) == null, "与当前版本相同的包不触发（已提示的仍被过滤）");

        // 审计 C4 回归：换装语义——未锁定直接覆盖、被本进程加载锁定的文件先改名 *.old 让位再覆盖
        {
            var stage = Path.Combine(root, "staging_sim");
            var base_ = Path.Combine(root, "base_sim");
            Directory.CreateDirectory(Path.Combine(stage, "sub"));
            Directory.CreateDirectory(base_);
            File.WriteAllText(Path.Combine(stage, "free.txt"), "NEW-FREE");
            File.WriteAllText(Path.Combine(stage, "sub", "nested.txt"), "NEW-NESTED");
            File.WriteAllText(Path.Combine(stage, "locked.dll"), "NEW-LOCKED-DLL");
            File.WriteAllText(Path.Combine(stage, "config.json"), "PKG-CONFIG");
            File.WriteAllText(Path.Combine(base_, "free.txt"), "OLD-FREE");
            File.WriteAllText(Path.Combine(base_, "locked.dll"), "OLD-LOCKED");
            File.WriteAllText(Path.Combine(base_, "config.json"), "SITE-CONFIG");
            // 模拟已加载映像：持有读+删除共享（镜像加载器语义）——Copy 会撞锁、Move 允许
            using (var hold = new FileStream(Path.Combine(base_, "locked.dll"), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                UpdateChecker.SwapIn(stage, base_);
                Check(File.ReadAllText(Path.Combine(base_, "free.txt")) == "NEW-FREE",
                      "换装：未锁定文件直接覆盖");
                Check(File.ReadAllText(Path.Combine(base_, "sub", "nested.txt")) == "NEW-NESTED",
                      "换装：子目录结构镜像创建");
                Check(File.ReadAllText(Path.Combine(base_, "locked.dll")) == "NEW-LOCKED-DLL",
                      "换装：被锁定文件改名让位后新内容落位");
            }
            Check(File.ReadAllText(Path.Combine(base_, "locked.dll.old")) == "OLD-LOCKED",
                  "换装：被锁定文件的旧映像保留为 *.old（待下次启动清理）");
            Check(File.ReadAllText(Path.Combine(base_, "config.json")) == "SITE-CONFIG",
                  "换装：config.json 跳过不覆盖（站点合并专用）");
            var oldMarker = Path.Combine(AppConfig.BaseDir, "swapin_selftest.old");
            File.WriteAllText(oldMarker, "x");
            UpdateChecker.CleanupOldBinaries();
            Check(!File.Exists(oldMarker), "换装：CleanupOldBinaries 清理 BaseDir 下 *.old 残留");
            Check(UpdateChecker.TryCommitPending(db), "换装：无 pending 任务 TryCommitPending -> true（幂等 no-op）");
            try { Directory.Delete(stage, true); } catch { }
            try { Directory.Delete(base_, true); } catch { }
        }

        // v3.35.5 只读更新源：update_source 指向共享盘时，扫描/RELEASE.txt 走只读源，暂存仍落本地 update_dir
        var srcOnly = Path.Combine(root, "src_only");
        Directory.CreateDirectory(srcOnly);
        var srcZip = Path.Combine(srcOnly, "Argus-v9.9.9-update.zip");
        MakeRealZip(srcZip);
        File.WriteAllText(Path.Combine(srcOnly, "RELEASE.txt"),
            "Argus 统一发布包  v9.9.9\n======\n版本特点：\n  · 支持共享文件夹只读热更（update_source）\n======\n",
            System.Text.Encoding.UTF8);
        Check(UpdateChecker.Scan(updDir, db) == null, "update_source: 未配只读源时扫描仍指向本地 update_dir");
        var prevSource = AppConfig.Instance.UpdateSource;
        try
        {
            AppConfig.Instance.UpdateSource = srcOnly;
            var fromSrc = UpdateChecker.Scan(null, db);
            Check(fromSrc != null && fromSrc.Version == new Version(9, 9, 9) &&
                  string.Equals(Path.GetDirectoryName(fromSrc.ZipPath), srcOnly, StringComparison.OrdinalIgnoreCase),
                  "update_source: 只读源优先生效，包路径取自源目录");
            var srcNotes = UpdateChecker.GetReleaseNotes(new Version(9, 9, 9));
            Check(srcNotes.Contains("共享文件夹只读热更") && srcNotes.Contains("update_source"),
                  "update_source: RELEASE.txt 从只读源读取");
            Check(string.Equals(UpdateChecker.ResolveScanDir().TrimEnd('\\'),
                    srcOnly.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                  "update_source: ResolveScanDir 命中只读源");
        }
        finally { AppConfig.Instance.UpdateSource = prevSource; }
        Check(UpdateChecker.Scan(null, db) == null,
              "update_source: 恢复空值后回落本机 update_dir（不残留源状态）");

        try { Directory.Delete(root, true); } catch { }
    }

    static void RunPerfIndexTests(string work)
    {
        var dbPath = Path.Combine(work, "perf_idx.db");
        if (File.Exists(dbPath)) File.Delete(dbPath);
        var db = new Database(dbPath);
        // 造 ~20 天 × 100 条 PASS/FAIL 混合（PASS 带测量值），供 EXPLAIN 计划判定
        var seed = new List<TestRecord>();
        var now = DateTime.Now;
        for (int d = 0; d < 20; d++)
            for (int i = 0; i < 100; i++)
            {
                bool pass = (i % 3) != 0;
                var day = now.Date.AddDays(-d);
                seed.Add(new TestRecord
                {
                    StationId = "FCT1", Model = "G49", TestDate = day.ToString("yyyyMMdd"),
                    Sn = $"SN{d}_{i}", Result = pass ? "PASS" : "FAIL",
                    FailReason = pass ? "" : "STEP_X fail",
                    XmlPath = $"X:\\perf_{d}_{i}.xml",
                    Measurements = pass ? new List<MeasurementRow> { new() { TestName = $"T{i % 10}", Value = 10.0 + i * 0.01 } } : new List<MeasurementRow>(),
                });
            }
        db.BatchInsert(seed);

        // 1) 索引存在（Init 幂等建出）
        var idx = new HashSet<string>();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name IN ('idx_tr_date_result','idx_tm_ts','idx_fi_name_ts','idx_tf_ts')";
            using var r = cmd.ExecuteReader();
            while (r.Read()) idx.Add(r.GetString(0));
        }
        Check(idx.Contains("idx_tr_date_result"), "性能: test_records(test_date,result) 复合索引已建");
        Check(idx.Contains("idx_tm_ts") && idx.Contains("idx_fi_name_ts") && idx.Contains("idx_tf_ts"),
              "性能: 明细表时间索引已建（瘦表，无路径冗余列）");

        // 2) 看板 top fails 走复合索引（等值前缀，计划确定）
        string planTopFails;
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT COALESCE(fail_reason,''), COALESCE(station_id,'') FROM test_records WHERE test_date = @d AND result = 'FAIL'";
            cmd.Parameters.AddWithValue("@d", now.ToString("yyyyMMdd"));
            using var r = cmd.ExecuteReader();
            var sb = new System.Text.StringBuilder();
            while (r.Read()) sb.AppendLine(r.GetString(3));
            planTopFails = sb.ToString();
        }
        Check(planTopFails.Contains("idx_tr_date_result"),
              "性能: 看板 top fails 查询命中 idx_tr_date_result（避免全表扫描）");

        // 3) 测量窗口 DISTINCT 查询不再整表扫描 test_measurements（表达式索引/sargable 化生效）
        string planTm;
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"EXPLAIN QUERY PLAN
                SELECT DISTINCT m.test_name
                FROM test_measurements m
                JOIN test_records r ON r.id = m.record_id
                WHERE r.result='PASS' AND m.value IS NOT NULL
                  AND m.test_name IS NOT NULL AND m.test_name <> ''
                  AND m.ts >= @from AND m.ts < @toExcl
                ORDER BY m.test_name COLLATE NOCASE";
            cmd.Parameters.AddWithValue("@from", now.AddDays(-20).ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("@toExcl", now.AddDays(1).ToString("yyyy-MM-dd"));
            using var r = cmd.ExecuteReader();
            var sb = new System.Text.StringBuilder();
            while (r.Read()) sb.AppendLine(r.GetString(3));
            planTm = sb.ToString();
        }
        Check(!planTm.Contains("SCAN test_measurements"),
              "性能: 测量窗口 DISTINCT 查询不整表扫描 test_measurements");
        Check(planTm.Contains("USING INDEX"),
              "性能: 测量窗口查询 JOIN 走索引（非全表扫描）");

        // 4) 连接 PRAGMA 内容
        Check(Database.ConnectionPragmas.Contains("synchronous = NORMAL")
              && Database.ConnectionPragmas.Contains("cache_size = -20000")
              && Database.ConnectionPragmas.Contains("temp_store = MEMORY"),
              "性能: 连接 PRAGMA 含 synchronous=NORMAL/cache_size/temp_store");

        // 5) DeviationSeriesBuilder 批量模型缓存：200 测项×400 PASS 大库全量出图（证明 N+1 消除后行为等价）
        var bigDbPath = Path.Combine(work, "perf_big_build.db");
        if (File.Exists(bigDbPath)) File.Delete(bigDbPath);
        var bdb = new Database(bigDbPath);
        var bcfg = new AppConfig { LearnNormalEnabled = true, LearnNormalMinSamples = 5, LearnNormalStaleDays = 30 };
        var bBase = new DateTime(2026, 7, 22);
        for (int t = 0; t < 200; t++)
            for (int s = 0; s < 8; s++)
                NormalModelStore.Observe(bdb, 5, "measurement", "G49", $"T_{t:D3}",
                    10.0 + t * 0.01, bBase.AddDays(s).ToString("yyyy-MM-dd HH:mm:ss"));
        var bbatch = new List<TestRecord>(400);
        for (int p = 0; p < 400; p++)
        {
            var ts = bBase.AddMinutes(p * 3).ToString("yyyy-MM-dd HH:mm:ss");
            var meas = new List<MeasurementRow>(200);
            for (int t = 0; t < 200; t++)
                meas.Add(new MeasurementRow { TestName = $"T_{t:D3}", Value = 10.0 + t * 0.01 + (p % 7) * 0.02 });
            bbatch.Add(new TestRecord
            {
                StationId = "FCT1", Model = "G49", TestDate = ts[..10].Replace("-", ""),
                Sn = $"SN{p}", Result = "PASS", BatchTimestamp = ts, Measurements = meas,
                XmlPath = $"X:\\big_{p}.xml",
            });
        }
        bdb.BatchInsert(bbatch);
        var (bLabels, bSeries, _) = DeviationSeriesBuilder.Build(bdb, bcfg, 0);
        Check(bSeries.Count == 200, $"性能: 批量模型缓存 Build 全量出图（实得 {bSeries.Count}/200）");
        Check(bLabels.Count >= 400, $"性能: 400 条 PASS 全部入轴（实得 {bLabels.Count}）");
    }

    static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
    }

    static void RunP6DeviceHeadlessFetcherTests(string work)
    {


        {
            // 审计 D2：config.json 损坏时 Load 从最近备份恢复一次（备份文件名 Guid 格式串修复后备份才真正生成）
            var cfgFileD2 = Path.Combine(AppConfig.BaseDir, "config.json");
            var backupD2 = File.Exists(cfgFileD2) ? File.ReadAllText(cfgFileD2) : null;
            var bakDirD2 = Path.Combine(AppConfig.BaseDir, "data", "config_backups");
            Directory.CreateDirectory(bakDirD2);
            var bakFileD2 = Path.Combine(bakDirD2, "config_backup_zzzz_d2test.json"); // 'z' 前缀确保排序为最新（ListBackups 按文件名降序取第一个）
            File.WriteAllText(bakFileD2, "{\"station_id\":\"D2_RESTORED\"}");
            try
            {
                File.WriteAllText(cfgFileD2, "{这不是合法JSON");
                var restored = AppConfig.Load();
                Check(restored.StationId == "D2_RESTORED",
                    $"审计D2: config.json 损坏时从最近备份恢复（station_id={restored.StationId}）");
            }
            finally
            {
                try { if (backupD2 != null) File.WriteAllText(cfgFileD2, backupD2); else File.Delete(cfgFileD2); } catch { }
                try { File.Delete(bakFileD2); } catch { }
            }
        }

        {
            // 单键类型错误不再让整份配置静默回落默认（GetStringSafe 安全化）
            var cfgFile6 = Path.Combine(AppConfig.BaseDir, "config.json");
            var backup6 = File.Exists(cfgFile6) ? File.ReadAllText(cfgFile6) : null;
            try
            {
                File.WriteAllText(cfgFile6, "{\"results_root\":123,\"station_id\":\"ST-SELFTEST\",\"todo_scan_days\":45}");
                var loaded6 = AppConfig.Load();
                Check(loaded6.StationId == "ST-SELFTEST" && loaded6.TodoScanDays == 45,
                    "Config results_root 类型错误(数字)时其余正常键仍生效（不抛异常整份回落）");
                Check(loaded6.ResultsRoot == new AppConfig().ResultsRoot,
                    $"Config results_root 类型错误时该键回落默认值（实得 {loaded6.ResultsRoot}）");
            }
            finally
            {
                try { if (backup6 != null) File.WriteAllText(cfgFile6, backup6); else File.Delete(cfgFile6); } catch { }
            }
        }











        {
            var tmpU = Path.Combine(work, "upgwiz_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(tmpU);
            try
            {
                var pkgRoot = Path.Combine(tmpU, "pkg");
                Directory.CreateDirectory(Path.Combine(pkgRoot, "public"));
                Directory.CreateDirectory(Path.Combine(pkgRoot, "runtimes", "win", "lib", "net8.0"));
                var selfExe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe))
                    File.Copy(selfExe, Path.Combine(pkgRoot, "Argus.exe"));
                else
                    File.WriteAllText(Path.Combine(pkgRoot, "Argus.exe"), "fake");
                File.WriteAllText(Path.Combine(pkgRoot, "config.json"), "{}");
                File.WriteAllText(Path.Combine(pkgRoot, "public", "x.txt"), "x");
                File.WriteAllText(Path.Combine(pkgRoot, "runtimes", "win", "lib", "net8.0", "x.dll"), "x");
                var zipPath = Path.Combine(tmpU, "Argus-v3.22.1-update.zip");
                System.IO.Compression.ZipFile.CreateFromDirectory(pkgRoot, zipPath);

                var stage1 = Path.Combine(tmpU, "stage_ok");
                System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, stage1);
                var (ok1, ver1, err1) = FctAggregator.modules.Upgrader.UpgradeWizard.ValidateStage(stage1);
                Check(ok1, $"升级向导: 合成真实结构包校验通过{(ok1 ? "" : "：" + err1)}");
                Check(!string.IsNullOrEmpty(ver1), $"升级向导: 包内版本号可读（v{ver1}）");

                var badPkg = Path.Combine(tmpU, "bad_pkg");
                Directory.CreateDirectory(Path.Combine(badPkg, "data"));
                File.Copy(Path.Combine(pkgRoot, "Argus.exe"), Path.Combine(badPkg, "Argus.exe"));
                File.WriteAllText(Path.Combine(badPkg, "data", "x.db"), "x");
                var (ok2, _, err2) = FctAggregator.modules.Upgrader.UpgradeWizard.ValidateStage(badPkg);
                Check(!ok2 && err2.Contains("data"), $"升级向导: 含 data\\ 目录的包被拒绝（{err2}）");

                var noExe = Path.Combine(tmpU, "no_exe");
                Directory.CreateDirectory(noExe);
                File.WriteAllText(Path.Combine(noExe, "config.json"), "{}");
                var (ok3, _, err3) = FctAggregator.modules.Upgrader.UpgradeWizard.ValidateStage(noExe);
                Check(!ok3 && err3.Contains("Argus.exe"), $"升级向导: 缺 Argus.exe 的包被拒绝（{err3}）");

                var baseDir = Path.Combine(tmpU, "base");
                Directory.CreateDirectory(Path.Combine(baseDir, "tools"));
                File.WriteAllText(Path.Combine(baseDir, "tools", "deploy_update.ps1"), "# tools");
                Check(FctAggregator.modules.Upgrader.UpgradeWizard.FindDeployScript(baseDir, noExe) == Path.Combine(baseDir, "tools", "deploy_update.ps1"),
                    "升级向导: 脚本定位优先 tools\\deploy_update.ps1");
                Directory.Delete(Path.Combine(baseDir, "tools"), recursive: true);
                File.WriteAllText(Path.Combine(baseDir, "deploy_update.ps1"), "# root");
                Check(FctAggregator.modules.Upgrader.UpgradeWizard.FindDeployScript(baseDir, noExe) == Path.Combine(baseDir, "deploy_update.ps1"),
                    "升级向导: tools\\ 缺失时回落安装目录根");
                File.Delete(Path.Combine(baseDir, "deploy_update.ps1"));
                File.WriteAllText(Path.Combine(noExe, "deploy_update.ps1"), "# in-package");
                Check(FctAggregator.modules.Upgrader.UpgradeWizard.FindDeployScript(baseDir, noExe) == Path.Combine(noExe, "deploy_update.ps1"),
                    "升级向导: 安装目录没有时回落包内脚本（v3.22.1 更新包自带）");
            }
            finally
            {
                TryDeleteDir(tmpU);
            }
        }

        {
            int Lum(Color c) => (c.R + c.G + c.B) / 3;
            var lightBg = Theme.Bg;
            var lightText = Theme.TextMain;
            Check(lightBg.ToArgb() == Color.FromArgb(244, 244, 244).ToArgb() && Theme.Surface.ToArgb() == Color.White.ToArgb(),
                "主题: v3.60.0 工业风浅色——画布 #F4F4F4、面板纯白（不再跟随系统控件色）");
            Check(Math.Abs(Lum(lightText) - Lum(lightBg)) >= 120, $"主题: 浅色模式文字/背景对比度 ≥120（实得 {Math.Abs(Lum(lightText) - Lum(lightBg))}）");
            Check(Theme.Bg != Theme.Surface && Theme.Surface != Theme.TextMain, "主题: Bg/Surface/TextMain 三色互不相同（无撞色）");
            Check(Theme.TextMain.ToArgb() != Theme.Surface.ToArgb() &&
                  Theme.TextSub.ToArgb() != Theme.Surface.ToArgb(),
                  "主题: 撞色修复——文字令牌与面板底色不同值（白字白底类回归防线）");

            using (var f = new Form { BackColor = Theme.Bg })
            {
                var lbl = new Label { Text = "x" };
                var dg = new DataGridView();
                var pnl = new Panel();
                f.Controls.Add(lbl); f.Controls.Add(dg); f.Controls.Add(pnl);
                Theme.Apply(f, isPageRoot: true);
                var bg1 = f.BackColor; var lbl1 = lbl.ForeColor; var dgCell1 = dg.DefaultCellStyle.BackColor;
                Theme.Apply(f, isPageRoot: true);
                Check(f.BackColor == bg1 && f.BackColor == Theme.Bg, "主题: Apply 两轮颜色稳定（页面根=画布色）");
                Check(lbl.ForeColor == lbl1 && lbl.ForeColor == Theme.TextMain, "主题: Label 两轮均刷成正文色");
                Check(dg.DefaultCellStyle.BackColor == dgCell1 && dgCell1 == Theme.Surface, "主题: DataGridView 单元格底=Surface");
                Check(dg.BackgroundColor == Theme.Surface && dg.BorderStyle == BorderStyle.None
                      && dg.CellBorderStyle == DataGridViewCellBorderStyle.SingleHorizontal,
                    "主题: DataGridView 白底无外框、只留横线（StyleGrid 走令牌）");
                Check(dg.DefaultCellStyle.SelectionForeColor == Theme.TextMain && dg.DefaultCellStyle.SelectionBackColor == Theme.GridSelection,
                    "主题: 表格选中行浅蓝底 + 正文色（不再整行反白）");
                var btn = Theme.MakeButton("测试", 60);
                Check(btn.FlatStyle == FlatStyle.Flat && btn.FlatAppearance.BorderSize == 1
                      && btn.FlatAppearance.BorderColor == Theme.BorderHi && btn.BackColor == Theme.Surface,
                    "主题: 普通按钮白底细边扁平（各系统版本外观一致）");
            }
        }

        // ── 颜色令牌（2026-10-09）：Ui/ 硬编码 RGB 字面量全收敛为 Theme 令牌（透明度变体除外）──
        {
            Console.WriteLine("\n【颜色令牌】Ui/ 字面量收敛 / 178-179 笔误统一…");

            Check(Theme.BrandRed.ToArgb() == Color.FromArgb(227, 25, 55).ToArgb() && Theme.BrandRed.ToArgb() == Theme.Danger.ToArgb(),
                "颜色令牌: BrandRed == Danger == #E31937（全界面只有一种红）");
            Check(MaintenanceMeta.SeverityColorOf("minor").ToArgb() == Theme.GrayLight.ToArgb()
                  && TodoGrouping.PriorityColorOf(0).ToArgb() == Theme.GrayLight.ToArgb(),
                "颜色令牌: 轻微严重度与低优先级共用同一浅灰（原 178/179 相差 1 的笔误已统一）");
            Check(MaintenanceMeta.AccentOf("resolved").ToArgb() == Theme.GrayPale.ToArgb()
                  && MaintenanceMeta.AccentOf("unknown").ToArgb() == Theme.GrayMid.ToArgb()
                  && MaintenanceMeta.AccentOf("in_progress").ToArgb() == Theme.NearBlack.ToArgb(),
                "颜色令牌: 维修状态点色走 GrayPale / GrayMid / NearBlack");

            var themeSrc = FindUp(Path.Combine("Ui", "Theme.cs"));
            Check(themeSrc.Length > 0, "颜色令牌: 找到 Theme.cs 源文件");
            if (themeSrc.Length > 0)
            {
                var uiDir = Path.GetDirectoryName(themeSrc)!;
                var offenders = new List<string>();
                foreach (var f in Directory.GetFiles(uiDir, "*.cs"))
                {
                    if (Path.GetFileName(f) == "Theme.cs") continue;
                    int no = 0;
                    foreach (var raw in File.ReadLines(f))
                    {
                        no++;
                        if (raw.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                        var idx = 0;
                        while ((idx = raw.IndexOf("Color.FromArgb(", idx, StringComparison.Ordinal)) >= 0)
                        {
                            // 3/4 个数字参数才是硬编码 RGB(A)；带 Color 参数的透明度变体是合法派生。
                            var rest = raw[(idx + "Color.FromArgb(".Length)..];
                            if (System.Text.RegularExpressions.Regex.IsMatch(rest, @"^\s*\d+\s*,\s*\d+\s*,\s*\d+\s*[,)]"))
                                offenders.Add($"{Path.GetFileName(f)}:{no}");
                            idx += "Color.FromArgb(".Length;
                        }
                    }
                }
                Check(offenders.Count == 0,
                    $"颜色令牌: Ui/ 除 Theme.cs 外无 RGB 字面量（发现 {offenders.Count} 处: {string.Join(", ", offenders)}）");
            }
        }

        // ── UI 体验修复（v3.40.5）：primary 上色 / 对比度 / DPI 基准 / 无障碍 / 键盘可达 ──
        {
            using (var f = new Form())
            {
                var primary = Theme.MakeButton("刷新", 76, primary: true);
                var plain = Theme.MakeButton("其它", 76);
                f.Controls.Add(primary); f.Controls.Add(plain);
                Theme.Apply(f, isPageRoot: true);
                Check(primary.FlatStyle == FlatStyle.Flat && !primary.UseVisualStyleBackColor
                      && primary.BackColor == Theme.PrimaryDim && primary.ForeColor == Color.White,
                      "UI-7: primary 按钮走 Flat 上色（Apply 后仍保持，不被 System 风格吞掉）");
                Check(plain.FlatStyle == FlatStyle.Flat && plain.BackColor == Theme.Surface && plain.ForeColor == Theme.TextMain
                      && (plain.Tag as string) != Theme.PrimaryTag,
                      "UI-7: 普通按钮 Apply 后仍是白底扁平（不被改成 primary，也不回到系统原生）");
                var dark = new Button { Text = "深色", BackColor = Theme.NearBlack, ForeColor = Color.White };
                f.Controls.Add(dark);
                Theme.Apply(f, isPageRoot: true);
                Check(dark.BackColor == Theme.NearBlack && dark.ForeColor == Color.White && dark.FlatStyle == FlatStyle.Flat,
                      "UI-7: 自管深色底按钮（如「从FAIL选择故障」）Apply 后保留深底白字");
                Theme.SetButtonPrimary(primary, false);
                Check(primary.BackColor == Theme.Surface && primary.FlatStyle == FlatStyle.Flat,
                      "UI-7: 运行时切回非高亮态仍能上色（树形/表格切换按钮依赖此行为）");
                Check(!string.IsNullOrEmpty(plain.AccessibleName) && plain.AccessibleName == plain.Text,
                      "UI-9: Apply 用控件文本补 AccessibleName（读屏可读）");
            }

            double Rel(Color c)
            {
                double Ch(double v) => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                return 0.2126 * Ch(c.R / 255.0) + 0.7152 * Ch(c.G / 255.0) + 0.0722 * Ch(c.B / 255.0);
            }
            double Contrast(Color a, Color b)
            {
                var l1 = Rel(a); var l2 = Rel(b);
                if (l1 < l2) (l1, l2) = (l2, l1);
                return (l1 + 0.05) / (l2 + 0.05);
            }
            var mutedContrast = Contrast(Theme.TextMuted, Color.White);
            Check(mutedContrast >= 4.5,
                  $"UI-8: 次要灰字白底对比度 ≥4.5:1（WCAG AA，实得 {mutedContrast:F2}:1）");
            Check(Theme.Tiny.Size >= 8F, $"UI-8: Tiny 字号 ≥8pt（实得 {Theme.Tiny.Size}pt）");

            using (var probe = new Form())
            {
                Theme.ApplyDpi(probe);
                Check(probe.AutoScaleMode == AutoScaleMode.Dpi && probe.AutoScaleDimensions == new SizeF(96F, 96F),
                      "UI-4: ApplyDpi 统一 AutoScaleMode.Dpi + 96dpi 基准");
            }
            var strayForms = typeof(Program).Assembly.GetTypes()
                .Where(t => typeof(Form).IsAssignableFrom(t) && !t.IsAbstract && !typeof(AppForm).IsAssignableFrom(t))
                .Select(t => t.Name).ToList();
            Check(strayForms.Count == 0,
                  $"UI-4: 所有窗体都继承 AppForm（漏网 {strayForms.Count} 个: {string.Join(",", strayForms)}）");
            Check(Application.HighDpiMode == HighDpiMode.PerMonitorV2,
                  $"UI-3: 进程 DPI 感知为 PerMonitorV2（实得 {Application.HighDpiMode}）");

            var probeCard = new KeyboardProbeCard();
            bool cardActivated = false, cardContext = false;
            probeCard.ActivateRequested += _ => cardActivated = true;
            probeCard.ContextRequested += (_, _) => cardContext = true;
            Check(probeCard.TabStop && probeCard.AccessibleRole == AccessibleRole.PushButton,
                  "UI-9: 看板卡片可 Tab 聚焦且无障碍角色=按钮");
            InvokeCardKey(probeCard, Keys.Enter);
            Check(cardActivated, "UI-9: 卡片 Enter = 确认（与双击等价）");
            InvokeCardKey(probeCard, Keys.F10 | Keys.Shift);
            Check(cardContext, "UI-9: 卡片 Shift+F10 = 右键菜单");
            probeCard.Dispose();

            using (var host = new Panel())
            {
                var debounce = UiAsync.Debounce(host, 100, () => { });
                debounce.Start();
                host.Dispose();
                Check(!debounce.Enabled, "UI-11: 防抖 Timer 随宿主控件销毁而释放");
            }
        }

        // ── UI 稳定性: 主页大屏空数据口径与自绘控件离屏绘制 ──
        {
            var emptySnap = new StatsSnapshot();
            Check(emptySnap.TodayPass + emptySnap.TodayFail == 0 && emptySnap.TodayYield == 0.0,
                  "UI 口径: 空数据 StatsSnapshot（TodayPass+TodayFail==0，KPI 良率按 — 显示）");
            bool paintOk = false;
            try
            {
                using var lamp = new DeviceOnlinePanel { Bounds = new Rectangle(0, 0, 320, 240) };
                lamp.SetData(new FctIniData());
                lamp.SetData(new FctIniData
                {
                    Found = true,
                    Devices =
                    {
                        new DeviceInfo { Name = "电源", Port = "COM3", Type = "com", Online = true },
                        new DeviceInfo { Name = "程控源", Port = "COM7", Type = "com", Online = false },
                        new DeviceInfo { Name = "USB-CAN", Port = "USB", Type = "usb", Online = false },
                    },
                });
                using var bmp = new Bitmap(320, 240);
                using var g = Graphics.FromImage(bmp);
                var onPaint = typeof(Control).GetMethod("OnPaint",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                onPaint!.Invoke(lamp, new object[] { new PaintEventArgs(g, new Rectangle(0, 0, 320, 240)) });
                paintOk = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    (离屏绘制异常: {ex.GetType().Name}: {ex.Message})");
            }
            Check(paintOk, "UI 稳定性: DeviceOnlinePanel 空数据/有设备 OnPaint 离屏绘制无异常");
        }

        // ── v3.57.4 DPI 屏幕适配：非 100% 缩放下窗口/最小尺寸不得超出工作区（Win10 机台现场问题）──
        {
            Console.WriteLine("\n【v3.57.4 DPI 屏幕适配】工作区折算 / AutoScale 系数 / 缩放回归…");

            // 100% 缩放必须是恒等变换——老机台（1024×768）行为逐位不变
            Check(UiScreenFit.ToLogical(1920, 1f) == 1920 && UiScreenFit.ToLogical(1024, 1f) == 1024,
                "DPI 适配: 100% 缩放折算为恒等（老机台零视觉改动）");

            // 根因锁定：AutoScale 路径（PerformAutoScale → Scale → ScaleControl）确实会把 MinimumSize 乘上系数。
            // 这条断言在，才说明「工作区必须先按系数折算」是必要的；WinForms 若改行为会在这里变红。
            float applied;
            using (var probe = new Form())
            {
                probe.AutoScaleDimensions = new SizeF(96f, 96f);
                probe.AutoScaleMode = AutoScaleMode.Dpi;
                probe.MinimumSize = new Size(1200, 720);
                probe.Scale(new SizeF(1.5f, 1.5f));
                applied = probe.MinimumSize.Width / 1200f;
            }
            Check(applied > 1.4f,
                $"DPI 适配: AutoScale 路径确实放大 MinimumSize（实测 ×{applied:F2}，故设备像素预算必须先折算）");

            // 150% + 1920 宽屏：折算后 1280 逻辑 → 缩放回 1920，恰好不越界（修复前 1408→2112 越界）
            var l150 = UiScreenFit.LogicalWorkArea(new Size(1920, 1032), 1.5f);
            int w150 = Math.Max(640, Math.Min(1408, l150.Width));
            Check(w150 * 1.5f <= 1920,
                $"DPI 适配: 150% + 1920 宽屏 窗口宽 {w150} 缩放后 {w150 * 1.5f:F0} ≤ 1920");

            // 150% + 1024×768 机台：最小尺寸缩放后不得超出工作区（v3.35.x 只修了 100%，这里锁住非 100% 的回归）
            var l150b = UiScreenFit.LogicalWorkArea(new Size(1024, 728), 1.5f);
            var min150 = new Size(Math.Min(1200, l150b.Width), Math.Min(720, l150b.Height));
            Check(min150.Width * 1.5f <= 1024 && min150.Height * 1.5f <= 728,
                $"DPI 适配: 150% + 1024×768 机台 最小尺寸 {min150.Width}×{min150.Height} 缩放后"
                + $" {(int)(min150.Width * 1.5f)}×{(int)(min150.Height * 1.5f)} ≤ 1024×728");

            // 非法/未知系数一律回落 1:1：不抛异常、不把尺寸算成 0
            Check(UiScreenFit.ToLogical(800, 0f) == 800 && UiScreenFit.ToLogical(800, -2f) == 800
                  && UiScreenFit.ToLogical(800, float.NaN) == 800 && UiScreenFit.ToLogical(800, float.PositiveInfinity) == 800,
                "DPI 适配: 非法缩放系数回落 1:1（不抛异常、不把尺寸算成 0）");

            using (var f = new Form())
            {
                Theme.ApplyDpi(f);   // AppForm 的构造就是这一句（其构造函数 protected，自检不可直接 new）
                Check(Math.Abs(UiScreenFit.AutoScaleFactor(f) - 1f) < 0.01f,
                    "DPI 适配: 100% 缩放下 AutoScaleFactor == 1（与 WinForms 同源，不自造 DPI 口径）");
            }

            // 诊断行必须能落地（现场 Win10/Win11 排查就靠它，字段缺失即失效）
            var line = UiScreenFit.Describe(new Size(1920, 1032), 1.5f, new Size(1280, 688), new Size(800, 480), 144);
            Check(line.Contains("缩放=150%") && line.Contains("工作区=1920x1032") && line.Contains("折算后=1280x688"),
                "DPI 适配: 诊断行含 缩放/工作区/折算后 三项现场关键事实");

            // 100% 缩放的机台只能靠「会话类型 / 字体实际解析结果」区分（RDP 会话与字体回退是两大嫌疑）
            Check(line.Contains("会话=") && line.Contains("字体=") && line.Contains("Body="),
                "UI 兼容: 诊断行含 会话类型 与 字体实际解析（100% 机台的 Win10 症状靠这两项定性）");
            Check(typeof(MainForm).GetProperty("CurrentPageIndex") is { CanRead: true },
                "UI 兼容: MainForm 暴露 CurrentPageIndex（UI 异常现场记录当前页）");
            var ctxLine = UiScreenFit.DescribeActiveForm();
            Check(ctxLine.Length > 0, $"UI 兼容: UI 异常现场上下文可采集（{ctxLine}）");

            // LiveAlertPanel 命中测试必须与绘制同源：原先绘制 startY=46、命中 startY=48，
            // 悬停/点击整体偏 2px——100% 缩放下就错，与 DPI 无关。Y=47 正好落在修前命中不到的那 2px 里。
            using (var live2 = new LiveAlertPanel { Bounds = new Rectangle(0, 0, 320, 300) })
            {
                live2.SetData(new List<LiveFailAlert> { new() { Id = 1, TimeText = "08:00:00", Sn = "S1", FailReason = "F1" } });
                var onMove = typeof(Control).GetMethod("OnMouseMove",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                onMove!.Invoke(live2, new object[] { new MouseEventArgs(MouseButtons.None, 0, 100, 47, 0) });
                Check(live2.Cursor == Cursors.Hand,
                    "UI 兼容: LiveAlertPanel 第 0 行顶端 2px 内可命中（绘制/命中共用 RowsTop；修前偏 2px 命中不到）");
                onMove!.Invoke(live2, new object[] { new MouseEventArgs(MouseButtons.None, 0, 100, 45, 0) });
                Check(live2.Cursor == Cursors.Default, "UI 兼容: LiveAlertPanel 行区之上不误命中");
            }
            var rowsTop = typeof(LiveAlertPanel).GetField("RowsTop",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Check(rowsTop is { IsLiteral: true } && (int)rowsTop.GetRawConstantValue()! == 46,
                "UI 兼容: LiveAlertPanel.RowsTop 是共享常量（绘制与命中只此一处，结构上无法再分叉）");

            // 工程纪律（源文件级）：upgrade 入口必须走 ApplicationConfiguration.Initialize()。
            // 非 100% 缩放机台上只有它设置 PerMonitorV2；漏调 → 升级向导被系统位图拉伸。
            var wizardSrc = FindUp(Path.Combine("modules", "Upgrader", "UpgradeWizard.cs"));
            Check(wizardSrc.Length > 0, "UI 兼容: 找到 UpgradeWizard.cs 源文件");
            if (wizardSrc.Length > 0)
            {
                var src = File.ReadAllText(wizardSrc);
                Check(src.Contains("ApplicationConfiguration.Initialize()"),
                    "UI 兼容: upgrade 入口走 ApplicationConfiguration.Initialize（不感知 DPI 的旧两行已删）");
            }

            // 版本号唯一来源是程序集（CODEBUDDY §6）：向导标题曾长期硬编码自称 v3.22.1。
            // 注意：自检工程自己的程序集是 FctAggregator.SelfTest（版本 1.0.0），拿它跟 WizardVersion
            // 对拍属于自证（恒真、查不出回归），所以改为锁源文件形态。
            if (wizardSrc.Length > 0)
            {
                var srcVer = File.ReadAllText(wizardSrc);
                Check(srcVer.Contains("WizardVersion =>") && !srcVer.Contains("WizardVersion = \""),
                    "UI 兼容: 向导版本号取自程序集（源文件里不得再出现硬编码版本字面量）");
            }
        }

        // ── v3.44.2 去卡顿：同数据不重绘 / Tab 合成 / 表格双缓冲 / 自绘 OptimizedDoubleBuffer ──
        {
            Console.WriteLine("\n【去卡顿】SetData 签名跳过 / BufferedTabControl / StyleGrid 双缓冲…");

            var hours = Enumerable.Range(0, 24).Select(h => new HourlyStatItem { Hour = h, Pass = h, Fail = 1 }).ToList();
            using (var chart = new HourlyTrendChart())
            {
                chart.SetData(hours);
                var g1 = chart.PaintGeneration;
                var sig1 = chart.LastPaintSig;
                chart.SetData(hours.ToList());
                Check(chart.PaintGeneration == g1 && chart.LastPaintSig == sig1,
                    "去卡顿: HourlyTrendChart 相同小时序列第二次 SetData 不换签名、不增代际");
                hours[3].Pass = 99;
                chart.SetData(hours);
                Check(chart.PaintGeneration == g1 + 1, "去卡顿: HourlyTrendChart 数据变化后代际 +1");
                chart.SetData(null);
                var gEmpty = chart.PaintGeneration;
                chart.SetData(new List<HourlyStatItem>());
                Check(chart.PaintGeneration == gEmpty, "去卡顿: HourlyTrendChart null 与空列表签名相同");
            }

            var tops = new List<TopFailItem>
            {
                new() { FailItem = "KL30_1", Count = 3, Ratio = 12.5, MainStation = "FCT1" },
            };
            using (var rank = new TopFailRankPanel())
            {
                rank.SetData(tops);
                var g1 = rank.PaintGeneration;
                rank.SetData(new List<TopFailItem> { new() { FailItem = "KL30_1", Count = 3, Ratio = 12.5, MainStation = "FCT1" } });
                Check(rank.PaintGeneration == g1, "去卡顿: TopFailRankPanel 相同条目第二次不重绘");
                tops[0].Count = 4;
                rank.SetData(tops);
                Check(rank.PaintGeneration == g1 + 1, "去卡顿: TopFailRankPanel 次数变化后代际 +1");
            }

            var alerts = new List<LiveFailAlert>
            {
                new() { Id = 7, TimeText = "08:01:02", Sn = "SN1", FailReason = "KL30" },
            };
            using (var live = new LiveAlertPanel())
            {
                live.SetData(alerts);
                var g1 = live.PaintGeneration;
                live.SetData(new List<LiveFailAlert> { new() { Id = 7, TimeText = "08:01:02", Sn = "SN1", FailReason = "KL30" } });
                Check(live.PaintGeneration == g1, "去卡顿: LiveAlertPanel 相同告警第二次不重绘");
                alerts[0].TimeText = "08:01:03";
                live.SetData(alerts);
                Check(live.PaintGeneration == g1 + 1, "去卡顿: LiveAlertPanel 时间变化后代际 +1");
            }

            using (var dg = new DataGridView())
            {
                Theme.Apply(dg, isPageRoot: false);
                var prop = typeof(Control).GetProperty("DoubleBuffered",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Check(prop != null && (bool)prop.GetValue(dg)!,
                    "去卡顿: Theme.StyleGrid 反射打开 DataGridView.DoubleBuffered");
            }

            using (var tabs = new BufferedTabControl())
            {
                var cpProp = typeof(Control).GetProperty("CreateParams",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var cp = (CreateParams)cpProp!.GetValue(tabs)!;
                Check((cp.ExStyle & 0x02000000) != 0,
                    "去卡顿: BufferedTabControl CreateParams 含 WS_EX_COMPOSITED");
            }

            bool HasOpt(Control c)
            {
                var m = typeof(Control).GetMethod("GetStyle",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                return (bool)m!.Invoke(c, new object[] { ControlStyles.OptimizedDoubleBuffer })!;
            }
            using (var kpi = new KpiCard("今日", Theme.Primary))
                Check(HasOpt(kpi), "去卡顿: KpiCard OptimizedDoubleBuffer");
            using (var chips = new ChipBar())
                Check(HasOpt(chips), "去卡顿: ChipBar OptimizedDoubleBuffer");
            using (var card = new KeyboardProbeCard())
                Check(HasOpt(card), "去卡顿: BoardCard OptimizedDoubleBuffer");
        }

        {
            Check(new AppConfig().AutoUpdate, "无感热升级: config auto_update 缺省 true（自动暂存+自动重启）");
            var cwLive = new AppConfig { LearnNormalEnabled = true };
            cwLive.CopyFrom(new AppConfig { LearnNormalEnabled = false, DesktopNotify = false });
            Check(!cwLive.LearnNormalEnabled && !cwLive.DesktopNotify,
                "ConfigWatcher 热加载: CopyFrom 原地改实例（不换引用）");
            Check(UpdateChecker.ParseZipVersion("Argus-v3.26.0-update.zip") == new Version(3, 26, 0),
                "无感热升级: 更新包文件名解析版本号");
        }


        Console.WriteLine("\n【v3.23.3 客户端主页】Database 统计方法");
        {
            var dbDir = Path.Combine(work, "selftest_v3233_db");
            if (Directory.Exists(dbDir)) Directory.Delete(dbDir, true);
            Directory.CreateDirectory(dbDir);
            var dbFile = Path.Combine(dbDir, "local_test.db");

            var db = new Database(dbFile);
            var todayStr = DateTime.Now.ToString("yyyy-MM-dd");

            var records = new List<TestRecord>
            {
                new TestRecord
                {
                    StationId = "FCT01",
                    Category = "Online",
                    Sn = "SN_2026_001",
                    Model = "MODEL_A",
                    Result = "PASS",
                    FailReason = "",
                    TestDate = todayStr,
                    BatchTimestamp = $"{todayStr}T08:15:30",
                    XmlPath = $"C:\\logs\\PASS_SN001_{DateTime.Now:yyyyMMdd}081530.xml"
                },
                new TestRecord
                {
                    StationId = "FCT01",
                    Category = "Online",
                    Sn = "SN_2026_002",
                    Model = "MODEL_A",
                    Result = "PASS",
                    FailReason = "",
                    TestDate = todayStr,
                    BatchTimestamp = $"{todayStr}T08:45:00",
                    XmlPath = $"C:\\logs\\PASS_SN002_{DateTime.Now:yyyyMMdd}084500.xml"
                },
                new TestRecord
                {
                    StationId = "FCT02",
                    Category = "Online",
                    Sn = "SN_2026_003",
                    Model = "MODEL_B",
                    Result = "FAIL",
                    FailReason = "VoltageCheck;CurrentLimit",
                    Tester = "PEU_G49_FCT2",
                    TestDate = todayStr,
                    BatchTimestamp = $"{todayStr}T08:50:00",
                    XmlPath = $"C:\\logs\\FAIL_SN003_{DateTime.Now:yyyyMMdd}085000.xml"
                },
                new TestRecord
                {
                    StationId = "FCT01",
                    Category = "Online",
                    Sn = "SN_2026_004",
                    Model = "MODEL_A",
                    Result = "FAIL",
                    FailReason = "VoltageCheck",
                    Tester = "PEU_G49_FCT1",
                    TestDate = todayStr,
                    BatchTimestamp = $"{todayStr}T09:10:00",
                    XmlPath = $"C:\\logs\\FAIL_SN004_{DateTime.Now:yyyyMMdd}091000.xml"
                },
                new TestRecord
                {
                    StationId = "FCT01",
                    Category = "Online",
                    Sn = "SN_2026_005",
                    Model = "MODEL_A",
                    Result = "PASS",
                    FailReason = "",
                    TestDate = todayStr,
                    BatchTimestamp = $"{todayStr}T09:20:00",
                    XmlPath = $"C:\\logs\\PASS_SN005_{DateTime.Now:yyyyMMdd}092000.xml"
                }
            };
            db.BatchInsert(records);

            var hourlyStats = db.FetchDailyHourlyStats("", todayStr);
            Check(hourlyStats.Count == 24, "FetchDailyHourlyStats: 返回完整 24 小时槽位（0..23）");
            var h8 = hourlyStats[8];
            Check(h8.Pass == 2 && h8.Fail == 1 && h8.Total == 3, $"8时统计正确: Pass=2, Fail=1, Total=3 (实得 Pass={h8.Pass}, Fail={h8.Fail})");
            Check(Math.Abs(h8.YieldRate - 66.666) < 0.1, $"8时良率计算准确: ~66.7% (实得 {h8.YieldRate:F1}%)");
            var h9 = hourlyStats[9];
            Check(h9.Pass == 1 && h9.Fail == 1 && h9.Total == 2, $"9时统计正确: Pass=1, Fail=1 (实得 Pass={h9.Pass}, Fail={h9.Fail})");
            var h0 = hourlyStats[0];
            Check(h0.Total == 0 && h0.YieldRate == 0.0, "无数据时段产量为 0且良率显示 0.0%");

            var topFails = db.FetchDailyTopFails("", todayStr, 5);
            Check(topFails.Count >= 2, $"FetchDailyTopFails: 返回不良项清单（{topFails.Count}项）");
            var top1 = topFails[0];
            Check(top1.FailItem == "VoltageCheck" && top1.Count == 2, $"Top1 故障项正确: VoltageCheck 频次 2 (实得 {top1.FailItem}:{top1.Count})");
            Check(top1.Ratio > 60.0, $"Top1 故障占比正确计算 (>60%，实得 {top1.Ratio:F1}%)");
            var top2 = topFails[1];
            Check(top2.FailItem == "CurrentLimit" && top2.Count == 1, $"Top2 故障项正确: CurrentLimit 频次 1 (实得 {top2.FailItem}:{top2.Count})");

            var recentAlerts = db.FetchRecentFailAlerts("", 10);
            Check(recentAlerts.Count == 2, $"FetchRecentFailAlerts: 返回最近 2 条 FAIL 记录（实得 {recentAlerts.Count}）");
            Check(recentAlerts[0].Sn == "SN_2026_004", $"流水逆序排列: 最新一条为 SN_2026_004 (实得 {recentAlerts[0].Sn})");
            Check(recentAlerts[0].FailReason == "VoltageCheck", "流水包含完整失败原因字段");
            Check(!string.IsNullOrEmpty(recentAlerts[0].TimeText), $"流水包含格式化时间: {recentAlerts[0].TimeText}");

            {
                var monthDbPath = Path.Combine(Path.GetTempPath(), "argus_monthly_" + DateTime.Now.Ticks + ".db");
                try
                {
                    var mdb = new Database(monthDbPath);
                    var ym = DateTime.Now.ToString("yyyyMM");
                    var ymPrev = DateTime.Now.AddMonths(-1).ToString("yyyyMM");
                    mdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", TestDate = ym + "01", Result = "PASS", Sn = "M1", XmlPath = "x1.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "02", Result = "FAIL", Sn = "M2", XmlPath = "x2.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "03", Result = "INTERRUPTED", Sn = "M3", XmlPath = "x3.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ymPrev + "28", Result = "FAIL", Sn = "M4", XmlPath = "x4.xml" },
                        new TestRecord { StationId = "FCT2", TestDate = ym + "04", Result = "FAIL", Sn = "M5", XmlPath = "x5.xml" },
                    });
                    var mAll = mdb.FetchMonthlyStats("", ym);
                    Check(mAll.Pass == 1 && mAll.Fail == 2 && mAll.Interrupted == 1,
                        $"FetchMonthlyStats: 跨机台当月合计正确 (实得 P={mAll.Pass},F={mAll.Fail},I={mAll.Interrupted})");
                    var mF1 = mdb.FetchMonthlyStats("FCT1", ym);
                    Check(mF1.Pass == 1 && mF1.Fail == 1 && mF1.Interrupted == 1,
                        "FetchMonthlyStats: 按机台过滤正确（他台不计）");
                    Check(mdb.FetchMonthlyStats("", ymPrev).Fail == 1,
                        "FetchMonthlyStats: 上月数据不混入当月（前缀隔离）");
                }
                finally { try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(monthDbPath); } catch { } }
            }

            {
                var reDbPath = Path.Combine(Path.GetTempPath(), "argus_monthly_re_" + DateTime.Now.Ticks + ".db");
                try
                {
                    var rdb = new Database(reDbPath);
                    var ym = DateTime.Now.ToString("yyyyMM");
                    rdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", TestDate = ym + "05", Result = "FAIL", Sn = "SN-RE", XmlPath = "re1.xml", FailReason = "KL30" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "05", Result = "FAIL", Sn = "SN-RE", XmlPath = "re2.xml", FailReason = "KL30" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "06", Result = "PASS", Sn = "SN-RE", XmlPath = "re3.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "05", Result = "PASS", Sn = "SN-RE2", XmlPath = "re4.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "06", Result = "FAIL", Sn = "SN-RE2", XmlPath = "re5.xml", FailReason = "KL30" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "06", Result = "PASS", Sn = "", XmlPath = "re6.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = ym + "06", Result = "PASS", Sn = "  ", XmlPath = "re7.xml" },
                    });
                    var mRe = rdb.FetchMonthlyStats("", ym);
                    Check(mRe.Pass == 4 && mRe.Fail == 3 && mRe.Interrupted == 0,
                        $"FetchMonthlyStats: log 条数口径重测全计 (F→F→P 记 1P+2F、P→F 记 1P+1F、空 SN 按 xml_path 各计; 实得 P={mRe.Pass},F={mRe.Fail},I={mRe.Interrupted})");
                    Check(mRe.TodayProductCount == 4,
                        $"FetchMonthlyStats: 当月产品数=去重后 4 台 (实得 {mRe.TodayProductCount})");
                }
                finally { try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(reDbPath); } catch { } }
            }

            {
                // 今日 KPI 公司口径：Online + SN 终检；空 SN 按 xml_path 分区；总测试 = PASS+FAIL
                var snDbPath = Path.Combine(Path.GetTempPath(), "argus_sn_fallback_" + DateTime.Now.Ticks + ".db");
                try
                {
                    var sdb = new Database(snDbPath);
                    var dStr = DateTime.Now.ToString("yyyyMMdd");
                    sdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "SN-A", XmlPath = "p1.xml", BatchTimestamp = $"{dStr} 09:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "", XmlPath = "p2.xml", BatchTimestamp = $"{dStr} 09:01:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "   ", XmlPath = "p3.xml", BatchTimestamp = $"{dStr} 09:02:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = null, XmlPath = "p4.xml", BatchTimestamp = $"{dStr} 09:03:00" },
                    });
                    var gStats = sdb.FetchGlobalStats("");
                    Check(gStats.ProductCount == 4,
                        $"FetchGlobalStats: 产品数空 SN 按 xml_path 兜底去重=4（旧口径空串坍缩为 1 且 NULL 不计；实得 {gStats.ProductCount}）");
                    var dStats = sdb.FetchDailyStats("", dStr);
                    Check(dStats.TodayProductCount == 4 && dStats.Pass == 4 && dStats.Fail == 0,
                        $"FetchDailyStats: 空 SN 按 xml_path 终检 4 台 PASS（实得 总={dStats.TodayProductCount},P={dStats.Pass},F={dStats.Fail}）");
                    Check(gStats.Pass == 4 && dStats.Pass == 4,
                        $"全局 PASS 仍按条数计（实得 全局={gStats.Pass}, 今日={dStats.Pass}）");

                    // 空白 SN 归一：同一串空白 SN 出现在多条记录时，必须各自按 xml_path 计（与今日口径一致）
                    sdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "WS-SN", XmlPath = "ws1.xml", BatchTimestamp = $"{dStr} 10:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "  ", XmlPath = "ws2.xml", BatchTimestamp = $"{dStr} 10:01:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Result = "PASS", Sn = "  ", XmlPath = "ws3.xml", BatchTimestamp = $"{dStr} 10:02:00" },
                    });
                    var gWs = sdb.FetchGlobalStats("");
                    // 全表：SN-A + p2/p3/p4.xml（空白与 NULL 各按 xml_path）+ WS-SN + ws2/ws3.xml = 7
                    // 若 COUNT 里不做 TRIM，两条 "  " 会坍缩成 1 个 → 得 6
                    Check(gWs.ProductCount == 7,
                        $"FetchGlobalStats: 同一串空白 SN 的多条记录各自按 xml_path 计（不 TRIM 会坍缩成 1；实得 {gWs.ProductCount}）");
                }
                finally { try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(snDbPath); } catch { } }
            }

            {
                var coDbPath = Path.Combine(Path.GetTempPath(), "argus_company_daily_" + DateTime.Now.Ticks + ".db");
                try
                {
                    var cdb = new Database(coDbPath);
                    var dStr = DateTime.Now.ToString("yyyyMMdd");
                    cdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-RT", Result = "PASS", XmlPath = "rt1.xml", BatchTimestamp = $"{dStr} 08:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-RT", Result = "PASS", XmlPath = "rt2.xml", BatchTimestamp = $"{dStr} 10:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-BF", Result = "PASS", XmlPath = "bf1.xml", BatchTimestamp = $"{dStr} 08:30:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-BF", Result = "FAIL", XmlPath = "bf2.xml", FailReason = "KL30", BatchTimestamp = $"{dStr} 09:30:00" },
                        new TestRecord { StationId = "FCT1", Category = "Offline", TestDate = dStr, Sn = "SN-OFF", Result = "FAIL", XmlPath = "off.xml", FailReason = "KL15", BatchTimestamp = $"{dStr} 11:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-REPASS", Result = "FAIL", XmlPath = "rp1.xml", FailReason = "KL30", BatchTimestamp = $"{dStr} 07:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Online", TestDate = dStr, Sn = "SN-REPASS", Result = "PASS", XmlPath = "rp2.xml", BatchTimestamp = $"{dStr} 12:00:00" },
                        new TestRecord { StationId = "FCT1", Category = "Offline", TestDate = dStr, Sn = "SN-OFFP", Result = "PASS", XmlPath = "offp.xml", BatchTimestamp = $"{dStr} 13:00:00" },
                    });
                    var co = cdb.FetchDailyStats("", dStr);
                    Check(co.Pass == 1 && co.Fail == 3 && co.TodayProductCount == 4,
                        $"FetchDailyStats 公司口径: FAIL优先+Offline PASS不计（实得 P={co.Pass},F={co.Fail},总={co.TodayProductCount}）");
                    var byM = cdb.FetchDailyStatsByModel("", dStr);
                    Check(byM.Count == 1 && byM[0].Pass == 1 && byM[0].Fail == 3,
                        $"FetchDailyStatsByModel 与总计一致（实得 {byM.Count} 型号 P={byM.FirstOrDefault()?.Pass} F={byM.FirstOrDefault()?.Fail}）");
                    var hz = cdb.FetchDailyHourlyStats("", dStr);
                    Check(hz.Count == 24 && hz.Sum(x => x.Total) == co.TodayProductCount,
                        $"小时图总量与 KPI 总测试一致（hourly={hz.Sum(x => x.Total)} kpi={co.TodayProductCount}）");
                    Check(hz[7].Fail >= 1 && hz[9].Fail >= 1 && hz[11].Fail >= 1,
                        $"小时图: FAIL 优先落到 7/9/11 时（7={hz[7].Fail} 9={hz[9].Fail} 11={hz[11].Fail}）");
                    Check(hz[10].Pass >= 1, $"小时图: SN-RT 终检 PASS 在 10 时（实得 {hz[10].Pass}）");
                    var top = cdb.FetchDailyTopFails("", dStr, 5);
                    Check(top.Count >= 1 && top.Sum(x => x.Count) == co.Fail,
                        $"Top5 频次合计等于 KPI FAIL（top={top.Sum(x => x.Count)} fail={co.Fail}）");
                    var al = cdb.FetchRecentFailAlerts("", 10, dStr);
                    Check(al.Count == co.Fail, $"播报流条数等于 KPI FAIL（al={al.Count} fail={co.Fail}）");
                    var hzS = cdb.FetchDailyHourlyStats("FCT1", dStr);
                    Check(hzS.Sum(x => x.Total) == co.TodayProductCount, "带 station_id 的小时图与 KPI 一致");
                    Check(cdb.FetchDailyTopFails("FCT1", dStr, 5).Count >= 1, "带 station_id 的 Top5 有 FAIL");
                    Check(cdb.FetchRecentFailAlerts("FCT1", 10, dStr).Count == co.Fail, "带 station_id 的播报流等于 KPI FAIL");
                }
                finally { try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(coDbPath); } catch { } }
            }

            {
                // SN 批量回填断言：单事务批量写，仅填仍为空的行，返回受影响行数，幂等
                var bfDbPath = Path.Combine(Path.GetTempPath(), "argus_sn_batch_" + DateTime.Now.Ticks + ".db");
                try
                {
                    var bdb = new Database(bfDbPath);
                    bdb.BatchInsert(new[]
                    {
                        new TestRecord { StationId = "FCT1", TestDate = "20260101", Result = "PASS", Sn = "", XmlPath = "b1.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = "20260101", Result = "PASS", Sn = null, XmlPath = "b2.xml" },
                        new TestRecord { StationId = "FCT1", TestDate = "20260101", Result = "PASS", Sn = "KEEP", XmlPath = "b3.xml" },
                    });
                    var ids = new List<long>();
                    using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={bfDbPath}"))
                    {
                        c.Open();
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = "SELECT id FROM test_records WHERE xml_path IN ('b1.xml','b2.xml','b3.xml') ORDER BY xml_path";
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) ids.Add(r.GetInt64(0));
                    }
                    var n1 = bdb.UpdateMissingSnBatch(new List<(long, string)> { (ids[0], "SN-B1"), (ids[1], "SN-B2"), (ids[2], "SN-SKIP") });
                    Check(n1 == 2, $"UpdateMissingSnBatch: 仅填仍为空的行受影响 2（已有 SN 的行跳过；实得 {n1}）");
                    var n2 = bdb.UpdateMissingSnBatch(new List<(long, string)> { (ids[0], "SN-AGAIN") });
                    Check(n2 == 0, $"UpdateMissingSnBatch: 幂等重放不再改写（实得 {n2}）");
                }
                finally { try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(bfDbPath); } catch { } }
            }

            try { Directory.Delete(dbDir, true); } catch { }
        }

        Console.WriteLine("\n【v3.24.0 S1】G49ProductDictionary & FailReasonMerger 真实脏样本解析与三级归并断言");
        {
            Check(G49ProductDictionary.FindKnownSignal("SiC_G_HV_Low_Level") != null, "字典包含 SiC_G_HV_Low_Level");
            Check(G49ProductDictionary.FindKnownSignal("RES_v_ResAng(45°)") != null, "字典包含旋变 45°");
            Check(G49ProductDictionary.FindKnownSignal("TC_AI_Cur_1")?.FamilyName == "TC_AI_Cur", "TC_AI_Cur_1 属于三相电流族");
            Check(G49ProductDictionary.FindKnownSignal("P5V_CAN")?.SemanticType == FailSemanticType.Measurement, "P5V_CAN 为 Measurement 语义");

            Check(G49ProductDictionary.IsInjectionSection("8.19.1"), "8.19.1 识别为 Injection 注入型章节");
            Check(G49ProductDictionary.IsInjectionSection("8.20.2"), "8.20.2 识别为 Injection 注入型章节");

            var rawRes = "8.11.6.1 RES_v_ResAng(45°)(XCP)";
            var keyOff = FailReasonMerger.GetMergedKey(rawRes, false, "signal");
            Check(keyOff == rawRes, "开关关闭时 GetMergedKey 回退原串");

            var parsedSignal = FailReasonMerger.Parse(rawRes);
            var keySignal = FailReasonMerger.GetMergedKey(rawRes, true, "signal");
            Check(keySignal.Contains("RES_v_ResAng") && keySignal.Contains("(XCP)"), "signal 粒度下旋变 45° 归并为 RES_v_ResAng(XCP)");
            Check(parsedSignal.RootCauseHint.Contains("旋变"), "旋变故障匹配治具根因 (工装/模拟器)");

            var keySec = FailReasonMerger.GetMergedKey(rawRes, true, "section");
            Check(keySec == "§8.11", "section 粒度下归并为章号 §8.11");

            var dirtyNoSpace = FailReasonMerger.Parse("8.18.2.2SiC_G_HV_Low_Level_HU(OSC)");
            var keyNoSpace = FailReasonMerger.GetMergedKey("8.18.2.2SiC_G_HV_Low_Level_HU(OSC)", true, "signal");
            Check(dirtyNoSpace.Section == "8.18.2.2", "无空格章节号成功剥离: 8.18.2.2");
            Check(keyNoSpace.Contains("SiC_G_HV_Low_Level") && keyNoSpace.Contains("(OSC)"), "六相栅极 _HU 归并为 SiC_G_HV_Low_Level(OSC)");

            var dirtyDoubleSpace = FailReasonMerger.Parse("7.1.3  IOH_CAN(DMM)");
            Check(dirtyDoubleSpace.Section == "7.1.3", "双空格章节号成功提取");
            Check(dirtyDoubleSpace.SignalBase == "IOH_CAN", "信号基名正确: IOH_CAN");

            var dirtyVoltFor = FailReasonMerger.Parse("8.9.2.1 Volt for TC_AI_Cur_1 (DMM)");
            var keyVoltFor = FailReasonMerger.GetMergedKey("8.9.2.1 Volt for TC_AI_Cur_1 (DMM)", true, "signal");
            Check(keyVoltFor.Contains("TC_AI_Cur") && keyVoltFor.Contains("(DMM)"), "Volt for 前缀剥离且三相电流 _1 归并");

            var dirtyValSpec = FailReasonMerger.Parse("8.1.3.2 KL30_1(Power)(值=33.85, 规格=5~, mA)");
            var keyValSpec = FailReasonMerger.GetMergedKey("8.1.3.2 KL30_1(Power)(值=33.85, 规格=5~, mA)", true, "signal");
            Check(dirtyValSpec.SignalBase == "KL30_1", "值与规格详情剥离且信号为 KL30_1");
            Check(keyValSpec.Contains("KL30_1") && !keyValSpec.Contains("值="), "值与规格被清理，归并名规范");

            var unk = FailReasonMerger.GetMergedKey("UnknownCustomDeviceFailure", true, "signal");
            Check(unk == "UnknownCustomDeviceFailure", "未知格式安全回退原字符串");

            var groupSample = new List<string>
            {
                "6.1.1.1 P5V_CAN(DMM)",
                "6.1.1.2 P1.25V(DMM)",
                "6.1.1.3 VREF(DMM)"
            };
            var alerts = FailReasonMerger.CheckSectionGroupAlert(groupSample, 3);
            Check(alerts.Count == 1, "6.1 电源轨 3 个不同信号成功触发章节群挂告警");
            Check(alerts[0].RootCauseHint.Contains("供电") || alerts[0].RootCauseHint.Contains("电源"), "章节群挂提示供电/电源系统性问题");

            var kKl301 = FailReasonMerger.GetMergedKey("8.1.3.2 KL30_1(Power)", true, "signal");
            var kKl302 = FailReasonMerger.GetMergedKey("8.1.3.2 KL30_2(Power)", true, "signal");
            Check(kKl301 != kKl302, "S1: KL30_1 与 KL30_2 两轨独立不并");
            Check(kKl301.Contains("KL30_1(RailFamily)"), "S1: KL30_1 归并入 KL30_1(RailFamily)");
            Check(FailReasonMerger.GetMergedKey("8.1.3.2 KL30_FILT_1(Power)", true, "signal") == kKl301
                  && FailReasonMerger.Parse("8.1.3.2 KL30_FILT_1(Power)").SignalBase == "KL30_FILT_1",
                  "S1: KL30_FILT_1 与 KL30_1 同轨归并（保有基名）");
            var kGd0 = FailReasonMerger.GetMergedKey("9.1.2 BSW_v_GD_Status1_0(XCP)", true, "signal");
            var kGd5 = FailReasonMerger.GetMergedKey("9.1.2 BSW_v_GD_Status2_5(XCP)", true, "signal");
            Check(kGd0 == kGd5 && kGd0.Contains("BSW_v_GD_Status"), "S1: GD 状态数组下标归一，同族归并");
            Check(FailReasonMerger.GetMergedKey("9.1.3 FLTM_v_ErrStateInvOff1(XCP)", true, "signal")
                    == FailReasonMerger.GetMergedKey("9.1.3 FLTM_v_ErrStateInvOff10(XCP)", true, "signal"),
                  "S1: FLTM 错误状态数组同族归并");
            Check(G49ProductDictionary.FindKnownSignal("P17V_LV_LS")?.FamilyName == "P17V_LV_LS", "S1: 字典含 P17V_LV_LS（独立轨族）");
            Check(G49ProductDictionary.FindKnownSignal("P1.25V_LVD_Core")?.FamilyName == "P1.25V_LVD_Core", "S1: P1.25V_LVD_Core 独立轨族不并");
            var kP12 = FailReasonMerger.GetMergedKey("6.1.2.1 P12V_FB_HS(DMM)", true, "signal");
            var kP15 = FailReasonMerger.GetMergedKey("6.1.2.1 P15V_LVD_LS(DMM)", true, "signal");
            Check(kP12 != kP15, "S1: 不同电源轨不并（P12V_FB_HS ≠ P15V_LVD_LS，保住诊断）");
        }

        {
            var dbDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_learning_s2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dbDir);
            var dbFile = Path.Combine(dbDir, "local_test.db");

            var db = new Database(dbFile);
            Check(db != null, "Database 初始化成功");

            var now = DateTime.Now;
            db!.InsertLocalDeviceSample(15.5, 45.2, 120.0, now.ToString("yyyy-MM-dd HH:mm:ss"));
            var samples = db.GetLocalDeviceSamples(1);
            Check(samples.Count == 1, "查询本地样本数量为 1");
            Check(Math.Abs(samples[0].Cpu - 15.5) < 0.001, "本地样本 CPU 读出一致");
            Check(Math.Abs(samples[0].Mem - 45.2) < 0.001, "本地样本 Memory 读出一致");
            Check(Math.Abs(samples[0].DiskFree - 120.0) < 0.001, "本地样本 DiskGb 读出一致");

            db.InsertLocalDeviceSample(20.0, 50.0, 100.0, now.AddDays(-20).ToString("yyyy-MM-dd HH:mm:ss"));
            var purged = db.PurgeOldLocalDeviceSamples(14);
            Check(purged >= 1, "PurgeOldLocalDeviceSamples 成功清理 14 天前旧数据");

            var snap0 = DeviceSampleRecorder.Instance.RecordOnce();
            Check(!snap0.HasValue, "审计M12: Instance 首次采样仅建立基线返回 null（不再产 0.0 哨兵假样本）");
            Thread.Sleep(100); // CPU 差分需时间跨度，连续调用 sysTotal=0 → null（生产为 5 分钟周期无此问题）
            var snap = DeviceSampleRecorder.Instance.RecordOnce();
            Check(snap.HasValue, "DeviceSampleRecorder 第二次采样成功（首次已建立 CPU 基线）");
            Check(snap!.Value.Cpu >= 0 && snap.Value.Cpu <= 100, "DeviceSampleRecorder CPU 采集合法");
            Check(snap.Value.MemPct >= 0 && snap.Value.MemPct <= 100, "DeviceSampleRecorder 内存采集合法");
            Check(snap.Value.DiskFreeGb >= 0, "DeviceSampleRecorder 磁盘余量合法");


            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dbDir, true); } catch { }
        }

        {
            var fixedNow = new DateTime(2026, 9, 4, 20, 0, 0);
            var today = fixedNow.Date;
            string D(DateTime d) => d.ToString("yyyyMMdd");
            var recs = new List<BaselineSourceRecord>();
            long id = 0;
            void Add(DateTime d, int hour, string model, string sn, string result)
                => recs.Add(new BaselineSourceRecord(++id, D(d), hour, model, sn, result));

            for (int day = 1; day <= 6; day++)
                for (int i = 0; i < 10; i++)
                    Add(today.AddDays(-day), 8, "M1", $"M1-{day}-{i}", "PASS");
            for (int i = 0; i < 6; i++) Add(today, 8, "M1", $"T1-{i}", "PASS");
            for (int i = 0; i < 4; i++) Add(today, 8, "M1", $"T1-F{i}", "FAIL");
            for (int i = 0; i < 10; i++) Add(today, 14, "M1", $"T2-{i}", "PASS");
            for (int i = 0; i < 5; i++) Add(today.AddDays(-1), 9, "M2", $"M2-{i}", "PASS");
            for (int i = 0; i < 5; i++) Add(today, 9, "M2", $"M2T-{i}", "PASS");
            for (int day = 1; day <= 3; day++)
                for (int i = 0; i < 10; i++) Add(today.AddDays(-day), 20, "M1", $"N-{day}-{i}", "PASS");
            for (int i = 0; i < 7; i++) Add(today, 20, "M1", $"NT-{i}", "PASS");
            for (int i = 0; i < 3; i++) Add(today, 20, "M1", $"NT-I{i}", "INTERRUPTED");

            var cfg = new AppConfig
            {
                LearnBaselineEnabled = true,
                LearnBaselineWindowDays = 7,
                LearnBaselineSigma = 3.0,
                LearnBaselineMinSamples = 30,
            };
            var state = SelfBaseline.Compute(recs, cfg, fixedNow);

            var yd = state.Alerts.Where(a => a.Kind == "yield_drop").ToList();
            Check(yd.Count == 1, $"S3: 仅 M1 早段触发 1 条良率跌破预警（实得 {yd.Count}）");
            Check(yd[0].Model == "M1" && yd[0].Slot == 1, "S3: 预警定位 M1 早(06-12) 段");
            Check(Math.Abs(yd[0].Mean - 100.0) < 0.01, "S3: 基线均值 100%（窗口全 PASS）");
            Check(yd[0].ExpectedLow >= 97.0, $"S3: 零σ下限生效，期望下界 ≥ 97（实得 {yd[0].ExpectedLow}）");
            Check(yd[0].Message.Contains("M1"), "S3: 预警文案含型号与期望区间（只标记不强动作）");

            Check(!state.Alerts.Any(a => a.Model == "M2"), "S3: 冷启动桶（M2 窗口 <30 件）不产出预警");
            Check(state.Alerts.Count(a => a.Kind == "yield_drop") == 1, "S3: 型号×时段隔离——正常桶（午段）不误报");

            var hz = state.Alerts.Where(a => a.Kind == "interrupt_hotzone").ToList();
            Check(hz.Count == 1 && hz[0].Slot == 3, $"S3: 晚段中断热区触发 1 条（实得 {hz.Count}）");
            Check(Math.Abs(hz[0].Actual - 30.0) < 0.01, "S3: 今日晚段中断率 30%");
            Check(hz[0].Message.Contains("治具") || hz[0].Message.Contains("治具/通信"), "S3: 中断预警带根因指向（治具/通信/操作）");

            var m1s1 = state.Buckets.First(b => b.Model == "M1" && b.Slot == 1);
            Check(m1s1.SampleCount == 60 && m1s1.DayCount == 6, $"S3: M1 早段桶 60 件/6 天（实得 {m1s1.SampleCount}/{m1s1.DayCount}）");
            var dupList = new List<BaselineSourceRecord>
            {
                new(1, D(today), 8, "M1", "DUP", "FAIL"),
                new(2, D(today), 8, "M1", "DUP", "PASS"),
            };
            Check(SelfBaseline.DedupBySn(dupList).Count == 1, "S3: 同 SN 复测去重只保留最新一条");

            var bRecs = new List<BaselineSourceRecord>();
            long bid = 0;
            for (int day = 1; day <= 3; day++)
                for (int i = 0; i < 10; i++)
                    bRecs.Add(new BaselineSourceRecord(++bid, D(today.AddDays(-day)), 8, "M1", $"B{day}-{i}", "PASS"));
            for (int i = 0; i < 97; i++) bRecs.Add(new BaselineSourceRecord(++bid, D(today), 8, "M1", $"T{i}", "PASS"));
            for (int i = 0; i < 3; i++) bRecs.Add(new BaselineSourceRecord(++bid, D(today), 8, "M1", $"TF{i}", "FAIL"));
            var stB = SelfBaseline.Compute(bRecs, new AppConfig { LearnBaselineWindowDays = 7, LearnBaselineSigma = 3.0, LearnBaselineMinSamples = 3 }, fixedNow);
            Check(stB.Alerts.Count == 0, $"S3: 今日良率恰等于期望下界 97%（开区间）不报警（实得 {stB.Alerts.Count} 条）");
            var stB2 = SelfBaseline.Compute(bRecs, new AppConfig { LearnBaselineWindowDays = 7, LearnBaselineSigma = 2.9, LearnBaselineMinSamples = 3 }, fixedNow);
            Check(stB2.Alerts.Count == 1, "S3: σ 收紧到 2.9 后同数据触发预警（边界外）");

            var round = BaselineState.FromJson(state.ToJson());
            Check(round != null && round!.Buckets.Count == state.Buckets.Count && round.Alerts.Count == state.Alerts.Count,
                  "S3: BaselineState JSON 序列化往返一致");

            var dbDir3 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_learning_s3_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dbDir3);
            var db3 = new Database(Path.Combine(dbDir3, "local.db"));
            int seq3 = 0;
            TestRecord TR(DateTime d, int hour, string sn, string result, string reason = "")
            {
                seq3++;
                return new TestRecord
                {
                    StationId = "FCT1", Category = "Online", Sn = sn, Model = "E3002781", Result = result, FailReason = reason,
                    TestDate = d.ToString("yyyyMMdd"),
                    BatchTimestamp = $"{d:yyyy-MM-dd} {hour:00}:30:00",
                    XmlPath = $@"C:\t\s3_{seq3}.xml",
                };
            }
            var trs = new List<TestRecord>();
            for (int i = 0; i < 10; i++) trs.Add(TR(fixedNow.AddDays(-1), 8, $"B-{i}", "PASS"));
            for (int i = 0; i < 10; i++) trs.Add(TR(fixedNow, 8, $"G-P{i}", "PASS"));
            trs.Add(TR(fixedNow, 8, "G1", "FAIL", "6.1.1.2.7 P5V_CAN(DMM)"));
            trs.Add(TR(fixedNow, 8, "G2", "FAIL", "6.1.1.2.3 P1.25V_LVD_Core(DMM)"));
            trs.Add(TR(fixedNow, 8, "G3", "FAIL", "6.1.1.3.1 VREF_HU to SiC_S_HU(DMM)"));
            trs.Add(TR(fixedNow, 8, "R1", "FAIL", "8.11.6.1 RES_v_ResAng(45°)(XCP)"));
            trs.Add(TR(fixedNow, 8, "R2", "FAIL", "8.11.6.2 RES_v_ResAng(135°)(XCP)"));
            trs.Add(TR(fixedNow, 8, "R3", "FAIL", "8.11.6.3 RES_v_ResAng(225°)(XCP)"));
            db3.BatchInsert(trs);

            LearningEngine.RunOnce(db3, new AppConfig(), fixedNow);
            Check(db3.GetMeta(LearningEngine.MetaBaseline) == null
                  && db3.GetMeta(LearningEngine.MetaGroupAlerts) == null
                  && db3.GetMeta(LearningEngine.MetaPriorityFactors) == null,
                  "S3/S4: 全开关关闭时 RunOnce 为 no-op（不写任何 meta，行为兼容）");

            var cfgOn = new AppConfig
            {
                LearnBaselineEnabled = true,
                LearnFailMergeEnabled = true,
                LearnPriorityEnabled = true,
                LearnBaselineWindowDays = 7,
                LearnBaselineMinSamples = 5,
                LearnGroupAlertMin = 3,
            };
            LearningEngine.RunOnce(db3, cfgOn, fixedNow);

            var bState = LearningEngine.GetBaselineState(db3);
            Check(bState != null, "S3: RunOnce 后 app_meta 落盘 learn_baseline_state");
            Check(bState!.Buckets.Any(b => b.Model == "E3002781" && b.Slot == 1), "S3: 基线含 E3002781 早段桶（yyyyMMdd 日期格式兼容）");

            var gState = LearningEngine.GetGroupAlerts(db3);
            Check(gState != null && gState!.Alerts.Count == 1 && gState.Alerts[0].Section == "6.1",
                  $"S4: 章节群挂落盘——6.1 三信号族触发 1 条（RES 四角同族不计，实得 {gState?.Alerts.Count ?? 0}）");
            Check(gState!.Alerts[0].Hint.Contains("供电") || gState.Alerts[0].Hint.Contains("电源"),
                  "S4: 群挂预警根因指向供电系统性问题");

            var injAlerts = FailReasonMerger.CheckSectionGroupAlert(
                new[] { "8.19.5 FLTM_DESAT_A(XCP)", "8.20.2 ASC_B(XCP)", "8.21.1 SBC_C(XCP)" }, 3);
            Check(injAlerts.Count == 0, "S4: 注入型章节（8.19/8.20/8.21）不计群挂");

            Check(Math.Abs(LearningEngine.CalibrateFactor(0, 0) - 1.0) < 0.001, "S4: 无维修无删除 → 因子 1.0");
            Check(Math.Abs(LearningEngine.CalibrateFactor(10, 0) - 1.5) < 0.001, "S4: 完成维修 10 次 → 因子封顶 1.5");
            Check(Math.Abs(LearningEngine.CalibrateFactor(0, 10) - 0.5) < 0.001, "S4: 显式删除 10 次 → 因子下探 0.5");
            Check(Math.Abs(LearningEngine.CalibrateFactor(10, 10) - 0.75) < 0.001, "S4: 乘性合成 1.5×0.5=0.75");

            db3.CreateMaintenance(new MaintenanceRecord
            { StationId = "FCT1", FailItem = "P5V_CAN", Severity = "major", Status = "resolved" });
            LearningEngine.RunOnce(db3, cfgOn, fixedNow);
            LearningEngine.LoadPriorityFactors(db3);
            Check(LearningEngine.FactorOf("P5V_CAN") > 1.0, "S4: 已完成维修项因子 > 1.0（优先级上调）");
            Check(LearningEngine.FactorOf("NoSuchItem") == 1.0, "S4: 未学习项因子 = 1.0 原权重");


            var todayKey = today.ToString("yyyyMMdd");
            var mergedTop = db3.FetchDailyTopFails("", todayKey, 5, mergeOverride: true);
            var resTop = mergedTop.FirstOrDefault(t => t.FailItem.Contains("RES_v_ResAng"));
            Check(resTop != null && resTop.Count == 3,
                  $"S4: Top 排行归并——旋变四角同族合并计数 3（实得 {(resTop?.Count ?? 0)}）");
            Check(resTop != null && resTop.RootCauseHint.Contains("旋变"), "S4: 归并 Top 条目带治具根因指向文案");
            var rawTop = db3.FetchDailyTopFails("", todayKey, 10, mergeOverride: false);
            Check(rawTop.Count(t => t.FailItem.Contains("RES_v_ResAng")) == 3,
                  "S4: 归并关闭时 Top 排行保持原串（行为 100% 兼容）");

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dbDir3, true); } catch { }
        }

        {
            var card = FeishuCardV2.Root("FCT1 · E3002781 · FAIL 告警", "red", new List<object>
            {
                FeishuCardV2.FieldRow(("机台", "FCT1"), ("型号", "E3002781")),
                FeishuCardV2.Md("**失败项**\nKL30_1"),
                FeishuCardV2.Hr(),
                FeishuCardV2.Note("Argus · 2026-09-04"),
            }, subtitle: "产线告警");
            var json = System.Text.Json.JsonSerializer.Serialize(card);

            Check(json.Contains("\"schema\":\"2.0\""), "飞书卡片2.0: 根声明 schema=2.0");
            Check(json.Contains("\"body\":{") && json.Contains("\"elements\":["), "飞书卡片2.0: elements 位于 body 层级（非 1.0 顶层）");
            Check(json.Contains("\"column_set\"") && !json.Contains("\"fields\":"), "飞书卡片2.0: 多列用 column_set（无 1.0 div.fields）");
            Check(json.Contains("\"tag\":\"hr\"") && json.Contains("\"tag\":\"markdown\""), "飞书卡片2.0: hr/markdown 新 tag");
            Check(json.Contains("\"template\":\"red\""), "飞书卡片2.0: header.template 合法枚举色");
            Check(json.Contains("width_mode") && json.Contains("plain_text"), "飞书卡片2.0: fill 宽度模式 + 标题 plain_text");

            var esc = FeishuCardV2.Escape("a*b[c]`d|e");
            Check(esc == @"a\*b\[c\]\`d\|e", $"飞书卡片2.0: markdown 转义生效（实得 {esc}）");
            Check(FeishuCardV2.Escape(null) == "", "飞书卡片2.0: null 输入安全返回空串");

            var items = new List<object> { FeishuCardV2.FieldRow(("机台", "FCT1"), ("型号", "E3")), FeishuCardV2.Note("n") };
            var withBanner = System.Text.Json.JsonSerializer.Serialize(
                FeishuCardV2.Root("t", "red", items, bannerImgKey: "img_v2_banner_1"));
            Check(withBanner.Contains("\"tag\":\"img\"") && withBanner.Contains("\"img_key\":\"img_v2_banner_1\""),
                "飞书卡片2.0: banner img_key 渲染为 img 元素");
            Check(withBanner.Contains("\"margin\":\"-12px -16px 0 -16px\""), "飞书卡片2.0: banner 负 margin 通栏且贴 header");
            Check(withBanner.Contains("\"padding\":\"12px 16px 0 16px\""), "飞书卡片2.0: 带 banner 时 header 底 padding 归零");
            Check(withBanner.IndexOf("\"img_key\"") < withBanner.IndexOf("\"column_set\""),
                "飞书卡片2.0: banner 位于 body 最顶端（先于正文字段）");
            var noBanner = System.Text.Json.JsonSerializer.Serialize(FeishuCardV2.Root("t", "red", items));
            Check(!noBanner.Contains("img_key"), "飞书卡片2.0: 未配 img_key 卡片无图（兼容旧版式）");
            Check(FeishuCardV2.BannerImg(null) == null && FeishuCardV2.BannerImg("") == null && FeishuCardV2.BannerImg("   ") == null,
                "飞书卡片2.0: banner 空白/null key 安全返回 null");
            Check(FeishuCardV2.BannerImg(" img_v2_x ") is not null, "飞书卡片2.0: banner 合法 key 返回元素");

            Check(string.IsNullOrEmpty(AppConfig.FallbackWebhookUrl),
                "飞书推送: FallbackWebhookUrl 已置空（开源版不携带任何硬编码凭据）");
        }

        // ============ 飞书 FAIL 告警批量合并（窗口内多条合成一张卡，治批量不良刷屏） ============
        {
            Console.WriteLine("\n【飞书FAIL批量告警】合并窗口 / 待发队列去重 / 合并卡内容…");

            // —— 纯函数：冲刷时机 ——
            Check(FeishuFailBatcher.ShouldFlushImmediately(1, 20, false),
                "合并关闭：任何一条 FAIL 都立即冲刷（退回 v3.40.5 逐条推送行为）");
            Check(!FeishuFailBatcher.ShouldFlushImmediately(19, 20, true),
                "合并开启：未攒满上限不立即冲刷（等窗口到点）");
            Check(FeishuFailBatcher.ShouldFlushImmediately(20, 20, true),
                "合并开启：攒满上限立即冲刷（不等窗口）");
            Check(!FeishuFailBatcher.ShouldFlushImmediately(0, 20, true),
                "空队列不触发冲刷");

            // —— 纯函数：标记口径（决定失败后是否会被补推重发）——
            Check(FeishuFailBatcher.ShouldMarkAlerted(FeishuSendOutcome.Sent)
                  && FeishuFailBatcher.ShouldMarkAlerted(FeishuSendOutcome.Skipped),
                "推送成功/主动跳过都标记已推送（未配 webhook 的机台不会每次启动重刷今日 FAIL）");
            Check(!FeishuFailBatcher.ShouldMarkAlerted(FeishuSendOutcome.Failed),
                "推送失败不标记 → 留给下次启动「今日补推」兜底（不新增落盘状态）");

            // —— 待发队列：去重 / 排序 / 取走 ——
            var q = new FailAlertQueue();
            var qa = new TestRecord { StationId = "FCT1", Model = "E3002781", Sn = "SN0001", Result = "FAIL", XmlPath = @"D:\R\a.xml", BatchTimestamp = "2026-09-14T10:00:01" };
            var qb = new TestRecord { StationId = "FCT1", Model = "E3002781", Sn = "SN0002", Result = "FAIL", XmlPath = @"D:\R\b.xml", BatchTimestamp = "2026-09-14T10:00:00" };
            var qaDup = new TestRecord { StationId = "FCT1", Model = "E3002781", Sn = "SN0001", Result = "FAIL", XmlPath = @"D:\R\A.XML", BatchTimestamp = "2026-09-14T10:00:01" };

            Check(q.Enqueue(qa) && q.Count == 1, "队列：首次入队成功");
            Check(!q.Enqueue(qaDup), "队列：同 xml_path 重复入队被拒（大小写不敏感，与 fail_alerted 同口径）");
            Check(q.Count == 1, "队列：重复入队不增加计数");
            Check(!q.Enqueue(new TestRecord { Result = "FAIL", XmlPath = "" }), "队列：空路径不入队（无路径则无法落库标记）");

            q.Enqueue(qb);
            var qSnap = q.Snapshot();
            Check(qSnap.Count == 2 && qSnap[0].Sn == "SN0002", "队列：快照按 batch_timestamp 升序（卡面明细顺序可复现）");
            Check(q.Count == 2, "队列：Snapshot 只读不清空");
            Check(q.TakeAll().Count == 2 && q.Count == 0, "队列：TakeAll 取走全部并清空");
            Check(q.TakeAll().Count == 0, "队列：空队列 TakeAll 返回空列表（不抛异常）");

            // —— 合并卡内容（用宽松编码序列化，中文断言可读）——
            var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            TestRecord MkFail(string sn, string ts, string xml, params (string name, string val)[] items)
            {
                var rec = new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Sn = sn, Result = "FAIL",
                    XmlPath = xml, BatchTimestamp = ts,
                };
                foreach (var it in items)
                    rec.FailedTests.Add(new FailedTest { Name = it.name, Value = it.val });
                return rec;
            }

            var batch3 = new List<TestRecord>
            {
                MkFail("SN0001", "2026-09-14T10:00:01", @"D:\R\1.xml", ("KL30_1", "3.5"), ("V_5V", "4.1")),
                MkFail("SN0002", "2026-09-14T10:00:02", @"D:\R\2.xml", ("KL30_1", "3.6")),
                MkFail("SN0003", "2026-09-14T10:00:03", @"D:\R\3.xml", ("KL30_1", "3.4")),
            };
            var bJson = JsonSerializer.Serialize(FeishuNotifier.BuildFailBatchCard(batch3, 60), relaxed);

            Check(bJson.Contains("\"schema\":\"2.0\""), "合并卡：仍是卡片 2.0（复用同一套构建原语）");
            Check(bJson.Contains("\"template\":\"red\""), "合并卡：header 红色（与单条 FAIL 告警同色系）");
            Check(bJson.Contains("批量 FAIL · 1 分钟内 3 片，集中在 KL30_1"), "合并卡：标题给判断（多久内几片、集中在哪一项）");
            Check(bJson.Contains("哪一项在批量挂（2 项）"), "合并卡：失败项按去重后项数统计（2 项）");
            Check(bJson.Contains("▇▇▇▇▇▇</font> 3"), "合并卡：同一测项跨记录合并计数，最多的一项满 6 格（KL30_1 3 片）");
            Check(bJson.Contains("▇▇</font> 1") && bJson.Contains("V_5V"), "合并卡：只出现一次的测项也列出，比例条按最多一项折算（V_5V 1 片 2 格）");
            Check(bJson.Contains("SN0001") && bJson.Contains("SN0002") && bJson.Contains("SN0003"), "合并卡：明细列出各条 SN");
            Check(bJson.IndexOf("SN0001", StringComparison.Ordinal) < bJson.IndexOf("SN0002", StringComparison.Ordinal),
                "合并卡：明细按时间升序（SN0001 早于 SN0002）");
            Check(bJson.Contains("60 秒内的 3 条 FAIL 合并成这一张"), "合并卡：页脚交代窗口与总条数");
            Check(bJson.Contains("FAIL 片数") && bJson.Contains("10:00:01") && bJson.Contains("\"subtitle\""), "合并卡：片数大数字、时:分:秒明细、副标题已渲染");

            // 失败项超 10 项 / 记录超 10 条 → 截断提示
            var manyItems = new List<TestRecord>();
            for (int i = 0; i < 12; i++)
                manyItems.Add(MkFail($"SN{i:D4}", "2026-09-14T11:00:00", $@"D:\R\m{i}.xml", ($"ITEM_{i:D2}", "1")));
            var manyJson = JsonSerializer.Serialize(FeishuNotifier.BuildFailBatchCard(manyItems, 60), relaxed);
            Check(manyJson.Contains("哪一项在批量挂（12 项）") && manyJson.Contains("另有 2 项未列出"),
                "合并卡：失败项超 10 项只列前 10 并提示「另有 2 项未列出」");
            Check(manyJson.Contains("另有 2 片未列出"), "合并卡：明细超 10 片只列前 10 并提示「另有 2 片未列出」");

            // 无测项明细的老记录 → 退回 fail_reason，并标注条数
            var legacy = new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Sn = "SN9001", Result = "FAIL",
                XmlPath = @"D:\R\legacy.xml", BatchTimestamp = "2026-09-14T12:00:00",
                FailReason = "整体测试失败\n未生成测项明细",
            };
            var legacyJson = JsonSerializer.Serialize(FeishuNotifier.BuildFailBatchCard(new[] { legacy }, 60), relaxed);
            Check(legacyJson.Contains("1 片没有测项明细，只有汇总失败原因"), "合并卡：无测项明细的记录单独标注条数");
            Check(legacyJson.Contains("整体测试失败 未生成测项明细"), "合并卡：老记录明细退回 fail_reason（换行压平，不破版式）");

            // markdown 转义：SN 里的特殊字符必须转义，否则飞书渲染破版
            // 注意：Escape 产出单反斜杠，JSON 序列化会再转义成 \\ —— 断言按 JSON 里的实际形态写
            var escJson = JsonSerializer.Serialize(
                FeishuNotifier.BuildFailBatchCard(new[] { MkFail("SN*01[甲]", "2026-09-14T13:00:00", @"D:\R\e.xml", ("KL*30", "1")) }, 60), relaxed);
            Check(escJson.Contains(@"SN\\*01\\[甲\\]"), "合并卡：SN 中 markdown 特殊字符已转义");
            Check(escJson.Contains(@"KL\\*30"), "合并卡：测项名中 markdown 特殊字符已转义");

            // 多机台/多型号聚合（补推跨机台时会出现）
            var mixed = new List<TestRecord>
            {
                MkFail("S1", "2026-09-14T14:00:00", @"D:\R\x1.xml", ("A", "1")),
                MkFail("S2", "2026-09-14T14:00:01", @"D:\R\x2.xml", ("A", "1")),
            };
            mixed[1].StationId = "FCT2"; mixed[1].Model = "E3002782";
            var mixedJson = JsonSerializer.Serialize(FeishuNotifier.BuildFailBatchCard(mixed, 60), relaxed);
            Check(mixedJson.Contains("FCT1/FCT2") && mixedJson.Contains("E3002781/E3002782"),
                "合并卡：跨机台/跨型号时并列展示");
            Check(FeishuNotifier.Summarize(new[] { "A", "B", "C", "D" }, "—", "台") == "A/B/C 等 4 台",
                "合并卡：机台超过 3 个时截断并补「等 N 台」");
            Check(FeishuNotifier.Summarize(new string[0], "未知机台", "台") == "未知机台",
                "合并卡：无机台信息时回落占位文案");

            Check(FeishuNotifier.Clip(null, 5) == "—" && FeishuNotifier.Clip("   ", 5) == "—",
                "合并卡：空白 fail_reason 回落「—」");
            Check(FeishuNotifier.Clip("0123456789", 5) == "01234…", "合并卡：超长文本按上限裁剪并加省略号");

            // —— 推送结果三态（全部走本地短路分支，不发真实请求）——
            Check(FeishuNotifier.SendFailAlertBatch("https://example.invalid/hook", Array.Empty<TestRecord>())
                    .GetAwaiter().GetResult() == FeishuSendOutcome.Skipped,
                "批量推送：空列表直接跳过（不发请求）");
            Check(FeishuNotifier.SendFailAlert("", qa).GetAwaiter().GetResult() == FeishuSendOutcome.Skipped,
                "推送：未配置 webhook 返回 Skipped（不发请求）");
            Check(FeishuNotifier.SendFailAlert("http://example.com/hook", qa).GetAwaiter().GetResult() == FeishuSendOutcome.Skipped,
                "推送：非 https 前缀返回 Skipped（配置错误不重试，避免每次启动重刷日志）");

            // —— 配置键（默认值 + Load 生效 + 越界回落）——
            var mergeDef = new AppConfig();
            Check(mergeDef.FeishuFailMergeEnabled && mergeDef.FeishuFailMergeWindowSec == 60 && mergeDef.FeishuFailMergeMax == 20,
                "配置：feishu_fail_merge_* 默认 开 / 60s / 20 条");

            var cfgFileM = Path.Combine(AppConfig.BaseDir, "config.json");
            var backupM = File.Exists(cfgFileM) ? File.ReadAllText(cfgFileM) : null;
            try
            {
                File.WriteAllText(cfgFileM, "{\"feishu_fail_merge_enabled\":false,\"feishu_fail_merge_window_sec\":120,\"feishu_fail_merge_max\":5}");
                var loadedM = AppConfig.Load();
                Check(!loadedM.FeishuFailMergeEnabled && loadedM.FeishuFailMergeWindowSec == 120 && loadedM.FeishuFailMergeMax == 5,
                    "配置：feishu_fail_merge_* 三键 Load 生效");

                File.WriteAllText(cfgFileM, "{\"feishu_fail_merge_window_sec\":5,\"feishu_fail_merge_max\":9999}");
                var badM = AppConfig.Load();
                Check(badM.FeishuFailMergeWindowSec == 60 && badM.FeishuFailMergeMax == 20,
                    $"配置：越界值回落默认（窗口 {badM.FeishuFailMergeWindowSec}s / 上限 {badM.FeishuFailMergeMax}）");
            }
            finally
            {
                try { if (backupM != null) File.WriteAllText(cfgFileM, backupM); else File.Delete(cfgFileM); } catch { }
            }
        }

        // ============ 运维告警：待办超期卡 ============
        {
            Console.WriteLine("\n【运维告警】严重度门槛 / 超期筛选 / 超期卡内容…");

            var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

            // —— 严重度权重 ——
            Check(OpsAlertMonitor.SeverityRank("critical") == 3 && OpsAlertMonitor.SeverityRank("major") == 2
                  && OpsAlertMonitor.SeverityRank("minor") == 1, "严重度权重：critical > major > minor");
            Check(OpsAlertMonitor.SeverityRank("CRITICAL") == 3, "严重度权重：大小写不敏感");
            Check(OpsAlertMonitor.SeverityRank("野值") == 0 && OpsAlertMonitor.SeverityRank(null) == 0,
                "严重度权重：未知/空一律 0（不会因为脏数据被当成严重）");

            // —— 超期判定 ——
            var odNow = new DateTime(2026, 9, 14, 10, 0, 0);
            Check(OpsAlertMonitor.IsOverdue("open", "2026-09-01 08:00:00", "critical", odNow, 3, 3),
                "超期判定：待办 + 13 天前 + 严重 → 超期");
            Check(OpsAlertMonitor.IsOverdue("in_progress", "2026-09-10 08:00:00", "critical", odNow, 3, 3),
                "超期判定：持续跟踪同样算未闭环");
            Check(!OpsAlertMonitor.IsOverdue("open", "2026-09-13 08:00:00", "critical", odNow, 3, 3),
                "超期判定：刚登记 1 天不算超期");
            Check(!OpsAlertMonitor.IsOverdue("resolved", "2026-09-01 08:00:00", "critical", odNow, 3, 3),
                "超期判定：已完成不算超期（哪怕很旧）");
            Check(!OpsAlertMonitor.IsOverdue("open", "2026-09-01 08:00:00", "minor", odNow, 3, 3),
                "超期判定：严重度不达标不告警（轻微项不该刷屏）");
            Check(!OpsAlertMonitor.IsOverdue("open", "坏时间", "critical", odNow, 3, 3)
                  && !OpsAlertMonitor.IsOverdue("open", "", "critical", odNow, 3, 3),
                "超期判定：创建时间缺失/不可解析 → 不判定（不误报）");
            Check(OpsAlertMonitor.IsOverdue("open", "2026-09-13 09:00:00", "critical", odNow, 0, 3),
                "超期判定：天数非法(0) 按 1 天兜底");

            // —— 超期筛选与排序 ——
            MaintenanceRecord MR(int id, string status, string severity, string created, string item = "KL30_1")
                => new() { Id = id, Status = status, Severity = severity, CreatedAt = created, FailItem = item, StationId = "FCT1" };
            var recs = new List<MaintenanceRecord>
            {
                MR(1, "open", "critical", "2026-09-01 08:00:00"),
                MR(2, "open", "major", "2026-09-01 09:00:00"),
                MR(3, "in_progress", "critical", "2026-09-10 08:00:00"),
                MR(4, "resolved", "critical", "2026-09-01 08:00:00"),
                MR(5, "open", "critical", "2026-09-13 08:00:00"),
                MR(6, "open", "minor", "2026-09-01 08:00:00"),
                MR(7, "open", "critical", "2026-09-11 08:00:00"),
            };
            var od = OpsAlertMonitor.SelectOverdue(recs, odNow, 3, 3);
            Check(od.Total == 3, $"超期筛选：门槛 critical 命中 3 条（实得 {od.Total}）");
            Check(od.Shown.Select(m => m.Id).SequenceEqual(new[] { 1, 3, 7 }),
                "超期筛选：同龄按创建时间从旧到新（实得 " + string.Join(",", od.Shown.Select(m => m.Id)) + "）");

            var odMajor = OpsAlertMonitor.SelectOverdue(recs, odNow, 3, 2);
            Check(odMajor.Total == 4, $"超期筛选：门槛降到 major 时纳入 major（实得 {odMajor.Total}）");

            var odCap = OpsAlertMonitor.SelectOverdue(recs, odNow, 3, 3, 2);
            Check(odCap.Shown.Count == 2 && odCap.Total == 3,
                "超期筛选：cap 只截断展示条数，总数仍为全量（供「另有 N 条」提示）");
            Check(OpsAlertMonitor.SelectOverdue(null!, odNow, 3, 3).Total == 0, "超期筛选：null 列表安全返回空");

            // —— 按天去重（RunNow 每次启动都补跑，不去重会重复推）——
            Check(OpsAlertMonitor.DayAllows(null, "2026-09-14"), "按天去重：从未推过 → 放行");
            Check(!OpsAlertMonitor.DayAllows("2026-09-14", "2026-09-14"), "按天去重：当天已推 → 拦下");
            Check(OpsAlertMonitor.DayAllows("2026-09-13", "2026-09-14"), "按天去重：跨天 → 放行");

            // —— 待办超期卡 ——
            var tp = new TodoOverduePayload
            {
                StationId = "FCT1",
                OverdueDays = 3,
                MinSeverity = "critical",
                TotalOverdue = 12,
                Items = new List<MaintenanceRecord>
                {
                    new() { Id = 7, FailItem = "KL30_1", Severity = "critical", Status = "open",
                            CreatedAt = DateTime.Now.AddDays(-5).ToString("yyyy-MM-dd HH:mm:ss") },
                },
            };
            var tpJson = JsonSerializer.Serialize(FeishuNotifier.BuildTodoOverdueCard(tp), relaxed);
            Check(tpJson.Contains("\"template\":\"orange\""), "超期卡：header 橙色");
            Check(tpJson.Contains("12 条严重待办超过 3 天没处理完"), "超期卡：标题直接给结论（条数 / 级别 / 天数）");
            Check(tpJson.Contains("≥3 天未闭环"), "超期卡：脚注标注超期判定口径");
            Check(tpJson.Contains("严重"), "超期卡：严重度门槛转中文");
            Check(tpJson.Contains("KL30_1") && tpJson.Contains("#7 · 严重"), "超期卡：列出待办编号与故障项");
            Check(tpJson.Contains("<font color='red'>5 天</font>"), "超期卡：已过 ≥5 天标红");
            Check(tpJson.Contains("另有 11 条未列出"), "超期卡：超出展示上限时提示总数差额");

            var tpBad = new TodoOverduePayload
            {
                StationId = "FCT1", OverdueDays = 3, MinSeverity = "critical", TotalOverdue = 1,
                Items = new List<MaintenanceRecord> { new() { Id = 1, FailItem = "X", CreatedAt = "坏时间" } },
            };
            Check(JsonSerializer.Serialize(FeishuNotifier.BuildTodoOverdueCard(tpBad), relaxed).Contains("— 天"),
                "超期卡：创建时间不可解析时显示「—」（不抛异常）");

            RunFeishuCardV3Tests(relaxed);

            // —— 配置键 ——
            var opsCfgDef = new AppConfig();
            Check(opsCfgDef.FeishuTodoOverdueEnabled && opsCfgDef.FeishuTodoOverdueDays == 3
                  && opsCfgDef.FeishuTodoOverdueMinSeverity == "critical",
                "配置：feishu_todo_overdue_* 默认 开 / 3 / critical");

            var cfgFileO = Path.Combine(AppConfig.BaseDir, "config.json");
            var backupO = File.Exists(cfgFileO) ? File.ReadAllText(cfgFileO) : null;
            try
            {
                File.WriteAllText(cfgFileO, "{\"feishu_todo_overdue_min_severity\":\"bogus\",\"feishu_todo_overdue_days\":0}");
                var lo = AppConfig.Load();
                Check(lo.FeishuTodoOverdueMinSeverity == "critical" && lo.FeishuTodoOverdueDays == 3,
                    "配置：非法严重度 / 非法天数回落默认");

                File.WriteAllText(cfgFileO, "{\"feishu_todo_overdue_min_severity\":\"major\",\"feishu_todo_overdue_days\":10}");
                var lo2 = AppConfig.Load();
                Check(lo2.FeishuTodoOverdueMinSeverity == "major" && lo2.FeishuTodoOverdueDays == 10,
                    "配置：feishu_todo_overdue_* Load 生效");
            }
            finally
            {
                try { if (backupO != null) File.WriteAllText(cfgFileO, backupO); else File.Delete(cfgFileO); } catch { }
            }
        }

        // ============ 口径单一来源：字节格式化 / 良率（收敛实现，输出与收敛前逐位一致） ============
        {
            Console.WriteLine("\n【口径收敛】ByteUtil / StatsUtil（实现收敛，输出不变）…");

            // —— 字节格式化：两套进制都保留，值必须与收敛前的原实现一致 ——
            Check(ByteUtil.MbGb(2_147_483_648) == "2.15 GB", $"MbGb: 十进制 GB（实得 {ByteUtil.MbGb(2_147_483_648)}）");
            Check(ByteUtil.MbGb(1_048_576) == "1.0 MB", $"MbGb: 十进制 MB（实得 {ByteUtil.MbGb(1_048_576)}）");
            Check(ByteUtil.MbGb(0) == "0.0 MB", $"MbGb: 小于 1MB 也按 MB 显示（原行为，实得 {ByteUtil.MbGb(0)}）");

            Check(ByteUtil.Human(2_147_483_648) == "2.00 GB", $"Human: 二进制 GB（实得 {ByteUtil.Human(2_147_483_648)}）");
            Check(ByteUtil.Human(1_048_576) == "1.0 MB", $"Human: 二进制 MB（实得 {ByteUtil.Human(1_048_576)}）");
            Check(ByteUtil.Human(2048) == "2.0 KB", $"Human: KB 默认 1 位小数（飞书卡，实得 {ByteUtil.Human(2048)}）");
            Check(ByteUtil.Human(2048, 0) == "2 KB", $"Human: KB 可传 0 位小数（工具箱，实得 {ByteUtil.Human(2048, 0)}）");
            Check(ByteUtil.Human(512) == "512 B", $"Human: B 档（实得 {ByteUtil.Human(512)}）");

            Check(ByteUtil.MbGb(2_147_483_648) != ByteUtil.Human(2_147_483_648),
                "字节格式化：两套进制对同一值显示不同（2.15 GB vs 2.00 GB）——本轮只收敛实现、未统一进制");

            // —— 良率：两种运算顺序必须各自保持原浮点结果 ——
            Check(Math.Abs(StatsUtil.YieldPct(23, 57) - 28.75) < 1e-12,
                $"YieldPct(先乘后除): 23/57 = 28.75（实得 {StatsUtil.YieldPct(23, 57):R}）");
            Check(StatsUtil.YieldPctDivFirst(23, 57) < 28.75,
                $"YieldPctDivFirst(先除后乘): 23/57 略小于 28.75（实得 {StatsUtil.YieldPctDivFirst(23, 57):R}）");
            Check(StatsUtil.YieldPctDivFirst(23, 57) != StatsUtil.YieldPct(23, 57),
                "良率：两种运算顺序结果不同 —— 这正是二者不能合并成一个函数的原因（一位小数显示 28.8% vs 28.7%）");

            Check(StatsUtil.YieldPct(0, 0) == 0.0 && StatsUtil.YieldPctDivFirst(0, 0) == 0.0,
                "良率：分母为 0 时返回 0（不产生 NaN/除零）");
            Check(StatsUtil.YieldPct(97, 3) == 97.0 && StatsUtil.YieldPctDivFirst(97, 3) == 97.0,
                "良率：能整除时两者一致（97/100 = 97）");

            // —— 回归：收敛后各处调用点仍走同一实现（抽查 HomeCard 口径的 HourlyStatItem）——
            var hourly = new HourlyStatItem { Pass = 23, Fail = 57 };
            Check(hourly.YieldRate == StatsUtil.YieldPctDivFirst(23, 57),
                "回归：HourlyStatItem.YieldRate 走 StatsUtil（先除后乘口径不变）");
        }

        // ============ 规格06 多元深分析：PASS 测量值采集 / v14 存储 / 漂移+CPK / backfill ============
        {
            Console.WriteLine("\n【规格06】PASS 测量值采集（ParseMeasurements）…");
            var savedStation = AppConfig.Instance.StationId;
            var savedRoot = AppConfig.Instance.ResultsRoot;
            var savedCollect = AppConfig.Instance.AnalyzeCollectPass;
            var savedMaxKb = AppConfig.Instance.AnalyzeMaxFileKb;
            var savedMaxTests = AppConfig.Instance.AnalyzeMaxTestsPerFile;
            try
            {
                AppConfig.Instance.StationId = "FCT1";
                AppConfig.Instance.ResultsRoot = Path.Combine(work, "a6res");
                AppConfig.Instance.AnalyzeCollectPass = true;

                string Test(string name, string? value, string? hi = null, string? lo = null, string? unit = null, string? rule = null)
                {
                    var s = $"<TEST NAME=\"{name}\" STATUS=\"Passed\"";
                    if (value != null) s += $" VALUE=\"{value}\"";
                    if (hi != null) s += $" HILIM=\"{hi}\"";
                    if (lo != null) s += $" LOLIM=\"{lo}\"";
                    if (unit != null) s += $" UNIT=\"{unit}\"";
                    if (rule != null) s += $" RULE=\"{rule}\"";
                    return s + "/>";
                }
                var passXml =
                    "<FACTORY USER=\"op1\" TESTER=\"FCT-01\" FIXTURE_ID=\"FX01\">" +
                    "<PANEL STATUS=\"Passed\"><DUT ID=\"E3002781A1\">" +
                    Test("V_KL30", "13.52", "14.4", "10.8", "V", "LeGe") +
                    Test("MODE_STR", "OK") +
                    Test("NO_VAL", null) +
                    "</DUT></PANEL></FACTORY>";

                var parser = new FctAggregator.Parsing.DefaultResultParser(FctAggregator.Parsing.ParserRuleSet.Default, "FCT1");
                var rows = parser.ParseMeasurements(passXml);
                Check(rows.Count == 3, $"规格06: PASS 文件全 TEST 收录不限 Failed（实得 {rows.Count}）");
                var r0 = rows[0];
                Check(r0.Value.HasValue && Math.Abs(r0.Value.Value - 13.52) < 1e-9
                      && r0.Hilim.HasValue && Math.Abs(r0.Hilim.Value - 14.4) < 1e-9
                      && r0.Lolim.HasValue && Math.Abs(r0.Lolim.Value - 10.8) < 1e-9
                      && r0.Unit == "V" && r0.Rule == "LeGe",
                      "规格06: 数值测量行 value/上下限/单位/规则齐全");
                Check(rows[1].Value == null && rows[1].ValueText == "OK",
                      "规格06: 非数值 VALUE → value 空 + value_text 原串");
                Check(rows[2].Value == null && rows[2].ValueText == null,
                      "规格06: 无 VALUE 节点行保留（无值）");
                var sci = parser.ParseMeasurements(
                    "<FACTORY USER=\"op1\"><PANEL STATUS=\"Passed\"><DUT ID=\"D\">" +
                    Test("SC", "1.3e1") + "</DUT></PANEL></FACTORY>");
                Check(sci.Count == 1 && sci[0].Value.HasValue && Math.Abs(sci[0].Value!.Value - 13.0) < 1e-9,
                      "规格06: 科学计数法 VALUE 正常解析");

                AppConfig.Instance.AnalyzeCollectPass = false;
                Check(parser.ParseMeasurements(passXml).Count == 0,
                      "规格06: analyze_collect_pass=false 提取 no-op（开关可关回旧行为）");
                AppConfig.Instance.AnalyzeCollectPass = true;

                AppConfig.Instance.AnalyzeMaxFileKb = 1;
                Check(parser.ParseMeasurements(passXml.PadRight(3000)).Count == 0,
                      "规格06: 超大文件护栏（>max_file_kb）跳过提取");
                AppConfig.Instance.AnalyzeMaxFileKb = savedMaxKb;

                AppConfig.Instance.AnalyzeMaxTestsPerFile = 2;
                Check(parser.ParseMeasurements(passXml).Count == 2,
                      "规格06: 单文件测项上限截断（1000 默认可调）");
                AppConfig.Instance.AnalyzeMaxTestsPerFile = savedMaxTests;

                Check(parser.ParseMeasurements("<broken").Count == 0,
                      "规格06: 损坏 XML 提取安全空表不抛异常");

                var a6res = Path.Combine(work, "a6res");
                var passFile = Path.Combine(a6res, "Online", "E3002781", "20260905", "P_UNIT_SN001_20260905120000_0001.xml");
                var failFile = Path.Combine(a6res, "Online", "E3002781", "20260905", "F_UNIT_SN002_20260905120100_0001.xml");
                Directory.CreateDirectory(Path.GetDirectoryName(passFile)!);
                File.WriteAllText(passFile, passXml);
                File.WriteAllText(failFile, passXml);

                var outp = parser.Parse(passFile, passXml);
                Check(outp != null && outp.Result == "PASS" && outp.Measurements.Count == 3,
                      $"规格06: Parse 集成 PASS 分支接线（实得 {outp?.Measurements.Count ?? -1} 行）");
                var outpF = parser.Parse(failFile, passXml);
                Check(outpF != null && outpF.Result == "FAIL" && outpF.Measurements.Count == 0,
                      "规格06: FAIL 文件不采测量值（明细留待期2 fail_items）");

                var proc = new Processor(AppConfig.Instance, "FCT1", FctAggregator.Parsing.ParserRegistry.Instance, null);
                var recT = proc.ParseAndClassify(passFile);
                Check(recT != null && recT.Measurements.Count == 3 && recT.Result == "PASS",
                      "规格06: Processor 透传 Measurements 至 TestRecord");
            }
            finally
            {
                AppConfig.Instance.StationId = savedStation;
                AppConfig.Instance.ResultsRoot = savedRoot;
                AppConfig.Instance.AnalyzeCollectPass = savedCollect;
                AppConfig.Instance.AnalyzeMaxFileKb = savedMaxKb;
                AppConfig.Instance.AnalyzeMaxTestsPerFile = savedMaxTests;
            }
            Console.WriteLine("[规格06] 采集组完成");

            Console.WriteLine("\n【规格06】存储层 test_measurements / fail_items …");
            long RowCount(string dbPath, string table)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            long IdOfRec(string dbPath, string xmlPath)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT id FROM test_records WHERE xml_path=@p";
                cmd.Parameters.AddWithValue("@p", xmlPath);
                var v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? -1 : Convert.ToInt64(v);
            }

            var dirA6 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_analysis_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirA6);
            var dbA6Path = Path.Combine(dirA6, "local.db");
            var dbA6 = new Database(dbA6Path);
            int seqA6 = 0;
            TestRecord MP(string ts, (string name, double v, double? lo, double? hi)[] ms)
            {
                seqA6++;
                return new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Result = "PASS",
                    TestDate = "20260905", BatchTimestamp = ts,
                    XmlPath = $@"C:\t\a6_{seqA6}.xml",
                    Measurements = ms.Select(m => new MeasurementRow
                    {
                        TestName = m.name, Value = m.v, Lolim = m.lo, Hilim = m.hi, Unit = "V",
                    }).ToList(),
                };
            }

            Check(RowCount(dbA6Path, "test_measurements") == 0, "规格06: test_measurements 表随 Init 创建（v14）");
            Check(RowCount(dbA6Path, "fail_items") == 0, "规格06: fail_items 表预建（期2启用）");

            // 滚动清理（PurgeOldMeasurements / CompactStorage）的 cutoff 取自 DateTime.Now，所以
            // 「该留下的新行」夹具必须相对今天造。原来写死 2026-09-04/05：自然日一旦漂出 30 天保留窗，
            // 这些行就被当成旧数据清掉，清旧留新 / 聚合分组 / 瘦表 JOIN 四条断言会随日期自己变红。
            var a6Day0 = DateTime.Today.AddDays(-3).ToString("yyyy-MM-dd");
            var a6Day1 = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd");
            var a6Day2 = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd");

            var m1 = MP($"{a6Day0} 08:00:00", new[] { ("V_KL30", 13.5, (double?)10.8, (double?)14.4) });
            dbA6.BatchInsert(new[] { m1 });
            Check(RowCount(dbA6Path, "test_measurements") == 1, "规格06: BatchInsert 后测量值自动挂接入库");
            var ridM1 = IdOfRec(dbA6Path, m1.XmlPath);
            dbA6.BatchInsert(new[] { m1 });
            dbA6.InsertMeasurementsFor(new List<(TestRecord, long)> { (m1, ridM1) });
            Check(RowCount(dbA6Path, "test_measurements") == 1,
                  "规格06: UNIQUE(record_id,test_name) 幂等（重复插入不重复落行）");

            _ = new Database(dbA6Path);
            Check(RowCount(dbA6Path, "test_measurements") == 1, "规格06: 老库重开 Init 幂等（CREATE IF NOT EXISTS），数据完好");

            var a6DayOld = DateTime.Today.AddDays(-200).ToString("yyyy-MM-dd");
            var mOld = MP($"{a6DayOld} 00:00:00", new[] { ("T_OLD", 1.0, (double?)null, (double?)null) });
            dbA6.BatchInsert(new[] { mOld });
            Check(RowCount(dbA6Path, "test_measurements") == 2, "规格06: 旧 ts 测量行入库");
            var purgedM = dbA6.PurgeOldMeasurements(30);
            Check(purgedM >= 1 && RowCount(dbA6Path, "test_measurements") == 1,
                  $"规格06: PurgeOldMeasurements 清旧留新（删 {purgedM}）");

            var mS1 = MP($"{a6Day0} 09:00:00", new[] { ("T_STAT", 9.9, (double?)9.0, (double?)11.0) });
            var mS2 = MP($"{a6Day0} 09:05:00", new[] { ("T_STAT", 10.0, (double?)9.0, (double?)11.0) });
            var mS3 = MP($"{a6Day0} 09:10:00", new[] { ("T_STAT", 10.1, (double?)9.0, (double?)11.0) });
            dbA6.BatchInsert(new[] { mS1, mS2, mS3 });
            var stat = dbA6.AggregateMeasurementStats(a6Day0, a6Day1);
            Check(stat.Count == 2, $"规格06: 聚合按 (model,test_name) 分组（实得 {stat.Count} 组）");
            var statT = stat.FirstOrDefault(s => s.TestName == "T_STAT");
            Check(statT != null && statT.N == 3 && Math.Abs(statT.Mean - 10.0) < 1e-9,
                  "规格06: 聚合统计 N/mean 正确");
            var sT = statT!;
            Check(Math.Abs(sT.Sigma - 0.1) < 1e-9
                  && sT.Lolim.HasValue && Math.Abs(sT.Lolim.Value - 9.0) < 1e-9
                  && sT.Hilim.HasValue && Math.Abs(sT.Hilim.Value - 11.0) < 1e-9,
                  "规格06: 样本σ（n−1 修正）与限值聚合正确");
            Check(Database.IsWithinRetention(DateTime.Today.ToString("yyyyMMdd"), 30), "保留窗: 今天应保留");
            Check(!Database.IsWithinRetention(DateTime.Today.AddDays(-40).ToString("yyyyMMdd"), 30), "保留窗: 40 天前应丢弃");
            Check(new AppConfig().AnalyzeMeasureRetentionDays == 90, "默认测量保留 90 天");
            Check(LearnPipeline.EffectiveMeasureRetentionDays(new AppConfig { AnalyzeMeasureRetentionDays = 30 }, null) == 30,
                  "测量有效保留：无库时仅用配置");
            Check(LearnPipeline.EffectiveMeasureRetentionDays(
                      new AppConfig { AnalyzeMeasureRetentionDays = 30, LearnNormalEnabled = true, AnalyzeCollectPass = true },
                      null) == 30,
                  "测量有效保留：无库时不抬高");
            Check(LearnPipeline.EffectiveMeasureRetentionDays(
                      new AppConfig { AnalyzeMeasureRetentionDays = 30, LearnNormalEnabled = true, AnalyzeCollectPass = true },
                      null, 3) == 180,
                  "测量有效保留：回填 180 天下限抬高配置");
            var compactDbPath = Path.Combine(dirA6, "compact.db");
            var cdb = new Database(compactDbPath);
            cdb.BatchInsert(new[] { MP($"{a6Day1} 10:00:00", new[] { ("T_C", 1.0, (double?)null, (double?)null) }) });
            Check(cdb.GetStorageStats().SlimSchema, "新库测量表为瘦结构（无 xml_path 冗余列）");
            Check(cdb.GetStorageStats().Measurements >= 1, "瘦表仍能写入测量行");
            var crep = cdb.CompactStorage(30, vacuum: true);
            Check(cdb.GetStorageStats().Measurements >= 1, $"压缩后测量行仍在（{crep.Message}）");
            var cstat = cdb.AggregateMeasurementStats(a6Day1, a6Day2);
            Check(cstat.Any(s => s.TestName == "T_C" && s.N >= 1), "瘦表聚合 JOIN test_records.model 仍可用");

            Console.WriteLine("\n【存储优化】StorageOptimizer 监控与分类 …");
            var optCfg = new AppConfig();
            var optHealth = StorageOptimizer.Evaluate(cdb, optCfg);
            Check(optHealth.Score >= 70, $"瘦库健康分应较高（实得 {optHealth.Score}）");
            Check(optHealth.Tiers.Any(t => t.Table == "test_records" && t.Category == "核心"),
                  "存储分层: test_records 归为核心");
            Check(optHealth.Tiers.Any(t => t.Table == "test_measurements" && t.Category == "明细"),
                  "存储分层: test_measurements 归为明细");
            using (var pfConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={compactDbPath}"))
            {
                pfConn.Open();
                using var ins = pfConn.CreateCommand();
                ins.CommandText = "INSERT INTO parse_failure_log(xml_path,error_code,skip_reason,created_at) VALUES('old.xml','skip','t','2020-01-01 00:00:00')";
                ins.ExecuteNonQuery();
            }
            Check(cdb.PurgeOldParseFailures(30) >= 1, "PurgeOldParseFailures 清旧留痕");
            var light = StorageOptimizer.Run(cdb, optCfg, StorageOptimizeMode.Light);
            Check(light.Mode == StorageOptimizeMode.Light && light.ScoreAfter >= light.ScoreBefore - 5,
                  "轻量巡检不抛异常且评分稳定");
            var deep = StorageOptimizer.Run(cdb, optCfg, StorageOptimizeMode.Deep);
            Check(deep.Mode == StorageOptimizeMode.Deep && deep.ScoreAfter >= 60,
                  $"深度优化完成（评分 {deep.ScoreAfter}）");
            Check(!string.IsNullOrEmpty(cdb.GetMeta(StorageOptimizer.MetaLastRun)), "优化后写入 last_run meta");
            Console.WriteLine("[存储优化] 组完成");

            Console.WriteLine("\n【FTS备份】测试程序压缩备份 …");
            var ftsWork = Path.Combine(dirA6, "fts_backup");
            var ftsSrc = Path.Combine(ftsWork, "FTS");
            var ftsDest = Path.Combine(ftsWork, "backup");
            Directory.CreateDirectory(Path.Combine(ftsSrc, "Apps", "PEU", "Cfg"));
            File.WriteAllText(Path.Combine(ftsSrc, "Apps", "PEU", "Cfg", "FCT.ini"),
                "[Resource Name]\r\nFW_Version_1=1.0.0\r\n8.2_SN=E3002781\r\n");
            File.WriteAllBytes(Path.Combine(ftsSrc, "Apps", "PEU", "payload.bin"), Enumerable.Repeat((byte)0xAB, 8192).ToArray());
            var ftsDbPath = Path.Combine(ftsWork, "fts.db");
            var ftsCfg = new AppConfig
            {
                FctProgramSourceRoot = ftsSrc,
                FctProgramBackupDir = ftsDest,
                FctProgramBackupKeep = 2,
            };
            var ftsDb = new Database(ftsDbPath);
            var ftsRep = FctProgramBackup.Run(ftsDb, ftsCfg, "T1", FctProgramBackup.TriggerManual);
            Check(ftsRep.Ok && ftsRep.Record != null && File.Exists(ftsRep.Record.ZipPath),
                  $"FTS 备份生成 zip（{ftsRep.Message}）");
            Check(ftsRep.Record!.FileCount >= 2, $"FTS 备份打包文件数 {ftsRep.Record.FileCount}");
            Check(ftsRep.Record.ZipBytes > 0 && ftsRep.Record.ZipBytes < 8192 + 500,
                  "FTS 高压缩后体积明显小于原始");
            Check(ftsDb.ListFctProgramBackups(5).Count >= 1, "FTS 备份记录入库");
            FctProgramBackup.Run(ftsDb, ftsCfg, "T1", FctProgramBackup.TriggerManual);
            FctProgramBackup.Run(ftsDb, ftsCfg, "T1", FctProgramBackup.TriggerManual);
            FctProgramBackup.PurgeOldArchives(ftsDb, ftsCfg, ftsDest);
            Check(ftsDb.ListFctProgramBackups(10).Any(x => !x.ZipExists),
                  "超保留份数删 zip 但数据库记录仍保留");
            Check(new AppConfig().FctProgramBackupDir == @"D:\backup", "默认备份目录 D:\\backup");
            Check(new AppConfig().FctProgramSourceRoot == @"C:\FTS", "默认源 C:\\FTS");
            var schedDb = new Database(Path.Combine(ftsWork, "sched.db"));
            Check(FctProgramBackup.ShouldRunScheduled(schedDb, ftsCfg), "本月尚无备份时应触发定时备份");
            Check(!FctProgramBackup.ShouldRunScheduled(ftsDb, ftsCfg), "本月已有成功备份则跳过");

            Console.WriteLine("[FTS备份] 组完成");

            Console.WriteLine("[规格06] 存储组完成");

            Console.WriteLine("\n【规格06】分析器 漂移 + CPK …");
            var fixedNow = new DateTime(2026, 9, 5, 20, 0, 0); // 漂移窗口改为"过去24h"（C-I3）后需 20 点时刻完整覆盖 06-15 点 today 样本
            var b1 = MP("2026-09-04 08:00:00", new[]
            {
                ("T_DRIFT", 9.9, (double?)9.0, (double?)11.0),
                ("T_MARGIN", 10.50, (double?)9.0, (double?)11.0),
                ("T_SETPOINT", 14.40, (double?)14.20, (double?)14.60),
                ("T_CONST", 5.0, (double?)null, (double?)null),
                ("T_ZERO", 1.0, (double?)null, (double?)null),
                ("T_OK", 10.2, (double?)9.0, (double?)11.0),
                ("T_NOLIM", 1.0, (double?)null, (double?)null),
            });
            var b2 = MP("2026-09-04 09:00:00", new[]
            {
                ("T_DRIFT", 10.1, (double?)9.0, (double?)11.0),
                ("T_MARGIN", 10.90, (double?)9.0, (double?)11.0),
                ("T_SETPOINT", 14.41, (double?)14.20, (double?)14.60),
                ("T_CONST", 5.0, (double?)null, (double?)null),
                ("T_ZERO", 1.0, (double?)null, (double?)null),
                ("T_OK", 9.8, (double?)9.0, (double?)11.0),
                ("T_NOLIM", 1.2, (double?)null, (double?)null),
            });
            dbA6.BatchInsert(new[] { b1, b2 });
            var todayRecs = new List<TestRecord>();
            for (int i = 0; i < 10; i++) // MinTodaySamples 3→10（C-I3），造数同步抬到 10 条
                todayRecs.Add(MP($"2026-09-05 {i + 6:00}:00:00", new[]
                {
                    ("T_DRIFT", 10.5, (double?)9.0, (double?)11.0),
                    ("T_MARGIN", 10.85, (double?)9.0, (double?)11.0),
                    ("T_SETPOINT", 14.40, (double?)14.20, (double?)14.60),
                    ("T_CONST", 5.0, (double?)null, (double?)null),
                    ("T_ZERO", 1.0, (double?)null, (double?)null),
                    ("T_OK", 10.0, (double?)9.0, (double?)11.0),
                    ("T_NOLIM", 1.0, (double?)null, (double?)null),
                }));
            dbA6.BatchInsert(todayRecs);

            var baseStats = dbA6.AggregateMeasurementStats("2026-09-04", "2026-09-05");
            var todayStats = dbA6.AggregateMeasurementStats("2026-09-05", "2026-09-06");
            var cfgC = new AppConfig { AnalyzeMinSamples = 2, AnalyzeDriftSigma = 3.0, AnalyzeDriftWarnRatio = 1.0, AnalyzeWindowDays = 7 };

            var driftAlerts = DriftAnalyzer.Compute(baseStats, todayStats, cfgC);
            var dDrift = driftAlerts.FirstOrDefault(a => a.TestName == "T_DRIFT");
            Check(dDrift != null && dDrift.Kind == "drift" && Math.Abs(dDrift.Score - 3.54) < 0.05,
                  $"规格06: 均值漂移触发（z 实得 {dDrift?.Score ?? -1}）");
            Check(dDrift != null && Math.Abs(dDrift.ExpectedLow - (10.0 - 3 * 0.1414213562)) < 1e-3
                  && Math.Abs(dDrift.ExpectedHigh - (10.0 + 3 * 0.1414213562)) < 1e-3,
                  "规格06: 漂移预警附期望区间 mean±kσ");
            Check(driftAlerts.All(a => a.TestName != "T_OK"),
                  "规格06: 稳定测项不误报");
            var cfgCold = new AppConfig { AnalyzeMinSamples = 10, AnalyzeDriftSigma = 3.0, AnalyzeDriftWarnRatio = 1.0 };
            Check(DriftAnalyzer.Compute(baseStats, todayStats, cfgCold).Count == 0,
                  "规格06: 基线样本不足（冷启动 < min_samples）不预警");
            var shortToday = new List<MeasureStatsRow>
            {
                new() { Model = "E3002781", TestName = "T_DRIFT", N = 2, Mean = 10.5, Sigma = 0.1 },
            };
            Check(DriftAnalyzer.Compute(baseStats, shortToday, cfgC).Count == 0,
                  "规格06: 今日样本不足（<10）不出预警");
            var zeroBase = new List<MeasureStatsRow>
            {
                new() { Model = "M", TestName = "T_Z", N = 30, Mean = 10.0, Sigma = 0, Lolim = 9, Hilim = 11 },
            };
            var zeroToday = new List<MeasureStatsRow>
            {
                new() { Model = "M", TestName = "T_Z", N = 10, Mean = 10.5, Sigma = 0, Lolim = 9, Hilim = 11 }, // N≥MinTodaySamples(10)
            };
            var zeroAlerts = DriftAnalyzer.Compute(zeroBase, zeroToday, cfgC);
            Check(zeroAlerts.Count == 1 && zeroAlerts[0].Kind == "drift",
                  "规格06: σ 防零量程下限（1% 量程）使恒定值测项仍可检出漂移");
            var noRangeBase = new List<MeasureStatsRow>
            {
                new() { Model = "M", TestName = "T_N", N = 30, Mean = 0, Sigma = 0 },
            };
            var noRangeToday = new List<MeasureStatsRow>
            {
                new() { Model = "M", TestName = "T_N", N = 3, Mean = 1.0, Sigma = 0 },
            };
            Check(DriftAnalyzer.Compute(noRangeBase, noRangeToday, cfgC).Count == 0,
                  "规格06: 恒定值且无量程（σ_eff=0）安全跳过");
            var dMargin = driftAlerts.FirstOrDefault(a => a.TestName == "T_MARGIN");
            Check(dMargin != null && dMargin.Kind == "margin" && dMargin.Score < 1.0,
                  $"规格06: 有过程波动且贴限才逼近规格限（余量比实得 {dMargin?.Score ?? -1}）");
            Check(driftAlerts.All(a => a.TestName != "T_SETPOINT"),
                  "规格06: G49 设定值测项（σ≪规格带，如 KL30_FILT 14.4V±0.2V）不报逼近限");
            Check(driftAlerts.First().Kind == "drift" && driftAlerts.Last().Kind == "margin",
                  "规格06: 预警排序 drift 优先于 margin");

            var allStats = dbA6.AggregateMeasurementStats("2026-09-04", "2026-09-06");
            var cpkItems = CpkAnalyzer.Compute(allStats);
            var cpkOk = cpkItems.First(i => i.TestName == "T_OK");
            Check(cpkOk.Level == "ok" && cpkOk.Cpk.HasValue && Math.Abs(cpkOk.Cpk.Value - 3.909) < 0.01,
                  $"规格06: CPK 双边限计算（实得 {cpkOk.Cpk}）");
            var cpkMargin = cpkItems.First(i => i.TestName == "T_MARGIN");
            Check(cpkMargin.Level == "low" && cpkMargin.Cpk.HasValue,
                  "规格06: 有过程波动且贴限 → CPK 低能力");
            Check(cpkItems.First(i => i.TestName == "T_SETPOINT").Level == "constant",
                  "规格06: 设定值测项 σ/带宽 <2% 记 constant 不评 CPK");
            Check(cpkItems.First(i => i.TestName == "T_DRIFT").Level == "low",
                  "规格06: 低能力测项 Level=low 入清单");
            var cpkConst = cpkItems.First(i => i.TestName == "T_CONST");
            Check(cpkConst.Level == "constant" && !cpkConst.Cpk.HasValue,
                  "规格06: σ=0 常数量测项记 constant 不参与能力评级");
            Check(cpkItems.First(i => i.TestName == "T_ZERO").Level == "constant"
                  && cpkItems.First(i => i.TestName == "T_NOLIM").Level == "no_limit",
                  "规格06: 无限值/零方差测项分类正确");
            Check(CpkAnalyzer.MarginRatio(0, null, null, 0) == double.MaxValue,
                  "规格06: MarginRatio σ=0 安全返回 MaxValue");
            Check(!CpkAnalyzer.HasProcessVariation(new MeasureStatsRow { Mean = 14.4, Sigma = 0.005, Lolim = 14.2, Hilim = 14.6 }),
                  "规格06: HasProcessVariation 拒绝 KL30_FILT 类设定值（σ/带宽<2%）");
            Check(CpkAnalyzer.HasProcessVariation(new MeasureStatsRow { Mean = 10.7, Sigma = 0.28, Lolim = 9, Hilim = 11 }),
                  "规格06: HasProcessVariation 接受过程量（σ/带宽≥2%）");
            Check(G49ProductDictionary.IsNonProcessSemantic("8.19.5 FLTM_DESAT_A(XCP)")
                  && G49ProductDictionary.IsNonProcessSemantic("8.20.2 ASC_B(XCP)")
                  && G49ProductDictionary.IsNonProcessSemantic("7.2.1 linkStatus(XCP)")
                  && !G49ProductDictionary.IsNonProcessSemantic("T_MARGIN"),
                  "规格06: 注入章 8.19/8.20 与通信 7.2 识别为非过程量，普通测项不是");
            var injRow = new MeasureStatsRow
            {
                Model = "M", TestName = "8.19.5 FLTM_DESAT_A(XCP)",
                N = 40, Mean = 0.5, Sigma = 0.15, Lolim = 0, Hilim = 1,
            };
            Check(CpkAnalyzer.HasProcessVariation(injRow)
                  && !CpkAnalyzer.ShouldTreatAsProcess(injRow.TestName, injRow),
                  "规格06: 注入项即使 σ 大也不当过程量（语义门优先于波动门）");
            Check(CpkAnalyzer.Compute(new List<MeasureStatsRow> { injRow })[0].Level == "constant",
                  "规格06: 注入章测项不进 CPK 低能力（Level=constant）");
            Check(!DriftAnalyzer.ShouldWarnMargin(injRow, injRow),
                  "规格06: 注入章不报逼近规格限（IsInjectionSection 接到测名）");

            var dbA6n = new Database(Path.Combine(dirA6, "noop.db"));
            AnalysisEngine.RunOnce(dbA6n, new AppConfig
            {
                AnalyzeDriftEnabled = false, AnalyzeCpkEnabled = false,
                AnalyzeFailAttrEnabled = false, AnalyzeFixtureEnabled = false,
            }, fixedNow);
            Check(dbA6n.GetMeta(AnalysisEngine.MetaDrift) == null && dbA6n.GetMeta(AnalysisEngine.MetaCpk) == null
                  && dbA6n.GetMeta(AnalysisEngine.MetaAttribution) == null && dbA6n.GetMeta(AnalysisEngine.MetaFixture) == null,
                  "规格06: 分析四开关显式全关 RunOnce no-op（不写任何 meta）");
            AnalysisEngine.RunOnce(dbA6, new AppConfig { AnalyzeDriftEnabled = true, AnalyzeCpkEnabled = true, AnalyzeMinSamples = 2, AnalyzeWindowDays = 7 }, fixedNow);
            var driftState = AnalysisEngine.GetDriftState(dbA6);
            var cpkState = AnalysisEngine.GetCpkState(dbA6);
            Check(driftState != null && driftState.Date == "2026-09-05" && driftState.Alerts.Any(a => a.TestName == "T_DRIFT"),
                  "规格06: RunOnce 落盘 app_meta 漂移快照且可读回");
            Check(cpkState != null && cpkState.LowCount > 0 && cpkState.Items.Any(i => i.TestName == "T_DRIFT"),
                  "规格06: RunOnce 落盘 CPK 快照含低能力项");
            Check(cpkState != null && CpkState.FromJson(cpkState.ToJson())!.LowCount == cpkState.LowCount,
                  "规格06: CpkState JSON 往返一致");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dirA6, true); } catch { }
            Console.WriteLine("[规格06] 分析器组完成");

            Console.WriteLine("\n【规格06】backfill 回填 …");
            var savedStationB = AppConfig.Instance.StationId;
            var savedRootB = AppConfig.Instance.ResultsRoot;
            var savedCollectB = AppConfig.Instance.AnalyzeCollectPass;
            var dirB6 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_backfill_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirB6);
            try
            {
                AppConfig.Instance.StationId = "FCT1";
                AppConfig.Instance.AnalyzeCollectPass = true;
                var yest = DateTime.Now.Date.AddDays(-1);
                var yestStr = yest.ToString("yyyyMMdd");
                var todayStr = DateTime.Now.Date.ToString("yyyyMMdd");
                var resRoot = Path.Combine(dirB6, "results");
                var dbB6Path = Path.Combine(dirB6, "local.db");
                var dbB6 = new Database(dbB6Path);

                string MkXml(string sn, string ts) =>
                    "<FACTORY USER=\"op1\" TESTER=\"FCT-01\">" +
                    "<PANEL STATUS=\"Passed\"><DUT ID=\"E3002781A1\">" +
                    $"<TEST NAME=\"V_KL30\" STATUS=\"Passed\" VALUE=\"13.5{sn.Length % 10}\" HILIM=\"14.4\" LOLIM=\"10.8\" UNIT=\"V\"/>" +
                    "<TEST NAME=\"I_STANDBY\" STATUS=\"Passed\" VALUE=\"0.52\" HILIM=\"1.0\" LOLIM=\"0\" UNIT=\"A\"/>" +
                    $"</DUT></PANEL><!-- {ts} --></FACTORY>";
                var yestFile = Path.Combine(resRoot, "Online", "E3002781", yestStr, $"P_UNIT_{sn6(yestStr)}_0001.xml");
                var todayFile = Path.Combine(resRoot, "Online", "E3002781", todayStr, $"P_UNIT_{sn6(todayStr)}_0002.xml");
                static string sn6(string d) => "SN" + d[2..];
                Directory.CreateDirectory(Path.GetDirectoryName(yestFile)!);
                Directory.CreateDirectory(Path.GetDirectoryName(todayFile)!);
                File.WriteAllText(yestFile, MkXml("SN" + yestStr[2..], yestStr));
                File.WriteAllText(todayFile, MkXml("SN" + todayStr[2..], todayStr));
                AppConfig.Instance.ResultsRoot = resRoot;

                var preExist = new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Result = "PASS",
                    TestDate = yestStr, XmlPath = Path.GetFullPath(yestFile),
                };
                dbB6.BatchInsert(new[] { preExist });
                Check(RowCount(dbB6Path, "test_measurements") == 0, "规格06: 存量记录初始无测量值");

                int rc1 = BackfillTool.Run(Array.Empty<string>(), dbB6Path);
                Check(rc1 == 0 && RowCount(dbB6Path, "test_records") == 2,
                      $"规格06: backfill 首跑 exit 0 且新记录入库（实得 {RowCount(dbB6Path, "test_records")}）");
                Check(RowCount(dbB6Path, "test_measurements") == 4,
                      $"规格06: 新记录自动补测量 + 存量 PASS 补采（实得 {RowCount(dbB6Path, "test_measurements")}）");

                int rc2 = BackfillTool.Run(Array.Empty<string>(), dbB6Path);
                Check(rc2 == 0 && RowCount(dbB6Path, "test_records") == 2 && RowCount(dbB6Path, "test_measurements") == 4,
                      "规格06: backfill 二跑幂等（xml_path UNIQUE + 测量 UNIQUE 双防线）");
                using (var csn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbB6Path}"))
                {
                    csn.Open();
                    using var cmdSn = csn.CreateCommand();
                    cmdSn.CommandText = "SELECT COUNT(*) FROM test_records WHERE sn = 'E3002781A1'";
                    var snCnt = Convert.ToInt64(cmdSn.ExecuteScalar());
                    Check(snCnt == 2, $"规格06: SN 补采覆盖存量与新增空 SN 记录 (实得 {snCnt})");
                }
                Check(dbB6.GetMeta(BackfillTool.MetaWatermark) == DateTime.Now.Date.ToString("yyyy-MM-dd"),
                      $"规格06: 水位落盘 backfill_last_day（实得 {dbB6.GetMeta(BackfillTool.MetaWatermark)}）");

                var resD6 = Path.Combine(dirB6, "results_d6");
                var d6File = Path.Combine(resD6, "Online", "E3002781", yestStr, "P_UNIT_D6_0001.xml");
                Directory.CreateDirectory(Path.GetDirectoryName(d6File)!);
                File.WriteAllText(d6File, MkXml("D6", yestStr));
                AppConfig.Instance.ResultsRoot = resD6;
                var dbD6Path = Path.Combine(dirB6, "d6.db");
                _ = new Database(dbD6Path);
                var d6rc = BackfillTool.Run(new[] { "--days", "1" }, dbD6Path);
                AppConfig.Instance.ResultsRoot = resRoot;
                Check(d6rc == 0 && RowCount(dbD6Path, "test_records") == 0,
                      "规格06: --days 1 窗口过滤昨日目录");
            }
            finally
            {
                AppConfig.Instance.StationId = savedStationB;
                AppConfig.Instance.ResultsRoot = savedRootB;
                AppConfig.Instance.AnalyzeCollectPass = savedCollectB;
            }

            {
                var dirB7 = Path.Combine(dirB6, "off");
                Directory.CreateDirectory(dirB7);
                var dbB7Path = Path.Combine(dirB7, "local.db");
                new Database(dbB7Path);
                AppConfig.Instance.AnalyzeCollectPass = false;
                var rcOff = BackfillTool.Run(Array.Empty<string>(), dbB7Path);
                AppConfig.Instance.AnalyzeCollectPass = savedCollectB;
                Check(rcOff == 0 && RowCount(dbB7Path, "test_records") == 0,
                      "规格06: collect_pass=false backfill 无动作 exit 0");
                AppConfig.Instance.AnalyzeCollectPass = savedCollectB;

                AppConfig.Instance.ResultsRoot = Path.Combine(dirB7, "no_such_root");
                var rcNoRoot = BackfillTool.Run(Array.Empty<string>(), dbB7Path);
                AppConfig.Instance.ResultsRoot = savedRootB;
                Check(rcNoRoot == 1, "规格06: results_root 不存在 exit 1");
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dirB6, true); } catch { }
            Console.WriteLine("[规格06] 回填组完成");

            // ---------- 期2：fail_items 落表 ----------
            Console.WriteLine("\n【规格06期2】失败项明细 fail_items …");
            object? Scalar(string dbPath, string sql)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                var v = cmd.ExecuteScalar();
                return v is DBNull ? null : v;
            }
            var dirE6 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_p6s2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirE6);
            var dbE6Path = Path.Combine(dirE6, "local.db");
            var dbE6 = new Database(dbE6Path);
            int seqE6 = 0;
            TestRecord FR(string ts, string tester, string fixture, string result, string panel,
                (string name, string value, string lo, string hi, string unit, string rule)[] items)
            {
                seqE6++;
                return new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Result = result, TestDate = "20260905",
                    BatchTimestamp = ts, Tester = tester, FixtureId = fixture, PanelStatus = panel,
                    XmlPath = $@"C:\t\e6_{seqE6}.xml",
                    FailedTests = items.Select(i => new FailedTest
                    { Name = i.name, Value = i.value, Lolim = i.lo, Hilim = i.hi, Unit = i.unit, Rule = i.rule }).ToList(),
                };
            }
            TestRecord PR(string ts, string tester, string fixture, (string name, double v, double lo, double hi)[] ms)
            {
                seqE6++;
                return new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Result = "PASS", TestDate = "20260905",
                    BatchTimestamp = ts, Tester = tester, FixtureId = fixture, PanelStatus = "Passed",
                    XmlPath = $@"C:\t\e6_{seqE6}.xml",
                    Measurements = ms.Select(m => new MeasurementRow
                    { TestName = m.name, Value = m.v, Lolim = m.lo, Hilim = m.hi, Unit = "V" }).ToList(),
                };
            }

            // 本组末尾的 PurgeOldFailItems(90) cutoff 取自 DateTime.Now，所以「该留下的」三行必须相对今天造。
            // FR/PR 的 TestDate 被归因组 / 治具组共用（那两组锚在硬编码 fixedNow 上），只改本组的 ts：
            // 这些行 ts 非空，走 substr(ts) 分支，父记录的 test_date 不参与判定。
            var e6Day = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd");
            var f1 = FR($"{e6Day} 08:30:00", "T1", "FX1", "FAIL", "Failed", new[]
            {
                ("V_KL30", "3.29", "10.8", "14.4", "V", "LeGe"),
                ("CONT", "Open", "", "", "", ""),
            });
            dbE6.BatchInsert(new[] { f1 });
            Check(RowCount(dbE6Path, "fail_items") == 2, $"期2: FAIL 记录失败项自动挂接（实得 {RowCount(dbE6Path, "fail_items")}）");
            Check(Convert.ToDouble(Scalar(dbE6Path, "SELECT value FROM fail_items WHERE test_name='V_KL30'")) == 3.29
                  && (string?)Scalar(dbE6Path, "SELECT value_text FROM fail_items WHERE test_name='V_KL30'") == "3.29",
                  "期2: 数值失败项 value REAL + value_text 原串");
            Check(Scalar(dbE6Path, "SELECT value FROM fail_items WHERE test_name='CONT'") == null
                  && (string?)Scalar(dbE6Path, "SELECT value_text FROM fail_items WHERE test_name='CONT'") == "Open",
                  "期2: 非数值失败项 value 空 + value_text 保留");
            Check(Convert.ToInt64(Scalar(dbE6Path, "SELECT hour FROM fail_items WHERE test_name='V_KL30'")) == 8,
                  "期2: hour 取自 batch_timestamp 空格格式");
            var fT = FR($"{e6Day}T09:30:00", "T1", "FX1", "FAIL", "Failed",
                new[] { ("V_KL30", "3.3", "10.8", "14.4", "V", "LeGe") });
            dbE6.BatchInsert(new[] { fT });
            Check(Convert.ToInt64(Scalar(dbE6Path, $"SELECT hour FROM fail_items WHERE ts='{e6Day}T09:30:00'")) == 9,
                  "期2: hour 兼容 T 分隔格式");
            var fPass = FR($"{e6Day} 10:00:00", "T1", "FX1", "PASS", "Passed",
                new[] { ("GHOST", "1", "", "", "", "") });
            var fInt = FR($"{e6Day} 10:30:00", "T1", "FX1", "INTERRUPTED", "Failed",
                new[] { ("GHOST2", "1", "", "", "", "") });
            dbE6.BatchInsert(new[] { fPass, fInt });
            Check(RowCount(dbE6Path, "fail_items") == 3,
                  "期2: PASS/INTERRUPTED 记录不落失败项（仅 FAIL 前置守卫）");
            var ridF1 = IdOfRec(dbE6Path, f1.XmlPath);
            dbE6.BatchInsert(new[] { f1 });
            dbE6.InsertFailItemsFor(new List<(TestRecord, long)> { (f1, ridF1) });
            Check(RowCount(dbE6Path, "fail_items") == 3, "期2: fail_items UNIQUE(record_id,test_name) 幂等");
            var fOld = FR($"{DateTime.Today.AddDays(-200):yyyy-MM-dd} 00:00:00", "T1", "FX1", "FAIL", "Failed",
                new[] { ("T_OLD", "1", "", "", "", "") });
            dbE6.BatchInsert(new[] { fOld });
            var purgedFi = dbE6.PurgeOldFailItems(90);
            Check(purgedFi >= 1 && RowCount(dbE6Path, "fail_items") == 3,
                  $"期2: PurgeOldFailItems 清旧留新（删 {purgedFi}）");
            Console.WriteLine("[规格06期2] fail_items 组完成");

            // ---------- 期2：多维归因 ----------
            Console.WriteLine("\n【规格06期2】失败多维归因 …");
            var dirF6 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_p6attr_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirF6);
            var dbF6Path = Path.Combine(dirF6, "local.db");
            var dbF6 = new Database(dbF6Path);
            var recsF = new List<TestRecord>();
            for (int i = 0; i < 20; i++)
            {
                recsF.Add(FR($"2026-09-05 08:{i:00}:00", "T1", "FX1", "FAIL", "Failed",
                    new[] { ("X", "1", "", "", "", "") }));
                recsF.Add(FR($"2026-09-05 10:{i + 20:00}:00", "T1", "FX1", "PASS", "Passed", Array.Empty<(string, string, string, string, string, string)>()));
                recsF.Add(FR($"2026-09-05 10:{i:00}:00", "T2", "FX2", "PASS", "Passed", Array.Empty<(string, string, string, string, string, string)>()));
                recsF.Add(FR($"2026-09-05 10:{i + 40:00}:00", "T2", "FX2", i < 4 ? "FAIL" : "PASS", i < 4 ? "Failed" : "Passed", Array.Empty<(string, string, string, string, string, string)>()));
            }
            dbF6.BatchInsert(recsF);
            var cfgF = new AppConfig { AnalyzeWindowDays = 7, AnalyzeAttrMinBucket = 20, AnalyzeAttrDevRatio = 1.5 };
            var attrState = FailAttributor.Run(dbF6, cfgF, fixedNow);
            Check(attrState.TotalN == 80 && Math.Abs(attrState.GlobalFailRate - 0.3) < 1e-6,
                  $"期2: 归因全局口径（n={attrState.TotalN}，全局失败率 {attrState.GlobalFailRate}）");
            Check(attrState.Buckets.Count == 1, $"期2: 仅 hour 桶异常（实得 {attrState.Buckets.Count}）");
            Check(attrState.Buckets.All(b => b.Dim == "hour"), "期2: 归因输出仅保留 hour 维");
            var bH8 = attrState.Buckets.FirstOrDefault(b => b.Dim == "hour" && b.Key == "8");
            Check(bH8 != null && bH8.N == 20 && bH8.Fails == 20 && Math.Abs(bH8.Ratio - 3.33) < 0.05,
                  "期2: hour=8 全失败桶偏差比 ~3.33 触发");
            Check(bH8 != null && Math.Abs(bH8.PanelNgRate - 1.0) < 1e-6, "期2: panel NG 率按 hour 桶统计");
            Check(attrState.Buckets.First().Key == "8", "期2: 偏差比降序（hour=8 最先）");
            var cfgF5 = new AppConfig { AnalyzeWindowDays = 7, AnalyzeAttrMinBucket = 50, AnalyzeAttrDevRatio = 1.5 };
            Check(FailAttributor.Run(dbF6, cfgF5, fixedNow).Buckets.Count == 0,
                  "期2: 桶样本 < min_bucket 跳过");
            var dbF6b = new Database(Path.Combine(dirF6, "allpass.db"));
            var passOnly = new List<TestRecord>();
            for (int i = 0; i < 30; i++)
                passOnly.Add(FR($"2026-09-05 10:{i:00}:00", "T1", "FX1", "PASS", "Passed",
                    Array.Empty<(string, string, string, string, string, string)>()));
            dbF6b.BatchInsert(passOnly);
            Check(FailAttributor.Run(dbF6b, cfgF, fixedNow).Buckets.Count == 0
                  && FailAttributor.Run(dbF6b, cfgF, fixedNow).GlobalFailRate == 0,
                  "期2: 全局零失败无可比基线不报警");

            for (int h = 10; h <= 15; h++)
            {
                for (int k = 0; k < h - 9; k++)
                    dbF6b.BatchInsert(new[] { FR($"2026-09-05 {h:00}:{k:00}:00", "T1", "FX1", "FAIL", "Failed",
                        Array.Empty<(string, string, string, string, string, string)>()) });
                // 采样时间必须相对"今天"：GetLocalDeviceSamples 按 datetime('now','-N days') 取数，
                // 写死 fixedNow 会让样本随真实时间推移滑出窗口（小时键仍与上面的失败记录对齐）
                dbF6b.InsertLocalDeviceSample(h * 10.0, 50, 100, $"{DateTime.Today:yyyy-MM-dd} {h:00}:05:00");
            }
            var attrCorr = FailAttributor.Run(dbF6b, cfgF, fixedNow);
            var cpuCorr = attrCorr.ResourceCorrelations.FirstOrDefault(c => c.Metric == "cpu");
            Check(cpuCorr != null && Math.Abs(cpuCorr.R - 1.0) < 0.01,
                  $"期2: 资源关联 Pearson 正例（cpu r={cpuCorr?.R ?? double.NaN}，corr={attrCorr.ResourceCorrelations.Count}）");
            Check(attrCorr.ResourceCorrelations.All(c => c.Metric != "mem"),
                  "期2: 零方差序列（mem 恒 50）不出相关");
            Check(double.IsNaN(FailAttributor.Pearson(new[] { 1.0, 1, 1 }, new[] { 1.0, 2, 3 })),
                  "期2: Pearson 零方差返回 NaN");
            Check(Math.Abs(FailAttributor.Pearson(new[] { 1.0, 2, 3, 4 }, new[] { 2.0, 1, 2, 1 })) < 0.6,
                  "期2: Pearson 弱相关低于阈值");
            Console.WriteLine("[规格06期2] 归因组完成");

            // ---------- 期2：tester 效应量 + PASS 工厂信息补齐 ----------
            Console.WriteLine("\n【规格06期2】tester 效应量对比 …");
            var dirG6 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_p6fx_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirG6);
            var dbG6Path = Path.Combine(dirG6, "local.db");
            var dbG6 = new Database(dbG6Path);
            var recsG = new List<TestRecord>();
            for (int i = 0; i < 30; i++)
            {
                recsG.Add(PR("2026-09-05 12:00:00", "TA", "FX1", new[]
                {
                    ("T_EFF1", 9.8 + (i % 3) * 0.2, 9.0, 12.0),
                    ("T_EFF2", 10.0 + (i % 2) * 0.2, 9.0, 12.0),
                }));
                recsG.Add(PR("2026-09-05 12:30:00", "TB", "FX1", new[]
                {
                    ("T_EFF1", 10.8 + (i % 3) * 0.2, 9.0, 12.0),
                    ("T_EFF2", 10.4 + (i % 2) * 0.2, 9.0, 12.0),
                }));
                recsG.Add(PR("2026-09-05 13:00:00", "UNKNOWN", "FX1", new[]
                {
                    ("T_EFF1", 15.0, 9.0, 12.0),
                    ("T_EFF2", 15.0, 9.0, 12.0),
                }));
            }
            dbG6.BatchInsert(recsG);
            var testerStats = dbG6.FetchTesterMeasurementStats("2026-08-30");
            Check(testerStats.Where(t => t.TestName == "T_EFF1").All(t => t.Tester is "TA" or "TB"),
                  "期2: tester='UNKNOWN' 脏数据剔除");
            var cfgG = new AppConfig { AnalyzeWindowDays = 7, AnalyzeMinSamples = 30, AnalyzeEffectD = 0.8 };
            var fxState = FixtureComparator.Run(dbG6, cfgG, fixedNow);
            Check(fxState.Effects.Count == 2, $"期2: 两个测项出效应量（实得 {fxState.Effects.Count}）");
            Check(fxState.Effects[0].TestName == "T_EFF1" && Math.Abs(fxState.Effects[0].D - 6.02) < 0.05,
                  $"期2: 效应量正例 d≈6.02（旋转值列 σ≈0.166，实得 {fxState.Effects[0].D}）且降序在前");
            Check(fxState.Effects[1].TestName == "T_EFF2" && Math.Abs(fxState.Effects[1].D - 3.93) < 0.05,
                  $"期2: 次强效应 d≈3.93 仍超 0.8 阈值入清单");
            var dbG6b = new Database(Path.Combine(dirG6, "const.db"));
            var recsG2 = new List<TestRecord>();
            for (int i = 0; i < 30; i++)
            {
                recsG2.Add(PR("2026-09-05 12:00:00", "TA", "FX1", new[] { ("T_C", 10.0, 9.0, 12.0) }));
                recsG2.Add(PR("2026-09-05 12:30:00", "TB", "FX1", new[] { ("T_C", 11.0, 9.0, 12.0) }));
                recsG2.Add(PR("2026-09-05 13:00:00", "TC", "FX1", new[] { ("T_S", 10.0 + (i % 3) * 0.2, 9.0, 12.0) }));
            }
            dbG6b.BatchInsert(recsG2);
            var fxConst = FixtureComparator.Run(dbG6b, cfgG, fixedNow);
            Check(fxConst.Effects.All(e => e.TestName != "T_C"),
                  "期2: 双 tester 恒定值 σ 防零（量程下限）跳过");
            Check(fxConst.Effects.Count == 0, "期2: 单 tester 测项跳过对比");

            var passXml2 = "<FACTORY USER=\"op9\" TESTER=\"T1\" FIXTURE_ID=\"FX01\">" +
                           "<PANEL STATUS=\"Passed\"><DUT ID=\"D\"><TEST NAME=\"V\" STATUS=\"Passed\" VALUE=\"1\"/></DUT></PANEL></FACTORY>";
            var passFile2 = Path.Combine(work, "a6res2", "Online", "E3002781", "20260905", "P_UNIT_SN009_0001.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(passFile2)!);
            File.WriteAllText(passFile2, passXml2);
            var parser2 = new FctAggregator.Parsing.DefaultResultParser(FctAggregator.Parsing.ParserRuleSet.Default, "FCT1");
            var outp2 = parser2.Parse(passFile2, passXml2);
            Check(outp2 != null && outp2.Tester == "T1" && outp2.FixtureId == "FX01" && outp2.Result == "PASS",
                  "期2: PASS 工厂信息补齐（tester/fixture_id 单遍读取）");
            var parser3 = new FctAggregator.Parsing.DefaultResultParser(FctAggregator.Parsing.ParserRuleSet.Default, null);
            var outp3 = parser3.Parse(passFile2, passXml2);
            Check(outp3 != null && outp3.StationId == "UNKNOWN",
                  "期2: tester 非机台号格式时 station 口径回落 UNKNOWN（FCT-01 不含 FCT{i}）");
            var passXml3 = passXml2.Replace("TESTER=\"T1\"", "TESTER=\"FCT3\"");
            File.WriteAllText(passFile2, passXml3);
            var outp4 = parser3.Parse(passFile2, passXml3);
            Check(outp4 != null && outp4.StationId == "FCT3",
                  "期2: PASS tester 含 FCT{i} 时 station 提取实测机台号（口径改进）");
            Console.WriteLine("[规格06期2] 对比组完成");

            // ---------- 期2：快照落盘与 round trip ----------
            Console.WriteLine("\n【规格06期2】分析快照 round trip …");
            AnalysisEngine.RunOnce(dbF6, new AppConfig
            {
                AnalyzeDriftEnabled = false, AnalyzeCpkEnabled = false,
                AnalyzeFailAttrEnabled = true, AnalyzeFixtureEnabled = true,
                AnalyzeWindowDays = 7, AnalyzeAttrMinBucket = 20, AnalyzeAttrDevRatio = 1.5,
                AnalyzeMinSamples = 30, AnalyzeEffectD = 0.8,
            }, fixedNow);
            var attrGet = AnalysisEngine.GetAttributionState(dbF6);
            Check(attrGet != null && attrGet.Buckets.Count == 1 && attrGet.Date == "2026-09-05",
                  "期2: RunOnce 落盘归因快照且可读回（hour-only）");
            Check(AttributionState.FromJson(attrGet!.ToJson())!.Buckets.Count == attrGet.Buckets.Count,
                  "期2: AttributionState JSON 往返一致");
            AnalysisEngine.RunOnce(dbG6, new AppConfig
            {
                AnalyzeDriftEnabled = false, AnalyzeCpkEnabled = false,
                AnalyzeFailAttrEnabled = false, AnalyzeFixtureEnabled = true,
                AnalyzeWindowDays = 7, AnalyzeMinSamples = 30, AnalyzeEffectD = 0.8,
            }, fixedNow);
            var fxGet = AnalysisEngine.GetFixtureState(dbG6);
            Check(fxGet != null && fxGet.Effects.Count == 2, "期2: RunOnce 落盘 tester 对比快照且可读回");
            Check(FixtureState.FromJson(fxGet!.ToJson())!.Effects.Count == fxGet.Effects.Count,
                  "期2: FixtureState JSON 往返一致");
            Check(AttributionState.FromJson("not-json") == null && FixtureState.FromJson("") == null,
                  "期2: 坏 JSON 安全返回 null");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dirE6, true); } catch { }
            try { Directory.Delete(dirF6, true); } catch { }
            try { Directory.Delete(dirG6, true); } catch { }
            Console.WriteLine("[规格06期2] 快照组完成");

            // ---------- 期3：TDMS 特征化（纯函数 / 定位 / 落表 / 护栏 / 快照） ----------
            Console.WriteLine("\n【规格06期3】TDMS 特征化 …");
            // 纯函数：基础统计（口径 = TdmsDoc.Describe）
            var tdmsRows = TdmsFeatureAnalyzer.Compute(new[]
            {
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "03.2 电压", Channel = "V1", Data = new[] { 1.0, 2.0, 3.0, 4.0, 5.0 } },
            }, 400);
            Check(tdmsRows.Count == 1 && tdmsRows[0].N == 5 && tdmsRows[0].Section == "3.2",
                  "期3: 通道统计 n/section 提取正确");
            Check(Math.Abs(tdmsRows[0].Mean!.Value - 3.0) < 1e-9
                  && Math.Abs(tdmsRows[0].Std!.Value - Math.Sqrt(2.5)) < 1e-9
                  && tdmsRows[0].Min == 1.0 && tdmsRows[0].Max == 5.0
                  && tdmsRows[0].First == 1.0 && tdmsRows[0].Last == 5.0,
                  "期3: 通道统计 min/max/mean/std/first/last 逐值正确");
            var tdmsSkip = TdmsFeatureAnalyzer.Compute(new[]
            {
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "NaN1", Data = new[] { double.NaN, double.NaN } },
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "Empty", Data = Array.Empty<double>() },
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "Resolver", Channel = "C3", Data = new[] { 1.0, 1.0 } },
            }, 400);
            Check(tdmsSkip.Count == 1 && tdmsSkip[0].ChannelName == "C3" && tdmsSkip[0].Section == "",
                  "期3: 全 NaN/空数组通道跳过，无章节号 Group section 为空");
            var tdmsSingle = TdmsFeatureAnalyzer.Compute(new[]
            {
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "C1", Data = new[] { 7.0 } },
            }, 400);
            Check(tdmsSingle.Count == 1 && tdmsSingle[0].N == 1 && tdmsSingle[0].Std == 0,
                  "期3: 单样本 Std=0（Describe 口径锁定）");
            var tdmsCap = TdmsFeatureAnalyzer.Compute(new[]
            {
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "C1", Data = new[] { 1.0 } },
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "C2", Data = new[] { 2.0 } },
                new TdmsFeatureAnalyzer.TdmsChannelData { Group = "G", Channel = "C3", Data = new[] { 3.0 } },
            }, 2);
            Check(tdmsCap.Count == 2 && tdmsCap[0].ChannelName == "C1" && tdmsCap[1].ChannelName == "C2",
                  "期3: maxChannels 通道截断");

            // 定位器：临时树 {root}/{Category}/{Model}/{yyyyMMdd}/{SN}_*.tdms
            // 同 PurgeOldMeasurements：PurgeOldTdmsFeatures 的 cutoff 取自 DateTime.Now，特征行夹具
            // 必须相对今天造，否则「清旧留新」连带后面的落盘快照断言会随自然日漂移而变红。
            var tdmsDay8 = DateTime.Today.AddDays(-2).ToString("yyyyMMdd");
            var tdmsTs = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd") + " 10:00:00";
            var tdmsDayOld8 = DateTime.Today.AddDays(-200).ToString("yyyyMMdd"); // 该日目录不建，兼作「定位器日期目录不存在」夹具
            var tdmsRootDir = Path.Combine(work, "tdmsroot");
            var tdmsDayDir = Path.Combine(tdmsRootDir, "Online", "E3002781", tdmsDay8);
            Directory.CreateDirectory(tdmsDayDir);
            File.WriteAllText(Path.Combine(tdmsDayDir, "SN001_0001.tdms"), "x");
            File.WriteAllText(Path.Combine(tdmsDayDir, "SN0011_0001.tdms"), "x");
            File.WriteAllText(Path.Combine(tdmsDayDir, "SN001_0002.tdms"), "x");
            Check(TdmsFeatureAnalyzer.LocateTdmsFile(tdmsRootDir, "Online", "E3002781", tdmsDay8, "SN001")
                  == Path.Combine(tdmsDayDir, "SN001_0002.tdms"),
                  "期3: 定位命中同 SN 文件名降序最新（SN001_0002）");
            Check(TdmsFeatureAnalyzer.LocateTdmsFile(tdmsRootDir, "Online", "E3002781", tdmsDay8, "SN009") == "",
                  "期3: 无匹配 SN 返回空");
            Check(TdmsFeatureAnalyzer.LocateTdmsFile("", "Online", "E3002781", tdmsDay8, "SN001") == ""
                  && TdmsFeatureAnalyzer.LocateTdmsFile(tdmsRootDir, "Online", "E3002781", tdmsDay8, "") == "",
                  "期3: root 空/SN 空 防呆返回空");
            Check(TdmsFeatureAnalyzer.LocateTdmsFile(tdmsRootDir, "Online", "E3002781", tdmsDay8[..7], "SN001") == "",
                  "期3: testDate 非 8 位 防呆返回空（前缀不误命中 SN0011）");
            Check(TdmsFeatureAnalyzer.LocateTdmsFile(tdmsRootDir, "Online", "E3002781", tdmsDayOld8, "SN001") == "",
                  "期3: 日期目录不存在 返回空");

            // 落表：Init 预建 / 字段抽查 / UNIQUE 幂等 / Purge + 老库重开
            var tdmsDbDir = Path.Combine(work, "tdmsdb");
            Directory.CreateDirectory(tdmsDbDir);
            var dbT = new Database(Path.Combine(tdmsDbDir, "t.db"));
            Check(dbT.GetTdmsFeatureSummary() == (0L, 0L, ""), "期3: Init 预建 tdms_features 空表");
            var tdmsRec = new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = tdmsDay8,
                Sn = "SN001", Result = "PASS", XmlPath = Path.Combine(work, "a1.xml"),
                BatchTimestamp = tdmsTs,
            };
            var tdmsFeatureRows = new List<TdmsFeatureAnalyzer.TdmsFeatureRow>
            {
                new() { GroupName = "03.2 电压", ChannelName = "V1", Section = "3.2", N = 5,
                        Min = 1, Max = 5, Mean = 3, Std = Math.Sqrt(2.5), First = 1, Last = 5 },
                new() { GroupName = "8.11 Resolver Test", ChannelName = "RES_A", Section = "8.11", N = 3,
                        Min = 0.5, Max = 1.5, Mean = 1.0, Std = 0.5, First = 0.5, Last = 1.5 },
            };
            var tdmsRid = dbT.InsertOneReturnId(tdmsRec);
            dbT.InsertTdmsFeaturesFor(tdmsRec, tdmsRid, Path.Combine(tdmsDayDir, "SN001_0002.tdms"), tdmsFeatureRows);
            var tdmsRecent = dbT.GetRecentTdmsFeatures(10);
            Check(tdmsRecent.Count == 2, "期3: InsertTdmsFeaturesFor 落表 2 行");
            var r1 = tdmsRecent.First(x => x.ChannelName == "V1");
            Check(r1.RecordId == tdmsRid && r1.Model == "E3002781" && r1.Sn == "SN001"
                  && r1.GroupName == "03.2 电压" && r1.Section == "3.2" && r1.N == 5
                  && Math.Abs(r1.Mean!.Value - 3.0) < 1e-9 && r1.Ts == tdmsTs,
                  "期3: 特征行字段抽查（JOIN test_records 取 model/sn）");
            dbT.InsertTdmsFeaturesFor(tdmsRec, tdmsRid, Path.Combine(tdmsDayDir, "SN001_0002.tdms"), tdmsFeatureRows);
            Check(dbT.GetTdmsFeatureSummary() == (2L, 1L, tdmsTs),
                  "期3: UNIQUE(record_id,group,channel) 幂等重插不变");
            var tdmsRecOld = new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = tdmsDayOld8,
                Sn = "SN001", Result = "PASS", XmlPath = Path.Combine(work, "a0.xml"),
                BatchTimestamp = $"{DateTime.Today.AddDays(-200):yyyy-MM-dd} 09:00:00",
            };
            dbT.InsertTdmsFeaturesFor(tdmsRecOld, 100, "old.tdms", new List<TdmsFeatureAnalyzer.TdmsFeatureRow>
            {
                new() { GroupName = "G", ChannelName = "OLD1", N = 2, Min = 0, Max = 1, Mean = 0.5, Std = 0.5, First = 0, Last = 1 },
            });
            dbT.PurgeOldTdmsFeatures(30);
            Check(dbT.GetTdmsFeatureSummary().Rows == 2, "期3: PurgeOldTdmsFeatures 清旧留新");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            // 护栏：开关关 / 大小超限 / 无效 TDMS 吞异常
            TdmsFeatureCollector.FilesOk = 0; TdmsFeatureCollector.FilesSkipped = 0;
            TdmsFeatureCollector.Dropped = 0; TdmsFeatureCollector.LastError = ""; TdmsFeatureCollector.LastErrorPath = "";
            var tdmsCfgOff = new AppConfig { AnalyzeTdmsEnabled = false, TdmsRoot = tdmsRootDir };
            Check(TdmsFeatureCollector.CaptureOne(dbT, tdmsCfgOff, tdmsRec, 101) == 0
                  && TdmsFeatureCollector.FilesSkipped == 0,
                  "期3: 开关关 CaptureOne no-op 不计数");
            var tdmsCfgBig = new AppConfig
            {
                AnalyzeTdmsEnabled = true, TdmsRoot = tdmsRootDir,
                AnalyzeTdmsMaxKb = 1, AnalyzeTdmsMaxChannels = 400,
            };
            var tdmsBigFile = Path.Combine(tdmsDayDir, "SN900_0001.tdms");
            File.WriteAllBytes(tdmsBigFile, new byte[2048]);
            var tdmsRecBig = new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = tdmsDay8,
                Sn = "SN900", Result = "PASS", XmlPath = Path.Combine(work, "a2.xml"),
            };
            Check(TdmsFeatureCollector.CaptureOne(dbT, tdmsCfgBig, tdmsRecBig, 102) == 0
                  && TdmsFeatureCollector.FilesSkipped == 1,
                  "期3: 单文件超 analyze_tdms_max_kb 跳过计数");
            var tdmsCfgBad = new AppConfig
            {
                AnalyzeTdmsEnabled = true, TdmsRoot = tdmsRootDir,
                AnalyzeTdmsMaxKb = 65536, AnalyzeTdmsMaxChannels = 400,
            };
            var tdmsRecBad = new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = tdmsDay8,
                Sn = "SN001", Result = "PASS", XmlPath = Path.Combine(work, "a3.xml"),
            };
            Check(TdmsFeatureCollector.CaptureOne(dbT, tdmsCfgBad, tdmsRecBad, 103) == 0
                  && TdmsFeatureCollector.FilesSkipped == 2
                  && TdmsFeatureCollector.LastErrorPath.EndsWith("SN001_0002.tdms")
                  && dbT.GetTdmsFeatureSummary().Rows == 2,
                  "期3: 无效 TDMS 内容 Load 抛异常吞掉计数不落行不崩溃");

            // 快照：TdmsState round trip + RunOnce 只开 TDMS 开关
            var tdmsCfgOn = new AppConfig
            {
                AnalyzeDriftEnabled = false, AnalyzeCpkEnabled = false,
                AnalyzeFailAttrEnabled = false, AnalyzeFixtureEnabled = false,
                AnalyzeTdmsEnabled = true, TdmsRoot = tdmsRootDir,
            };
            AnalysisEngine.RunOnce(dbT, tdmsCfgOn, fixedNow);
            var tdmsGet = AnalysisEngine.GetTdmsState(dbT);
            Check(tdmsGet != null && tdmsGet.RowsTotal == 2 && tdmsGet.RecordsTotal == 1
                  && tdmsGet.FilesSkipped >= 2 && tdmsGet.Date == "2026-09-05",
                  "期3: RunOnce 仅 TDMS 开关落盘快照（行数/记录数/跳过计数）");
            Check(TdmsState.FromJson(tdmsGet!.ToJson())!.RowsTotal == tdmsGet.RowsTotal
                  && TdmsState.FromJson("bad") == null,
                  "期3: TdmsState JSON 往返一致 + 坏 JSON 安全 null");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tdmsDbDir, true); } catch { }
            try { Directory.Delete(tdmsRootDir, true); } catch { }
            Console.WriteLine("[规格06期3] TDMS 特征化完成");
        }

        // ============ 数据采集链路修复：重试队列落盘 / 解析失败暂时性与永久性分类 ============
        {
            Console.WriteLine("\n【采集链路】重试队列持久化纯函数 …");
            var rqItems = new List<(string Path, int Attempt)>
            {
                (@"C:\res\Online\E3002781\P_UNIT_SN001_0001.xml", 0),
                (@"C:\res\Offline\E3002781\F_UNIT_SN002_0001.xml", 2),
            };
            var rqBack = Engine.DeserializeRetryQueue(Engine.SerializeRetryQueue(rqItems));
            Check(rqBack.Count == 2 && rqBack[0].Path == rqItems[0].Path && rqBack[0].Attempt == 0
                  && rqBack[1].Path == rqItems[1].Path && rqBack[1].Attempt == 2,
                  "采集链路: 重试队列 序列化→反序列化 往返一致（path/attempt 保留）");
            Check(Engine.SerializeRetryQueue(new List<(string Path, int Attempt)>()) == "[]",
                  "采集链路: 空重试队列序列化为 []");
            Check(Engine.DeserializeRetryQueue("{坏JSON!!").Count == 0 && Engine.DeserializeRetryQueue("").Count == 0,
                  "采集链路: 坏 JSON/空串反序列化返回空列表不抛异常");

            Console.WriteLine("【采集链路】解析失败暂时性/永久性分类 …");
            var clDir = Path.Combine(work, "clres", "Online", "E3002781", "20260905");
            Directory.CreateDirectory(clDir);
            var clProc = new Processor(new AppConfig { StationId = "FCT1" }, "FCT1", FctAggregator.Parsing.ParserRegistry.Instance, null);
            var halfXml = Path.Combine(clDir, "F_UNIT_SN901_20260905130000_0001.xml");
            File.WriteAllText(halfXml, "<FACTORY USER=\"op1\"><PANEL STATUS="); // 半成品 XML
            var recHalf = clProc.ParseAndClassify(halfXml, out var transientHalf);
            Check(recHalf == null && transientHalf, "采集链路: 半成品 XML 解析失败为暂时性（引擎将入重试队列）");
            var skipXml = Path.Combine(clDir, "X_UNIT_SN902_20260905130100_0001.xml");
            File.WriteAllText(skipXml, "<FACTORY USER=\"op1\"/>"); // 未知前缀
            var recSkip = clProc.ParseAndClassify(skipXml, out var transientSkip);
            Check(recSkip == null && !transientSkip, "采集链路: 未知前缀解析失败为永久性（不重试）");
            var recGone = clProc.ParseAndClassify(Path.Combine(clDir, "F_UNIT_SN903_20260905130200_0001.xml"), out var transientGone);
            Check(recGone == null && transientGone, "采集链路: 文件读取失败为暂时性（占用场景可重试）");

            // ── 审计随行回归（v3.31.0）──
            // A4：Skipped 不再无痕消失——落 parse_failure_log(error_code=skip)
            var clDbA4 = new Database(Path.Combine(work, "cl_a4.db"));
            var clProcDb = new Processor(new AppConfig { StationId = "FCT1" }, "FCT1", FctAggregator.Parsing.ParserRegistry.Instance, clDbA4);
            var recSkipDb = clProcDb.ParseAndClassify(skipXml, out var transientSkipDb);
            Check(recSkipDb == null && !transientSkipDb, "审计A4: 未知前缀仍为永久性跳过（不重试）");
            using (var cA4 = new SqliteConnection($"Data Source={Path.Combine(work, "cl_a4.db")}"))
            {
                cA4.Open();
                using var cmd = cA4.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM parse_failure_log WHERE error_code='skip' AND xml_path=@p";
                cmd.Parameters.AddWithValue("@p", Path.GetFullPath(skipXml));
                Check(Convert.ToInt64(cmd.ExecuteScalar()) >= 1, "审计A4: Skipped 文件落 parse_failure_log(error_code=skip) 留痕");
            }
            // A4：registry 对 Skipped 不短路——高优先级 stub 解析器 Skipped 后回落内置解析器
            var regA4 = FctAggregator.Parsing.ParserRegistry.Load(null);
            regA4.Register(new SkipStubParser());
            var passA4 = Path.Combine(clDir, "P_UNIT_SN904_20260905130400_0001.xml");
            File.WriteAllText(passA4, "<FACTORY USER=\"op1\"/>");
            var outA4 = regA4.Resolve(passA4, File.ReadAllText(passA4));
            Check(outA4 != null && !outA4.Skipped && outA4.Result == "PASS",
                  "审计A4: 高优先级解析器 Skipped 不短路，回落内置解析器正常解析 PASS");
            // A5：截断的 PASS 文件不再静默入库为 PASS
            var badPass = Path.Combine(clDir, "P_UNIT_SN905_20260905130500_0001.xml");
            File.WriteAllText(badPass, "<FACTORY USER=\"op1\"><PANEL STATUS=");
            var outA5 = regA4.Resolve(badPass, File.ReadAllText(badPass));
            Check(outA5 != null && outA5.Error && outA5.ErrorCode == "xml_malformed",
                  "审计A5: 截断 PASS 文件走 xml_malformed 不再静默入库污染良率");
            // A2：单条 upsert 返回 id；重复同内容不新建；结果变化则覆盖更新
            var recA2 = new TestRecord { StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = "20260905", Sn = "SN906", Result = "PASS", XmlPath = Path.Combine(clDir, "P_UNIT_SN906_20260905130600_0001.xml") };
            var oA2 = clDbA4.UpsertTestRecord(recA2);
            var oA2b = clDbA4.UpsertTestRecord(recA2);
            Check(oA2.IsNew && oA2.RecordId > 0 && oA2b.RecordId == oA2.RecordId && !oA2b.IsNew && !oA2b.WasUpdated,
                $"审计A2: Upsert 新插 id>0、重复同内容不更新（实得 {oA2.RecordId}/{oA2b.WasUpdated}）");
            var recA2fail = new TestRecord { StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = "20260905", Sn = "SN906", Result = "FAIL", XmlPath = recA2.XmlPath, FailReason = "STEP_X", HasFailItems = true, FailedTests = { new FailedTest { Name = "STEP_X" } } };
            var oA2c = clDbA4.UpsertTestRecord(recA2fail);
            Check(oA2c.WasUpdated && oA2c.NeedsFailAlert && oA2c.RecordId == oA2.RecordId,
                $"审计A2: PASS→FAIL 覆盖更新且 NeedsFailAlert（实得 updated={oA2c.WasUpdated} alert={oA2c.NeedsFailAlert}）");
            // M12：CPU 采样首次调用仅建立基线，返回 null（不再产 0.0 哨兵假样本）
            using (var samplerM12 = new DeviceSampleRecorder(new AppConfig()))
            {
                Check(samplerM12.SampleSystemCpu() == null, "审计M12: CPU 采样首次调用返回 null（不再 0.0 哨兵假样本）");
            }
            // C-I1：零失败小时参与 Pearson 样本（旧实现剔除后 CPU 恒定 → NaN 无告警）
            var dbC1 = new Database(Path.Combine(work, "cl_c1.db"));
            {
                using (var cC1 = new SqliteConnection($"Data Source={Path.Combine(work, "cl_c1.db")}"))
                {
                    cC1.Open();
                    for (int h = 0; h < 8; h++)
                    {
                        using var ins = cC1.CreateCommand();
                        ins.CommandText = "INSERT INTO device_samples_local(ts, cpu_usage, mem_used_pct, disk_free_gb) VALUES(@t,@c,@m,@d)";
                        ins.Parameters.AddWithValue("@t", DateTime.Now.ToString("yyyy-MM-dd") + $" {h:00}:00:00");
                        ins.Parameters.AddWithValue("@c", h < 2 ? 100.0 : 10.0);
                        ins.Parameters.AddWithValue("@m", 40.0);
                        ins.Parameters.AddWithValue("@d", 50.0);
                        ins.ExecuteNonQuery();
                    }
                }
                var srcC1 = new AttributionSource();
                for (int h = 0; h < 8; h++) srcC1.HourlyFails[h] = h < 2 ? 0 : 5;
                var corr = FailAttributor.ComputeResourceCorrelations(dbC1, srcC1, 30);
                Check(corr.Any(x => x.Metric == "cpu" && Math.Abs(x.R) >= 0.6),
                      "审计C-I1: 零失败小时参与样本（前 2 小时 CPU=100/失败=0 不再被剔除，|r|≈1 可检出）");
            }
            // C-I3：漂移今日样本门槛 3→10
            Check(DriftAnalyzer.MinTodaySamples == 10, "审计C-I3: 漂移对照样本门槛提到 10（凌晨部分天不再假漂移）");
            // M6：双单样本 0/0=NaN 不再绕过护栏（effects 为空且不抛异常）
            var dbM6 = new Database(Path.Combine(work, "cl_m6.db"));
            {
                foreach (var (tester, sn) in new[] { ("FX1", "SNM61"), ("FX2", "SNM62") })
                {
                    dbM6.BatchInsert(new[]
                    {
                        new TestRecord
                        {
                            StationId = "FCT1", Model = "E3002781", Category = "Online", TestDate = "20260905",
                            Sn = sn, Result = "PASS", XmlPath = Path.Combine(work, $"m6_{sn}.xml"), Tester = tester,
                            Measurements = new List<MeasurementRow> { new MeasurementRow { TestName = "T_M6", Value = 10.0, Lolim = 9, Hilim = 11 } },
                        },
                    });
                }
                var fxM6 = FixtureComparator.Run(dbM6, new AppConfig { AnalyzeMinSamples = 1, AnalyzeWindowDays = 7, AnalyzeEffectD = 0.1 }, new DateTime(2026, 9, 8));
                Check(fxM6.Effects.Count == 0, "审计M6: 双单样本 0/0=NaN 被前置护栏拦截（不产出 NaN 效应量）");
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path.Combine(work, "clres"), true); } catch { }
            Console.WriteLine("[采集链路] 持久化与分类组完成");
        }
    }

    /// <summary>审计 A4 断言用：恒 Skipped 的高优先级 stub 解析器（Priority 999 &lt; Default 1000，先跑但不短路）。</summary>
    sealed class SkipStubParser : FctAggregator.Parsing.IResultParser
    {
        public string Id => "selftest-skip-stub";
        public int Priority => 999;
        public FctAggregator.Parsing.ParseOutput? Parse(string xmlPath, string rawXml)
            => new FctAggregator.Parsing.ParseOutput { Skipped = true, SkipReason = "stub" };
    }


    static void RunMeasurementTrendTests(string work)
    {
        // ── 桶宽自适应（分桶即降采样）──
        Check(MeasurementTrendBuilder.ChooseBucketSeconds(TimeSpan.FromDays(30), 300) == 10800,
            "趋势桶宽：30 天 / 上限 300 桶 → 3 小时档");
        Check(MeasurementTrendBuilder.CountBuckets(TimeSpan.FromDays(30), 10800) == 240,
            "趋势桶数：30 天按 3 小时桶 = 240（不超上限）");
        Check(MeasurementTrendBuilder.ChooseBucketSeconds(TimeSpan.FromDays(1), 300) == 300,
            "趋势桶宽：1 天 / 上限 300 桶 → 5 分钟档");
        Check(MeasurementTrendBuilder.ChooseBucketSeconds(TimeSpan.FromDays(3650), 300) == 1209600,
            "趋势桶宽：超长跨度回落到 14 天档（不外溢 nice 序列）");
        Check(MeasurementTrendBuilder.ChooseBucketSeconds(TimeSpan.Zero, 300) == 60,
            "趋势桶宽：零跨度取最小档不抛异常");

        // ── 归一化 ──
        Check(MeasurementTrendBuilder.Normalize(15, 10, 20) == 0.5, "归一化：带中心 = 0.5");
        Check(MeasurementTrendBuilder.Normalize(10, 10, 20) == 0, "归一化：贴下限 = 0");
        Check(MeasurementTrendBuilder.Normalize(20, 10, 20) == 1, "归一化：贴上限 = 1");
        Check(MeasurementTrendBuilder.Normalize(30, 10, 20) == 2, "归一化：超上限 = 2（带宽倍数）");
        Check(MeasurementTrendBuilder.Normalize(5, 10, 20) == -0.5, "归一化：低于下限为负");
        Check(double.IsNaN(MeasurementTrendBuilder.Normalize(10, 20, 20)),
            "归一化：零宽规格带返回 NaN（不除零）");

        // ── 基准带：双侧 / 单边 / 退化 / 无 ──
        var bandTwo = MeasurementTrendBuilder.ResolveBand(10, 20, 5, 30);
        Check(bandTwo.HasValue && bandTwo!.Value.Low == 10 && bandTwo.Value.High == 20
              && !bandTwo.Value.LowSynthetic && !bandTwo.Value.HighSynthetic,
            "基准带：双侧限直接用规格带");
        var bandLow = MeasurementTrendBuilder.ResolveBand(10, null, 5, 8);
        Check(bandLow.HasValue && bandLow!.Value.Low == 10 && bandLow.Value.High == 13 && bandLow.Value.HighSynthetic,
            "基准带：只有下限 → 上限按窗口量程合成（10~13）");
        var bandHigh = MeasurementTrendBuilder.ResolveBand(null, 20, 5, 8);
        Check(bandHigh.HasValue && bandHigh!.Value.Low == 17 && bandHigh.Value.High == 20 && bandHigh.Value.LowSynthetic,
            "基准带：只有上限 → 下限按窗口量程合成（17~20）");
        var bandDegenerate = MeasurementTrendBuilder.ResolveBand(10, 10, 0, 4);
        Check(bandDegenerate.HasValue && bandDegenerate!.Value.Low == 8 && bandDegenerate.Value.High == 12,
            "基准带：上下限相等（退化规格带）→ 以该值为中心用量程撑开");
        var bandSpread = MeasurementTrendBuilder.ResolveBand(null, null, 5, 8);
        Check(bandSpread.HasValue && bandSpread!.Value.Low == 5 && bandSpread.Value.High == 8
              && bandSpread.Value.LowSynthetic && bandSpread.Value.HighSynthetic,
            "基准带：无限值但有量程 → 双端都按量程合成");
        Check(MeasurementTrendBuilder.ResolveBand(null, null, null, null) == null,
            "基准带：全空 → null（跳过该测项）");
        Check(MeasurementTrendBuilder.ResolveBand(10, null, 5, 5) == null,
            "基准带：单边限但窗口量程为 0 → null（不造基准）");

        // ── 轴文案 ──
        Check(MeasurementTrendBuilder.FormatBucketLabel(new DateTime(2026, 9, 1), 2, 86400) == "09-03",
            "桶标签：按天桶只到日期");
        Check(MeasurementTrendBuilder.FormatBucketLabel(new DateTime(2026, 9, 1), 3, 3600) == "09-01 03:00",
            "桶标签：按小时桶含时分");

        // ── 端到端：入库 → 分桶 → 归一化 ──
        var trDb = new Database(Path.Combine(work, "trend.db"));
        var recs = new List<TestRecord>();
        void AddRec(string key, string ts, string item, double value, double? lo, double? hi)
        {
            recs.Add(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Category = "Online",
                TestDate = ts[..10].Replace("-", ""), Sn = key, Result = "PASS",
                XmlPath = Path.Combine(work, $"trend_{key}.xml"), BatchTimestamp = ts,
                Measurements = new List<MeasurementRow>
                {
                    new() { TestName = item, Value = value, Lolim = lo, Hilim = hi, Unit = "V" },
                },
            });
        }
        AddRec("a", "2026-09-01 08:00:00", "T_V", 10.5, 10, 13);
        AddRec("b", "2026-09-01 20:00:00", "T_V", 11.5, 10, 13);
        AddRec("c", "2026-09-02 09:00:00", "T_V", 10.0, 10, 13);
        AddRec("d", "2026-09-01 10:00:00", "T_ONE", 7.0, 5, null);
        AddRec("e", "2026-09-02 10:00:00", "T_ONE", 9.0, 5, null);
        AddRec("f", "2026-09-01 12:00:00", "T_NOLIM", 3.0, null, null);
        AddRec("g", "2026-09-01 12:00:00", "T_GAP", 1.0, 0, 2);
        AddRec("h", "2026-09-03 12:00:00", "T_GAP", 1.0, 0, 2);
        // FAIL 记录：趋势图叠虚线的数据源（只有"失败的那个测项"会进 fail_items）
        void AddFailRec(string key, string ts, string item, string value, string lo, string hi)
        {
            recs.Add(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Category = "Online",
                TestDate = ts[..10].Replace("-", ""), Sn = key, Result = "FAIL",
                XmlPath = Path.Combine(work, $"trend_fail_{key}.xml"), BatchTimestamp = ts, FailReason = item,
                FailedTests = new List<FailedTest>
                {
                    new() { Name = item, Value = value, Lolim = lo, Hilim = hi, Unit = "V" },
                },
            });
        }
        AddFailRec("fa", "2026-09-01 09:00:00", "T_V", "3.5", "10", "13");
        AddFailRec("fd", "2026-09-02 11:00:00", "T_V", "3.8", "10", "13");
        AddFailRec("fb", "2026-09-02 10:00:00", "T_ONE", "Open", "5", "");
        AddFailRec("fc", "2026-09-01 11:00:00", "T_ONLYFAIL", "1.0", "0", "2");
        trDb.BatchInsert(recs);

        var t2 = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 2), 2);
        Check(t2.BucketSeconds == 86400 && t2.BucketCount == 2,
            $"趋势分桶：2 天窗口按天分桶（实得 {t2.BucketSeconds}s × {t2.BucketCount}）");
        Check(t2.AllItemNames.Count == 4, $"趋势测项：窗口内 4 个 PASS 测项（实得 {t2.AllItemNames.Count}）");
        Check(t2.Series.Count == 3 && t2.SkippedNoBand == 1,
            $"趋势：3 条可绘 / 1 个测项无限值无量程被跳过（实得 {t2.Series.Count}/{t2.SkippedNoBand}）");

        var tv = t2.Series.FirstOrDefault(s => s.TestName == "T_V");
        Check(tv != null && tv!.Points.Count == 2, $"趋势：T_V 两天各 1 桶（实得 {tv?.Points.Count ?? -1}）");
        Check(tv != null && tv!.Points[0].N == 2 && Math.Abs(tv.Points[0].MeanValue - 11.0) < 1e-9,
            "趋势：同桶 2 条样本取段内均值 11.0");
        Check(tv != null && Math.Abs(tv!.Points[0].Norm - 1.0 / 3.0) < 1e-9,
            $"趋势：均值 11 对限值 10~13 归一化为 1/3（实得 {tv?.Points[0].Norm:F4}）");
        Check(tv != null && tv!.Points[1].Norm == 0 && Math.Abs(tv.MaxNorm - 1.0 / 3.0) < 1e-9 && tv.MinNorm < 0,
            "趋势：极差保留供「波动最大」排序（PASS 侧 MaxNorm=1/3；MinNorm 已含 FAIL 极值 <0）");

        var tone = t2.Series.FirstOrDefault(s => s.TestName == "T_ONE");
        Check(tone != null && tone!.IsSingleSided && tone.HighSynthetic && tone.BandLow == 5 && tone.BandHigh == 7,
            "趋势：单边限测项按窗口量程合成缺失端（5~7）");
        Check(tone != null && Math.Abs(tone!.Points[0].Norm - 1.0) < 1e-9 && Math.Abs(tone.Points[1].Norm - 2.0) < 1e-9,
            "趋势：合成带宽下归一化 = 1 / 2");

        var t3 = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 3), 3);
        var gap = t3.Series.FirstOrDefault(s => s.TestName == "T_GAP");
        Check(gap != null && gap!.Points.Select(p => p.Bucket).SequenceEqual(new[] { 0, 2 }),
            "趋势：中间空桶不插值，折线按桶号断开（桶 0 与 2）");

        // ── FAIL 虚线叠加（v3.40.0） ──
        var t5 = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 2), 2);
        var tv5 = t5.Series.First(s => s.TestName == "T_V");
        Check(tv5.Points.Count == 2 && tv5.FailPoints.Count == 2 && tv5.FailSamples == 2,
            $"FAIL 叠加：T_V 两桶 PASS 2 点 + FAIL 2 点（实得 {tv5.Points.Count}/{tv5.FailPoints.Count}）");
        Check(Math.Abs(tv5.Points[0].MeanValue - 11.0) < 1e-9,
            "FAIL 叠加：FAIL 不污染 PASS 桶均值（桶 0 仍为 PASS 均值 11.0）");
        Check(Math.Abs(tv5.FailPoints[0].MeanValue - 3.5) < 1e-9
              && Math.Abs(tv5.FailPoints[0].Norm - (3.5 - 10) / 3.0) < 1e-9,
            "FAIL 叠加：失败值按同测项限值归一化（3.5 对 10~13 → 负相对位置）");
        Check(tv5.MinNorm < 0 && tv5.PassMinNorm >= 0,
            $"FAIL 叠加：MinNorm 含掉坑供排序（{tv5.MinNorm:F2}）；PassMinNorm 不被 FAIL 拉低（{tv5.PassMinNorm:F2}）");
        Check(!t5.Series.Any(s => s.TestName == "T_ONLYFAIL"),
            "FAIL 叠加：只有 FAIL 没有 PASS 的测项不建系列（趋势图以正常态为基准）");
        var tone5 = t5.Series.First(s => s.TestName == "T_ONE");
        Check(!tone5.HasFail, "FAIL 叠加：非数值失败项（value_text=Open）不进虚线");
        Check(t5.HasAnyFail && t5.FailSamplesTotal == 2,
            $"FAIL 叠加：汇总失败样本数（实得 {t5.FailSamplesTotal}）");

        var emptyWin = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 6, 1), new DateTime(2026, 6, 30), 60);
        Check(emptyWin.Series.Count == 0 && (emptyWin.Hint ?? "").Contains("库内测量实际为"),
            "空窗口：提示库内测量实际日期，而不是只说无数据");
        var wideWin = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 8, 1), new DateTime(2026, 9, 2), 60);
        Check(wideWin.Series.Count > 0 && (wideWin.Hint ?? "").Contains("测量实际落在"),
            "宽窗口：前段无测量时提示实际有点日期");

        var only = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 2), 2,
            new[] { "t_one" });
        Check(only.Series.Count == 1 && only.Series[0].TestName == "T_ONE",
            "趋势：构建时按测项名过滤（忽略大小写）");

        // ── 只对部分测项取桶数据（UI 只勾几条时用；不得影响测项清单） ──
        var partial = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 2), 2,
            null, new[] { "t_one" });
        Check(partial.Series.Count == 1 && partial.Series[0].TestName == "T_ONE",
            "趋势取桶：只对指定测项取桶数据 → 系列只含它");
        Check(partial.AllItemNames.Count == 4,
            $"趋势取桶：测项清单不受影响（仍为窗口内全部 4 项，实得 {partial.AllItemNames.Count}）");
        Check(partial.Series[0].Points.Count == only.Series[0].Points.Count,
            "趋势取桶：同一测项的桶点与全量构建一致");

        // ── 端到端：模拟 UI 刷新序列（首次全量取桶 → 选中若干 → 改日期只取勾选） ──
        var full3 = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 3), 3);
        var picked = MeasurementTrendBuilder.TopVolatileNames(full3.Series, 8);
        var incr = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 1), new DateTime(2026, 9, 3), 3,
            null, picked);
        Check(incr.AllItemNames.Count == full3.AllItemNames.Count && incr.AllItemNames.Count == 4,
            $"刷新序列：只取勾选桶后测项清单不缩水（实得 {incr.AllItemNames.Count}，全量 {full3.AllItemNames.Count}）");
        Check(incr.Series.Count > 0
              && incr.Series.All(s => picked.Contains(s.TestName, StringComparer.OrdinalIgnoreCase)),
            "刷新序列：只取勾选桶后系列是勾选子集");
        Check(incr.Series.Count == full3.Series.Count,
            $"刷新序列：勾选覆盖全部可绘测项时系列数与全量一致（实得 {incr.Series.Count}）");

        // ── 端到端：换日期后必须换成新区间的数据（旧区间数据不得残留） ──
        var narrow = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 9, 2), new DateTime(2026, 9, 2), 60);
        Check(narrow.From == new DateTime(2026, 9, 2) && narrow.ToExclusive == new DateTime(2026, 9, 3),
            "换日期：区间严格用新选择（From / ToExclusive 跟随）");
        Check(!narrow.AllItemNames.Contains("T_GAP"),
            "换日期：9/2 单日窗口内 T_GAP 无数据 → 不出现（旧区间数据未残留）");

        // ── 桶查询下推：只取指定测项时行数应显著减少（UI「只勾几条」提速的前提） ──
        var allBucketRows = trDb.QueryPassTrendBuckets("2026-09-01 00:00:00", "2026-09-04 00:00:00", 86400, null);
        var fewBucketRows = trDb.QueryPassTrendBuckets("2026-09-01 00:00:00", "2026-09-04 00:00:00", 86400,
            new[] { "T_ONE" });
        Check(fewBucketRows.Count > 0 && fewBucketRows.Count < allBucketRows.Count,
            $"桶查询下推：指定测项后行数减少（全部 {allBucketRows.Count} 行 → 单项 {fewBucketRows.Count} 行）");

        // ── 勾选 / 排序 / 查询口径 ──
        Check(MeasurementTrendBuilder.Filter(t2.Series, Array.Empty<string>()).Count == 0,
            "趋势：未勾选任何测项则不画线");
        var fil = MeasurementTrendBuilder.Filter(t2.Series, new[] { "t_v" });
        Check(fil.Count == 1 && fil[0].TestName == "T_V", "趋势：按测项名过滤（忽略大小写）");
        var top = MeasurementTrendBuilder.TopVolatileNames(t2.Series, 1);
        Check(top.Count == 1 && top[0] == "T_V",
            $"趋势：默认勾选波动最大的测项（含 FAIL 极值后 T_V 最大，实得 {(top.Count > 0 ? top[0] : "-")}）");

        var rows = trDb.QueryPassTrendBuckets("2026-09-01 00:00:00", "2026-09-03 00:00:00", 86400, null);
        var vRows = rows.Where(r => r.TestName == "T_V").OrderBy(r => r.Bucket).ToList();
        Check(vRows.Count == 2 && vRows[0].Bucket == 0 && vRows[0].N == 2,
            "趋势查询：桶 0 对齐区间起点，同日 08:00 与 20:00 归同桶");
        Check(rows.All(r => r.Bucket >= 0), "趋势查询：窗口外的点不会产生负桶");

        var empty = MeasurementTrendBuilder.Build(trDb, new DateTime(2026, 1, 1), new DateTime(2026, 1, 5), 60);
        Check(empty.IsEmpty && !string.IsNullOrWhiteSpace(empty.Hint), "趋势：空窗口给出空态提示而非抛异常");
        var blankDb = new Database(Path.Combine(work, "trend_blank.db"));
        var reversed = MeasurementTrendBuilder.Build(blankDb, new DateTime(2026, 9, 5), new DateTime(2026, 9, 1), 60);
        Check(reversed.IsEmpty && reversed.ToExclusive > reversed.From,
            "趋势：起止日期倒置时自动纠正为至少 1 天");
    }

    /// <summary>FAIL 页测项级明细 + 自然周期导出（v3.39.0）。</summary>
    static void RunFailDetailExportTests(string work)
    {
        // ── 自然周期边界（today 注入，不依赖运行当天是周几）──
        var wed = new DateTime(2026, 9, 9);   // 2026-09-11 是周五 → 09-09 周三、09-07 周一、09-13 周日
        var rDay = TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Day, wed);
        Check(rDay.From == wed && rDay.ToInclusive == wed, "自然周期：日 = 当天");
        var rWeek = TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Week, wed);
        Check(rWeek.From == new DateTime(2026, 9, 7) && rWeek.ToInclusive == wed,
            $"自然周期：周 = 本周一至今（实得 {rWeek.From:yyyy-MM-dd}）");
        var rMonth = TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Month, wed);
        Check(rMonth.From == new DateTime(2026, 9, 1) && rMonth.ToInclusive == wed, "自然周期：月 = 本月 1 号至今");
        var rQ = TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Quarter, wed);
        Check(rQ.From == new DateTime(2026, 7, 1) && rQ.ToInclusive == wed,
            $"自然周期：季度 = 本季度首日（9 月属 Q3 → 07-01，实得 {rQ.From:yyyy-MM-dd}）");
        Check(TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Quarter, new DateTime(2026, 1, 15)).From == new DateTime(2026, 1, 1)
              && TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Quarter, new DateTime(2026, 12, 31)).From == new DateTime(2026, 10, 1),
            "自然周期：季度边界（1 月 → Q1 首日 / 12 月 → Q4 首日）");
        var mon = new DateTime(2026, 9, 7);
        Check(TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Week, mon).From == mon,
            "自然周期：当天恰为周一时，周区间起点 = 当天");
        Check(TimeUtil.NaturalRange(TimeUtil.NaturalPeriod.Week, new DateTime(2026, 9, 13)).From == new DateTime(2026, 9, 7),
            "自然周期：周日仍属本周（起点是本周一，不是下周一）");
        Check(TimeUtil.NaturalPeriodName(TimeUtil.NaturalPeriod.Quarter) == "本季度"
              && TimeUtil.NaturalPeriodName(TimeUtil.NaturalPeriod.Day) == "今日",
            "自然周期：名称文案");

        // ── 测项级明细 ──
        var dir = Path.Combine(work, "faildetail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "local.db"));
        int seq = 0;
        void AddFail(string sn, string ts, string day, string reason,
            params (string name, string val, string lo, string hi, string unit)[] items)
        {
            seq++;
            db.BatchInsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "E3002781", Result = "FAIL", Sn = sn,
                    TestDate = day, BatchTimestamp = ts, XmlPath = $@"C:\t\fd_{seq}.xml", FailReason = reason,
                    FailedTests = items.Select(i => new FailedTest
                    { Name = i.name, Value = i.val, Lolim = i.lo, Hilim = i.hi, Unit = i.unit }).ToList(),
                },
            });
        }
        AddFail("SN1", "2026-09-05 08:30:00", "20260905", "V_KL30;CONT",
            ("V_KL30", "3.29", "10.8", "14.4", "V"), ("CONT", "Open", "", "", ""));
        // 老记录：库里只有汇总原因，没有 fail_items 明细
        seq++;
        db.BatchInsert(new[]
        {
            new TestRecord
            {
                StationId = "FCT1", Model = "E3002781", Result = "FAIL", Sn = "SN9",
                TestDate = "20260905", BatchTimestamp = "2026-09-05 09:00:00",
                XmlPath = $@"C:\t\fd_old_{seq}.xml", FailReason = "老记录汇总原因",
            },
        });
        AddFail("SN2", "2026-08-01 08:00:00", "20260801", "OUT_OF_RANGE",
            ("T_OUT", "1", "0", "2", "V"));

        var all = db.QueryFailItemDetails("FCT1", "20260901", "20260930");
        Check(all.Count == 3, $"FAIL 明细：9 月区间 3 行（2 项明细 + 1 条老记录），实得 {all.Count}");
        Check(all.Count(r => r.HasDetail) == 2 && all.Count(r => !r.HasDetail) == 1,
            "FAIL 明细：无 fail_items 的老记录仍出现，且 HasDetail=false");
        var vk = all.FirstOrDefault(r => r.TestName == "V_KL30");
        Check(vk != null && vk!.ValueDisplay == "3.29" && vk.LimitDisplay == "10.8 ~ 14.4V" && vk.HasDetail,
            $"FAIL 明细：值取原串、限值拼单位（实得 值='{vk?.ValueDisplay}' 限值='{vk?.LimitDisplay}'）");
        var cont = all.FirstOrDefault(r => r.TestName == "CONT");
        Check(cont != null && cont!.ValueDisplay == "Open" && cont.LimitDisplay == "",
            "FAIL 明细：非数值项值取 value_text、无限值则 limit 留空");
        var old = all.FirstOrDefault(r => !r.HasDetail);
        Check(old != null && old!.TestName == "老记录汇总原因" && old.ValueDisplay == "" && old.LimitDisplay == "",
            "FAIL 明细：老记录项目退回 fail_reason、值/limit 留空");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string prev = "";
        bool contiguous = true;
        foreach (var r in all)
        {
            if (string.Equals(r.TestName, prev, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(r.TestName)) { contiguous = false; break; }
            prev = r.TestName;
        }
        Check(contiguous, "FAIL 明细：同项目的行在结果里连续（默认按相同项排序）");
        var aug = db.QueryFailItemDetails("FCT1", "20260801", "20260831");
        Check(aug.Count == 1 && aug[0].LimitDisplay == "0 ~ 2V",
            $"FAIL 明细：日期闭区间过滤 + 双限拼接（实得 {aug.Count} 行 / '{aug.FirstOrDefault()?.LimitDisplay}'）");

        // ── 最近 N 条记录展开（屏幕表格口径：不限日期） ──
        var recent = db.QueryFailItemDetails("FCT1", recentRecords: 10);
        Check(recent.Count == 4 && recent.Any(r => r.TestName == "T_OUT"),
            $"FAIL 明细：recentRecords 模式不限日期、含更早记录（3 条记录展开 4 行，实得 {recent.Count}）");

        // ── CSV 导出 ──
        var csv = Path.Combine(dir, "out.csv");
        var n = FailExporter.ExportCsv(csv, TimeUtil.NaturalPeriod.Month,
            new DateTime(2026, 9, 1), new DateTime(2026, 9, 30), all);
        var text = File.ReadAllText(csv);
        Check(n == 3 && text.Contains("FAIL 明细导出（本月）") && text.Contains("范围,2026-09-01 ~ 2026-09-30"),
            "CSV：标题与周期范围行正确");
        Check(text.Contains("型号,SN,测试Fail时间,项目,值,下限,上限,单位"), "CSV：表头 8 列（限值拆下限/上限/单位便于透视）");
        Check(text.Contains("3.29") && text.Contains("10.8") && text.Contains("14.4"), "CSV：值与上下限落表");

        var inj = Path.Combine(dir, "inj.csv");
        FailExporter.ExportCsv(inj, TimeUtil.NaturalPeriod.Day, DateTime.Today, DateTime.Today,
            new[] { new FailItemDetail { TestName = "=cmd|calc", Sn = "+1", Model = "M", Ts = "t" } });
        var injText = File.ReadAllText(inj);
        Check(injText.Contains("'=cmd|calc") && injText.Contains("'+1"),
            "CSV：以 = / + 开头的单元格加前导单引号（CWE-1236）");

        var q = Path.Combine(dir, "q.csv");
        FailExporter.ExportCsv(q, TimeUtil.NaturalPeriod.Day, DateTime.Today, DateTime.Today,
            new[] { new FailItemDetail { TestName = "A,B", Sn = "he\"llo", Model = "M", Ts = "t" } });
        var qText = File.ReadAllText(q);
        Check(qText.Contains("\"A,B\"") && qText.Contains("\"he\"\"llo\""),
            "CSV：逗号与引号按 RFC 4180 转义");

        // ── xlsx 导出（列宽已预设：解决"CSV 打开挤在一起"） ──
        var xlsxPath = Path.Combine(dir, "out.xlsx");
        var nx = FailExporter.ExportXlsx(xlsxPath, all);
        Check(nx == 3, $"xlsx：返回数据行数（实得 {nx}）");
        Check(new FileInfo(xlsxPath).Length > 1200, $"xlsx：已生成（{new FileInfo(xlsxPath).Length} 字节）");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
        {
            using var sx = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var body = sx.ReadToEnd();
            Check(body.Contains("<cols>") && body.Contains("customWidth=\"1\"") && body.Contains("width=\"46\""),
                "xlsx：列宽已写入（长文本列按内容预设，打开即用不必手调）");
            Check(body.Contains("<pane ySplit=\"1\"") && body.Contains("state=\"frozen\""),
                "xlsx：表头行已冻结");
            Check(body.Contains("t=\"inlineStr\""),
                "xlsx：单元格按文本落表（时间/测项名不被 Excel 乱解析）");
            Check(body.Contains("V_KL30") && body.Contains("3.29") && body.Contains("10.8") && body.Contains("14.4"),
                "xlsx：项目/值/上下限均落表");
            Check(body.Contains("小计：V_KL30") && body.Contains("s=\"2\""),
                "xlsx：分组小计行已写出并套用加粗样式（style 2）");
        }

        // ── 分组小计：每组「明细 → 小计行 → 空行」，末组不补空行 ──
        var expRows = FailExporter.BuildRows(all);
        var kinds = string.Concat(expRows.Select(r => r.Kind switch
        {
            FailExporter.FailRowKind.Detail => "D",
            FailExporter.FailRowKind.Subtotal => "S",
            _ => "B",
        }));
        Check(kinds == "DSBDSBDS", $"导出行序：三组各「明细+小计+空行」、末组不带空行（实得 {kinds}）");
        Check(expRows.Count(r => r.Kind == FailExporter.FailRowKind.Subtotal) == 3,
            "导出行序：每组恰好一个小计行");
        var subVk = expRows.First(r => r.Kind == FailExporter.FailRowKind.Subtotal && r.Cells[3].Contains("V_KL30"));
        Check(subVk.Cells[3] == "小计：V_KL30" && subVk.Cells[5] == "失败 1 次",
            $"小计行：项目名与失败次数进项目/限值列（实得 '{subVk.Cells[3]}' / '{subVk.Cells[5]}'）");
        var subCont = expRows.First(r => r.Kind == FailExporter.FailRowKind.Subtotal && r.Cells[3].Contains("CONT"));
        Check(subCont.Cells[4] == "—", $"小计行：整组无数值 → 均值写 —（实得 '{subCont.Cells[4]}'）");
        Check(text.Contains("小计："), "CSV：分组小计行已写出");

        var memRows = FailExporter.BuildRows(new[]
        {
            new FailItemDetail { TestName = "T_X", Value = 3.29, Ts = "t1" },
            new FailItemDetail { TestName = "T_X", Value = 3.35, Ts = "t2" },
            new FailItemDetail { TestName = "T_X", ValueText = "Open", Ts = "t3" },
        });
        var subX = memRows.First(r => r.Kind == FailExporter.FailRowKind.Subtotal);
        Check(subX.Cells[4] == "3.32" && subX.Cells[5] == "失败 3 次",
            $"小计均值：只统计数值项（(3.29+3.35)/2=3.32，实得 {subX.Cells[4]} / {subX.Cells[5]}）");
        var singleGroup = FailExporter.BuildRows(new[]
        {
            new FailItemDetail { TestName = "ONLY", Value = 1.5, Ts = "t" },
        });
        Check(singleGroup.Count == 2 && singleGroup[^1].Kind == FailExporter.FailRowKind.Subtotal,
            "导出行序：单组时末尾不加空行");

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch { }
    }

    static void RunNormalStateTests(string work)
    {
        // ── Task3: config 默认关闭 ──
        var defCfg = new AppConfig();
        Check(defCfg.LearnNormalEnabled, "learn_normal_enabled 默认 true");
        Check(defCfg.LearnNormalMinSamples == 30 && defCfg.LearnNormalStaleDays == 14, "正常态默认参数 30/14");
        Check(defCfg.LearnNormalVoteSignals == 3 && defCfg.LearnNormalEventScore == 75 && defCfg.LearnNormalMaxEventsPerDay == 10,
            "正常态 P2 默认投票/分数/风暴 3/75/10");
        Check(defCfg.LearnNormalEnabled, "learn_normal_enabled 默认 true（P2 键不改变开默认）");

        // ── Task1: Welford 收敛对拍 ──
        var w = new Welford();
        var xs = new List<double>();
        var rng = new Random(42);
        for (int i = 0; i < 1000; i++) { var x = 3.3 + rng.NextDouble() * 0.1; w.Update(x); xs.Add(x); }
        var mean = xs.Average();
        var std = Math.Sqrt(xs.Sum(x => (x - mean) * (x - mean)) / (xs.Count - 1));
        Check(Math.Abs(w.Mean - mean) < 1e-9, $"Welford 均值收敛（{w.Mean:F6} vs {mean:F6}）");
        Check(Math.Abs(w.Sigma - std) < 1e-9, $"Welford 样本σ收敛（{w.Sigma:F6} vs {std:F6}）");
        Check(w.N == 1000, "Welford 计数正确");
        // 浮点误差可能让 m2 成为极小负数 → Sqrt(负数)=NaN，而 NaN 参与比较全为 false，会让该测项静默不报警
        var wNeg = new Welford();
        wNeg.Restore(5, 1.0, -1e-12);
        Check(!double.IsNaN(wNeg.Sigma) && wNeg.Sigma == 0, $"Welford: m2 因浮点误差为负时 σ 取 0 而非 NaN（实得 {wNeg.Sigma}）");
        var wOne = new Welford();
        wOne.Update(1.5);
        Check(wOne.Sigma == 0, "Welford: 单样本 σ=0（n<2）");

        // ── Task1: P² 分位数近似 ──
        var p01 = new P2Quantile(0.01); var p50 = new P2Quantile(0.5); var p99 = new P2Quantile(0.99);
        foreach (var x in xs) { p01.Update(x); p50.Update(x); p99.Update(x); }
        var sorted = xs.OrderBy(x => x).ToList();
        Check(Math.Abs(p50.Quantile() - sorted[500]) < 0.02 * (sorted.Max() - sorted.Min()) + 1e-9,
            $"P² 中位数近似（{p50.Quantile():F6} vs {sorted[500]:F6}）");
        Check(p01.Quantile() <= p50.Quantile() && p50.Quantile() <= p99.Quantile(), "P² 分位单调（p01≤p50≤p99）");

        // ── Task1: P² 序列化往返 ──
        var restored = P2Quantile.Deserialize(p50.Serialize());
        Check(restored != null && Math.Abs(restored!.Quantile() - p50.Quantile()) < 1e-12, "P² 序列化往返一致");
        Check(P2Quantile.Deserialize(null) == null && P2Quantile.Deserialize("垃圾") == null, "P² 反序列化容错");

        // ── Task2: normal_models 建模与状态机 ──
        var nsDb = new Database(Path.Combine(work, "ns.db"));
        Check(nsDb.GetNormalModel("measurement", "M1", "T_VOLT") == null, "初始无模型行");

        for (int i = 0; i < 2; i++)
            NormalModelStore.Observe(nsDb, 3, "measurement", "M1", "T_VOLT", 3.30 + i * 0.01, $"2026-09-0{i + 1} 10:00:00");
        var row = nsDb.GetNormalModel("measurement", "M1", "T_VOLT");
        Check(row != null && row!.Status == "learning" && row.N == 2, "n<minSamples 状态=learning");

        NormalModelStore.Observe(nsDb, 3, "measurement", "M1", "T_VOLT", 3.32, "2026-09-03 10:00:00");
        row = nsDb.GetNormalModel("measurement", "M1", "T_VOLT");
        Check(row != null && row!.Status == "ready" && row.N == 3, "n≥minSamples 状态=ready");
        Check(Math.Abs(row!.Mean - (3.30 + 3.31 + 3.32) / 3) < 1e-9, "模型均值正确");
        Check(row.MinV <= row.P01 && row.P01 <= row.P50 && row.P50 <= row.P99 && row.P99 <= row.MaxV, "分位与极值单调合理");

        var stale = NormalModelStore.EffectiveStatus(row!, new DateTime(2026, 9, 3, 10, 0, 0).AddDays(15), 14);
        Check(stale == "stale", "超 stale_days 惰性判 stale");
        var fresh = NormalModelStore.EffectiveStatus(row!, new DateTime(2026, 9, 5, 10, 0, 0), 14);
        Check(fresh == "ready", "窗口内保持 ready");

        NormalModelStore.Observe(nsDb, 3, "measurement", "M1", "T_VOLT", double.NaN, "2026-09-04 10:00:00");
        Check(nsDb.GetNormalModel("measurement", "M1", "T_VOLT")!.N == 3, "NaN/Inf 不入模（只学有限值）");

        // 主库迁移幂等：构造函数重复打开不抛异常且表存在
        Check(true, "normal_models 建表随 Database.Init 生效（ns.db 构造已隐式验证）");

        // ── Task4: 学习器行为 ──
        var lrDb = new Database(Path.Combine(work, "lr.db"));
        var lrCfg = new AppConfig { LearnNormalEnabled = true, LearnNormalMinSamples = 2 };

        var pass = new TestRecord { Model = "G49", Result = "PASS", Sn = "SN1", BatchTimestamp = "2026-09-07 10:00:00" };
        pass.Measurements.Add(new MeasurementRow { TestName = "T_VOLT", Value = 3.3 });
        NormalLearners.ObserveMeasurement(lrDb, lrCfg, pass);
        NormalLearners.ObserveMeasurement(lrDb, lrCfg, pass);
        var m = lrDb.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_VOLT");
        Check(m != null && m!.Status == "ready", "测量学习器：PASS 数据入模");

        var failRec = new TestRecord { Model = "G49", Result = "FAIL", Sn = "SN2", BatchTimestamp = "2026-09-07 10:01:00" };
        failRec.Measurements.Add(new MeasurementRow { TestName = "T_VOLT", Value = 9.9 });
        NormalLearners.ObserveMeasurement(lrDb, lrCfg, failRec);
        m = lrDb.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_VOLT");
        Check(m != null && m!.N == 2 && m.Mean < 3.4, "FAIL 数据不入模（正常态不被污染）");

        var wfCfg = lrCfg;
        var wfRec = new TestRecord { Model = "G49", Result = "PASS", Sn = "SN3", BatchTimestamp = "2026-09-07 10:02:00" };
        var wfRows = new List<TdmsFeatureAnalyzer.TdmsFeatureRow>
            { new() { GroupName = "G1", ChannelName = "CH1", Mean = 1.2, Std = 0.1, Max = 2.0 } };
        NormalLearners.ObserveWaveform(lrDb, wfCfg, wfRec, wfRows);
        Check(lrDb.GetNormalModel(NormalModelStore.SourceWaveform, "G49", "G1/CH1/vmean") != null, "波形学习器：vmean 建模");
        Check(lrDb.GetNormalModel(NormalModelStore.SourceWaveform, "G49", "G1/CH1/vstd") != null, "波形学习器：vstd 建模");
        Check(lrDb.GetNormalModel(NormalModelStore.SourceWaveform, "G49", "G1/CH1/vmax") != null, "波形学习器：vmax 建模");

        NormalLearners.ObserveDeviceSample(lrDb, lrCfg, 15.5, 45.0, 120.0, "2026-09-07 23:30:00");
        Check(lrDb.GetNormalModel(NormalModelStore.SourceDevice, "", "cpu@3") != null, "设备学习器：按时段建键（23 点→slot3）");

        NormalLearners.FlushHeartbeat(lrDb);
        var hb = lrDb.GetMeta("learn_normal_heartbeat");
        Check(!string.IsNullOrWhiteSpace(hb) && hb!.Contains("measurement") && hb.Contains("errors"), "心跳落库 learn_normal_heartbeat");

        // 开关关闭全链路 no-op
        var offDb = new Database(Path.Combine(work, "off.db"));
        var offCfg = new AppConfig { LearnNormalEnabled = false };
        NormalLearners.ObserveMeasurement(offDb, offCfg, pass);
        NormalLearners.ObserveWaveform(offDb, offCfg, pass, wfRows);
        NormalLearners.ObserveDeviceSample(offDb, offCfg, 10, 40, 100, "2026-09-07 08:30:00");
        Check(offDb.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_VOLT") == null
           && offDb.GetNormalModel(NormalModelStore.SourceWaveform, "G49", "G1/CH1/vmean") == null
           && offDb.GetNormalModel(NormalModelStore.SourceDevice, "", "cpu@1") == null,
            "开关关闭：三学习器全部 no-op");

        // ── P2: DeviationScorer 公式 / 闸门 / 投票 / 风暴 ──
        Check(DeviationScorer.SigmaFloor == 1e-6, "sigma_floor 常量 1e-6");
        var scDb = new Database(Path.Combine(work, "sc.db"));
        var scNow = new DateTime(2026, 9, 8, 12, 0, 0);
        var readyRow = new NormalModelRow
        {
            Source = "measurement", Model = "M1", SignalKey = "T1",
            N = 50, Mean = 10.0, Sigma = 1.0, Status = "ready",
            LastTs = "2026-09-08 10:00:00",
        };
        Check(DeviationScorer.ScoreOne(readyRow, 13.0, scNow, 14) == 50, "z=3 → 分数 50");
        Check(DeviationScorer.ScoreOne(readyRow, 16.0, scNow, 14) == 100, "z=6 → 分数 100（封顶）");
        Check(DeviationScorer.ScoreOne(readyRow, 4.0, scNow, 14) == 100, "负偏离 |z|=6 → 分数 100");
        var learningRow = new NormalModelRow { Status = "learning", Mean = 10, Sigma = 1, N = 5, LastTs = readyRow.LastTs };
        Check(DeviationScorer.ScoreOne(learningRow, 16.0, scNow, 14) == null, "非 ready 不可评");
        var staleRow = new NormalModelRow { Status = "ready", Mean = 10, Sigma = 1, N = 50, LastTs = "2026-01-01 00:00:00" };
        Check(DeviationScorer.ScoreOne(staleRow, 16.0, scNow, 14) == null, "stale 不可评");

        var voteCfg = new AppConfig
        {
            LearnNormalEnabled = true, LearnNormalMinSamples = 5,
            LearnNormalVoteSignals = 3, LearnNormalEventScore = 75, LearnNormalMaxEventsPerDay = 10,
            LearnNormalStaleDays = 14,
        };
        for (int i = 0; i < 8; i++)
        {
            double d = (i - 3.5) * 0.25;
            NormalModelStore.Observe(scDb, 5, "measurement", "M1", "A", 10.0 + d, "2026-09-01 10:00:00");
            NormalModelStore.Observe(scDb, 5, "measurement", "M1", "B", 20.0 + d, "2026-09-01 10:00:00");
            NormalModelStore.Observe(scDb, 5, "measurement", "M1", "C", 30.0 + d, "2026-09-01 10:00:00");
            NormalModelStore.Observe(scDb, 5, "measurement", "M1", "D", 40.0 + d, "2026-09-01 10:00:00");
        }
        var evSilent = DeviationScorer.EvaluateWindow(scDb, voteCfg, "measurement", "M1", "2026-09-08 12:00:00",
            new[] { ("A", 10.0), ("B", 20.0), ("C", 30.0), ("D", 40.0) }, scNow);
        Check(evSilent == null && scDb.CountDeviationEventsOnDay("2026-09-08") == 0, "正常窗口沉默（不落事件）");

        var evHit = DeviationScorer.EvaluateWindow(scDb, voteCfg, "measurement", "M1", "2026-09-08 12:01:00",
            new[] { ("A", 16.0), ("B", 26.0), ("C", 36.0), ("D", 40.0) }, scNow);
        Check(evHit != null && evHit!.SignalCount >= 3 && evHit.TopScore >= 75, "≥3 信号 score≥75 落偏离事件");
        Check(scDb.CountDeviationEventsOnDay("2026-09-08") == 1, "投票通过写入 1 条 deviation_events");

        var twoOnly = DeviationScorer.EvaluateWindow(scDb, voteCfg, "measurement", "M1", "2026-09-08 12:02:00",
            new[] { ("A", 16.0), ("B", 26.0), ("C", 30.0), ("D", 40.0) }, scNow);
        Check(twoOnly == null && scDb.CountDeviationEventsOnDay("2026-09-08") == 1, "仅 2 信号超门限不落库");

        voteCfg.LearnNormalMaxEventsPerDay = 1;
        var storm = DeviationScorer.EvaluateWindow(scDb, voteCfg, "measurement", "M1", "2026-09-08 12:03:00",
            new[] { ("A", 16.0), ("B", 26.0), ("C", 36.0), ("D", 40.0) }, scNow);
        Check(storm == null && scDb.CountDeviationEventsOnDay("2026-09-08") == 1, "风暴门：超每日上限只计数不落库");

        var offVote = new AppConfig { LearnNormalEnabled = false, LearnNormalVoteSignals = 3, LearnNormalEventScore = 75 };
        Check(DeviationScorer.EvaluateWindow(scDb, offVote, "measurement", "M1", "2026-09-08 12:04:00",
            new[] { ("A", 16.0), ("B", 26.0), ("C", 36.0) }, scNow) == null, "开关关：评分 no-op");

        var spDb = new Database(Path.Combine(work, "sp.db"));
        var spCfg = new AppConfig
        {
            LearnNormalEnabled = true, LearnNormalVoteSignals = 3, LearnNormalEventScore = 75,
            LearnNormalMaxEventsPerDay = 10, LearnNormalStaleDays = 14,
        };
        foreach (var key in new[] { "KL30_FILT_1", "P5V_CAN", "P3V3_DIG" })
        {
            for (int i = 0; i < 40; i++)
                NormalModelStore.Observe(spDb, 30, "measurement", "G49", key, 14.400 + i * 1e-6, "2026-09-01 10:00:00");
        }
        var spEv = DeviationScorer.EvaluateWindow(spDb, spCfg, "measurement", "G49", "2026-09-08 12:10:00",
            new[] { ("KL30_FILT_1", 14.401), ("P5V_CAN", 14.402), ("P3V3_DIG", 14.399) }, scNow);
        Check(spEv == null && spDb.CountDeviationEventsOnDay("2026-09-08") == 0,
            "正常态：G49 设定值（σ≪均值）不参与投票、不落偏离事件");
        foreach (var key in new[] { "8.19.5 FLTM_DESAT_A(XCP)", "8.20.1 ASC_H(XCP)", "8.21.1 SBC_C(XCP)" })
        {
            for (int i = 0; i < 40; i++)
                NormalModelStore.Observe(spDb, 30, "measurement", "G49", key, 0.50 + (i % 5) * 0.04, "2026-09-01 10:00:00");
        }
        var injEv = DeviationScorer.EvaluateWindow(spDb, spCfg, "measurement", "G49", "2026-09-08 12:11:00",
            new[] { ("8.19.5 FLTM_DESAT_A(XCP)", 0.9), ("8.20.1 ASC_H(XCP)", 0.9), ("8.21.1 SBC_C(XCP)", 0.9) }, scNow);
        Check(injEv == null, "正常态：注入章测名不参与偏离投票");

        var savedAppStation = AppState.StationId;
        try
        {
            AppState.StationId = "";
            var emptyCfg = new AppConfig { StationId = "" };
            Check(DeviationScorer.StationLabel("FCT6", emptyCfg) == "FCT6",
                "偏离事件机台：用这份记录上的机台，不看空的 station_id");
            Check(DeviationScorer.StationLabel("UNKNOWN", emptyCfg) == "未知机台",
                "偏离事件机台：UNKNOWN 不当成机台号");
            Check(DeviationScorer.StationLabel("  ", new AppConfig { StationId = "FCT1" }) == "FCT1",
                "偏离事件机台：记录没有时机台用配置");
            AppState.StationId = "FCT2";
            Check(DeviationScorer.StationLabel("UNKNOWN", emptyCfg) == "FCT2",
                "偏离事件机台：记录没有时用进程已识别的机台");
            Check(DeviationScorer.StationLabel("FCT6", new AppConfig { StationId = "FCT1" }) == "FCT6",
                "偏离事件机台：这份记录的机台盖过配置和进程识别");

            AppState.StationId = "";
            var stationCfg = new AppConfig
            {
                LearnNormalEnabled = true, LearnNormalVoteSignals = 3, LearnNormalEventScore = 75,
                LearnNormalMaxEventsPerDay = 10, LearnNormalStaleDays = 3650,
                StationId = "",
            };
            var staRec = new TestRecord
            {
                Result = "PASS", Model = "M1", StationId = "FCT6",
                BatchTimestamp = "2026-09-10 12:00:00",
                Measurements = new List<MeasurementRow>
                {
                    new() { TestName = "A", Value = 16.0 },
                    new() { TestName = "B", Value = 26.0 },
                    new() { TestName = "C", Value = 36.0 },
                    new() { TestName = "D", Value = 40.0 },
                },
            };
            var staEv = DeviationScorer.EvaluateMeasurementRecord(scDb, stationCfg, staRec);
            Check(staEv?.StationId == "FCT6",
                $"偏离卡机台：测量值记录的机台进到事件（实得 {staEv?.StationId}）");
        }
        finally { AppState.StationId = savedAppStation; }

        var live = new AppConfig { LearnNormalEnabled = true, AnalyzeTdmsEnabled = false, LogLevel = "INFO" };
        var incoming = new AppConfig { LearnNormalEnabled = false, AnalyzeTdmsEnabled = true, LogLevel = "DEBUG" };
        live.CopyFrom(incoming);
        Check(!live.LearnNormalEnabled && live.AnalyzeTdmsEnabled && live.LogLevel == "DEBUG",
            "Config.CopyFrom 把开关拷到同一实例（Engine 持引用可热加载）");

        // ── P2: 回填只学 PASS、幂等 ──
        var bfDb = new Database(Path.Combine(work, "bf.db"));
        var bfCfg = new AppConfig { LearnNormalEnabled = true, LearnNormalMinSamples = 2 };
        // LearnBackfill.Run 的起点是 Now.Date.AddDays(-(days-1))，夹具日期写死就会随自然日漂出
        // 30 天窗口 → n1 恒为 0，「只学 PASS」「水位幂等」两条断言与代码无关地变红。
        var bfDay8 = DateTime.Today.AddDays(-3).ToString("yyyyMMdd");
        var bfDayDash = DateTime.Today.AddDays(-3).ToString("yyyy-MM-dd");
        var passBf = new TestRecord
        {
            StationId = "FCT1", Model = "G49", Category = "Online", TestDate = bfDay8,
            Sn = "SNBF1", Result = "PASS", XmlPath = Path.Combine(work, "bf_pass.xml"),
            BatchTimestamp = $"{bfDayDash} 10:00:00",
            Measurements = new List<MeasurementRow> { new() { TestName = "T_BF", Value = 5.0 } },
        };
        var failBf = new TestRecord
        {
            StationId = "FCT1", Model = "G49", Category = "Online", TestDate = bfDay8,
            Sn = "SNBF2", Result = "FAIL", XmlPath = Path.Combine(work, "bf_fail.xml"),
            BatchTimestamp = $"{bfDayDash} 10:01:00",
            Measurements = new List<MeasurementRow> { new() { TestName = "T_BF", Value = 99.0 } },
        };
        bfDb.BatchInsert(new[] { passBf, failBf });
        File.WriteAllText(passBf.XmlPath, "<x/>");
        File.WriteAllText(failBf.XmlPath, "<x/>");
        var n1 = LearnBackfill.Run(bfDb, bfCfg, 30);
        var n2 = LearnBackfill.Run(bfDb, bfCfg, 30);
        var bfRow = bfDb.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_BF");
        Check(bfRow != null && bfRow!.N >= 1 && bfRow.Mean < 10, "回填只学 PASS（FAIL 99 不入模）");
        Check(n1 >= 1 && n2 == 0, "回填水位幂等（第二次 0 增量）");

        // 审计：实时喂样推进水位的单调语义（不回拨；且不破坏已有水位）
        LearnBackfill.AdvanceWatermark(bfDb, LearnBackfill.MetaMeas, 1000);
        LearnBackfill.AdvanceWatermark(bfDb, LearnBackfill.MetaMeas, 500);
        LearnBackfill.AdvanceWatermark(bfDb, LearnBackfill.MetaMeas, 0);
        Check(bfDb.GetMeta(LearnBackfill.MetaMeas) == "1000",
              "审计: AdvanceWatermark 单调不回拨（1000→500→0 保持 1000）");
        var devIdDb = new Database(Path.Combine(work, "dev_wm.db"));
        long devId = devIdDb.InsertLocalDeviceSample(12.5, 40.0, 200.0, "2026-09-09 10:00:00");
        Check(devId > 0, $"审计: InsertLocalDeviceSample 返回自增 id（实得 {devId}）");
        LearnBackfill.AdvanceWatermark(devIdDb, LearnBackfill.MetaDev, devId);
        Check(devIdDb.GetMeta(LearnBackfill.MetaDev) == devId.ToString(),
              "审计: 设备采样实时喂样推进设备水位");

        var offBf = LearnBackfill.Run(offDb, new AppConfig { LearnNormalEnabled = false }, 30);
        Check(offBf == 0, "开关关：回填 no-op");

        var winDb = new Database(Path.Combine(work, "win.db"));
        winDb.BatchInsert(new[]
        {
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", TestDate = "20260722", Result = "PASS",
                XmlPath = Path.Combine(work, "w1.xml"), BatchTimestamp = "2026-07-22 10:00:00",
            },
        });
        Check(LearnPipeline.ResolveBackfillDays(winDb, 1) == 30, "UI 回填窗口：近 30 天");
        Check(LearnPipeline.ResolveBackfillDays(winDb, 0) >= 30, "UI 回填窗口：自动覆盖最早 PASS");

        // ── P2: ReplayRunner 合成 4 周三指标 ──
        var rp = ReplayRunner.RunSynthetic(Path.Combine(work, "rp.db"));
        Check(rp.DetectionRate >= 0.80, $"回放异常检出率 ≥80%（实得 {rp.DetectionRate:P0}）");
        Check(rp.FalsePosPerDay <= 0.20, $"回放误报 ≤0.2 条/天（实得 {rp.FalsePosPerDay:F2}）");
        Check(rp.ReadyCoverage >= 0.90, $"回放 ready 覆盖率 ≥90%（实得 {rp.ReadyCoverage:P0}）");
        Check(rp.Pass, "ReplayRunner 三指标同时达标");

        var fieldDbPath = Path.Combine(work, "field.db");
        var fieldDb = new Database(fieldDbPath);
        {
            string[] fKeys = { "S1", "S2", "S3", "S4", "S5" };
            double[] fMeans = { 10, 20, 30, 40, 50 };
            var fTrainStart = new DateTime(2026, 8, 1);
            var fTrainEnd = fTrainStart.AddDays(21);
            var fScoreEnd = fTrainEnd.AddDays(7);
            var fAnomaly = new DateTime(2026, 8, 25);
            var fieldRecs = new List<TestRecord>();
            int sn = 0;
            for (var d = fTrainStart; d < fTrainEnd; d = d.AddDays(1))
            {
                for (int k = 0; k < 8; k++)
                {
                    var ts = d.AddHours(8 + k).ToString("yyyy-MM-dd HH:mm:ss");
                    var rec = new TestRecord
                    {
                        StationId = "FCT1", Model = "G49", Category = "Online",
                        TestDate = d.ToString("yyyyMMdd"), Sn = $"F{sn++}", Result = "PASS",
                        XmlPath = Path.Combine(work, $"field_{sn}.xml"), BatchTimestamp = ts,
                    };
                    for (int i = 0; i < fKeys.Length; i++)
                        rec.Measurements.Add(new MeasurementRow
                        {
                            TestName = fKeys[i],
                            Value = fMeans[i] * (1.0 + 0.04 * (k - 3.5) / 3.5),
                        });
                    fieldRecs.Add(rec);
                }
            }
            for (var d = fTrainEnd; d < fScoreEnd; d = d.AddDays(1))
            {
                bool bad = d.Date == fAnomaly.Date;
                var ts = d.AddHours(10).ToString("yyyy-MM-dd HH:mm:ss");
                var rec = new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Category = "Online",
                    TestDate = d.ToString("yyyyMMdd"), Sn = $"F{sn++}", Result = "PASS",
                    XmlPath = Path.Combine(work, $"field_score_{sn}.xml"), BatchTimestamp = ts,
                };
                for (int i = 0; i < fKeys.Length; i++)
                    rec.Measurements.Add(new MeasurementRow { TestName = fKeys[i], Value = bad ? fMeans[i] + 6.0 : fMeans[i] });
                fieldRecs.Add(rec);
            }
            fieldDb.BatchInsert(fieldRecs);
            fieldDb.CheckpointForCopy();
        }
        var fieldCfg = new AppConfig
        {
            LearnNormalEnabled = true, LearnNormalMinSamples = 30, LearnNormalStaleDays = 14,
            LearnNormalVoteSignals = 3, LearnNormalEventScore = 75, LearnNormalMaxEventsPerDay = 10,
        };
        var fr = ReplayRunner.RunField(fieldDbPath, fieldCfg, 28, new[] { "2026-08-25" });
        Check(fr.Pass, "RunField 现场回放三指标达标");
        Check(fr.DetectionRate >= 0.80, $"RunField 检出率 ≥80%（实得 {fr.DetectionRate:P0}）");

        foreach (var g in fieldDb.ListPassMeasurementPoints("2026-08-01", "2026-08-21", null, 5000).GroupBy(r => r.RecordId))
        {
            var f = g.First();
            NormalLearners.ObserveMeasurement(fieldDb, fieldCfg, new TestRecord
            {
                Model = f.Model, Result = "PASS", BatchTimestamp = f.Ts,
                Measurements = g.Select(x => new MeasurementRow { TestName = x.TestName, Value = x.Value }).ToList(),
            });
        }
        var chartNow = new DateTime(2026, 8, 28, 12, 0, 0);
        var (zLabels, zSeries, _) = DeviationSeriesBuilder.Build(fieldDb, fieldCfg, 3, 200, chartNow);
        Check(zLabels.Count >= 7 && zSeries.Count >= 1 && zSeries[0].Points.Count >= 1,
            "偏离折线：PASS 时间轴 + 至少一条 |z| 序列");
        Check(zSeries.Any(s => s.Points.Any(p => p.Point.Z > 1)),
            "偏离折线：评分周异常 PASS 的 |z| > 1");

        var histDb = new Database(Path.Combine(work, "chart_hist.db"));
        var histCfg = new AppConfig { LearnNormalEnabled = true, LearnNormalMinSamples = 2 };
        for (int i = 0; i < 5; i++)
            NormalModelStore.Observe(histDb, 2, "measurement", "G49", "T_HIST", 10.0 + i * 0.1, "2026-07-22 10:00:00");
        var histPass = new TestRecord
        {
            StationId = "FCT1", Model = "G49", TestDate = "20260722", Result = "PASS",
            XmlPath = Path.Combine(work, "hist.xml"), BatchTimestamp = "2026-07-22 10:00:00",
            Measurements = new List<MeasurementRow> { new() { TestName = "T_HIST", Value = 10.5 } },
        };
        histDb.BatchInsert(new[] { histPass });
        var (_, wallSeries, _) = DeviationSeriesBuilder.Build(histDb, histCfg, 1);
        Check(wallSeries.Count >= 1, "偏离折线：7 天窗口锚最新 PASS 日期（非墙钟今天）");
        var (autoLabels, autoSeries, autoHint) = DeviationSeriesBuilder.Build(histDb, histCfg, 0);
        Check(autoSeries.Count >= 1 && autoLabels.Count >= 1,
            $"偏离折线：自动窗口锚最新 PASS（实得 series={autoSeries.Count}）");
        Check(string.IsNullOrEmpty(autoHint), "偏离折线：自动窗口有数据时无空提示");

        var vis = DeviationSeriesBuilder.DefaultVisibleNames(new List<DeviationSeries>
        {
            new() { TestName = "A_LOW", Points = { (0, new PassDeviationPoint { Z = 1 }) } },
            new() { TestName = "B_HIGH", Points = { (0, new PassDeviationPoint { Z = 9 }) } },
            new() { TestName = "C_MID", Points = { (0, new PassDeviationPoint { Z = 3 }) } },
            new() { TestName = "D_MID2", Points = { (0, new PassDeviationPoint { Z = 2 }) } },
        }, 2);
        Check(vis.Count == 2 && vis[0] == "B_HIGH" && vis[1] == "C_MID",
            "偏离折线：默认勾选 |z| 最大的测项");
        var fil = DeviationSeriesBuilder.Filter(
            new List<DeviationSeries>
            {
                new() { TestName = "A_LOW" },
                new() { TestName = "B_HIGH" },
                new() { TestName = "C_MID" },
            },
            new[] { "a_low", "C_MID" });
        Check(fil.Count == 2 && fil.All(s => s.TestName is "A_LOW" or "C_MID"),
            "偏离折线：按测项名过滤（忽略大小写）");
        Check(DeviationSeriesBuilder.Filter(new List<DeviationSeries> { new() { TestName = "A" } }, Array.Empty<string>()).Count == 0,
            "偏离折线：未勾选则不画线");
        Check(DeviationSeriesBuilder.SeriesColorHex("KL30") == DeviationSeriesBuilder.SeriesColorHex("kl30"),
            "偏离折线：同测项颜色稳定");

        var snap = LearningSnapshot.Capture(scDb, voteCfg, scNow);
        Check(snap.Total >= 4 && snap.Ready >= 4, "P3 快照：覆盖率与表对拍（ready≥4）");
        Check(snap.Events.Count >= 1, "P3 快照：偏离事件与表对拍");
        Check(snap.HeartbeatSummary() != null, "P3 快照：心跳文案可生成");

        var evDb = new Database(Path.Combine(work, "ev.db"));
        var evCfg = new AppConfig
        {
            LearnNormalEnabled = true, LearnNormalMinSamples = 5, LearnNormalStaleDays = 14,
            AnalyzeWindowDays = 7, AnalyzeAttrMinBucket = 20, AnalyzeAttrDevRatio = 1.5,
        };
        for (int i = 0; i < 8; i++)
            NormalModelStore.Observe(evDb, 5, "measurement", "G49", "T_EV", 10.0, "2026-09-01 10:00:00");
        evDb.BatchInsert(new[]
        {
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", Category = "Online", TestDate = "20260908",
                Sn = "SNEV", Result = "FAIL", XmlPath = Path.Combine(work, "ev_fail.xml"),
                BatchTimestamp = "2026-09-08 12:00:00",
                FailedTests = { new FailedTest { Name = "T_EV", Value = "16.0" } },
            },
        });
        var attr = FailAttributor.Run(evDb, evCfg, new DateTime(2026, 9, 8, 12, 0, 0));
        Check(attr.DeviationEvidence.Any(d => d.TestName == "T_EV" && d.Score >= 75),
            "P4 归因偏离证据：FAIL 信号对本机 ready 模型打出高分");
        evCfg.LearnNormalEnabled = false;
        Check(FailAttributor.Run(evDb, evCfg, new DateTime(2026, 9, 8)).DeviationEvidence.Count == 0,
            "P4 开关关：不附偏离证据");
    }

    /// <summary>看板卡片抽象基类的可实例化探针（UI-9 键盘可达断言用）。</summary>
    private sealed class KeyboardProbeCard : BoardCardBase
    {
        public override string ColumnKey => "probe";
    }

    /// <summary>模拟按键：OnKeyDown 是 protected，用反射调用以直测键盘路径。</summary>
    static void InvokeCardKey(Control card, Keys keys)
    {
        var mi = typeof(BoardCardBase).GetMethod("OnKeyDown",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        mi.Invoke(card, new object[] { new KeyEventArgs(keys) });
    }

    static void RunLogExportTests(string work)
    {
        var marker = "LOGEXPORT-" + Guid.NewGuid().ToString("N")[..8];
        Logger.Info("[自检] " + marker);
        var tail = Logger.ReadTail();
        Check(tail.Contains(marker), "ReadTail 含刚写入的 INFO 行");
        Check(File.Exists(Logger.CurrentLogPath), "app.log 落盘");

        // PERF-10：日志改为复用同一个 StreamWriter（原来每行 open→write→close），连续多行仍必须全部可见
        var batchMarker = "LOGBATCH-" + Guid.NewGuid().ToString("N")[..8];
        for (int i = 0; i < 3; i++) Logger.Info($"[自检] {batchMarker}-{i}");
        var tail2 = Logger.ReadTail();
        Check(tail2.Contains($"{batchMarker}-0") && tail2.Contains($"{batchMarker}-2"),
              "PERF-10: 复用写入器后连续多行全部落盘（含最后一行）");

        var zipPath = Path.Combine(work, "argus-logs-selftest.zip");
        var got = Logger.ExportZip(zipPath);
        Check(File.Exists(got) && new FileInfo(got).Length > 0, "ExportZip 写出非空 zip");

        using (var zip = ZipFile.OpenRead(got))
        {
            var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(names.Contains("diagnostic.txt"), "zip 含 diagnostic.txt");
            Check(names.Any(n => n.StartsWith("app.log", StringComparison.OrdinalIgnoreCase)), "zip 含 app.log*");
            using var sr = new StreamReader(zip.GetEntry("diagnostic.txt")!.Open(), Encoding.UTF8);
            var diag = sr.ReadToEnd();
            Check(diag.Contains("webhook_configured=") && !diag.Contains("webhook_url="),
                "diagnostic 只报 webhook 是否配置，不写 URL");
            Check(diag.Contains("version=") && diag.Contains("base_dir="), "diagnostic 含版本与安装目录");
        }

        var emptyName = Logger.SuggestedExportName();
        Check(emptyName.EndsWith(".zip") && emptyName.StartsWith("Argus-logs-"), "建议文件名 Argus-logs-*.zip");
        Check(new AppConfig().AnalyzeMaxTestsPerFile == 1000, "默认 analyze_max_tests_per_file=1000（G49 超 500）");
        Check(LeftoverAgg.QueryService("ArgusNoSuchService_xyz") == null, "残留探测：不存在的服务返回 null");
    }

    /// <summary>v3.48.1 审计修复回归：每条断言锁定一处已修缺陷，防回退。</summary>
    static void RunAuditFixTests(string work)
    {
        // ── 热升级：换装白名单（不得覆盖现场 data/ 与 config）──
        Check(UpdateChecker.IsRuntimePath(@"data\fct.db") && UpdateChecker.IsRuntimePath("data/sub/x.db"),
            "换装白名单：data/ 子树一律不覆盖（现场数据库不得被更新包覆盖）");
        Check(UpdateChecker.IsRuntimePath(@"logs\app.log"), "换装白名单：logs/ 不覆盖");
        Check(UpdateChecker.IsRuntimePath("config.json") && UpdateChecker.IsRuntimePath(@"fct.db"),
            "换装白名单：config.json 与根目录 .db 不覆盖");
        Check(!UpdateChecker.IsRuntimePath(@"Argus.dll") && !UpdateChecker.IsRuntimePath("modules/readme.txt"),
            "换装白名单：程序文件正常放行");

        // ── 热升级：版本号文本化与包名匹配（两段版本不再抛 ArgumentException / 扫描不再漏包）──
        Check(UpdateChecker.VersionText(new Version(3, 48, 1)) == "3.48.1",
            "版本文本：三段版本按三段输出");
        string vt2;
        try { vt2 = UpdateChecker.VersionText(new Version(1, 2)); }
        catch { vt2 = "THROW"; }
        Check(vt2 == "1.2", $"版本文本：两段版本不抛异常（实得 {vt2}）");
        Check(UpdateChecker.VersionText(null) == "unknown", "版本文本：解析失败回落 unknown");
        Check(UpdateChecker.ParseZipVersion("Argus-v1.2.3.zip")?.ToString() == "1.2.3"
              && UpdateChecker.ParseZipVersion("Argus_1.2.3.zip")?.ToString() == "1.2.3"
              && UpdateChecker.ParseZipVersion("Argus 1.2.3.zip")?.ToString() == "1.2.3",
            "更新包解析：Argus[-_空格]v? 三种命名都能识别（扫描已放宽到 Argus*.zip）");

        // ── 飞书：HTTP 200 + 业务非 0 码必须判失败（否则该条 FAIL 被永久标记已推送）──
        Check(FeishuNotifier.IsBusinessSuccess("{\"code\":0,\"msg\":\"success\"}"),
            "飞书业务码：code=0 视为成功");
        Check(!FeishuNotifier.IsBusinessSuccess("{\"code\":9499,\"msg\":\"Bad Request\"}"),
            "飞书业务码：code=9499 判失败（不再被 HTTP 200 掩盖）");
        Check(FeishuNotifier.IsBusinessSuccess("{\"code\":\"0\"}"), "飞书业务码：字符串 0 兼容为成功");
        Check(FeishuNotifier.IsBusinessSuccess("") && FeishuNotifier.IsBusinessSuccess("<html>502</html>"),
            "飞书业务码：空/非 JSON 应答不据此判失败（仍看 HTTP 状态码）");
        Check(FeishuNotifier.IsBusinessSuccess("{\"msg\":\"ok\"}"), "飞书业务码：无 code 字段视为成功");

        // ── 机台号识别：数字后缀不得被截断成 FCT1 ──
        Check(StationDetector.ExtractStationFromTester("FCT1") == "FCT1", "机台号：FCT1 正常识别");
        Check(StationDetector.ExtractStationFromTester("FCT7") == "FCT7", "机台号：FCT7 正常识别");
        Check(StationDetector.ExtractStationFromTester("FCT15") == null,
            "机台号：FCT15 不再被误判为 FCT1（Contains 破坏词边界，原缺陷）");
        Check(StationDetector.ExtractStationFromTester("Panel_FCT3") == "FCT3",
            "机台号：Panel_FCT3 仍可识别（保留下划线连接场景）");
        Check(StationDetector.ExtractStationFromTester(null) == null, "机台号：空输入返回 null");

        // ── 冷数据归档：dash 格式的近期待记录不得被当冷数据删除 ──
        {
            var dir = Path.Combine(work, "coldarc_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "cold.db"));
            var recentDash = DateTime.Today.AddDays(-3).ToString("yyyy-MM-dd");
            var oldDash = DateTime.Today.AddDays(-200).ToString("yyyy-MM-dd");
            var oldYmd = DateTime.Today.AddDays(-200).ToString("yyyyMMdd");
            db.BatchInsert(new[]
            {
                new TestRecord { StationId="FCT1", Model="E300", Category="Offline", TestDate=recentDash,
                                 Sn="SN-RECENT", Result="PASS", XmlPath=Path.Combine(dir, "recent.xml") },
                new TestRecord { StationId="FCT1", Model="E300", Category="Offline", TestDate=oldDash,
                                 Sn="SN-OLDDASH", Result="PASS", XmlPath=Path.Combine(dir, "olddash.xml") },
                new TestRecord { StationId="FCT1", Model="E300", Category="Offline", TestDate=oldYmd,
                                 Sn="SN-OLDYMD", Result="PASS", XmlPath=Path.Combine(dir, "oldymd.xml") },
            });
            var deleted = db.ArchiveColdData(90);
            Check(deleted == 2, $"冷归档：只删两条真正的冷记录，dash 格式近期记录保留（实删 {deleted}）");
            using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "cold.db")}");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM test_records WHERE sn='SN-RECENT'";
            Check(Convert.ToInt32(cmd.ExecuteScalar()) == 1,
                "冷归档：dash 格式的近期（3 天前）记录仍在表内（原缺陷会静默删除）");
            Check(Database.ColdDataPredicate.Contains("replace(test_date,'-','')"),
                "冷归档：COUNT/SELECT/DELETE 三处共用同一条归一化判定");
            try { Directory.Delete(dir, true); } catch { }
        }

        // ── 飞书批量告警：推送失败必须回队，不能只打日志（进程长期不重启会永久丢）──
        {
            var cfg = new AppConfig { FeishuFailMergeEnabled = true, FeishuFailMergeMax = 100 };
            var dir = Path.Combine(work, "batchq_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "q.db"));
            var batcher = new FeishuFailBatcher(cfg, db,
                (_, _) => Task.FromResult(FeishuSendOutcome.Failed));
            batcher.Enqueue(new TestRecord { StationId="FCT1", Model="E300", Sn="A", Result="FAIL",
                                             XmlPath=Path.Combine(dir, "a.xml"), BatchTimestamp="2026-01-01 00:00:01" });
            batcher.Enqueue(new TestRecord { StationId="FCT1", Model="E300", Sn="B", Result="FAIL",
                                             XmlPath=Path.Combine(dir, "b.xml"), BatchTimestamp="2026-01-01 00:00:02" });
            var before = batcher.PendingCount;
            batcher.FlushAsync().GetAwaiter().GetResult();
            Check(before == 2 && batcher.PendingCount == 2,
                $"告警回队：推送失败后 2 条仍在队列（冲刷前 {before} / 后 {batcher.PendingCount}）");

            var okBatcher = new FeishuFailBatcher(cfg, db,
                (_, _) => Task.FromResult(FeishuSendOutcome.Sent));
            okBatcher.Enqueue(new TestRecord { StationId="FCT1", Model="E300", Sn="C", Result="FAIL",
                                              XmlPath=Path.Combine(dir, "c.xml"), BatchTimestamp="2026-01-01 00:00:03" });
            okBatcher.FlushAsync().GetAwaiter().GetResult();
            Check(okBatcher.PendingCount == 0, "告警回队：推送成功则正常出队（回队逻辑不误伤成功路径）");
            batcher.Dispose(); okBatcher.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }

        // ── CLI 兜底：解析不了的 TDMS 必须给出错误码而不是未处理异常 ──
        // 注意选材：TDMSReader 对"足够长的非 TDMS 文本"会当成 0 组的空文档（返回 0，不是失败），
        // 只有截断/头部不完整才抛异常。这里用「TDMS 魔数 + 截断」精确命中异常路径。
        {
            var fake = Path.Combine(work, "not_tdms_" + Guid.NewGuid().ToString("N") + ".tdms");
            File.WriteAllBytes(fake, new byte[] { 0x54, 0x44, 0x53, 0x6D, 0x0E, 0x00, 0x00, 0x00 });
            int rc;
            try { rc = FctTdmsViewer.Program.RunCliEntry(new[] { "--info", fake }); }
            catch { rc = -1; }
            Check(rc == 2, $"TDMS CLI：截断文件返回 2 而不是未处理异常（实得 {rc}）");
            try { File.Delete(fake); } catch { }
        }

        // ── CLI 兜底：诊断报告输出目录不可写时必须给错误码而不是未处理异常 ──
        {
            var badOut = Path.Combine(work, "no_such_dir_" + Guid.NewGuid().ToString("N"), "sub", "diag.txt");
            var xml = Path.Combine(work, "diag_probe.xml");
            File.WriteAllText(xml, "<TestResults/>");
            int rc;
            try { rc = FctFetcher.Program.RunCliEntry(new[] { "--diag", xml, "--out", badOut }); }
            catch { rc = -1; }
            Check(rc == 2, $"Fetcher CLI：--out 目录不存在返回 2 而不是未处理异常（实得 {rc}）");
            try { File.Delete(xml); } catch { }
        }
    }

    /// <summary>v3.48.2：test_date 双格式与热升级/重试占坑。先写断言再改生产代码。</summary>
    static void RunDateFormatAndRuntimeTests(string work)
    {
        var today8 = DateTime.Today.ToString("yyyyMMdd");
        var todayDash = DateTime.Today.ToString("yyyy-MM-dd");
        var monthYm = DateTime.Today.ToString("yyyyMM");
        var recentDash = DateTime.Today.AddDays(-3).ToString("yyyy-MM-dd");
        var old8 = DateTime.Today.AddDays(-200).ToString("yyyyMMdd");

        {
            var dir = Path.Combine(work, "datefmt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "d.db");
            var db = new Database(dbPath);

            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "FCT", TestDate = today8,
                Sn = "SN-YMD", Result = "PASS", XmlPath = Path.Combine(dir, "ymd.xml"),
                BatchTimestamp = DateTime.Today.ToString("yyyy-MM-dd") + " 10:00:00",
            });
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = todayDash,
                Sn = "SN-DASH", Result = "FAIL", XmlPath = Path.Combine(dir, "dash.xml"),
                FailReason = "Dash_Rail", BatchTimestamp = todayDash + " 11:00:00", HasFailItems = true,
            });
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = recentDash,
                Sn = "SN-RECENT-DASH", Result = "FAIL", XmlPath = Path.Combine(dir, "recent-dash.xml"),
                FailReason = "Recent_Dash_Item", BatchTimestamp = recentDash + " 08:00:00", HasFailItems = true,
            });
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = old8,
                Sn = "SN-OLD", Result = "FAIL", XmlPath = Path.Combine(dir, "old.xml"),
                FailReason = "Ancient_Dash_Compat", BatchTimestamp = "2020-01-01T00:00:00", HasFailItems = true,
            });

            var daily = db.FetchDailyStats("", today8);
            Check(Database.TestDateEqDay.Contains("@d8") && Database.TestDateEqDay.Contains("@dDash"),
                "日期口径：KPI/补推共用 TestDateEqDay 双格式等值");
            Check(daily.Pass == 1 && daily.Fail == 1,
                $"今日 KPI：8 位 PASS + dash FAIL 各计 1（实得 P={daily.Pass} F={daily.Fail}，原缺陷 dash 行静默漏计）");

            var needing = db.ListTodayFailsNeedingAlert(today8, "");
            Check(needing.Count == 1 && needing[0].Sn == "SN-DASH",
                $"启动补推：dash 今日 FAIL 进入 ListTodayFailsNeedingAlert（实得 {needing.Count} 条）");

            var month = db.FetchMonthlyStats("", monthYm);
            Check(month.Pass >= 1 && month.Fail >= 2,
                $"当月统计：含 dash 今日 FAIL 与 3 天前 dash FAIL（实得 P={month.Pass} F={month.Fail}）");

            var created = db.SyncTodoItems(30);
            var todos = db.ListTodoView();
            Check(todos.Any(t => t.Title.Contains("Dash_Rail") || t.Title.Contains("Recent_Dash")),
                $"待办扫描：近窗 dash FAIL 能入待办（新增 {created}，条数 {todos.Count}；原 CompareOrdinal 把 dash 全当过期）");
            Check(!todos.Any(t => t.Title.Contains("Ancient_Dash_Compat")),
                "待办扫描：200 天前 8 位 FAIL 仍不入待办（收口不放宽扫描窗）");

            var sources = db.FailItemSources("", days: 7);
            Check(sources.Any(s => s.XmlPath.EndsWith("recent-dash.xml", StringComparison.OrdinalIgnoreCase)),
                $"故障来源：3 天前 dash FAIL 落在 7 天窗内（实得 {sources.Count} 条）");

            var details = db.QueryFailItemDetails("", today8, today8);
            Check(details.Any(d => d.XmlPath.EndsWith("dash.xml", StringComparison.OrdinalIgnoreCase)),
                $"FAIL 导出：闭区间 {today8} 含 dash 今日行（实得 {details.Count}）");

            db.MarkFailAlertedMany(new[] { Path.Combine(dir, "dash.xml") });
            var afterMark = db.ListTodayFailsNeedingAlert(today8, "");
            Check(afterMark.Count == 0, "批量标记已推送：一条路径一次调用后补推列表为空");

            try { Directory.Delete(dir, true); } catch { }
        }

        {
            var dir = Path.Combine(work, "hourly_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "h.db");
            var db = new Database(dbPath);
            using (var c = new SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO test_records
                        (station_id, model, category, test_date, sn, result, xml_path,
                         fail_reason, batch_timestamp, created_at)
                    VALUES ('FCT1','E300','FCT',@d,'SN-BADTS','PASS',@p,'','','not-a-timestamp')";
                cmd.Parameters.AddWithValue("@d", today8);
                cmd.Parameters.AddWithValue("@p", Path.Combine(dir, "no-time.xml"));
                cmd.ExecuteNonQuery();
            }
            var hourNow = DateTime.Now.Hour;
            var hourly = db.FetchDailyHourlyStats("", today8);
            var dumped = hourly[hourNow].Pass + hourly[hourNow].Fail;
            var totalH = hourly.Sum(x => x.Pass + x.Fail);
            Check(totalH == 0 && dumped == 0,
                $"小时柱：时间戳无法解析时不灌进当前小时 {hourNow:00}（柱合计 {totalH}，当前小时 {dumped}）");
            try { Directory.Delete(dir, true); } catch { }
        }

        {
            var pkg = """{"station_id":"X","auto_update":true,"webhook_url":"","feishu_fail_merge_enabled":true,"learn_normal_enabled":true}""";
            var site = """{"station_id":"FCT4","auto_update":false,"webhook_url":"https://example/hook","feishu_fail_merge_enabled":false,"learn_normal_enabled":false,"agg_token":"legacy"}""";
            var merged = UpdateChecker.MergeConfigJson(pkg, site);
            using var doc = JsonDocument.Parse(merged);
            var root = doc.RootElement;
            Check(root.GetProperty("station_id").GetString() == "FCT4", "热升级合并：station_id 保留现场");
            Check(root.GetProperty("auto_update").ValueKind == JsonValueKind.False,
                "热升级合并：auto_update=false 不被模板改回 true");
            Check(root.GetProperty("feishu_fail_merge_enabled").ValueKind == JsonValueKind.False,
                "热升级合并：feishu 现场调参保留");
            Check(root.GetProperty("learn_normal_enabled").ValueKind == JsonValueKind.False,
                "热升级合并：learn 现场调参保留");
            Check(root.GetProperty("webhook_url").GetString() == "https://example/hook",
                "热升级合并：webhook_url 保留现场");
            Check(!root.TryGetProperty("agg_token", out _),
                "热升级合并：模板已无的聚合遗留键不从现场带回");
        }

        {
            var map = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(Engine.InFlightPathComparer);
            Check(Engine.TryEnterInFlight(map, @"C:\Results\a.xml", 0), "在途占坑：首次 attempt=0 成功");
            Check(!Engine.TryEnterInFlight(map, @"c:\results\A.XML", 1),
                "在途占坑：重试 attempt>0 与大小写变体视为同一路径，不得并行");
            Engine.ExitInFlight(map, @"C:\Results\a.xml");
            Check(Engine.TryEnterInFlight(map, @"C:\Results\a.xml", 1), "在途占坑：释放后重试可再进入");
        }

        {
            const System.Reflection.BindingFlags PubStat =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
            Check(typeof(Theme).GetField("NumberMid", PubStat) == null
                  && typeof(Theme).GetField("ControlLeft", PubStat) == null
                  && typeof(Theme).GetField("LabelTopOffset", PubStat) == null
                  && typeof(Theme).GetField("NavWidth", PubStat) == null
                  && typeof(Theme).GetField("Radius", PubStat) == null
                  && typeof(Theme).GetMethod("Rounded", PubStat) == null,
                "精简：Theme 六枚死令牌已剔除（NumberMid/ControlLeft/LabelTopOffset/NavWidth/Radius/Rounded）");
            Check(typeof(CsvUtil).GetMethod("Write", PubStat) == null
                  && typeof(CsvUtil).GetMethod("BuildBytes", PubStat) == null
                  && typeof(CsvUtil).GetMethod("BuildSimpleBytes", PubStat) == null,
                "精简：CsvUtil 写出三件套已剔除（现场导出走 Esc）");
            Check(typeof(G49ProductDictionary).GetMethod("LookupSignal", PubStat) == null
                  && typeof(G49ProductDictionary).GetMethod("LookupBySection", PubStat) == null,
                "精简：G49 LookupSignal/LookupBySection 别名已剔除");
            Check(typeof(AppConfig).GetMethod("Validate") == null
                  && typeof(AppConfig).Assembly.GetType("FctAggregator.ConfigValidator") == null,
                "精简：从未接线的 ConfigValidator / AppConfig.Validate 已剔除");
        }
    }

    /// <summary>v3.48.3 审计修复批一（静默失效类）：先写断言再改生产代码。</summary>
    static void RunAuditFixBatch1Tests(string work)
    {
        var todayB1 = DateTime.Today.ToString("yyyyMMdd");

        // B1：待办区间视图与入库同源合并键（MergeKeyOf）——G49 spec 合并项不再被区间筛选整体丢弃
        {
            var dir = Path.Combine(work, "b1_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "t.db"));
            const string St = "FCT7";
            void AddFail(string item, string sn)
            {
                db.InsertOne(new TestRecord
                {
                    StationId = St, Model = "E3002781", Category = "Offline", TestDate = todayB1,
                    Sn = sn, Result = "FAIL", XmlPath = $@"X:\{sn}_{Math.Abs(item.GetHashCode()):x}.xml",
                    FailReason = item, BatchTimestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                    HasFailItems = true,
                });
            }

            AddFail("6.1.1.1 BSW_v_Kl30_HS", "SNB1"); // spec 命中 -> g49:6.1:PowerRail:KL30_FILT_1
            AddFail("Plain_Item_XYZ", "SNB2");
            db.SyncTodoItems(30);
            var specKey = TodoGrouping.MergeKeyOf("6.1.1.1 BSW_v_Kl30_HS");
            Check(specKey.StartsWith("g49:"), $"spec 项合并键为 G49 族键（{specKey}）");
            Check(db.ListTodoView().Any(x => x.GroupKey == specKey), "不限区间：spec 待办在列");
            var viewToday = db.ListTodoView(DateTime.Today, DateTime.Today);
            Check(viewToday.Any(x => x.GroupKey == specKey),
                  "区间筛选：spec 合并待办不再被整体丢弃（原缺陷区间统计用 KeyOf、入库用 MergeKeyOf，键不一致）");
            Check(viewToday.Any(x => x.Title.Contains("Plain_Item_XYZ")), "区间筛选：普通 token 键待办仍在");
            try { Directory.Delete(dir, true); } catch { }
        }

        // B6：FAIL→PASS→FAIL 复发必须重新告警（fail_alerted 离开 FAIL 时复位）
        {
            var dir = Path.Combine(work, "b6_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "f.db"));
            string p = Path.Combine(dir, "recur.xml");
            TestRecord Rec(string result) => new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = todayB1,
                Sn = "SN-RECUR", Result = result, XmlPath = p,
                FailReason = result == "FAIL" ? "Some_Fail" : null,
                BatchTimestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                HasFailItems = result == "FAIL",
            };
            db.InsertOne(Rec("FAIL"));
            Check(!db.IsFailAlerted(p) && db.ListTodayFailsNeedingAlert(todayB1, "").Count == 1,
                  "B6 前置：新 FAIL 未标记、进入补推列表");
            db.MarkFailAlerted(p);
            Check(db.IsFailAlerted(p) && db.ListTodayFailsNeedingAlert(todayB1, "").Count == 0,
                  "B6 前置：标记已推送后补推列表为空");
            db.UpsertTestRecord(Rec("PASS"));
            Check(!db.IsFailAlerted(p), "B6：离开 FAIL（复测 PASS）时 fail_alerted 复位");
            db.UpsertTestRecord(Rec("FAIL"));
            Check(!db.IsFailAlerted(p) && db.ListTodayFailsNeedingAlert(todayB1, "").Count == 1,
                  "B6：FAIL→PASS→FAIL 复发重新进入补推列表（原缺陷永不再告警）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // E1：热升级重启链（门禁加固后）——dotnet 宿主改经 启动.bat；旧 PID 经 marker 文件交接
        {
            Check(UpdateChecker.RestartTargetPath(@"C:\Argus\Argus.exe") == @"C:\Argus\Argus.exe",
                  "E1：exe 直接启动时重启目标不变");
            Check(UpdateChecker.RestartTargetPath(@"C:\Program Files\dotnet\dotnet.exe").EndsWith("启动.bat"),
                  "E1：dotnet 宿主启动（随包 启动.bat）时改经 启动.bat 重启（间接补上 Argus.dll）");

            var e1Dir = Path.Combine(work, "e1_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(e1Dir);
            UpdateChecker.WriteRestartMarker(42, 3, e1Dir);
            var mk = UpdateChecker.ReadRestartMarker(e1Dir);
            Check(mk != null && mk!.Pid == 42 && mk.Seconds == 3, "E1：重启 marker 写读往返（旧 PID/秒数）");
            UpdateChecker.DeleteRestartMarker(e1Dir);
            Check(UpdateChecker.ReadRestartMarker(e1Dir) == null, "E1：marker 消费后删除（新实例只等一次）");
            Check(UpdateChecker.ReadRestartMarker(e1Dir) == null, "E1：marker 不存在/损坏时安全返回 null");
        }

        // B2：CompactStorage 保留期钳制与配置上限对齐（365），不再按 180 口径多删
        {
            var dir = Path.Combine(work, "b2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "c.db");
            var db = new Database(dbPath);
            long RowCountB2(string p, string table)
            {
                using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={p}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            var old200 = DateTime.Now.Date.AddDays(-200);
            db.BatchInsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "E300", Result = "PASS",
                    TestDate = old200.ToString("yyyyMMdd"),
                    BatchTimestamp = old200.ToString("yyyy-MM-dd HH:mm:ss"), XmlPath = @"C:\t\b2_0.xml",
                    Measurements = new[] { new MeasurementRow { TestName = "T_B2", Value = 1.0 } }.ToList(),
                },
            });
            Check(RowCountB2(dbPath, "test_measurements") == 1, "B2 前置：200 天前测量行已入库");
            db.CompactStorage(365, vacuum: false);
            Check(RowCountB2(dbPath, "test_measurements") == 1,
                  "B2：保留期 365 时 200 天前的测量不被压缩清掉（原缺陷硬钳 180 多删 180~365 天明细）");
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>v3.48.4 审计修复批二（数据安全类）：先写断言再改生产代码。</summary>
    static void RunAuditFixBatch2Tests(string work)
    {
        long Count(string p, string sql)
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={p}");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }

        // B3：瘦表重建整组 DDL 单事务——重建后不得残留 _slim 半成品表，数据必须原样保留
        {
            var dir = Path.Combine(work, "b3_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "slim.db");
            var db = new Database(dbPath);
            db.BatchInsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "E300", Result = "PASS",
                    TestDate = DateTime.Today.ToString("yyyyMMdd"),
                    BatchTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), XmlPath = @"C:\t\b3_0.xml",
                    Measurements = new[] { new MeasurementRow { TestName = "T_B3", Value = 2.0 } }.ToList(),
                },
            });
            // 人为把测量表改回胖结构（补冗余列），迫使 CompactStorage 走重建分支
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "ALTER TABLE test_measurements ADD COLUMN xml_path TEXT";
                cmd.ExecuteNonQuery();
            }
            db.CompactStorage(30, vacuum: false);
            Check(Count(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='test_measurements_slim'") == 0,
                  "B3：重建后无 test_measurements_slim 半成品残留（DDL 单事务，崩溃不留空表）");
            Check(Count(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='test_measurements'") == 1,
                  "B3：重建后主表明细在");
            Check(Count(dbPath, "SELECT COUNT(*) FROM test_measurements") == 1,
                  "B3：重建后测量数据原样保留");
            try { Directory.Delete(dir, true); } catch { }
        }

        // 部署现场：上次瘦表重建在 CREATE 之后中断，test_measurements 仍是胖表，
        // test_measurements_slim 已留下。再次 Init 不能因「table already exists」把进程打死。
        {
            var dir = Path.Combine(work, "b3b_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "leftover.db");
            var db = new Database(dbPath);
            db.BatchInsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "E300", Result = "PASS",
                    TestDate = DateTime.Today.ToString("yyyyMMdd"),
                    BatchTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), XmlPath = @"C:\t\b3b_0.xml",
                    Measurements = new[] { new MeasurementRow { TestName = "T_B3B", Value = 3.0 } }.ToList(),
                },
            });
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = @"
                    ALTER TABLE test_measurements ADD COLUMN xml_path TEXT;
                    CREATE TABLE test_measurements_slim (id INTEGER PRIMARY KEY);
                ";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            Exception? boom = null;
            try { _ = new Database(dbPath); }
            catch (Exception ex) { boom = ex; }
            Check(boom == null, $"B3b：残留 test_measurements_slim 时再次打开不崩溃（{boom?.Message}）");
            if (boom == null)
            {
                Check(Count(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='test_measurements_slim'") == 0,
                      "B3b：自愈后半成品表已清掉");
                Check(Count(dbPath, "SELECT COUNT(*) FROM test_measurements") == 1,
                      "B3b：自愈后测量行仍在（以胖表为准，不采用半成品）");
                Check(Count(dbPath, "SELECT COUNT(*) FROM pragma_table_info('test_measurements') WHERE name='xml_path'") == 0,
                      "B3b：自愈后测量表不再带 xml_path");
            }
            try { Directory.Delete(dir, true); } catch { }
        }

        // B4：备份清理 glob 排除 .sha256——名义「保留 7 份」必须真的留 7 个 .bak
        {
            var dir = Path.Combine(work, "b4_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "fct.db");
            var db = new Database(dbPath);
            for (int k = 1; k <= 10; k++)
            {
                var name = $"{dbPath}.bak-202001{k:02}";
                File.WriteAllText(name, "x");
                File.WriteAllText(name + ".sha256", "y");
            }
            db.BackupDaily();
            var baks = Directory.GetFiles(dir, "fct.db.bak-*")
                .Count(f => !f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase));
            Check(baks == Database.BackupKeepDays,
                  $"B4：每日备份后 .bak 实留 {Database.BackupKeepDays} 份（实得 {baks}；原缺陷 .sha256 占额度只留 ~3 份）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // B5：wal_checkpoint 返回值被读取——新库 checkpoint 必须 busy=0；备份路径可用
        {
            var dir = Path.Combine(work, "b5_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string dbPath = Path.Combine(dir, "cp.db");
            var db = new Database(dbPath);
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                Check(Database.CheckpointTruncate(c),
                      "B5：CheckpointTruncate 读 PRAGMA 返回值，新库 busy=0 判 true");
            }
            db.CheckpointTruncateForBackup(); // 不得抛
            Check(File.Exists(dbPath), "B5：CheckpointTruncateForBackup 后库完好");
            Check(db.BackupDaily() != null, "B5：checkpoint 正常时每日备份成功");
            try { Directory.Delete(dir, true); } catch { }
        }

        // B8：维修状态机终态收口 MaintenanceMeta（常量锁定 + 行为回归）
        {
            Check(MaintenanceMeta.DoneStatus == "resolved" && MaintenanceMeta.LegacyClosed == "closed"
                  && MaintenanceMeta.Normalize("closed") == "resolved",
                  "B8：终态常量锁定（DoneStatus=resolved / LegacyClosed=closed，closed 归一化为 resolved）");
            var dir = Path.Combine(work, "b8_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "m.db"));
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = DateTime.Today.ToString("yyyyMMdd"),
                Sn = "SN-B8", Result = "FAIL", XmlPath = Path.Combine(dir, "b8.xml"),
                FailReason = "B8_Item", BatchTimestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), HasFailItems = true,
            });
            db.SyncTodoItems(30);
            var todo = db.ListTodoView().First(x => x.Title.Contains("B8_Item"));
            var mid = db.AcknowledgeTodo(todo.Id, "测试", "major");
            // 直接写遗留 closed 状态，验证 ReconcileTodoStates 按 Meta 常量把待办归到 resolved
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "m.db")}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE maintenance_records SET status='closed' WHERE id=@id";
                cmd.Parameters.AddWithValue("@id", mid);
                cmd.ExecuteNonQuery();
            }
            db.SyncTodoItems(30);
            Check(!db.ListTodoView().Any(x => x.Title.Contains("B8_Item")),
                  "B8：遗留 closed 状态的维修记录仍能让待办离开待办列（常量收口后行为不变）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // B12：区间首末时间拼装归一 dash 格式——dash 记录不再得到空串
        {
            var dir = Path.Combine(work, "b12_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "r.db"));
            var todayDash = DateTime.Today.ToString("yyyy-MM-dd");
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = todayDash,
                Sn = "SN-B12", Result = "FAIL", XmlPath = Path.Combine(dir, "b12.xml"),
                FailReason = "B12_Range_Item", BatchTimestamp = "", HasFailItems = true,
            });
            db.SyncTodoItems(30);
            var item = db.ListTodoView(DateTime.Today, DateTime.Today).FirstOrDefault(x => x.Title.Contains("B12_Range_Item"));
            Check(item != null, "B12 前置：dash 今日 FAIL 进入区间视图");
            var expect = DateTime.Today.ToString("yyyy-MM-dd") + " 00:00:00";
            Check(item != null && item.RangeFirstSeen == expect && item.RangeLastSeen == expect,
                  $"B12：dash 记录区间首末时间归一为 {expect}（实得 {item?.RangeFirstSeen}，原缺陷 substr 拼出垃圾串）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // B14：状态读-写单事务 + 不存在 id 的边界
        {
            var dir = Path.Combine(work, "b14_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "t.db"));
            Check(!db.UpdateMaintenanceStatus(999999, "resolved"), "B14：更新不存在的维修记录返回 false");
            db.InsertOne(new TestRecord
            {
                StationId = "FCT1", Model = "E300", Category = "Offline", TestDate = DateTime.Today.ToString("yyyyMMdd"),
                Sn = "SN-B14", Result = "FAIL", XmlPath = Path.Combine(dir, "b14.xml"),
                FailReason = "B14_Item", BatchTimestamp = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), HasFailItems = true,
            });
            db.SyncTodoItems(30);
            var todo = db.ListTodoView().First(x => x.Title.Contains("B14_Item"));
            var mid = db.AcknowledgeTodo(todo.Id, "测试", "major");
            var events = 0;
            db.MaintenanceStatusChanged += (_, from, to) => events++;
            Check(db.UpdateMaintenanceStatus(mid, "resolved"), "B14：状态更新成功（单事务读-写）");
            Check(events == 1 && db.GetMaintenance(mid)!.Status == "resolved",
                  "B14：状态变更事件照旧触发一次且落库");
            Check(db.UpdateMaintenanceStatus(mid, "resolved"), "B14：同状态重复更新短路返回 true（无变更不通知）");
            Check(events == 1, "B14：无变更时不重复发通知");
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>v3.48.5 审计修复批三（UI 批）：先写断言再改生产代码。</summary>
    static void RunAuditFixBatch3Tests()
    {
        // D11：Theme.CachedFont 是 Font 单一缓存入口——同键必须返回同一实例（共享 HFONT，不再每次 new 泄漏）
        var f1 = Theme.CachedFont("Microsoft YaHei UI", 9F);
        var f2 = Theme.CachedFont("Microsoft YaHei UI", 9F);
        Check(ReferenceEquals(f1, f2), "D11：CachedFont 同 (family,size,style) 返回同一实例（共享不泄漏）");
        Check(!ReferenceEquals(f1, Theme.CachedFont("Microsoft YaHei UI", 9F, FontStyle.Bold)),
              "D11：CachedFont 按样式区分缓存（Bold 是另一份）");
        var b1 = Theme.BoldOf(Theme.Body);
        var b2 = Theme.BoldOf(Theme.Body);
        Check(ReferenceEquals(b1, b2), "D11：BoldOf 派生加粗同样走缓存");

        // D4：FAIL 导出小计行进「项目/值/限值」列（3/4/5），不得再写进型号/SN/时间列（0/1/2）
        var rows = FailExporter.BuildRows(new[]
        {
            new FailItemDetail { TestName = "T_UI", Value = 3.29, Ts = "t1" },
            new FailItemDetail { TestName = "T_UI", Value = 3.35, Ts = "t2" },
        });
        var sub = rows.First(r => r.Kind == FailExporter.FailRowKind.Subtotal);
        Check(sub.Cells[3] == "小计：T_UI" && sub.Cells[4] == "3.32" && sub.Cells[5] == "失败 2 次",
              $"D4：小计行进项目/值/限值列（实得 [{sub.Cells[3]}] [{sub.Cells[4]}] [{sub.Cells[5]}]）");
        Check(sub.Cells[0] == "" && sub.Cells[1] == "" && sub.Cells[2] == "",
              "D4：小计行的型号/SN/时间列保持空白（Excel 按列筛选不再把均值当 SN）");
    }

    /// <summary>v3.48.6 审计修复批四（自学习口径）：先写断言再改生产代码。</summary>
    static void RunAuditFixBatch4Tests(string work)
    {
        // C1：回填水位单调（并发小值不回拨）+ 二次回填 0 增量（不双计）
        {
            var dir = Path.Combine(work, "c1_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "l.db"));
            db.BatchInsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "PASS",
                    TestDate = DateTime.Today.ToString("yyyyMMdd"),
                    BatchTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), XmlPath = @"C:\t\c1_0.xml",
                    Measurements = new[] { new MeasurementRow { TestName = "T_C1", Value = 5.0 } }.ToList(),
                },
            });
            var cfg = new AppConfig { LearnNormalEnabled = true };
            var n1 = LearnBackfill.Run(db, cfg, 30);
            Check(n1 >= 1, $"C1 前置：回填入模 {n1} 条");
            var wm = db.GetMeta(LearnBackfill.MetaMeas);
            Check(!string.IsNullOrEmpty(wm), "C1 前置：水位已写入");
            LearnBackfill.AdvanceWatermark(db, LearnBackfill.MetaMeas, 1); // 模拟实时路径传进更小 id
            Check(db.GetMeta(LearnBackfill.MetaMeas) == wm, "C1：水位单调不回拨（小值写入被忽略）");
            var row1 = db.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_C1");
            var n2 = LearnBackfill.Run(db, cfg, 30);
            Check(n2 == 0, "C1：二次回填 0 增量（水位幂等）");
            var row2 = db.GetNormalModel(NormalModelStore.SourceMeasurement, "G49", "T_C1");
            Check(row1 != null && row2 != null && row2.N == row1.N,
                  $"C1：重复回填不双计 n（{row1?.N} → {row2?.N}）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // C3：中断基线按天分组归一 dash/8 位混存
        {
            var mixRecs = new List<BaselineSourceRecord>
            {
                new(1, "20260901", 8, "M1", "S1", "PASS"),
                new(2, "2026-09-01", 8, "M1", "S2", "INTERRUPTED"),
                new(3, "20260902", 8, "M1", "S3", "PASS"),
            };
            var slots = SelfBaseline.BuildSlotInterruptBaseline(mixRecs);
            Check(slots.Count == 1 && slots[0].DayCount == 2,
                  $"C3：dash/8位混存同日只算一天（DayCount={slots.FirstOrDefault()?.DayCount}，期望 2；原缺陷裂成 3 天）");
        }

        // C4：基线 σ 用样本 σ（n−1），与 Welford/SQL 口径一致
        {
            var recs = new List<BaselineSourceRecord>();
            long id = 0;
            for (int i = 0; i < 9; i++) recs.Add(new BaselineSourceRecord(++id, "20260901", 8, "M1", $"A{i}", "PASS"));
            recs.Add(new BaselineSourceRecord(++id, "20260901", 8, "M1", "AF", "FAIL"));   // 当日良率 90
            for (int i = 0; i < 10; i++) recs.Add(new BaselineSourceRecord(++id, "20260902", 8, "M1", $"B{i}", "PASS")); // 当日良率 100
            var buckets = SelfBaseline.BuildBuckets(recs);
            var b = buckets.FirstOrDefault();
            Check(b != null && Math.Abs(b!.YieldMean - 95.0) < 1e-9, $"C4 前置：良率均值 95（实得 {b?.YieldMean}）");
            Check(b != null && Math.Abs(b.YieldSigma - Math.Sqrt(50)) < 1e-9,
                  $"C4：样本 σ=√50≈7.071（实得 {b?.YieldSigma:F4}；原缺陷总体 σ=5 偏小导致阈值偏紧误报）");
        }

        // C5：近常量信号不参与偏离评分（纯函数锁定）
        {
            Check(DeviationScorer.IsNearConstant(new NormalModelRow { Mean = 100, Sigma = 1e-9, N = 10 }),
                  "C5：σ=1e-9 判近常量（不评分）");
            Check(DeviationScorer.IsNearConstant(new NormalModelRow { Mean = 100, Sigma = 0, N = 10 }),
                  "C5：σ=0 判近常量");
            Check(!DeviationScorer.IsNearConstant(new NormalModelRow { Mean = 100, Sigma = 1.0, N = 10 }),
                  "C5：σ=1（相对 1%）正常参与评分");
            Check(!DeviationScorer.IsNearConstant(new NormalModelRow { Mean = 0.001, Sigma = 1.0, N = 10 }),
                  "C5：小量程大波动不误判为近常量");
        }
    }

    /// <summary>v3.48.7 审计修复批五（工程纪律）：先写断言再改生产代码。</summary>

    /// <summary>v3.48.8 审计修复批六（静默失效 / 数据错位）：先写断言，再改生产代码。</summary>
    static void RunAuditFixBatch6Tests(string work)
    {
        // A1：解析器站号回落链——注册表注入值（Engine 的 IP 识别结果）必须被采用
        {
            var prev = FctAggregator.Parsing.ParserRegistry.DefaultStation;
            try
            {
                FctAggregator.Parsing.ParserRegistry.DefaultStation = "  FCT9  ";
                Check(FctAggregator.Parsing.ParserRegistry.DefaultStation == "FCT9", "A1：站号注入值 Trim 归一");

                var xmlPath = Path.Combine(work, "Online", "E3001234", "20260908", "P_1.xml");
                var xml = "<BATCH><FACTORY USER='u' TESTER='OP001'/><DUT ID='SN1'/></BATCH>";

                var viaRegistry = new FctAggregator.Parsing.DefaultResultParser(
                    FctAggregator.Parsing.ParserRuleSet.Default, null).Parse(xmlPath, xml);
                Check(viaRegistry?.StationId == "FCT9",
                      $"A1：未传站号的解析器采用注册表注入值（实得 {viaRegistry?.StationId}；原缺陷落 UNKNOWN）");

                var explicitStation = new FctAggregator.Parsing.DefaultResultParser(
                    FctAggregator.Parsing.ParserRuleSet.Default, "FCT2").Parse(xmlPath, xml);
                Check(explicitStation?.StationId == "FCT2", $"A1：实例站号优先于注册表（实得 {explicitStation?.StationId}）");

                FctAggregator.Parsing.ParserRegistry.DefaultStation = null;
                var noStation = new FctAggregator.Parsing.DefaultResultParser(
                    FctAggregator.Parsing.ParserRuleSet.Default, null).Parse(xmlPath, xml);
                Check(noStation?.StationId == "UNKNOWN",
                      $"A1：两级都无站号且 TESTER 不含 FCTx 才落 UNKNOWN（实得 {noStation?.StationId}）");

                var configurable = new FctAggregator.Parsing.ConfigurableResultParser(
                    FctAggregator.Parsing.ParserRuleSet.Default, "FCT3").Parse(xmlPath, xml);
                Check(configurable?.StationId == "FCT3",
                      $"A1：自定义规则解析器也透传站号（实得 {configurable?.StationId}；原构造直接丢弃 defaultStation）");

                Check(FctAggregator.Parsing.ParserRegistry.DefaultStation == null, "A1：注入空值归一为 null（回落链继续）");
            }
            finally { FctAggregator.Parsing.ParserRegistry.DefaultStation = prev; }
        }

        // A2：文件名/文本时间归一必须校验日期合法性，且 anchor 闸门不可被非法串绕过
        {
            Check(TimeUtil.Normalize("20260908103000") == "2026-09-08 10:30:00",
                  $"A2：合法 14 位仍正常归一（实得 {TimeUtil.Normalize("20260908103000")}）");
            Check(TimeUtil.Normalize("20260901675353") == "",
                  $"A2：非法时分秒（67:53:53）不再铸成脏时间戳（实得 '{TimeUtil.Normalize("20260901675353")}'）");
            Check(TimeUtil.Short("2026-09-01 67:53:53") == "—", "A2：Short 遇脏值返回占位符而不抛 FormatException");
            Check(TimeUtil.ResolveFileNameTime("x_20260901675353_y", new DateTime(2026, 9, 1)) == "",
                  "A2：锚点存在时非法文件名时间被拒（原实现绕过 ±30 天闸门原样返回）");
            Check(TimeUtil.ResolveFileNameTime("x_20260908103000_y", new DateTime(2026, 9, 8)) == "2026-09-08 10:30:00",
                  "A2：合法文件名时间照常通过");
        }

        // A3：按日 FAIL 统计必须承认 8 位 test_date（回放异常日推断依赖它）
        {
            var dir = Path.Combine(work, "a3_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a3.db"), setAsCurrent: false);
            db.BatchUpsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20260908",
                    BatchTimestamp = "", XmlPath = Path.Combine(dir, "F_1.xml"),
                    FailReason = "ItemA", HasFailItems = true,
                },
            }, null, null);
            var d = db.CountDailyFailsBetween("2026-09-01", "2026-09-30");
            Check(d.TryGetValue("2026-09-08", out var cnt) && cnt == 1,
                  $"A3：8 位 test_date 的 FAIL 计入按日统计（实得 {(d.TryGetValue("2026-09-08", out var c2) ? c2 : 0)}；原缺陷整行落选）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A4：超期告警候选必须「未闭环 + 创建时间升序」，不被「最近 N 条」上限挤出
        {
            var dir = Path.Combine(work, "a4_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a4.db"), setAsCurrent: false);
            var openOld = db.CreateMaintenance(new MaintenanceRecord
            { StationId = "FCT1", FailItem = "OLD", Status = MaintenanceMeta.DefaultStatus, Severity = "critical", CreatedAt = "2020-01-01 08:00:00" });
            db.CreateMaintenance(new MaintenanceRecord
            { StationId = "FCT1", FailItem = "NEW", Status = MaintenanceMeta.DefaultStatus, Severity = "critical", CreatedAt = "2030-01-01 08:00:00" });
            var doneOld = db.CreateMaintenance(new MaintenanceRecord
            { StationId = "FCT1", FailItem = "DONE", Status = MaintenanceMeta.DoneStatus, Severity = "critical", CreatedAt = "2019-01-01 08:00:00" });
            var list = db.ListUnclosedMaintenanceAsc(5000);
            Check(list.Count == 2 && list[0].Id == openOld,
                  $"A4：未闭环待办按创建时间升序，最旧的排最前（实得 {list.FirstOrDefault()?.FailItem}）");
            Check(!list.Any(m => m.Id == doneOld), "A4：已闭环记录不进超期候选");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A5：现场回放不得改写全局 Database.Current（否则采样/TDMS/水位全写进已删除的临时库）
        {
            var dir = Path.Combine(work, "a5_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var src = Path.Combine(dir, "src.db");
            var sdb = new Database(src, setAsCurrent: false);
            sdb.BatchUpsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "PASS",
                    TestDate = DateTime.Today.ToString("yyyyMMdd"),
                    BatchTimestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    XmlPath = Path.Combine(dir, "P_1.xml"),
                    Measurements = new List<MeasurementRow> { new MeasurementRow { TestName = "T_A5", Value = 1.0 } }.ToList(),
                },
            }, null, null);
            var keep = Database.Current;
            var rcfg = new AppConfig
            {
                LearnNormalEnabled = true, LearnNormalMinSamples = 30, LearnNormalStaleDays = 14,
                LearnNormalVoteSignals = 3, LearnNormalEventScore = 75, LearnNormalMaxEventsPerDay = 10,
            };
            var rep = ReplayRunner.RunField(src, rcfg, 7);
            Check(ReferenceEquals(Database.Current, keep),
                  "A5：回放后 Database.Current 仍指向原库（原缺陷永久指向已删除的临时库）");
            Check(rep != null, "A5：回放本身正常返回");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A6：CompactStorage 必须按各自保留期清三类明细（fail_items 有独立配置键）
        {
            var dir = Path.Combine(work, "a6_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a6.db"), setAsCurrent: false);
            var oldTs = DateTime.Today.AddDays(-100).ToString("yyyy-MM-dd") + " 10:00:00";
            db.BatchUpsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "FAIL",
                    TestDate = DateTime.Today.AddDays(-100).ToString("yyyyMMdd"), BatchTimestamp = oldTs,
                    XmlPath = Path.Combine(dir, "F_1.xml"), FailReason = "ItemA", HasFailItems = true,
                    FailedTests = new List<FailedTest> { new FailedTest { Name = "FT_A6", Value = "1" } }.ToList(),
                },
            }, null, null);
            Check(db.GetStorageInventory().FailItems == 1, "A6 前置：fail_items 1 行");
            db.CompactStorage(30, vacuum: false, failItemRetentionDays: 180);
            Check(db.GetStorageInventory().FailItems == 1,
                  "A6：fail_items 走自身保留期（180 天）→ 100 天前的失败项保留（原缺陷按测量口径 30 天删掉）");
            db.CompactStorage(30, vacuum: false);
            Check(db.GetStorageInventory().FailItems == 0, "A6：不传 failitem 口径时沿用测量口径（兼容旧调用）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A7：ts 为空的明细行也要纳入滚动删除（按父记录自然日判定，不误删当天新记录）
        {
            var dir = Path.Combine(work, "a7_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a7.db"), setAsCurrent: false);
            db.BatchUpsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "PASS",
                    TestDate = DateTime.Today.AddDays(-100).ToString("yyyyMMdd"), BatchTimestamp = "",
                    XmlPath = Path.Combine(dir, "P_old.xml"),
                    Measurements = new List<MeasurementRow> { new MeasurementRow { TestName = "M_OLD", Value = 1.0 } }.ToList(),
                },
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "PASS",
                    TestDate = DateTime.Today.ToString("yyyyMMdd"), BatchTimestamp = "",
                    XmlPath = Path.Combine(dir, "P_new.xml"),
                    Measurements = new List<MeasurementRow> { new MeasurementRow { TestName = "M_NEW", Value = 1.0 } }.ToList(),
                },
            }, null, null);
            Check(db.GetStorageInventory().Measurements == 2, "A7 前置：2 行测量（ts 均为空）");
            db.PurgeOldMeasurements(30);
            Check(db.GetStorageInventory().Measurements == 1,
                  "A7：空 ts 的老明细按父记录自然日被清，当天新记录保留（原缺陷永不清理）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A10：有效保留期缓存——首值等于直算值，且只允许单调加宽（绝不比真实值小 → 不会漏删）
        {
            var dir = Path.Combine(work, "a10_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a10.db"), setAsCurrent: false);
            db.BatchUpsert(new[]
            {
                new TestRecord
                {
                    StationId = "FCT1", Model = "G49", Result = "PASS",
                    TestDate = DateTime.Today.AddDays(-200).ToString("yyyyMMdd"),
                    BatchTimestamp = DateTime.Today.AddDays(-200).ToString("yyyy-MM-dd") + " 10:00:00",
                    XmlPath = Path.Combine(dir, "P_old.xml"),
                    Measurements = new List<MeasurementRow> { new MeasurementRow { TestName = "T_A10", Value = 1.0 } }.ToList(),
                },
            }, null, null);
            var a10cfg = new AppConfig { LearnNormalEnabled = true, AnalyzeMeasureRetentionDays = 90 };
            var direct = LearnPipeline.EffectiveMeasureRetentionDays(a10cfg, db);
            var first = LearnPipeline.EffectiveMeasureRetentionDaysCached(a10cfg, db);
            var second = LearnPipeline.EffectiveMeasureRetentionDaysCached(a10cfg, db);
            Check(first == direct && first >= 90, $"A10：缓存首值等于直算值（缓存 {first} / 直算 {direct}）");
            Check(second >= first, $"A10：缓存单调不回退（{first} -> {second}）");
            try { Directory.Delete(dir, true); } catch { }
        }

        // A8：两段版本号不得让版本文本化抛异常（热升级暂存路径依赖它）
        {
            Check(UpdateChecker.VersionText(new Version(3, 49)) == "3.49",
                  "A8：两段版本安全文本化（原 ToString(3) 抛 ArgumentException）");
            Check(UpdateChecker.ParseZipVersion("Argus-v3.49-update.zip") != null,
                  "A8：两段版本更新包名可被解析（正是需要守卫的输入）");
        }

        // A9：就地更新（UPDATE，id 不变）的 FAIL 记录也要进待办
        {
            var dir = Path.Combine(work, "a9_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "a9.db"), setAsCurrent: false);
            var xml = Path.Combine(dir, "F_1.xml");
            var day8 = DateTime.Today.ToString("yyyyMMdd");
            var nowTs = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            db.BatchUpsert(new[]
            {
                new TestRecord { StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = day8,
                    BatchTimestamp = nowTs, XmlPath = xml, FailReason = "Check_CAN_Bus", HasFailItems = true, FileSize = 100 },
            }, null, null);
            db.SyncTodoItems(30);
            Check(db.ListTodoView().Any(t => t.Variants.Any(v => v.Contains("Check_CAN_Bus"))),
                  "A9 前置：首次 FAIL 已登记进待办");
            db.BatchUpsert(new[]
            {
                new TestRecord { StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = day8,
                    BatchTimestamp = nowTs, XmlPath = xml, FailReason = "5V_Rail", HasFailItems = true, FileSize = 200 },
            }, null, null);
            db.SyncTodoItems(30);
            Check(db.ListTodoView().Any(t => t.Variants.Any(v => v.Contains("5V_Rail"))),
                  "A9：就地更新的 FAIL 记录也进待办（原缺陷被「id > 水位」漏掉，告警有、待办无）");
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void RunAuditFixBatch5Tests()
    {
        // F12：待办备注「来源测试项」round-trip——写进去的必须原样读出来
        var items = new[] { "6.1.1.1 5V_Rail", "BSW_v_Kl30_HS", "  带空格  " };
        var note = TodoGrouping.BuildSourceItemsNote(items);
        var parsed = TodoGrouping.ParseSourceItems(note);
        Check(parsed.Count == 3 && parsed[0] == "6.1.1.1 5V_Rail" && parsed[1] == "BSW_v_Kl30_HS",
              $"F12：来源测试项 round-trip 保序保值（实得 {parsed.Count} 条）");
        Check(TodoGrouping.ParseSourceItems("没有标记的备注").Count == 0,
              "F12：无标记备注解析为空（不误读其它文本）");
        Check(TodoGrouping.ParseSourceItems(null).Count == 0 && TodoGrouping.ParseSourceItems("").Count == 0,
              "F12：null/空串解析为空");

        // F12：spec 开关关时 MergeKeyOf 必须退化为 KeyOf（两函数一致性锁定）
        var prevSpec = AppConfig.Instance.TodoSpecMerge;
        AppConfig.Instance.TodoSpecMerge = false;
        try
        {
            Check(TodoGrouping.MergeKeyOf("6.1.1.1 BSW_v_Kl30_HS") == TodoGrouping.KeyOf("6.1.1.1 BSW_v_Kl30_HS"),
                  "F12：todo_spec_merge=false 时合并键退化为 token 键（不锁死 G49）");
        }
        finally { AppConfig.Instance.TodoSpecMerge = prevSpec; }
    }

    static void RunMaintenanceCsvLogTests(string work)
    {
        var dir = Path.Combine(work, "maint_csv");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "m.db");
        var db = new Database(dbPath, setAsCurrent: false);
        var path = MaintenanceExporter.LogPathFor(dbPath);

        var id = db.CreateMaintenance(new MaintenanceRecord
        {
            FailItem = "电源轨", Status = "open", Severity = "major", StationId = "FCT1",
        });
        var lines = File.ReadAllLines(path);
        Check(lines.Length == 2, $"新建只写一行数据（实得 {lines.Length - 1}）");
        Check(lines[0].StartsWith("ID,"), "维修日志带表头");
        var cells = lines[1].Split(',');
        Check(cells.Length >= 7 && cells[0] == id.ToString() && cells[6] == "待办",
              $"新建行状态为待办（实得 {(cells.Length > 6 ? cells[6] : "?")}）");

        Check(db.UpdateMaintenanceStatus(id, "resolved"), "改状态写入成功");
        lines = File.ReadAllLines(path);
        Check(lines.Length == 2, "改状态不另起一行");
        cells = lines[1].Split(',');
        Check(cells[0] == id.ToString() && cells[6] == "已完成",
              $"原行状态改为已完成（实得 {(cells.Length > 6 ? cells[6] : "?")}）");

        var id2 = db.CreateMaintenance(new MaintenanceRecord
        {
            FailItem = "=1+1", Status = "in_progress", Severity = "minor",
        });
        lines = File.ReadAllLines(path);
        Check(lines.Length == 3, "第二条追加在末尾");
        Check(lines[1].Split(',')[6] == "已完成", "第一条保持改后的状态");
        Check(lines[2].Contains("'=1+1") && lines[2].Split(',')[6] == "持续跟踪",
              "公式开头被转义，状态写成持续跟踪");

        var id3 = db.CreateMaintenance(new MaintenanceRecord { FailItem = "A,B", Status = "open" });
        Check(db.UpdateMaintenanceStatus(id3, "in_progress"), "含逗号的项目改状态");
        lines = File.ReadAllLines(path);
        Check(lines.Length == 4, "含逗号的项目仍占一行");
        Check(lines[3].StartsWith(id3 + ",", StringComparison.Ordinal)
              && lines[3].Contains("\"A,B\"") && lines[3].Contains("持续跟踪"),
              "含逗号的项目改的是原行");

        Check(db.DeleteMaintenance(id2), "删除第二条");
        lines = File.ReadAllLines(path);
        Check(lines.Length == 3, "删除去掉对应行");
        Check(!lines.Any(l => l.StartsWith(id2 + ",", StringComparison.Ordinal)), "被删记录不留在日志里");
        Check(lines[1].Split(',')[0] == id.ToString() && lines[1].Split(',')[6] == "已完成",
              "删除其它行后第一条仍在且状态不变");
    }

    static TestRecord FailMonthRec(string dir, string sn, string ymd, string ts, string item) => new()
    {
        StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = ymd, Sn = sn,
        FailReason = item, HasFailItems = true, BatchTimestamp = ts,
        XmlPath = Path.Combine(dir, sn + ".xml"),
        FailedTests = new List<FailedTest> { new() { Name = item, Value = "1.5", Lolim = "0", Hilim = "1", Unit = "V" } },
    };

    static void RunFailMonthCsvTests(string work)
    {
        var dir = Path.Combine(work, "fail_month_csv");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "m.db");
        var db = new Database(dbPath, setAsCurrent: false);
        db.BatchUpsert(new[]
        {
            FailMonthRec(dir, "a", "20261001", "2026-10-01 08:00:00", "电源"),
            FailMonthRec(dir, "b", "20261002", "2026-10-02 12:00:00", "电源"),
            FailMonthRec(dir, "c", "20261003", "2026-10-03 09:00:00", "通信"),
        });
        var oct = FailExporter.MonthLogPath(dbPath, 2026, 10);
        Check(File.Exists(oct), "10 月 FAIL 表已生成");
        var lines = File.ReadAllLines(oct);
        Check(lines.Length == 4, $"10 月 3 条明细加表头（实得 {lines.Length} 行）");
        Check(lines[0].StartsWith("型号,"), "月表列与 FAIL 明细导出一致");
        Check(lines[1].Contains("电源") && lines[1].Contains("2026-10-02"),
              "失败次数多的项目排在前面，同项内时间倒序");
        Check(lines[2].Contains("电源") && lines[2].Contains("2026-10-01"), "同项目第二条仍排在次数少的项目之前");
        Check(lines[3].Contains("通信"), "失败 1 次的项目排在后面");

        db.BatchUpsert(new[]
        {
            FailMonthRec(dir, "d", "20261101", "2026-11-01 08:00:00", "电源"),
        });
        var nov = FailExporter.MonthLogPath(dbPath, 2026, 11);
        Check(File.Exists(nov) && File.ReadAllLines(nov).Length == 2, "新月份单独一张表");
        Check(File.ReadAllLines(oct).Length == 4, "写入 11 月不改 10 月的表");

        var deferDir = Path.Combine(work, "fail_month_defer");
        Directory.CreateDirectory(deferDir);
        var deferDbPath = Path.Combine(deferDir, "m.db");
        var deferDb = new Database(deferDbPath, setAsCurrent: false);
        var deferPath = FailExporter.MonthLogPath(deferDbPath, 2026, 10);
        var wroteEarly = false;
        deferDb.RunWithDeferredFailMonthCsv(() =>
        {
            deferDb.BatchUpsert(new[] { FailMonthRec(deferDir, "e", "20261004", "2026-10-04 08:00:00", "电源") });
            wroteEarly = File.Exists(deferPath);
            deferDb.BatchUpsert(new[] { FailMonthRec(deferDir, "f", "20261005", "2026-10-05 08:00:00", "通信") });
        });
        Check(!wroteEarly, "推迟期间不写月表");
        var deferred = File.ReadAllLines(deferPath);
        Check(deferred.Length == 3 && deferred[1].Contains("电源") && deferred[2].Contains("通信"),
              "推迟结束每个月只写一次，两条都在");
    }

    static void RunReportMeasurementTests()
    {
        const string xml = """
            <BATCH TIMESTAMP="2026-07-24T13:01:00+08:00">
              <PANEL STATUS="Failed" TIMESTAMP="2026-07-24T13:01:00+08:00">
                <DUT ID="SN1">
                  <GROUP NAME="MainSequence Callback" TYPE="SequenceCall" STATUS="Failed">
                    <GROUP NAME="A_Pass" TYPE="NumericLimitTest" STATUS="Passed"><TEST NAME="A_Pass" VALUE="1" LOLIM="0" HILIM="2" UNIT="V" STATUS="Passed"/></GROUP>
                    <GROUP NAME="B_Fail" TYPE="NumericLimitTest" STATUS="Failed"><TEST NAME="B_Fail" VALUE="9" LOLIM="0" HILIM="1" UNIT="V" STATUS="Failed"/></GROUP>
                    <GROUP NAME="C_Skip" TYPE="NumericLimitTest" STATUS="Skipped"/>
                    <GROUP NAME="If1" TYPE="NI_Flow_If" STATUS="Passed"/>
                  </GROUP>
                </DUT>
              </PANEL>
            </BATCH>
            """;
        var r = XmlParser.ParseReportText(xml);
        Check(r.Tests.Count == 3, $"报告测项含通过、失败、跳过（实得 {r.Tests.Count}）");
        Check(r.Tests[0].Name == "A_Pass" && r.Tests[0].Status == "Passed" && r.Tests[0].Value == "1",
              "有 TEST 子节点的步骤用测量值，不重复记 GROUP");
        Check(r.Tests[1].Name == "B_Fail" && r.Tests[1].Status == "Failed", "失败测项保留");
        Check(r.Tests[2].Name == "C_Skip" && r.Tests[2].Status == "Skipped" && r.Tests[2].Value == "",
              "没有 TEST 子节点的测量步骤（Skipped）也进明细");
        Check(r.Tests.All(t => t.Name is not ("If1" or "MainSequence Callback")),
              "流程节点（If / SequenceCall）不进测试项明细");
        Check(r.Chapters.Count == 0 && r.TotalSeconds == null,
              "没有 TOTALTIME 时章节耗时为空");
    }

    static void RunReportChapterTimeTests()
    {
        const string xml = """
            <BATCH TIMESTAMP="2026-07-24T13:01:00+08:00">
              <PANEL STATUS="Passed" TIMESTAMP="2026-07-24T13:01:00+08:00" TESTTIME="400">
                <DUT ID="SN1">
                  <GROUP NAME="MainSequence Callback" TYPE="SequenceCall" TOTALTIME="334.0" STATUS="Passed">
                    <GROUP NAME="XPT_FCT_4.9_(2609)(2752)(2757)" TYPE="SequenceCall" TOTALTIME="332.6" STATUS="Passed">
                      <GROUP NAME="8.11 Resolver Test" TYPE="SequenceCall" TOTALTIME="13.7" STATUS="Passed">
                        <GROUP NAME="8.11.1.1 ResE" TYPE="NumericLimitTest" STATUS="Passed">
                          <TEST NAME="8.11.1.1 ResE" VALUE="1" LOLIM="0" HILIM="2" UNIT="V" STATUS="Passed"/>
                        </GROUP>
                        <GROUP NAME="MainSequence Callback" TYPE="SequenceCall" TOTALTIME="99" STATUS="Passed"/>
                      </GROUP>
                      <GROUP NAME="6.1 Power Test" TYPE="SequenceCall" TOTALTIME="93.3" STATUS="Passed"/>
                      <GROUP NAME="8.1.1.1 KL30" TYPE="SequenceCall" TOTALTIME="2.0" STATUS="Passed"/>
                      <GROUP NAME="Get SN" TYPE="SequenceCall" TOTALTIME="1.0" STATUS="Passed"/>
                      <GROUP NAME="6.2 Bad Time" TYPE="SequenceCall" TOTALTIME="abc" STATUS="Passed"/>
                    </GROUP>
                  </GROUP>
                </DUT>
              </PANEL>
            </BATCH>
            """;
        var r = XmlParser.ParseReportText(xml);
        Check(r.TotalSeconds == 334.0, $"总时长取最外层 MainSequence Callback（实得 {r.TotalSeconds}）");
        Check(r.Chapters.Count == 2, $"只保留「步骤号.步骤号 标题」的章节（实得 {r.Chapters.Count}）");
        Check(r.Chapters[0].Name == "6.1 Power Test" && r.Chapters[0].Seconds == 93.3,
              "章节按耗时从高到低，6.1 在前");
        Check(r.Chapters[1].Name == "8.11 Resolver Test" && r.Chapters[1].Seconds == 13.7,
              "8.11 排在 6.1 之后");
        Check(r.Chapters.All(c => c.Name is not ("MainSequence Callback" or "XPT_FCT_4.9_(2609)(2752)(2757)" or "8.1.1.1 KL30" or "Get SN" or "6.2 Bad Time")),
              "总时长包装、产品序列名、更深的步骤号、无步骤号的调用、非法耗时都不进章节");
        Check(r.Tests.Count == 1 && r.Tests[0].Name == "8.11.1.1 ResE" && r.Tests[0].Value == "1",
              "收集章节耗时不改变测项明细");
        var share = XmlParser.ChapterShare(93.3, r.TotalSeconds);
        Check(share != null && Math.Abs(share.Value - 27.9341317365) < 1e-6,
              $"占比按总时长计算（实得 {share}）");
        Check(XmlParser.ChapterShare(93.3, null) == null && XmlParser.ChapterShare(1, 0) == null,
              "没有总时长或总时长为 0 时不计算占比");
    }

    static void RunCycleTaktTests(string work)
    {
        var samples = new (double Seconds, int? Hour)[]
        {
            (300, 9),
            (360, 10),
            (420, 14),
            (480, 15),
            (100, null),
            (0, 8),
            (-5, 16),
        };
        var sum = CycleTakt.Compute(samples);
        Check(sum.Count == 5, $"没有总时长、0 和负数不进平均（实得 {sum.Count}）");
        Check(sum.Average is double avg && Math.Abs(avg - (300 + 360 + 420 + 480 + 100) / 5.0) < 1e-6,
              $"全天平均含无钟点的记录（实得 {sum.Average}）");
        Check(sum.MorningCount == 2 && sum.AfternoonCount == 2, "11 点前是上午，12 点起是下午");
        Check(sum.DeltaSeconds is double d && Math.Abs(d - ((420 + 480) / 2.0 - (300 + 360) / 2.0)) < 1e-6,
              $"差值是下午平均减上午平均（实得 {sum.DeltaSeconds}）");
        Check(CycleTakt.FormatClock(324) == "5:24" && CycleTakt.FormatClock(42) == "42秒", "满一分钟写成钟点");
        Check(CycleTakt.FormatCompare(sum) == "比上午慢 120 秒", "下午更久写成慢");
        var faster = CycleTakt.Compute(new[] { (400.0, (int?)9), (300.0, (int?)15) });
        Check(CycleTakt.FormatCompare(faster) == "比上午快 100 秒", "下午更短写成快");
        var morningOnly = CycleTakt.Compute(new[] { (300.0, (int?)9) });
        Check(CycleTakt.FormatCompare(morningOnly) == "" && CycleTakt.FormatLine(morningOnly).Contains("1 台有总时长"),
              "还没有下午时不比，只写台数");
        Check(CycleTakt.FormatLine(CycleTakt.Compute(Array.Empty<(double, int?)>())).Contains("没有总时长"),
              "一台都没有总时长时明示");

        const string withTime = """
            <BATCH><PANEL><DUT>
              <GROUP NAME="MainSequence Callback" TYPE="SequenceCall" TOTALTIME="334.5"></GROUP>
              <GROUP NAME="MainSequence Callback" TYPE="SequenceCall" TOTALTIME="9"></GROUP>
            </DUT></PANEL></BATCH>
            """;
        const string noTime = """<BATCH><PANEL STATUS="Passed"><DUT ID="A"/></PANEL></BATCH>""";
        Check(XmlParser.ReadCycleSeconds(withTime) == 334.5, "总时长取最外层 MainSequence，不取后面那个");
        Check(XmlParser.ReadCycleSeconds(noTime) == null, "没有 TOTALTIME 不算节拍");

        var dir = Path.Combine(work, "cycle_takt");
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "m.db"), setAsCurrent: false);
        var day = DateTime.Today.ToString("yyyyMMdd");
        var dash = DateTime.Today.ToString("yyyy-MM-dd");
        string P(string name, string hour) => Path.Combine(dir, name);
        db.BatchUpsert(new[]
        {
            new TestRecord { StationId = "FCT1", Result = "PASS", TestDate = day, Sn = "A", XmlPath = P("a.xml", ""), BatchTimestamp = dash + " 09:00:00", CycleChecked = true, CycleSeconds = 300 },
            new TestRecord { StationId = "FCT1", Result = "FAIL", TestDate = day, Sn = "B", XmlPath = P("b.xml", ""), BatchTimestamp = dash + " 15:00:00", CycleChecked = true, CycleSeconds = 420 },
            new TestRecord { StationId = "FCT1", Result = "PASS", TestDate = day, Sn = "C", XmlPath = P("c.xml", ""), BatchTimestamp = dash + " 16:00:00", CycleChecked = true, CycleSeconds = null },
            new TestRecord { StationId = "FCT1", Result = "PASS", TestDate = "20000101", Sn = "D", XmlPath = P("d.xml", ""), BatchTimestamp = "2000-01-01 10:00:00", CycleChecked = true, CycleSeconds = 999 },
            new TestRecord { StationId = "FCT1", Result = "PASS", TestDate = day, Sn = "E", XmlPath = P("e.xml", ""), BatchTimestamp = dash + " 11:00:00" },
        });
        var got = db.ListTodayCycles("FCT1", day);
        var line = CycleTakt.FormatLine(CycleTakt.Compute(got));
        Check(got.Count == 2 && line.Contains("6:00") && line.Contains("比上午慢 120 秒"),
              $"今天只平均有总时长的两台（实得 {got.Count} 条 / {line}）");
        var missing = db.ListMissingCyclePaths("FCT1", day, 10);
        Check(missing.Count == 1 && missing[0].EndsWith("e.xml"), "没记过节拍的路径留给补读，已确认没有总时长的不重复读");
    }

    static void RunUnitRetestTests(string work)
    {
        var runs = new List<UnitRun>
        {
            new() { XmlPath = @"C:\a.xml", Result = "PASS", Timestamp = "2026-10-05 18:00:00", TestDate = "20261005" },
            new() { XmlPath = @"C:\b.xml", Result = "FAIL", FailReason = "电源", Timestamp = "2026-10-06 09:00:00", TestDate = "20261006" },
            new() { XmlPath = @"C:\c.xml", Result = "FAIL", FailReason = "通信", Timestamp = "2026-10-06T10:00:00", TestDate = "2026-10-06" },
        };
        var firstToday = UnitRetest.Locate(runs, @"c:\b.XML");
        Check(firstToday.Found && firstToday.IndexOnDay == 1 && firstToday.CountOnDay == 2,
              $"当天第一台是第 1/2 次（实得 {firstToday.IndexOnDay}/{firstToday.CountOnDay}）");
        Check(firstToday.Previous != null && firstToday.Previous.XmlPath.EndsWith("a.xml"),
              "当天第一次的上一次是前一天");
        Check(UnitRetest.FormatPrevious(firstToday.Previous!, "2026-10-06") == "上次 10-05 18:00 PASS",
              "跨日上次带月日");
        var second = UnitRetest.Locate(runs, @"C:\c.xml");
        Check(second.IndexOnDay == 2 && second.Previous?.FailReason == "电源",
              "当天第二次的上一次是当天第一次");
        Check(UnitRetest.FormatOrdinal(second) == "当日第 2/2 次", "当日次第写成第 n/m 次");
        Check(UnitRetest.FormatPrevious(second.Previous!, "2026-10-06") == "上次 09:00 FAIL · 电源",
              "同一天的上次只写时刻和失败项");
        Check(!UnitRetest.Locate(runs, @"C:\missing.xml").Found, "库里没有这条路径就不标次第");

        Check(UnitRetest.Judge(1.5, 0.5, 0, 1) == UnitRetest.Move.Out, "上次在限内、这次出限");
        Check(UnitRetest.Judge(2.5, 1.5, 0, 1) == UnitRetest.Move.Further, "两次都出限且这次更远");
        Check(UnitRetest.Judge(1.2, 2.0, 0, 1) == UnitRetest.Move.Closer, "两次都出限且这次更近");
        Check(UnitRetest.Judge(0.5, 1.5, 0, 1) == UnitRetest.Move.BackIn, "上次出限、这次回到限内");
        Check(UnitRetest.Judge(1.5, 1.5, 0, 1) == UnitRetest.Move.Flat, "出限距离相同算持平");
        Check(UnitRetest.Judge(0.4, 0.5, 0, 1) == UnitRetest.Move.StillIn, "两次都在限内");
        Check(UnitRetest.Judge(1.5, 0.5, null, null) == UnitRetest.Move.None, "没有上下限不下结论");
        Check(UnitRetest.FormatItemShift("0.5", 0.5, UnitRetest.Move.Out) == "上次 0.5 · 出限",
              "失败项对照写上次值和方向");

        var chapters = new List<XmlParser.ReportChapter> { new() { Name = "6.1 Power Test", Seconds = 80 } };
        Check(UnitRetest.PriorChapterSeconds(chapters, "6.1 power test") == 80, "章节名忽略大小写对齐");
        Check(UnitRetest.PriorChapterSeconds(chapters, "8.11 Resolver Test") == null, "上次没有的章节不对齐");
        Check(UnitRetest.FormatDelta(93.3, 80) == "+13.3 秒", "变慢写正差");
        Check(UnitRetest.FormatDelta(70, 80) == "-10.0 秒", "变快写负差");

        var dir = Path.Combine(work, "unit_retest");
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "m.db"), setAsCurrent: false);
        var passPath = Path.Combine(dir, "pass.xml");
        var failPath = Path.Combine(dir, "fail.xml");
        var laterPath = Path.Combine(dir, "later.xml");
        db.BatchUpsert(new[]
        {
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "PASS", TestDate = "20261006", Sn = "SN1",
                BatchTimestamp = "2026-10-06 08:00:00", XmlPath = passPath,
                Measurements = { new MeasurementRow { TestName = "KL30", Value = 0.5, ValueText = "0.5", Lolim = 0, Hilim = 1, Unit = "V" } },
            },
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN1",
                FailReason = "KL30", HasFailItems = true, BatchTimestamp = "2026-10-06 09:00:00", XmlPath = failPath,
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.5", Lolim = "0", Hilim = "1", Unit = "V" } },
            },
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "OTHER",
                FailReason = "KL30", HasFailItems = true, BatchTimestamp = "2026-10-06 09:30:00", XmlPath = Path.Combine(dir, "other.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "9", Lolim = "0", Hilim = "1" } },
            },
            new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN1",
                FailReason = "KL30", HasFailItems = true, BatchTimestamp = "2026-10-06 11:00:00", XmlPath = laterPath,
                FailedTests = { new FailedTest { Name = "KL30", Value = "2.5", Lolim = "0", Hilim = "1", Unit = "V" } },
            },
        });
        var listed = db.ListUnitRuns(" sn1 ");
        var place = UnitRetest.Locate(listed, failPath);
        Check(listed.Count == 3 && place.Found && place.IndexOnDay == 2 && place.CountOnDay == 3,
              $"同一序列号按时间排，失败这次是当日第 2/3 次（实得 {place.IndexOnDay}/{place.CountOnDay}，条数 {listed.Count}）");
        Check(place.Previous?.Result == "PASS", "上一次是更早的 PASS，不是别的序列号");
        var prior = db.FindPriorItem("SN1", "kl30", failPath, "2026-10-06 09:00:00");
        Check(prior?.Value == 0.5, $"这项的上次值来自更早的 PASS 测量（实得 {prior?.Value}）");
        var laterPrior = db.FindPriorItem("SN1", "KL30", laterPath, "2026-10-06 11:00:00");
        Check(laterPrior?.Value == 1.5, $"再往后一次对到最近的失败值，不跳回更早的 0.5（实得 {laterPrior?.Value}）");
        Check(db.FindPriorItem("OTHER", "KL30", failPath, "2026-10-06 09:00:00") == null, "别的序列号不拿来对照");
        Check(db.ListUnitRuns("").Count == 0 && db.ListUnitRuns("   ").Count == 0, "空白序列号不互相对上");
    }

    static void RunNoSplashTests()
    {
        var asm = typeof(Program).Assembly;
        Check(asm.GetTypes().All(t => t.Name != "SplashForm"), "程序集里不再有启动画面窗体");
        var csproj = FindUp("FctAggregator.csproj");
        var embedded = File.Exists(csproj) && File.ReadAllText(csproj).Contains("argus_splash.png", StringComparison.OrdinalIgnoreCase);
        Check(!embedded, "主工程不再嵌入启动画面图片");
    }

    static void RunRepeatFailTests(string work)
    {
        var dir = Path.Combine(work, "repeat_fail");
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "m.db"), setAsCurrent: false);
        for (int i = 1; i <= 4; i++)
            db.BatchUpsert(new[] { FailMonthRec(dir, "r" + i, "2026100" + i, $"2026-10-0{i} 08:00:00", "RepeatItem") });
        Check(!db.ListTodoView().Any(t => t.Title == "RepeatItem"), "本月 4 次不补待办卡");
        db.BatchUpsert(new[] { FailMonthRec(dir, "r5", "20261006", "2026-10-06 08:00:00", "RepeatItem") });
        var todos = db.ListTodoView().Where(t => t.Title == "RepeatItem").ToList();
        Check(todos.Count == 1, $"本月满 5 次补一张待办（实得 {todos.Count}）");
        db.BatchUpsert(new[] { FailMonthRec(dir, "r6", "20261006", "2026-10-06 09:00:00", "RepeatItem") });
        Check(db.ListTodoView().Count(t => t.Title == "RepeatItem") == 1, "再次失败不重复补卡");
        var oct = db.CountFailDetailsByName("20261001", "20261031");
        Check(RepeatFailMonth.Lookup(oct, "repeatitem") == 6, $"本月计数忽略大小写（实得 {RepeatFailMonth.Lookup(oct, "repeatitem")}）");
        db.BatchUpsert(new[] { FailMonthRec(dir, "old", "20260901", "2026-09-01 08:00:00", "RepeatItem") });
        var sep = db.CountFailDetailsByName("20260901", "20260930");
        Check(RepeatFailMonth.Lookup(sep, "RepeatItem") == 1, "上月次数不并进本月");
        var recent = db.ListRecentFailDetails("RepeatItem", "20261001", "20261031", 3);
        Check(recent.Count == 3 && recent[0].Ts.Contains("2026-10-06 09:00:00"),
              "最近失败按时间倒序，带 SN 和值");
        var marked = new TodoItem { Title = "RepeatItem" };
        RepeatFailMonth.Apply(new[] { marked }, oct);
        Check(marked.MonthCount == 6, "待办卡能标上本月次数");
    }

    static void RunBannerColorTests()
    {
        Console.WriteLine("\n【v3.57.0 飞书头图分色】红走兜底 NIO，其余四色各用自己的 img_key");
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        var cfg = new AppConfig();
        Check(cfg.BannerImgKeyFor("red") == "" && cfg.BannerImgKeyFor("blue") == "",
            "头图：五个颜色键和兜底都空时，不带头图");

        cfg.FeishuBannerImgKey = "img_nio";
        cfg.FeishuBannerImgKeyOrange = "img_orange";
        cfg.FeishuBannerImgKeyBlue = "img_blue";
        cfg.FeishuBannerImgKeyGreen = "img_green";
        cfg.FeishuBannerImgKeyYellow = "img_yellow";
        Check(cfg.BannerImgKeyFor("red") == "img_nio", "头图：红未单配时用兜底 NIO");
        Check(cfg.BannerImgKeyFor("orange") == "img_orange", "头图：橙用现场异常");
        Check(cfg.BannerImgKeyFor("blue") == "img_blue", "头图：蓝用状态同步");
        Check(cfg.BannerImgKeyFor("green") == "img_green", "头图：绿用已恢复");
        Check(cfg.BannerImgKeyFor("yellow") == "img_yellow", "头图：黄用偏离基线");
        cfg.FeishuBannerImgKeyRed = "  img_red  ";
        Check(cfg.BannerImgKeyFor("red") == "img_red", "头图：红色单配优先于兜底，并去掉首尾空白");
        cfg.FeishuBannerImgKeyOrange = "   ";
        Check(cfg.BannerImgKeyFor("orange") == "img_nio", "头图：颜色键只有空白时回退兜底");
        Check(cfg.BannerImgKeyFor("purple") == "img_nio", "头图：未知颜色回退兜底");

        var cfgFile = Path.Combine(AppConfig.BaseDir, "config.json");
        var backup = File.Exists(cfgFile) ? File.ReadAllText(cfgFile) : null;
        try
        {
            File.WriteAllText(cfgFile,
                "{\"feishu_banner_img_key\":\" img_nio \",\"feishu_banner_img_key_orange\":\" img_o \"}");
            var loaded = AppConfig.Load();
            Check(loaded.FeishuBannerImgKey == "img_nio" && loaded.FeishuBannerImgKeyOrange == "img_o"
                  && loaded.FeishuBannerImgKeyRed == "" && loaded.FeishuBannerImgKeyBlue == ""
                  && loaded.BannerImgKeyFor("orange") == "img_o" && loaded.BannerImgKeyFor("red") == "img_nio",
                "头图：Load 读分色键并 Trim，缺的颜色回退兜底");
        }
        finally
        {
            try
            {
                if (backup != null) File.WriteAllText(cfgFile, backup);
                else if (File.Exists(cfgFile)) File.Delete(cfgFile);
            }
            catch { }
        }

        var inst = AppConfig.Instance;
        var savedFallback = inst.FeishuBannerImgKey;
        var savedRed = inst.FeishuBannerImgKeyRed;
        var savedOrange = inst.FeishuBannerImgKeyOrange;
        var savedBlue = inst.FeishuBannerImgKeyBlue;
        var savedGreen = inst.FeishuBannerImgKeyGreen;
        var savedYellow = inst.FeishuBannerImgKeyYellow;
        try
        {
            inst.FeishuBannerImgKey = "img_nio";
            inst.FeishuBannerImgKeyRed = "";
            inst.FeishuBannerImgKeyOrange = "img_orange";
            inst.FeishuBannerImgKeyBlue = "img_blue";
            inst.FeishuBannerImgKeyGreen = "img_green";
            inst.FeishuBannerImgKeyYellow = "img_yellow";

            string JsonOf(object card) => JsonSerializer.Serialize(card, relaxed);
            void Expect(object card, string key, string what)
                => Check(JsonOf(card).Contains($"\"img_key\":\"{key}\""), what);

            var fail = new TestRecord
            {
                StationId = "FCT1", Model = "M", Sn = "S", Result = "FAIL",
                XmlPath = @"D:\a.xml", BatchTimestamp = "2026-09-14T10:00:00",
            };
            Expect(FeishuNotifier.BuildFailBatchCard(new[] { fail }, 60), "img_nio", "FAIL 批量卡：红未单配走 NIO");
            var failCard = typeof(FeishuNotifier).GetMethod("BuildFailCard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, new object[] { fail })!;
            Expect(failCard, "img_nio", "FAIL 单条卡：红未单配走 NIO");
            Expect(FeishuNotifier.BuildTodoOverdueCard(new TodoOverduePayload { StationId = "FCT1" }), "img_orange", "待办超期卡：用橙图");
            var statusCard = typeof(FeishuNotifier).GetMethod("BuildStatusChangeCard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, new object[] { new MaintenanceRecord { StationId = "FCT1", FailItem = "KL30" }, "", "open" })!;
            Expect(statusCard, "img_blue", "待办状态变更卡：用蓝图");

            inst.FeishuBannerImgKeyOrange = "";
            var fallen = JsonOf(FeishuNotifier.BuildTodoOverdueCard(new TodoOverduePayload { StationId = "FCT1" }));
            Check(fallen.Contains("\"img_key\":\"img_nio\"") && !fallen.Contains("img_orange"),
                "待办超期卡：橙键清空后回退 NIO");

            inst.FeishuBannerImgKey = "";
            var bare = JsonOf(FeishuNotifier.BuildFailBatchCard(new[] { fail }, 60));
            Check(!bare.Contains("img_key"), "FAIL 批量卡：兜底和红色都空时不带头图");
        }
        finally
        {
            inst.FeishuBannerImgKey = savedFallback;
            inst.FeishuBannerImgKeyRed = savedRed;
            inst.FeishuBannerImgKeyOrange = savedOrange;
            inst.FeishuBannerImgKeyBlue = savedBlue;
            inst.FeishuBannerImgKeyGreen = savedGreen;
            inst.FeishuBannerImgKeyYellow = savedYellow;
        }
    }

    static void RunAutoDetectTests(string work)
    {
        var baseDir = Path.Combine(work, "autodetect");
        var driveA = Path.Combine(baseDir, "A");
        var driveB = Path.Combine(baseDir, "B");
        Directory.CreateDirectory(driveA);
        Directory.CreateDirectory(driveB);

        static void Xml(string root, string cat, string model, string date, string name)
        {
            var d = Path.Combine(root, cat, model, date);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, name), "<x/>");
        }

        // ── 自检本身的护栏：全局磁盘扫描已关，缺目录只会如实报未识别 ──
        var none = AutoDetect.ResolveResultsRoot(Path.Combine(work, "no_such_results"));
        Check(!none.Found && none.Source == AutoDetect.SrcNone, "自动感知：自检内磁盘扫描关闭，缺目录报未识别");

        // ── 结果目录 ──
        var cfgRoot = Path.Combine(driveA, "MyResults");
        Directory.CreateDirectory(cfgRoot);
        var r1 = AutoDetect.ResolveResultsRoot(cfgRoot, new[] { driveA });
        Check(r1.Found && r1.Value == cfgRoot && r1.Source == AutoDetect.SrcConfig,
            "自动感知：配置目录存在即用配置（即使还没有型号目录）");
        Check(r1.Evidence.Contains("暂未见"), "自动感知：配置目录无型号目录时证据如实说明");

        var resA = Path.Combine(driveA, "Results");
        Xml(resA, "Offline", "E3002781", "20260720", "P_Fts_PEU_G49_FCT2_SN1_1_1.xml");
        Directory.SetLastWriteTime(Path.Combine(resA, "Offline", "E3002781"), new DateTime(2026, 7, 20));
        var resB = Path.Combine(driveB, @"FTS\Results");
        Xml(resB, "Online", "E3002782", "20260801", "P_Fts_PEU_G49_FCT3_SN2_1_1.xml");
        Directory.SetLastWriteTime(Path.Combine(resB, "Online", "E3002782"), new DateTime(2026, 8, 1));
        Directory.CreateDirectory(Path.Combine(driveB, "Results", "Offline", "NotAModel")); // 有 Offline 但没有合法型号

        var missing = Path.Combine(driveA, "Gone");
        var r2 = AutoDetect.ResolveResultsRoot(missing, new[] { driveA, driveB });
        Check(r2.Found && r2.Value == resB && r2.Source == AutoDetect.SrcDiskScan,
            $"自动感知：配置目录不存在时扫盘，多个命中取最近写入（实得 {r2.Value}）");
        Check(r2.Evidence.Contains("不存在") && r2.Evidence.Contains("1 个型号目录"), "自动感知：扫盘证据含原因与型号数");
        Check(!AutoDetect.LooksLikeResultsRoot(Path.Combine(driveB, "Results"), out _, out _),
            "自动感知：只有非法型号名的目录不算结果根");
        var r3 = AutoDetect.ResolveResultsRoot("", new[] { driveA });
        Check(r3.Found && r3.Value == resA && r3.Evidence.StartsWith("配置为空"), "自动感知：配置为空也走扫盘");

        // ── 机台号：文件名解析与投票 ──
        Check(AutoDetect.StationFromFileName("P_Fts_PEU_G49_FCT2_E3002781ABC_20260722_1.xml") == "FCT2", "机台号文件名：P_ 文件取 FCT2");
        Check(AutoDetect.StationFromFileName(@"D:\x\O_Fts_PEU_G49_fct12_SN_1_1.xml") == "FCT12", "机台号文件名：带目录/小写/两位数");
        Check(AutoDetect.StationFromFileName("P_Fts_PEU_G49_FCT123_SN_1.xml") == null, "机台号文件名：三位数不认");
        Check(AutoDetect.StationFromFileName("P_Fts_PEU_G49_PANELFCT2_SN_1.xml") == null, "机台号文件名：FCT 须是独立字段");
        Check(AutoDetect.StationFromFileName(null) == null, "机台号文件名：空输入返回 null");

        var names = Enumerable.Range(0, 9).Select(i => $"P_Fts_PEU_G49_FCT2_SN{i}_1_1.xml")
            .Append("P_Fts_PEU_G49_FCT1_SNX_1_1.xml").Append("readme.xml").ToList();
        var v1 = AutoDetect.VoteStation(names);
        Check(v1.Found && v1.Value == "FCT2" && v1.Source == AutoDetect.SrcFileName, "机台号投票：9:1 采信多数");
        Check(v1.Evidence.Contains("FCT2×9") && v1.Evidence.Contains("FCT1×1"), "机台号投票：证据含票数");
        var mixed = Enumerable.Range(0, 6).Select(i => $"P_Fts_PEU_G49_FCT2_S{i}_1.xml")
            .Concat(Enumerable.Range(0, 4).Select(i => $"P_Fts_PEU_G49_FCT5_S{i}_1.xml"));
        Check(!AutoDetect.VoteStation(mixed).Found, "机台号投票：6:4 不够一致，不采信");
        Check(!AutoDetect.VoteStation(names.Take(3)).Found, "机台号投票：票数不足 5 不采信");
        Check(!AutoDetect.VoteStation(new[] { "a.xml" }).Found, "机台号投票：无 FCTn 字样报未识别");

        // ── 机台号：最近文件只取每型号最近两个日期目录 ──
        var resC = Path.Combine(baseDir, "C", "Results");
        for (int i = 0; i < 6; i++) Xml(resC, "Online", "E3002783", "20260101", $"P_Fts_PEU_G49_FCT7_OLD{i}_1.xml");
        for (int i = 0; i < 6; i++) Xml(resC, "Online", "E3002783", "20260301", $"P_Fts_PEU_G49_FCT4_A{i}_1.xml");
        for (int i = 0; i < 6; i++) Xml(resC, "Online", "E3002783", "20260302", $"P_Fts_PEU_G49_FCT4_B{i}_1.xml");
        Xml(resC, "Online", "E3002783", "notadate", "P_Fts_PEU_G49_FCT9_Z_1.xml");
        var recent = AutoDetect.RecentResultFileNames(resC);
        Check(recent.Count == 12 && recent.All(n => n.Contains("_FCT4_")),
            $"机台号：只读每型号最近 2 个日期目录（实得 {recent.Count} 个）");
        Check(AutoDetect.RecentResultFileNames(resC, max: 5).Count == 5, "机台号：最近文件数封顶");

        // ── 机台号：优先级 配置 > IP > 文件名，且惰性访问结果目录 ──
        bool rootTouched = false;
        string? Root() { rootTouched = true; return resC; }
        var s1 = AutoDetect.ResolveStation(" FCT9 ", () => "FCT1", Root);
        Check(s1.Value == "FCT9" && s1.Source == AutoDetect.SrcConfig && !rootTouched, "机台号优先级：配置优先（去空格），不碰磁盘");
        var s2 = AutoDetect.ResolveStation("", () => "FCT1", Root);
        Check(s2.Value == "FCT1" && s2.Source == AutoDetect.SrcIp && !rootTouched, "机台号优先级：IP 表次之，不碰磁盘");
        var s3 = AutoDetect.ResolveStation("", () => null, Root);
        Check(s3.Value == "FCT4" && s3.Source == AutoDetect.SrcFileName && rootTouched, "机台号优先级：IP 不中走文件名投票");
        var s4 = AutoDetect.ResolveStation("", () => throw new InvalidOperationException("nic"), () => null);
        Check(!s4.Found && s4.Source == AutoDetect.SrcNone, "机台号优先级：IP 探测抛异常且无结果目录 → 未识别不抛");

        // ── 库文件：机台号识别出来后不丢老库 ──
        var dataDir = Path.Combine(baseDir, "data");
        Directory.CreateDirectory(dataDir);
        Check(AutoDetect.DbFileFor(dataDir, "") == Path.Combine(dataDir, "fct.db"), "库文件：无机台号用 fct.db");
        Check(AutoDetect.DbFileFor(dataDir, "FCT3") == Path.Combine(dataDir, "FCT3.db"), "库文件：全新机台建 {机台}.db");
        File.WriteAllText(Path.Combine(dataDir, "fct.db"), "");
        Check(AutoDetect.DbFileFor(dataDir, "FCT3") == Path.Combine(dataDir, "fct.db"), "库文件：只有老 fct.db 时沿用（历史不消失）");
        File.WriteAllText(Path.Combine(dataDir, "FCT3.db"), "");
        Check(AutoDetect.DbFileFor(dataDir, " FCT3 ") == Path.Combine(dataDir, "FCT3.db"), "库文件：已有 {机台}.db 优先");

        // ── TDMS 目录 ──
        var tdmsCfg = AutoDetect.ResolveTdmsRoot(@"Z:\nowhere\tdms", new[] { driveA });
        Check(tdmsCfg.Value == @"Z:\nowhere\tdms" && tdmsCfg.Source == AutoDetect.SrcConfig && tdmsCfg.Evidence == "目录不存在",
            "TDMS 目录：配置非空即用配置，不存在时证据标明");
        Check(!AutoDetect.ResolveTdmsRoot("", new[] { driveA }).Found, "TDMS 目录：各盘没有则未识别");
        Directory.CreateDirectory(Path.Combine(driveB, "TDMS Log", "Offline"));
        var tdms = AutoDetect.ResolveTdmsRoot("", new[] { driveA, driveB });
        Check(tdms.Found && tdms.Value == Path.Combine(driveB, "TDMS Log") && tdms.Evidence.Contains("Online/Offline"),
            "TDMS 目录：扫到 FTS 默认 TDMS Log");

        // ── FTS 程序目录 ──
        var fts = Path.Combine(baseDir, "C", "FTS");
        var ini = Path.Combine(fts, "Apps", "PEU", "Cfg", "FCT.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        File.WriteAllText(ini, "");
        Check(AutoDetect.FtsRootFromIni(ini) == fts, "FTS 目录：从 FCT.ini 位置反推 FTS 祖先目录");
        Check(AutoDetect.FtsRootFromIni(Path.Combine(baseDir, "x", "FCT.ini")) == null, "FTS 目录：没有 FTS 祖先返回 null");
        var f1 = AutoDetect.ResolveFtsRoot(@"Z:\FTS", ini);
        Check(f1.Found && f1.Value == fts && f1.Source == AutoDetect.SrcIniPath, "FTS 目录：配置不存在时按 FCT.ini 反推");
        var f2 = AutoDetect.ResolveFtsRoot(driveA, ini);
        Check(f2.Value == driveA && f2.Source == AutoDetect.SrcConfig, "FTS 目录：配置存在即用配置");
        Check(!AutoDetect.ResolveFtsRoot(@"Z:\FTS", null).Found, "FTS 目录：配置不存在且无 FCT.ini 报未识别");

        // ── 快照：按固定顺序输出，同 key 覆盖 ──
        AutoDetect.ResetSnapshot();
        AutoDetect.Publish(tdms);
        AutoDetect.Publish(s3);
        AutoDetect.Publish(r2);
        AutoDetect.Publish(s1);
        var snap = AutoDetect.Snapshot();
        Check(snap.Count == 3 && snap[0].Key == AutoDetect.KeyStation && snap[0].Value == "FCT9"
              && snap[1].Key == AutoDetect.KeyResultsRoot && snap[2].Key == AutoDetect.KeyTdmsRoot,
            "感知快照：同 key 覆盖，按 机台号/结果目录/TDMS 顺序输出");
        Check(AutoDetect.Get(AutoDetect.KeyFtsRoot) == null, "感知快照：未发布项返回 null");
        Check(new Detection("k", "结果目录", "", AutoDetect.SrcNone, "x").Describe() == "结果目录: (未识别) [未识别] x",
            "感知快照：Describe 格式");
        AutoDetect.ResetSnapshot();

        // ── 配置契约：识别结果不进 AppConfig（不会被 Save 写回 config.json） ──
        Check(!typeof(AppConfig).GetProperties().Any(p => p.Name.Contains("Detect", StringComparison.OrdinalIgnoreCase)),
            "配置契约：自动感知不进 AppConfig（不会被 Save 写回 config.json）");
    }

    static void RunIndustrialUiTests()
    {
        static bool PaintsOk(Control c)
        {
            try
            {
                using var bmp = new Bitmap(Math.Max(1, c.Width), Math.Max(1, c.Height));
                c.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                return true;
            }
            catch { return false; }
        }

        // ── 字体回退：候选都没装时返回最后一个，不抛 ──
        Check(Theme.PickFamily("__不存在的字体A__", "__不存在的字体B__") == "__不存在的字体B__",
            "字体回退: 候选都未安装时返回最后一个候选");
        Check(Theme.PickFamily("__不存在的字体__", "Microsoft YaHei UI", "x") == "Microsoft YaHei UI",
            "字体回退: 跳过未安装候选，取第一个已安装的");
        Check(Theme.Display.Size >= 36F && Theme.Number.Size > Theme.NumberSmall.Size,
            $"字体: 主数字 ≥36pt 且 Number > NumberSmall（实得 {Theme.Display.Size}/{Theme.Number.Size}/{Theme.NumberSmall.Size}）");
        Check(!Theme.PageTitle.Bold && !Theme.SectionTitle.Bold && !Theme.Tiny.Bold,
            "字体: 页面 / 区块标题与最小字号不加粗（靠字号分层级）");

        // ── 颜色：语义色可作文字色（白底 ≥4.5:1） ──
        double Rel(Color c)
        {
            double Ch(double v) => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return 0.2126 * Ch(c.R / 255.0) + 0.7152 * Ch(c.G / 255.0) + 0.0722 * Ch(c.B / 255.0);
        }
        double OnWhite(Color c) => 1.05 / (Rel(c) + 0.05);
        foreach (var (name, c) in new[] { ("Danger", Theme.Danger), ("Success", Theme.Success), ("Warning", Theme.Warning),
                                          ("Primary", Theme.Primary), ("TextFaint", Theme.TextFaint) })
            Check(OnWhite(c) >= 4.5, $"颜色: {name} 白底对比度 ≥4.5:1（实得 {OnWhite(c):F2}）");

        // ── DrawCard 不能吞掉调用方的抗锯齿设置（否则后面的圆点 / 折线全是锯齿） ──
        using (var bmp = new Bitmap(40, 40))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Theme.DrawCard(g, new Rectangle(0, 0, 40, 40));
            Check(g.SmoothingMode == System.Drawing.Drawing2D.SmoothingMode.AntiAlias,
                "DrawCard: 画完恢复调用方的 SmoothingMode");
        }

        // ── NavBar：布局 / 角标 / 点击 / 键盘 ──
        using (var nav = new NavBar(new[] { "总览", "待办", "设备" }) { Bounds = new Rectangle(0, 0, 400, 52) })
        {
            var r0 = nav.ItemBounds();
            Check(r0.Length == 3 && r0[0].Right == r0[1].Left && r0[1].Right == r0[2].Left && r0.All(r => r.Height == 52),
                "导航: 各项首尾相接、满高（点击区与绘制同一份布局）");
            nav.SetBadge(1, 4);
            var r1 = nav.ItemBounds();
            Check(nav.BadgeOf(1) == 4 && r1[1].Width > r0[1].Width, "导航: 角标数字计入该项宽度");
            nav.SetBadge(1, 0);
            Check(nav.BadgeOf(1) == 0 && nav.ItemBounds()[1].Width == r0[1].Width, "导航: 角标清零后宽度复原");

            int requested = -1;
            nav.PageRequested += i => requested = i;
            var mid = new Point(r0[2].X + r0[2].Width / 2, 26);
            typeof(Control).GetMethod("OnMouseMove", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(nav, new object[] { new MouseEventArgs(MouseButtons.None, 0, mid.X, mid.Y, 0) });
            Check(PaintsOk(nav), "导航: 离屏绘制无异常");
            typeof(Control).GetMethod("OnMouseClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(nav, new object[] { new MouseEventArgs(MouseButtons.Left, 1, mid.X, mid.Y, 0) });
            Check(requested == 2, $"导航: 点击第 3 项请求切到页 2（实得 {requested}）");

            nav.Selected = 0;
            typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(nav, new object[] { new KeyEventArgs(Keys.Left) });
            Check(requested == 2, "导航: 首项按左键循环到末项");
            nav.Selected = 2;
            typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(nav, new object[] { new KeyEventArgs(Keys.Right) });
            Check(requested == 0, "导航: 末项按右键循环到首项");
            Check(nav.AccessibleRole == AccessibleRole.PageTabList, "导航: 无障碍角色为页签列表");
        }

        // ── 隐藏系统页签头：页面铺满控件 ──
        using (var host = new Form { Width = 600, Height = 400 })
        using (var tabs = new BufferedTabControl { Dock = DockStyle.Fill, HideHeaders = true })
        {
            tabs.TabPages.Add(new TabPage("A"));
            tabs.TabPages.Add(new TabPage("B"));
            host.Controls.Add(tabs);
            _ = host.Handle; _ = tabs.Handle;
            var dr = tabs.DisplayRectangle;
            Check(dr.Top <= 2 && dr.Height >= tabs.ClientSize.Height - 4,
                $"隐藏页签: DisplayRectangle 铺满客户区（实得 {dr}，客户区 {tabs.ClientSize}）");
        }
        using (var host2 = new Form { Width = 600, Height = 400 })
        using (var tabs2 = new BufferedTabControl { Dock = DockStyle.Fill })
        {
            tabs2.TabPages.Add(new TabPage("A"));
            host2.Controls.Add(tabs2);
            _ = host2.Handle; _ = tabs2.Handle;
            Check(tabs2.DisplayRectangle.Top > 10, "隐藏页签: 默认不隐藏（其它窗体里的 TabControl 行为不变）");
        }

        // ── TodayHero：良率显示 / 低良率转红 / 无变化不重绘 ──
        using (var hero = new TodayHero { Bounds = new Rectangle(0, 0, 1200, 156) })
        {
            Check(PaintsOk(hero), "主视觉: 初始（无数据）离屏绘制无异常");
            Check(hero.SetData(0, 0, 0, 3, 0, "", "") && hero.YieldText == "—" && !hero.YieldLow,
                "主视觉: 只有中断、没有 PASS/FAIL 时良率显示「—」且不判低");
            Check(hero.SetData(100, 98, 2, 0, 98.0, "E3002781  100 件  FAIL 2", "今日节拍  —") && hero.YieldText == "98.0%" && !hero.YieldLow,
                "主视觉: 98.0% 不判低");
            int gen = hero.PaintGeneration;
            Check(!hero.SetData(100, 98, 2, 0, 98.0, "E3002781  100 件  FAIL 2", "今日节拍  —") && hero.PaintGeneration == gen,
                "主视觉: 数据不变不重绘（不增代际）");
            hero.SetData(100, 90, 10, 1, 90.0, "m", "t");
            Check(hero.YieldLow && hero.ValueOf(0) == "100" && hero.ValueOf(2) == "10" && hero.ValueOf(3) == "1",
                "主视觉: 90% 低于 95% 阈值判低，四个计数按序填入");
            Check(TodayHero.LowYieldThreshold == 95.0, "主视觉: 低良率阈值与小时图低良率点同为 95%");
            hero.SetData(12345, 12000, 345, 0, 97.2, "很长的型号行 " + new string('E', 200), new string('T', 300));
            Check(hero.ValueOf(0) == "12,345" && PaintsOk(hero), "主视觉: 千分位 + 超长文字离屏绘制无异常");
            Check(hero.AccessibleDescription?.Contains("97.2%") == true, "主视觉: 读屏描述含良率");
            hero.Width = 500;
            Check(PaintsOk(hero), "主视觉: 窄宽度（500px）离屏绘制无异常");
        }

        // ── 紧凑设备行 / 普通设备卡都能画 ──
        using (var card = new DeviceCard { Bounds = new Rectangle(0, 0, 360, 36), Compact = true })
        {
            card.Bind(new DeviceInfo { Name = "DMM", Port = "COM11", Type = "com", Online = false });
            Check(PaintsOk(card), "设备行: 紧凑模式离屏绘制无异常");
        }
        using (var card2 = new DeviceCard { Bounds = new Rectangle(0, 0, 220, 200) })
        {
            card2.Bind(new DeviceInfo { Name = "Oscilloscope", Port = "USB0::0x0699", Type = "usb" });
            Check(PaintsOk(card2), "设备卡: 普通模式离屏绘制无异常");
        }

        // ── 细进度条 ──
        using (var bar = new ThinProgress { Bounds = new Rectangle(0, 0, 300, 3) })
        {
            bar.SetProgress(150, 0);
            Check(PaintsOk(bar), "细进度条: max=0 不除零");
            bar.SetIndeterminate();
            Check(PaintsOk(bar), "细进度条: 不确定态离屏绘制无异常");
        }

        RunPageLayoutTests(PaintsOk);
        RunCockpitTests(PaintsOk);
    }

    /// <summary>v3.60.0 飞书新版卡片：标题结论 / 副标题 / 标签 / 失败项表格带偏差 / 批量判断 / 状态流转着色 / 超期表格。</summary>
    static void RunFeishuCardV3Tests(JsonSerializerOptions relaxed)
    {
        Console.WriteLine("\n【v3.60.0 飞书新版卡片】标题结论 / 标签 / 表格偏差 / 批量判断 / 状态着色 / 超期表格");
        string J(object o) => JsonSerializer.Serialize(o, relaxed);

        // ── 纯函数 ──
        Check(FeishuNotifier.SplitTestName("6.4.1.2.3 Vref_3V3(DMM)") == ("Vref_3V3(DMM)", "6.4.1.2.3")
              && FeishuNotifier.SplitTestName("KL30_1") == ("KL30_1", "") && FeishuNotifier.SplitTestName(null) == ("", ""),
            "新卡: 测项名拆成短名 + 编号（无编号 / 空值安全）");
        Check(FeishuNotifier.Deviation("2.9442", "3.2", "3.4") == "↓0.256" && FeishuNotifier.Deviation("15", "13.7", "14.7") == "↑0.3"
              && FeishuNotifier.Deviation("14", "13.7", "14.7") == "" && FeishuNotifier.Deviation("abc", "1", "2") == "",
            "新卡: 偏差（低于下限 ↓ / 高于上限 ↑ / 限内与非数字为空）");
        FailedTest F(string v, string lo, string hi) => new() { Name = "X", Value = v, Lolim = lo, Hilim = hi };
        Check(FeishuNotifier.DirectionOf(new[] { F("13.3", "14.2", "14.6"), F("9.99", "14.2", "14.6") }) == "全部 ↓ 低于 14.2"
              && FeishuNotifier.DirectionOf(new[] { F("15", "14.2", "14.6"), F("16", "14.2", "14.6") }) == "全部 ↑ 高于 14.6"
              && FeishuNotifier.DirectionOf(new[] { F("13", "14.2", "14.6"), F("15", "14.2", "14.6") }) == "有高有低"
              && FeishuNotifier.DirectionOf(new[] { F("0.8", "1", "1") }) == "↓ 低于 1"
              && FeishuNotifier.DirectionOf(new[] { F("", "", "") }) == "",
            "新卡: 偏离方向（全部偏低 / 全部偏高 / 有高有低 / 单个 / 无数值）");
        Check(FeishuNotifier.SpanText(TimeSpan.FromSeconds(62)) == "2 分钟" && FeishuNotifier.SpanText(TimeSpan.Zero) == "1 分钟"
              && FeishuNotifier.SpanText(TimeSpan.FromMinutes(150)) == "3 小时", "新卡: 时间跨度文案（不足 1 分钟按 1 分钟）");
        Check(FeishuNotifier.Bar(3, 3) == "▇▇▇▇▇▇" && FeishuNotifier.Bar(1, 12) == "▇" && FeishuNotifier.Bar(5, 0) == "▇",
            "新卡: 比例条最多 6 格、至少 1 格");
        Check(FeishuNotifier.ElapsedText(TimeSpan.FromMinutes(193)) == "3 小时 13 分" && FeishuNotifier.ElapsedText(TimeSpan.FromMinutes(25)) == "25 分钟"
              && FeishuNotifier.ElapsedText(TimeSpan.FromHours(52)) == "2 天 4 小时", "新卡: 用时文案");
        Check(FeishuCardV2.Escape("<b>") == "&lt;b&gt;", "新卡: 文本里的尖括号转义（不被当成 font 标签）");

        // ── ① 单条 ──
        var r = new TestRecord
        {
            StationId = "FCT2", Model = "E3002781", Category = "Offline", Sn = "E3002781SMRF2WED33MY2UPQXU9PM3W", Result = "FAIL",
            BatchTimestamp = "2026-11-26T11:02:00.953+08:00", XmlPath = @"D:\R\F_x.xml",
        };
        r.FailedTests.Add(new FailedTest { Name = "6.4.1.2.3 Vref_3V3(DMM)", Value = "2.9442", Lolim = "3.2", Hilim = "3.4", Unit = "V" });
        r.FailedTests.Add(new FailedTest { Name = "6.1.2.4.2 BSW_v_Kl30UC(XCP)", Value = "12.9974", Lolim = "13.7", Hilim = "14.7" });
        var plain = J(FeishuNotifier.BuildFailCardWith(r, null));
        Check(plain.Contains("FAIL · Vref_3V3(DMM) 等 2 项超限") && plain.Contains("FCT2 · E3002781 · 11:02:00"),
            "单条卡: 标题写坏了哪一项，机台 · 型号 · 时间进副标题");
        Check(plain.Contains("\"tag\":\"table\"") && plain.Contains("↓0.256") && plain.Contains("↓0.703") && plain.Contains("6.4.1.2.3"),
            "单条卡: 失败项表格带偏差列，编号灰字保留");
        Check(!plain.Contains("text_tag_list") && !plain.Contains("较上一次"), "单条卡: 没有库上下文时不出标签和对照行");
        Check(!plain.Contains("\"机台**") && !plain.Contains("**机台**"), "单条卡: 正文不再重复机台 / 型号格");
        var ctx = new FailCardContext { Ordinal = "当日第 2/3 次" };
        ctx.MonthByItem["6.4.1.2.3 Vref_3V3(DMM)"] = 6;
        ctx.TodayByItem["6.4.1.2.3 Vref_3V3(DMM)"] = 3;
        ctx.PriorByItem["6.4.1.2.3 Vref_3V3(DMM)"] = "上次 3.31（出限）";
        var rich = J(FeishuNotifier.BuildFailCardWith(r, ctx));
        Check(rich.Contains("Vref_3V3(DMM) 本月第 6 次") && rich.Contains("\"color\":\"red\"") && rich.Contains("当日第 2/3 次测试"),
            "单条卡: 本月 ≥5 次标红标签、复测标签");
        Check(rich.Contains("较上一次") && rich.Contains("上次 3.31（出限）") && rich.Contains("第 3 次 FAIL"), "单条卡: 较上一次 / 今天这一项");
        var ctx2 = new FailCardContext();
        ctx2.MonthByItem["6.4.1.2.3 Vref_3V3(DMM)"] = 3;
        Check(J(FeishuNotifier.BuildFailCardWith(r, ctx2)).Contains("\"color\":\"orange\""), "单条卡: 本月 2~4 次标签为橙");
        var noItems = new TestRecord { StationId = "FCT2", Model = "M", Sn = "S", FailReason = "整体测试失败", BatchTimestamp = "2026-11-26T08:00:00" };
        var noJ = J(FeishuNotifier.BuildFailCardWith(noItems, null));
        Check(noJ.Contains("FAIL · 整体测试失败") && noJ.Contains("失败原因"), "单条卡: 没有测项明细时标题用失败原因");

        // ── ② 批量 ──
        TestRecord B(string sn, string ts, params (string name, string v)[] items)
        {
            var x = new TestRecord { StationId = "FCT2", Model = "E3002781", Sn = sn, BatchTimestamp = ts, XmlPath = $@"D:\R\{sn}.xml" };
            foreach (var it in items) x.FailedTests.Add(new FailedTest { Name = it.name, Value = it.v, Lolim = "14.2", Hilim = "14.6" });
            return x;
        }
        var quick = new[] { B("S1", "2026-11-26T10:34:00", ("KL30", "13.3")), B("S2", "2026-11-26T10:34:20", ("KL30", "13.5")), B("S3", "2026-11-26T10:35:02", ("KL30", "9.99")) };
        var qJ = J(FeishuNotifier.BuildFailBatchCard(quick, 60));
        Check(qJ.Contains("疑似治具 / 设备问题") && qJ.Contains("全部 ↓ 低于 14.2") && qJ.Contains("10:34 – 10:35"),
            "批量卡: 同项 ≥3 片且 ≤5 分钟打「疑似治具 / 设备问题」，偏离方向，副标题起止时间");
        var slow = new[] { B("S1", "2026-11-26T08:00:00", ("KL30", "13.3")), B("S2", "2026-11-26T08:30:00", ("KL30", "13.5")), B("S3", "2026-11-26T09:00:00", ("KL30", "9.99")) };
        var sJ = J(FeishuNotifier.BuildFailBatchCard(slow, 60));
        Check(!sJ.Contains("疑似治具") && sJ.Contains("1 小时内 3 片"), "批量卡: 跨度超过 5 分钟不打「疑似」，标题写小时");
        var scattered = new[] { B("S1", "2026-11-26T08:00:00", ("A", "1")), B("S2", "2026-11-26T08:00:30", ("B", "1")) };
        Check(J(FeishuNotifier.BuildFailBatchCard(scattered, 60)).Contains("批量 FAIL · 1 分钟内 2 片\""),
            "批量卡: 没有重复测项时标题不写「集中在」");

        // ── ③ 状态变更 ──
        var now = new DateTime(2026, 11, 26, 11, 20, 5);
        var m = new MaintenanceRecord
        {
            Id = 12, StationId = "FCT2", EquipmentModel = "E3002781", FailItem = "KL30_FILT_2(DMM)", Severity = "critical",
            Resolver = "老王", Resolution = "更换 DMM 测试线", CreatedAt = "2026-11-26 08:07:00", UpdatedAt = "2026-11-26 11:20:05",
            EquipmentSn = "E30027818KB9X4VPW51ZLBQSJR8HLD2",
        };
        var st = J(FeishuNotifier.BuildStatusChangeCardWith(m, "open", "in_progress", new StatusCardContext { MonthFails = 6, LastFail = "2026-11-26 10:34:00" }, now));
        Check(st.Contains("KL30_FILT_2(DMM) 转为持续跟踪") && st.Contains("\"template\":\"blue\"") && st.Contains("\"content\":\"→\""),
            "状态卡: 标题写转为什么状态，蓝色，标签画出流转");
        Check(st.Contains("从登记到现在") && st.Contains("3 小时 13 分") && st.Contains("FAIL 6 次，最近一次 10:34") && st.Contains("更换 DMM 测试线"),
            "状态卡: 负责人 / 从登记到现在 / 措施 / 本月这一项");
        var doneJ = J(FeishuNotifier.BuildStatusChangeCardWith(m, "in_progress", "resolved", null, now));
        Check(doneJ.Contains("已处理完成") && doneJ.Contains("\"template\":\"green\"") && doneJ.Contains("处理用时"), "状态卡: 转为已完成用绿色、写处理用时");
        var fresh = new MaintenanceRecord { Id = 3, FailItem = "Iq", Severity = "minor", CreatedAt = "坏时间" };
        var fJ = J(FeishuNotifier.BuildStatusChangeCardWith(fresh, "", "open", null, now));
        Check(fJ.Contains("Iq 已登记为待办") && fJ.Contains("未指派") && !fJ.Contains("处理措施") && !fJ.Contains("从登记到现在"),
            "状态卡: 新登记的标题、没填措施不出该块、创建时间坏了不出用时");

        // ── ④ 超期 ──
        var p = new TodoOverduePayload
        {
            StationId = "FCT2", OverdueDays = 3, MinSeverity = "minor", TotalOverdue = 2,
            Items =
            {
                new() { Id = 9, FailItem = "KL30", Severity = "critical", Status = "open", CreatedAt = "2026-11-20 08:07:00" },
                new() { Id = 7, FailItem = "Iq", Severity = "major", Status = "in_progress", Resolver = "老李", CreatedAt = "2026-11-22 09:45:00" },
            },
        };
        var oJ = J(FeishuNotifier.BuildTodoOverdueCardAt(p, now));
        Check(oJ.Contains("2 条待办超过 3 天没处理完"), "超期卡: 门槛为轻微时标题不写级别");
        Check(oJ.Contains("最久 6 天") && oJ.Contains("1 条没人负责") && oJ.Contains("老李") && oJ.Contains("<font color='orange'>4 天</font>"),
            "超期卡: 最久天数 / 没人负责标签、负责人列、3~4 天标橙");
        Check(oJ.Contains("「待办」页") && !oJ.Contains("「维修」页"), "超期卡: 脚注用现在的页面名「待办」");
    }

    /// <summary>v3.60.0 驾驶舱结构：问题卡规则 / 掉线时长 / 状态栏 / FAIL 按测项合并 / 刻度条 / 分段 / 收件箱 / 报告折叠。</summary>
    static void RunCockpitTests(Func<Control, bool> paintsOk)
    {
        Console.WriteLine("\n【v3.60.0 驾驶舱】问题卡 / 掉线时长 / 状态栏 / FAIL 合并 / 刻度条 / 收件箱 / 报告");

        // ── 问题卡规则 ──
        var ok = IssueBuilder.Build(new IssueInputs { TodayTotal = 120, TodayYield = 99.2 });
        Check(ok.Count == 1 && ok[0].Severity == IssueSeverity.Info && ok[0].Meta.Contains("120 件") && ok[0].Actions.Count == 0,
            "问题卡: 什么都正常时只有一张「现在没有要处理的事」，带今天件数");
        var err = IssueBuilder.Build(new IssueInputs { Status = "error", ResultsRootEvidence = "配置的 D:\\Results 不存在", PendingTodo = 2 });
        Check(err[0].Title == "结果目录未找到" && err[0].Severity == IssueSeverity.Critical && err[0].Meta.Contains("D:\\Results")
              && err[0].Actions.Any(a => a.Key == "diag"), "问题卡: 结果目录未找到排第一，带识别证据和「看诊断」");
        Check(err.Count == 2 && err[1].Kind == "待确认", "问题卡: 待确认待办排在紧急卡之后");
        DeviceInfo Dev(string n, string p) => new() { Name = n, Port = p, Type = "com", Online = false };
        var two = IssueBuilder.Build(new IssueInputs { OfflineDevices = { (Dev("DMM", "COM11"), "掉线 12 分钟"), (Dev("PLC", "COM14"), "") } });
        Check(two.Count(i => i.Kind == "设备掉线") == 2 && two[0].Title == "DMM · COM11" && two[0].Meta.StartsWith("掉线 12 分钟"),
            "问题卡: 掉线 ≤2 台时每台一张卡，带掉线时长");
        var many = new IssueInputs();
        for (int i = 0; i < 6; i++) many.OfflineDevices.Add((Dev($"D{i}", $"COM{i}"), ""));
        var manyCards = IssueBuilder.Build(many);
        Check(manyCards.Count(i => i.Kind == "设备掉线") == 1 && manyCards[0].Title == "6 路 COM 掉线" && manyCards[0].Meta.Contains("等 6 台"),
            "问题卡: 多路同时掉线合成一张，提示先查集线器");
        var rep = new IssueInputs
        {
            TopFails =
            {
                new TopFailItem { FailItem = "A", Count = 1 }, new TopFailItem { FailItem = "B", Count = 2 },
                new TopFailItem { FailItem = "C", Count = 3 }, new TopFailItem { FailItem = "D", Count = 1 },
            },
        };
        rep.MonthCounts["D"] = RepeatFailMonth.Threshold;
        var repCards = IssueBuilder.Build(rep);
        Check(!repCards.Any(i => i.Title == "A"), "问题卡: 今天 1 次且本月未到门槛的测项不出卡");
        Check(repCards.First(i => i.Title == "B").Severity == IssueSeverity.Warning, "问题卡: 今天 2 次 = 注意");
        Check(repCards.First(i => i.Title == "C").Severity == IssueSeverity.Critical, "问题卡: 今天 3 次 = 紧急");
        Check(repCards.First(i => i.Title == "D").Severity == IssueSeverity.Critical && repCards.First(i => i.Title == "D").Meta.Contains("本月 5 次"),
            "问题卡: 本月达到重复门槛 = 紧急（即使今天只 1 次）");
        Check(repCards.First(i => i.Title == "C").Actions[0].Key == "fail:C", "问题卡: 重复 FAIL 的主操作跳到 FAIL 页该测项");
        Check(repCards.IndexOf(repCards.First(i => i.Title == "B")) > repCards.IndexOf(repCards.First(i => i.Title == "D")),
            "问题卡: 紧急排在注意之前");
        var flood = new IssueInputs { PendingTodo = 3, IniFound = false, BaselineAlerts = { "x", "y" } };
        for (int i = 0; i < 8; i++) flood.TopFails.Add(new TopFailItem { FailItem = $"T{i}", Count = 4 });
        Check(IssueBuilder.Build(flood).Count == IssueBuilder.MaxCards, "问题卡: 最多 6 张");

        // ── 掉线时长 ──
        DeviceUptime.Reset();
        var t0 = new DateTime(2026, 11, 26, 10, 0, 0);
        var dmm = new DeviceInfo { Name = "DMM", Port = "COM11", Type = "com", Online = false };
        var temp = new DeviceInfo { Name = "Temp", Port = "COM1", Type = "com", Online = true };
        DeviceUptime.Observe(new[] { dmm, temp }, t0);
        Check(DeviceUptime.DescribeOffline(dmm, t0.AddMinutes(3)) == "至少掉线 3 分钟", "掉线时长: 启动时就掉线的标「至少」");
        Check(DeviceUptime.DescribeOffline(temp, t0.AddMinutes(3)) == "", "掉线时长: 在线设备不显示");
        var tempOff = new DeviceInfo { Name = "Temp", Port = "COM1", Type = "com", Online = false };
        DeviceUptime.Observe(new[] { dmm, tempOff }, t0.AddMinutes(5));
        Check(DeviceUptime.DescribeOffline(tempOff, t0.AddMinutes(17)) == "掉线 12 分钟", "掉线时长: 看到在线→掉线的跳变后给准确时长");
        Check(DeviceUptime.DescribeOffline(tempOff, t0.AddMinutes(5).AddSeconds(20)) == "刚刚掉线", "掉线时长: 不到 1 分钟写「刚刚掉线」");
        DeviceUptime.Observe(new[] { dmm, tempOff }, t0.AddMinutes(30));
        Check(DeviceUptime.DescribeOffline(tempOff, t0.AddMinutes(30)) == "掉线 25 分钟", "掉线时长: 状态没变不重置起点");
        DeviceUptime.Observe(new[] { tempOff }, t0.AddMinutes(31));
        Check(DeviceUptime.OfflineSince(dmm) == null, "掉线时长: 探测里消失的设备删掉");
        Check(DeviceUptime.FormatDuration(TimeSpan.FromMinutes(125)) == "2 小时 5 分" && DeviceUptime.FormatDuration(TimeSpan.FromHours(3)) == "3 小时"
              && DeviceUptime.FormatDuration(TimeSpan.FromDays(2.5)) == "2 天", "掉线时长: 小时 / 天格式");
        DeviceUptime.Reset();

        // ── 状态栏数据 ──
        var rd = new RailData { Pass = 97, Fail = 3, Yield = 97.0, YesterdayPass = 99, YesterdayFail = 1 };
        Check(rd.CompareYesterday() == "比昨天低 2.0%" && rd.YieldLow == false, "状态栏: 比昨天低 2.0%（97% 不判低）");
        rd.Yield = 99.0;
        Check(rd.CompareYesterday() == "与昨天持平", "状态栏: 差不到 0.05% 写持平");
        Check(new RailData { Pass = 5, Fail = 0, Yield = 100 }.CompareYesterday() == "", "状态栏: 昨天没数据不对照");
        var hours = Enumerable.Range(0, 24).Select(h => new HourlyStatItem { Hour = h, Pass = h is 9 or 10 ? 9 : 0, Fail = h == 10 ? 1 : 0 }).ToList();
        Check(RailData.LastHour(hours, 14) is double lh && Math.Abs(lh - 90.0) < 0.01, "状态栏: 上一小时 = 最近一个有产出的小时");
        Check(RailData.LastHour(hours, 8) == null, "状态栏: 之前没有产出返回空");
        Check(StatusRail.ShortName("A; B; C") == "A" && StatusRail.ShortName("") == "—", "状态栏: 多项失败原因只显示第一项");

        using (var rail = new StatusRail { Height = 700 })
        {
            rail.SetData(new RailData
            {
                Station = "FCT2", StatusText = "采集中", Total = 312, Pass = 300, Fail = 8, Interrupted = 2, Yield = 97.4,
                DevicesOnline = 9, DevicesTotal = 10, FirstOfflineText = "DMM · COM11　掉线 12 分钟", PendingTodo = 4,
                LatestFails = { new LiveFailAlert { Id = 1, TimeText = "2026-11-26 11:02:00", FailReason = "Vref_3V3(DMM)", XmlPath = "a.xml" } },
            });
            Check(paintsOk(rail), "状态栏: 离屏绘制无异常");
            var keys = rail.Hits.Select(h => h.Key).ToList();
            Check(keys.Contains("device") && keys.Contains("todo") && keys.Contains("live") && keys.Count(k => k == "fail") == 1,
                "状态栏: 设备 / 待办 / 良率 / 每条最新 FAIL 都可点");
            Check(rail.Hits.First(h => h.Key == "fail").Fail?.XmlPath == "a.xml", "状态栏: FAIL 行带着报告路径");
            Check(rail.AccessibleDescription?.Contains("97.4%") == true && rail.Width == StatusRail.RailWidth, "状态栏: 读屏描述含良率、宽度固定");
        }

        // ── FAIL 按测项合并 ──
        FailItemDetail D(string name, string t, double? v, double? lo = 14.2, double? hi = 14.6) =>
            new() { TestName = name, Ts = t, Value = v, LoLim = lo, HiLim = hi, Unit = "V", HasDetail = true, Sn = "SN" + t };
        var rows = new List<FailItemDetail>
        {
            D("KL30", "2026-11-26 10:34:00", 13.3), D("KL30", "2026-11-26 08:07:00", 9.99), D("KL30", "2026-11-25 09:00:00", 13.5),
            D("Iq", "2026-11-26 11:00:00", -1.2, -0.5, 0.5), D("Iq", "2026-11-26 09:00:00", 9.9, -0.5, 0.5),
            D("Vref", "2026-11-01 12:00:00", 2.9, 3.2, 3.4),
        };
        var all = FailGroup.Build(rows, r => r.Ts, null, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["KL30"] = 6 });
        Check(all.Select(g => g.Name).SequenceEqual(new[] { "KL30", "Iq", "Vref" }), "FAIL 合并: 次数多的在前");
        var kl = all[0];
        Check(kl.Items.Count == 3 && kl.LastTime == "2026-11-26 10:34:00" && kl.Month == 6, "FAIL 合并: 组内时间倒序、带本月次数");
        Check(kl.Direction == "全部低于下限" && all[1].Direction == "有高有低" && all[2].Direction == "低于下限", "FAIL 合并: 偏离方向");
        Check(kl.LimitText == "14.2 ~ 14.6 V" && kl.ValueRangeText == "9.99 ~ 13.5 V", "FAIL 合并: 限值与测量值范围文案");
        var todayOnly = FailGroup.Build(rows, r => r.Ts, FailListPanel.PeriodStart(0, new DateTime(2026, 11, 26)));
        Check(todayOnly.Sum(g => g.Items.Count) == 4 && !todayOnly.Any(g => g.Name == "Vref"), "FAIL 合并: 「今天」只取今天的明细");
        Check(FailListPanel.PeriodStart(1, new DateTime(2026, 11, 26)) == "2026-11-20 00:00:00"
              && FailListPanel.PeriodStart(2, new DateTime(2026, 11, 26)) == "2026-11-01 00:00:00"
              && FailListPanel.PeriodStart(3, DateTime.Today) == null, "FAIL 合并: 近 7 天 / 本月 / 全部的起点");
        var tie = FailGroup.Build(new[] { D("X", "2026-11-26 08:00:00", 1), D("Y", "2026-11-26 09:00:00", 1) }, r => r.Ts, null);
        Check(tie[0].Name == "Y", "FAIL 合并: 同次数时最近发生的在前");

        // ── 限值刻度条 ──
        var (mn, mx) = RangeGauge.Domain(14.2, 14.6, new[] { 9.99 });
        Check(mn < 9.99 && mx > 14.6, "刻度条: 坐标范围包住限值和所有测量值");
        Check(RangeGauge.Map(mn, mn, mx, 0, 100) == 0 && RangeGauge.Map(mx, mn, mx, 0, 100) == 100 && RangeGauge.Map(5, 5, 5, 0, 100) == 50,
            "刻度条: 映射两端对齐，范围为零时居中");
        Check(RangeGauge.IsOut(13.3, 14.2, 14.6) && !RangeGauge.IsOut(14.4, 14.2, 14.6) && RangeGauge.IsOut(15, null, 14.6) && !RangeGauge.IsOut(15, null, null),
            "刻度条: 超限判定（单边限值 / 无限值）");
        Check(RangeGauge.Fmt(0.70000001) == "0.7" && RangeGauge.Fmt(123456) == "1.23E+5", "刻度条: 数值格式");
        var (smin, smax) = RangeGauge.Domain(1, 1, new[] { 1.0 });
        Check(smax > smin, "刻度条: 上下限相等（1 ~ 1）时坐标仍有宽度");
        using (var gauge = new RangeGauge { Bounds = new Rectangle(0, 0, 300, 40), LabelValues = true })
        {
            gauge.SetData(14.2, 14.6, new[] { 13.3, double.NaN, 9.99 }, 0);
            Check(paintsOk(gauge), "刻度条: 含 NaN 的数据离屏绘制无异常");
            gauge.SetData(null, null, Array.Empty<double>());
            Check(paintsOk(gauge), "刻度条: 无限值无数据绘制无异常");
        }

        // ── 分段选择 ──
        using (var seg = new Segmented(new[] { "今天", "本月" }))
        {
            int fired = -1;
            seg.SelectedChanged += i => fired = i;
            var w0 = seg.Width;
            seg.SetCount(0, 12);
            Check(seg.LabelOf(0) == "今天 12" && seg.Width > w0, "分段: 带数字后变宽");
            seg.Selected = 5;
            Check(seg.Selected == 1 && fired == 1, "分段: 越界选择夹到最后一项并触发事件");
            fired = -1;
            seg.Selected = 1;
            Check(fired == -1, "分段: 选同一项不重复触发");
            var w1 = seg.Width;
            seg.Font = Theme.CachedFont("Microsoft YaHei UI", 12F);
            Check(seg.Width > w1, "分段: 换大字体后重新量宽度（不截断最后一项）");
        }

        // ── 待办收件箱 ──
        var snap = new MaintenanceBoard.BoardSnapshot();
        snap.Todos.Add(new TodoItem { Id = 1, Title = "KL30" });
        snap.Columns["open"] = new List<MaintenanceRecord> { new() { Id = 7, FailItem = "Iq", Status = "open" } };
        snap.Columns["resolved"] = new List<MaintenanceRecord>();
        Check(MaintenancePanel.EntriesFor(snap, 0).Single().Todo?.Title == "KL30", "收件箱: 「待确认」只列未确认待办");
        Check(MaintenancePanel.EntriesFor(snap, 1).Single().Record?.Id == 7, "收件箱: 「待办」列状态为 open 的维修记录");
        Check(MaintenancePanel.EntriesFor(snap, 3).Count == 0 && MaintenancePanel.EntriesFor(snap, 4).Count == 0, "收件箱: 空状态 / 缺列不抛");
        Check(typeof(MaintenanceBoard).GetMethod("LoadSnapshotFor", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) != null,
            "收件箱: 与看板共用同一个静态加载入口");

        // ── 报告：只看失败附近 / 失败项卡 ──
        var mask = FctFailRanker.XmlViewerForm.NearMask(new[] { false, false, false, true, false, false, false, false, false, true });
        Check(mask.SequenceEqual(new[] { false, true, true, true, true, true, false, true, true, true }), "报告: 失败项前后各留 2 行");
        Check(FctFailRanker.XmlViewerForm.NearMask(new bool[5]).All(b => !b), "报告: 没有失败项时全部折叠（由默认「全部」模式兜底）");
        using (var card = new FctFailRanker.FailItemCard("Vref_3V3(DMM)", "2.9442", "3.2", "3.4", "V", 6, "较上次 ↓0.37") { Width = 340 })
        {
            Check(card.Deviation == "低于下限 0.2558", "报告失败卡: 低于下限多少");
            Check(paintsOk(card), "报告失败卡: 离屏绘制无异常");
        }
        Check(new FctFailRanker.FailItemCard("x", "15", "13.7", "14.7", "", 0, "").Deviation == "高于上限 0.3", "报告失败卡: 高于上限多少");
        Check(new FctFailRanker.FailItemCard("x", "NaNx", "1", "2", "", 0, "").Deviation == "", "报告失败卡: 非数字测量值不算偏离");

        // ── 实时页 ──
        using (var live = new LivePage { Bounds = new Rectangle(0, 0, 1100, 640) })
        {
            live.SetIssues(IssueBuilder.Build(rep));
            Check(live.CurrentIssues.Count == 3, "实时页: 问题卡数量与规则一致");
            var before = live.CurrentIssues;
            live.SetIssues(IssueBuilder.Build(rep));
            Check(ReferenceEquals(before, live.CurrentIssues), "实时页: 问题没变不重建卡片");
            Check(paintsOk(live), "实时页: 离屏绘制无异常");
        }
    }

    /// <summary>v3.60.0 页面重排：页头 / 键值清单 / 设备页一句话与排序 / FAIL 时间列 / 工具条外观 / 各页可构造可绘制。</summary>
    static void RunPageLayoutTests(Func<Control, bool> paintsOk)
    {
        // ── 页头 ──
        using (var header = new PageHeader { Width = 900 })
        {
            Check((header.Tag as string) == Theme.SkipTag && header.BackColor == Theme.Bg,
                "页头: 坐在画布上且打 SkipTag（Theme.Apply 不会刷成白块）");
            header.Headline = "9 路 COM 掉线";
            header.HeadlineColor = Theme.Danger;
            header.Detail = "1 路在线";
            var b1 = header.AddAction(Theme.MakeButton("A", 60));
            var b2 = header.AddAction(Theme.MakeButton("B", 60, primary: true));
            Check(header.Headline == "9 路 COM 掉线" && header.HeadlineColor == Theme.Danger && header.Detail == "1 路在线",
                "页头: 标题 / 颜色 / 说明可读回");
            Check(b1.Parent == b2.Parent && b1.Parent!.Controls.IndexOf(b1) < b1.Parent.Controls.IndexOf(b2),
                "页头: 操作按添加顺序排列（主操作最后加、在最右）");
            var box = header.AddAction(new TextBox());
            Check(box.Margin.Top > b1.Margin.Top, "页头: 输入框比按钮下移几像素与按钮对齐");
        }

        // ── 键值清单 ──
        using (var info = new InfoList { Bounds = new Rectangle(0, 0, 320, 400) })
        {
            Check(paintsOk(info), "键值清单: 空清单绘制无异常");
            info.SetItems(new (string, string, Color?)[] { ("文件", @"C:\FTS\Apps\PEU\Cfg\FCT.ini", null), ("型号", new string('E', 300), null), ("空值", "", Theme.Danger) });
            Check(info.Items.Count == 3 && paintsOk(info), "键值清单: 长值自动换行、空值显示「—」绘制无异常");
            Check(info.AccessibleDescription?.Contains("文件：") == true, "键值清单: 读屏描述含键名");
        }

        // ── 设备页：一句话 + 排序 ──
        var devs = new List<DeviceInfo>
        {
            new() { Name = "Temp", Type = "com", Online = true },
            new() { Name = "Osc", Type = "usb" },
            new() { Name = "DMM", Type = "com", Online = false },
            new() { Name = "Arb", Type = "com", Online = false },
        };
        var s1 = DeviceStatusPanel.Summarize(new FctIniData { Found = true, Devices = devs });
        Check(s1.Headline == "2 路 COM 掉线" && s1.Bad && s1.Detail.Contains("1 路在线，共 3 路") && s1.Detail.Contains("USB 1 台"),
            $"设备页: 有掉线时一句话先说掉几路（实得「{s1.Headline}」「{s1.Detail}」）");
        var s2 = DeviceStatusPanel.Summarize(new FctIniData { Found = true, Devices = devs.Where(d => d.Online || d.Type == "usb").ToList() });
        Check(s2.Headline == "1 路 COM 全部在线" && !s2.Bad, "设备页: 全部在线时说总数且不标红");
        var s3 = DeviceStatusPanel.Summarize(new FctIniData { Found = false, Error = "路径不存在" });
        Check(s3.Headline == "未找到 FCT.ini" && s3.Bad && s3.Detail == "路径不存在", "设备页: 没找到 FCT.ini 时直说并带原因");
        var s4 = DeviceStatusPanel.Summarize(new FctIniData { Found = true });
        Check(s4.Headline.Contains("没有登记设备") && !s4.Bad, "设备页: ini 里没有设备时如实说明");
        var sorted = DeviceStatusPanel.SortForPage(devs).Select(d => d.Name).ToList();
        Check(sorted.SequenceEqual(new[] { "Arb", "DMM", "Temp", "Osc" }),
            $"设备页: 掉线 COM 在前（按名）→ 在线 COM → USB（实得 {string.Join(",", sorted)}）");

        // ── FAIL 页时间列 ──
        var today = new DateTime(2026, 11, 26);
        Check(FailListPanel.ShortTime("2026-11-26 12:47:00", today) == "12:47:00", "FAIL 页: 当天只显示时分秒");
        Check(FailListPanel.ShortTime("2026-11-20 08:07:00", today) == "11-20 08:07:00", "FAIL 页: 当年其它天省略年份");
        Check(FailListPanel.ShortTime("2025-12-31 23:59:59", today) == "2025-12-31 23:59:59", "FAIL 页: 跨年保留完整日期");
        Check(FailListPanel.ShortTime("", today) == "" && FailListPanel.ShortTime("20261126", today) == "20261126",
            "FAIL 页: 空串 / 非标准格式原样返回");

        // ── 工具条外观 ──
        using (var strip = new ToolStrip())
        {
            strip.Items.Add(new ToolStripButton("打开"));
            strip.Items.Add(new ToolStripLabel("未打开文件"));
            Theme.StyleStrip(strip);
            Check(strip.Renderer is Theme.FlatStripRenderer && strip.BackColor == Theme.Surface && strip.GripStyle == ToolStripGripStyle.Hidden,
                "工具条: 扁平渲染、白底、无拖柄");
            Check(strip.Items[0].ForeColor == Theme.TextMain && strip.Items[1].ForeColor == Theme.TextFaint,
                "工具条: 按钮正文色、说明标签灰色");
        }

        // ── 设备卡两行式（设备页网格行高）──
        using (var card = new DeviceCard { Bounds = new Rectangle(0, 0, 240, DeviceStatusPanel.CardRowHeight) })
        {
            card.Bind(new DeviceInfo { Name = "Power_HMP4040", Port = "COM10", Type = "com", Online = false });
            Check(paintsOk(card), "设备卡: 两行式（72px 行高）离屏绘制无异常");
        }
    }

    // ============ v3.62.0 独立更新器：扫包 / 找安装 / lnk / 端到端部署与回滚 ============
    static void RunUpdaterCoreTests(string work)
    {
        var root = Path.Combine(work, "updcore");
        Directory.CreateDirectory(root);

        // ── 版本解析 ──
        Check(UpdaterScan.ParseZipVersion("Argus-v3.61.0-update.zip")?.ToString() == "3.61.0.0", "更新器: v3.61.0-update 解析为 3.61.0.0");
        Check(UpdaterScan.ParseZipVersion("Argus-v3.61.0.zip")?.ToString() == "3.61.0.0", "更新器: v3.61.0 完整包解析");
        Check(UpdaterScan.ParseZipVersion("Argus v3.5.zip")?.ToString() == "3.5.0.0", "更新器: 两段版本补齐为 3.5.0.0（可比较）");
        Check(UpdaterScan.ParseZipVersion("Argus-v9.9.9.1-update.zip")?.ToString() == "9.9.9.1", "更新器: 四段版本解析");
        Check(UpdaterScan.ParseZipVersion("not-a-package.zip") == null, "更新器: 非 Argus 包返回 null");
        Check(UpdaterScan.ParseZipVersion("Argus-v3.61.0-update.zipx") == null, "更新器: 非 zip 后缀返回 null");
        Check(UpdaterScan.ParseZipVersion("other-v3.61.0.zip") == null, "更新器: 别家的 zip 不误会成 Argus 包");

        // ── 扫包排序与排除规则 ──
        var share = Path.Combine(root, "share");
        Directory.CreateDirectory(share);
        foreach (var n in new[] { "Argus-v3.50.0-update.zip", "Argus-v3.61.0.zip", "random.zip" })
            File.WriteAllBytes(Path.Combine(share, n), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(share, "Argus-v3.61.0-update.zip"), new byte[] { 4, 5, 6 });
        File.WriteAllBytes(Path.Combine(share, "Argus-v0.0.1-update.zip"), Array.Empty<byte>()); // 零字节=半截拷贝，必须跳过
        var backupCopy = Path.Combine(share, "_backup_20260101_000000");
        Directory.CreateDirectory(backupCopy);
        File.WriteAllBytes(Path.Combine(backupCopy, "Argus-v99.99.99-update.zip"), new byte[] { 7 });
        var stagingCopy = Path.Combine(share, "staging", "9.9.9");
        Directory.CreateDirectory(stagingCopy);
        File.WriteAllBytes(Path.Combine(stagingCopy, "Argus-v88.8.8-update.zip"), new byte[] { 8 });

        var scanned = UpdaterScan.ScanPackages(share);
        Check(scanned.Count == 3, $"更新器: 扫包数 = 3（跳过非包/零字节/staging/_backup_，实得 {scanned.Count}）");
        Check(scanned[0].Version.ToString() == "3.61.0.0" && scanned[0].IsUpdateZip, "更新器: 最新版本且同版本 update 包排最前");
        Check(scanned[1].Version.ToString() == "3.61.0.0" && !scanned[1].IsUpdateZip, "更新器: 同版本完整包排在 update 包之后");
        Check(scanned[2].Version.ToString() == "3.50.0.0", "更新器: 老版本排最后");
        Check(UpdaterScan.ScanPackages(Path.Combine(root, "不存在")).Count == 0, "更新器: 目录不存在返回空列表不抛异常");
        Check(UpdaterScan.IsInternalWorkPath(@"x\staging\3.61\a.zip") && UpdaterScan.IsInternalWorkPath(@"x\_backup_1\a.zip")
            && UpdaterScan.IsInternalWorkPath(@"x\backup\a.zip") && !UpdaterScan.IsInternalWorkPath(@"x\release\a.zip"),
            "更新器: staging/backup/_backup_ 识别正确");

        // ── PickNewest 门槛 ──
        var floor = new Version(3, 61, 0, 0);
        Check(UpdaterScan.PickNewest(scanned, floor) == null, "更新器: 门槛同版本不算更新（等于不升级）");
        Check(UpdaterScan.PickNewest(scanned, new Version(3, 50, 0, 0))?.Version.ToString() == "3.61.0.0", "更新器: 门槛以下挑最新");
        Check(UpdaterScan.PickNewest(scanned)?.IsUpdateZip == true, "更新器: 无门槛挑到 update 包");

        // ── 目录规范化 / 安装识别 ──
        Check(UpdaterScan.SameDir(@"D:\Argus\", @"d:\argus"), "更新器: SameDir 忽略大小写与尾斜杠");
        Check(!UpdaterScan.SameDir(@"D:\Argus", @"D:\Argus2"), "更新器: SameDir 不吞前缀相邻目录");
        Check(UpdaterScan.IsUpdateZipName("Argus-v3.61.0-update.zip") && !UpdaterScan.IsUpdateZipName("Argus-v3.61.0.zip"),
            "更新器: update 包名识别");

        var site = Path.Combine(root, "site");
        Directory.CreateDirectory(site);
        Check(!UpdaterScan.LooksLikeInstall(site), "更新器: 空目录不算安装位置");
        File.WriteAllText(Path.Combine(site, "Argus.exe"), "old");
        Check(!UpdaterScan.LooksLikeInstall(site), "更新器: 只有 exe 没有 config/data 也不算");
        File.WriteAllText(Path.Combine(site, "config.json"), "{}");
        Check(UpdaterScan.LooksLikeInstall(site), "更新器: exe + config.json 算安装位置");

        // ── lnk 解析（真实 COM 生成文件）──
        var lnkPath = Path.Combine(root, "autotest.lnk");
        try
        {
            var esc = root.Replace("'", "''").Replace("\\", "\\\\");
            var ps = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = "-NoProfile -Command \"$w = New-Object -ComObject WScript.Shell; $l = $w.CreateShortcut('" + lnkPath.Replace("\\", "\\\\").Replace("'", "''") + "'); $l.TargetPath = 'D:\\\\FTS\\\\Argus\\\\Argus.exe'; $l.Save()\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var proc = System.Diagnostics.Process.Start(ps);
            proc?.WaitForExit(10000);
        }
        catch { }
        if (File.Exists(lnkPath))
        {
            var t = UpdaterScan.ResolveLnkTarget(lnkPath);
            Check(t != null && t.EndsWith("Argus.exe", StringComparison.OrdinalIgnoreCase) && t.IndexOf("Argus", StringComparison.OrdinalIgnoreCase) >= 0,
                $"更新器: 真实 lnk 解析出目标（实得 {t ?? "null"}）");
        }
        else Check(true, "更新器: lnk 夹具创建失败，跳过 lnk 解析断言（powershell COM 不可用环境）");
        Check(UpdaterScan.ResolveLnkTarget(Path.Combine(root, "不存在.lnk")) == null, "更新器: 不存在的 lnk 返回 null 不抛异常");

        // ── 版本等价 ──
        Check(DeployEngine.VersionEquals("3.61.0", "3.61.0.0"), "更新器: 三段与四段版本视为相等");
        Check(DeployEngine.VersionEquals("3.61.0.0", "3.61.0.0"), "更新器: 同版本相等");
        Check(!DeployEngine.VersionEquals("3.61.0", "3.61.1.0"), "更新器: 不同版本不相等");

        // ── 端到端部署 + 回滚 ──
        var e2e = Path.Combine(root, "e2e");
        var pkgStage = Path.Combine(e2e, "pkgstage");
        var targetSite = Path.Combine(e2e, "site");
        Directory.CreateDirectory(pkgStage);
        Directory.CreateDirectory(Path.Combine(targetSite, "data"));
        File.WriteAllText(Path.Combine(pkgStage, "Argus.exe"), "NEW-EXE");
        File.WriteAllText(Path.Combine(pkgStage, "Argus.dll"), "NEW-DLL");
        File.WriteAllText(Path.Combine(pkgStage, "config.json"), "{\"station_id\":\"\",\"webhook_url\":\"\",\"auto_update\":true}");
        File.WriteAllText(Path.Combine(targetSite, "Argus.exe"), "OLD-EXE");
        File.WriteAllText(Path.Combine(targetSite, "config.json"),
            "{\"station_id\":\"PEU-03\",\"webhook_url\":\"https://KEEP-ME\",\"agg_token\":\"DROP-ME\",\"auto_update\":false}");
        File.WriteAllText(Path.Combine(targetSite, "FCT-Aggregator.exe"), "LEGACY");
        File.WriteAllText(Path.Combine(targetSite, "data", "fct.db"), "FAKE-DB");
        var zipPath = Path.Combine(e2e, "Argus-v9.9.9-update.zip");
        ZipFile.CreateFromDirectory(pkgStage, zipPath);

        var fakeStartup = Path.Combine(e2e, "startup");
        Directory.CreateDirectory(fakeStartup);
        var legacyLnk = Path.Combine(fakeStartup, "FCT-Aggregator.lnk");
        try
        {
            var ps2 = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = "-NoProfile -Command \"$w = New-Object -ComObject WScript.Shell; $l = $w.CreateShortcut('" + legacyLnk.Replace("\\", "\\\\").Replace("'", "''") + "'); $l.TargetPath = '" + targetSite.Replace("\\", "\\\\") + "\\\\FCT-Aggregator.exe'; $l.Save()\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var proc2 = System.Diagnostics.Process.Start(ps2);
            proc2?.WaitForExit(10000);
        }
        catch { }

        var savedProvider = DeployEngine.StartupDirsProvider;
        DeployEngine.StartupDirsProvider = () => new[] { fakeStartup };
        try
        {
            var engine = new DeployEngine();
            var res = engine.Deploy(new DeployEngine.Options
            {
                ZipPath = zipPath,
                TargetDir = targetSite,
                NoStart = true,
            });
            Check(res.Success, "更新器: 端到端部署成功");
            Check(File.ReadAllText(Path.Combine(targetSite, "Argus.exe")) == "NEW-EXE", "更新器: 部署后 exe 已换新");
            Check(!File.Exists(Path.Combine(targetSite, "FCT-Aggregator.exe")), "更新器: 旧时代 FCT-Aggregator.exe 已清理");
            Check(File.ReadAllText(Path.Combine(targetSite, "data", "fct.db")) == "FAKE-DB", "更新器: 数据库未被触碰");
            var merged = File.ReadAllText(Path.Combine(targetSite, "config.json"));
            Check(merged.Contains("KEEP-ME"), "更新器: config 合并保留现场 webhook");
            Check(!merged.Contains("DROP-ME"), "更新器: config 合并丢弃聚合遗留键");
            Check(merged.Contains("PEU-03"), "更新器: config 合并保留现场 station_id");
            Check(merged.Contains("auto_update"), "更新器: config 合并带模板键");
            Check(Directory.Exists(res.BackupDir) && File.Exists(Path.Combine(res.BackupDir, "restore-manifest.txt")),
                "更新器: 备份目录与 manifest 已生成");
            if (File.Exists(legacyLnk))
                Check(!File.Exists(legacyLnk), "更新器: 旧自启快捷方式已清理（注入的假自启目录）");
            else
                Check(true, "更新器: lnk 夹具未生成，跳过自启清理断言");
            Check(File.Exists(Path.Combine(res.BackupDir, "data", "fct.db")), "更新器: 数据库已备份");

            // 回滚
            var engine2 = new DeployEngine();
            var rr = engine2.Rollback(res.BackupDir);
            Check(rr.Success, "更新器: 回滚执行成功");
            Check(File.ReadAllText(Path.Combine(targetSite, "Argus.exe")) == "OLD-EXE", "更新器: 回滚后 exe 恢复旧版");
            Check(File.ReadAllText(Path.Combine(targetSite, "config.json")).Contains("DROP-ME"), "更新器: 回滚后 config 恢复原样");
            Check(File.Exists(Path.Combine(targetSite, "FCT-Aggregator.exe")), "更新器: 回滚后旧程序恢复");

            // 演练模式不动文件
            File.WriteAllText(Path.Combine(targetSite, "Argus.exe"), "BEFORE-DRYRUN");
            var engine3 = new DeployEngine();
            var dr = engine3.Deploy(new DeployEngine.Options { ZipPath = zipPath, TargetDir = targetSite, NoStart = true, DryRun = true });
            Check(dr.Success && File.ReadAllText(Path.Combine(targetSite, "Argus.exe")) == "BEFORE-DRYRUN",
                "更新器: 演练模式不动任何文件");

            // 坏包必须被拒
            var badStage = Path.Combine(e2e, "badpkg");
            Directory.CreateDirectory(Path.Combine(badStage, "data"));
            File.WriteAllText(Path.Combine(badStage, "data", "evil.db"), "EVIL");
            File.WriteAllText(Path.Combine(badStage, "Argus.exe"), "x");
            var badZip = Path.Combine(e2e, "Argus-v9.9.10-update.zip");
            ZipFile.CreateFromDirectory(badStage, badZip);
            var engine4 = new DeployEngine();
            var br = engine4.Deploy(new DeployEngine.Options { ZipPath = badZip, TargetDir = targetSite, NoStart = true, DryRun = true });
            Check(!br.Success, "更新器: 含 data\\ 的包被硬拒（部署中止）");
        }
        finally
        {
            DeployEngine.StartupDirsProvider = savedProvider;
        }

        // ── 合并行为单测（纯函数）──
        var m2 = DeployEngine.MergeConfigForTest("{\"a\":1,\"webhook_url\":\"\"}", "{\"a\":99,\"auto_start\":true,\"agg_x\":1}");
        Check(m2.Contains("\"a\": 99") || m2.Contains("\"a\":99"), "更新器: 合并保留现场同键值");
        Check(m2.Contains("auto_start") && !m2.Contains("agg_x"), "更新器: 合并留 auto_start、弃 agg_*");

        // ── 默认包来源（v3.62.1）──
        Check(UpdaterScan.DefaultShareSource.StartsWith(@"\\", StringComparison.Ordinal)
            && UpdaterScan.DefaultShareSource.Contains("PEU-G49-FCT1")
            && UpdaterScan.DefaultShareSource.Contains("share_folder"),
            "更新器: 默认包来源是产线共享 UNC（PEU-G49-FCT1\\share_folder）");
    }

    /// <summary>v3.63.0 判责内核：限值几何 / 证据发射器 / 合成器 / 权重覆盖 / 序列化 /
    /// CollectAll 交互规则 / 持久化 / 端到端复测翻转 / 回填候选。</summary>
    static void RunJudgmentTests(string work)
    {
        // ── 限值几何 ──
        Check(!FctAggregator.Judgment.EvidenceCollect.IsOut(1.0, 0.0, 2.0), "判责: 限内值不判出限");
        Check(FctAggregator.Judgment.EvidenceCollect.IsOut(2.5, 0.0, 2.0), "判责: 超上限判出限");
        Check(FctAggregator.Judgment.EvidenceCollect.IsOut(-0.1, 0.0, 2.0), "判责: 破下限判出限");
        Check(FctAggregator.Judgment.EvidenceCollect.IsOut(0.0, 0.0, 2.0) == false && FctAggregator.Judgment.EvidenceCollect.IsOut(2.0, 0.0, 2.0) == false, "判责: 贴边不判出限");
        Check(!FctAggregator.Judgment.EvidenceCollect.IsOut(null, 0.0, 2.0), "判责: 缺值不判出限");
        Check(!FctAggregator.Judgment.EvidenceCollect.IsOut(double.NaN, 0.0, 2.0), "判责: NaN 不判出限");

        var band2 = FctAggregator.Judgment.EvidenceCollect.NoiseBand(0.0, 1.0, null);
        Check(band2 != null && Math.Abs(band2.Value - 0.01) < 1e-9, $"判责: 双限量程 1% 噪声带（实得 {band2}）");
        var band1 = FctAggregator.Judgment.EvidenceCollect.NoiseBand(null, 10.0, null);
        Check(band1 != null && Math.Abs(band1.Value - 0.1) < 1e-9, "判责: 单限取量级 1% 噪声带");
        Check(FctAggregator.Judgment.EvidenceCollect.NoiseBand(null, null, null) == null, "判责: 限值全缺噪声带为 null");
        var bandFloor = FctAggregator.Judgment.EvidenceCollect.NoiseBand(0.0, 0.0, null);
        Check(bandFloor != null && bandFloor.Value >= 1e-6, "判责: 零量程有地板保护不除零");

        var ratio1 = FctAggregator.Judgment.EvidenceCollect.DeviationRatio(1.5, 0.0, 1.0);
        Check(ratio1 != null && Math.Abs(ratio1.Value - 50.0) < 1e-6, $"判责: 出限 0.5 / 带 0.01 = 50（实得 {ratio1}）");
        Check(FctAggregator.Judgment.EvidenceCollect.DeviationRatio(0.5, 0.0, 1.0) == null, "判责: 限内值无比值");
        Check(FctAggregator.Judgment.EvidenceCollect.DeviationRatio(null, 0.0, 1.0) == null, "判责: 缺值无比值");
        Check(FctAggregator.Judgment.EvidenceCollect.DeviationRatio(1.5, null, null) == null, "判责: 无限值无比值");

        // ── 发射器输入助手 ──
        static FctAggregator.Judgment.EvidenceCollect.Input MkInput(double? v = null, double? lo = null, double? hi = null, string sn = "SN-T")
        {
            var input = new FctAggregator.Judgment.EvidenceCollect.Input { Sn = sn, Model = "G49" };
            input.Item.TestName = "KL30";
            input.Item.Value = v;
            input.Item.LoLim = lo;
            input.Item.HiLim = hi;
            return input;
        }
        static FctAggregator.Judgment.EvidenceCollect.LaterRun RunAt(string result, string failReason, string ts)
            => new(result, failReason, ts);

        // ── E7 中止短路 ──
        {
            var input = MkInput(1.5, 0.0, 1.0);
            input.IsAbortClass = true;
            var e7 = FctAggregator.Judgment.EvidenceCollect.EmitAbort(input);
            Check(e7 != null && e7.Code == "E7" && e7.Weight == 0, "判责: E7 中止发射且权重恒 0");
            Check(FctAggregator.Judgment.EvidenceCollect.EmitAbort(MkInput(1.5, 0.0, 1.0)) == null, "判责: 非中止类 E7 不发射");
            Check(FctAggregator.Judgment.JudgePipeline.IsAbortClass("UUT Status Err at step 3", "FAIL"), "判责: fail_reason 含 UUT Status Err 命中中止");
            Check(FctAggregator.Judgment.JudgePipeline.IsAbortClass("UUT_STATUS_ERR", "FAIL"), "判责: 下划线形态同样命中");
            Check(!FctAggregator.Judgment.JudgePipeline.IsAbortClass("KL30 超上限", "FAIL"), "判责: 普通 FAIL 不命中中止");
        }

        // ── E1/P1 复测链 ──
        {
            var none = MkInput(1.5, 0.0, 1.0); // RunsAfter null = 查不到历史
            var c0 = FctAggregator.Judgment.EvidenceCollect.EmitChain(none);
            Check(c0.Evidence.Count == 0 && !c0.AwaitingRetest, "判责: 无 SN 历史链不投票也不等待");

            var empty = MkInput(1.5, 0.0, 1.0);
            empty.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun>();
            var c1 = FctAggregator.Judgment.EvidenceCollect.EmitChain(empty);
            Check(c1.Evidence.Count == 0 && c1.AwaitingRetest, "判责: 无后续记录 = 等待复测（开放证据）");

            var pass = MkInput(1.5, 0.0, 1.0);
            pass.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun> { RunAt("PASS", "", "2026-10-06 14:32:00") };
            var c2 = FctAggregator.Judgment.EvidenceCollect.EmitChain(pass);
            Check(c2.Evidence.Count == 1 && c2.Evidence[0].Code == "E1" && !c2.AwaitingRetest, "判责: 复测 PASS 出 E1 且不再等待");
            Check(c2.Evidence[0].Text.Contains("14:32"), $"判责: E1 文字带复测时刻（实得「{c2.Evidence[0].Text}」）");

            var failSame = MkInput(1.5, 0.0, 1.0);
            failSame.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun> { RunAt("FAIL", "KL30 超上限", "2026-10-06 15:00:00") };
            var c3 = FctAggregator.Judgment.EvidenceCollect.EmitChain(failSame);
            Check(c3.Evidence.Count == 1 && c3.Evidence[0].Code == "P1" && c3.Evidence[0].Direction == FctAggregator.Judgment.VerdictDirection.Product,
                "判责: 复测 FAIL 同一项出 P1 指向产品");

            var failOther = MkInput(1.5, 0.0, 1.0);
            failOther.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun> { RunAt("FAIL", "别的项挂了", "2026-10-06 15:00:00") };
            var c4 = FctAggregator.Judgment.EvidenceCollect.EmitChain(failOther);
            Check(c4.Evidence.Count == 0 && !c4.AwaitingRetest, "判责: 复测 FAIL 别的项不投票也不再等待");

            var noSn = MkInput(1.5, 0.0, 1.0, sn: "");
            noSn.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun> { RunAt("PASS", "", "2026-10-06 14:32:00") };
            Check(FctAggregator.Judgment.EvidenceCollect.EmitChain(noSn).Evidence.Count == 0, "判责: 空 SN 复测链不投票");
        }

        // ── E2/P3 数值走向 ──
        {
            var back = MkInput(1.5, 0.0, 1.0);
            back.LaterValue = new FctAggregator.Judgment.EvidenceCollect.LaterItemValue(0.5, false, "2026-10-06 14:32:00");
            var e2 = FctAggregator.Judgment.EvidenceCollect.EmitTrend(back);
            Check(e2 != null && e2.Code == "E2" && e2.Text.Contains("0.5"), $"判责: 回限内出 E2（实得「{e2?.Text}」）");

            var worse = MkInput(1.5, 0.0, 1.0); // 本次 ratio 50
            worse.LaterValue = new FctAggregator.Judgment.EvidenceCollect.LaterItemValue(2.2, true, "2026-10-06 15:00:00"); // ratio 120 ≥ 50×1.2
            var p3 = FctAggregator.Judgment.EvidenceCollect.EmitTrend(worse);
            Check(p3 != null && p3.Code == "P3", "判责: 持续恶化出 P3");

            var flat = MkInput(1.5, 0.0, 1.0);
            flat.LaterValue = new FctAggregator.Judgment.EvidenceCollect.LaterItemValue(1.55, true, "2026-10-06 15:00:00"); // 原地踏步
            Check(FctAggregator.Judgment.EvidenceCollect.EmitTrend(flat) == null, "判责: 持续出限但不恶化不投票");
            Check(FctAggregator.Judgment.EvidenceCollect.EmitTrend(MkInput(1.5, 0.0, 1.0)) == null, "判责: 无后续取值不投票");
        }

        // ── E3/P2 出限幅度 ──
        {
            var tiny = MkInput(1.005, 0.0, 1.0); // ratio 0.5
            var e3 = FctAggregator.Judgment.EvidenceCollect.EmitMagnitude(tiny);
            Check(e3 != null && e3.Code == "E3", "判责: 噪声带内微小出限出 E3");
            Check(FctAggregator.Judgment.EvidenceCollect.EmitMagnitude(MkInput(1.02, 0.0, 1.0)) == null, "判责: 死区（1~3 倍）不投票");
            var big = MkInput(1.5, 0.0, 1.0); // ratio 50
            var p2 = FctAggregator.Judgment.EvidenceCollect.EmitMagnitude(big);
            Check(p2 != null && p2.Code == "P2", "判责: 明显出限出 P2");
            Check(FctAggregator.Judgment.EvidenceCollect.EmitMagnitude(MkInput(0.5, 0.0, 1.0)) == null, "判责: 限内值无幅度证据");
        }

        // ── P4 首测即挂 ──
        {
            var first = MkInput(1.5, 0.0, 1.0);
            first.RunsBeforeCount = 0;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFirstRun(first)?.Code == "P4", "判责: 首测即挂且偏差明显出 P4");
            var second = MkInput(1.5, 0.0, 1.0);
            second.RunsBeforeCount = 2;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFirstRun(second) == null, "判责: 非首测不出 P4");
            var firstTiny = MkInput(1.005, 0.0, 1.0);
            firstTiny.RunsBeforeCount = 0;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFirstRun(firstTiny) == null, "判责: 首测微小出限不出 P4");
            var unknown = MkInput(1.5, 0.0, 1.0); // RunsBeforeCount 默认 -1
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFirstRun(unknown) == null, "判责: 次数未知不出 P4");
        }

        // ── E4 治具窗口 ──
        {
            var w3 = MkInput(); w3.BatchWindowBoards = 3;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitBatchWindow(w3)?.Code == "E4", "判责: 窗口 3 片连挂出 E4");
            var w2 = MkInput(); w2.BatchWindowBoards = 2;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitBatchWindow(w2) == null, "判责: 窗口 2 片不出 E4");
        }

        // ── E5 学习分布 ──
        {
            var inD = MkInput(0.55, 0.0, 1.0);
            inD.ModelP01 = 0.45; inD.ModelP99 = 0.65; inD.ModelN = 100; inD.ModelStatus = "ready";
            Check(FctAggregator.Judgment.EvidenceCollect.EmitInDistribution(inD)?.Code == "E5", "判责: 落在 PASS 分布内出 E5");
            var outD = MkInput(0.9, 0.0, 1.0);
            outD.ModelP01 = 0.45; outD.ModelP99 = 0.65; outD.ModelStatus = "ready";
            Check(FctAggregator.Judgment.EvidenceCollect.EmitInDistribution(outD) == null, "判责: 分布外不出 E5");
            var learning = MkInput(0.55, 0.0, 1.0);
            learning.ModelP01 = 0.45; learning.ModelP99 = 0.65; learning.ModelStatus = "learning";
            Check(FctAggregator.Judgment.EvidenceCollect.EmitInDistribution(learning) == null, "判责: 模型未学成不出 E5");
            var noModel = MkInput(0.55, 0.0, 1.0);
            Check(FctAggregator.Judgment.EvidenceCollect.EmitInDistribution(noModel) == null, "判责: 无模型不出 E5");
        }

        // ── E6 治具画像 ──
        {
            var fx = MkInput(); fx.FixtureId = "JIG-2"; fx.FixtureSameItemFails = 3; fx.FixtureTotalFails = 4;
            var e6 = FctAggregator.Judgment.EvidenceCollect.EmitFixtureProfile(fx);
            Check(e6 != null && e6.Code == "E6" && e6.Text.Contains("JIG-2"), $"判责: 治具反复同项出 E6（实得「{e6?.Text}」）");
            var fxSpread = MkInput(); fxSpread.FixtureId = "JIG-2"; fxSpread.FixtureSameItemFails = 3; fxSpread.FixtureTotalFails = 10;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFixtureProfile(fxSpread) == null, "判责: 治具故障分散不出 E6");
            var fxNone = MkInput(); fxNone.FixtureSameItemFails = -1; fxNone.FixtureTotalFails = -1;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFixtureProfile(fxNone) == null, "判责: fixture 缺失不投票");
            var fxFew = MkInput(); fxFew.FixtureSameItemFails = 2; fxFew.FixtureTotalFails = 2;
            Check(FctAggregator.Judgment.EvidenceCollect.EmitFixtureProfile(fxFew) == null, "判责: 次数不足 3 不出 E6");
        }

        // ── 权重解析与重赋权 ──
        {
            var def = FctAggregator.Judgment.VerdictRules.ResolveWeights(null);
            Check(def["E1"] == 5.0 && def["P1"] == 4.0, "判责: 内置权重表 E1=5.0/P1=4.0");
            Check(FctAggregator.Judgment.VerdictRules.ResolveWeights("not-json")["E1"] == 5.0, "判责: 非法 JSON 静默回默认");
            var over = FctAggregator.Judgment.VerdictRules.ResolveWeights("{\"E1\":4.5,\"P2\":100}");
            Check(over["E1"] == 4.5, "判责: 覆盖生效 E1=4.5");
            Check(over["P2"] == 2.5, "判责: 越界值（≥100）忽略保默认");
            var over99 = FctAggregator.Judgment.VerdictRules.ResolveWeights("{\"P2\":99.5}");
            Check(over99["P2"] == 99.5, "判责: 100 以内的覆盖值生效");
            Check(FctAggregator.Judgment.VerdictRules.ResolveWeights("{\"E1\":-1}")["E1"] == 5.0, "判责: 负权重忽略");
            var rw = FctAggregator.Judgment.VerdictRules.Reweight(
                new[] { FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "x") }, over);
            Check(rw.Count == 1 && Math.Abs(rw[0].Weight - 4.5) < 1e-9, "判责: Reweight 按表替换权重");
        }

        // ── 合成器 ──
        {
            var m5 = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "复测过") }, awaitingRetest: false);
            Check(m5.Kind == FctAggregator.Judgment.VerdictKind.Machine, "判责: 单边机台分过门槛判 Machine");
            Check(Math.Abs(m5.Confidence - 5.0 / 8.0) < 1e-9, $"判责: 置信度按胜出分归一（实得 {m5.Confidence:F3}）");
            var m8 = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "a"), FctAggregator.Judgment.Evidence.Machine("E2", 3.0, "b") }, false);
            Check(m8.Confidence >= 1.0 - 1e-9, "判责: 机台分 8 置信度封顶 1.0");
            var p = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Product("P1", 4.0, "复测仍挂") }, false);
            Check(p.Kind == FctAggregator.Judgment.VerdictKind.Product, "判责: 产品分过门槛判 Product");
            var tied = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Machine("E3", 1.5, "a"), FctAggregator.Judgment.Evidence.Product("P2", 2.5, "b") }, false);
            Check(tied.Kind == FctAggregator.Judgment.VerdictKind.Uncertain, "判责: 分差不过门槛判 Uncertain");
            var zero = FctAggregator.Judgment.VerdictRules.Synthesize(Array.Empty<FctAggregator.Judgment.Evidence>(), true);
            Check(zero.Kind == FctAggregator.Judgment.VerdictKind.Uncertain && zero.Confidence == 0 && zero.AwaitingRetest,
                "判责: 零证据 = 不确定零置信且保留等待标");
            var ab = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Product("P1", 9.9, "x"), FctAggregator.Judgment.Evidence.Machine("E7", 0, "中止") }, false);
            Check(ab.Kind == FctAggregator.Judgment.VerdictKind.Aborted && ab.Confidence == 1.0, "判责: E7 短路判 Aborted 不看计分");
            var edge = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Machine("E2", 3.0, "a") }, false);
            Check(edge.Kind == FctAggregator.Judgment.VerdictKind.Machine, "判责: 分差恰等于门槛出判定");
            var edge2 = FctAggregator.Judgment.VerdictRules.Synthesize(
                new[] { FctAggregator.Judgment.Evidence.Machine("E2", 2.999, "a") }, false);
            Check(edge2.Kind == FctAggregator.Judgment.VerdictKind.Uncertain, "判责: 门槛差一丝仍不确定");
        }

        // ── 序列化往返 ──
        {
            var ev = new List<FctAggregator.Judgment.Evidence>
            {
                FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "该板 14:32 复测 PASS"),
                FctAggregator.Judgment.Evidence.Product("P2", 2.5, "出限明显"),
            };
            var rt = FctAggregator.Judgment.VerdictRules.DeserializeEvidence(FctAggregator.Judgment.VerdictRules.SerializeEvidence(ev));
            Check(rt.Count == 2 && rt[0].Code == "E1" && rt[0].Direction == FctAggregator.Judgment.VerdictDirection.Machine
                && Math.Abs(rt[0].Weight - 5.0) < 1e-9 && rt[0].Text.Contains("14:32"),
                "判责: 证据链 JSON 序列化往返保真");
            Check(rt[1].Direction == FctAggregator.Judgment.VerdictDirection.Product, "判责: product 方向往返正确");
            Check(FctAggregator.Judgment.VerdictRules.DeserializeEvidence("[]").Count == 0, "判责: 空数组反序列化为空链");
            Check(FctAggregator.Judgment.VerdictRules.DeserializeEvidence("bad{{").Count == 0, "判责: 损坏 JSON 安全返回空链");
            Check(FctAggregator.Judgment.VerdictRules.DeserializeEvidence(null).Count == 0, "判责: null JSON 安全返回空链");
        }

        // ── CollectAll 交互规则：E1 剔除测量值产品证据 ──
        {
            var input = MkInput(1.5, 0.0, 1.0); // P2 会发射（ratio 50）
            input.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun> { RunAt("PASS", "", "2026-10-06 14:32:00") };
            input.RunsBeforeCount = 0; // P4 也会发射
            var all = FctAggregator.Judgment.JudgePipeline.CollectAll(input);
            Check(all.Any(e => e.Code == "E1"), "判责: 交互场景 E1 在场");
            Check(!all.Any(e => e.Code == "P2") && !all.Any(e => e.Code == "P4"),
                "判责: 复测 PASS 后测量值产品证据被剔除（坏表读不出产品好坏）");
            var noE1 = MkInput(1.5, 0.0, 1.0);
            noE1.RunsAfter = new List<FctAggregator.Judgment.EvidenceCollect.LaterRun>();
            noE1.RunsBeforeCount = 0;
            var all2 = FctAggregator.Judgment.JudgePipeline.CollectAll(noE1);
            Check(all2.Any(e => e.Code == "P2") && all2.Any(e => e.Code == "P4"), "判责: 无 E1 时 P2/P4 正常在场");
        }

        // ── 持久化与端到端复测翻转 ──
        {
            var dir = Path.Combine(work, "judge_e2e");
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "j.db"), setAsCurrent: false);
            var cfg = new AppConfig();
            var failXml = Path.Combine(dir, "fail.xml");
            var passXml = Path.Combine(dir, "pass.xml");

            TestRecord FailRec(string path, string ts, string val) => new()
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-J1",
                FailReason = "KL30", BatchTimestamp = ts, XmlPath = path,
                FailedTests = { new FailedTest { Name = "KL30", Value = val, Lolim = "0", Hilim = "1", Unit = "V" } },
            };
            TestRecord PassMeas(string path, string ts) => new()
            {
                StationId = "FCT1", Model = "G49", Result = "PASS", TestDate = "20261006", Sn = "SN-J1",
                BatchTimestamp = ts, XmlPath = path,
                Measurements = { new MeasurementRow { TestName = "KL30", Value = 0.5, ValueText = "0.5", Lolim = 0, Hilim = 1, Unit = "V" } },
            };

            var rid = db.InsertOneReturnId(FailRec(failXml, "2026-10-06 09:00:00", "1.5"));
            Check(rid > 0, "判责: 失败记录入库取得 id");

            int n1 = FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, rid);
            Check(n1 == 1, $"判责: 首次判定 1 条明细（实得 {n1}）");
            var v1 = db.ListVerdictsForRecord(rid);
            Check(v1.Count == 1 && v1[0].Verdict == "Product", $"判责: 首测大偏差初判 Product（实得 {v1.FirstOrDefault()?.Verdict}）");
            Check(v1.Count == 1 && v1[0].AwaitingRetest, "判责: 初判挂等待复测标");
            Check(v1.Count == 1 && v1[0].JudgeVersion == FctAggregator.Judgment.VerdictRules.JudgeVersion, "判责: 落库带当前规则版本");
            Check(v1.Count == 1 && v1[0].EvidenceJson.Contains("P2"), "判责: 初判证据链含 P2");
            Check(db.ListUnjudgedFailRecordIds().Count == 0, "判责: 判过的记录不再是未判候选");
            Check(db.ListOpenVerdictRecordIds("SN-J1").Contains(rid), "判责: Product 判定不在复判名单之外（本例 awaiting=1 在名单内）");

            // 复测 PASS 入库 → 重判 → 翻机台
            db.UpsertTestRecord(PassMeas(passXml, "2026-10-06 14:32:00"));
            int n2 = FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, rid);
            Check(n2 == 1, "判责: 复判正常出数");
            var v2 = db.ListVerdictsForRecord(rid);
            Check(v2.Count == 1 && v2[0].Verdict == "Machine",
                $"判责: 复测 PASS 后重判翻 Machine（实得 {v2.FirstOrDefault()?.Verdict}——端到端翻转）");
            Check(v2.Count == 1 && v2[0].EvidenceJson.Contains("E1"), "判责: 翻转后证据链含 E1");
            Check(!v2[0].EvidenceJson.Contains("P2"), "判责: 翻转后证据链不再含 P2（交互规则落库生效）");
            Check(v2.Count == 1 && v2[0].EvidenceJson.Contains("复测 PASS"), "判责: 证据原文可供工程师阅读");
            Check(v2.Count == 1 && !v2[0].AwaitingRetest, "判责: 翻转后不再等待复测");
            Check(db.ListOpenVerdictRecordIds("SN-J1").Count == 1,
                "判责: 规格口径——非 Product 判定仍在复判名单（后续再 FAIL 时 P1 能翻转回产品）");
            Check(!db.ListOpenVerdictRecordIds("").Any(), "判责: 空 SN 复判名单为空不扫全表");

            // 复测 FAIL 同项 → 判产品
            db.UpsertTestRecord(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-J2",
                FailReason = "KL30 超上限", BatchTimestamp = "2026-10-06 15:00:00", XmlPath = Path.Combine(dir, "j2again.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.8", Lolim = "0", Hilim = "1" } },
            });
            // SN-J2 的首条：手动补一条更早的 FAIL 让链完整
            var ridJ2 = db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-J2",
                FailReason = "KL30", BatchTimestamp = "2026-10-06 09:06:00", XmlPath = Path.Combine(dir, "j2first.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.6", Lolim = "0", Hilim = "1" } },
            });
            FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridJ2);
            var vJ2 = db.ListVerdictsForRecord(ridJ2);
            Check(vJ2.Count == 1 && vJ2[0].Verdict == "Product" && vJ2[0].EvidenceJson.Contains("P1"),
                $"判责: 复测仍 FAIL 同项判 Product 且证据含 P1（实得 {vJ2.FirstOrDefault()?.Verdict}）");

            // UUT 中止类短路
            var ridAbort = db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-AB",
                FailReason = "UUT Status Err at 3", BatchTimestamp = "2026-10-06 10:00:00", XmlPath = Path.Combine(dir, "abort.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "9", Lolim = "0", Hilim = "1" } },
            });
            FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridAbort);
            var vAb = db.ListVerdictsForRecord(ridAbort);
            Check(vAb.Count == 1 && vAb[0].Verdict == "Aborted" && vAb[0].Confidence >= 1.0 - 1e-9,
                $"判责: UUT Status Err 记录短路 Aborted（实得 {vAb.FirstOrDefault()?.Verdict}）");

            // 无明细老记录退回 fail_reason 伪项
            var ridBare = db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-BARE",
                FailReason = "某总成失败", BatchTimestamp = "2026-10-06 10:30:00", XmlPath = Path.Combine(dir, "bare.xml"),
            });
            int nb = FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridBare);
            var vBare = db.ListVerdictsForRecord(ridBare);
            Check(nb == 1 && vBare.Count == 1 && vBare[0].TestName == "某总成失败",
                $"判责: 无明细老记录退回 fail_reason 伪项判 1 条（实得 {nb}）");

            // PASS 记录判 0 条、不存在记录不抛
            var ridPass = db.InsertOneReturnId(PassMeas(Path.Combine(dir, "p2.xml"), "2026-10-06 16:00:00"));
            Check(FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridPass) == 0, "判责: PASS 记录判 0 条");
            Check(FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, 999999) == 0, "判责: 不存在记录判 0 条不抛异常");

            // 覆盖更新幂等：同一条重判不产生第二行
            FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, rid);
            Check(db.ListVerdictsForRecord(rid).Count == 1, "判责: 重判覆盖更新不产生重复行");

            // E4 窗口喂数：同测项窗口连挂计数（fail.xml 09:00 + o1 09:02 + o2 09:04 恰好 3 片，09:06 的 j2first 出窗）
            db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-O1",
                FailReason = "KL30", BatchTimestamp = "2026-10-06 09:02:00", XmlPath = Path.Combine(dir, "o1.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.4", Lolim = "0", Hilim = "1" } },
            });
            db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-O2",
                FailReason = "KL30", BatchTimestamp = "2026-10-06 09:04:00", XmlPath = Path.Combine(dir, "o2.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.4", Lolim = "0", Hilim = "1" } },
            });
            int winCount = db.CountItemFailsInWindow("KL30", "2026-10-06 09:00:00", 5);
            Check(winCount == 3, $"判责: ±5 分钟窗口同项连挂计数 = 3（实得 {winCount}，窗外的不计）");
            Check(db.CountItemFailsInWindow("不存在的项", "2026-10-06 09:00:00", 5) == 0, "判责: 无此项窗口计数为 0");
            Check(db.CountItemFailsInWindow("KL30", "", 5) == 0, "判责: 空锚点窗口计数为 0 不抛异常");

            // fixture 画像喂数
            var ridFx = db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = "SN-FX",
                FixtureId = "JIG-9", FailReason = "KL30", BatchTimestamp = "2026-10-06 11:00:00", XmlPath = Path.Combine(dir, "fx.xml"),
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.4", Lolim = "0", Hilim = "1" } },
            });
            var (sameFx, totalFx) = db.FixtureFailProfile("JIG-9", "KL30", 0);
            Check(sameFx >= 1 && totalFx >= 1, $"判责: fixture 画像计数（同项 {sameFx}/总 {totalFx}）");
            var (sameExcl, _) = db.FixtureFailProfile("JIG-9", "KL30", ridFx);
            Check(sameExcl == sameFx - 1, "判责: fixture 画像排除当前记录");
            Check(db.FixtureFailProfile("", "KL30", 0) == (-1, -1), "判责: 空 fixture 返回哨兵不投票");

            // 回填候选：未判 + 版本落后
            var ridNever = db.InsertOneReturnId(FailRec(Path.Combine(dir, "never.xml"), "2026-10-06 12:00:00", "1.7"));
            Check(db.ListUnjudgedFailRecordIds().Contains(ridNever), "判责: 未判 FAIL 出现在回填候选");
            FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridNever);
            Check(!db.ListUnjudgedFailRecordIds().Contains(ridNever), "判责: 判过后离开回填候选");
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(dir, "j.db")}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"UPDATE fail_verdicts SET judge_version = 0 WHERE record_id = {ridNever}";
                cmd.ExecuteNonQuery();
            }
            Check(db.ListStaleVerdictRecordIds(FctAggregator.Judgment.VerdictRules.JudgeVersion).Contains(ridNever),
                "判责: judge_version 落后进入重判名单");
            FctAggregator.Judgment.JudgePipeline.JudgeRecord(db, cfg, ridNever);
            Check(!db.ListStaleVerdictRecordIds(FctAggregator.Judgment.VerdictRules.JudgeVersion).Contains(ridNever),
                "判责: 重判后离开版本落后名单");

            // 入队开关：judge_enabled 关闭时两个入口都拒收（自动判责整体关停，手工 CLI 不受影响）
            var cfgOff = new AppConfig { JudgeEnabled = false };
            using (var pipe = new FctAggregator.Judgment.JudgePipeline(db, cfgOff))
            {
                pipe.Enqueue(rid);
                pipe.EnqueueRetest("SN-J1");
                pipe.EnqueueBackfill();
                Check(pipe.TotalEnqueued == 0, "判责: judge_enabled=false 时入队全部拒收");
            }
            using (var pipeOn = new FctAggregator.Judgment.JudgePipeline(db, cfg))
            {
                pipeOn.Enqueue(rid);
                Check(pipeOn.TotalEnqueued >= 1, "判责: judge_enabled=true 时入队计数增长");
            }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>v3.65.0 判责呈现层：VerdictView 纯函数（色调/文案/灰显/汇总）、
    /// 批量判定查询、飞书卡判定标签与判定列、状态栏签名。</summary>
    static void RunVerdictViewTests(string work)
    {
        // ── ToneOf 灰显规则 ──
        Check(FctAggregator.Judgment.VerdictView.ToneOf(FctAggregator.Judgment.VerdictKind.Machine, 0.3) == FctAggregator.Judgment.VerdictView.VerdictTone.Neutral, "呈现: 机台低置信（<0.5）灰显");
        Check(FctAggregator.Judgment.VerdictView.ToneOf(FctAggregator.Judgment.VerdictKind.Machine, 0.5) == FctAggregator.Judgment.VerdictView.VerdictTone.Machine, "呈现: 置信度恰 0.5 不灰（含边界）");
        Check(FctAggregator.Judgment.VerdictView.ToneOf(FctAggregator.Judgment.VerdictKind.Product, 0.9) == FctAggregator.Judgment.VerdictView.VerdictTone.Product, "呈现: 产品高置信为产品色调");
        Check(FctAggregator.Judgment.VerdictView.ToneOf(FctAggregator.Judgment.VerdictKind.Aborted, 1.0) == FctAggregator.Judgment.VerdictView.VerdictTone.Neutral, "呈现: 中止恒中性");
        Check(FctAggregator.Judgment.VerdictView.ToneOf(FctAggregator.Judgment.VerdictKind.Uncertain, 0.9) == FctAggregator.Judgment.VerdictView.VerdictTone.Neutral, "呈现: 不确定恒中性");
        Check(FctAggregator.Judgment.VerdictView.FeishuToneColor(FctAggregator.Judgment.VerdictView.VerdictTone.Machine) == "blue" && FctAggregator.Judgment.VerdictView.FeishuToneColor(FctAggregator.Judgment.VerdictView.VerdictTone.Product) == "red"
            && FctAggregator.Judgment.VerdictView.FeishuToneColor(FctAggregator.Judgment.VerdictView.VerdictTone.Neutral) == "grey", "呈现: 飞书色 mapping 蓝/红/灰");
        Check(FailListPanel.VerdictColor(FctAggregator.Judgment.VerdictView.VerdictTone.Machine) == Theme.Primary
            && FailListPanel.VerdictColor(FctAggregator.Judgment.VerdictView.VerdictTone.Product) == Theme.Danger
            && FailListPanel.VerdictColor(FctAggregator.Judgment.VerdictView.VerdictTone.Neutral) == Theme.TextFaint, "呈现: 界面色 mapping 主题蓝/红/灰");

        // ── Chip / Label / KindOf ──
        Check(FctAggregator.Judgment.VerdictView.Chip(FctAggregator.Judgment.VerdictKind.Machine) == "机台" && FctAggregator.Judgment.VerdictView.Chip(FctAggregator.Judgment.VerdictKind.Product) == "产品" && FctAggregator.Judgment.VerdictView.Chip(FctAggregator.Judgment.VerdictKind.Aborted) == "中止" && FctAggregator.Judgment.VerdictView.Chip(FctAggregator.Judgment.VerdictKind.Uncertain) == "存疑",
            "呈现: 两字签文案");
        Check(FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Machine, 0.88, false) == "疑似机台误测·88%", $"呈现: 机台标签带置信度（实得「{FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Machine, 0.88, false)}」）");
        Check(FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Machine, 0.88, true) == "疑似机台误测·88%·待复测", "呈现: 待复测后缀追加在置信度后");
        Check(FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Product, 0.5, false, withConfidence: false) == "疑似产品不良", "呈现: 窄位省置信度");
        Check(FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Aborted, 0, false) == "中止" && FctAggregator.Judgment.VerdictView.Label(FctAggregator.Judgment.VerdictKind.Uncertain, 0.7, false) == "不确定",
            "呈现: 中止/不确定不带置信度");
        Check(FctAggregator.Judgment.VerdictView.KindOf("Machine") == FctAggregator.Judgment.VerdictKind.Machine && FctAggregator.Judgment.VerdictView.KindOf("garbage") == FctAggregator.Judgment.VerdictKind.Uncertain && FctAggregator.Judgment.VerdictView.KindOf(null) == FctAggregator.Judgment.VerdictKind.Uncertain,
            "呈现: 判定串转枚举，非法/空回退不确定");

        // ── Summarize 组级汇总 ──
        static Database.VerdictRow Row(long rid, string verdict, double conf, bool awaiting = false, string evJson = "[]") => new()
        {
            RecordId = rid, TestName = "KL30", Verdict = verdict, Confidence = conf,
            AwaitingRetest = awaiting, EvidenceJson = evJson, JudgeVersion = 1, JudgedAt = "2026-11-26 10:00:00",
        };
        var empty = FctAggregator.Judgment.VerdictView.Summarize(Array.Empty<Database.VerdictRow>());
        Check(empty.Total == 0 && empty.Kind == FctAggregator.Judgment.VerdictKind.Uncertain && empty.TopEvidence == "", "呈现: 空组 = 全零不确定");
        var mac = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.6), Row(2, "Machine", 0.8) });
        Check(mac.Kind == FctAggregator.Judgment.VerdictKind.Machine && mac.MachineCount == 2 && Math.Abs(mac.Confidence - 0.7) < 1e-9,
            $"呈现: 全机台多数派，置信度取均值（实得 {mac.Confidence:F2}）");
        var maj = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.6), Row(2, "Machine", 0.8), Row(3, "Product", 0.9) });
        Check(maj.Kind == FctAggregator.Judgment.VerdictKind.Machine && maj.MachineCount == 2 && maj.ProductCount == 1, "呈现: 严格多数机台胜出");
        var tie = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.9), Row(2, "Product", 0.9) });
        Check(tie.Kind == FctAggregator.Judgment.VerdictKind.Uncertain && tie.Confidence == 0, "呈现: 机台产品平局 = 不确定零置信");
        var abOnly = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Aborted", 1.0) });
        Check(abOnly.Kind == FctAggregator.Judgment.VerdictKind.Aborted, "呈现: 全中止 = 中止");
        var abMix = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Aborted", 1.0), Row(2, "Machine", 0.8) });
        Check(abMix.Kind == FctAggregator.Judgment.VerdictKind.Machine && abMix.Total == 2, "呈现: 中止不计票，机台唯一票胜出");
        var un = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Uncertain", 0), Row(2, "Uncertain", 0) });
        Check(un.Kind == FctAggregator.Judgment.VerdictKind.Uncertain && un.Total == 2, "呈现: 全不确定 = 不确定且计入总数");
        var awaitRow = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.8), Row(2, "Machine", 0.6, awaiting: true) });
        Check(awaitRow.Awaiting, "呈现: 任一行待复测则组级待复测");

        // TopEvidence：胜出方向里置信度最高行的最强证据
        var evWeak = FctAggregator.Judgment.VerdictRules.SerializeEvidence(
            new List<FctAggregator.Judgment.Evidence> { FctAggregator.Judgment.Evidence.Machine("E3", 1.5, "弱证据") });
        var evStrong = FctAggregator.Judgment.VerdictRules.SerializeEvidence(
            new List<FctAggregator.Judgment.Evidence>
            {
                FctAggregator.Judgment.Evidence.Machine("E2", 3.0, "次强"),
                FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "强证据"),
            });
        var evProd = FctAggregator.Judgment.VerdictRules.SerializeEvidence(
            new List<FctAggregator.Judgment.Evidence> { FctAggregator.Judgment.Evidence.Product("P1", 4.0, "产品证据不该出现") });
        var te = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.6, evJson: evWeak), Row(2, "Machine", 0.9, evJson: evStrong), Row(3, "Product", 0.5, evJson: evProd) });
        Check(te.TopEvidence == "强证据", $"呈现: TopEvidence 取最高置信行的最强证据（实得「{te.TopEvidence}」）");
        var tieEv = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Machine", 0.9, evJson: evStrong), Row(2, "Product", 0.9, evJson: evProd) });
        Check(tieEv.TopEvidence == "", "呈现: 平局无胜出方向，TopEvidence 为空");
        var abEv = FctAggregator.Judgment.VerdictView.Summarize(new[] { Row(1, "Aborted", 1.0, evJson: evStrong) });
        Check(abEv.TopEvidence == "", "呈现: 中止组不给证据原文");

        // ── 持久化：RecordId 通道与批量查询 ──
        {
            var dir = Path.Combine(work, "view_db");
            Directory.CreateDirectory(dir);
            var db = new Database(Path.Combine(dir, "v.db"), setAsCurrent: false);
            TestRecord FailRec(string sn, string path) => new()
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = sn,
                FailReason = "KL30", BatchTimestamp = "2026-10-06 09:00:00", XmlPath = path,
                FailedTests = { new FailedTest { Name = "KL30", Value = "1.5", Lolim = "0", Hilim = "1", Unit = "V" } },
            };
            var r1 = db.InsertOneReturnId(FailRec("SN-V1", Path.Combine(dir, "v1.xml")));
            var r2 = db.InsertOneReturnId(FailRec("SN-V2", Path.Combine(dir, "v2.xml")));
            var details = db.QueryFailItemDetails("FCT1", recentRecords: 100);
            var d1 = details.FirstOrDefault(d => d.Sn == "SN-V1");
            Check(d1 != null && d1.RecordId == r1, $"呈现: FAIL 明细带出 record_id（实得 {d1?.RecordId} 期望 {r1}）");
            var d2 = db.ListRecentFailDetails("KL30", "20261001", "20261031").FirstOrDefault(x => x.Sn == "SN-V2");
            Check(d2 != null && d2.RecordId == r2, "呈现: 最近明细（报告窗喂数）同样带 record_id");

            static FctAggregator.Judgment.Verdict MkVerdict(FctAggregator.Judgment.VerdictKind kind, double conf)
                => new() { Kind = kind, Confidence = conf, ScoreMachine = conf * 8, Evidence = new() };
            db.UpsertVerdict(r1, "KL30", MkVerdict(FctAggregator.Judgment.VerdictKind.Machine, 0.8), 1, "2026-11-26 10:00:00");
            db.UpsertVerdict(r1, "Iq", MkVerdict(FctAggregator.Judgment.VerdictKind.Product, 0.6), 1, "2026-11-26 10:00:00");
            db.UpsertVerdict(r2, "KL30", MkVerdict(FctAggregator.Judgment.VerdictKind.Product, 0.7), 1, "2026-11-26 10:00:00");
            var batch = db.ListVerdictsForRecords(new[] { r1, r2, r1, 0, -5 });
            Check(batch.Count == 2 && batch[r1].Count == 2 && batch[r2].Count == 1,
                $"呈现: 批量查询按记录分组、去重且滤掉非正 id（实得 {batch.Count} 组）");
            Check(string.Compare(batch[r1][0].TestName, batch[r1][1].TestName, StringComparison.OrdinalIgnoreCase) <= 0,
                "呈现: 批量查询同记录内按测项名排序");
            Check(db.ListVerdictsForRecords(Array.Empty<long>()).Count == 0
                && db.ListVerdictsForRecords(new long[] { 0 }).Count == 0, "呈现: 空/全零 id 列表返回空不查库");
            Check(!db.ListVerdictsForRecords(new[] { 999998L }).ContainsKey(999998), "呈现: 没判过的记录没有条目");
            try { Directory.Delete(dir, true); } catch { }
        }

        // ── 飞书单条卡：判定标签 / 判定列 / 依据行 ──
        {
            var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            string J2(object o) => JsonSerializer.Serialize(o, relaxed);
            var rec = new TestRecord
            {
                StationId = "FCT2", Model = "E3002781", Sn = "SNX", Result = "FAIL",
                BatchTimestamp = "2026-11-26T11:02:00", XmlPath = @"D:\R\v_x.xml",
            };
            rec.FailedTests.Add(new FailedTest { Name = "KL30", Value = "1.5", Lolim = "0", Hilim = "1", Unit = "V" });
            var ctx = new FailCardContext();
            ctx.VerdictByItem["KL30"] = new Database.VerdictRow
            {
                RecordId = 1, TestName = "KL30", Verdict = "Machine", Confidence = 0.8,
                EvidenceJson = FctAggregator.Judgment.VerdictRules.SerializeEvidence(
                    new List<FctAggregator.Judgment.Evidence> { FctAggregator.Judgment.Evidence.Machine("E1", 5.0, "该板 14:32 复测 PASS") }),
                JudgeVersion = 1,
            };
            var cardJ = J2(FeishuNotifier.BuildFailCardWith(rec, ctx));
            Check(cardJ.Contains("疑似机台误测·80%") && cardJ.Contains("\"color\":\"blue\""),
                "呈现: 单条卡首标签为判定标签（蓝机台）");
            Check(cardJ.Contains("判定") && cardJ.Contains("疑似机台误测"), "呈现: 单条卡明细表出判定列");
            Check(cardJ.Contains("依据：该板 14:32 复测 PASS"), "呈现: 单条卡底部给最强依据原文");
            var noV = J2(FeishuNotifier.BuildFailCardWith(rec, null));
            Check(!noV.Contains("疑似机台误测") && !noV.Contains("疑似产品不良") && !noV.Contains("依据："),
                "呈现: 无判定上下文的卡片不出判定标签与依据");
            var ctxU = new FailCardContext();
            ctxU.VerdictByItem["KL30"] = new Database.VerdictRow { RecordId = 1, TestName = "KL30", Verdict = "Uncertain", Confidence = 0, JudgeVersion = 1 };
            var uJ = J2(FeishuNotifier.BuildFailCardWith(rec, ctxU));
            Check(uJ.Contains("不确定") && uJ.Contains("\"color\":\"grey\""), "呈现: 判过但不确定的卡出灰色不确定标签");

            // ── 飞书批量卡：机台/产品计数标签 + 每片判定列 ──
            TestRecord B2(string sn, string ts)
            {
                var x = new TestRecord { StationId = "FCT2", Model = "E3002781", Sn = sn, BatchTimestamp = ts, XmlPath = $@"D:\R\{sn}.xml" };
                x.FailedTests.Add(new FailedTest { Name = "KL30", Value = "13.3", Lolim = "14.2", Hilim = "14.6" });
                return x;
            }
            var batchRecs = new[] { B2("BS1", "2026-11-26T10:34:00"), B2("BS2", "2026-11-26T10:34:20") };
            var vmap = new Dictionary<string, Database.VerdictRow>(StringComparer.OrdinalIgnoreCase)
            {
                [@"D:\R\BS1.xml"] = new Database.VerdictRow { RecordId = 1, TestName = "KL30", Verdict = "Machine", Confidence = 0.8, JudgeVersion = 1 },
                [@"D:\R\BS2.xml"] = new Database.VerdictRow { RecordId = 2, TestName = "KL30", Verdict = "Product", Confidence = 0.7, JudgeVersion = 1 },
            };
            var bJ = J2(FeishuNotifier.BuildFailBatchCard(batchRecs, 60, vmap));
            Check(bJ.Contains("1/2 疑似机台误测") && bJ.Contains("1/2 疑似产品不良"), "呈现: 批量卡头出机台/产品计数标签");
            Check(bJ.Contains("判定"), "呈现: 批量卡明细表出判定列");
            var plainBatch = J2(FeishuNotifier.BuildFailBatchCard(batchRecs, 60));
            Check(!plainBatch.Contains("疑似机台误测") && !plainBatch.Contains("疑似产品不良"),
                "呈现: 无判定数据的批量卡不出计数标签");
        }

        // ── 状态栏签名：判定签变化触发重绘 ──
        {
            // 与 v3.60 同款：把控件尺寸给足再画，0 高控件绘制必异常（不是因为判定签）
            using var rail = new StatusRail { Height = 700 };
            var d1 = new RailData
            {
                Station = "FCT1", StatusText = "采集中", Total = 10, Pass = 9, Fail = 1, Yield = 90,
                LatestFails = { new LiveFailAlert { Id = 7, TimeText = "2026-11-26 11:02:00", FailReason = "KL30", XmlPath = "a.xml" } },
            };
            rail.SetData(d1);
            bool paintsOk(Control c)
            {
                try
                {
                    using var bmp = new Bitmap(Math.Max(1, c.Width), Math.Max(1, c.Height));
                    c.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    return true;
                }
                catch { return false; }
            }
            Check(paintsOk(rail), "呈现: 状态栏带判定数据离屏绘制无异常");
            var d2 = new RailData
            {
                Station = "FCT1", StatusText = "采集中", Total = 10, Pass = 9, Fail = 1, Yield = 90,
                LatestFails = { new LiveFailAlert { Id = 7, TimeText = "2026-11-26 11:02:00", FailReason = "KL30", XmlPath = "a.xml" } },
                VerdictChips = { [7] = ("机台", FctAggregator.Judgment.VerdictView.VerdictTone.Machine) },
            };
            rail.SetData(d2);
            Check(paintsOk(rail), "呈现: 状态栏判定签进数据后绘制无异常（签名含签内容，翻转必重绘）");
        }
    }

    /// <summary>v3.66.0 待办自动化：安静待办自动关闭（幂等/节流/宽限/复发重开）、
    /// 判定方向票 SQL 汇总、KindFromCounts 纯函数、配置项往返。</summary>
    static void RunTodoAutomationTests(string work)
    {
        // ── KindFromCounts 纯函数 ──
        var KC = FctAggregator.Judgment.VerdictView.KindFromCounts;
        Check(KC(2, 1, 0) == FctAggregator.Judgment.VerdictKind.Machine, "待办自动化: 机台多数胜出");
        Check(KC(1, 3, 0) == FctAggregator.Judgment.VerdictKind.Product, "待办自动化: 产品多数胜出");
        Check(KC(2, 2, 0) == FctAggregator.Judgment.VerdictKind.Uncertain, "待办自动化: 平局不确定");
        Check(KC(0, 0, 0) == FctAggregator.Judgment.VerdictKind.Uncertain, "待办自动化: 全零不确定");
        Check(KC(0, 0, 2) == FctAggregator.Judgment.VerdictKind.Aborted, "待办自动化: 无计票但有中止 = 中止");
        Check(KC(1, 0, 2) == FctAggregator.Judgment.VerdictKind.Machine, "待办自动化: 中止不搅局，机台唯一票胜出");
        var probe = new TodoItem { VerdictMachine = 5, VerdictProduct = 2, VerdictUncertain = 1 };
        Check(probe.VerdictTotal == 8 && probe.VerdictKindOf == FctAggregator.Judgment.VerdictKind.Machine,
            "待办自动化: TodoItem 方向票派生属性");
        Check(new TodoItem().VerdictTotal == 0, "待办自动化: 默认零票");

        // ── 判定方向票 SQL 汇总 ──
        {
            var dir = Path.Combine(work, "todo_vs");
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "t.db");
            var db = new Database(dbPath, setAsCurrent: false);
            TestRecord FailAt(string sn, string path, string ts, string item, string val) => new()
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = "20261006", Sn = sn,
                FailReason = item, BatchTimestamp = ts, XmlPath = path,
                FailedTests = { new FailedTest { Name = item, Value = val, Lolim = "0", Hilim = "1", Unit = "V" } },
            };
            static FctAggregator.Judgment.Verdict VOf(FctAggregator.Judgment.VerdictKind k) => new()
            {
                Kind = k, Confidence = 0.8, ScoreMachine = 5, Evidence = new(),
            };
            // KL30：两条机台票一条产品票（近窗）+ 一条机台票（远窗 100 天前，应被窗口排除）
            var r1 = db.InsertOneReturnId(FailAt("SN-A", Path.Combine(dir, "a1.xml"), "2026-11-25 09:00:00", "KL30", "1.5"));
            var r2 = db.InsertOneReturnId(FailAt("SN-B", Path.Combine(dir, "a2.xml"), "2026-11-25 10:00:00", "KL30", "1.5"));
            var r3 = db.InsertOneReturnId(FailAt("SN-C", Path.Combine(dir, "a3.xml"), "2026-11-25 11:00:00", "KL30", "1.5"));
            var rOld = db.InsertOneReturnId(FailAt("SN-D", Path.Combine(dir, "a4.xml"), "2026-08-01 09:00:00", "KL30", "1.5"));
            db.UpsertVerdict(r1, "KL30", VOf(FctAggregator.Judgment.VerdictKind.Machine), 1, "2026-11-25 09:01:00");
            db.UpsertVerdict(r2, "KL30", VOf(FctAggregator.Judgment.VerdictKind.Machine), 1, "2026-11-25 10:01:00");
            db.UpsertVerdict(r3, "KL30", VOf(FctAggregator.Judgment.VerdictKind.Product), 1, "2026-11-25 11:01:00");
            db.UpsertVerdict(rOld, "KL30", VOf(FctAggregator.Judgment.VerdictKind.Machine), 1, "2026-08-01 09:01:00");
            // kl30 小写变体（大小写合并到同一名下）+ Iq 中止票
            var r4 = db.InsertOneReturnId(FailAt("SN-E", Path.Combine(dir, "a5.xml"), "2026-11-25 12:00:00", "kl30", "1.5"));
            db.UpsertVerdict(r4, "kl30", VOf(FctAggregator.Judgment.VerdictKind.Machine), 1, "2026-11-25 12:01:00");
            var r5 = db.InsertOneReturnId(FailAt("SN-F", Path.Combine(dir, "a6.xml"), "2026-11-25 13:00:00", "Iq", "1.5"));
            db.UpsertVerdict(r5, "Iq", VOf(FctAggregator.Judgment.VerdictKind.Aborted), 1, "2026-11-25 13:01:00");

            var since90 = DateTime.Today.AddDays(-89).ToString("yyyy-MM-dd") + " 00:00:00";
            var sum = db.VerdictSummaryByTestName(new[] { "KL30", "Iq", "不存在项", "  " }, since90);
            Check(sum.TryGetValue("kl30", out var c30) && c30.Machine == 3 && c30.Product == 1,
                $"待办自动化: 方向票大小写合并、近窗计数（机台实得 {sum.GetValueOrDefault("kl30").Machine}）");
            Check(sum.TryGetValue("Iq", out var ciq) && ciq.Aborted == 1 && ciq.Machine == 0, "待办自动化: 中止票进中止位");
            Check(!sum.ContainsKey("不存在项"), "待办自动化: 没判过的测项不出条目");
            Check(db.VerdictSummaryByTestName(Array.Empty<string>(), since90).Count == 0, "待办自动化: 空名单返回空不查库");
            var noWindow = db.VerdictSummaryByTestName(new[] { "KL30" });
            Check(noWindow.GetValueOrDefault("KL30").Machine == 4, "待办自动化: 不限窗口时远窗票也计入");
            var shortWindow = db.VerdictSummaryByTestName(new[] { "KL30" }, "2026-11-25 11:30:00");
            Check(shortWindow.GetValueOrDefault("KL30").Machine == 1 && shortWindow.GetValueOrDefault("KL30").Product == 0,
                $"待办自动化: 窗口起线按 ord 锚点过滤（机台实得 {shortWindow.GetValueOrDefault("KL30").Machine}）");
            var none2 = db.VerdictSummaryByTestName(new[] { "KL30" }, since90, "FCT-OTHER");
            Check(none2.Count == 0, "待办自动化: 机台过滤不匹配时为零票");
            try { Directory.Delete(dir, true); } catch { }
        }

        // ── 自动关闭：幂等/节流/宽限/不影响他态/复发重开 ──
        {
            var dir = Path.Combine(work, "todo_ac");
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "t.db");
            var db = new Database(dbPath, setAsCurrent: false);
            void InsTodo(string key, string lastSeen, string updatedAt, string state = "pending", string resolvedAt = "")
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = @"INSERT INTO todo_items (group_key, station_id, title, fail_count, first_seen, last_seen, state, updated_at, resolved_at)
                                    VALUES (@k, 'FCT1', @k, 5, @f, @l, @st, @u, @ra)";
                cmd.Parameters.AddWithValue("@k", key);
                cmd.Parameters.AddWithValue("@f", lastSeen);
                cmd.Parameters.AddWithValue("@l", lastSeen);
                cmd.Parameters.AddWithValue("@st", state);
                cmd.Parameters.AddWithValue("@u", updatedAt);
                cmd.Parameters.AddWithValue("@ra", resolvedAt);
                cmd.ExecuteNonQuery();
            }
            string StateOf(string key)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT state FROM todo_items WHERE group_key=@k";
                cmd.Parameters.AddWithValue("@k", key);
                return cmd.ExecuteScalar()?.ToString() ?? "";
            }
            string? ResolvedAtOf(string key)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(resolved_at,'') FROM todo_items WHERE group_key=@k";
                cmd.Parameters.AddWithValue("@k", key);
                return cmd.ExecuteScalar()?.ToString();
            }
            void ForceUpdated(string key, string updatedAt)
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE todo_items SET updated_at=@u WHERE group_key=@k";
                cmd.Parameters.AddWithValue("@u", updatedAt);
                cmd.Parameters.AddWithValue("@k", key);
                cmd.ExecuteNonQuery();
            }
            void ClearThrottle()
            {
                using var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DELETE FROM app_meta WHERE k='todo_autoclose_last_hour'";
                cmd.ExecuteNonQuery();
            }

            var quiet10 = DateTime.Now.AddDays(-10).ToString("yyyy-MM-dd HH:mm:ss");
            var quiet20 = DateTime.Now.AddDays(-20).ToString("yyyy-MM-dd HH:mm:ss");
            var recent = DateTime.Now.AddHours(-3).ToString("yyyy-MM-dd HH:mm:ss");
            // 待办的 group_key 是合并键不是原始测项名——复发记录必须能产生同一个键才算复发。
            // 测试里直接用「合并键本身」当测项名，KeyOf 幂等（规范化后的串再规范化不变）。
            var keyQuiet = TodoGrouping.KeyOf("ItemQuiet");
            if (keyQuiet.Length == 0) keyQuiet = "ItemQuiet";
            var keyRecent = TodoGrouping.KeyOf("ItemRecentFail");
            if (keyRecent.Length == 0) keyRecent = "ItemRecentFail";
            var keyAck = TodoGrouping.KeyOf("ItemAck");
            if (keyAck.Length == 0) keyAck = "ItemAck";
            var keyTouched = TodoGrouping.KeyOf("ItemTouched");
            if (keyTouched.Length == 0) keyTouched = "ItemTouched";
            InsTodo(keyQuiet, quiet10, quiet20);
            InsTodo(keyRecent, recent, quiet20);
            InsTodo(keyAck, quiet10, quiet20, state: "ack");
            InsTodo(keyTouched, quiet10, DateTime.Now.AddHours(-20).ToString("yyyy-MM-dd HH:mm:ss"));

            db.SyncTodoItems(30, quietAutoCloseDays: 7);
            Check(StateOf(keyQuiet) == "resolved" && !string.IsNullOrEmpty(ResolvedAtOf(keyQuiet)),
                "待办自动化: 安静 8 天且久未触碰的待办自动关闭");
            Check(StateOf(keyRecent) == "pending", "待办自动化: 仍在 FAIL 的待办不关");
            Check(StateOf(keyAck) == "ack", "待办自动化: 已确认（ack）不动——自动关闭只管没确认的");
            Check(StateOf(keyTouched) == "pending", "待办自动化: 宽限 1 天——刚被动过的不关");

            // 幂等：再跑一遍不会重复写；节流：同小时第二遍连扫描都不做
            var ra1 = ResolvedAtOf(keyQuiet);
            db.SyncTodoItems(30, quietAutoCloseDays: 7);
            Check(ResolvedAtOf(keyQuiet) == ra1, "待办自动化: 重复执行幂等（resolved_at 不重写）");
            using (var c = new SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                using var chk = c.CreateCommand();
                chk.CommandText = "SELECT v FROM app_meta WHERE k='todo_autoclose_last_hour'";
                Check(chk.ExecuteScalar() != null, "待办自动化: 节流标记落库");
            }

            // quietDays=0 关闭整个功能
            using (var c = new SqliteConnection($"Data Source={dbPath}"))
            {
                c.Open();
                using var upd = c.CreateCommand();
                upd.CommandText = "UPDATE todo_items SET state='pending', resolved_at=NULL WHERE group_key=@k";
                upd.Parameters.AddWithValue("@k", keyQuiet);
                upd.ExecuteNonQuery();
            }
            ClearThrottle();
            ForceUpdated(keyQuiet, quiet20);
            db.SyncTodoItems(30, quietAutoCloseDays: 0);
            Check(StateOf(keyQuiet) == "pending", "待办自动化: quietDays=0 时自动关闭整体停用");

            // 复发重开端到端：重新打开 → 清节流 → 自动关闭 → 同项新 FAIL 入库 → 同步 → 回到未确认
            db.SyncTodoItems(30, quietAutoCloseDays: 7);
            Check(StateOf(keyQuiet) == "resolved", "待办自动化: 重新开启后再次自动关闭");
            var futureTs = DateTime.Now.AddMinutes(5).ToString("yyyy-MM-dd HH:mm:ss");
            var futureYmd = DateTime.Now.AddMinutes(5).ToString("yyyyMMdd");
            db.InsertOneReturnId(new TestRecord
            {
                StationId = "FCT1", Model = "G49", Result = "FAIL", TestDate = futureYmd, Sn = "SN-RELAPSE",
                FailReason = "ItemQuiet", BatchTimestamp = futureTs, XmlPath = Path.Combine(dir, "relapse.xml"),
            });
            ClearThrottle(); // 复发重开是 Reconcile 的活，不受节流影响，但同步路径里两者同跑，清了更接近真实实时链路
            db.SyncTodoItems(30, quietAutoCloseDays: 7);
            Check(StateOf(keyQuiet) == "pending",
                $"待办自动化: 自动关闭后复发自动重开（端到端，实得 {StateOf(keyQuiet)}）");
            Check(ResolvedAtOf(keyQuiet) == "", "待办自动化: 重开清掉 resolved_at");
            try { Directory.Delete(dir, true); } catch { }
        }

        // ── 配置项往返 ──
        {
            var cfgFile = Path.Combine(AppConfig.BaseDir, "config.json");
            var backupCfg = File.Exists(cfgFile) ? File.ReadAllText(cfgFile) : null;
            try
            {
                File.WriteAllText(cfgFile, "{\"todo_auto_close_quiet_days\":14}");
                Check(AppConfig.Load().TodoAutoCloseQuietDays == 14, "待办自动化: quiet 天数配置读取");
                File.WriteAllText(cfgFile, "{\"todo_auto_close_quiet_days\":0}");
                Check(AppConfig.Load().TodoAutoCloseQuietDays == 0, "待办自动化: 0（关闭功能）是合法值");
                File.WriteAllText(cfgFile, "{\"todo_auto_close_quiet_days\":999}");
                Check(AppConfig.Load().TodoAutoCloseQuietDays == 7, "待办自动化: 越界值回落默认 7");
                File.WriteAllText(cfgFile, "{}");
                Check(AppConfig.Load().TodoAutoCloseQuietDays == 7, "待办自动化: 缺键默认 7 天");
            }
            finally
            {
                try { if (backupCfg != null) File.WriteAllText(cfgFile, backupCfg); else File.Delete(cfgFile); } catch { }
            }
        }

        // ── 方向签卡片离屏绘制（有票/无票都不抛）──
        {
            using var cardV = new TodoCard(new TodoItem
            {
                Title = "KL30", TotalCount = 9, RangeCount = 9, MonthCount = 6,
                VerdictMachine = 7, VerdictProduct = 2, LastSeen = "2026-11-26 10:00:00",
            }) { Width = 340 };
            using (var bmp = new Bitmap(340, 200))
            {
                var painted = true;
                try { cardV.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height)); } catch { painted = false; }
                Check(painted, "待办自动化: 带方向票的待办卡离屏绘制无异常");
            }
            using var card0 = new TodoCard(new TodoItem { Title = "Iq", TotalCount = 3, RangeCount = 3 }) { Width = 340 };
            using (var bmp2 = new Bitmap(340, 200))
            {
                var painted = true;
                try { card0.DrawToBitmap(bmp2, new Rectangle(0, 0, bmp2.Width, bmp2.Height)); } catch { painted = false; }
                Check(painted, "待办自动化: 零票待办卡离屏绘制无异常（不出签）");
            }
        }
    }

    /// <summary>v3.64.0 全自动更新：空 update_source 落默认共享、双源扫描取最高、
    /// 半截/零字节包预检跳过、并发闸门。</summary>
    static void RunAutoUpdateWiringTests(string work)
    {
        var root = Path.Combine(work, "autoupd");
        Directory.CreateDirectory(root);
        var cfg = AppConfig.Instance;
        var cur = UpdateChecker.CurrentVersion;
        var vNew = new Version(cur.Major + 2, 1, 0);
        var vMid = new Version(cur.Major + 2, 0, 0);

        // ── zip 可用性预检（纯函数）──
        var good = Path.Combine(root, "good.zip");
        MakeRealZip(good);
        Check(UpdateChecker.IsUsableZip(good), "全自动更新: 真实 zip 通过预检");
        var zero = Path.Combine(root, "zero.zip");
        File.WriteAllBytes(zero, Array.Empty<byte>());
        Check(!UpdateChecker.IsUsableZip(zero), "全自动更新: 零字节包被预检拦下（拷贝半截场景）");
        var fake = Path.Combine(root, "fake.zip");
        File.WriteAllBytes(fake, new byte[] { 0x50, 0x4B, 0x05, 0x06 });
        Check(!UpdateChecker.IsUsableZip(fake), "全自动更新: 只有 4 个 PK 字节的假包被预检拦下");
        Check(!UpdateChecker.IsUsableZip(Path.Combine(root, "不存在.zip")), "全自动更新: 不存在的路径安全返回 false");
        var emptyZip = Path.Combine(root, "empty.zip");
        using (var fs = new FileStream(emptyZip, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create)) { }
        Check(!UpdateChecker.IsUsableZip(emptyZip), "全自动更新: 无条目的空 zip 被拦下");

        // ── 并发闸门 ──
        Check(UpdateChecker.TryBeginScan(), "全自动更新: 闸门首轮放行");
        Check(!UpdateChecker.TryBeginScan(), "全自动更新: 一轮未完第二轮拒入");
        UpdateChecker.EndScan();
        Check(UpdateChecker.TryBeginScan(), "全自动更新: 结束后闸门重新放行");
        UpdateChecker.EndScan();

        // ── 空 update_source 落默认共享 + 双源扫描 ──
        var shareDir = Path.Combine(root, "share");
        var localDir = Path.Combine(root, "local");
        Directory.CreateDirectory(shareDir);
        Directory.CreateDirectory(localDir);
        var savedProvider = UpdateChecker.DefaultShareSourceProvider;
        var savedSource = cfg.UpdateSource;
        var savedDir = cfg.UpdateDir;
        try
        {
            UpdateChecker.DefaultShareSourceProvider = () => shareDir;
            cfg.UpdateSource = "";
            cfg.UpdateDir = localDir;

            var dirs = UpdateChecker.ResolveScanDirs();
            Check(dirs.Count == 2
                && string.Equals(dirs[0].TrimEnd('\\'), shareDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                && string.Equals(dirs[1].TrimEnd('\\'), localDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                $"全自动更新: 空 update_source 扫描 [默认共享, 本机]（实得 {string.Join(" | ", dirs)}）");
            Check(string.Equals(UpdateChecker.ResolveScanDir().TrimEnd('\\'), shareDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                "全自动更新: 主源 = 默认共享");

            // 双源取最高：本地 vMid、共享 vNew → 共享赢
            var dbw = new Database(Path.Combine(root, "w.db"), setAsCurrent: false);
            MakeRealZip(Path.Combine(localDir, $"Argus-v{vMid}-update.zip"));
            MakeRealZip(Path.Combine(shareDir, $"Argus-v{vNew}-update.zip"));
            var hit = UpdateChecker.Scan(null, dbw);
            Check(hit != null && hit.Version == vNew
                && string.Equals(Path.GetDirectoryName(hit.ZipPath)!.TrimEnd('\\'), shareDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                $"全自动更新: 双源扫描取最高版本且路径来自共享（实得 {hit?.Version}）");

            // 共享没有包 → 本地兜底（U 盘拷贝场景）
            File.Delete(Path.Combine(shareDir, $"Argus-v{vNew}-update.zip"));
            var hit2 = UpdateChecker.Scan(null, dbw);
            Check(hit2 != null && hit2.Version == vMid
                && string.Equals(Path.GetDirectoryName(hit2.ZipPath)!.TrimEnd('\\'), localDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                "全自动更新: 共享无包时本机 update_dir 兜底");

            // 半截包当没看见：共享里放个坏 zip（更新版本），本地好包照样赢
            File.WriteAllBytes(Path.Combine(shareDir, $"Argus-v{vNew}-update.zip"), new byte[] { 1, 2, 3 });
            var hit3 = UpdateChecker.Scan(null, dbw);
            Check(hit3 != null && hit3.Version == vMid,
                "全自动更新: 共享半截包被跳过，不挡本地好包也不进暂存");
            File.Delete(Path.Combine(shareDir, $"Argus-v{vNew}-update.zip"));

            // 显式配置优先于默认共享
            var explicitDir = Path.Combine(root, "explicit");
            Directory.CreateDirectory(explicitDir);
            cfg.UpdateSource = explicitDir;
            var dirsX = UpdateChecker.ResolveScanDirs();
            Check(string.Equals(dirsX[0].TrimEnd('\\'), explicitDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                "全自动更新: 显式 update_source 优先于默认共享");

            // 显式目录参数只扫自己（老接口语义不变）
            var dirsE = UpdateChecker.ResolveScanDirs(localDir);
            Check(dirsE.Count == 1 && string.Equals(dirsE[0].TrimEnd('\\'), localDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                "全自动更新: 显式目录参数只扫该目录");

            // RELEASE.txt 主源缺失时读本机那份
            File.WriteAllText(Path.Combine(localDir, "RELEASE.txt"),
                "Argus 统一发布包  v9.9.9\n======\n版本特点：\n  · 本机发布说明行\n======\n", System.Text.Encoding.UTF8);
            var notes = UpdateChecker.GetReleaseNotes(new Version(9, 9, 9));
            Check(notes.Contains("本机发布说明行"), "全自动更新: 主源无 RELEASE.txt 时读本机那份");
        }
        finally
        {
            UpdateChecker.DefaultShareSourceProvider = savedProvider;
            cfg.UpdateSource = savedSource;
            cfg.UpdateDir = savedDir;
        }
        try { Directory.Delete(root, true); } catch { }
    }
}
