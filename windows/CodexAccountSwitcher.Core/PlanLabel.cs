namespace CodexAccountSwitcher.Core;

public static class PlanLabel
{
    // An explicit seat type carries more detail than the generic workspace plan.
    public static string Resolve(params string?[] sources)
    {
        string fallback = "";
        foreach (var source in sources)
        {
            var code = source?.Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
            var label = code switch
            {
                "selfservebusinessprolite" or "selfservebusinesspremium" or "businesspremium"
                    or "business高级席位" or "businessprolite" or "teampremium" => "Business 高级席位",
                "business按量计费" or "selfservebusinessusagebased" => "Business 按量计费",
                "prolite" => "Pro Lite",
                "promax" => "Pro Max",
                "pro" => "Pro",
                "team" or "business" => "Business",
                "plus" => "Plus", "free" => "Free", "go" => "Go",
                "edu" => "Edu", "eduplus" => "Edu Plus", "edupro" => "Edu Pro",
                "enterprise" or "ent26" => "Enterprise",
                _ => ""
            };
            if (label.Length == 0) continue;
            if (fallback == "Business" && label == "Business 高级席位") return label;
            if (fallback == "Pro" && label is "Pro Lite" or "Pro Max") return label;
            if (fallback.Length == 0) fallback = label;
            if (fallback is not ("Business" or "Pro")) break;
        }
        return fallback;
    }
}
