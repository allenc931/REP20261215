using Google.Cloud.Firestore;

namespace ValueEngine;

[FirestoreData]
public class StockDoc
{
    [FirestoreProperty("ticker")] public string Ticker { get; set; } = "";
    [FirestoreProperty("name")] public string Name { get; set; } = "";
    [FirestoreProperty("industry")] public string Industry { get; set; } = "";
    [FirestoreProperty("model_type")] public string ModelType { get; set; } = "AUTO";
    [FirestoreProperty("model_override")] public string? ModelOverride { get; set; }
    [FirestoreProperty("custom_g")] public double? CustomG { get; set; }

    [FirestoreProperty("current_price")] public double CurrentPrice { get; set; }

    // 主區間（預設錨定方案 C 歷史百分位，供 KPI 統計與排序用）
    [FirestoreProperty("sweet_price")] public double SweetPrice { get; set; }
    [FirestoreProperty("fair_price")] public double FairPrice { get; set; }
    [FirestoreProperty("expensive_price")] public double ExpensivePrice { get; set; }
    [FirestoreProperty("exit_price")] public double ExitPrice { get; set; }
    [FirestoreProperty("price_zone")] public string PriceZone { get; set; } = "合理價";

    // 方案 A：3年均EPS + 保守PE上限（金控為3年均ROE/PBR）
    [FirestoreProperty("plan_a_sweet")] public double PlanASweet { get; set; }
    [FirestoreProperty("plan_a_fair")] public double PlanAFair { get; set; }
    [FirestoreProperty("plan_a_reduce")] public double PlanAReduce { get; set; }
    [FirestoreProperty("plan_a_exit")] public double PlanAExit { get; set; }

    // 方案 B：3年平均現金股利殖利率法
    [FirestoreProperty("plan_b_sweet")] public double PlanBSweet { get; set; }
    [FirestoreProperty("plan_b_fair")] public double PlanBFair { get; set; }
    [FirestoreProperty("plan_b_reduce")] public double PlanBReduce { get; set; }
    [FirestoreProperty("plan_b_exit")] public double PlanBExit { get; set; }

    // 方案 C：近3年歷史股價百分位法 (P20 / P50 / P80 / P90)
    [FirestoreProperty("plan_c_sweet")] public double PlanCSweet { get; set; }
    [FirestoreProperty("plan_c_fair")] public double PlanCFair { get; set; }
    [FirestoreProperty("plan_c_reduce")] public double PlanCReduce { get; set; }
    [FirestoreProperty("plan_c_exit")] public double PlanCExit { get; set; }

    // 操作建議（買／持／賣）
    [FirestoreProperty("action_signal")] public string ActionSignal { get; set; } = "合理持有";

    [FirestoreProperty("rev_yoy_3m")] public double? RevYoy3m { get; set; }
    [FirestoreProperty("op_income_ratio")] public double? OpIncomeRatio { get; set; }
    [FirestoreProperty("fcf_ttm")] public double? FcfTtm { get; set; }
    [FirestoreProperty("health_light")] public string HealthLight { get; set; } = "GREEN";
    [FirestoreProperty("health_note")] public string HealthNote { get; set; } = "";

    [FirestoreProperty("last_ex_div_date")] public string? LastExDivDate { get; set; }
    [FirestoreProperty("updated_at")] public Timestamp UpdatedAt { get; set; }
}

[FirestoreData]
public class SystemConfigDoc
{
    [FirestoreProperty("last_us10y_yield")] public double LastUs10yYield { get; set; }
    [FirestoreProperty("fed_rate")] public double FedRate { get; set; }
    [FirestoreProperty("expensive_multiplier")] public double ExpensiveMultiplier { get; set; } = 1.20;
    [FirestoreProperty("sweet_multiplier")] public double SweetMultiplier { get; set; } = 0.80;
    [FirestoreProperty("last_monthly_run")] public string LastMonthlyRun { get; set; } = "";
    [FirestoreProperty("updated_at")] public Timestamp UpdatedAt { get; set; }
}

[FirestoreData]
public class MacroReportDoc
{
    [FirestoreProperty("month_key")] public string MonthKey { get; set; } = "";
    [FirestoreProperty("us10y_yield")] public double Us10yYield { get; set; }
    [FirestoreProperty("fed_rate")] public double FedRate { get; set; }
    [FirestoreProperty("summary_markdown")] public string SummaryMarkdown { get; set; } = "";
    [FirestoreProperty("updated_at")] public Timestamp UpdatedAt { get; set; }
}
