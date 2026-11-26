using Microsoft.Data.Sqlite;

namespace FctAggregator;

/// <summary>
/// FAIL 判责持久化（v3.63.0 判责内核）。fail_verdicts 每 (record_id, test_name) 一行覆盖更新。
/// 设计见 docs/superpowers/specs/2026-11-26-judgment-pipeline-design.md：
/// 判定随复测自我纠正——同一行会被复判重写，judged_at/judge_version 记录最近一次判定。
/// </summary>
public sealed partial class Database
{
    /// <summary>fail_verdicts 建表 DDL（幂等，Init 调用）。</summary>
    public const string VerdictsDdl = @"
        CREATE TABLE IF NOT EXISTS fail_verdicts (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            record_id INTEGER NOT NULL,
            test_name TEXT NOT NULL,
            verdict TEXT NOT NULL,
            confidence REAL NOT NULL DEFAULT 0,
            score_machine REAL NOT NULL DEFAULT 0,
            score_product REAL NOT NULL DEFAULT 0,
            evidence_json TEXT NOT NULL DEFAULT '[]',
            awaiting_retest INTEGER NOT NULL DEFAULT 0,
            judged_at TEXT NOT NULL,
            judge_version INTEGER NOT NULL DEFAULT 0,
            UNIQUE(record_id, test_name)
        );
        CREATE INDEX IF NOT EXISTS idx_fv_verdict ON fail_verdicts(verdict);
        CREATE INDEX IF NOT EXISTS idx_fv_name ON fail_verdicts(test_name);
    ";

    /// <summary>判责行（读出形状）。</summary>
    public sealed class VerdictRow
    {
        public long RecordId;
        public string TestName = "";
        public string Verdict = "";
        public double Confidence;
        public double ScoreMachine;
        public double ScoreProduct;
        public string EvidenceJson = "[]";
        public bool AwaitingRetest;
        public string JudgedAt = "";
        public int JudgeVersion;
    }

    /// <summary>写入/覆盖一条判定。</summary>
    public void UpsertVerdict(long recordId, string testName, Judgment.Verdict verdict, int judgeVersion, string judgedAt)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO fail_verdicts (record_id, test_name, verdict, confidence, score_machine, score_product,
                                       evidence_json, awaiting_retest, judged_at, judge_version)
            VALUES (@rid, @name, @verdict, @conf, @sm, @sp, @ev, @await, @at, @jv)
            ON CONFLICT(record_id, test_name) DO UPDATE SET
                verdict=@verdict, confidence=@conf, score_machine=@sm, score_product=@sp,
                evidence_json=@ev, awaiting_retest=@await, judged_at=@at, judge_version=@jv";
        cmd.Parameters.AddWithValue("@rid", recordId);
        cmd.Parameters.AddWithValue("@name", testName ?? "");
        cmd.Parameters.AddWithValue("@verdict", verdict.Kind.ToString());
        cmd.Parameters.AddWithValue("@conf", verdict.Confidence);
        cmd.Parameters.AddWithValue("@sm", verdict.ScoreMachine);
        cmd.Parameters.AddWithValue("@sp", verdict.ScoreProduct);
        cmd.Parameters.AddWithValue("@ev", Judgment.VerdictRules.SerializeEvidence(verdict.Evidence));
        cmd.Parameters.AddWithValue("@await", verdict.AwaitingRetest ? 1 : 0);
        cmd.Parameters.AddWithValue("@at", judgedAt ?? "");
        cmd.Parameters.AddWithValue("@jv", judgeVersion);
        cmd.ExecuteNonQuery();
    }

    /// <summary>批量取多条记录的全部判定（v3.65.0 呈现层：FAIL 页一次装满屏，不逐条查询）。
    /// 超 SQLite 变量上限时分块（500 一组）。key = record_id。</summary>
    public Dictionary<long, List<VerdictRow>> ListVerdictsForRecords(IEnumerable<long> recordIds)
    {
        var map = new Dictionary<long, List<VerdictRow>>();
        var ids = recordIds.Where(x => x > 0).Distinct().ToList();
        if (ids.Count == 0) return map;
        using var conn = Open();
        foreach (var chunk in ids.Chunk(500))
        {
            using var cmd = conn.CreateCommand();
            var names = new List<string>();
            for (int i = 0; i < chunk.Length; i++)
            {
                var p = "@r" + i;
                cmd.Parameters.AddWithValue(p, chunk[i]);
                names.Add(p);
            }
            cmd.CommandText = $@"
                SELECT record_id, test_name, verdict, confidence, score_machine, score_product,
                       evidence_json, awaiting_retest, judged_at, judge_version
                  FROM fail_verdicts WHERE record_id IN ({string.Join(",", names)})
                  ORDER BY record_id, test_name COLLATE NOCASE";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                var row = ReadVerdictRow(rd);
                if (!map.TryGetValue(row.RecordId, out var list)) map[row.RecordId] = list = new List<VerdictRow>();
                list.Add(row);
            }
        }
        return map;
    }

    /// <summary>按测项名汇总判定计数（v3.66.0 待办自动化）：给待办卡一个方向签——
    /// 「这一项的 FAIL 大多判成谁」。name（忽略大小写）→ 四个方向的票数。
    ///  JOIN 口径：fail_verdicts ↔ fail_items 按 (record_id, test_name) 对齐，时间窗用
    ///  与 FAIL 页同款的 ord 锚点（fail_items.ts → batch_timestamp）。sinceOrd 为空 = 不限。
    ///  没判过的测项不出现在结果里（调用方按 0 票处理）。名字分块 200 一组防变量上限。</summary>
    public Dictionary<string, (int Machine, int Product, int Aborted, int Uncertain)> VerdictSummaryByTestName(
        IEnumerable<string> testNames, string sinceOrd = "", string stationId = "")
    {
        var map = new Dictionary<string, (int, int, int, int)>(StringComparer.OrdinalIgnoreCase);
        var names = testNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) return map;
        using var conn = Open();
        foreach (var chunk in names.Chunk(200))
        {
            using var cmd = conn.CreateCommand();
            var ps = new List<string>();
            for (int i = 0; i < chunk.Length; i++)
            {
                var p = "@n" + i;
                // 大小写合并不靠 COLLATE（IN 上的 COLLATE 语义不可靠）：参数统一上折，列侧 UPPER 对齐。
                // 中文/全角不受影响——UPPER 只动 ASCII 大小写，而这些名字的可大小写部分就是 ASCII。
                cmd.Parameters.AddWithValue(p, chunk[i].ToUpperInvariant());
                ps.Add(p);
            }
            var sql = $@"
                SELECT v.test_name, v.verdict, COUNT(*)
                  FROM fail_verdicts v
                  JOIN fail_items fi ON fi.record_id = v.record_id
                                    AND fi.test_name = v.test_name COLLATE NOCASE
                  JOIN test_records r ON r.id = v.record_id
                 WHERE UPPER(v.test_name) IN ({string.Join(",", ps)})";
            if (!string.IsNullOrWhiteSpace(stationId))
            {
                sql += " AND r.station_id = @sid";
                cmd.Parameters.AddWithValue("@sid", stationId);
            }
            if (!string.IsNullOrWhiteSpace(sinceOrd))
            {
                sql += @" AND replace(COALESCE(NULLIF(fi.ts,''), NULLIF(r.batch_timestamp,''), r.test_date, ''), 'T', ' ') >= @since";
                cmd.Parameters.AddWithValue("@since", sinceOrd.Replace('T', ' '));
            }
            sql += " GROUP BY v.test_name COLLATE NOCASE, v.verdict";
            cmd.CommandText = sql;
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                var name = rd.IsDBNull(0) ? "" : rd.GetString(0);
                var verdict = rd.IsDBNull(1) ? "" : rd.GetString(1);
                var cnt = rd.GetInt32(2);
                map.TryGetValue(name, out var cur);
                switch (verdict)
                {
                    case "Machine": cur.Item1 += cnt; break;
                    case "Product": cur.Item2 += cnt; break;
                    case "Aborted": cur.Item3 += cnt; break;
                    default: cur.Item4 += cnt; break;
                }
                map[name] = cur;
            }
        }
        return map;
    }

    /// <summary>取一条记录的全部判定（按 test_name 排序，供 FAIL 页/报告/卡片展示）。</summary>
    public List<VerdictRow> ListVerdictsForRecord(long recordId)
    {
        var list = new List<VerdictRow>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT record_id, test_name, verdict, confidence, score_machine, score_product,
                   evidence_json, awaiting_retest, judged_at, judge_version
              FROM fail_verdicts WHERE record_id=@rid ORDER BY test_name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@rid", recordId);
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) list.Add(ReadVerdictRow(rd));
        return list;
    }

    /// <summary>复判候选：同一 SN 的 FAIL 记录中，判定为「非产品」或「等待复测」的未决项。
    /// 按 record_id 去重到记录级返回（调用方按记录重判其全部失败项）。</summary>
    public List<long> ListOpenVerdictRecordIds(string sn)
    {
        var list = new List<long>();
        sn = (sn ?? "").Trim();
        if (sn.Length == 0) return list;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT v.record_id
              FROM fail_verdicts v
              JOIN test_records r ON r.id = v.record_id
             WHERE TRIM(COALESCE(r.sn,'')) = @sn COLLATE NOCASE
               AND (v.verdict <> 'Product' OR v.awaiting_retest = 1)";
        cmd.Parameters.AddWithValue("@sn", sn);
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) list.Add(rd.GetInt64(0));
        return list;
    }

    /// <summary>回填候选：判过但规则版本落后的记录（judge_version < @jv），按时间升序。</summary>
    public List<long> ListStaleVerdictRecordIds(int judgeVersion, int limit = 5000)
    {
        var list = new List<long>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT record_id FROM fail_verdicts
             WHERE judge_version < @jv ORDER BY record_id LIMIT @lim";
        cmd.Parameters.AddWithValue("@jv", judgeVersion);
        cmd.Parameters.AddWithValue("@lim", Math.Max(1, limit));
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) list.Add(rd.GetInt64(0));
        return list;
    }

    /// <summary>从未判过的 FAIL 记录（回填首次覆盖用）：有 fail_items 明细的按明细判，
    /// 无明细的老记录退回 fail_reason 单条判。返回 record_id 列表，按时间升序。</summary>
    public List<long> ListUnjudgedFailRecordIds(int limit = 5000)
    {
        var list = new List<long>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT r.id FROM test_records r
             WHERE r.result='FAIL'
               AND NOT EXISTS (SELECT 1 FROM fail_verdicts v WHERE v.record_id = r.id)
             ORDER BY r.id LIMIT @lim";
        cmd.Parameters.AddWithValue("@lim", Math.Max(1, limit));
        using var rd = cmd.ExecuteReader();
        while (rd.Read()) list.Add(rd.GetInt64(0));
        return list;
    }

    /// <summary>同测项 ±minutes 窗口内 FAIL 的板数（按 record 去重，含本板）。E4 治具窗口证据喂数。
    /// 时间锚点 ord 与 UnitRetest 同口径：fail_items.ts → batch_timestamp → test_date。</summary>
    public int CountItemFailsInWindow(string testName, string anchorOrd, int minutes)
    {
        testName = (testName ?? "").Trim();
        if (testName.Length == 0 || string.IsNullOrWhiteSpace(anchorOrd)) return 0;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // ord 是 "yyyy-MM-dd HH:mm:ss" 形态（空格归一后），窗口用 datetime 函数比——
        // 字符串比较在跨分钟时也对，但加减分钟必须走 datetime()，统一用它
        cmd.CommandText = @"
            SELECT COUNT(DISTINCT fi.record_id)
              FROM fail_items fi
              JOIN test_records r ON r.id = fi.record_id
             WHERE fi.test_name = @name COLLATE NOCASE
               AND r.result = 'FAIL'
               AND abs(julianday(replace(COALESCE(NULLIF(fi.ts,''), NULLIF(r.batch_timestamp,''), r.test_date, ''), 'T', ' ')) - julianday(@ord)) * 1440.0 <= @min";
        cmd.Parameters.AddWithValue("@name", testName);
        cmd.Parameters.AddWithValue("@ord", anchorOrd.Replace('T', ' '));
        cmd.Parameters.AddWithValue("@min", Math.Max(1, minutes));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>fixture 画像：本机台同 fixture 下 (该项 FAIL 数, 全部 FAIL 项数)，均不含当前记录。
    /// fixture_id 空返回 (-1,-1)——E6 不投票。fail_items.fixture_id 优先，退回 test_records.fixture_id。</summary>
    public (int SameItem, int Total) FixtureFailProfile(string fixtureId, string testName, long excludeRecordId)
    {
        fixtureId = (fixtureId ?? "").Trim();
        if (fixtureId.Length == 0) return (-1, -1);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                SUM(CASE WHEN fi.test_name = @name COLLATE NOCASE THEN 1 ELSE 0 END),
                COUNT(*)
              FROM fail_items fi
              JOIN test_records r ON r.id = fi.record_id
             WHERE COALESCE(NULLIF(fi.fixture_id,''), NULLIF(r.fixture_id,''), '') = @fx COLLATE NOCASE
               AND fi.record_id <> @rid";
        cmd.Parameters.AddWithValue("@fx", fixtureId);
        cmd.Parameters.AddWithValue("@name", (testName ?? "").Trim());
        cmd.Parameters.AddWithValue("@rid", excludeRecordId);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read() || rd.IsDBNull(1)) return (0, 0);
        return (rd.IsDBNull(0) ? 0 : Convert.ToInt32(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)));
    }

    /// <summary>该项在被判时刻之后的最近一次取值与出限状态（PASS 测量值与 FAIL 失败值同池）。
    /// 无后续取值返回 null——E2/P3 不投票。</summary>
    public (double? Value, bool OutOfLimits, string Ts)? FindLaterItemValue(
        string sn, string testName, string currentOrd)
    {
        sn = (sn ?? "").Trim();
        testName = (testName ?? "").Trim();
        if (sn.Length == 0 || testName.Length == 0) return null;
        var ord = (currentOrd ?? "").Replace('T', ' ').Trim();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT value, lolim, hilim, ord FROM (
                SELECT m.value AS value, m.lolim AS lolim, m.hilim AS hilim,
                       replace(COALESCE(NULLIF(m.ts,''), NULLIF(r.batch_timestamp,''), r.test_date, ''), 'T', ' ') AS ord
                  FROM test_measurements m
                  JOIN test_records r ON r.id = m.record_id
                 WHERE TRIM(COALESCE(r.sn,'')) = @sn COLLATE NOCASE
                   AND m.test_name = @name COLLATE NOCASE
                UNION ALL
                SELECT fi.value, fi.lolim, fi.hilim,
                       replace(COALESCE(NULLIF(fi.ts,''), NULLIF(r.batch_timestamp,''), r.test_date, ''), 'T', ' ')
                  FROM fail_items fi
                  JOIN test_records r ON r.id = fi.record_id
                 WHERE TRIM(COALESCE(r.sn,'')) = @sn COLLATE NOCASE
                   AND fi.test_name = @name COLLATE NOCASE
            )
             WHERE ord > @ord
             ORDER BY ord
             LIMIT 1";
        cmd.Parameters.AddWithValue("@sn", sn);
        cmd.Parameters.AddWithValue("@name", testName);
        cmd.Parameters.AddWithValue("@ord", ord);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return null;
        double? value = rd.IsDBNull(0) ? null : rd.GetDouble(0);
        double? lo = rd.IsDBNull(1) ? null : rd.GetDouble(1);
        double? hi = rd.IsDBNull(2) ? null : rd.GetDouble(2);
        var ts = rd.IsDBNull(3) ? "" : rd.GetString(3);
        bool outOf = Judgment.EvidenceCollect.IsOut(value, lo, hi);
        return (value, outOf, ts);
    }

    /// <summary>取记录的全部失败明细（判责喂数）。无 fail_items 的老记录返回空——调用方退回 fail_reason 伪项。</summary>
    public List<(string TestName, double? Value, string ValueText, double? Lo, double? Hi, string Unit, string Ts)>
        ListFailItemsForJudging(long recordId)
    {
        var list = new List<(string, double?, string, double?, double?, string, string)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT test_name, value, COALESCE(value_text,''), lolim, hilim, COALESCE(unit,''), COALESCE(ts,'')
              FROM fail_items WHERE record_id=@rid ORDER BY test_name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@rid", recordId);
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            list.Add((
                rd.IsDBNull(0) ? "" : rd.GetString(0),
                rd.IsDBNull(1) ? null : rd.GetDouble(1),
                rd.GetString(2),
                rd.IsDBNull(3) ? null : rd.GetDouble(3),
                rd.IsDBNull(4) ? null : rd.GetDouble(4),
                rd.GetString(5),
                rd.GetString(6)));
        }
        return list;
    }

    /// <summary>判责用的记录行投影。</summary>
    public sealed record JudgeRecordInfo(long Id, string Sn, string Model, string Result, string FailReason,
        string Tester, string FixtureId, string BatchTimestamp, string TestDate, string XmlPath);

    /// <summary>按 record_id 取记录投影（复判/回填用）。不存在返回 null。</summary>
    public JudgeRecordInfo? GetJudgeRecordInfo(long recordId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, COALESCE(sn,''), COALESCE(model,''), COALESCE(result,''), COALESCE(fail_reason,''),
                   COALESCE(tester,''), COALESCE(fixture_id,''), COALESCE(batch_timestamp,''), COALESCE(test_date,''), COALESCE(xml_path,'')
              FROM test_records WHERE id=@rid";
        cmd.Parameters.AddWithValue("@rid", recordId);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return null;
        return new JudgeRecordInfo(rd.GetInt64(0), rd.GetString(1), rd.GetString(2), rd.GetString(3),
            rd.GetString(4), rd.GetString(5), rd.GetString(6), rd.GetString(7), rd.GetString(8), rd.GetString(9));
    }

    private static VerdictRow ReadVerdictRow(SqliteDataReader rd) => new()
    {
        RecordId = rd.GetInt64(0),
        TestName = rd.IsDBNull(1) ? "" : rd.GetString(1),
        Verdict = rd.IsDBNull(2) ? "" : rd.GetString(2),
        Confidence = rd.GetDouble(3),
        ScoreMachine = rd.GetDouble(4),
        ScoreProduct = rd.GetDouble(5),
        EvidenceJson = rd.IsDBNull(6) ? "[]" : rd.GetString(6),
        AwaitingRetest = rd.GetInt32(7) != 0,
        JudgedAt = rd.IsDBNull(8) ? "" : rd.GetString(8),
        JudgeVersion = rd.GetInt32(9),
    };
}
