namespace ValueEngine;

public static class ValuationEngine
{
    private static readonly HashSet<string> CyclicalIndustries =
    [
        "金融保險業", "水泥工業", "塑膠工業", "鋼鐵工業", "航運業", "電子通路業", "貿易百貨"
    ];

    public static string ClassifyModel(string ticker, string name, string industry, string? manualOverride)
    {
        if (!string.IsNullOrWhiteSpace(manualOverride)) return manualOverride;

        if (industry.Equals("ETF", StringComparison.OrdinalIgnoreCase) || ticker.StartsWith("00"))
        {
            if (ticker.EndsWith("B", StringComparison.OrdinalIgnoreCase) || name.Contains("債"))
                return "ETF_BOND";
            if (name.Contains("高股息") || name.Contains("高息") || name.Contains("優息"))
                return "ETF_DIVIDEND";
            return "ETF_MACRO";
        }

        if (industry.Contains("金融") || CyclicalIndustries.Contains(industry))
            return "ROE_PBR";

        return "PEG_ERP";
    }

    public static (double Sweet, double Fair, double Expensive) CalculatePrices(
        string modelType, string name, double rfPercent, double sweetMult, double expMult,
        double epsTtm, double bvps, double avgRoe3yPercent, double? revYoy3m, double? customG,
        double divTtm, double medianPer3y, double ma240)
    {
        double rf = rfPercent / 100.0;
        double ke = rf + 0.045;

        switch (modelType)
        {
            case "PEG_ERP":
                if (epsTtm <= 0) return (0, 0, 0); // 虧損不估值

                double gPercent = customG ?? Math.Clamp(revYoy3m ?? 10.0, 5.0, 20.0);
                double perBase = 1.0 / (rf + 0.035);
                double perModel = Math.Clamp(Math.Max(perBase, gPercent), 10.0, 22.0);

                // 若無手動覆寫 g，以近 3 年歷史 PER 中位數 × 1.15 作為合理上限，防止低毛利代工廠被高估
                double perFair = (!customG.HasValue && medianPer3y > 0)
                    ? Math.Min(perModel, Math.Max(8.0, medianPer3y * 1.15))
                    : perModel;

                double fairPeg = epsTtm * perFair;
                return (Math.Round(fairPeg * sweetMult, 2), Math.Round(fairPeg, 2), Math.Round(fairPeg * expMult, 2));

            case "ROE_PBR":
                if (bvps <= 0 || avgRoe3yPercent <= 0) return (0, 0, 0); // 淨值異常或長期虧損不估值

                double roe = avgRoe3yPercent / 100.0;
                double pbrFair = Math.Clamp((roe - 0.02) / Math.Max(0.03, ke - 0.02), 0.9, 2.5);
                double fairPbr = bvps * pbrFair;
                return (Math.Round(fairPbr * sweetMult, 2), Math.Round(fairPbr, 2), Math.Round(fairPbr * expMult, 2));

            case "ETF_DIVIDEND":
                if (divTtm <= 0) return (0, 0, 0);
                return (
                    Math.Round(divTtm / (rf + 0.035), 2),
                    Math.Round(divTtm / (rf + 0.025), 2),
                    Math.Round(divTtm / (rf + 0.015), 2)
                );

            case "ETF_BOND":
                if (divTtm <= 0) return (0, 0, 0);
                bool isTreasury = name.Contains("美債");
                double sweetY = isTreasury ? rf + 0.002 : rf + 0.010;
                double fairY  = isTreasury ? Math.Max(0.02, rf - 0.001) : rf + 0.006;
                double expY   = isTreasury ? Math.Max(0.02, rf - 0.005) : rf + 0.002;
                return (
                    Math.Round(divTtm / sweetY, 2),
                    Math.Round(divTtm / fairY, 2),
                    Math.Round(divTtm / expY, 2)
                );

            case "ETF_MACRO":
                if (ma240 <= 0) return (0, 0, 0);
                // 市值型 ETF 錨定年線 (240MA) 乖離位階
                return (
                    Math.Round(ma240 * 0.90, 2),
                    Math.Round(ma240, 2),
                    Math.Round(ma240 * 1.15, 2)
                );

            default:
                return (0, 0, 0);
        }
    }

    public static (string Light, string Note) EvaluateHealth(
        string industry, string modelType, double epsTtm, double fairPrice,
        double? revYoy3m, double? opRatio, double? ocfTtm, double? fcfTtm)
    {
        if (modelType.StartsWith("ETF"))
        {
            if (fairPrice <= 0)
                return ("YELLOW", "ETF 歷史資料不足，暫無法估值");
            string anchorNote = modelType == "ETF_MACRO" ? "年線(240MA)位階；" : "";
            return ("GREEN", $"{anchorNote}未含即時折溢價檢核（下單前請確認折溢價 ≤ 0.5%）");
        }

        var warnings = new List<string>();
        bool isRed = false;
        bool isYellow = false;

        // 0. 獲利底線檢核
        if (epsTtm <= 0 || fairPrice <= 0)
        {
            isRed = true;
            warnings.Add("近四季虧損或無法估值");
        }

        // 1. 營收動能濾網（全個股適用）
        if (revYoy3m.HasValue)
        {
            if (revYoy3m < -10) { isRed = true; warnings.Add($"近3月營收年減 {revYoy3m:F1}%"); }
            else if (revYoy3m < 0) { isYellow = true; warnings.Add($"近3月營收微減 {revYoy3m:F1}%"); }
        }

        // 2. 本業佔比與 FCF 檢核（金融保險業自動豁免）
        bool isFinancial = industry.Contains("金融");
        if (!isFinancial)
        {
            if (opRatio.HasValue)
            {
                if (opRatio < 60) { isRed = true; warnings.Add($"本業利益佔比偏低 ({opRatio:F0}%)"); }
                else if (opRatio < 80) { isYellow = true; warnings.Add($"業外佔比留意 (本業 {opRatio:F0}%)"); }
            }
            if (ocfTtm.HasValue && fcfTtm.HasValue)
            {
                if (ocfTtm <= 0) { isRed = true; warnings.Add("近四季營業現金流為負"); }
                else if (fcfTtm <= 0) { isYellow = true; warnings.Add("自由現金流為負 (擴張期留意)"); }
            }
        }
        else
        {
            warnings.Add("金融業豁免 FCF/本業佔比");
        }

        string light = isRed ? "RED" : isYellow ? "YELLOW" : "GREEN";
        return (light, warnings.Count == 0 ? "基本面與現金流健康" : string.Join("；", warnings));
    }

    public static string GetPriceZone(double current, double sweet, double fair, double expensive)
    {
        if (fair <= 0 || current <= 0) return "不估值";
        if (current <= sweet) return "甜美價";
        if (current >= expensive) return "昂貴價";
        return "合理價";
    }
}
