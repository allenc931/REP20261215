namespace ValueEngine;

public record PriceBand(double Sweet, double Fair, double Reduce, double Exit);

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

    // 方案 A：3年均 EPS + 強制 PE 上限（金控/循環採 3年均 ROE/PBR；ETF 不適用）
    public static PriceBand CalculatePlanA(
        string ticker, string modelType, double rfPercent, double sweetMult, double expMult,
        double eps3yAvg, double bvps, double avgRoe3yPercent, double medianPer3y)
    {
        if (modelType.StartsWith("ETF")) return new PriceBand(0, 0, 0, 0);

        double rf = rfPercent / 100.0;
        double ke = rf + 0.045;
        double fair = 0;

        if (modelType == "ROE_PBR")
        {
            if (bvps <= 0 || avgRoe3yPercent <= 0) return new PriceBand(0, 0, 0, 0);
            double roe = avgRoe3yPercent / 100.0;
            double pbrFair = Math.Clamp((roe - 0.02) / Math.Max(0.03, ke - 0.02), 0.8, 1.8);
            fair = bvps * pbrFair;
        }
        else // PEG_ERP：強制保守 PE 上限
        {
            if (eps3yAvg <= 0) return new PriceBand(0, 0, 0, 0);
            double maxPe = ticker == "2330" ? 18.0 : 12.0;
            double perBase = medianPer3y > 0 ? Math.Min(medianPer3y, maxPe) : maxPe;
            double perFair = Math.Clamp(perBase, 8.0, maxPe);
            fair = eps3yAvg * perFair;
        }

        return new PriceBand(
            Math.Round(fair * sweetMult, 2),
            Math.Round(fair, 2),
            Math.Round(fair * expMult, 2),
            Math.Round(fair * 1.35, 2)
        );
    }

    // 方案 B：近 3 年平均現金股利殖利率定價法
    public static PriceBand CalculatePlanB(string modelType, string name, double rfPercent, double avgDiv3y)
    {
        if (avgDiv3y <= 0) return new PriceBand(0, 0, 0, 0);
        double rf = rfPercent / 100.0;

        if (modelType == "ETF_BOND")
        {
            bool isTreasury = name.Contains("美債");
            double sweetY  = isTreasury ? rf + 0.002 : rf + 0.010;
            double fairY   = isTreasury ? Math.Max(0.02, rf - 0.001) : rf + 0.006;
            double reduceY = isTreasury ? Math.Max(0.02, rf - 0.005) : rf + 0.002;
            double exitY   = isTreasury ? Math.Max(0.02, rf - 0.008) : Math.Max(0.02, rf - 0.002);
            return new PriceBand(
                Math.Round(avgDiv3y / sweetY, 2),
                Math.Round(avgDiv3y / fairY, 2),
                Math.Round(avgDiv3y / reduceY, 2),
                Math.Round(avgDiv3y / exitY, 2)
            );
        }

        if (modelType == "ETF_DIVIDEND")
        {
            return new PriceBand(
                Math.Round(avgDiv3y / 0.095, 2), // 9.5%
                Math.Round(avgDiv3y / 0.085, 2), // 8.5%
                Math.Round(avgDiv3y / 0.075, 2), // 7.5%
                Math.Round(avgDiv3y / 0.065, 2)  // 6.5%
            );
        }

        // 一般個股與市值型 ETF：6% / 5% / 4% / 3.5%
        return new PriceBand(
            Math.Round(avgDiv3y / 0.060, 2),
            Math.Round(avgDiv3y / 0.050, 2),
            Math.Round(avgDiv3y / 0.040, 2),
            Math.Round(avgDiv3y / 0.035, 2)
        );
    }

    // 方案 C：近 3 年真實歷史股價百分位法 (P20 / P50 / P80 / P90)
    public static PriceBand CalculatePlanC(List<double> sortedCloses3y)
    {
        if (sortedCloses3y.Count < 60) return new PriceBand(0, 0, 0, 0);

        double Percentile(double p)
        {
            int idx = (int)Math.Clamp(Math.Round((sortedCloses3y.Count - 1) * p), 0, sortedCloses3y.Count - 1);
            return Math.Round(sortedCloses3y[idx], 2);
        }

        return new PriceBand(Percentile(0.20), Percentile(0.50), Percentile(0.80), Percentile(0.90));
    }

    public static (string Light, string Note) EvaluateHealth(
        string industry, string modelType, double epsTtm,
        double? revYoy3m, double? opRatio, double? ocfTtm, double? fcfTtm)
    {
        if (modelType.StartsWith("ETF"))
            return ("GREEN", "未含即時折溢價檢核（下單前請確認折溢價 ≤ 0.5%）");

        var warnings = new List<string>();
        bool isRed = false;
        bool isYellow = false;

        if (epsTtm <= 0)
        {
            isRed = true;
            warnings.Add("近四季虧損");
        }

        if (revYoy3m.HasValue)
        {
            if (revYoy3m < -10) { isRed = true; warnings.Add($"近3月營收年減 {revYoy3m:F1}%"); }
            else if (revYoy3m < 0) { isYellow = true; warnings.Add($"近3月營收微減 {revYoy3m:F1}%"); }
        }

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

    public static (string PriceZone, string ActionSignal) EvaluateAction(
        double current, PriceBand anchor, string healthLight)
    {
        if (anchor.Fair <= 0 || current <= 0) return ("待評估", "資料不足");

        string zone = current <= anchor.Sweet ? "甜美價"
                    : current >= anchor.Reduce ? "昂貴價"
                    : "合理價";

        if (healthLight == "RED" && current <= anchor.Sweet)
            return (zone, "價值陷阱(勿接刀)");
        if (healthLight == "RED" && current >= anchor.Reduce)
            return (zone, "強烈賣出(基本面惡化)");
        if (current >= anchor.Exit)
            return (zone, "強烈賣出(停利)");
        if (current >= anchor.Reduce)
            return (zone, "分批減碼(賣1/3)");
        if (current <= anchor.Sweet)
            return (zone, "分批買進");

        return (zone, "合理持有");
    }
}
