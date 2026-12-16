namespace Bank.Services.Helpers;

internal static class ExcelDownloadNames
{
    public static string? Custom(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var name = fileName.Trim();
        return name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.xlsx";
    }

    public static string Recording() => ForToday("ملف تسجيل");
    public static string Check() => ForToday("ملف تشييك");
    public static string Referral() => ForToday("فرز");

    private static string ForToday(string prefix) =>
        FormattableString.Invariant($"{prefix} {DateTime.UtcNow.ToSaudiLocalTime():yyyy-MM-dd}.xlsx");
}
