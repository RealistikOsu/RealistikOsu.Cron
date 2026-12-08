using RealistikOsu.Cron.Entities;

namespace RealistikOsu.Cron.Repositories;

public interface IUserStatsRepository
{
    Task HideCustomBadgeAsync(int userId);
    Task<Dictionary<int, UserStats>> FindManyAsync(string table, int[] userIds);
}