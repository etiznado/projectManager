namespace RaceIT.ProjectManager.Services;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";
    public const int DefaultRecentDays = 15;

    public int RecentDays { get; set; } = DefaultRecentDays;
}
