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
        double epsTtm, double bvps, double avgRoePercent, double? revYoy3m, double? customG,
        double divTtm, double currentPrice, double currentPbr)
    {
        double rf = rfPercent / 100.0;
        double ke = rf + 0.045;
        double fair = currentPrice;

        switch (modelType)
        {
            case "PEG_ERP":
                double gPercent = customG ?? Math.Clamp(revYoy3m ?? 10.0, 5.0, 20.0);
                double perBase = 1.0 / (rf + 0.035);
                double perFair = Math.Clamp(Math.Max(perBase, gPercent), 10.0, 22.0);
                fair = epsTtm > 0 ? epsTtm * perFair : currentPrice;
                break;

            case "ROE_PBR":
                double roe = (avgRoePercent > 0 ? avgRoePercent : 10.0) / 100.0;
                double pbrFair = Math.Clamp((roe - 0.02) / Math.Max(0.03, ke - 0.02), 0.9, 2.5);
                fair = bvps > 0 ? bvps * pbrFair : currentPrice;
                break;

            case "ETF_DIVIDEND":
                if (divTtm > 0)
                {
                    return (
                        Math.Round(divTtm / (rf + 0.035), 2),
                        Math.Round(divTtm / (rf + 0.025), 2),
                        Math.Round(divTtm / (rf + 0.015), 2)
                    );
                }
                break;

            case "ETF_BOND":
                if (divTtm > 0)
                {
                    bool isTreasury = name.Contains("美債");
                    double sweetY = isTreasury ? rf + 0.002 : rf + 0.010;
                    double fairY  = isTreasury ? Math.Max(0.02, rf - 0.001) : rf + 0.006;
                    double expY   = isTreasury ? Math.Max(0.02, rf - 0.005) : rf + 0.002;
                    return (
                        Math.Round(divTtm / sweetY, 2),
                        Math.Round(divTtm / fairY, 2),
                        Math.Round(divTtm / expY, 2)
                    );
                }
                break;

            case "ETF_MACRO":
                if (currentPbr > 0)
                {
                    double base1x = currentPrice / currentPbr;
                    return (Math.Round(base1x * 2.0, 2), Math.Round(base1x * 2.3, 2), Math.Round(base1x * 2.8, 2));
                }
                break;
        }

        return (Math.Round(fair * sweetMult, 2), Math.Round(fair, 2), Math.Round(fair * expMult, 2));
    }

    public static (string Light, string Note) EvaluateHealth(
        string industry, string modelType, double? revYoy3m, double? opRatio, double? ocfTtm, double? fcfTtm)
    {
        if (modelType.StartsWith("ETF"))
            return ("GREEN", "ETF 依折溢價與殖利率位階評估");

        var warnings = new List<string>();
        bool isRed = false;
        bool isYellow = false;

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

    public static string GetPriceZone(double current, double sweet, double expensive)
    {
        if (current <= sweet) return "甜美價";
        if (current >= expensive) return "昂貴價";
        return "合理價";
    }
}
