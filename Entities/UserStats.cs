namespace RealistikOsu.Cron.Entities;

public class UserStats
{
    public required int UserId { get; init; }
    public required int Client { get; init; }
    public required int Variant { get; init; }
    public required int Mode { get; init; }
    public required int PerformancePoints { get; init; }
}