using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ValueEngine;

public class MarketDataService
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(180) };
    private readonly string? _finMindToken;

    public MarketDataService(string? finMindToken)
    {
        _finMindToken = finMindToken;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ValueInvestingDashboard/1.0");
    }

    public async Task<double> GetFredLatestAsync(string seriesId, double fallback)
    {
        try
        {
            var csv = await _http.GetStringAsync($"https://fred.stlouisfed.org/graph/fredgraph.csv?id={seriesId}");
            var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 1; i--)
            {
                var parts = lines[i].Split(',');
                if (parts.Length >= 2 && double.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture, out double val))
                    return val;
            }
        }
        catch (Exception ex) { Console.WriteLine($"[FRED] {seriesId} 抓取失敗: {ex.Message}"); }
        return fallback;
    }

    public async Task<List<JsonElement>> GetFinMindAsync(string dataset, string? dataId, string startDate)
    {
        var url = $"https://api.finmindtrade.com/api/v4/data?dataset={dataset}&start_date={startDate}";
        if (!string.IsNullOrEmpty(dataId)) url += $"&data_id={dataId}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(_finMindToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _finMindToken);

            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[FinMind] {dataset}({dataId}) HTTP {(int)resp.StatusCode}");
                return [];
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                return dataArr.EnumerateArray().Select(x => x.Clone()).ToList();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FinMind] {dataset}({dataId}) 例外: {ex.Message}");
        }

        return [];
    }

    public async Task<string> GenerateMacroReportAsync(string apiKey, double us10y, double fedRate, List<StockDoc> stocks)
    {
        var sweetList = string.Join("、", stocks.Where(s => s.PriceZone == "甜美價").Select(s => $"{s.Ticker} {s.Name}({s.CurrentPrice})"));
        var prompt = $"""
            你是一位採取價值投資理念的總體經濟與台股投資顧問，請使用繁體中文（台灣習慣用詞）撰寫本月首頁的《月度總經與決策思維報告》。
            【本月最新官方數據】
            - 美國 10 年期公債殖利率：{us10y:F2}%
            - 美國聯邦基金利率：{fedRate:F2}%
            - 目前落入甜美價清單：{(string.IsNullOrEmpty(sweetList) ? "目前無標的進入甜美價" : sweetList)}

            請條列簡潔呈現三個段落：
            1. 利率與無風險定價錨解讀（說明目前 {us10y:F2}% 美債環境對股票要求報酬率與安全邊際的影響）。
            2. 產業趨勢與估值紀律提醒（針對 AI 科技股、大型金控與債券 ETF 的估值觀察）。
            3. 本月操作心法與資金配置方向（提醒分批承接、避開基本面紅燈的價值陷阱）。
            """;

        var payloadJson = JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = prompt } } } }
        });

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent");
                req.Headers.Add("x-goog-api-key", apiKey);
                req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                var resp = await _http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(body);
                    return doc.RootElement
                        .GetProperty("candidates")[0]
                        .GetProperty("content")
                        .GetProperty("parts")[0]
                        .GetProperty("text")
                        .GetString() ?? "";
                }

                Console.WriteLine($"[Gemini] 第 {attempt} 次嘗試失敗: HTTP {(int)resp.StatusCode}");
                if ((int)resp.StatusCode is not (429 or 500 or 503 or 504))
                    return $"月度報告產出失敗 (HTTP {(int)resp.StatusCode})，請檢查設定。";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Gemini] 第 {attempt} 次嘗試發生逾時或網路錯誤: {ex.Message}");
            }

            if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
        }

        return "月度報告暫時無法產出（Gemini API 伺服器繁忙或逾時），將於下次排程自動補齊。";
    }
}
