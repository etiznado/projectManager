namespace RaceIT.ProjectManager.Services;

public static class TemplateRules
{
    public static string GenerateTitle(string itemTitle, string raceName, int year) => $"{itemTitle} — {raceName.Trim()} {year}";

    public static string? DistributionError(int? daysMask, decimal? hoursPerDay, decimal estimatedHours)
    {
        if (daysMask is null && hoursPerDay is null) return null;
        if (daysMask is null || daysMask < 1 || daysMask > 127)
            return "Selecciona al menos un día válido para el reparto de cada elemento.";
        if (hoursPerDay is null || hoursPerDay <= 0 || hoursPerDay > 99999999.99m || decimal.Round(hoursPerDay.Value, 2) != hoursPerDay)
            return "Las horas por día del reparto deben ser positivas y tener como máximo dos decimales.";
        if (DistributionTotal(daysMask.Value, hoursPerDay.Value) > estimatedHours)
            return "El total del reparto no puede superar las horas estimadas del elemento.";
        return null;
    }

    public static decimal DistributionTotal(int daysMask, decimal hoursPerDay) =>
        Enumerable.Range(0, 7).Count(day => (daysMask & (1 << day)) != 0) * hoursPerDay;
}
