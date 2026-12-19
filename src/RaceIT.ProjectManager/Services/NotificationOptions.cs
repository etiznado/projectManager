namespace RaceIT.ProjectManager.Services;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";
    public const int DefaultRecentDays = 15;

    public int RecentDays { get; set; } = DefaultRecentDays;

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        // Synthetic profiles replace the configuration sources with their pinned settings.
        var recentDays = configuration.GetValue<int?>($"{SectionName}:{nameof(RecentDays)}") ?? DefaultRecentDays;
        services.AddOptions<NotificationOptions>().Configure(options => options.RecentDays = recentDays)
            .Validate(options => options.RecentDays > 0, "Notifications:RecentDays debe ser un número positivo de días.")
            .ValidateOnStart();
    }
}
