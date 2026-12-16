using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using ValueEngine;

var firebaseJson = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON")
    ?? throw new InvalidOperationException("缺少環境變數 FIREBASE_SERVICE_ACCOUNT_JSON");
var finMindToken = Environment.GetEnvironmentVariable("FINMIND_TOKEN");
var geminiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
bool forceMonthly = args.Contains("--force-monthly");

// 1. 解析 project_id 並初始化 Firestore（使用明確 GoogleCredential 消除過時警告）
string projectId;
using (var doc = JsonDocument.Parse(firebaseJson))
    projectId = doc.RootElement.GetProperty("project_id").GetString()!;

var db = await new FirestoreDbBuilder
{
    ProjectId = projectId,
    GoogleCredential = GoogleCredential.FromJson(firebaseJson)
}.BuildAsync();

var market = new MarketDataService(finMindToken);
var taipeiNow = DateTime.UtcNow.AddHours(8);
var todayStr = taipeiNow.ToString("yyyy-MM-dd");
var monthKey = taipeiNow.ToString("yyyy-MM");

// 2. 讀取系統設定與最新無風險利率
var configRef = db.Collection("system_config").Document("global");
var configSnap = await configRef.GetSnapshotAsync();
var config = configSnap.Exists ? configSnap.ConvertTo<SystemConfigDoc>() : new SystemConfigDoc();

double us10y = await market.GetFredLatestAsync("DGS10", config.LastUs10yYield > 0 ? config.LastUs10yYield : 4.83);
double fedRate = await market.GetFredLatestAsync("FEDFUNDS", config.FedRate > 0 ? config.FedRate : 4.12);

bool isRateShock = config.LastUs10yYield > 0 && Math.Abs(us10y - config.LastUs10yYield) >= 0.25;
bool runMonthlyValuation = forceMonthly || taipeiNow.Day == 1 || config.LastMonthlyRun != monthKey || isRateShock;

Console.WriteLine($"[{todayStr}] 10Y美債: {us10y:F2}%, Fed利率: {fedRate:F2}%, 執行完整估值重算: {runMonthlyValuation}");

// 3. 若資料庫尚無標的，自動寫入預設 20 檔清單
var stocksCol = db.Collection("stocks");
var existingSnap = await stocksCol.GetSnapshotAsync();
if (existingSnap.Count == 0)
{
    Console.WriteLine("初始化預設 20 檔監控清單...");
    var defaults = new (string Ticker, string? Override)[]
    {
        ("00933B", null), ("00687B", null), ("0050", null), ("0056", null),
        ("2330", null), ("2303", "ROE_PBR"), ("2308", null), ("2881", null),
        ("2882", null), ("2891", null), ("2884", null), ("2890", null),
        ("2317", null), ("4938", "ROE_PBR"), ("2382", null), ("2376", null),
        ("2347", null), ("2301", null), ("3231", null), ("2356", null)
    };
    foreach (var (t, ov) in defaults)
        await stocksCol.Document(t).SetAsync(new StockDoc { Ticker = t, ModelOverride = ov, UpdatedAt = Timestamp.GetCurrentTimestamp() });
    existingSnap = await stocksCol.GetSnapshotAsync();
}

// 4. 取得全市場股票基本資料（供自動分類用，取最新 date 一列）
var infoRows = await market.GetFinMindAsync("TaiwanStockInfo", null, "2020-01-01");
var stockInfoMap = infoRows
    .GroupBy(r => r.GetProperty("stock_id").GetString()!)
    .ToDictionary(
        g => g.Key,
        g => g.OrderByDescending(r => r.GetProperty("date").GetString()).First());

var updatedStocks = new List<StockDoc>();
string start30d = taipeiNow.AddDays(-30).ToString("yyyy-MM-dd");
string start18m = taipeiNow.AddMonths(-18).ToString("yyyy-MM-dd");
string start24m = taipeiNow.AddMonths(-24).ToString("yyyy-MM-dd");
string start42m = taipeiNow.AddMonths(-42).ToString("yyyy-MM-dd");

// 輔助函式：將台股現金流量表（年度累計 YTD）精確還原為近四季 TTM
static double? CalcCashFlowTtm(List<JsonElement> cfRows, string typeName)
{
    var rows = cfRows
        .Where(x => x.GetProperty("type").GetString() == typeName)
        .Select(x => (Date: DateTime.Parse(x.GetProperty("date").GetString()!), Val: x.GetProperty("value").GetDouble()))
        .OrderByDescending(x => x.Date)
        .ToList();

    if (rows.Count == 0) return null;
    var latest = rows[0];
    if (latest.Date.Month == 12) return latest.Val; // Q4 已為全年累計

    var prevQ4 = rows.FirstOrDefault(r => r.Date.Year == latest.Date.Year - 1 && r.Date.Month == 12);
    var prevSameQ = rows.FirstOrDefault(r => r.Date.Year == latest.Date.Year - 1 && r.Date.Month == latest.Date.Month);

    if (prevQ4.Date == default || prevSameQ.Date == default) return null;
    return latest.Val + prevQ4.Val - prevSameQ.Val;
}

foreach (var snap in existingSnap.Documents)
{
    var s = snap.ConvertTo<StockDoc>();
    if (string.IsNullOrEmpty(s.Ticker)) s.Ticker = snap.Id;

    // 補齊名稱、產業與自動分類模型
    if (stockInfoMap.TryGetValue(s.Ticker, out var info))
    {
        s.Name = info.GetProperty("stock_name").GetString() ?? s.Name;
        s.Industry = info.GetProperty("industry_category").GetString() ?? s.Industry;
    }
    s.ModelType = ValuationEngine.ClassifyModel(s.Ticker, s.Name, s.Industry, s.ModelOverride);

    // 抓收盤價（ETF_MACRO 抓 18 個月以計算 240MA 年線，其餘抓 30 天）
    string priceStart = (s.ModelType == "ETF_MACRO" && (runMonthlyValuation || s.FairPrice <= 0)) ? start18m : start30d;
    var prices = await market.GetFinMindAsync("TaiwanStockPrice", s.Ticker, priceStart);
    var validPrices = prices
        .Where(p => p.GetProperty("close").GetDouble() > 0)
        .OrderByDescending(p => p.GetProperty("date").GetString())
        .ToList();

    if (validPrices.Count > 0)
        s.CurrentPrice = validPrices[0].GetProperty("close").GetDouble();

    double ma240 = validPrices.Count >= 120
        ? validPrices.Take(240).Average(p => p.GetProperty("close").GetDouble())
        : 0;

    // 除權息自動校正（防止假甜美價）
    var exDivs = await market.GetFinMindAsync("TaiwanStockDividendResult", s.Ticker, start30d);
    var latestEx = exDivs.OrderByDescending(d => d.GetProperty("date").GetString()).FirstOrDefault();
    if (latestEx.ValueKind != JsonValueKind.Undefined)
    {
        var exDate = latestEx.GetProperty("date").GetString();
        if (exDate != s.LastExDivDate && !runMonthlyValuation && s.FairPrice > 0)
        {
            double diff = latestEx.GetProperty("stock_and_cache_dividend").GetDouble();
            s.SweetPrice = Math.Round(Math.Max(0, s.SweetPrice - diff), 2);
            s.FairPrice = Math.Round(Math.Max(0, s.FairPrice - diff), 2);
            s.ExpensivePrice = Math.Round(Math.Max(0, s.ExpensivePrice - diff), 2);
            s.LastExDivDate = exDate;
        }
    }

    // 每月 1 日、新加入標的（FairPrice == 0）或利率急變時，執行完整財報重算
    if (runMonthlyValuation || s.FairPrice <= 0)
    {
        double epsTtm = 0, bvps = 0, avgRoe3y = 0, medianPer3y = 0, divTtm = 0;
        double? ocfTtm = null;

        if (!s.ModelType.StartsWith("ETF"))
        {
            // A. 近 3 個月營收 YoY
            var revs = await market.GetFinMindAsync("TaiwanStockMonthRevenue", s.Ticker, start18m);
            var revSorted = revs.OrderByDescending(r => r.GetProperty("date").GetString()).ToList();
            if (revSorted.Count >= 15)
            {
                double recent3 = revSorted.Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
                double prevYear3 = revSorted.Skip(12).Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
                if (prevYear3 > 0) s.RevYoy3m = Math.Round((recent3 - prevYear3) / prevYear3 * 100.0, 2);
            }

            // B. 損益表（抓 42 個月：算近四季 EPS/本業佔比，以及近 3 年平均年化 EPS）
            var fs = await market.GetFinMindAsync("TaiwanStockFinancialStatements", s.Ticker, start42m);
            double SumLastN(string typeName, int n) => fs
                .Where(x => x.GetProperty("type").GetString() == typeName)
                .OrderByDescending(x => x.GetProperty("date").GetString())
                .Take(n).Sum(x => x.GetProperty("value").GetDouble());

            var epsList = fs
                .Where(x => x.GetProperty("type").GetString() == "EPS")
                .OrderByDescending(x => x.GetProperty("date").GetString())
                .Take(12).ToList();

            epsTtm = epsList.Take(4).Sum(x => x.GetProperty("value").GetDouble());
            double eps3yAnnual = epsList.Count >= 4
                ? epsList.Sum(x => x.GetProperty("value").GetDouble()) / (epsList.Count / 4.0)
                : 0;

            double opInc = SumLastN("OperatingIncome", 4);
            double preTax = SumLastN("PreTaxIncome", 4);
            s.OpIncomeRatio = preTax > 0 ? Math.Round(opInc / preTax * 100.0, 1) : null;

            // C. 現金流量表（精確還原 TTM，排除 YTD 重複加總）
            var cf = await market.GetFinMindAsync("TaiwanStockCashFlowsStatement", s.Ticker, start24m);
            ocfTtm = CalcCashFlowTtm(cf, "CashFlowsFromOperatingActivities");
            var capexTtm = CalcCashFlowTtm(cf, "PropertyAndPlantAndEquipment");
            s.FcfTtm = (ocfTtm.HasValue && capexTtm.HasValue) ? ocfTtm.Value - Math.Abs(capexTtm.Value) : ocfTtm;

            // D. 近 3 年 PER 中位數與最新 PBR -> BVPS -> 3 年平均 ROE
            var perRows = await market.GetFinMindAsync("TaiwanStockPER", s.Ticker, start42m);
            var latestPer = perRows.OrderByDescending(x => x.GetProperty("date").GetString()).FirstOrDefault();
            double pbr = latestPer.ValueKind != JsonValueKind.Undefined ? latestPer.GetProperty("PBR").GetDouble() : 0;
            bvps = pbr > 0 ? s.CurrentPrice / pbr : 0;
            avgRoe3y = (bvps > 0 && eps3yAnnual > 0) ? (eps3yAnnual / bvps) * 100.0 : 0;

            var validPers = perRows
                .Select(x => x.GetProperty("PER").GetDouble())
                .Where(v => v > 0 && v < 60)
                .OrderBy(v => v)
                .ToList();
            if (validPers.Count > 0)
                medianPer3y = validPers[validPers.Count / 2];
        }
        else
        {
            // ETF：抓近一年完整現金股利（盈餘配息 + 公積配息，嚴格大於一年前）
            var divs = await market.GetFinMindAsync("TaiwanStockDividend", s.Ticker, start18m);
            string cutoff1y = taipeiNow.AddYears(-1).ToString("yyyy-MM-dd");
            divTtm = divs
                .Where(d => string.Compare(d.GetProperty("date").GetString(), cutoff1y) > 0)
                .Sum(d =>
                    (d.TryGetProperty("CashEarningsDistribution", out var c1) ? c1.GetDouble() : 0) +
                    (d.TryGetProperty("CashStatutorySurplus", out var c2) ? c2.GetDouble() : 0));
        }

        var (sweet, fair, exp) = ValuationEngine.CalculatePrices(
            s.ModelType, s.Name, us10y, config.SweetMultiplier, config.ExpensiveMultiplier,
            epsTtm, bvps, avgRoe3y, s.RevYoy3m, s.CustomG, divTtm, medianPer3y, ma240);

        s.SweetPrice = sweet;
        s.FairPrice = fair;
        s.ExpensivePrice = exp;

        var (light, note) = ValuationEngine.EvaluateHealth(
            s.Industry, s.ModelType, epsTtm, s.FairPrice, s.RevYoy3m, s.OpIncomeRatio, ocfTtm, s.FcfTtm);
        s.HealthLight = light;
        s.HealthNote = note;
    }

    s.PriceZone = ValuationEngine.GetPriceZone(s.CurrentPrice, s.SweetPrice, s.FairPrice, s.ExpensivePrice);
    s.UpdatedAt = Timestamp.GetCurrentTimestamp();
    await stocksCol.Document(s.Ticker).SetAsync(s);
    updatedStocks.Add(s);
    Console.WriteLine($"已更新 {s.Ticker} {s.Name} [{s.ModelType}] 現價:{s.CurrentPrice} 甜/合/昂:{s.SweetPrice}/{s.FairPrice}/{s.ExpensivePrice} ({s.HealthLight})");
}

// 5. 每月 1 日或首次執行：呼叫 Gemini 產出首頁月度總經報告
if (runMonthlyValuation && !string.IsNullOrEmpty(geminiKey))
{
    var md = await market.GenerateMacroReportAsync(geminiKey, us10y, fedRate, updatedStocks);
    await db.Collection("macro_reports").Document(monthKey).SetAsync(new MacroReportDoc
    {
        MonthKey = monthKey,
        Us10yYield = us10y,
        FedRate = fedRate,
        SummaryMarkdown = md,
        UpdatedAt = Timestamp.GetCurrentTimestamp()
    });
    config.LastMonthlyRun = monthKey;
}

config.LastUs10yYield = us10y;
config.FedRate = fedRate;
config.UpdatedAt = Timestamp.GetCurrentTimestamp();
await configRef.SetAsync(config);
Console.WriteLine("全部作業完成！");
