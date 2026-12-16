using Google.Cloud.Firestore;

namespace ValueEngine;

[FirestoreData]
public class StockDoc
{
    [FirestoreProperty("ticker")] public string Ticker { get; set; } = "";
    [FirestoreProperty("name")] public string Name { get; set; } = "";
    [FirestoreProperty("industry")] public string Industry { get; set; } = "";
    [FirestoreProperty("model_type")] public string ModelType { get; set; } = "AUTO"; // PEG_ERP, ROE_PBR, ETF_MACRO, ETF_DIVIDEND, ETF_BOND
    [FirestoreProperty("model_override")] public string? ModelOverride { get; set; }
    [FirestoreProperty("custom_g")] public double? CustomG { get; set; }

    [FirestoreProperty("current_price")] public double CurrentPrice { get; set; }
    [FirestoreProperty("sweet_price")] public double SweetPrice { get; set; }
    [FirestoreProperty("fair_price")] public double FairPrice { get; set; }
    [FirestoreProperty("expensive_price")] public double ExpensivePrice { get; set; }
    [FirestoreProperty("price_zone")] public string PriceZone { get; set; } = "合理價";

    [FirestoreProperty("rev_yoy_3m")] public double? RevYoy3m { get; set; }
    [FirestoreProperty("op_income_ratio")] public double? OpIncomeRatio { get; set; }
    [FirestoreProperty("fcf_ttm")] public double? FcfTtm { get; set; }
    [FirestoreProperty("health_light")] public string HealthLight { get; set; } = "GREEN"; // GREEN, YELLOW, RED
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
