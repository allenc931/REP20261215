using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using ValueEngine;

var firebaseJson = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON")
    ?? throw new InvalidOperationException("缺少環境變數 FIREBASE_SERVICE_ACCOUNT_JSON");
var finMindToken = Environment.GetEnvironmentVariable("FINMIND_TOKEN");
var geminiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
bool forceMonthly = args.Contains("--force-monthly");

// 1. 解析 project_id 並初始化 Firestore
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

Console.WriteLine($"[{todayStr}] 10Y美債: {us10y:F2}%, Fed利率: {fedRate:F2}%, 執行完整三方案重算: {runMonthlyValuation}");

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

// 4. 取得全市場股票基本資料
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
string start36m = taipeiNow.AddMonths(-36).ToString("yyyy-MM-dd");
string start42m = taipeiNow.AddMonths(-42).ToString("yyyy-MM-dd");

static double? CalcCashFlowTtm(List<JsonElement> cfRows, string typeName)
{
    var rows = cfRows
        .Where(x => x.GetProperty("type").GetString() == typeName)
        .Select(x => (Date: DateTime.Parse(x.GetProperty("date").GetString()!), Val: x.GetProperty("value").GetDouble()))
        .OrderByDescending(x => x.Date)
        .ToList();

    if (rows.Count == 0) return null;
    var latest = rows[0];
    if (latest.Date.Month == 12) return latest.Val;

    var prevQ4 = rows.FirstOrDefault(r => r.Date.Year == latest.Date.Year - 1 && r.Date.Month == 12);
    var prevSameQ = rows.FirstOrDefault(r => r.Date.Year == latest.Date.Year - 1 && r.Date.Month == latest.Date.Month);

    if (prevQ4.Date == default || prevSameQ.Date == default) return null;
    return latest.Val + prevQ4.Val - prevSameQ.Val;
}

foreach (var snap in existingSnap.Documents)
{
    var s = snap.ConvertTo<StockDoc>();
    if (string.IsNullOrEmpty(s.Ticker)) s.Ticker = snap.Id;

    if (stockInfoMap.TryGetValue(s.Ticker, out var info))
    {
        s.Name = info.GetProperty("stock_name").GetString() ?? s.Name;
        s.Industry = info.GetProperty("industry_category").GetString() ?? s.Industry;
    }
    s.ModelType = ValuationEngine.ClassifyModel(s.Ticker, s.Name, s.Industry, s.ModelOverride);

    bool needFullCalc = runMonthlyValuation || s.PlanCFair <= 0;

    // 抓收盤價（完整重算時抓 36 個月供方案 C 歷史百分位使用，平日抓 30 天）
    var prices = await market.GetFinMindAsync("TaiwanStockPrice", s.Ticker, needFullCalc ? start36m : start30d);
    var validPrices = prices
        .Where(p => p.GetProperty("close").GetDouble() > 0)
        .OrderByDescending(p => p.GetProperty("date").GetString())
        .ToList();

    if (validPrices.Count > 0)
        s.CurrentPrice = validPrices[0].GetProperty("close").GetDouble();

    if (needFullCalc)
    {
        double epsTtm = 0, eps3yAvg = 0, bvps = 0, avgRoe3y = 0, medianPer3y = 0;
        double? ocfTtm = null;

        // 1. 方案 C：近 3 年真實股價百分位
        var sortedCloses3y = validPrices.Select(p => p.GetProperty("close").GetDouble()).OrderBy(v => v).ToList();
        var planC = ValuationEngine.CalculatePlanC(sortedCloses3y);
        s.PlanCSweet = planC.Sweet;
        s.PlanCFair = planC.Fair;
        s.PlanCReduce = planC.Reduce;
        s.PlanCExit = planC.Exit;
        
        // 2. 方案 B：現金股利殖利率法（債券 ETF 取近一年真實配息，其餘取近 3 年完整年度平均）
        var divs = await market.GetFinMindAsync("TaiwanStockDividend", s.Ticker, start36m);
        double GetDivVal(JsonElement d) =>
            (d.TryGetProperty("CashEarningsDistribution", out var c1) ? c1.GetDouble() : 0) +
            (d.TryGetProperty("CashStatutorySurplus", out var c2) ? c2.GetDouble() : 0);

        double avgDiv3y = 0;
        if (s.ModelType == "ETF_BOND")
        {
            // 債券 ETF 直接取近一年（嚴格大於一年前）真實配息，避免首配累積與舊高息灌水
            string cutoff1y = taipeiNow.AddYears(-1).ToString("yyyy-MM-dd");
            avgDiv3y = divs
                .Where(d => string.Compare(d.GetProperty("date").GetString(), cutoff1y) > 0)
                .Sum(GetDivVal);
        }
        else
        {
            string cutoff3y = taipeiNow.AddYears(-3).ToString("yyyy-MM-dd");
            var byYear = divs
                .Where(d => string.Compare(d.GetProperty("date").GetString(), cutoff3y) > 0)
                .GroupBy(d => d.GetProperty("date").GetString()![..4])
                .Select(g => g.Sum(GetDivVal))
                .ToList();
            avgDiv3y = byYear.Count > 0 ? byYear.Average() : 0;
        }

        var planB = ValuationEngine.CalculatePlanB(s.ModelType, s.Name, us10y, avgDiv3y);
        s.PlanBSweet = planB.Sweet;
        s.PlanBFair = planB.Fair;
        s.PlanBReduce = planB.Reduce;
        s.PlanBExit = planB.Exit;

        // 3. 方案 A 與基本面濾網（僅個股）
        if (!s.ModelType.StartsWith("ETF"))
        {
            var revs = await market.GetFinMindAsync("TaiwanStockMonthRevenue", s.Ticker, start18m);
            var revSorted = revs.OrderByDescending(r => r.GetProperty("date").GetString()).ToList();
            if (revSorted.Count >= 15)
            {
                double recent3 = revSorted.Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
                double prevYear3 = revSorted.Skip(12).Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
                if (prevYear3 > 0) s.RevYoy3m = Math.Round((recent3 - prevYear3) / prevYear3 * 100.0, 2);
            }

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
            eps3yAvg = epsList.Count >= 4
                ? epsList.Sum(x => x.GetProperty("value").GetDouble()) / (epsList.Count / 4.0)
                : 0;

            double opInc = SumLastN("OperatingIncome", 4);
            double preTax = SumLastN("PreTaxIncome", 4);
            s.OpIncomeRatio = preTax > 0 ? Math.Round(opInc / preTax * 100.0, 1) : null;

            var cf = await market.GetFinMindAsync("TaiwanStockCashFlowsStatement", s.Ticker, start24m);
            ocfTtm = CalcCashFlowTtm(cf, "CashFlowsFromOperatingActivities");
            var capexTtm = CalcCashFlowTtm(cf, "PropertyAndPlantAndEquipment");
            s.FcfTtm = (ocfTtm.HasValue && capexTtm.HasValue) ? ocfTtm.Value - Math.Abs(capexTtm.Value) : ocfTtm;

            var perRows = await market.GetFinMindAsync("TaiwanStockPER", s.Ticker, start42m);
            var latestPer = perRows.OrderByDescending(x => x.GetProperty("date").GetString()).FirstOrDefault();
            double pbr = latestPer.ValueKind != JsonValueKind.Undefined ? latestPer.GetProperty("PBR").GetDouble() : 0;
            bvps = pbr > 0 ? s.CurrentPrice / pbr : 0;
            avgRoe3y = (bvps > 0 && eps3yAvg > 0) ? (eps3yAvg / bvps) * 100.0 : 0;

            var validPers = perRows
                .Select(x => x.GetProperty("PER").GetDouble())
                .Where(v => v > 0 && v < 60)
                .OrderBy(v => v)
                .ToList();
            if (validPers.Count > 0)
                medianPer3y = validPers[validPers.Count / 2];
        }

        var planA = ValuationEngine.CalculatePlanA(
            s.Ticker, s.ModelType, us10y, config.SweetMultiplier, config.ExpensiveMultiplier,
            eps3yAvg, bvps, avgRoe3y, medianPer3y);
        s.PlanASweet = planA.Sweet;
        s.PlanAFair = planA.Fair;
        s.PlanAReduce = planA.Reduce;
        s.PlanAExit = planA.Exit;

        var (light, note) = ValuationEngine.EvaluateHealth(
            s.Industry, s.ModelType, epsTtm, s.RevYoy3m, s.OpIncomeRatio, ocfTtm, s.FcfTtm);
        s.HealthLight = light;
        s.HealthNote = note;

        // 同步主參考區間（以方案 C 歷史百分位為準）
        s.SweetPrice = planC.Sweet;
        s.FairPrice = planC.Fair;
        s.ExpensivePrice = planC.Reduce;
        s.ExitPrice = planC.Exit;
    }

    var anchorBand = new PriceBand(s.SweetPrice, s.FairPrice, s.ExpensivePrice, s.ExitPrice);
    var (zone, signal) = ValuationEngine.EvaluateAction(s.CurrentPrice, anchorBand, s.HealthLight);
    s.PriceZone = zone;
    s.ActionSignal = signal;
    s.UpdatedAt = Timestamp.GetCurrentTimestamp();

    await stocksCol.Document(s.Ticker).SetAsync(s);
    updatedStocks.Add(s);
    Console.WriteLine($"已更新 {s.Ticker} {s.Name} 現價:{s.CurrentPrice} | A合:{s.PlanAFair} B合:{s.PlanBFair} C合:{s.PlanCFair} => {s.ActionSignal}");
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
