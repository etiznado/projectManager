namespace RaceIT.ProjectManager.Services;

public sealed class GoogleAccessAvailability(string? clientId, string? clientSecret, bool privateQa)
{
    public bool IsAvailable { get; } =
        !privateQa && !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
}
