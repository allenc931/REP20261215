using Google.Apis.Auth.OAuth2;
using System.Text.Json;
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

    // 抓最新收盤價（過濾 close > 0 避開無成交 0 元列）
    var prices = await market.GetFinMindAsync("TaiwanStockPrice", s.Ticker, start30d);
    var latestPrice = prices.Where(p => p.GetProperty("close").GetDouble() > 0)
                            .OrderByDescending(p => p.GetProperty("date").GetString())
                            .FirstOrDefault();
    if (latestPrice.ValueKind != JsonValueKind.Undefined)
        s.CurrentPrice = latestPrice.GetProperty("close").GetDouble();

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
        // A. 近 3 個月營收 YoY
        var revs = await market.GetFinMindAsync("TaiwanStockMonthRevenue", s.Ticker, start18m);
        var revSorted = revs.OrderByDescending(r => r.GetProperty("date").GetString()).ToList();
        if (revSorted.Count >= 15)
        {
            double recent3 = revSorted.Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
            double prevYear3 = revSorted.Skip(12).Take(3).Sum(r => r.GetProperty("revenue").GetDouble());
            if (prevYear3 > 0) s.RevYoy3m = Math.Round((recent3 - prevYear3) / prevYear3 * 100.0, 2);
        }

        // B. 損益表（近四季 EPS、營業利益、稅前淨利）
        var fs = await market.GetFinMindAsync("TaiwanStockFinancialStatements", s.Ticker, start18m);
        double SumLast4(string typeName) => fs
            .Where(x => x.GetProperty("type").GetString() == typeName)
            .OrderByDescending(x => x.GetProperty("date").GetString())
            .Take(4).Sum(x => x.GetProperty("value").GetDouble());

        double epsTtm = SumLast4("EPS");
        double opInc = SumLast4("OperatingIncome");
        double preTax = SumLast4("PreTaxIncome");
        s.OpIncomeRatio = preTax > 0 ? Math.Round(opInc / preTax * 100.0, 1) : null;

        // C. 現金流量表（營業現金流、資本支出 -> FCF）
        var cf = await market.GetFinMindAsync("TaiwanStockCashFlowsStatement", s.Ticker, start18m);
        double SumCf4(string typeName) => cf
            .Where(x => x.GetProperty("type").GetString() == typeName)
            .OrderByDescending(x => x.GetProperty("date").GetString())
            .Take(4).Sum(x => x.GetProperty("value").GetDouble());

        double ocf = SumCf4("CashFlowsFromOperatingActivities");
        double capex = Math.Abs(SumCf4("PropertyAndPlantAndEquipment"));
        s.FcfTtm = ocf != 0 ? ocf - capex : null;

        // D. PER / PBR / 股利
        var perRows = await market.GetFinMindAsync("TaiwanStockPER", s.Ticker, start30d);
        var latestPer = perRows.OrderByDescending(x => x.GetProperty("date").GetString()).FirstOrDefault();
        double pbr = latestPer.ValueKind != JsonValueKind.Undefined ? latestPer.GetProperty("PBR").GetDouble() : 0;
        double bvps = pbr > 0 ? s.CurrentPrice / pbr : 0;
        double roeApprox = bvps > 0 && epsTtm > 0 ? (epsTtm / bvps) * 100.0 : 10.0;

        
        var divs = await market.GetFinMindAsync("TaiwanStockDividend", s.Ticker, start18m);
        double divTtm = divs.Where(d => string.Compare(d.GetProperty("date").GetString(), taipeiNow.AddYears(-1).ToString("yyyy-MM-dd")) > 0)
                    .Sum(d => d.TryGetProperty("CashEarningsDistribution", out var c) ? c.GetDouble() : 0);

        var (sweet, fair, exp) = ValuationEngine.CalculatePrices(
            s.ModelType, s.Name, us10y, config.SweetMultiplier, config.ExpensiveMultiplier,
            epsTtm, bvps, roeApprox, s.RevYoy3m, s.CustomG, divTtm, s.CurrentPrice, pbr);

        s.SweetPrice = sweet;
        s.FairPrice = fair;
        s.ExpensivePrice = exp;

        var (light, note) = ValuationEngine.EvaluateHealth(s.Industry, s.ModelType, s.RevYoy3m, s.OpIncomeRatio, ocf != 0 ? ocf : null, s.FcfTtm);
        s.HealthLight = light;
        s.HealthNote = note;
    }

    s.PriceZone = ValuationEngine.GetPriceZone(s.CurrentPrice, s.SweetPrice, s.ExpensivePrice);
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
