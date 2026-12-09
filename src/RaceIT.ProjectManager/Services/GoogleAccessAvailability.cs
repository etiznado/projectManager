namespace RaceIT.ProjectManager.Services;

public sealed class GoogleAccessAvailability(string? clientId, string? clientSecret)
{
    public bool IsAvailable { get; } =
        !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
}
