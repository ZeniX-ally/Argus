# 判责内核 + 智能层接线 — 设计文档

日期：2026-11-26　子项目：A（智能化/自动化重构 四分解之首）　目标版本：v3.63.0

## 背景与目标

FCT 的 FAIL 绝大多数是机台误测而非产品问题（用户确认，良率考核 99% vs 现状约 97%）。
本设计让软件对每条 FAIL 自动判定「疑似机台 / 疑似产品 / 不确定 / 中止」，附置信度与证据链，
入库持久化，并随复测结果自我纠正。判断全部走纯函数，证据链可直接展示给工程师。

已确认的边界（用户逐项选择）：

- 智能化主攻 = 误判识别与智能归因（不接 LLM）
- 自动化边界 = 自动判责写进 FAIL（本轮）；自动登记/关闭待办（子项目 C）；全自动更新（子项目 D）
- 「重构」= 架构重构：Intelligence 层接线重组。Database 已是按域分片 partial class，
  本轮沿此惯例新增 Database.Verdicts.cs，不违反「禁止拆分巨文件」规章。

## 结构

```
Intelligence/Judgment/
  JudgmentTypes.cs   VerdictKind（Machine/Product/Uncertain/Aborted）、Evidence、Verdict 结构
  Evidence.cs        证据收集器群——每条证据一个纯函数 + 一个数据供给面
  VerdictRules.cs    证据加权合成判定——纯函数，唯一裁决点；权重集中一张表，config 可覆盖
  JudgePipeline.cs   编排：后台队列取数 → 跑证据 → 合成 → 落库 → 复判调度
  JudgeCli.cs        judge backfill（历史重判，judge_version 驱动）
Db/Database.Verdicts.cs  fail_verdicts 幂等建表 + 读写（按域分片惯例）
```

铁律：所有判断逻辑是纯函数（输入数据、输出判定），数据库只负责喂数和落库。
同 DeviationScorer / UnitRetest 的项目传统，使断言体系能罩住整个智能层。

## 证据链（每条独立纯函数，缺数据一律不投票）

| # | 证据 | 指向 | 数据源 |
|---|---|---|---|
| E1 | 同一 SN 后来复测 PASS | 强机台 | ListUnitRuns + UnitRetest.Locate |
| E2 | 同一 SN 该项数值后回限内（间歇） | 机台 | FindPriorItem + UnitRetest.Judge |
| E3 | 出限幅度微小（噪声带内） | 机台 | fail_items value/lolim/hilim |
| E4 | 同测项短时间多片连挂 | 机台（治具窗口） | CountFailDetailsByName + 时间窗 |
| E5 | 值落在该测项 PASS 学习分布内 | 机台 | normal_models |
| E6 | 同 fixture 该项反复 FAIL 且其它正常 | 治具 | fixture_id 统计（缺值不投票） |
| E7 | UUT Status Err / 中止类 | 中止短路 | result/panel_status |
| P1 | 同一 SN 复测仍 FAIL 同项 | 强产品 | 同 E1 源 |
| P2 | 出限幅度大 | 产品 | 同 E3 源 |
| P3 | 数值跨次持续恶化 | 产品 | FindPriorItem 多次回看 |
| P4 | 全新 SN 首测即 FAIL 且偏差大 | 产品 | ListUnitRuns 计数 |

## 判定合成

- 每条证据产出 (direction, weight, 说明文字)；说明文字即证据链原文，例如「该板 14:32 复测 PASS」
- 交互规则（实现期补入）：E1 复测 PASS 证实原始测量不可信时，剔除测量值产品证据 P2/P4——
  幅度类证据只测得出限多少、测不出是谁的错；缺这条规则，大偏差治具误测会永远停在不确定
- 机台分/产品分各自累加，差值过门槛出判定；E7 短路判 Aborted；无证据 = Uncertain
- 置信度 = 证据总强度归一化 0~1；低置信在呈现层（子项目 B）灰显
- 权重集中 `VerdictRules.Weights` 静态表，config `judge_weights` JSON 键可覆盖

## 持久化与复判

`fail_verdicts`：record_id, test_name, verdict, confidence, score_machine, score_product,
evidence_json, judged_at, judge_version；UNIQUE(record_id, test_name) 覆盖更新。

复判：判定是时间的函数。同 SN 每入库一条新记录，该 SN 的未决 FAIL 重判
（verdict != Product 或证据含「等待复测」标记者），E1/P1 随之翻转。
`judge_version` 规则版本常量：调权重 +1，backfill 全量重判。

## 接线

- `Engine.AfterIngest`：`JudgePipeline.Enqueue(rec, recordId)` 与 DeviationScorer/NormalLearners 并列，
  后台队列消化，采集主链零阻塞；复判触发同处
- 接入判责链：DeviationScorer 口径（E5）、UnitRetest（E1/E2）、CountFailDetailsByName（E4）——已有能力的首次串联
- 不动：FailAttributor/FixtureComparator/DriftAnalyzer/CpkAnalyzer/TdmsFeatureAnalyzer/
  MeasurementTrendBuilder/AnalysisEngine——聚合分析引擎，与单条判责无关，本轮不删不接
- 配置：`judge_enabled`（默认开）、`judge_weights`（默认空=内置表）；Config 四处同步 + example 同步

## 测试

- 每条证据纯函数独立断言（含缺数据不投票分支）
- 合成器：权重边界、E7 短路、零证据=Uncertain、置信度归一
- 端到端：临时库造 SN 复测链，断言 E1 翻转
- backfill：judge_version 变化触发重判
- 预计 +60~80 断言（1385 → ~1450+）

## 明确不做

不接 LLM；不做跨机台数据同步；不改飞书卡内容（子项目 B）；不删 Intelligence 任何引擎；
不动 Database.cs/MainForm.cs 的既有结构（只按域新增分片文件）。
